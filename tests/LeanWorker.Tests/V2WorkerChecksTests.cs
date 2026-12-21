using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-05 (spec P2, 8a; plan section 9, D16 enforced, fail closed): the v2 worker launch checks of
/// <see cref="V2WorkerChecks"/>: the guard pin; D16 item 1 (no <c>.opencode/plugin</c> or <c>plugins</c> of any type in
/// the directory or a folder up to its git root); the bwrap ownership chain (<c>/</c>, <c>/usr</c>, <c>/usr/bin</c>,
/// the file; m7); D16 item 2 (<c>GET /api/plugin</c>: only built-in and pinned local plugins, the guard active, the
/// empty-list wait, the location answered for; m4, M1); and N2's submodule refusal.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class V2WorkerChecksTests : IDisposable
{
    private readonly TempDirs _dirs = new();
    private readonly string _home;

    public V2WorkerChecksTests() => _home = ResolvedPath.Of(_dirs.Create("lw-v2c-home"));

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private V2Home Home() => V2Home.Create(_home, []);

    private static OpencodeVersion Entry(params string[] pinned)
    {
        Dictionary<string, string> plugins = new(StringComparer.Ordinal);
        foreach (string name in pinned)
        {
            plugins[name] = "sha256-x";
        }

        return new OpencodeVersion("2.4.2", string.Empty, string.Empty, string.Empty, plugins);
    }

    private static JsonObject Plugin(string type, string? path = null, string? status = "active")
    {
        JsonObject source = new() { ["type"] = type };
        if (path is not null)
        {
            source["path"] = path;
        }

        JsonObject plugin = new() { ["name"] = "p", ["source"] = source };
        if (status is not null)
        {
            plugin["state"] = new JsonObject { ["status"] = status };
        }

        return plugin;
    }

    private string Pinned(string name) => Path.Combine(_home, "plugins", name);

    private JsonObject Guard(string status = "active") => Plugin("local", Pinned(V2WorkerChecks.GuardName), status);

    private static V2Connection Connection(FakeV2Server server) =>
        V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", server);

    // ---- the guard pin ----

    [Fact]
    public void An_entry_pinning_the_guard_passes_and_one_without_it_is_refused()
    {
        V2WorkerChecks.RequireGuardPin(Entry(V2WorkerChecks.GuardName));
        V2WorkerChecks.RequireGuardPin(Entry("probe", V2WorkerChecks.GuardName));

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RequireGuardPin(Entry("probe")));

        Assert.Contains("does not pin lean-worker-guard for version 2.4.2", ex.Message, StringComparison.Ordinal);
        Assert.Equal("lean-worker-guard", V2WorkerChecks.GuardName);
    }

    [Fact]
    public void The_guard_ships_with_a_package_json_and_its_main()
    {
        IReadOnlyList<PluginFile> files = Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.GuardName);

        Assert.Equal(["index.ts", "package.json"], files.Select(f => f.RelativePath).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        JsonNode package = JsonNode.Parse(files.Single(f => f.RelativePath is "package.json").Content)!;
        Assert.Equal("index.ts", package["main"]!.GetValue<string>());
        Assert.StartsWith("sha256-", V2Fixture.GuardHash, StringComparison.Ordinal);
    }

    // ---- D16 item 1 ----

    public static TheoryData<string, string> PluginFolderKinds()
    {
        TheoryData<string, string> data = [];
        foreach (string name in (string[])["plugin", "plugins"])
        {
            foreach (string kind in (string[])["folder", "file", "link", "dangling"])
            {
                data.Add(name, kind);
            }
        }

        return data;
    }

    private void MakePluginEntry(string folder, string name, string kind)
    {
        string path = Path.Combine(folder, ".opencode", name);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        switch (kind)
        {
            case "folder":
                {
                    _ = Directory.CreateDirectory(path);
                    break;
                }

            case "file":
                {
                    File.WriteAllText(path, "x");
                    break;
                }

            case "link":
                {
                    _ = Directory.CreateSymbolicLink(path, _dirs.Create("lw-v2c-target"));
                    break;
                }

            default:
                {
                    _ = File.CreateSymbolicLink(path, Path.Combine(folder, "not-there"));
                    break;
                }
        }
    }

    [Theory]
    [MemberData(nameof(PluginFolderKinds))]
    public void A_project_plugin_entry_of_any_type_in_the_directory_is_refused(string name, string kind)
    {
        string dir = _dirs.Create("lw-v2c-d16");
        MakePluginEntry(dir, name, kind);

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(dir));

        Assert.Contains(Path.Combine(dir, ".opencode", name) + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plugin")]
    [InlineData("plugins")]
    public void A_project_plugin_folder_up_to_and_at_the_git_root_is_refused(string name)
    {
        string repo = _dirs.Create("lw-v2c-repo");
        RealGit(repo);
        string deep = Directory.CreateDirectory(Path.Combine(repo, "a", "b")).FullName;
        MakePluginEntry(repo, name, "folder");

        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(deep));
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(Path.Combine(repo, "a")));
    }

    [Fact]
    public void A_gitdir_file_naming_no_repository_does_not_stop_the_climb()
    {
        // #240: `gitdir: /x` names nothing holding HEAD+objects+refs (git rev-parse would say not a repository), so
        // the climb continues and the plugin folder above the file is refused from below.
        string repo = _dirs.Create("lw-v2c-mid");
        File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: /x\n");
        string deep = Directory.CreateDirectory(Path.Combine(repo, "a", "b")).FullName;
        MakePluginEntry(Path.Combine(repo, "a"), "plugin", "folder");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(deep));

        Assert.Contains(Path.Combine(repo, "a", ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_gitdir_file_naming_a_full_repository_stops_the_climb()
    {
        // #240: a .git FILE naming a folder that holds the full repository shape (HEAD+objects+refs) is a real git
        // root: the plugin folder above it is not looked at. (The worktree shape — objects via commondir — has its
        // own row below.)
        string repo = _dirs.Create("lw-v2c-gitfile-repo");
        RealGit(repo);
        string above = _dirs.Create("lw-v2c-gitfile-above");
        MakePluginEntry(above, "plugin", "folder");
        string wt = Directory.CreateDirectory(Path.Combine(above, "wt")).FullName;
        File.WriteAllText(Path.Combine(wt, ".git"), "gitdir: " + Path.Combine(repo, ".git") + "\n");

        V2WorkerChecks.RefuseProjectPlugins(wt);
    }

    [Fact]
    public void A_linked_worktrees_gitdir_stops_the_climb()
    {
        // #240's review: a real worktree's gitdir holds a ref HEAD and refs but its objects live in the common dir
        // (the commondir file names it) — exactly the layout .git/worktrees/<name> has. It IS the root rev-parse
        // answers for: the worktree root stops the climb, a plugin above it is not looked at.
        string common = _dirs.Create("lw-v2c-wt-common");
        RealGit(common);
        string above = _dirs.Create("lw-v2c-wt-above");
        MakePluginEntry(above, "plugin", "folder");
        string wtGit = Directory.CreateDirectory(Path.Combine(above, "wt", ".git")).FullName;
        File.WriteAllText(Path.Combine(wtGit, "HEAD"), "ref: refs/heads/main\n");
        _ = Directory.CreateDirectory(Path.Combine(wtGit, "refs", "heads"));
        File.WriteAllText(Path.Combine(wtGit, "commondir"), Path.Combine(common, ".git") + "\n");

        V2WorkerChecks.RefuseProjectPlugins(Path.Combine(above, "wt"));
    }

    [Fact]
    public void An_empty_head_is_no_git_root()
    {
        // #240's review: git's validate_headref wants a ref or a hex sha — an empty HEAD file is no mark, same as
        // for git: the climb continues past it and the plugin folder above is refused.
        string above = _dirs.Create("lw-v2c-emptyhead-above");
        MakePluginEntry(above, "plugin", "folder");
        string repo = Directory.CreateDirectory(Path.Combine(above, "repo")).FullName;
        string dotGit = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
        File.WriteAllText(Path.Combine(dotGit, "HEAD"), string.Empty);
        _ = Directory.CreateDirectory(Path.Combine(dotGit, "objects"));
        _ = Directory.CreateDirectory(Path.Combine(dotGit, "refs"));
        string deep = Directory.CreateDirectory(Path.Combine(repo, "a")).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(deep));

        Assert.Contains(Path.Combine(above, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relative_gitdir_target_stops_the_climb()
    {
        // #240's review: a gitdir file may name its target RELATIVELY (against the .git file's own folder) — git's
        // read_gitfile rule; the resolution lands on the real repository and the climb stops there, so the plugin
        // planted ABOVE is not looked at.
        string above = _dirs.Create("lw-v2c-relgit-above");
        MakePluginEntry(above, "plugin", "folder");
        string top = Directory.CreateDirectory(Path.Combine(above, "top")).FullName;
        string real = Directory.CreateDirectory(Path.Combine(top, "realrepo")).FullName;
        RealGit(real);
        string repo = Directory.CreateDirectory(Path.Combine(top, "repo")).FullName;
        File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: ../realrepo/.git\n");

        V2WorkerChecks.RefuseProjectPlugins(repo);
    }

    [Fact]
    public void A_gitdir_file_naming_an_unreadable_folder_does_not_stop_the_climb()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process from examining");
        // #240's review: a gitdir file whose target cannot be examined is no root — the climb continues (fail
        // closed) and the plugin folder above is refused.
        string above = _dirs.Create("lw-v2c-lockedtarget-above");
        MakePluginEntry(above, "plugin", "folder");
        string repo = Directory.CreateDirectory(Path.Combine(above, "repo")).FullName;
        string realGit = Directory.CreateDirectory(Path.Combine(above, "realgit")).FullName;
        File.WriteAllText(Path.Combine(realGit, "HEAD"), "ref: refs/heads/main\n");
        _ = Directory.CreateDirectory(Path.Combine(realGit, "objects"));
        _ = Directory.CreateDirectory(Path.Combine(realGit, "refs"));
        string wt = Directory.CreateDirectory(Path.Combine(repo, "wt")).FullName;
        File.WriteAllText(Path.Combine(wt, ".git"), "gitdir: " + realGit + "\n");
        File.SetUnixFileMode(realGit, UnixFileMode.None);
        try
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(wt));

            Assert.Contains(Path.Combine(above, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(realGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void A_symlinked_git_does_not_stop_the_climb()
    {
        // #240's review: a .git SYMLINK is no root for the belt (lstat, no link followed) where git would follow
        // it — the deliberate fail-closed asymmetry: more folders checked, never fewer, so the plugin folder above
        // the symlink's folder is refused.
        string above = _dirs.Create("lw-v2c-symlink-above");
        MakePluginEntry(above, "plugin", "folder");
        string repo = _dirs.Create("lw-v2c-symlink-repo");
        RealGit(repo);
        string holder = Directory.CreateDirectory(Path.Combine(above, "proj")).FullName;
        _ = File.CreateSymbolicLink(Path.Combine(holder, ".git"), Path.Combine(repo, ".git"));
        string deep = Directory.CreateDirectory(Path.Combine(holder, "a")).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(deep));

        Assert.Contains(Path.Combine(above, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_above_the_git_root_is_not_looked_at()
    {
        string above = _dirs.Create("lw-v2c-above");
        MakePluginEntry(above, "plugin", "folder");
        string repo = Directory.CreateDirectory(Path.Combine(above, "repo")).FullName;
        RealGit(repo);

        V2WorkerChecks.RefuseProjectPlugins(repo);
        V2WorkerChecks.RefuseProjectPlugins(Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName);
    }

    /// <summary>
    /// A real git root for the climb (#240): a <c>.git</c> folder holding <c>HEAD</c>, <c>objects</c> and
    /// <c>refs</c> — what git init leaves, the folder <c>git rev-parse --show-toplevel</c> answers for.
    /// </summary>
    private static void RealGit(string folder)
    {
        string dotGit = Directory.CreateDirectory(Path.Combine(folder, ".git")).FullName;
        File.WriteAllText(Path.Combine(dotGit, "HEAD"), "ref: refs/heads/main\n");
        _ = Directory.CreateDirectory(Path.Combine(dotGit, "objects"));
        _ = Directory.CreateDirectory(Path.Combine(dotGit, "refs"));
    }

    // ---- #240: only a real git root stops the climb; without one it climbs to the file system root ----

    [Theory]
    [InlineData("plugin")]
    [InlineData("plugins")]
    public void A_parents_plugin_folder_above_an_empty_dot_git_inside_a_real_repository_is_refused(string name)
    {
        string repo = _dirs.Create("lw-v2c-emptyin");
        RealGit(repo);
        MakePluginEntry(repo, name, "folder");
        string wt = Directory.CreateDirectory(Path.Combine(repo, "a", "wt")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(wt, ".git"));

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(wt));

        Assert.Contains(Path.Combine(repo, ".opencode", name) + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_parents_plugin_folder_above_an_unreadable_dot_git_inside_a_real_repository_is_refused()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "running as root: chmod 000 does not stop a privileged process from listing");
        string repo = _dirs.Create("lw-v2c-lockedin");
        RealGit(repo);
        MakePluginEntry(repo, "plugin", "folder");
        string wt = Directory.CreateDirectory(Path.Combine(repo, "wt")).FullName;
        string dotGit = Directory.CreateDirectory(Path.Combine(wt, ".git")).FullName;
        File.WriteAllText(Path.Combine(dotGit, "HEAD"), "x\n");
        File.SetUnixFileMode(dotGit, UnixFileMode.None);
        try
        {
            LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(wt));

            Assert.Contains(Path.Combine(repo, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(dotGit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void A_real_git_root_above_an_empty_dot_git_still_bounds_the_climb()
    {
        string above = _dirs.Create("lw-v2c-bound");
        MakePluginEntry(above, "plugin", "folder");
        string repo = Directory.CreateDirectory(Path.Combine(above, "repo")).FullName;
        RealGit(repo);
        string wt = Directory.CreateDirectory(Path.Combine(repo, "wt")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(wt, ".git"));

        V2WorkerChecks.RefuseProjectPlugins(wt);
    }

    [Fact]
    public void A_non_empty_dot_git_without_head_does_not_stop_the_climb()
    {
        // #240, the unit-side pin of HX_V3_project_climb's invalid-git layout (2.4.2 measured to load the probe above
        // such a .git): entries but no HEAD is no repository; the climb continues to the plugin folder above.
        string above = _dirs.Create("lw-v2c-invalid");
        string top = Directory.CreateDirectory(Path.Combine(above, "top")).FullName;
        string mid = Directory.CreateDirectory(Path.Combine(top, "a")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(mid, "b")).FullName;
        string dotGit = Directory.CreateDirectory(Path.Combine(mid, ".git")).FullName;
        File.WriteAllText(Path.Combine(dotGit, "config"), "[core]\n\trepositoryformatversion = 0\n");
        File.WriteAllText(Path.Combine(dotGit, "description"), "not a repository: no HEAD\n");
        MakePluginEntry(top, "plugin", "folder");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(child));

        Assert.Contains(Path.Combine(top, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_dot_git_folders_do_not_stop_the_climb_it_reaches_a_plugin_above_them()
    {
        // #240: an empty .git (the sandbox mask's leftover shape) holds no HEAD, no objects, no refs; the climb
        // continues past both, and with no real git root up to the file system root (the temp root holds none) it
        // reaches the plugin folder above them (2.4.2 measured to load the probe there).
        string above = _dirs.Create("lw-v2c-fallback");
        string top = Directory.CreateDirectory(Path.Combine(above, "top")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(top, ".git"));
        string mid = Directory.CreateDirectory(Path.Combine(top, "mid")).FullName;
        _ = Directory.CreateDirectory(Path.Combine(mid, ".git"));
        string child = Directory.CreateDirectory(Path.Combine(mid, "child")).FullName;
        MakePluginEntry(above, "plugin", "folder");

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(child));

        Assert.Contains(Path.Combine(above, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_git_root_the_climb_reaches_a_plugin_folder_planted_above_the_directory()
    {
        // #240, climb to the file system root when no real git root bounds it (measured: 2.4.2 loads
        // ~/.opencode/plugin for a session deep under a non-git home, HX_V3_project_climb): the parent's plugin
        // folder is refused from the child too, not only from the parent itself.
        string parent = _dirs.Create("lw-v2c-nogit");
        MakePluginEntry(parent, "plugin", "folder");
        string child = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(child));

        Assert.Contains(Path.Combine(parent, ".opencode", "plugin") + " exists", ex.Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.RefuseProjectPlugins(parent));
    }

    [Theory]
    [InlineData(".opencode/agent")]
    [InlineData(".opencode/plugin.ts")]
    [InlineData(".opencode/Plugin")]
    [InlineData("opencode/plugin")]
    public void Other_names_pass(string relative)
    {
        string dir = _dirs.Create("lw-v2c-other");
        _ = Directory.CreateDirectory(Path.Combine(dir, relative));

        V2WorkerChecks.RefuseProjectPlugins(dir);
    }

    // ---- the bwrap ownership chain (m7) ----

    private static string? ChainProblem(string file)
    {
        MethodInfo chain = typeof(V2WorkerChecks).GetMethod("ChainProblem", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("V2WorkerChecks.ChainProblem is gone");
        return (string?)chain.Invoke(null, [file]);
    }

    [Fact]
    public void The_chain_of_the_real_bwrap_is_root_owned_slash_usr_and_usr_bin()
    {
        Assert.Null(ChainProblem(FloorV2.BwrapPath));
        Assert.Null(ChainProblem("/usr/bin/x-not-there"));
    }

    [Fact]
    public void A_folder_on_the_path_owned_by_the_user_is_refused()
    {
        string dir = _dirs.Create("lw-v2c-chain");

        string? problem = ChainProblem(Path.Combine(dir, "bwrap"));

        Assert.NotNull(problem);
        Assert.Contains(dir + " on the path to", problem, StringComparison.Ordinal);
        Assert.Contains("is not owned by root and writable only by root", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_link_on_the_path_is_refused()
    {
        string link = Path.Combine(_dirs.Create("lw-v2c-chainlink"), "bin");
        _ = Directory.CreateSymbolicLink(link, "/usr/bin");

        string? problem = ChainProblem(Path.Combine(link, "bwrap"));

        Assert.Contains(link + " on the path to", problem, StringComparison.Ordinal);
        Assert.Contains("is not a folder (a link or missing)", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_folder_on_the_path_is_refused() =>
        Assert.Contains("is not a folder (a link or missing)", ChainProblem("/usr/lw-not-there/bwrap"), StringComparison.Ordinal);

    [Fact]
    public void The_sandbox_runs_on_this_machine_or_says_why()
    {
        string? problem = V2WorkerChecks.SandboxProblem();

        if (File.Exists(FloorV2.BwrapPath))
        {
            Assert.True(problem?.Contains("cannot run a sandbox", StringComparison.Ordinal) is not false, problem);
        }
        else
        {
            Assert.Contains("install bubblewrap", problem, StringComparison.Ordinal);
        }
    }

    // ---- D16 item 2: the plugin list ----

    [Fact]
    public void The_guard_active_from_its_pinned_folder_passes_with_builtin_plugins_beside_it()
    {
        JsonArray list = [Plugin("builtin"), Guard(), Plugin("builtin", status: null)];

        V2WorkerChecks.CheckPluginList(list, Home(), Entry(V2WorkerChecks.GuardName));
    }

    [Fact]
    public void A_file_inside_a_pinned_folder_and_another_pinned_plugin_pass()
    {
        JsonArray list = [Plugin("local", Pinned(V2WorkerChecks.GuardName) + "/index.ts"), Plugin("local", Pinned("probe"))];

        V2WorkerChecks.CheckPluginList(list, Home(), Entry(V2WorkerChecks.GuardName, "probe"));
    }

    [Fact]
    public void An_empty_list_or_one_without_the_guard_is_refused()
    {
        Assert.Contains("does not list lean-worker-guard as an active plugin",
            Assert.Throws<LaunchException>(() => V2WorkerChecks.CheckPluginList([], Home(), Entry(V2WorkerChecks.GuardName))).Message, StringComparison.Ordinal);
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.CheckPluginList([Plugin("builtin"), Plugin("local", Pinned("probe"))], Home(), Entry(V2WorkerChecks.GuardName, "probe")));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("loading")]
    [InlineData(null)]
    public void A_pinned_plugin_not_active_is_refused(string? status)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() =>
            V2WorkerChecks.CheckPluginList([Plugin("local", Pinned(V2WorkerChecks.GuardName), status)], Home(), Entry(V2WorkerChecks.GuardName)));

        Assert.Contains("not active", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("package")]
    [InlineData("npm")]
    [InlineData("sdk")]
    [InlineData("Local")]
    [InlineData("")]
    public void Any_source_type_but_builtin_and_local_is_refused(string type)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() =>
            V2WorkerChecks.CheckPluginList([Guard(), Plugin(type, "/x")], Home(), Entry(V2WorkerChecks.GuardName)));

        Assert.Contains("which is neither built in nor a pinned local folder", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/tmp/evil")]
    [InlineData("<home>/plugins/lean-worker-guard-evil")]
    [InlineData("<home>/plugins")]
    [InlineData("<home>/plugins/other")]
    [InlineData("<wt>/.opencode/plugin/x.ts")]
    public void A_local_plugin_outside_the_pinned_folders_is_refused(string path)
    {
        string full = path.Replace("<home>", _home, StringComparison.Ordinal).Replace("<wt>", _dirs.Create("lw-v2c-wt"), StringComparison.Ordinal);

        LaunchException ex = Assert.Throws<LaunchException>(() =>
            V2WorkerChecks.CheckPluginList([Guard(), Plugin("local", full)], Home(), Entry(V2WorkerChecks.GuardName)));

        Assert.Contains("which is not a pinned plugin folder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relative_local_path_or_a_plugin_without_a_source_type_or_path_is_refused()
    {
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.CheckPluginList([Plugin("local", "plugins/lean-worker-guard")], Home(), Entry(V2WorkerChecks.GuardName)));
        _ = Assert.ThrowsAny<Exception>(() => V2WorkerChecks.CheckPluginList([Plugin("local")], Home(), Entry(V2WorkerChecks.GuardName)));
        _ = Assert.ThrowsAny<Exception>(() => V2WorkerChecks.CheckPluginList([new JsonObject { ["name"] = "x" }], Home(), Entry(V2WorkerChecks.GuardName)));
        _ = Assert.ThrowsAny<Exception>(() => V2WorkerChecks.CheckPluginList([JsonValue.Create("x")], Home(), Entry(V2WorkerChecks.GuardName)));
    }

    [Fact]
    public async Task An_empty_list_is_read_again_until_the_plugins_are_loadedAsync()
    {
        int reads = 0;
        using FakeV2Server server = new() { Plugins = _ => Interlocked.Increment(ref reads) < 3 ? [] : FakeV2Server.GuardListed(_home) };

        await V2WorkerChecks.CheckPluginsAsync(Connection(server), Home(), Entry(V2WorkerChecks.GuardName), Token);

        Assert.Equal(3, reads);
        Assert.All(server.Requests, r => Assert.Equal("GET /api/plugin", r.Method + " " + r.PathAndQuery));
    }

    [Fact]
    public async Task A_list_that_stays_empty_is_refused_after_the_waitAsync()
    {
        using FakeV2Server server = new() { Plugins = _ => [] };
        DateTimeOffset start = DateTimeOffset.UtcNow;

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await V2WorkerChecks.CheckPluginsAsync(Connection(server), Home(), Entry(V2WorkerChecks.GuardName), Token));

        Assert.Contains("does not list lean-worker-guard", ex.Message, StringComparison.Ordinal);
        Assert.True(DateTimeOffset.UtcNow - start >= V2WorkerChecks.PluginListWait - TimeSpan.FromSeconds(1));
        Assert.True(server.Requests.Count > 10);
    }

    // ---- the reload plugin (P3-12, spec R1): an orchestrator start needs it, a worker launch does not ----

    [Fact]
    public void An_entry_pinning_the_reload_plugin_passes_and_one_without_it_is_refused()
    {
        V2WorkerChecks.RequireReloadPin(Entry(V2WorkerChecks.ReloadName));
        V2WorkerChecks.RequireReloadPin(Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName));

        LaunchException ex = Assert.Throws<LaunchException>(() => V2WorkerChecks.RequireReloadPin(Entry(V2WorkerChecks.GuardName)));

        Assert.Equal("opencode-versions.json does not pin lean-worker-reload for version 2.4.2: without it no orchestrator session would be checked against its context line, steered to its handoff or blocked there (spec R1, R2), so no opencode 2 orchestrator starts", ex.Message);
        Assert.Equal("lean-worker-reload", V2WorkerChecks.ReloadName);
    }

    [Fact]
    public void The_reload_plugin_ships_with_a_package_json_and_its_main()
    {
        IReadOnlyList<PluginFile> files = Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.ReloadName);

        Assert.Equal(["index.ts", "package.json"], files.Select(f => f.RelativePath).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        JsonNode package = JsonNode.Parse(files.Single(f => f.RelativePath is "package.json").Content)!;
        Assert.Equal("index.ts", package["main"]!.GetValue<string>());
        Assert.Equal("module", package["type"]!.GetValue<string>());
        Assert.StartsWith("sha256-", V2Fixture.ReloadHash, StringComparison.Ordinal);
        Assert.NotEqual(V2Fixture.GuardHash, V2Fixture.ReloadHash, StringComparer.Ordinal);
    }

    [Fact]
    public void A_worker_list_needs_only_the_guard_and_an_orchestrator_list_needs_the_reload_plugin()
    {
        JsonArray guardOnly = [Guard()];
        JsonArray both = [Guard(), Plugin("local", Pinned(V2WorkerChecks.ReloadName))];

        // A worker launch: the guard-only entry and list pass, with or without the reload plugin pinned.
        V2WorkerChecks.CheckPluginList(guardOnly, Home(), Entry(V2WorkerChecks.GuardName));
        V2WorkerChecks.CheckPluginList(guardOnly, Home(), Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName));
        V2WorkerChecks.CheckPluginList(both, Home(), Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName));
        V2WorkerChecks.CheckPluginList(both, Home(), Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName), V2WorkerChecks.ReloadName);
        V2WorkerChecks.CheckPluginList([Plugin("local", Pinned(V2WorkerChecks.ReloadName))], Home(), Entry(V2WorkerChecks.ReloadName), V2WorkerChecks.ReloadName);

        LaunchException ex = Assert.Throws<LaunchException>(() =>
            V2WorkerChecks.CheckPluginList(guardOnly, Home(), Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName), V2WorkerChecks.ReloadName));
        LaunchException noGuard = Assert.Throws<LaunchException>(() =>
            V2WorkerChecks.CheckPluginList([Plugin("local", Pinned(V2WorkerChecks.ReloadName))], Home(), Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName)));

        Assert.Equal("the opencode 2 server does not list lean-worker-reload as an active plugin (GET /api/plugin), so no orchestrator session would be checked against its context line, steered to its handoff or blocked there (spec R1, R2); check the server's log and restart it", ex.Message);
        Assert.StartsWith("the opencode 2 server does not list lean-worker-guard as an active plugin (GET /api/plugin), so tool shells would run unsandboxed (spec P2)", noGuard.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_launch_check_passes_on_a_guard_only_server_and_the_orchestrator_check_refuses_itAsync()
    {
        using FakeV2Server server = new() { PluginHome = _home };

        await V2WorkerChecks.CheckPluginsAsync(Connection(server), Home(), Entry(V2WorkerChecks.GuardName), Token);
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await V2WorkerChecks.CheckPluginsAsync(Connection(server), Home(), Entry(V2WorkerChecks.GuardName, V2WorkerChecks.ReloadName), V2WorkerChecks.ReloadName, Token));

        Assert.Contains("does not list lean-worker-reload as an active plugin", ex.Message, StringComparison.Ordinal);
        Assert.All(server.Requests, r => Assert.Equal("GET /api/plugin", r.Method + " " + r.PathAndQuery));
    }

    // ---- the location (M1, m8) ----

    [Fact]
    public async Task The_list_for_a_location_asks_with_the_query_and_passes_when_answered_for_itAsync()
    {
        string wt = ResolvedPath.Of(_dirs.Create("lw-v2c-loc"));
        using FakeV2Server server = new() { PluginHome = _home };

        await V2WorkerChecks.CheckPluginsAtAsync(Connection(server), Home(), Entry(V2WorkerChecks.GuardName), wt, Token);

        Assert.Equal("/api/plugin?" + Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(wt), Assert.Single(server.Requests).PathAndQuery);
    }

    [Fact]
    public async Task A_server_that_ignores_the_location_is_refusedAsync()
    {
        string wt = ResolvedPath.Of(_dirs.Create("lw-v2c-loc"));
        string other = ResolvedPath.Of(_dirs.Create("lw-v2c-default"));
        using FakeV2Server none = new() { PluginHome = _home, PluginLocation = _ => null };
        using FakeV2Server elsewhere = new() { PluginHome = _home, PluginLocation = _ => other };

        LaunchException a = await Assert.ThrowsAsync<LaunchException>(async () =>
            await V2WorkerChecks.CheckPluginsAtAsync(Connection(none), Home(), Entry(V2WorkerChecks.GuardName), wt, Token));
        LaunchException b = await Assert.ThrowsAsync<LaunchException>(async () =>
            await V2WorkerChecks.CheckPluginsAtAsync(Connection(elsewhere), Home(), Entry(V2WorkerChecks.GuardName), wt, Token));

        Assert.Contains("answered for no location", a.Message, StringComparison.Ordinal);
        Assert.Contains("answered for " + other, b.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_location_compares_real_paths_and_refuses_a_relative_one()
    {
        string wt = ResolvedPath.Of(_dirs.Create("lw-v2c-real"));
        string link = Path.Combine(_dirs.Create("lw-v2c-ln"), "wt");
        _ = Directory.CreateSymbolicLink(link, wt);

        V2WorkerChecks.CheckLocation(wt, wt);
        V2WorkerChecks.CheckLocation(wt + "/", wt);
        V2WorkerChecks.CheckLocation(link, wt);
        V2WorkerChecks.CheckLocation(wt, link);
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.CheckLocation(Path.GetFileName(wt), wt));
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.CheckLocation(wt + "x", wt));
        _ = Assert.Throws<LaunchException>(() => V2WorkerChecks.CheckLocation(Path.GetDirectoryName(wt), wt));
    }

    // ---- N2: submodules ----

    private async Task<string> RepoAsync(bool commit = true)
    {
        string repo = ResolvedPath.Of(_dirs.Create("lw-v2c-git"));
        Assert.NotNull(await Git.RunAsync(repo, "init", "-q", "-b", "main"));
        if (commit)
        {
            await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a\n", Token);
            Assert.NotNull(await Git.RunAsync(repo, "add", "a.txt"));
            Assert.NotNull(await CommitAsync(repo, "base"));
        }

        return repo;
    }

    private static async Task<string?> CommitAsync(string repo, string message)
    {
        string? output = await Git.RunAsync(repo, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
        return output;
    }

    private static async Task AddGitlinkAsync(string repo)
    {
        string head = (await Git.RunAsync(repo, "rev-parse", "HEAD"))!.Trim();
        Assert.NotNull(await Git.RunAsync(repo, "update-index", "--add", "--cacheinfo", "160000," + head + ",sub"));
    }

    [Fact]
    public async Task A_plain_repository_an_unborn_one_and_a_folder_outside_any_repository_passAsync()
    {
        await V2WorkerChecks.RefuseSubmodulesAsync(await RepoAsync());
        await V2WorkerChecks.RefuseSubmodulesAsync(await RepoAsync(commit: false));
        await V2WorkerChecks.RefuseSubmodulesAsync(_dirs.Create("lw-v2c-plain"));
    }

    [Fact]
    public async Task A_gitmodules_entry_at_the_top_level_is_refused_from_any_subfolderAsync()
    {
        string repo = await RepoAsync();
        string sub = Directory.CreateDirectory(Path.Combine(repo, "x", "y")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitmodules"), string.Empty, Token);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await V2WorkerChecks.RefuseSubmodulesAsync(sub));

        Assert.Contains(".gitmodules exists: the repository has submodules", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gitlink_in_the_index_is_refusedAsync()
    {
        string repo = await RepoAsync();
        await AddGitlinkAsync(repo);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await V2WorkerChecks.RefuseSubmodulesAsync(repo));

        Assert.Contains("the index of " + repo + " holds the submodule sub", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gitlink_only_in_heads_tree_is_refusedAsync()
    {
        string repo = await RepoAsync();
        await AddGitlinkAsync(repo);
        Assert.NotNull(await CommitAsync(repo, "gitlink"));
        Assert.NotNull(await Git.RunAsync(repo, "rm", "--cached", "-q", "sub"));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await V2WorkerChecks.RefuseSubmodulesAsync(repo));

        Assert.Contains("HEAD of " + repo + " holds the submodule sub", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreadable_index_is_refusedAsync()
    {
        string repo = await RepoAsync();
        await File.WriteAllTextAsync(Path.Combine(repo, ".git", "index"), "not an index", Token);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await V2WorkerChecks.RefuseSubmodulesAsync(repo));

        Assert.Contains("cannot be listed, so whether it holds a submodule is not known", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("100644 abc 0\ta\0160000 def 0\tsub/m\0", "sub/m")]
    [InlineData("160000 commit def\tm\0", "m")]
    [InlineData("100644 abc 0\ta\0", null)]
    [InlineData("", null)]
    [InlineData("1600000 x\tnot\0", null)]
    public void Gitlink_finds_the_first_mode_160000_entry(string listing, string? path) => Assert.Equal(path, V2WorkerChecks.Gitlink(listing));
}
