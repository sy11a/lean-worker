using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The session-start hook's part of #273, #272, #271 and #274 through its Host seam (<see cref="SessionStartRig"/>):
/// the hook waits for the track's lock (the one <c>opencode2 orchestrator</c> takes) up to 5 s on its clock, then writes
/// nothing and says so in the session's context, and asks the opencode server under that lock; an opencode refusal
/// removes the session's own earlier record (a regular file with one link only); this track's <c>.taken.</c> files that
/// are read but unparseable go, while one naming another track, one that could not be read, a link, a second hard link and
/// one with a <c>&lt;name&gt;.lock</c> beside it stay; the walk takes the first Claude Code ancestor (command or exe)
/// within 8 hops over a nearer wrapper, else the skip list decides as before.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SessionStartHookPackTests : IDisposable
{
    private const string Holder = "ses_oc1";

    private readonly SessionStartRig _rig = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private string LockFile => OrchestratorFiles.LockPath(_rig.Folder, SessionStartRig.Track);

    private async Task<FileStream> HoldAsync()
    {
        _ = Directory.CreateDirectory(_rig.Folder);
        FileStream held = await HeldFile.OpenAsync(LockFile, TimeProvider.System, TimeSpan.Zero, OrchestratorFiles.What, OrchestratorFiles.Rule, Token);
        return held;
    }

    private static string RefusalOf(string holder) =>
        "track repo already has a live orchestrator (" + holder + "); this session is not that track's orchestrator: end it or start it with another track";

    private string[] TakenNames() =>
        [.. Directory.EnumerateFileSystemEntries(_rig.Folder, "*" + ClaudeRecordSource.TakenInfix + "*").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Makes <paramref name="link"/> a second hard link to <paramref name="existing"/> (<c>ln</c> from a fixed path, an
    /// argument list, no shell).
    /// </summary>
    internal static void HardLink(string existing, string link)
    {
        string ln = ((string[])["/usr/bin/ln", "/bin/ln"]).FirstOrDefault(p => File.Exists(p))
            ?? throw new InvalidOperationException("no ln at /usr/bin or /bin");
        ProcessStartInfo psi = new(ln) { UseShellExecute = false, RedirectStandardError = true };
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(existing);
        psi.ArgumentList.Add(link);
        using Process process = Process.Start(psi)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode is 0, "ln failed: " + error);
    }

    // ---- #273: the lock

    [Fact]
    public async Task On_the_lock_timeout_the_hook_writes_no_record_and_says_so_in_its_contextAsync()
    {
        await using FileStream held = await HoldAsync();
        List<string> asked = [];
        _rig.Opencode = (track, _) =>
        {
            asked.Add(track);
            return Task.FromResult<IReadOnlyList<string>>([]);
        };
        TimerClock clock = new();
        _rig.Clock = clock;
        SessionStartRig.Result? result = null;

        await clock.RunAsync(async () => result = await _rig.RunAsync());

        Assert.InRange(clock.Now, OrchestratorFiles.LockWait, OrchestratorFiles.LockWait + HeldFile.Poll);
        Assert.Equal(TimeSpan.FromSeconds(5), OrchestratorFiles.LockWait);
        Assert.False(File.Exists(_rig.RecordFile()));
        Assert.Empty(TakenNames());
        Assert.Empty(asked);
        Assert.Equal("lean-worker: the lock of track repo could not be had, so the track was not checked for another orchestrator and this session is not recorded as its orchestrator",
            result!.Context);
        Assert.StartsWith(SessionStartRig.Prefix + "no record written: ", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lock_released_within_the_wait_lets_the_hook_write_its_recordAsync()
    {
        FileStream held = await HoldAsync();
        TimerClock inner = new();
        ReleaseAtClock clock = new(inner, TimeSpan.FromSeconds(2), () => held.Dispose());
        _rig.Clock = clock;
        SessionStartRig.Result? result = null;

        try
        {
            await inner.RunAsync(async () => result = await _rig.RunAsync());
        }
        finally
        {
            await held.DisposeAsync();
        }

        Assert.True(clock.Released);
        Assert.InRange(inner.Now, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2) + (2 * HeldFile.Poll));
        Assert.Equal(SessionStartRig.Session, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
        Assert.Empty(result!.Output);
    }

    [Fact]
    public async Task The_hook_asks_the_opencode_server_under_the_track_lockAsync()
    {
        bool? heldWhileAsked = null;
        _rig.Opencode = async (_, token) =>
        {
            try
            {
                await using FileStream probe = await HeldFile.OpenAsync(LockFile, TimeProvider.System, TimeSpan.Zero, OrchestratorFiles.What, OrchestratorFiles.Rule, token);
                heldWhileAsked = false;
            }
            catch (IOException)
            {
                heldWhileAsked = true;
            }

            return [];
        };

        _ = await _rig.RunAsync();

        Assert.True(heldWhileAsked, "the opencode server was asked without the track's lock held");
        Assert.Equal(SessionStartRig.Session, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
        await using FileStream after = await HoldAsync();
    }

    // ---- #272: an opencode refusal and the session's own earlier record

    private void OpencodeHolds() => _rig.Opencode = (_, _) => Task.FromResult<IReadOnlyList<string>>([Holder]);

    [Fact]
    public async Task An_opencode_refusal_removes_the_same_sessions_earlier_recordAsync()
    {
        // This session held the track (its record, its own live pid); an opencode orchestrator took it since, and the
        // session fires the hook again (a resume).
        _rig.WriteRecord(_rig.RecordFile(), SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks);
        OpencodeHolds();

        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        Assert.False(File.Exists(_rig.RecordFile()));
        Assert.Equal(RefusalOf("opencode session " + Holder), result.Context);
        Assert.Equal(Holder, _rig.ReadRecord(_rig.TakenFile(SessionStartRig.Session))["takenBy"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("a link")]
    [InlineData("two links")]
    [InlineData("another session")]
    public async Task An_opencode_refusal_keeps_a_record_that_is_a_link_has_two_links_or_is_another_sessionsAsync(string how)
    {
        string record = _rig.RecordFile();
        string elsewhere = Path.Combine(_rig.Base, "elsewhere.json");
        if (how is "a link")
        {
            _rig.WriteRecord(elsewhere, SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks);
            _ = File.CreateSymbolicLink(record, elsewhere);
        }
        else if (how is "two links")
        {
            _rig.WriteRecord(record, SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks);
            HardLink(record, elsewhere);
        }
        else
        {
            // Another session's record whose pid is gone: replaced by a holder, never removed by this session's refusal.
            _rig.WriteRecord(record, "sess-other", 650, 65_000);
        }

        string? before = how is "a link" ? null : await File.ReadAllTextAsync(record, Token);
        OpencodeHolds();

        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        if (how is "a link")
        {
            Assert.Equal(EntryType.Symlink, PluginPins.Entry(record)!.Value.Type);
            Assert.Equal(SessionStartRig.Session, _rig.ReadRecord(elsewhere)["sessionId"]!.GetValue<string>());
            Assert.Contains("is a symbolic link; an orchestrator record is not written through one (T5)", Assert.Single(result.ErrorLines), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(before, await File.ReadAllTextAsync(record, Token));
        Assert.Equal(EntryType.Regular, PluginPins.Entry(record)!.Value.Type);
        Assert.Equal(RefusalOf("opencode session " + Holder), result.Context);
        Assert.True(File.Exists(_rig.TakenFile(SessionStartRig.Session)));
        Assert.Equal(how is "two links" ? before : null, File.Exists(elsewhere) ? await File.ReadAllTextAsync(elsewhere, Token) : null);
    }

    /// <summary>
    /// #272, the stderr line: an earlier record that cannot be removed (a directory, or a second hard link) is kept, the
    /// <c>.taken.</c> file is still written, and no line says "no record written".
    /// </summary>
    [Theory]
    [InlineData("a directory")]
    [InlineData("two links")]
    public async Task An_opencode_refusal_whose_earlier_record_cannot_be_removed_never_says_no_record_writtenAsync(string how)
    {
        string record = _rig.RecordFile();
        if (how is "a directory")
        {
            _ = Directory.CreateDirectory(record);
        }
        else
        {
            _rig.WriteRecord(record, SessionStartRig.Session, SessionStartRig.Claude, SessionStartRig.ClaudeTicks);
            HardLink(record, Path.Combine(_rig.Base, "elsewhere.json"));
        }

        OpencodeHolds();

        SessionStartRig.Result result = await _rig.RunAsync(SessionStartRig.Input(source: "resume"));

        Assert.True(how is "a directory" ? Directory.Exists(record) : File.Exists(record));
        // #354 (round 2): a folder at the record path is a read that failed (its content unknown): it refuses the session
        // before the opencode holder is looked at, and names the file; the holder it names is unknown.
        (string refusal, string takenBy) = how is "a directory"
            ? ($"track repo has an orchestrator record file that cannot be read ({record}: the record is not a regular file); this session is not that track's orchestrator: check the entry by hand, remove it when no live session holds the track, then start this session again, or start it with another track", "unknown")
            : (RefusalOf("opencode session " + Holder), Holder);
        Assert.Equal(refusal, result.Context);
        Assert.Equal(takenBy, _rig.ReadRecord(_rig.TakenFile(SessionStartRig.Session))["takenBy"]!.GetValue<string>());
        Assert.DoesNotContain(result.ErrorLines, l => l.Contains("no record written", StringComparison.Ordinal));
        // RemoveRegular skips what is not a regular file with one link (no throw), so the #272 line is not written either.
        Assert.DoesNotContain(result.ErrorLines, l => l.Contains("could not be removed", StringComparison.Ordinal));
    }

    // ---- #271: unparseable .taken. files

    private const string Junk = "sess-junk";

    private string JunkFile => _rig.TakenFile(Junk);

    /// <summary>
    /// A refused session's file of this track (pid 555, gone) without the key <paramref name="key"/>.
    /// </summary>
    private static string TakenWithout(string key)
    {
        JsonObject o = new() { ["schema"] = 1, ["track"] = SessionStartRig.Track, ["sessionId"] = Junk, ["pid"] = 555, ["takenBy"] = "sess-holder" };
        _ = o.Remove(key);
        return o.ToJsonString();
    }

    /// <summary>
    /// The <c>.taken.</c> entry of <paramref name="how"/>; <paramref name="target"/> is where a link or a second link
    /// leads.
    /// </summary>
    private async Task KeptEntryAsync(string how, string target)
    {
        if (how is "another track, unparseable")
        {
            await File.WriteAllTextAsync(JunkFile, new JsonObject { ["schema"] = 1, ["track"] = "elsewhere" }.ToJsonString(), Token);
        }
        else if (how is "another track, dead")
        {
            _rig.WriteRecord(JunkFile, Junk, 555, 55_000, takenBy: "sess-holder", track: "elsewhere");
        }
        else if (how is "could not be read")
        {
            Assert.SkipWhen(Environment.UserName is "root", "root reads a file of mode 0000");
            await File.WriteAllTextAsync(JunkFile, "{ not json", Token);
            File.SetUnixFileMode(JunkFile, UnixFileMode.None);
        }
        else if (how is "a link")
        {
            await File.WriteAllTextAsync(target, "{ not json", Token);
            _ = File.CreateSymbolicLink(JunkFile, target);
        }
        else if (how is "two links")
        {
            await File.WriteAllTextAsync(JunkFile, "{ not json", Token);
            HardLink(JunkFile, target);
        }
        else if (how is "a FIFO")
        {
            await Fifo.MakeAsync(JunkFile);
        }
        else
        {
            // The name is also the record name of the track "repo.taken.<8 hex>" (I1 allows it), whose hook made the lock.
            await File.WriteAllTextAsync(JunkFile, "{ not json", Token);
            await File.WriteAllTextAsync(Path.ChangeExtension(JunkFile, ".lock"), string.Empty, Token);
        }
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("empty")]
    [InlineData("a JSON array")]
    [InlineData("no schema")]
    [InlineData("no pid")]
    [InlineData("no takenBy")]
    [InlineData("over 1 MiB")]
    public async Task An_unparseable_taken_file_of_the_own_track_is_removedAsync(string how)
    {
        _ = Directory.CreateDirectory(_rig.Folder);
        // "no takenBy": shaped as a record (its pid gone), but a .taken. name and no takenBy.
        string content = how switch
        {
            "not JSON" => "{ not json",
            "empty" => string.Empty,
            "a JSON array" => "[1,2]",
            "over 1 MiB" => "{\"pad\":\"" + new string('x', (1024 * 1024) + 1) + "\"}",
            "no takenBy" => TakenWithout("takenBy"),
            "no schema" => TakenWithout("schema"),
            _ => TakenWithout("pid"),
        };
        await File.WriteAllTextAsync(JunkFile, content, Token);
        Assert.Equal(EntryType.Regular, PluginPins.Entry(JunkFile)!.Value.Type);

        SessionStartRig.Result result = await _rig.RunAsync();

        Assert.False(File.Exists(JunkFile));
        Assert.Equal(SessionStartRig.Session, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("another track, unparseable")]
    [InlineData("another track, dead")]
    [InlineData("could not be read")]
    [InlineData("a link")]
    [InlineData("two links")]
    [InlineData("a FIFO")]
    [InlineData("a lock beside it")]
    public async Task A_taken_file_naming_another_track_unreadable_linked_or_with_a_lock_beside_it_is_keptAsync(string how)
    {
        _ = Directory.CreateDirectory(_rig.Folder);
        string target = Path.Combine(_rig.Base, "target.json");
        await KeptEntryAsync(how, target);
        EntryType type = PluginPins.Entry(JunkFile)!.Value.Type;

        _ = await _rig.RunAsync();

        Assert.Equal(type, PluginPins.Entry(JunkFile)?.Type);
        Assert.Equal(SessionStartRig.Session, _rig.ReadRecord()["sessionId"]!.GetValue<string>());
        Assert.Equal(how is "a link" or "two links" ? "{ not json" : null, File.Exists(target) ? await File.ReadAllTextAsync(target, Token) : null);
    }

    // ---- #274: the Claude Code ancestor first

    private const int Wrapper = 750;

    /// <summary>
    /// The exe link of fake process <paramref name="pid"/>, pointing at <paramref name="target"/> (it need not exist).
    /// </summary>
    private void Exe(int pid, string target) =>
        File.CreateSymbolicLink(Path.Combine(_rig.Proc.Root, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "exe"), target);

    /// <summary>
    /// Claude Code (pid 700) as <paramref name="how"/> tells it: by its command name, by its exe's name, or by its exe in
    /// the native installer's versions folder (then its command is the version or node).
    /// </summary>
    private void Claude(string how)
    {
        string comm = how switch
        {
            "comm" => "claude",
            "exe name" => "node",
            _ => "2.1.3",
        };
        _rig.Proc.Add(SessionStartRig.Claude, SessionStartRig.ClaudeTicks, comm: comm, ppid: 1);
        string? exe = how switch
        {
            "comm" => null,
            "exe name" => "/home/u/.local/bin/claude",
            _ => "/home/u/.local/share/claude/versions/2.1.3",
        };
        if (exe is null)
        {
            return;
        }

        Exe(SessionStartRig.Claude, exe);
    }

    public static TheoryData<string, string> WrappedClaude
    {
        get
        {
            TheoryData<string, string> data = [];
            foreach (string wrapper in new[] { "timeout", "nice", "flock", "node" })
            {
                foreach (string how in new[] { "comm", "exe name", "versions path" })
                {
                    data.Add(wrapper, how);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(WrappedClaude))]
    public async Task The_claude_ancestor_wins_over_a_nearer_wrapperAsync(string wrapper, string how)
    {
        // hook (900) <- bash (800) <- the wrapper (750) <- Claude Code (700).
        _rig.Proc.Add(SessionStartRig.Shell, 80_000, comm: "bash", ppid: Wrapper);
        _rig.Proc.Add(Wrapper, 75_000, comm: wrapper, ppid: SessionStartRig.Claude);
        Exe(Wrapper, "/usr/bin/" + wrapper);
        Claude(how);

        _ = await _rig.RunAsync();

        JsonObject record = _rig.ReadRecord();
        Assert.Equal(SessionStartRig.Claude, record["pid"]!.GetValue<int>());
        Assert.Equal(SessionStartRig.ClaudeTicks, record["startTicks"]!.GetValue<long>());
    }

    /// <summary>
    /// The hook (900) under the wrapper (500) under <paramref name="shells"/> shells (499, 498, ...) under claude (100):
    /// claude is the hook's ancestor number <paramref name="shells"/> + 2.
    /// </summary>
    private void WrappedChain(string wrapper, int shells)
    {
        _rig.Proc.Add(SessionStartRig.Self, 1_000, comm: "LeanWorker", ppid: 500);
        _rig.Proc.Add(500, 1_500, comm: wrapper, ppid: shells is 0 ? 100 : 499);
        for (int i = 0; i < shells; i++)
        {
            int pid = 499 - i;
            _rig.Proc.Add(pid, 2_000 + i, comm: "sh", ppid: i == shells - 1 ? 100 : pid - 1);
        }

        _rig.Proc.Add(100, 4_242, comm: "claude", ppid: 1);
    }

    [Theory]
    [InlineData("timeout", 6, 100)]
    [InlineData("node", 6, 100)]
    [InlineData("timeout", 7, 500)]
    [InlineData("node", 10, 500)]
    public async Task Within_8_hops_claude_wins_beyond_them_the_skip_list_decidesAsync(string wrapper, int shells, int expected)
    {
        WrappedChain(wrapper, shells);

        _ = await _rig.RunAsync();

        Assert.Equal(expected, _rig.ReadRecord()["pid"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("node")]
    public async Task With_no_claude_ancestor_the_first_one_not_skipped_is_recorded_as_beforeAsync(string wrapper)
    {
        // hook (900) <- bash (800) <- the wrapper (750) <- node (700, not Claude by command or exe) <- init.
        _rig.Proc.Add(SessionStartRig.Shell, 80_000, comm: "bash", ppid: Wrapper);
        _rig.Proc.Add(Wrapper, 75_000, comm: wrapper, ppid: SessionStartRig.Claude);
        _rig.Proc.Add(SessionStartRig.Claude, SessionStartRig.ClaudeTicks, comm: "node", ppid: 1);
        Exe(SessionStartRig.Claude, "/usr/bin/node");

        _ = await _rig.RunAsync();

        Assert.Equal(Wrapper, _rig.ReadRecord()["pid"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("claude", null, true)]
    [InlineData("node", "/home/u/.local/bin/claude", true)]
    [InlineData("2.1.3", "/home/u/.local/share/claude/versions/2.1.3", true)]
    [InlineData("node", "/usr/bin/node", false)]
    [InlineData("node", null, false)]
    [InlineData("node", "", false)]
    [InlineData("node", "claude", false)]
    [InlineData("node", "versions/2.1.3", false)]
    [InlineData("Claude", null, false)]
    [InlineData("claude-code", "/usr/bin/claude-code", false)]
    [InlineData("node", "/x/claude-code/versions/2.1.3", false)]
    [InlineData("node", "/x/claude/version/2.1.3", false)]
    [InlineData("node", "/x/claude/versions/2.1.3/node", false)]
    public void Claude_code_is_its_command_name_its_exe_name_or_an_exe_in_its_versions_folder(string command, string? exe, bool expected) =>
        Assert.Equal(expected, ClaudeAncestor.IsClaude(command, exe));

    [Fact]
    public void The_exe_of_a_process_is_its_link_target_not_followed_and_null_when_it_cannot_be_read()
    {
        Exe(SessionStartRig.Claude, "/nowhere/claude");

        Assert.Equal("/nowhere/claude", _rig.Proc.Fs.Exe(SessionStartRig.Claude));
        Assert.Null(_rig.Proc.Fs.Exe(SessionStartRig.Shell));
        Assert.Null(_rig.Proc.Fs.Exe(12_345));
        Assert.Null(_rig.Proc.Fs.Exe(0));
    }
}
