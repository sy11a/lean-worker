using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The folders and floors one run of the guard's TypeScript test runner (<c>tests/LeanWorker.Tests/guard/guard-runner.ts</c>)
/// needs: a v2 home with the shipped guard copied into <c>plugins/lean-worker-guard/</c> (the guard takes the v2 home from
/// its own folder) and a second home with another copy, a git worktree, a run dir and a password file outside the home,
/// and the floors <see cref="FloorV2.Build"/> gives for several profiles in exactly these paths (so the guard's
/// token-by-token shape check sees the real prefix). The runner is run with
/// <c>node --experimental-strip-types</c>; each case is one JSON line <c>{name, ok, message}</c>.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class GuardRig : IDisposable
{
    private readonly TempDirs _dirs = new();

    public GuardRig()
    {
        Home = InstallGuard(ResolvedPath.Of(_dirs.Create("lw-guard-home")));
        OtherHome = InstallGuard(ResolvedPath.Of(_dirs.Create("lw-guard-home2")));
        Worktree = ResolvedPath.Of(_dirs.Create("lw-guard-wt"));
        RunDir = ResolvedPath.Of(_dirs.Create("lw-guard-run"));
        string state = ResolvedPath.Of(_dirs.Create("lw-guard-state"));
        PasswordFile = Path.Combine(state, "opencode2", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(PasswordFile)!);
        File.WriteAllText(PasswordFile, "pw\n");
        _ = Directory.CreateDirectory(Path.Combine(RunDir, "sandbox", "home"));
        _ = Directory.CreateDirectory(Path.Combine(RunDir, "sandbox", "tmp"));
    }

    public string Home { get; }

    public string OtherHome { get; }

    public string Worktree { get; }

    public string RunDir { get; }

    public string PasswordFile { get; }

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The repository root (the folder holding <c>skills</c>).
    /// </summary>
    public static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "skills")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("could not find the repo root above " + AppContext.BaseDirectory);
    }

    private static string InstallGuard(string home)
    {
        string folder = Directory.CreateDirectory(Path.Combine(home, "plugins", V2WorkerChecks.GuardName)).FullName;
        foreach (PluginFile file in Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.GuardName))
        {
            File.WriteAllBytes(Path.Combine(folder, file.RelativePath), file.Content);
        }

        File.WriteAllText(Path.Combine(home, ".gitconfig"), "[user]\n\tname = T\n\temail = t@example.com\n");
        return home;
    }

    /// <summary>
    /// Makes the worktree a git repository with one commit on <c>main</c>.
    /// </summary>
    public async Task InitWorktreeAsync()
    {
        _ = await Git.RunAsync(Worktree, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(Worktree, "a.cs"), "class A {}\n", TestContext.Current.CancellationToken);
        _ = await Git.RunAsync(Worktree, "add", "a.cs");
        _ = await Git.RunAsync(Worktree, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base");
    }

    private RunSpec Spec(List<string> tools, List<string> allowed, string mode)
    {
        return new(
            RunDir: RunDir, Provider: "anthropic", Model: "claude-haiku-4-5", Effort: "medium", Variant: null, Tools: tools,
            Allowed: allowed, Denied: [.. Launcher.DeniedFloor], Budget: 2m, WrapUp: false, PermissionMode: mode,
            McpConfig: null, SystemFile: null, ReplaceSystemPrompt: false, Mode: "bare", CacheTtl: "5m", KeepClaudeMd: true,
            KeepMemory: true, KeepHooks: false, KeepUserEnv: false, ClaudeSettings: null, ProviderInfo: new Provider("anthropic", o: null));
    }

    /// <summary>
    /// Whether a floor had to be built by <see cref="HandBuilt"/> (FloorV2.Build refused on this host).
    /// </summary>
    public string? FallbackReason { get; private set; }

    /// <summary>
    /// The floor of a profile in this rig's paths: <see cref="FloorV2.Build"/>'s; when it refuses because a known socket
    /// path cannot be examined on this host (the P3-05 test run's production finding), <see cref="HandBuilt"/>'s.
    /// </summary>
    public JsonArray Floor(List<string> tools, List<string> allowed, string mode = "acceptEdits")
    {
        SandboxPaths paths = new(Worktree, Home, PasswordFile, RunDir, NativeMethods.EffectiveUid());
        try
        {
            return FloorV2.Build(Spec(tools, allowed, mode), paths);
        }
        catch (LaunchException ex) when (ex.Message.StartsWith("cannot examine /run/", StringComparison.Ordinal))
        {
            FallbackReason = ex.Message;
            return HandBuilt(tools, allowed, mode, paths);
        }
    }

    /// <summary>
    /// FloorV2's floor in FloorV2's order, its shell part written here: the floor of the profile without its shell tools
    /// (no sandbox prefix needed), the shell asks inserted before the external_directory deny, the wrapped denies and the
    /// search denies appended; the prefix FloorV2.SandboxPrefix would give for this rig without socket masks and without
    /// git allow-list binds (both optional in the guard's shape check).
    /// </summary>
    private JsonArray HandBuilt(List<string> tools, List<string> allowed, string mode, SandboxPaths paths)
    {
        string[] shellTools = ["Bash", "Glob", "Grep"];
        RunSpec spec = Spec(tools, allowed, mode);
        JsonArray floor = FloorV2.Build(spec with { Tools = [.. tools.Where(t => !shellTools.Contains(t, StringComparer.Ordinal))] }, paths);
        if (!tools.Exists(t => shellTools.Contains(t, StringComparer.Ordinal)))
        {
            return floor;
        }

        string prefix = HandPrefix(paths);
        List<string> patterns = [];
        foreach (string inner in mode is "bypassPermissions" ? ["*"] : allowed.Select(p => p[5..^1]))
        {
            patterns.AddRange(inner.EndsWith(":*", StringComparison.Ordinal) ? [inner[..^2], inner[..^2] + " *"] : [inner.Replace(":*", "*", StringComparison.Ordinal)]);
        }

        bool glob = tools.Contains("Glob", StringComparer.Ordinal);
        bool grep = tools.Contains("Grep", StringComparer.Ordinal);
        patterns.AddRange(glob ? ["find", "find *", "rg --no-config --files", "rg --no-config --files *"] : []);
        patterns.AddRange(grep ? ["rg --no-config", "rg --no-config *", "grep", "grep *"] : []);
        int at = floor.ToList().FindIndex(r => (string?)r!["action"] == FloorV2.ExternalDirectory);
        foreach (string pattern in patterns.Distinct(StringComparer.Ordinal).Reverse())
        {
            floor.Insert(at, Rule(FloorV2.ShellAction, FloorV2.Wrapped(prefix, pattern), FloorV2.ShellEffect));
        }

        foreach (string key in Launcher.DeniedFloor.Select(p => p[5..^1].Replace(":*", "*", StringComparison.Ordinal)))
        {
            floor.Add(Rule(FloorV2.ShellAction, FloorV2.Wrapped(prefix, key), "deny"));
        }

        string[] searchDenies =
        [
            "find *-exec*", "find *-ok*", "find *-delete*", "find *-fprint*", "find *-fls*", "rg *--pre*", "rg *--hostname-bin*", "rg *--search-zip*",
            "RIPGREP_CONFIG_PATH=*", "* RIPGREP_CONFIG_PATH=*",
        ];
        foreach (string deny in glob || grep ? searchDenies : [])
        {
            floor.Add(Rule(FloorV2.ShellAction, deny, "deny"));
            floor.Add(Rule(FloorV2.ShellAction, FloorV2.Wrapped(prefix, deny), "deny"));
        }

        return floor;
    }

    /// <summary>
    /// The sandbox prefix of <see cref="HandBuilt"/>.
    /// </summary>
    private string HandPrefix(SandboxPaths paths)
    {
        string uid = paths.Uid.ToString(CultureInfo.InvariantCulture);
        string dotGit = Path.Combine(Worktree, ".git");
        string passwordDir = Path.GetDirectoryName(PasswordFile)!;
        List<string> a =
        [
            FloorV2.BwrapPath, "--die-with-parent", "--new-session", "--unshare-pid", "--unshare-ipc", "--ro-bind", "/", "/", "--dev", "/dev",
            "--proc", "/proc", "--ro-bind", "/sys", "/sys", "--bind", Worktree, Worktree,
        ];
        a.AddRange(Directory.Exists(dotGit) ? ["--ro-bind", dotGit, dotGit] : ["--tmpfs", dotGit, "--remount-ro", dotGit]);
        a.AddRange(["--tmpfs", Worktree + "/.opencode", "--remount-ro", Worktree + "/.opencode", "--bind", paths.Tmp, "/tmp", "--bind", paths.Home, paths.Home]);
        if (Directory.Exists("/run/user/" + uid))
        {
            a.AddRange(["--tmpfs", "/run/user/" + uid, "--remount-ro", "/run/user/" + uid]);
        }

        a.AddRange(["--tmpfs", Home, "--ro-bind", Home + "/.gitconfig", Home + "/.gitconfig", "--remount-ro", Home, "--tmpfs", passwordDir, "--remount-ro", passwordDir]);
        a.AddRange(["--unsetenv", "OPENCODE_PASSWORD", "--unsetenv", "OPENCODE_SERVER_PASSWORD", "--unsetenv", "XDG_RUNTIME_DIR", "--unsetenv", "DBUS_SESSION_BUS_ADDRESS"]);
        a.AddRange(["--setenv", "HOME", paths.Home, "--setenv", "TMPDIR", "/tmp", "--setenv", "XDG_CONFIG_HOME", paths.Home + "/.config"]);
        a.AddRange(["--setenv", "XDG_DATA_HOME", paths.Home + "/.local/share", "--setenv", "XDG_STATE_HOME", paths.Home + "/.local/state"]);
        a.AddRange(["--setenv", "XDG_CACHE_HOME", paths.Home + "/.cache", "--", FloorV2.InnerShell, "-c"]);
        return string.Join(' ', a);
    }

    private static JsonObject Rule(string action, string resource, string effect) =>
        new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };

    /// <summary>
    /// The fixture the runner reads: the paths, the guard files and the named floors (bash: a few allowed commands;
    /// bypass: every command, with Glob and Grep; search: Glob and Grep only; noshell: Read and Edit), plus
    /// <paramref name="extra"/>'s members.
    /// </summary>
    public JsonObject Fixture(JsonObject? extra = null)
    {
        JsonObject floors = new()
        {
            ["bash"] = Floor(["Read", "Edit", "Write", "Bash"], ["Bash(echo:*)", "Bash(ls:*)", "Bash(cat:*)", "Bash(true)", "Bash(git status:*)"]),
            ["bypass"] = Floor(["Read", "Edit", "Write", "Bash", "Glob", "Grep"], [], "bypassPermissions"),
            ["search"] = Floor(["Read", "Glob", "Grep"], []),
            ["noshell"] = Floor(["Read", "Edit"], []),
        };
        JsonObject fixture = new()
        {
            ["home"] = Home,
            ["worktree"] = Worktree,
            ["runDir"] = RunDir,
            ["passwordFile"] = PasswordFile,
            ["guard"] = Path.Combine(Home, "plugins", V2WorkerChecks.GuardName, "index.ts"),
            ["otherGuard"] = Path.Combine(OtherHome, "plugins", V2WorkerChecks.GuardName, "index.ts"),
            ["floors"] = floors,
        };
        foreach ((string key, JsonNode? value) in extra ?? [])
        {
            fixture[key] = value?.DeepClone();
        }

        return fixture;
    }

    /// <summary>
    /// Runs the runner on <paramref name="fixture"/>: every case line, by name (node must exit 0).
    /// </summary>
    public async Task<Dictionary<string, (bool Ok, string? Message)>> RunAsync(JsonObject fixture)
    {
        string file = Path.Combine(_dirs.Create("lw-guard-fx"), "fixture.json");
        await File.WriteAllTextAsync(file, fixture.ToJsonString(), TestContext.Current.CancellationToken);
        string runner = Path.Combine(RepoRoot(), "tests", "LeanWorker.Tests", "guard", "guard-runner.ts");
        ProcessStartInfo psi = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in (string[])["--experimental-strip-types", "--no-warnings", runner, file])
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["SHELL"] = "/bin/bash";
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("could not start node");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await p.WaitForExitAsync(TestContext.Current.CancellationToken);
        string output = await stdout;
        Assert.True(p.ExitCode is 0, "the guard runner exited " + p.ExitCode.ToString(CultureInfo.InvariantCulture) + "\n" + await stderr + "\n" + output);
        Dictionary<string, (bool Ok, string? Message)> results = new(StringComparer.Ordinal);
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            string name = doc.RootElement.GetProperty("name").GetString()!;
            string? message = doc.RootElement.TryGetProperty("message", out JsonElement m) && m.ValueKind is JsonValueKind.String ? m.GetString() : null;
            Assert.False(results.ContainsKey(name), "the case " + name + " ran twice");
            results[name] = (doc.RootElement.GetProperty("ok").GetBoolean(), message);
        }

        return results;
    }

    /// <summary>
    /// Fails with every case that did not pass.
    /// </summary>
    public static void AssertAllPassed(Dictionary<string, (bool Ok, string? Message)> results, int atLeast)
    {
        string[] failed = [.. results.Where(r => !r.Value.Ok).Select(r => r.Key + ": " + r.Value.Message)];
        Assert.True(failed.Length is 0, failed.Length.ToString(CultureInfo.InvariantCulture) + " of " + results.Count.ToString(CultureInfo.InvariantCulture) + " guard cases failed:\n" + string.Join('\n', failed));
        Assert.True(results.Count >= atLeast, "only " + results.Count.ToString(CultureInfo.InvariantCulture) + " guard cases ran");
    }
}
