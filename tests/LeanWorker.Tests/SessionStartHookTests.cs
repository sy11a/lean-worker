using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// <c>LeanWorker hook session-start</c> (spec T5, I2, A3) through its Host seam (<see cref="SessionStartRig"/>): hostile
/// stdin gives no record, one stderr line and exit 0, never an exception; an optional field that is refused is dropped
/// with a warning; the track is --track, else LEAN_WORKER_TRACK, else the repository of cwd, and an invalid one gives no
/// record; the pid walk skips shells, env, dotnet and the launcher for at most 8 hops; off Linux there is no record; the
/// record has every field, is written atomically in a 0700 folder as a 0600 file, and never through a link.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SessionStartHookTests : IDisposable
{
    private readonly SessionStartRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private void AssertNoRecord() => Assert.False(Directory.Exists(_rig.Folder), "the orchestrators folder was made");

    // ---- hostile stdin

    private static byte[] Hostile(string name)
    {
        return name switch
        {
            "empty" => [],
            "not JSON" => Encoding.UTF8.GetBytes("session_id=sess-own"),
            "a JSON array" => Encoding.UTF8.GetBytes("[{\"session_id\":\"sess-own\"}]"),
            "a JSON string" => Encoding.UTF8.GetBytes("\"sess-own\""),
            "cut JSON" => Encoding.UTF8.GetBytes(SessionStartRig.Input()[..^3]),
            "over 64 KiB" => Encoding.UTF8.GetBytes(SessionStartRig.Input().PadRight(SessionStartInput.MaxInput + 1)),
            "deep nesting" => Encoding.UTF8.GetBytes("{\"session_id\":\"sess-own\",\"x\":" + new string('[', 10_000) + new string(']', 10_000) + "}"),
            "a duplicate key" => Encoding.UTF8.GetBytes("{\"session_id\":\"sess-own\",\"session_id\":\"sess-two\"}"),
            "invalid UTF-8" => [(byte)'{', (byte)'"', 0xFF, 0xFE, (byte)'"', (byte)':', (byte)'1', (byte)'}'],
            "no session id" => Encoding.UTF8.GetBytes("{\"cwd\":\"/work/repo\"}"),
            "a numeric session id" => Encoding.UTF8.GetBytes("{\"session_id\":42}"),
            "an object session id" => Encoding.UTF8.GetBytes("{\"session_id\":{\"id\":\"sess-own\"}}"),
            "an empty session id" => Encoding.UTF8.GetBytes(SessionStartRig.Input(session: string.Empty)),
            "a control character in the session id" => Encoding.UTF8.GetBytes(SessionStartRig.Input(session: "sess\u0007own")),
            "an escape in the session id" => Encoding.UTF8.GetBytes(SessionStartRig.Input(session: "sess\u001b[2Jown")),
            "a path in the session id" => Encoding.UTF8.GetBytes(SessionStartRig.Input(session: "../../etc/passwd")),
            "a session id over 128 characters" => Encoding.UTF8.GetBytes(SessionStartRig.Input(session: new string('a', ServerSession.MaxId + 1))),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such case"),
        };
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("not JSON")]
    [InlineData("a JSON array")]
    [InlineData("a JSON string")]
    [InlineData("cut JSON")]
    [InlineData("over 64 KiB")]
    [InlineData("deep nesting")]
    [InlineData("a duplicate key")]
    [InlineData("invalid UTF-8")]
    [InlineData("no session id")]
    [InlineData("a numeric session id")]
    [InlineData("an object session id")]
    [InlineData("an empty session id")]
    [InlineData("a control character in the session id")]
    [InlineData("an escape in the session id")]
    [InlineData("a path in the session id")]
    [InlineData("a session id over 128 characters")]
    public async Task Hostile_stdin_is_no_record_one_stderr_line_and_exit_0Async(string name)
    {
        SessionStartRig.Result result = await _rig.RunBytesAsync(Hostile(name));

        AssertNoRecord();
        Assert.Empty(result.Output);
        string line = Assert.Single(result.ErrorLines);
        Assert.Contains("no record", line, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', line);
    }

    [Fact]
    public async Task An_input_of_exactly_64_KiB_is_readAsync()
    {
        byte[] input = Encoding.UTF8.GetBytes(SessionStartRig.Input().PadRight(SessionStartInput.MaxInput));

        _ = await _rig.RunBytesAsync(input);

        Assert.Equal(SessionStartRig.Session, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("control")]
    [InlineData("number")]
    [InlineData("too long")]
    public async Task A_refused_transcript_path_is_dropped_with_a_warning_and_the_record_still_writtenAsync(string how)
    {
        string input = how switch
        {
            "relative" => SessionStartRig.Input(transcript: "projects/p/t.jsonl"),
            "control" => SessionStartRig.Input(transcript: "/home/u/t\u0007.jsonl"),
            "number" => "{\"session_id\":\"sess-own\",\"transcript_path\":7,\"cwd\":\"/work/repo\"}",
            _ => SessionStartRig.Input(transcript: "/" + new string('a', ServerSession.MaxPath)),
        };

        SessionStartRig.Result result = await _rig.RunAsync(input);

        JsonObject record = _rig.ReadRecord();
        Assert.Null(record["transcriptPath"]);
        Assert.Contains(result.ErrorLines, l => l.Contains("the hook input's transcript_path is not an absolute path", StringComparison.Ordinal));
        Assert.DoesNotContain('\u0007', result.Error);
    }

    [Fact]
    public async Task A_relative_cwd_without_a_track_option_or_variable_is_no_recordAsync()
    {
        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(cwd: "work/repo"));

        AssertNoRecord();
        Assert.Empty(_rig.AskedDirs);
        Assert.Contains(result.ErrorLines, l => l.Contains("the hook input's cwd is not an absolute path", StringComparison.Ordinal));
        Assert.Contains(result.ErrorLines, l => l.Contains("no record: the hook input has no usable cwd", StringComparison.Ordinal));
    }

    // ---- the track (I2)

    [Fact]
    public async Task The_track_option_comes_before_the_variable_and_the_repositoryAsync()
    {
        _rig.Env[OwnerKeys.TrackVariable] = "from-env";
        _rig.RepositoryTrack = "from-repo";

        _ = await _rig.RunAsync(args: ["--track", "repo/opt"]);

        Assert.Equal("repo/opt", _rig.ReadRecord(_rig.RecordFile("repo/opt"))["track"]!.GetValue<string>());
        Assert.Equal(Path.Combine(_rig.Folder, "repo@opt.json"), _rig.RecordFile("repo/opt"));
        Assert.Empty(_rig.AskedDirs);
        Assert.False(File.Exists(_rig.RecordFile("from-env")));
    }

    [Fact]
    public async Task The_variable_comes_before_the_repositoryAsync()
    {
        _rig.Env[OwnerKeys.TrackVariable] = "from-env";
        _rig.RepositoryTrack = "from-repo";

        _ = await _rig.RunAsync();

        Assert.Equal("from-env", _rig.ReadRecord(_rig.RecordFile("from-env"))["track"]!.GetValue<string>());
        Assert.Empty(_rig.AskedDirs);
    }

    [Fact]
    public async Task Without_option_or_variable_the_track_is_the_repository_of_cwdAsync()
    {
        _rig.Env[OwnerKeys.TrackVariable] = string.Empty;
        _rig.RepositoryTrack = "from-repo";

        _ = await _rig.RunAsync();

        Assert.Equal([SessionStartRig.Cwd], _rig.AskedDirs, StringComparer.Ordinal);
        Assert.Equal("from-repo", _rig.ReadRecord(_rig.RecordFile("from-repo"))["track"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("option", "a/b/c")]
    [InlineData("option", "bad name")]
    [InlineData("option", ".hidden")]
    [InlineData("variable", "a/b/c")]
    [InlineData("variable", "bad\u001bname")]
    [InlineData("variable", "repo/.hidden")]
    [InlineData("repository", "not inside a git repository")]
    public async Task An_invalid_track_is_no_recordAsync(string from, string value)
    {
        string[] args = [];
        if (from is "option")
        {
            args = ["--track", value];
        }
        else if (from is "variable")
        {
            _rig.Env[OwnerKeys.TrackVariable] = value;
        }
        else
        {
            _rig.RepositoryProblem = value;
        }

        SessionStartRig.Result result = await _rig.RunAsync(args: args);

        AssertNoRecord();
        Assert.Empty(result.Output);
        Assert.StartsWith(SessionStartRig.Prefix + "no record", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Error);
    }

    [Theory]
    [InlineData("--other", "x")]
    [InlineData("--track")]
    [InlineData("--track", "repo", "--track", "repo")]
    public async Task A_bad_argument_is_the_usage_line_and_no_recordAsync(params string[] args)
    {
        SessionStartRig.Result result = await _rig.RunAsync(args: args);

        AssertNoRecord();
        Assert.Equal(SessionStartRig.Prefix + SessionStartHook.Usage, Assert.Single(result.ErrorLines));
    }

    // ---- the pid walk

    [Theory]
    [MemberData(nameof(Skipped))]
    public async Task A_shell_env_dotnet_or_the_launcher_is_passed_over_for_the_process_above_itAsync(string command)
    {
        _rig.Proc.Add(SessionStartRig.Shell, 80_000, comm: command, ppid: SessionStartRig.Claude);

        _ = await _rig.RunAsync();

        Assert.Equal(SessionStartRig.Claude, _rig.ReadRecord()["pid"]!.GetValue<int>());
    }

    public static TheoryData<string> Skipped => [.. ClaudeAncestor.NotClaude];

    [Fact]
    public void The_skip_list_is_the_shells_env_dotnet_and_the_launcher() =>
        Assert.Equal(["sh", "bash", "zsh", "dash", "ksh", "mksh", "fish", "busybox", "env", "dotnet", "LeanWorker", "lean-worker"], ClaudeAncestor.NotClaude, StringComparer.Ordinal);

    [Fact]
    public async Task The_first_ancestor_that_is_not_skipped_is_recordedAsync()
    {
        // No ancestor is Claude Code itself (#274: that one would win, SessionStartHookPackTests), so the skip list decides:
        // node (700) is the first not skipped, not tmux above it.
        _rig.Proc.Add(SessionStartRig.Claude, SessionStartRig.ClaudeTicks, comm: "node", ppid: 600);
        _rig.Proc.Add(600, 60_000, comm: "tmux", ppid: 1);

        _ = await _rig.RunAsync();

        JsonObject record = _rig.ReadRecord();
        Assert.Equal(SessionStartRig.Claude, record["pid"]!.GetValue<int>());
        Assert.Equal(SessionStartRig.ClaudeTicks, record["startTicks"]!.GetValue<long>());
    }

    /// <summary>
    /// The hook under <paramref name="shells"/> shells (pids 500, 499, ...), the topmost under claude (pid 100), which
    /// is so the hook's ancestor number <paramref name="shells"/> + 1.
    /// </summary>
    private void Chain(int shells)
    {
        _rig.Proc.Add(SessionStartRig.Self, 1_000, comm: "LeanWorker", ppid: 500);
        for (int i = 0; i < shells; i++)
        {
            int pid = 500 - i;
            _rig.Proc.Add(pid, 2_000 + i, comm: "sh", ppid: i == shells - 1 ? 100 : pid - 1);
        }

        _rig.Proc.Add(100, 4_242, comm: "claude", ppid: 1);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(7, true)]
    [InlineData(8, false)]
    [InlineData(12, false)]
    public async Task Claude_is_found_within_8_ancestors_and_not_beyondAsync(int shells, bool found)
    {
        Chain(shells);

        SessionStartRig.Result result = await _rig.RunAsync();

        if (found)
        {
            Assert.Equal(100, _rig.ReadRecord()["pid"]!.GetValue<int>());
            Assert.Equal(4_242, _rig.ReadRecord()["startTicks"]!.GetValue<long>());
        }
        else
        {
            AssertNoRecord();
            Assert.Contains($"no Claude Code process found among this hook's first {ClaudeAncestor.MaxHops} ancestors", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("init")]
    [InlineData("gone")]
    [InlineData("zombie")]
    [InlineData("own stat gone")]
    public async Task A_chain_that_reaches_init_or_a_parent_that_is_gone_is_no_recordAsync(string how)
    {
        Action change = how switch
        {
            "init" => () => _rig.Proc.Add(SessionStartRig.Shell, 80_000, comm: "bash", ppid: 1),
            "gone" => () => _rig.Proc.Remove(SessionStartRig.Claude),
            "zombie" => () => _rig.Proc.Add(SessionStartRig.Claude, SessionStartRig.ClaudeTicks, state: 'Z', comm: "claude"),
            _ => () => _rig.Proc.Remove(SessionStartRig.Self),
        };
        change();

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertNoRecord();
        Assert.Contains("no Claude Code process found", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Off_Linux_there_is_no_recordAsync()
    {
        _rig.Linux = false;

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertNoRecord();
        Assert.Equal(SessionStartRig.Prefix + "no record off Linux (its pid could not be told from a reused one)", Assert.Single(result.ErrorLines));
    }

    [Fact]
    public async Task A_boot_id_that_cannot_be_read_is_no_recordAsync()
    {
        File.Delete(Path.Combine(_rig.Proc.Root, "sys", "kernel", "random", "boot_id"));

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertNoRecord();
        Assert.Equal(SessionStartRig.Prefix + "no record: the boot id cannot be read", Assert.Single(result.ErrorLines));
    }

    // ---- the record

    [Fact]
    public async Task The_record_has_every_field_in_a_0700_folder_as_a_0600_file_with_no_temporary_file_leftAsync()
    {
        SessionStartRig.Result result = await _rig.RunAsync();

        JsonObject record = _rig.ReadRecord();
        Assert.Equal(["schema", "track", "sessionId", "pid", "transcriptPath", "startedAt", "startTicks", "bootId"], record.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(1, record["schema"]!.GetValue<int>());
        Assert.Equal(SessionStartRig.Track, record["track"]!.GetValue<string>());
        Assert.Equal(SessionStartRig.Session, record["sessionId"]!.GetValue<string>());
        Assert.Equal(SessionStartRig.Claude, record["pid"]!.GetValue<int>());
        Assert.Equal(SessionStartRig.Transcript, record["transcriptPath"]!.GetValue<string>());
        Assert.Equal(RunStatus.Stamp(SessionStartRig.Now), record["startedAt"]!.GetValue<string>());
        Assert.Equal(SessionStartRig.ClaudeTicks, record["startTicks"]!.GetValue<long>());
        Assert.Equal(FakeProcRoot.DefaultBoot, record["bootId"]!.GetValue<string>());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_rig.Folder));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_rig.RecordFile()));
        Assert.Equal(["repo.json", "repo.lock"], Directory.EnumerateFileSystemEntries(_rig.Folder).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Empty(result.Output);
        Assert.Equal(SessionStartRig.Prefix + "track repo: this session (sess-own, pid 700, startup) is its orchestrator", Assert.Single(result.ErrorLines));
    }

    [Fact]
    public async Task The_record_reads_back_running_by_the_readers_ruleAsync()
    {
        _ = await _rig.RunAsync();

        ClaudeRecordSource.Record record = ClaudeRecordSource.ReadFile(_rig.RecordFile(), _rig.Proc.Fs, FakeProcRoot.DefaultBoot, ReadBudget.Default());

        Assert.Equal((StatusStates.Running, SessionStartRig.Claude, SessionStartRig.ClaudeTicks), (record.State, record.Pid, record.StartTicks));
        Assert.Null(record.Problem);
    }

    [Fact]
    public async Task A_link_at_the_records_folder_is_refusedAsync()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_rig.Base, "elsewhere")).FullName;
        _ = Directory.CreateDirectory(_rig.State);
        _ = Directory.CreateSymbolicLink(_rig.Folder, elsewhere);

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Contains("is a symbolic link; an orchestrator record is not written through one (T5)", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_at_the_record_file_is_refusedAsync()
    {
        string target = Path.Combine(_rig.Base, "target.json");
        _ = Directory.CreateDirectory(_rig.Folder);
        _ = File.CreateSymbolicLink(_rig.RecordFile(), target);

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.False(File.Exists(target));
        Assert.Equal(EntryType.Symlink, PluginPins.Entry(_rig.RecordFile())!.Value.Type);
        Assert.Contains("is a symbolic link; an orchestrator record is not written through one (T5)", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
        Assert.DoesNotContain(Directory.EnumerateFiles(_rig.Folder), f => Path.GetFileName(f).StartsWith('.'));
    }

    [Fact]
    public async Task No_state_directory_is_no_recordAsync()
    {
        _rig.Env.Clear();

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertNoRecord();
        Assert.Contains("no record: no state directory is known", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
    }
}
