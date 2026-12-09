using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The session-start hook (<see cref="SessionStartRig"/>): #354, a whole record of another session whose pid cannot be
/// checked (stale) refuses the session, as does a record file whose read failed or that is no regular file with one link,
/// while a regular single-link file whose content is no record is replaced (<c>ReadFailed</c> and <c>Unparseable</c>
/// never both set); #353, a refused session's
/// env file ends with <c>unset LEAN_WORKER_TRACK</c>, a session that is not refused gets no unset; #352, a refused
/// session's file is <c>&lt;track@&gt;+taken.&lt;8 hex&gt;.json</c>, a name no valid track has, so the record of a track
/// named <c>&lt;t&gt;.taken.&lt;8 hex&gt;</c> stays when track <c>&lt;t&gt;</c>'s hook refuses a session; files of the old
/// name <c>&lt;track@&gt;.taken.&lt;8 hex&gt;.json</c> are removed under the #271 rules, and the session's own one goes.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SessionStartHookResidueTests : IDisposable
{
    private const string Other = "sess-other";
    private const int OtherPid = 650;
    private const long OtherTicks = 65_000;

    private readonly SessionStartRig _rig = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private string EnvFile => Path.Combine(_rig.Base, "claude-env.sh");

    private void AssertOwnRecord()
    {
        JsonObject record = _rig.ReadRecord();
        Assert.Equal(SessionStartRig.Session, record["sessionId"]!.GetValue<string>());
        Assert.Equal(SessionStartRig.Claude, record["pid"]!.GetValue<int>());
        Assert.False(record.ContainsKey("takenBy"));
    }

    private string[] TakenNames() =>
        [.. Directory.EnumerateFileSystemEntries(_rig.Folder, "*taken.*").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private string LegacyFile(string session) => OrchestratorFiles.LegacyTakenPath(_rig.Folder, SessionStartRig.Track, session);

    /// <summary>
    /// The 8 hex digits a refused session's file name carries for <paramref name="session"/> (SHA-256, lower case).
    /// </summary>
    private static string Hash(string session) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..8].ToLowerInvariant();

    // ---- #354: a whole record whose pid cannot be checked refuses; a file with no usable record is replaced

    [Theory]
    [InlineData("its pid cannot be checked")]
    [InlineData("the record has no startedAt; its pid cannot be told from a reused one")]
    public async Task A_whole_record_of_another_session_whose_pid_cannot_be_checked_refuses_the_sessionAsync(string problem)
    {
        string file = _rig.RecordFile();
        if (problem is "its pid cannot be checked")
        {
            _rig.Proc.AddUnreadable(OtherPid);
            _rig.WriteRecord(file, Other, OtherPid, OtherTicks);
        }
        else
        {
            // An old record (no startTicks or bootId) and no startedAt, its pid a live process.
            _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
            _ = Directory.CreateDirectory(_rig.Folder);
            await File.WriteAllTextAsync(file, new JsonObject { ["schema"] = 1, ["track"] = SessionStartRig.Track, ["sessionId"] = Other, ["pid"] = OtherPid }.ToJsonString(), Token);
        }

        string before = await File.ReadAllTextAsync(file, Token);
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.Equal(before, await File.ReadAllTextAsync(file, Token));
        string refusal = $"track repo has an orchestrator record that cannot be judged ({file}: {problem}; Claude session {Other}, pid {OtherPid}); this session is not that track's orchestrator: if that session is gone, remove the file and start this session again, or start it with another track";
        Assert.Equal(refusal, result.Context);
        Assert.Equal(SessionStartRig.Prefix + refusal, Assert.Single(result.ErrorLines));
        JsonObject taken = _rig.ReadRecord(_rig.TakenFile(SessionStartRig.Session));
        Assert.Equal((SessionStartRig.Session, Other), (taken["sessionId"]!.GetValue<string>(), taken["takenBy"]!.GetValue<string>()));
        Assert.Equal("unset LEAN_WORKER_TRACK\n", await File.ReadAllTextAsync(EnvFile, Token));
    }

    /// <summary>
    /// A regular file with one link whose content was read and is no record (#271: it names no holder), or the same
    /// session's record, is replaced. #354 round 2: "a FIFO" and "unreadable" moved to
    /// <see cref="A_record_file_whose_read_failed_or_that_is_no_regular_single_link_file_refuses_the_sessionAsync"/>.
    /// </summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("a JSON array")]
    [InlineData("not JSON")]
    [InlineData("no pid")]
    [InlineData("no track")]
    [InlineData("no schema")]
    [InlineData("the same session, its pid not checkable")]
    public async Task A_file_with_no_usable_record_or_the_same_sessions_is_replacedAsync(string how)
    {
        string file = _rig.RecordFile();
        _ = Directory.CreateDirectory(_rig.Folder);
        JsonObject whole = new() { ["schema"] = 1, ["track"] = SessionStartRig.Track, ["sessionId"] = Other, ["pid"] = OtherPid, ["startTicks"] = OtherTicks, ["bootId"] = FakeProcRoot.DefaultBoot };
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        if (how is "the same session, its pid not checkable")
        {
            _rig.Proc.Remove(OtherPid);
            _rig.Proc.AddUnreadable(OtherPid);
            _rig.WriteRecord(file, SessionStartRig.Session, OtherPid, OtherTicks);
        }
        else
        {
            if (how.StartsWith("no ", StringComparison.Ordinal))
            {
                _ = whole.Remove(how["no ".Length..]);
            }

            string content = how switch
            {
                "empty" => string.Empty,
                "a JSON array" => "[1,2]",
                "not JSON" => "{ not json",
                _ => whole.ToJsonString(),
            };
            await File.WriteAllTextAsync(file, content, Token);
            Assert.Equal<(EntryType, uint)?>((EntryType.Regular, 1u), PluginPins.Entry(file));
        }

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertOwnRecord();
        Assert.Empty(result.Output);
        Assert.Empty(TakenNames());
    }

    private static string TwoLinkContent(string how)
    {
        return how switch
        {
            "two links, empty" => string.Empty,
            "two links, no pid" => new JsonObject { ["schema"] = 1, ["track"] = SessionStartRig.Track }.ToJsonString(),
            "two links, over the limit" => new string(' ', (1024 * 1024) + 1),
            _ => "{ not json",
        };
    }

    /// <summary>
    /// #354 round 2: a record file whose content could not be read (no access, a folder: <c>ReadFailed</c>), or whose
    /// content reads as no record but that is no regular file with one link (a FIFO, a second hard link:
    /// <c>Unparseable</c>), may be a live holder's record: the session is refused, the refusal names the file, and the
    /// entry is left as it was (nothing written to it; only the session's own refused file is written). #366: the refusal
    /// names the shape, and its advice is to check the entry, not "if that session is gone" (no session names it).
    /// </summary>
    [Theory]
    [InlineData("unreadable", "that cannot be read", "the record cannot be read")]
    [InlineData("a folder", "that cannot be read", "the record is not a regular file")]
    [InlineData("a FIFO", "that is empty or not a regular file", "the record is empty or not a regular file")]
    [InlineData("two links, empty", "that is empty or not a regular file", "the record is empty or not a regular file")]
    [InlineData("two links, no record", "that was read, but is not a regular file with one link", "the record is not a JSON object")]
    [InlineData("two links, no pid", "that was read, but is not a regular file with one link", "the record has no schema 1, track or pid")]
    [InlineData("two links, over the limit", "that cannot be read", "the record is larger than 1 MiB")]
    public async Task A_record_file_whose_read_failed_or_that_is_no_regular_single_link_file_refuses_the_sessionAsync(string how, string shape, string problem)
    {
        string file = _rig.RecordFile();
        _ = Directory.CreateDirectory(_rig.Folder);
        string elsewhere = Path.Combine(_rig.Base, "elsewhere.json");
        string? content = null;
        if (how is "unreadable")
        {
            Assert.SkipWhen(Environment.UserName is "root", "root reads a file of mode 0000");
            _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
            _rig.WriteRecord(file, Other, OtherPid, OtherTicks);
            File.SetUnixFileMode(file, UnixFileMode.None);
        }
        else if (how is "a folder")
        {
            _ = Directory.CreateDirectory(file);
        }
        else if (how is "a FIFO")
        {
            await Fifo.MakeAsync(file);
        }
        else
        {
            content = TwoLinkContent(how);
            await File.WriteAllTextAsync(file, content, Token);
            SessionStartHookPackTests.HardLink(file, elsewhere);
        }

        (EntryType Type, uint Links)? entry = PluginPins.Entry(file);
        long? length = how is "unreadable" ? new FileInfo(file).Length : null;
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;

        SessionStartRig.Result result = await _rig.RunAsync();

        string refusal = $"track repo has an orchestrator record file {shape} ({file}: {problem}); this session is not that track's orchestrator: check the entry by hand, remove it when no live session holds the track, then start this session again, or start it with another track";
        Assert.Equal(refusal, result.Context);
        Assert.DoesNotContain("if that session is gone", result.Context, StringComparison.Ordinal);
        Assert.Equal(SessionStartRig.Prefix + refusal, Assert.Single(result.ErrorLines));
        // The entry is as it was.
        Assert.Equal(entry, PluginPins.Entry(file));
        if (how is "unreadable")
        {
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(file));
            Assert.Equal(length, new FileInfo(file).Length);
        }
        else if (content is not null)
        {
            Assert.Equal(content, await File.ReadAllTextAsync(file, Token));
            Assert.Equal(content, await File.ReadAllTextAsync(elsewhere, Token));
        }
        else if (how is "a folder")
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(file));
        }

        // Only the session's own refused file is written; the holder it names is unknown.
        Assert.Equal([Path.GetFileName(_rig.TakenFile(SessionStartRig.Session))], TakenNames(), StringComparer.Ordinal);
        JsonObject taken = _rig.ReadRecord(_rig.TakenFile(SessionStartRig.Session));
        Assert.Equal((SessionStartRig.Session, "unknown"), (taken["sessionId"]!.GetValue<string>(), taken["takenBy"]!.GetValue<string>()));
        Assert.Equal("unset LEAN_WORKER_TRACK\n", await File.ReadAllTextAsync(EnvFile, Token));
    }

    // ---- #354 round 2: ReadFailed and Unparseable are never both set

    /// <summary>
    /// The record entry at <paramref name="file"/> as <paramref name="how"/> says.
    /// </summary>
    private async Task EntryAsync(string how, string file)
    {
        _ = Directory.CreateDirectory(_rig.Folder);
        if (how is "unreadable")
        {
            Assert.SkipWhen(Environment.UserName is "root", "root reads a file of mode 0000");
            _rig.WriteRecord(file, Other, OtherPid, OtherTicks);
            File.SetUnixFileMode(file, UnixFileMode.None);
        }
        else if (how is "a FIFO")
        {
            await Fifo.MakeAsync(file);
        }
        else if (how is "a folder")
        {
            _ = Directory.CreateDirectory(file);
        }
        else if (how is "a link")
        {
            string target = Path.Combine(_rig.Base, "target.json");
            _rig.WriteRecord(target, Other, OtherPid, OtherTicks);
            _ = File.CreateSymbolicLink(file, target);
        }
        else if (how is "valid content")
        {
            _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
            _rig.WriteRecord(file, Other, OtherPid, OtherTicks);
        }
        else if (how is not "missing")
        {
            string text = how switch
            {
                "not JSON" => "{ not json",
                "empty" => string.Empty,
                _ => new JsonObject { ["schema"] = 1, ["track"] = SessionStartRig.Track, ["sessionId"] = Other }.ToJsonString(),
            };
            await File.WriteAllTextAsync(file, text, Token);
        }
    }

    [Theory]
    [InlineData("unreadable", true, false)]
    [InlineData("a folder", true, false)]
    [InlineData("a link", true, false)]
    [InlineData("a FIFO", false, true)]
    [InlineData("valid content", false, false)]
    [InlineData("not JSON", false, true)]
    [InlineData("empty", false, true)]
    [InlineData("no pid", false, true)]
    [InlineData("missing", false, false)]
    public async Task A_records_ReadFailed_and_Unparseable_are_never_both_setAsync(string how, bool readFailed, bool unparseable)
    {
        string file = _rig.RecordFile();
        await EntryAsync(how, file);

        ClaudeRecordSource.Record record = ClaudeRecordSource.ReadFile(file, _rig.Proc.Fs, FakeProcRoot.DefaultBoot, ReadBudget.Default());

        Assert.Equal((readFailed, unparseable), (record.ReadFailed, record.Unparseable));
        Assert.False(record.ReadFailed && record.Unparseable);
        Assert.Equal(how is "valid content" ? StatusStates.Running : StatusStates.Stale, record.State);
        Assert.Equal(how is "valid content" ? OtherPid : null, record.Pid);
    }

    /// <summary>
    /// A file whose length changes between the reader's stat and its read ("changed while it was read"): a sysfs file
    /// reports 4096 bytes and gives fewer. Its content is unknown, so it is <c>ReadFailed</c>, never <c>Unparseable</c>.
    /// </summary>
    [Fact]
    public void A_record_file_that_changed_while_it_was_read_is_ReadFailed_not_Unparseable()
    {
        const string Sys = "/sys/devices/system/cpu/online";
        // sysfs reports a page (4096) for a file of a few bytes (File.ReadAllBytes itself throws on that mismatch).
        Assert.SkipUnless(File.Exists(Sys) && new FileInfo(Sys).Length is 4096, "needs a sysfs file that reports 4096 bytes");

        ClaudeRecordSource.Record record = ClaudeRecordSource.ReadFile(Sys, _rig.Proc.Fs, FakeProcRoot.DefaultBoot, ReadBudget.Default());

        Assert.Equal("the record changed while it was read", record.Problem);
        Assert.True(record.ReadFailed);
        Assert.False(record.Unparseable);
        Assert.Null(record.Pid);
    }

    // ---- #353: a refused session unsets the track

    [Fact]
    public async Task A_session_refused_after_it_exported_the_track_ends_its_env_file_with_the_unsetAsync()
    {
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;
        _ = await _rig.RunAsync();
        Assert.Equal("export LEAN_WORKER_TRACK=repo\n", await File.ReadAllTextAsync(EnvFile, Token));
        // A live opencode orchestrator took the track since; the session fires again (a resume).
        _rig.Opencode = (_, _) => Task.FromResult<IReadOnlyList<string>>(["ses_oc1"]);

        _ = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        string[] lines = (await File.ReadAllTextAsync(EnvFile, Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["export LEAN_WORKER_TRACK=repo", "unset LEAN_WORKER_TRACK"], lines, StringComparer.Ordinal);
        Assert.Equal("unset LEAN_WORKER_TRACK", lines[^1]);
    }

    [Fact]
    public async Task A_session_that_is_not_refused_gets_no_unset_and_a_later_hold_exports_againAsync()
    {
        await File.WriteAllTextAsync(EnvFile, "export A=1\n", Token);
        _rig.Env[SessionStartHook.EnvFileVariable] = EnvFile;
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        _ = await _rig.RunAsync();
        Assert.Equal("export A=1\nunset LEAN_WORKER_TRACK\n", await File.ReadAllTextAsync(EnvFile, Token));
        // The holder is gone; the session fires again and takes the track.
        _rig.Proc.Remove(OtherPid);

        _ = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        AssertOwnRecord();
        Assert.Equal("export A=1\nunset LEAN_WORKER_TRACK\nexport LEAN_WORKER_TRACK=repo\n", await File.ReadAllTextAsync(EnvFile, Token));
        // A third start that holds again adds an export and no unset.
        _ = await _rig.RunAsync(SessionStartRig.Input(source: "compact"));
        string text = await File.ReadAllTextAsync(EnvFile, Token);
        Assert.EndsWith("export LEAN_WORKER_TRACK=repo\nexport LEAN_WORKER_TRACK=repo\n", text, StringComparison.Ordinal);
        _ = Assert.Single(text.Split('\n'), l => l.StartsWith("unset", StringComparison.Ordinal));
    }

    // ---- #352: the refused session's file name is no track's record name

    [Theory]
    [InlineData("repo", "sess-own")]
    [InlineData("repo/feat", "sess-own")]
    [InlineData("a.b_c-d/x.taken.0123abcd", "s")]
    public void A_refused_sessions_file_name_is_no_valid_tracks_record_name(string track, string session)
    {
        string taken = OrchestratorFiles.TakenPath(_rig.Folder, track, session);
        string name = Path.GetFileName(taken);

        Assert.Equal(RunRecords.TrackFolder(track) + "+taken." + Hash(session) + ".json", name);
        // The record name of a track t is <t with '/' as '@'>.json: the stem would be that track, which I1 refuses.
        string asTrack = name[..^".json".Length].Replace('@', '/');
        Assert.False(OwnerKeys.ValidTrack(asTrack), asTrack);
        Assert.Null(ClaudeRecordSource.RecordPath(_rig.State, asTrack));
        Assert.False(OwnerKeys.ValidTrack("repo+taken.0123abcd"));
        Assert.False(OwnerKeys.ValidTrack("repo/feat+taken.0123abcd"));
        // The old name was a valid track's record name.
        Assert.True(OwnerKeys.ValidTrack("repo.taken.0123abcd"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_record_of_a_track_named_like_an_old_taken_file_stays_when_the_shorter_tracks_hook_refusesAsync(bool live)
    {
        // Track "repo.taken.<8 hex of sess-own>": its record has the old refused-file name of sess-own in track repo.
        string dotted = SessionStartRig.Track + ".taken." + Hash(SessionStartRig.Session);
        string dottedRecord = _rig.RecordFile(dotted);
        Assert.Equal(LegacyFile(SessionStartRig.Session), dottedRecord);
        if (live)
        {
            _rig.Proc.Add(670, 67_000, comm: "claude");
        }

        _rig.WriteRecord(dottedRecord, "sess-dotted", 670, 67_000, track: dotted);
        string before = await File.ReadAllTextAsync(dottedRecord, Token);
        _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.StartsWith("track repo already has a live orchestrator (Claude session sess-other", result.Context, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(dottedRecord, Token));
        string taken = _rig.TakenFile(SessionStartRig.Session);
        Assert.NotEqual(dottedRecord, taken, StringComparer.Ordinal);
        Assert.Equal(Other, _rig.ReadRecord(taken)["takenBy"]!.GetValue<string>());
    }

    // ---- #352: files of the old name

    /// <summary>
    /// An old-name file of track repo for session <c>sess-x</c> as <paramref name="how"/> says.
    /// </summary>
    private async Task<string> LegacyEntryAsync(string how)
    {
        string file = LegacyFile("sess-x");
        _ = Directory.CreateDirectory(_rig.Folder);
        _rig.Proc.Add(660, 66_000, comm: "claude");
        if (how.StartsWith("not JSON", StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(file, "{ not json", Token);
            if (how is not "not JSON")
            {
                // The name is also the record name of the track "repo.taken.<8 hex>", whose hook made the lock.
                await File.WriteAllTextAsync(Path.ChangeExtension(file, ".lock"), string.Empty, Token);
            }

            return file;
        }

        (int pid, long ticks, string? takenBy, string track) = how switch
        {
            "dead" => (555, 55_000L, Other, SessionStartRig.Track),
            "reused pid" => (660, 1L, Other, SessionStartRig.Track),
            "live" => (660, 66_000L, Other, SessionStartRig.Track),
            "naming another track" => (555, 55_000L, Other, "elsewhere"),
            _ => (555, 55_000L, null, SessionStartRig.Track),
        };
        _rig.WriteRecord(file, "sess-x", pid, ticks, takenBy: takenBy, track: track);
        return file;
    }

    [Theory]
    [InlineData("dead", true)]
    [InlineData("reused pid", true)]
    [InlineData("no takenBy", true)]
    [InlineData("not JSON", true)]
    [InlineData("live", false)]
    [InlineData("naming another track", false)]
    [InlineData("not JSON, a lock beside it", false)]
    public async Task Old_name_taken_files_of_the_track_are_removed_under_the_271_rulesAsync(string how, bool removed)
    {
        string file = await LegacyEntryAsync(how);
        string? content = await File.ReadAllTextAsync(file, Token);

        SessionStartRig.Result result = await _rig.RunAsync();

        AssertOwnRecord();
        Assert.Empty(result.Output);
        Assert.Equal(removed ? null : content, File.Exists(file) ? await File.ReadAllTextAsync(file, Token) : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_sessions_own_old_name_file_goes_whether_it_holds_or_is_refusedAsync(bool refused)
    {
        // Refused before (under the old name) while sess-other held the track; this session fires again.
        string legacy = LegacyFile(SessionStartRig.Session);
        _rig.WriteRecord(legacy, SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks, takenBy: Other);
        _rig.WriteRecord(_rig.RecordFile(), Other, OtherPid, OtherTicks);
        if (refused)
        {
            _rig.Proc.Add(OtherPid, OtherTicks, comm: "claude");
        }

        _ = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        Assert.False(File.Exists(legacy));
        if (refused)
        {
            Assert.Equal(Other, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
            Assert.Equal([Path.GetFileName(_rig.TakenFile(SessionStartRig.Session))], TakenNames(), StringComparer.Ordinal);
        }
        else
        {
            AssertOwnRecord();
            Assert.Empty(TakenNames());
        }
    }
}
