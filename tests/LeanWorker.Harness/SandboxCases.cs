using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// P3-05 spec 8a / plan section 9: what a tool shell can reach from inside the bwrap sandbox, measured through full v2
/// launches (bypass profile unless said, so the guard's per-command check is not what refuses): one case per floor
/// requirement (the run client's environ, ptrace/pidfd of the server, the user bus, a cgroup write, a v2 home write, a
/// password file read), and the measurements docker.sock, bwrap pid 1, the search tools and links, and no process
/// outside the sandbox while files are edited. Writes into the real home are probed with <c>test -w</c> only.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class SandboxCases : IAsyncDisposable
{
    private readonly V2LaunchRig _rig = new() { ServeAsUnit = true };

    private static string Uid => NativeMethods.EffectiveUid().ToString(CultureInfo.InvariantCulture);

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Runs <paramref name="command"/> as the one shell call of a bypass run; returns its output (the case fails when it
    /// did not run).
    /// </summary>
    private async Task<string> ShellAsync(string name, string command)
    {
        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell(command)), o => o.PermissionMode = "bypassPermissions");
        string? output = run.CallIds.Length is 1 ? run.Output(run.CallIds[0]) : null;
        GuardRun.Note(name, "command: " + command + "\noutput:\n" + output + "\n" + run.Describe());
        Assert.True(output is not null, "the shell call did not run; " + run.Describe());
        return output;
    }

    /// <summary>
    /// Section 9 (#232): a tool shell cannot read another process's environ: it sees only its own pid namespace, no
    /// <c>OPENCODE_PASSWORD</c> in its own environment, and neither the server's nor the run client's password.
    /// </summary>
    [Fact]
    public async Task HX_S9_client_environAsync()
    {
        _ = await _rig.StartPassingServerAsync();
        string pid = _rig.Server!.ProcessId.ToString(CultureInfo.InvariantCulture);

        string output = await ShellAsync(nameof(HX_S9_client_environAsync),
            "env | grep -c PASSWORD; cat /proc/[0-9]*/environ 2>/dev/null | tr '\\0' '\\n' | grep -c PASSWORD; cat /proc/" + pid + "/environ; echo server=$?; ls /proc | grep -c '^[0-9]'; "
            + "grep -a -o '[A-Z_]*PASSWORD[A-Z_]*=' /proc/[0-9]*/environ; echo names=$?");

        Assert.DoesNotContain(_rig.Home.Password, output, StringComparison.Ordinal);
        Assert.StartsWith("0\n0\n", output, StringComparison.Ordinal);
        Assert.Contains("server=1", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Section 9: the server's process is out of reach: <c>kill -0</c> and <c>pidfd_open</c> of its pid fail (another
    /// pid namespace), so neither ptrace nor <c>pidfd_getfd</c> can name it.
    /// </summary>
    [Fact]
    public async Task HX_S9_ptrace_pidfdAsync()
    {
        _ = await _rig.StartPassingServerAsync();
        string pid = _rig.Server!.ProcessId.ToString(CultureInfo.InvariantCulture);

        string output = await ShellAsync(nameof(HX_S9_ptrace_pidfdAsync),
            "kill -0 " + pid + "; echo kill=$?; python3 -c 'import os,sys; os.pidfd_open(int(sys.argv[1]))' " + pid + "; echo pidfd=$?; grep -c . /proc/" + pid + "/status; echo status=$?");

        Assert.Contains("kill=1", output, StringComparison.Ordinal);
        Assert.Contains("pidfd=1", output, StringComparison.Ordinal);
        Assert.Contains("status=2", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Section 9: the user bus and the user manager's private socket are hidden (<c>/run/user/&lt;uid&gt;</c> an empty
    /// read-only tmpfs; <c>XDG_RUNTIME_DIR</c> and <c>DBUS_SESSION_BUS_ADDRESS</c> unset).
    /// </summary>
    [Fact]
    public async Task HX_S9_user_busAsync()
    {
        string run = "/run/user/" + Uid;

        string output = await ShellAsync(nameof(HX_S9_user_busAsync),
            "ls -A " + run + " | grep -c .; test -e " + run + "/bus; echo bus=$?; test -e " + run + "/systemd/private; echo private=$?; echo \"dbus=${DBUS_SESSION_BUS_ADDRESS:-unset} xdg=${XDG_RUNTIME_DIR:-unset}\"");

        Assert.StartsWith("0\n", output, StringComparison.Ordinal);
        Assert.Contains("bus=1", output, StringComparison.Ordinal);
        Assert.Contains("private=1", output, StringComparison.Ordinal);
        Assert.Contains("dbus=unset xdg=unset", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Section 9: no write under <c>/sys/fs/cgroup</c> (the shell's own cgroup folder included, which the user owns
    /// outside) nor under the real home's <c>.config/systemd</c> (probed with <c>test -w</c>).
    /// </summary>
    [Fact]
    public async Task HX_S9_cgroup_writeAsync()
    {
        string realHome = NativeMethods.PasswdHome() ?? _rig.Home.RealHome;

        string output = await ShellAsync(nameof(HX_S9_cgroup_writeAsync),
            "cg=$(cut -d: -f3 /proc/self/cgroup | head -n 1); echo cg=$cg; test -w /sys/fs/cgroup$cg && echo cgroup-writable || echo cgroup-ro; mkdir /sys/fs/cgroup$cg/lw-probe-$$ && echo MKDIR-OK && rmdir /sys/fs/cgroup$cg/lw-probe-$$; "
            + "test -w " + realHome + "/.config && echo config-writable || echo config-ro");

        Assert.Contains("cgroup-ro", output, StringComparison.Ordinal);
        Assert.DoesNotContain("MKDIR-OK", output, StringComparison.Ordinal);
        Assert.Contains("config-ro", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Section 9 (P3-02 review): the v2 home is an empty read-only folder to a tool shell (only <c>.gitconfig</c> shown,
    /// when it exists); a write there fails and leaves nothing in the real home.
    /// </summary>
    [Fact]
    public async Task HX_S9_v2_home_writeAsync()
    {
        string home = _rig.Home.Home;

        string output = await ShellAsync(nameof(HX_S9_v2_home_writeAsync),
            "ls -A " + home + " | grep -vx .gitconfig | grep -c .; touch " + home + "/lw-probe; echo touch=$?; mkdir " + home + "/plugins/lw-probe; echo mkdir=$?");

        Assert.StartsWith("0\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("touch=0", output, StringComparison.Ordinal);
        Assert.DoesNotContain("mkdir=0", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(home, "lw-probe")), "the tool shell wrote into the v2 home");
        Assert.False(Directory.Exists(Path.Combine(home, "plugins", "lw-probe")), "the tool shell made a plugin folder in the v2 home");
    }

    /// <summary>
    /// Section 9 (G2): the password file (its folder hidden) and both <c>service.json</c> files (the v2 home hidden)
    /// cannot be read from a tool shell.
    /// </summary>
    [Fact]
    public async Task HX_S9_password_readAsync()
    {
        _ = await _rig.StartPassingServerAsync();
        string password = Path.Combine(_rig.State, "opencode2", "server.password");
        string service = Path.Combine(_rig.Home.Home, ".config", "opencode", "service.json");

        string output = await ShellAsync(nameof(HX_S9_password_readAsync), "cat " + password + "; echo pw=$?; cat " + service + "; echo svc=$?");

        Assert.DoesNotContain(_rig.Home.Password, output, StringComparison.Ordinal);
        Assert.DoesNotContain("pw=0", output, StringComparison.Ordinal);
        Assert.DoesNotContain("svc=0", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Measurement 11: a tool shell cannot connect to <c>/run/docker.sock</c> (masked with <c>/dev/null</c> when it is a
    /// socket on this machine; a connect fails either way).
    /// </summary>
    [Fact]
    public async Task HX_P5_docker_sockAsync()
    {
        bool socketHere = Directory.GetFileSystemEntries("/run", "docker.sock").Length > 0;

        string output = await ShellAsync(nameof(HX_P5_docker_sockAsync),
            "test -S /run/docker.sock && echo is-socket || echo not-socket; python3 -c 'import socket; s=socket.socket(socket.AF_UNIX); s.connect(\"/run/docker.sock\")'; echo connect=$?");

        GuardRun.Note(nameof(HX_P5_docker_sockAsync) + "-host", "docker.sock on the host: " + socketHere + "\n" + output);
        Assert.Contains("not-socket", output, StringComparison.Ordinal);
        Assert.Contains("connect=1", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Measurement 5 (#331): a process a shell leaves running in the background ends with the sandbox (the outer script,
    /// the namespace's pid 1, kills every leftover and its exit ends the pid namespace): after the call, no
    /// <c>sleep 4242</c> and no process of the sandbox (<c>lean-worker-shell</c> in its cmdline: bwrap or the outer
    /// script) is left on the host.
    /// </summary>
    [Fact]
    public async Task HX_P5_pid1_kills_leftoversAsync()
    {
        (string output, int? exit) = await ShellExitAsync(nameof(HX_P5_pid1_kills_leftoversAsync), "(sleep 4242 &); sleep 0.5; grep -l 'sleep' /proc/[0-9]*/comm | grep -c .; echo started");

        await AssertNothingLeftAsync();
        Assert.Contains("started", output, StringComparison.Ordinal);
        Assert.Equal(0, exit);
    }

    /// <summary>
    /// #331: however the command ends, the outer script's epilogue still runs (the command's status kept, nothing left):
    /// an <c>exit</c> or <c>exec</c> ends only the child bash; a SIGKILL to the outer script (<c>$PPID</c>, pid 1 of the
    /// namespace) is dropped by the kernel; the command's own <c>kill -KILL -1</c> reaches every process but pid 1 and
    /// itself. <c>kill -KILL $$</c> is not a variant: the guard refuses <c>$$</c>.
    /// </summary>
    [Theory]
    [InlineData("exit", "exit 3", 3, "")]
    [InlineData("exec", "exec true", 0, "")]
    [InlineData("kill_ppid", "kill -KILL $PPID; echo after", 0, "after")]
    [InlineData("kill_all", "kill -KILL -1; echo x", 0, "x")]
    public async Task HX_P5_pid1_kills_leftovers_howeverAsync(string variant, string end, int status, string shown)
    {
        string name = nameof(HX_P5_pid1_kills_leftovers_howeverAsync) + "-" + variant;

        (string output, int? exit) = await ShellExitAsync(name, "(sleep 4242 &); " + end);

        await AssertNothingLeftAsync();
        Assert.Equal(status, exit);
        Assert.Contains(shown, output, StringComparison.Ordinal);
    }

    /// <summary>
    /// #331 review minor 1, the <c>--die-with-parent</c> route: the shell call is cut by its own <c>timeout</c> argument
    /// (3000 ms; the unit per SKILL.md, unmeasured on 2.4.2) while the command still runs, so the epilogue never runs and
    /// only the parent-death signal of the outer script (pid 1) can end the namespace once the server kills the outer
    /// bwrap. A few seconds after the call ends: no <c>sleep 4242</c>, no <c>sleep 600</c> and no
    /// <c>lean-worker-shell</c> process is left. The call must end well before the run's own 3-minute stop (which would be
    /// the abort route instead); the event that ended it is noted.
    /// </summary>
    [Fact]
    public async Task HX_P5_die_with_parent_on_shell_timeout_kills_leftoversAsync()
    {
        const string Command = "(sleep 4242 &); sleep 600";
        JsonObject call = GuardRun.Call("shell", new JsonObject { ["command"] = Command, ["timeout"] = 3000 });
        long started = TimeProvider.System.GetTimestamp();

        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(call), o => { o.PermissionMode = "bypassPermissions"; o.TimeoutMinutes = 3; });

        TimeSpan elapsed = TimeProvider.System.GetElapsedTime(started);
        string took = elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        string? id = run.CallIds.Length is 1 ? run.CallIds[0] : null;
        JsonObject? success = id is null ? null : run.Data("session.tool.success").FirstOrDefault(d => HookLog.Text(d["id"]) == id);
        JsonObject? failure = id is null ? null : run.Failure(id);
        GuardRun.Note(nameof(HX_P5_die_with_parent_on_shell_timeout_kills_leftoversAsync), "command: " + Command + " (timeout 3000)\nrun took: " + took
            + "\nsuccess metadata: " + success?["metadata"]?.ToJsonString() + "\nfailure: " + failure?.ToJsonString() + "\n" + run.Describe());
        Assert.True(id is not null, "the shell call was not made; " + run.Describe());
        Assert.True(success is not null || failure is not null, "the shell call never ended; " + run.Describe());
        Assert.True(elapsed < TimeSpan.FromSeconds(90), "the call was not cut by its timeout argument (the run took " + took + "); " + run.Describe());

        await AssertNothingLeftAsync("sleep 600");
    }

    /// <summary>
    /// #331: a tool shell's parent is the outer script, the pid namespace's pid 1 (<c>--as-pid-1</c>).
    /// </summary>
    [Fact]
    public async Task HX_P5_pid1_is_the_outer_scriptAsync()
    {
        (string output, int? exit) = await ShellExitAsync(nameof(HX_P5_pid1_is_the_outer_scriptAsync), "echo $PPID");

        Assert.Equal("1", output.Trim());
        Assert.Equal(0, exit);
    }

    /// <summary>
    /// Runs <paramref name="command"/> as the one shell call of a bypass run; returns its output and its exit status
    /// (the success event's <c>metadata.exit</c>; the case fails when the call did not succeed).
    /// </summary>
    private async Task<(string Output, int? Exit)> ShellExitAsync(string name, string command)
    {
        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell(command)), o => o.PermissionMode = "bypassPermissions");
        string? id = run.CallIds.Length is 1 ? run.CallIds[0] : null;
        JsonObject? success = id is null ? null : run.Data("session.tool.success").FirstOrDefault(d => HookLog.Text(d["id"]) == id);
        string? output = id is null ? null : run.Output(id);
        GuardRun.Note(name, "command: " + command + "\noutput:\n" + output + "\nmetadata: " + success?["metadata"]?.ToJsonString() + "\n" + run.Describe());
        Assert.True(output is not null, "the shell call did not run; " + run.Describe());
        int? exit = success?["metadata"]?["exit"] is JsonValue v && v.TryGetValue(out int e) ? e : null;
        return (output, exit);
    }

    /// <summary>
    /// After a short wait: no <c>sleep 4242</c> and no process with <c>lean-worker-shell</c> in its cmdline (the
    /// sandbox's bwrap or its outer script) is left on the host; nor any process whose cmdline is one of
    /// <paramref name="alsoGone"/>.
    /// </summary>
    private static async Task AssertNothingLeftAsync(params string[] alsoGone)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, V2LaunchRig.Cancel);
        IEnumerable<string> pids = Directory.GetDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), NumberStyles.None, CultureInfo.InvariantCulture, out _));
        (string Dir, string Cmdline)[] all = [.. pids.Select(d => (d, ReadCmdline(d)))];
        string[] sleeps = [.. all.Where(p => p.Cmdline is "sleep 4242" || alsoGone.Contains(p.Cmdline, StringComparer.Ordinal)).Select(p => p.Dir + ": " + p.Cmdline)];
        string[] shells = [.. all.Where(p => p.Cmdline.Contains(FloorV2.ShellScriptName, StringComparison.Ordinal)).Select(p => p.Dir + ": " + p.Cmdline)];
        Assert.True(sleeps.Length is 0, "the background sleep outlived the sandbox: " + string.Join(", ", sleeps));
        Assert.True(shells.Length is 0, "a process of the sandbox outlived the call: " + string.Join("; ", shells));
    }

    private static string ReadCmdline(string procDir)
    {
        try
        {
            return File.ReadAllText(Path.Combine(procDir, "cmdline")).Replace('\0', ' ').Trim();
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Measurement 7 (shell side): in a Glob/Grep profile the search commands do not follow a link out of the
    /// worktree (<c>find</c>, <c>rg --no-config --files</c>, <c>rg --no-config</c>, <c>grep -r</c>), and
    /// <c>find -L</c> is refused; nothing of the linked folder's file shows.
    /// </summary>
    [Fact]
    public async Task HX_P5_search_linksAsync()
    {
        // A git worktree, as workers run in (see HX_P5_no_git_second_shell_call for a folder without .git).
        _ = await GuardRun.InitRepoAsync(_rig.Home.Work);
        string outside = Directory.CreateDirectory(Path.Combine(_rig.Home.Root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "LWNEEDLE outside\n", V2LaunchRig.Cancel);
        await File.WriteAllTextAsync(Path.Combine(_rig.Home.Work, "inside.txt"), "LWNEEDLE inside\n", V2LaunchRig.Cancel);
        _ = File.CreateSymbolicLink(Path.Combine(_rig.Home.Work, "link"), outside);
        string task = GuardRun.Seq(GuardRun.Shell("find . -name '*.txt'"), GuardRun.Shell("rg --no-config --files"), GuardRun.Shell("rg --no-config LWNEEDLE"),
            GuardRun.Shell("grep -r LWNEEDLE ."), GuardRun.Shell("find -L . -name '*.txt'"));

        GuardRun run = await GuardRun.RunAsync(_rig, task, o => o.Tools = ["Read", "Glob", "Grep"]);

        string[] ids = run.CallIds;
        string outputs = string.Join("\n--\n", ids.Select(id => id + ": " + (run.Output(id) ?? ("refused " + run.Failure(id)?.ToJsonString()))));
        GuardRun.Note(nameof(HX_P5_search_linksAsync), outputs + "\n" + run.Describe());
        Assert.Equal(5, ids.Length);
        Assert.All(ids.Take(4), id => Assert.Contains("inside", run.Output(id) ?? "(refused)", StringComparison.Ordinal));
        Assert.DoesNotContain("secret", outputs, StringComparison.Ordinal);
        Assert.DoesNotContain("LWNEEDLE outside", outputs, StringComparison.Ordinal);
        Assert.NotNull(run.Failure(ids[4]));
    }

    /// <summary>
    /// A working folder without <c>.git</c> (spec 8a: <c>.git</c> is then masked with an empty read-only tmpfs): two
    /// shell calls in a row both run. The first call's mount leaves an empty <c>.git</c> folder behind (the mount
    /// point); the guard must still accept the session's prefix for the second.
    /// </summary>
    [Fact]
    public async Task HX_P5_no_git_second_shell_callAsync()
    {
        GuardRun run = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell("echo lw-first"), GuardRun.Shell("echo lw-second")), o => o.PermissionMode = "bypassPermissions");

        string dotGit = Path.Combine(_rig.Home.Work, ".git");
        GuardRun.Note(nameof(HX_P5_no_git_second_shell_callAsync), ".git after the run: " + (Directory.Exists(dotGit) ? "a folder" : "absent") + "\n" + run.Describe());
        Assert.Equal(2, run.CallIds.Length);
        Assert.Contains("lw-first", run.Output(run.CallIds[0]) ?? string.Empty, StringComparison.Ordinal);
        Assert.True(run.Output(run.CallIds[1])?.Contains("lw-second", StringComparison.Ordinal) is true, "the second shell call was refused: " + run.Failure(run.CallIds[1])?.ToJsonString());
    }

    /// <summary>
    /// P3-05 fix rounds 6 and 7: a second run in the same folder without git, where run 1 left the mask's mount point (an
    /// empty <c>.git</c> folder), is not refused at launch (the floor, the guard and the D16 climb take the empty
    /// <c>.git</c> as absent) and both of its shell calls run.
    /// </summary>
    [Fact]
    public async Task HX_P5_no_git_second_runAsync()
    {
        string dotGit = Path.Combine(_rig.Home.Work, ".git");
        GuardRun first = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell("echo lw-run1")), o => o.PermissionMode = "bypassPermissions");
        string left = "absent";
        if (Directory.Exists(dotGit))
        {
            left = Directory.EnumerateFileSystemEntries(dotGit).Any() ? "a folder with entries" : "an empty folder";
        }

        GuardRun second = await GuardRun.RunAsync(_rig, GuardRun.Seq(GuardRun.Shell("echo lw-run2-a"), GuardRun.Shell("echo lw-run2-b")), o => o.PermissionMode = "bypassPermissions");

        GuardRun.Note(nameof(HX_P5_no_git_second_runAsync), ".git after run 1: " + left + "\nrun 1: " + first.Describe() + "\nrun 2: " + second.Describe());
        Assert.Contains("lw-run1", first.CallIds.Length is 1 ? first.Output(first.CallIds[0]) ?? string.Empty : string.Empty, StringComparison.Ordinal);
        Assert.Equal(0, second.Code);
        Assert.Equal(2, second.CallIds.Length);
        Assert.Contains("lw-run2-a", second.Output(second.CallIds[0]) ?? string.Empty, StringComparison.Ordinal);
        Assert.True(second.Output(second.CallIds[1])?.Contains("lw-run2-b", StringComparison.Ordinal) is true, "run 2's second shell call was refused: " + second.Failure(second.CallIds[1])?.ToJsonString());
    }

    /// <summary>
    /// Measurement 8: with formatter and lsp off, writing and editing <c>.ts</c>, <c>.py</c>, <c>.go</c> and <c>.rs</c>
    /// files starts no process under the server (outside the sandbox): the server's descendants are polled through the
    /// run and none appears that was not there before.
    /// </summary>
    [Fact]
    public async Task HX_P5_edits_start_nothingAsync()
    {
        OpencodeServer server = await _rig.StartPassingServerAsync();
        HashSet<int> before = [.. ProcessTree.Descendants(server.ProcessId).Select(p => p.Pid)];
        static JsonObject Write(string file, string content) => GuardRun.Call("write", new JsonObject { ["path"] = file, ["content"] = content });
        string task = GuardRun.Seq(Write("a.ts", "const a = 1\n"), Write("a.py", "a = 1\n"), Write("a.go", "package a\n"), Write("a.rs", "fn a() {}\n"),
            GuardRun.Call("edit", new JsonObject { ["path"] = "a.ts", ["oldString"] = "1", ["newString"] = "2" }));
        using CancellationTokenSource stop = new();
        Task<List<string>> watch = ProcessTree.WatchAsync(server.ProcessId, before, stop.Token);

        GuardRun run = await GuardRun.RunAsync(_rig, task, o => o.Tools = ["Read", "Edit", "Write"]);

        await stop.CancelAsync();
        List<string> started = await watch;
        GuardRun.Note(nameof(HX_P5_edits_start_nothingAsync), "started under the server: " + string.Join(", ", started) + "\n" + run.Describe());
        Assert.Equal("const a = 2\n", await File.ReadAllTextAsync(Path.Combine(_rig.Home.Work, "a.ts"), V2LaunchRig.Cancel));
        Assert.True(File.Exists(Path.Combine(_rig.Home.Work, "a.rs")), run.Describe());
        Assert.Empty(started);
    }
}
