using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The session-start hook's track check (spec I3, plan G8) and I5 through its Host seam (<see cref="SessionStartRig"/>):
/// no record, the same session firing again, a dead pid's, a reused pid's or another boot's record: replaced; a running
/// record of another session or a live opencode orchestrator: no record of its own, the refusal in the session's context
/// and on stderr, a <c>.taken.</c> file with <c>takenBy</c>; dead <c>.taken.</c> files of the track removed; an opencode
/// server that does not answer within 3 s is a context line, not a refusal; the password never shows; and
/// <c>export LEAN_WORKER_TRACK=&lt;track&gt;</c> appended to CLAUDE_ENV_FILE only when the record is written, never
/// through a link.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SessionStartHookTrackTests : IDisposable
{
    private const string Other = "sess-other";
    private const int OtherPid = 650;
    private const long OtherTicks = 65_000;

    private readonly SessionStartRig _rig = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    /// <summary>
    /// <paramref name="inner"/>, telling <paramref name="made"/> the due time of each timer made on it, before it is made.
    /// </summary>
    private sealed class MadeAtClock(TimerClock inner, Action<TimeSpan> made) : TimeProvider
    {
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            made(dueTime);
            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static string RefusalOf(string holder) =>
        "track repo already has a live orchestrator (" + holder + "); this session is not that track's orchestrator: end it or start it with another track";

    private void AssertOwnRecord()
    {
        JsonObject record = _rig.ReadRecord();
        Assert.Equal(SessionStartRig.Session, record["sessionId"]!.GetValue<string>());
        Assert.Equal(SessionStartRig.Claude, record["pid"]!.GetValue<int>());
        Assert.Equal(SessionStartRig.ClaudeTicks, record["startTicks"]!.GetValue<long>());
        Assert.False(record.ContainsKey("takenBy"));
    }

    // ---- replaced

    [Fact]
    public async Task The_same_session_firing_again_replaces_its_recordAsync()
    {
        // A resume: the same session id, its record still running under another live pid.
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), SessionStartRig.Session, OtherPid, OtherTicks);

        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        AssertOwnRecord();
        Assert.Equal(RunStatus.Stamp(SessionStartRig.Now), _rig.ReadRecord()["startedAt"]!.GetValue<string>());
        Assert.Empty(result.Output);
        Assert.Contains("(sess-own, pid 700, resume) is its orchestrator", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
        Assert.False(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
    }

    [Theory]
    [InlineData("dead pid")]
    [InlineData("reused pid")]
    [InlineData("another boot")]
    [InlineData("a zombie")]
    [InlineData("not JSON")]
    public async Task A_record_of_another_session_that_is_not_running_is_replacedAsync(string how)
    {
        if (how is "not JSON")
        {
            _ = Directory.CreateDirectory(_rig.Folder);
            await File.WriteAllTextAsync(_rig.RecordFile(), "{ not json", Token);
        }
        else
        {
            if (how is not "dead pid")
            {
                _rig.Proc.Add(OtherPid, how is "reused pid" ? OtherTicks + 1 : OtherTicks, state: how is "a zombie" ? 'Z' : 'S', comm: "claude");
            }

            _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks, boot: how is "another boot" ? "boot-B" : FakeProcRoot.DefaultBoot);
        }

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertOwnRecord();
        Assert.Empty(result.Output);
        Assert.Empty(Directory.EnumerateFiles(_rig.Folder, "*" + ClaudeRecordSource.TakenInfix + "*"));
    }

    // ---- refused

    [Fact]
    public async Task A_running_record_of_another_session_refuses_with_the_context_stderr_and_a_taken_fileAsync()
    {
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        string before = await File.ReadAllTextAsync(_rig.RecordFile(), Token);

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.Equal(before, await File.ReadAllTextAsync(_rig.RecordFile(), Token));
        string refusal = RefusalOf("Claude session sess-other, pid 650");
        Assert.Equal(refusal, result.Context);
        Assert.Equal(SessionStartRig.Prefix + refusal, Assert.Single(result.ErrorLines));
        string taken = _rig.TakenFile(SessionStartRig.Session);
        // #352: "+" is no track character, so the name is no track's record name.
        Assert.Matches("/repo\\+taken\\.[0-9a-f]{8}\\.json$", taken);
        Assert.True(File.Exists(taken));
        JsonObject o = _rig.ReadRecord(taken);
        Assert.Equal(["schema", "track", "sessionId", "pid", "transcriptPath", "startedAt", "startTicks", "bootId", "takenBy"], o.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal((SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks, Other),
            (o["sessionId"]!.GetValue<string>(), o["pid"]!.GetValue<int>(), o["startTicks"]!.GetValue<long>(), o["takenBy"]!.GetValue<string>()));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(taken));
    }

    [Fact]
    public async Task A_taken_file_reads_back_with_its_holder_and_running_by_the_pid_ruleAsync()
    {
        // Its row (marked "track-taken (held by <id>)") is ClaudeRecordLivenessTests'.
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        _ = await _rig.RunAsync();

        ClaudeRecordSource.Record taken = ClaudeRecordSource.ReadFile(_rig.TakenFile(SessionStartRig.Session), _rig.Proc.Fs, FakeProcRoot.DefaultBoot, ReadBudget.Default());

        Assert.Equal((Other, SessionStartRig.Session, StatusStates.Running), (taken.TakenBy, taken.SessionId, taken.State));
        Assert.Null(ClaudeRecordSource.ReadFile(_rig.RecordFile(), _rig.Proc.Fs, FakeProcRoot.DefaultBoot, ReadBudget.Default()).TakenBy);
    }

    [Fact]
    public async Task A_refused_session_firing_again_replaces_its_own_taken_fileAsync()
    {
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        _ = await _rig.RunAsync();
        string taken = _rig.TakenFile(SessionStartRig.Session);
        File.SetLastWriteTimeUtc(taken, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        _ = await _rig.RunAsync(SessionStartRig.Input(source: "clear"));

        Assert.True(File.GetLastWriteTimeUtc(taken).Year > 2020);
        _ = Assert.Single(Directory.EnumerateFiles(_rig.Folder, "*" + ClaudeRecordSource.TakenInfix + "*"));
    }

    [Fact]
    public async Task Dead_taken_files_of_the_track_are_removed_live_ones_and_other_tracks_keptAsync()
    {
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.Proc.Add(660, 66_000, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        string dead = _rig.TakenFile("sess-dead");
        string reused = _rig.TakenFile("sess-reused");
        string live = _rig.TakenFile("sess-live");
        string otherTrack = _rig.TakenFile("sess-dead", "elsewhere");
        _rig.WriteRecord(dead, "sess-dead", 555, 55_000, takenBy: Other);
        _rig.WriteRecord(reused, "sess-reused", 660, 1, takenBy: Other);
        _rig.WriteRecord(live, "sess-live", 660, 66_000, takenBy: Other);
        _rig.WriteRecord(otherTrack, "sess-dead", 555, 55_000, takenBy: Other, track: "elsewhere");

        _ = await _rig.RunAsync();

        Assert.False(File.Exists(dead));
        Assert.False(File.Exists(reused));
        Assert.True(File.Exists(live));
        Assert.True(File.Exists(otherTrack));
        Assert.True(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
    }

    [Fact]
    public async Task The_new_holder_removes_its_own_earlier_taken_fileAsync()
    {
        // Refused before while sess-other held the track; sess-other is gone now and this session (still live) fires again.
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        _rig.WriteRecord(_rig.TakenFile(SessionStartRig.Session), SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks, takenBy: Other);

        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        AssertOwnRecord();
        Assert.False(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
        Assert.Empty(result.Output);
    }

    // ---- the opencode side

    [Fact]
    public async Task A_live_opencode_orchestrator_of_the_track_refusesAsync()
    {
        List<string> asked = [];
        _rig.Opencode = (track, _) =>
        {
            asked.Add(track);
            return Task.FromResult<IReadOnlyList<string>>(["ses_oc1"]);
        };

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.Equal([SessionStartRig.Track], asked, StringComparer.Ordinal);
        Assert.False(File.Exists(_rig.RecordFile()));
        string refusal = RefusalOf("opencode session ses_oc1");
        Assert.Equal(refusal, result.Context);
        Assert.Equal(SessionStartRig.Prefix + refusal, Assert.Single(result.ErrorLines));
        Assert.Equal("ses_oc1", _rig.ReadRecord(_rig.TakenFile(SessionStartRig.Session))["takenBy"]!.GetValue<string>());
    }

    [Fact]
    public async Task No_live_opencode_orchestrator_lets_the_record_be_writtenAsync()
    {
        _rig.Opencode = (_, _) => Task.FromResult<IReadOnlyList<string>>([]);

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertOwnRecord();
        Assert.Empty(result.Output);
    }

    private const string NoAnswer = "no answer within 3 s";

    /// <summary>
    /// #388: the refusal of a server that could not be checked: the context line and the one stderr line.
    /// </summary>
    private static void AssertNotChecked(SessionStartRig.Result result, string why)
    {
        Assert.Equal($"lean-worker: could not check the opencode server for a live orchestrator of track repo ({why}), so the track was not checked and this session is not recorded as its orchestrator", result.Context);
        Assert.Equal(SessionStartRig.Prefix + $"no record: the opencode server could not be checked for a live orchestrator of track repo ({why}); this session is not recorded as its orchestrator (fail closed)",
            Assert.Single(result.ErrorLines));
    }

    [Fact]
    public async Task A_server_that_does_not_answer_within_3_s_refuses_and_writes_no_recordAsync()
    {
        TimerClock clock = new();
        TimeSpan? waitMade = null;
        _rig.Clock = new MadeAtClock(clock, due => waitMade ??= due == SessionStartHook.OpencodeWait ? clock.Now : null);
        TimeSpan? cancelledAt = null;
        _rig.Opencode = async (_, token) =>
        {
            await using CancellationTokenRegistration cancelled = token.Register(() => cancelledAt = clock.Now);
            await Task.Delay(Timeout.InfiniteTimeSpan, clock, token);
            return [];
        };
        SessionStartRig.Result? result = null;

        await clock.RunAsync(async () => result = await _rig.RunAsync());

        // Measured from the hook's own timer to the check's cancellation: under load the clock can fire that timer before
        // the check starts, or move on to a later timer after the hook has timed out, so neither the check's start nor the
        // clock's final time marks the 3 s.
        Assert.Equal(SessionStartHook.OpencodeWait, Assert.NotNull(cancelledAt) - Assert.NotNull(waitMade));
        Assert.Equal(TimeSpan.FromSeconds(3), SessionStartHook.OpencodeWait);
        Assert.False(File.Exists(_rig.RecordFile()));
        Assert.False(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
        AssertNotChecked(result!, NoAnswer);
    }

    [Fact]
    public async Task A_check_that_ignores_its_cancellation_is_bounded_and_refused_the_same_wayAsync()
    {
        // The other timeout shape: the token is not honoured, so the hook's own WaitAsync bound ends the wait.
        TimerClock clock = new();
        _rig.Clock = clock;
        bool answered = false;
        _rig.Opencode = async (_, _) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, clock, CancellationToken.None);
            answered = true;
            return [];
        };
        SessionStartRig.Result? result = null;

        await clock.RunAsync(async () => result = await _rig.RunAsync());

        Assert.False(answered);
        Assert.False(File.Exists(_rig.RecordFile()));
        Assert.False(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
        AssertNotChecked(result!, NoAnswer);
    }

    [Fact]
    public async Task An_unchecked_server_appends_nothing_and_removes_nothingAsync()
    {
        // An earlier start of this session held the track and was refused once; a dead session's .taken. file lies there
        // too. #388 refuses before Decide, so each stays byte for byte and the env file is not touched.
        _rig.WriteRecord(_rig.RecordFile(), SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks);
        _rig.WriteRecord(_rig.TakenFile(SessionStartRig.Session), SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks, takenBy: Other);
        _rig.WriteRecord(_rig.TakenFile(Other), Other, OtherPid, OtherTicks, takenBy: "sess-gone");
        string[] files = [_rig.RecordFile(), _rig.TakenFile(SessionStartRig.Session), _rig.TakenFile(Other)];
        List<string> before = [];
        foreach (string file in files)
        {
            before.Add(await File.ReadAllTextAsync(file, Token));
        }

        await File.WriteAllTextAsync(EnvFile, "export A=1\n", Token);
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;
        _rig.Opencode = (_, _) => Task.FromException<IReadOnlyList<string>>(new TimeoutException());

        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        AssertNotChecked(result, NoAnswer);
        for (int i = 0; i < files.Length; i++)
        {
            Assert.Equal(before[i], await File.ReadAllTextAsync(files[i], Token));
        }

        Assert.Equal(2, Directory.GetFiles(_rig.Folder, "*taken.*").Length);
        Assert.Equal("export A=1\n", await File.ReadAllTextAsync(EnvFile, Token));
    }

    [Theory]
    [InlineData("http", "the opencode 2 server's answer could not be used")]
    [InlineData("other", "the opencode 2 server's answer could not be used")]
    [InlineData("cancelled", NoAnswer)]
    [InlineData("timeout", NoAnswer)]
    public async Task A_failing_server_refuses_and_the_reason_carries_no_exception_detailAsync(string kind, string why)
    {
        const string detail = "detail-5c2 http://lw:" + SessionStartRig.Password + "@127.0.0.1:4296";
        Exception thrown = kind switch
        {
            "http" => new HttpRequestException(detail),
            "other" => new InvalidOperationException(detail),
            "cancelled" => new OperationCanceledException(detail),
            _ => new TimeoutException(detail),
        };
        _rig.Opencode = (_, _) => throw thrown;

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.False(File.Exists(_rig.RecordFile()));
        Assert.False(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
        AssertNotChecked(result, why);
        Assert.DoesNotContain("detail-5c2", result.Output + result.Error, StringComparison.Ordinal);
    }

    // ---- CLAUDE_ENV_FILE (I5)

    private string EnvFile => Path.Combine(_rig.Base, "claude-env.sh");

    [Fact]
    public async Task The_track_is_appended_to_the_env_file_when_the_record_is_writtenAsync()
    {
        await File.WriteAllTextAsync(EnvFile, "export A=1\n", Token);
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;

        _ = await _rig.RunAsync(args: ["--track", "repo/feat"]);

        Assert.Equal("export A=1\nexport LEAN_WORKER_TRACK=repo/feat\n", await File.ReadAllTextAsync(EnvFile, Token));
    }

    [Fact]
    public async Task A_missing_env_file_is_made_0600Async()
    {
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;

        _ = await _rig.RunAsync();

        Assert.Equal("export LEAN_WORKER_TRACK=repo\n", await File.ReadAllTextAsync(EnvFile, Token));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(EnvFile));
    }

    [Fact]
    public async Task A_refused_session_gets_no_export_only_an_unset_in_the_env_fileAsync()
    {
        await File.WriteAllTextAsync(EnvFile, string.Empty, Token);
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);

        _ = await _rig.RunAsync();

        // #353: no export, and the unset that drops a track an earlier start of the session may have exported.
        Assert.Equal("unset LEAN_WORKER_TRACK\n", await File.ReadAllTextAsync(EnvFile, Token));
    }

    [Fact]
    public async Task A_link_at_the_env_file_is_refused_and_the_record_keptAsync()
    {
        string target = Path.Combine(_rig.Base, "target.sh");
        await File.WriteAllTextAsync(target, "export B=2\n", Token);
        _ = File.CreateSymbolicLink(EnvFile, target);
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertOwnRecord();
        Assert.Equal("export B=2\n", await File.ReadAllTextAsync(target, Token));
        Assert.Contains(result.ErrorLines, l => l.StartsWith(SessionStartRig.Prefix + "LEAN_WORKER_TRACK not added to CLAUDE_ENV_FILE: ", StringComparison.Ordinal)
                                                 && l.Contains("is a symbolic link", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_relative_env_file_is_a_note_and_nothing_writtenAsync()
    {
        _rig.Env[SessionStartHook.EnvFileVariable] = "claude-env.sh";

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertOwnRecord();
        Assert.Contains(SessionStartRig.Prefix + "LEAN_WORKER_TRACK not added: CLAUDE_ENV_FILE is not an absolute path", result.ErrorLines, StringComparer.Ordinal);
    }
}
