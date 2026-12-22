using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The parts of V3 and S1 that read this process's environment: <c>opencode2 check</c> on the host
/// (<see cref="Opencode2Command.CheckForHost"/>) finds runtime.json through <c>LEAN_WORKER_CONFIG_DIR</c> and refuses a
/// <c>--home</c> that is not runtime.json's v2 home; <see cref="V2Home.Environment"/> and the unit never pass on a
/// config override, password or injection variable the caller has. runtime.json, the v2 home and every variable are
/// the test's own (temp folders; the passwd home is only read, never written). Process-global.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class Opencode2HostEnvironmentTests : IDisposable
{
    private readonly Opencode2Rig _rig = new();

    public void Dispose() => _rig.Dispose();

    private void WriteRuntimeJson(string home)
    {
        string json = "{\"schema\":1,\"opencode2\":{\"url\":\"http://127.0.0.1:4296\",\"home\":\"" + home + "\",\"passwordFile\":\"" + _rig.PasswordFile + "\"}}";
        File.WriteAllText(Path.Combine(_rig.ConfigDirectory, RuntimeConfig.FileName), json);
    }

    private EnvScope ConfigScope() => new((ConfigDir.OverrideVariable, _rig.ConfigDirectory));

    [Fact]
    public async Task Check_on_the_host_refuses_a_home_that_is_not_runtime_jsonsAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string other = Directory.CreateDirectory(Path.Combine(_rig.Base, "other")).FullName;
        using EnvScope scope = ConfigScope();

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(other));

        Assert.Contains("--home " + other + " (real path " + other + ") is not runtime.json's v2 home " + _rig.Home, ex.Message, StringComparison.Ordinal);
        Assert.Contains("regenerate it with LeanWorker opencode2 unit", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_on_the_host_with_runtime_jsons_home_goes_on_to_the_shipped_listAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string link = Path.Combine(_rig.Base, "home-link");
        _ = Directory.CreateSymbolicLink(link, _rig.Home);
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, "plugins", "not-pinned"));
        using EnvScope scope = ConfigScope();

        // The same real path, spelled directly or through a link, passes the home compare. The shipped list accepts the
        // rig's version 2.4.2 (with its two pinned plugin folders), so the check does not stop at V1: it goes on to the
        // V3 walk, which refuses the plugin folder the shipped entry does not pin, naming the shipped list.
        foreach (string home in (string[])[_rig.Home, link])
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(home));
            Assert.DoesNotContain("does not accept (V1)", ex.Message, StringComparison.Ordinal);
            Assert.Contains(_rig.Home + "/plugins/not-pinned exists: " + _rig.Home + "/plugins may hold only the plugin folders opencode-versions.json pins for version 2.4.2 (lean-worker-guard, lean-worker-reload; V3)", ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("--home", "")]
    [InlineData("--home")]
    [InlineData("--sweep")]
    [InlineData("--home", "/x", "--bogus")]
    [InlineData("--sweep", "--home", "/x")]
    public async Task The_check_command_with_a_missing_or_empty_home_or_unknown_argument_is_a_usage_errorAsync(params string[] rest)
    {
        bool ran = false;
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["check", .. rest], output, error, check: _ => { ran = true; return "2.4.2"; }, sweep: _ => { ran = true; return "swept"; });

        Assert.Equal(2, code);
        Assert.Contains("Usage: LeanWorker opencode2 check --home <v2 home> [--sweep]", error.ToString(), StringComparison.Ordinal);
        Assert.False(ran);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task The_check_command_with_sweep_sweeps_first_then_checks_the_same_homeAsync()
    {
        List<string> calls = [];
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["check", "--home", "/h", "--sweep"], output, error,
            check: h => { calls.Add("check " + h); return "2.4.2"; }, sweep: h => { calls.Add("sweep " + h); return "swept-line"; });

        Assert.Equal(0, code);
        Assert.Equal(["sweep /h", "check /h"], calls, StringComparer.Ordinal);
        Assert.Equal("swept-line\nopencode2 check: the v2 home and its global config pass for version 2.4.2 (V3)\n", output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task The_check_command_without_sweep_does_not_sweepAsync()
    {
        bool swept = false;
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["check", "--home", "/h"], output, error, check: _ => "2.4.2", sweep: _ => { swept = true; return "x"; });

        Assert.Equal(0, code);
        Assert.False(swept);
    }

    [Fact]
    public async Task Sweep_on_the_host_moves_tool_scratch_folders_out_of_the_home_and_never_deletesAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        string goBuild = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "go-build")).FullName;
        await File.WriteAllTextAsync(Path.Combine(goBuild, "sentinel"), "x", TestContext.Current.CancellationToken);
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".config", "uv"));
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".dotnet"));
        await File.WriteAllTextAsync(Path.Combine(_rig.Home, ".config", "go"), "a file, not a folder", TestContext.Current.CancellationToken);
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        string line = Opencode2Command.SweepForHost(_rig.Home);

        Assert.False(Directory.Exists(goBuild));
        Assert.False(Directory.Exists(Path.Combine(_rig.Home, ".config", "uv")));
        Assert.False(Directory.Exists(Path.Combine(_rig.Home, ".dotnet")));
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(scratch, "swept", ".cache", "go-build", "sentinel"), TestContext.Current.CancellationToken));
        Assert.True(Directory.Exists(Path.Combine(scratch, "swept", ".config", "uv")));
        Assert.True(Directory.Exists(Path.Combine(scratch, "swept", "home", ".dotnet")));
        Assert.True(File.Exists(Path.Combine(_rig.Home, ".config", "go")));
        Assert.Contains("kept in the home: .config/go (not a folder, left in place)", line, StringComparison.Ordinal);
        Assert.Contains("into " + scratch, line, StringComparison.Ordinal);
        Assert.Contains("(nothing deleted; the check follows)", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sweep_moves_the_493_families_to_the_same_destinations_and_keeps_the_claude_state_fileAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".aspnet"));
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".claude"));
        await File.WriteAllTextAsync(Path.Combine(_rig.Home, ".claude.json"), "{}", TestContext.Current.CancellationToken);
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".config", "incus"));
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "gh"));
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "incus"));
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        string line = Opencode2Command.SweepForHost(_rig.Home);

        // The same destinations and preservation as the older families: moved (never deleted) into
        // swept/<home|.config|.cache>/<name> under the scratch root.
        int from = line.IndexOf("moved ", StringComparison.Ordinal) + "moved ".Length;
        int to = line.IndexOf(" into ", StringComparison.Ordinal);
        string[] moved = line[from..to].Split(", ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([".cache/gh", ".cache/incus", ".config/incus", "home/.aspnet", "home/.claude"], moved.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach ((string origin, string name) in new[] { ("home", ".aspnet"), ("home", ".claude"), (".config", "incus"), (".cache", "gh"), (".cache", "incus") })
        {
            Assert.True(Directory.Exists(Path.Combine(scratch, "swept", origin, name)), origin + "/" + name + " is preserved under the scratch root");
            string inHome = origin is "home" ? Path.Combine(_rig.Home, name) : Path.Combine(_rig.Home, origin, name);
            Assert.False(Directory.Exists(inHome), origin + "/" + name + " is out of the home");
        }

        // The root tool-scratch FILE is not a folder: named and left in place (the check tolerates it there).
        Assert.Contains("home/.claude.json (not a folder, left in place)", line, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_rig.Home, ".claude.json")));
        Assert.Contains("kept in the home: home/.claude.json (not a folder, left in place)", line, StringComparison.Ordinal);
        Assert.Contains("(nothing deleted; the check follows)", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sweep_keeps_a_new_family_when_its_destination_is_occupied_and_the_check_still_passesAsync()
    {
        // #493's review: the "already swept, left in place" branch had no test hit — pre-create the destination,
        // run the sweep, and the check still passes on the kept folder (the check-after-sweep invariant for the
        // occupied case).
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".claude"));
        _ = Directory.CreateDirectory(Path.Combine(scratch, "swept", "home", ".claude"));
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        string line = Opencode2Command.SweepForHost(_rig.Home);

        Assert.Contains("home/.claude (already swept, left in place)", line, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(_rig.Home, ".claude")), "the kept folder stays in the home");

        // The check (no sweep) tolerates the family folder at the root — the invariant holds in the occupied
        // state too.
        await using StringWriter output = new();
        await using StringWriter error = new();
        int code = await Opencode2Command.RunAsync(["check", "--home", _rig.Home], output, error);

        Assert.Equal(0, code);
        Assert.Contains("the v2 home and its global config pass for version 2.4.2 (V3)", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task The_sweep_moves_a_config_gh_family_folder_tooAsync()
    {
        // #493's review: the family-level tolerance means .config/gh is tolerated and swept like .cache/gh —
        // pin the .config root's move for a NEW family (the writer's row pinned .config/incus).
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".config", "gh"));
        await File.WriteAllTextAsync(Path.Combine(_rig.Home, ".config", "gh", "hosts"), "[hosts]", TestContext.Current.CancellationToken);
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        string line = Opencode2Command.SweepForHost(_rig.Home);

        Assert.Contains(".config/gh", line, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(scratch, "swept", ".config", "gh", "hosts")), ".config/gh is preserved with its content under the scratch root");
        Assert.False(Directory.Exists(Path.Combine(_rig.Home, ".config", "gh")), ".config/gh is out of the home");

        await using StringWriter output = new();
        await using StringWriter error = new();
        int code = await Opencode2Command.RunAsync(["check", "--home", _rig.Home], output, error);

        Assert.Equal(0, code);
        Assert.Contains("the v2 home and its global config pass for version 2.4.2 (V3)", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task Check_with_sweep_passes_on_a_home_holding_the_493_debrisAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".aspnet"));
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".claude"));
        await File.WriteAllTextAsync(Path.Combine(_rig.Home, ".claude.json"), "{}", TestContext.Current.CancellationToken);
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".config", "incus"));
        _ = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "gh"));
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, Path.Combine(_rig.Base, "swept-scratch")));
        await using StringWriter output = new();
        await using StringWriter error = new();

        // The overnight #493 outage, end to end: the debris no longer fails the check (the tolerance is the
        // fix), the sweep command moves what it can move out — the tolerated file stays — and both forms pass.
        string version = Opencode2Command.CheckForHost(_rig.Home);
        Assert.Equal("2.4.2", version);

        int code = await Opencode2Command.RunAsync(["check", "--home", _rig.Home, "--sweep"], output, error);

        Assert.Equal(0, code);
        Assert.Contains("the v2 home and its global config pass for version 2.4.2 (V3)", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("home/.aspnet", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("kept in the home: home/.claude.json (not a folder, left in place)", output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_rig.Home, ".claude.json")));
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task Sweep_moves_the_old_caches_even_when_the_units_own_folders_already_exist_in_the_scratch_rootAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        foreach (string unitFolder in new[] { "go-build", "uv-cache", "go-mod", "uv-python" })
        {
            _ = Directory.CreateDirectory(Path.Combine(scratch, unitFolder));
        }

        foreach (string old in new[] { "go-build", "uv-cache" })
        {
            string folder = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", old)).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "old"), old, TestContext.Current.CancellationToken);
        }

        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        string line = Opencode2Command.SweepForHost(_rig.Home);

        Assert.False(Directory.Exists(Path.Combine(_rig.Home, ".cache", "go-build")));
        Assert.False(Directory.Exists(Path.Combine(_rig.Home, ".cache", "uv-cache")));
        Assert.Equal("go-build", await File.ReadAllTextAsync(Path.Combine(scratch, "swept", ".cache", "go-build", "old"), TestContext.Current.CancellationToken));
        Assert.Equal("uv-cache", await File.ReadAllTextAsync(Path.Combine(scratch, "swept", ".cache", "uv-cache", "old"), TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(scratch, "go-build")));
        Assert.DoesNotContain("kept in the home", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sweep_keeps_uv_and_go_build_from_both_parents_apartAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        foreach (string parent in new[] { ".config", ".cache" })
        {
            foreach (string name in new[] { "uv", "go-build" })
            {
                string folder = Directory.CreateDirectory(Path.Combine(_rig.Home, parent, name)).FullName;
                await File.WriteAllTextAsync(Path.Combine(folder, "origin"), parent, TestContext.Current.CancellationToken);
            }
        }

        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        string line = Opencode2Command.SweepForHost(_rig.Home);

        foreach (string parent in new[] { ".config", ".cache" })
        {
            foreach (string name in new[] { "uv", "go-build" })
            {
                Assert.False(Directory.Exists(Path.Combine(_rig.Home, parent, name)));
                Assert.Equal(parent, await File.ReadAllTextAsync(Path.Combine(scratch, "swept", parent, name, "origin"), TestContext.Current.CancellationToken));
            }
        }

        Assert.DoesNotContain("kept in the home", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sweep_refuses_a_scratch_root_inside_the_v2_home_and_moves_nothingAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string goBuild = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "go-build")).FullName;
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, Path.Combine(_rig.Home, "scratch")));

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.SweepForHost(_rig.Home));

        Assert.Contains("is inside the v2 home", ex.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(goBuild));
        Assert.False(Directory.Exists(Path.Combine(_rig.Home, "scratch")));
    }

    [Theory]
    [InlineData("swept")]
    [InlineData("swept/.cache")]
    public async Task Sweep_refuses_a_pre_planted_link_on_the_destination_path_and_moves_nothingAsync(string linkPath)
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string scratch = Path.Combine(_rig.Base, "swept-scratch");
        string goBuild = Directory.CreateDirectory(Path.Combine(_rig.Home, ".cache", "go-build")).FullName;
        await File.WriteAllTextAsync(Path.Combine(goBuild, "sentinel"), "x", TestContext.Current.CancellationToken);
        string outside = Directory.CreateDirectory(Path.Combine(_rig.Base, "outside")).FullName;
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(scratch, linkPath))!);
        _ = Directory.CreateSymbolicLink(Path.Combine(scratch, linkPath), outside);
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, scratch));

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.SweepForHost(_rig.Home));

        Assert.Contains("is not under the tool-scratch root " + scratch, ex.Message, StringComparison.Ordinal);
        Assert.Contains("nothing is moved through a link", ex.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(goBuild), "the entry stays in the home");
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(goBuild, "sentinel"), TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside, "go-build", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Sweep_on_the_host_refuses_a_home_that_is_not_runtime_jsonsAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        string other = Directory.CreateDirectory(Path.Combine(_rig.Base, "other")).FullName;
        using EnvScope scope = new((ConfigDir.OverrideVariable, _rig.ConfigDirectory), (ToolScratch.Variable, Path.Combine(_rig.Base, "swept-scratch")));

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.SweepForHost(other));

        Assert.Contains("is not runtime.json's v2 home", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_rig.Base, "swept-scratch")));
    }

    [Fact]
    public async Task The_check_command_without_a_seam_exits_2_on_the_hostAsync()
    {
        _ = await _rig.RunAsync();
        WriteRuntimeJson(_rig.Home);
        using EnvScope scope = ConfigScope();
        await using StringWriter output = new();
        await using StringWriter error = new();

        int code = await Opencode2Command.RunAsync(["check", "--home", Path.Combine(_rig.Base, "other")], output, error);

        Assert.Equal(2, code);
        Assert.Contains("is not runtime.json's v2 home", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("relative/home")]
    [InlineData("./v2")]
    public void Check_on_the_host_refuses_a_relative_home(string home)
    {
        using EnvScope scope = ConfigScope();

        Assert.Contains("--home must be an absolute path", Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(home)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_on_the_host_without_an_opencode2_block_is_refused()
    {
        File.WriteAllText(Path.Combine(_rig.ConfigDirectory, RuntimeConfig.FileName), "{\"schema\":1}");
        using EnvScope scope = ConfigScope();

        Assert.Contains("needs the opencode2 block", Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(_rig.Home)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_on_the_host_ignores_HOME_and_XDG_CONFIG_HOME_pointing_elsewhere()
    {
        // The unit runs the check with HOME and XDG_* inside the v2 home: a runtime.json planted there is not read.
        WriteRuntimeJson(_rig.Home);
        string planted = Directory.CreateDirectory(Path.Combine(_rig.Base, "planted", "lean-worker")).FullName;
        File.WriteAllText(Path.Combine(planted, RuntimeConfig.FileName), "{\"schema\":1}");
        using EnvScope scope = new(
            (ConfigDir.OverrideVariable, _rig.ConfigDirectory), ("HOME", Path.Combine(_rig.Base, "planted")), ("XDG_CONFIG_HOME", Path.Combine(_rig.Base, "planted")));

        LaunchException ex = Assert.Throws<LaunchException>(() => Opencode2Command.CheckForHost(Path.Combine(_rig.Base, "elsewhere")));

        Assert.Contains("is not runtime.json's v2 home " + _rig.Home, ex.Message, StringComparison.Ordinal);
    }

    // ---- the environment a v2 process gets (V3, S1) ----

    /// <summary>
    /// The cleared variables this test process may set while other test classes run in parallel: not the git, loader
    /// and .NET ones, which would change the git and dotnet processes those tests start.
    /// </summary>
    private static (string Name, string? Value)[] Injected()
    {
        return
        [
            .. V2Home.ClearedVariables
                .Where(v => !v.StartsWith("GIT_", StringComparison.Ordinal) && !v.StartsWith("LD_", StringComparison.Ordinal)
                            && !v.StartsWith("DOTNET_", StringComparison.Ordinal) && v is not "SSH_ASKPASS")
                .Select(v => (v, (string?)"/tmp/injected")),
        ];
    }

    [Fact]
    public void The_v2_environment_carries_none_of_the_cleared_variables_the_caller_has()
    {
        using EnvScope scope = new(Injected());
        Assert.Contains(Injected(), v => v.Name is "OPENCODE_CONFIG");
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);

        IReadOnlyDictionary<string, string> env = home.Environment();

        Assert.DoesNotContain(env.Keys, k => V2Home.ClearedVariables.Contains(k, StringComparer.Ordinal));
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("OPENCODE_CONFIG", StringComparison.Ordinal) || k.Contains("PASSWORD", StringComparison.Ordinal));
        Assert.DoesNotContain(env.Values, v => v.Contains("injected", StringComparison.Ordinal));
        foreach ((string name, string value) in V2Home.ProjectConfigSwitches.Concat(V2Home.CodeLoadSwitches))
        {
            Assert.Equal(value, env[name]);
        }

        Assert.Equal(_rig.Home + "/.gitconfig", env[V2Home.GitConfigGlobalVariable]);
    }

    [Fact]
    public void The_unit_carries_none_of_the_cleared_variables_the_caller_has()
    {
        using EnvScope scope = new(Injected());
        V2Home home = V2Home.Create(_rig.Home, _rig.V1Folders);

        string text = UnitText.Build(home, _rig.ConfigDirectory, Path.Combine(_rig.Base, "LeanWorker"), Path.Combine(_rig.RealHome, ".nuget", "packages"), Path.Combine(_rig.Base, "tool-scratch"));

        Assert.DoesNotContain("injected", text, StringComparison.Ordinal);
        foreach (string name in V2Home.ClearedVariables)
        {
            Assert.DoesNotContain("Environment=" + name + "=", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_cleared_variables_are_the_reviewed_list()
    {
        Assert.Equal(
            [
                "OPENCODE_CONFIG", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG_CONTENT", "OPENCODE_PERMISSION", "OPENCODE_SERVER_USERNAME",
                "OPENCODE_PASSWORD", "OPENCODE_SERVER_PASSWORD",
                "NODE_PATH", "NODE_OPTIONS", "BUN_OPTIONS", "BUN_INSTALL", "BUN_CONFIG_REGISTRY", "BUN_CONFIG_NO_VERIFY", "NPM_CONFIG_REGISTRY",
                "npm_config_registry", "BUN_INSTALL_CACHE_DIR", "BUN_INSTALL_GLOBAL_DIR", "BUN_CONFIG_TOKEN", "NPM_CONFIG_TOKEN",
                "GIT_CONFIG_PARAMETERS", "GIT_EXEC_PATH", "GIT_SSH_COMMAND", "GIT_SSH", "GIT_ASKPASS", "SSH_ASKPASS",
                "GIT_PROXY_COMMAND", "GIT_EXTERNAL_DIFF", "GIT_TEMPLATE_DIR", "GIT_DIR", "GIT_WORK_TREE", "GIT_OBJECT_DIRECTORY",
                "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE",
                "LD_PRELOAD", "LD_LIBRARY_PATH", "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS",
            ],
            V2Home.ClearedVariables,
            StringComparer.Ordinal);

        // Set instead of cleared: GIT_CONFIG_GLOBAL and GIT_CONFIG_COUNT (review 4 m4).
        Assert.DoesNotContain(V2Home.GitConfigGlobalVariable, V2Home.ClearedVariables, StringComparer.Ordinal);
        Assert.DoesNotContain("GIT_CONFIG_COUNT", V2Home.ClearedVariables, StringComparer.Ordinal);
    }
}
