using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #318 (wakes pack 3): the end of a group through a fake process table (<see cref="FakeGroupTable"/>, no real process
/// read or signalled; the waits on a <see cref="TimerClock"/>). The SIGKILL rule (<see cref="ProcessGroup.FinishAsync"/>,
/// M1/M2): the moment is read before the SIGTERM; the SIGKILL goes when (a live member left or none, #368 n1) the holder of the id is
/// absent or gone or started not later than the moment, and every member is in session pgid. A member started after the
/// moment withholds nothing; an unrelated unreadable entry withholds nothing (m-a); the holder unreadable withholds unless
/// an early member is alive; the moment unreadable lets only an absent holder pass; the listing unreadable withholds.
/// <see cref="ProcessGroup.LeftBehind"/> keeps its strict rule (#313, m3: a gone entry is absent). m-b: a withheld
/// SIGKILL is named in the run's note.
/// </summary>
public sealed class ProcessGroupFinishTests : IDisposable
{
    /// <summary>
    /// The group's id (and session: setsid in place).
    /// </summary>
    private const int G = 500;

    /// <summary>
    /// The moment of the SIGTERM (clock ticks since boot), and starts before and after it.
    /// </summary>
    private const long Moment = 1000;

    private const long Early = 900;

    private const long Late = 1100;

    private const string Term = "TERM 500";

    private const string Kill = "KILL 500";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static ProcProbe Member(long start, int session = G, char state = 'S') => FakeGroupTable.Proc(G, session, start, state);

    private static ProcProbe Unreadable => ProcProbe.Failed("permission denied");

    /// <summary>
    /// A table holding <paramref name="before"/> until the SIGTERM, <paramref name="afterTerm"/> from it on (what the
    /// group did on it); on the SIGKILL every member of the group dies.
    /// </summary>
    private static FakeGroupTable Table(Dictionary<int, ProcProbe> before, Dictionary<int, ProcProbe> afterTerm, long? uptime = Moment)
    {
        FakeGroupTable table = new() { Uptime = uptime };
        Set(table, before);
        table.OnSignal = signal =>
        {
            if (signal is "TERM")
            {
                Set(table, afterTerm);
                return;
            }

            foreach (int pid in table.Entries.Where(e => e.Value.Kind is ProbeKind.Present && e.Value.Stat.Pgrp == G).Select(e => e.Key).ToList())
            {
                _ = table.Entries.Remove(pid);
            }
        };
        return table;
    }

    private static void Set(FakeGroupTable table, Dictionary<int, ProcProbe> entries)
    {
        table.Entries.Clear();
        foreach ((int pid, ProcProbe probe) in entries)
        {
            table.Entries[pid] = probe;
        }
    }

    /// <summary>
    /// <see cref="ProcessGroup.FinishAsync"/> on <paramref name="table"/>, its waits moved by a fake clock (bounded: one
    /// minute of fake time, 60 s of real time).
    /// </summary>
    private static async Task<ProcessGroup.GroupEnd> FinishAsync(FakeGroupTable table, int pgid = G)
    {
        TimerClock clock = new();
        ProcessGroup.GroupEnd end = default;
        await clock.RunAsync(async () => end = await ProcessGroup.FinishAsync(pgid, table.Host(clock)), TimeSpan.FromMinutes(1));
        return end;
    }

    [Fact]
    public async Task Issue_318_an_early_member_that_outlives_the_sigterm_with_no_holder_of_the_id_gets_the_sigkillAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [501] = Member(Early) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: false), end);
    }

    [Fact]
    public async Task Issue_318_M1_a_group_that_forks_on_the_sigterm_keeps_its_early_member_and_still_gets_the_sigkillAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [501] = Member(Early), [502] = Member(Late) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: false), end);
    }

    [Fact]
    public async Task Issue_318_M2_a_group_whose_members_forked_a_replacement_and_exited_with_the_holder_gone_still_gets_the_sigkillAsync()
    {
        // The leader (the holder of the id) and its early member exit on the SIGTERM; only a replacement started after it
        // is left, in the group's session.
        FakeGroupTable table = Table(new() { [G] = Member(Early), [501] = Member(Early) }, new() { [502] = Member(Late) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(2, KillWithheld: false), end);
    }

    [Fact]
    public async Task Issue_318_a_holder_of_the_id_started_after_the_sigterm_withholds_the_sigkillAsync()
    {
        // The id was handed out again after the SIGTERM: what holds it now (and its member) may be another group.
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [G] = Member(Late), [502] = Member(Late) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: true), end);
    }

    [Theory]
    [InlineData('S', Early, 2)]
    [InlineData('S', Moment, 2)]
    [InlineData('Z', Early, 1)]
    [InlineData('Z', Moment, 1)]
    public async Task Issue_318_a_holder_of_the_id_started_not_later_than_the_sigterm_live_or_a_zombie_lets_the_sigkill_goAsync(char state, long start, int leftovers)
    {
        Dictionary<int, ProcProbe> entries = new() { [G] = Member(start, state: state), [501] = Member(Early) };
        FakeGroupTable table = Table(entries, entries);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(leftovers, KillWithheld: false), end);
    }

    [Fact]
    public async Task Issue_318_a_member_in_another_session_withholds_the_sigkillAsync()
    {
        Dictionary<int, ProcProbe> entries = new() { [501] = Member(Early), [502] = Member(Early, session: 999) };
        FakeGroupTable table = Table(entries, entries);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(2, KillWithheld: true), end);
    }

    [Theory]
    [InlineData(Early)]
    [InlineData(Late)]
    public async Task Issue_318_m_a_an_unrelated_entry_that_cannot_be_read_withholds_nothingAsync(long memberStart)
    {
        // Another user's process under hidepid: its stat read fails and its entry is still there (not gone).
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [9000] = Unreadable, [502] = Member(memberStart) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: false), end);
    }

    [Theory]
    [InlineData(Early, true)]
    [InlineData(Late, false)]
    public async Task Issue_318_the_holder_unreadable_lets_the_sigkill_go_only_while_an_early_member_is_aliveAsync(long memberStart, bool killed)
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [G] = Unreadable, [502] = Member(memberStart) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        string[] signals = killed ? [Term, Kill] : [Term];
        Assert.Equal(signals, table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: !killed), end);
    }

    [Fact]
    public async Task Issue_318_m3_the_holder_whose_read_failed_because_its_entry_is_gone_is_absent_and_the_sigkill_goesAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [G] = Unreadable, [502] = Member(Late) });
        _ = table.GonePids.Add(G);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: false), end);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Issue_318_the_moment_unreadable_lets_the_sigkill_go_only_when_no_process_holds_the_idAsync(bool holder, bool killed)
    {
        Dictionary<int, ProcProbe> entries = holder ? new() { [G] = Member(Early), [501] = Member(Early) } : new() { [501] = Member(Early) };
        FakeGroupTable table = Table(entries, entries, uptime: null);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        string[] signals = killed ? [Term, Kill] : [Term];
        Assert.Equal(signals, table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(entries.Count, KillWithheld: !killed), end);
    }

    [Fact]
    public async Task Issue_318_the_moment_is_read_before_the_sigterm_so_a_holder_started_after_it_withholds_the_sigkillAsync()
    {
        // The clock moves on with the SIGTERM; a holder started between the SIGTERM and a later read would pass a moment
        // read after it.
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [501] = Member(Early), [G] = Member(Late) });
        Action<string> group = table.OnSignal!;
        table.OnSignal = signal =>
        {
            group(signal);
            table.Uptime = Late + 100;
        };

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term], table.Signals);
        Assert.True(end.KillWithheld);
    }

    [Fact]
    public async Task Issue_318_the_listing_unreadable_after_the_sigterm_withholds_the_sigkillAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [501] = Member(Early) });
        Action<string> group = table.OnSignal!;
        table.OnSignal = signal =>
        {
            group(signal);
            table.ListingFails = true;
        };

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: true), end);
    }

    /// <summary>
    /// #368 n1: a scan that sees no member is no proof the group is done (a fork-and-exit chain: the listed parent a
    /// zombie or gone, its child not yet listed), so the SIGKILL still goes. A foreign zombie is no member seen.
    /// </summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("a zombie")]
    [InlineData("a zombie of another session")]
    [InlineData("another group")]
    public async Task Issue_368_n1_an_empty_scan_with_no_holder_of_the_id_still_gets_the_sigkillAsync(string left)
    {
        Dictionary<int, ProcProbe> after = left switch
        {
            "a zombie" => new() { [501] = Member(Early, state: 'Z') },
            "a zombie of another session" => new() { [501] = Member(Early, session: 999, state: 'Z') },
            "another group" => new() { [501] = FakeGroupTable.Proc(777, 777, Early) },
            _ => [],
        };
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, after);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term, Kill], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: false), end);
    }

    /// <summary>
    /// #368 n1: with no member left the holder of the id alone decides. Absent, gone, or started not later than the
    /// moment: the SIGKILL goes. Late or unreadable (the pid-reuse window): none, and the end reads as withheld.
    /// </summary>
    [Theory]
    [InlineData("early in another group", true)]
    [InlineData("at the moment in another group", true)]
    [InlineData("an early zombie", true)]
    [InlineData("unreadable and gone", true)]
    [InlineData("late in another group", false)]
    [InlineData("a late zombie", false)]
    [InlineData("unreadable", false)]
    public async Task Issue_368_n1_an_empty_scan_gets_the_sigkill_only_while_the_holder_proof_holdsAsync(string holder, bool killed)
    {
        ProcProbe probe = holder switch
        {
            "early in another group" => FakeGroupTable.Proc(777, 777, Early),
            "at the moment in another group" => FakeGroupTable.Proc(777, 777, Moment),
            "an early zombie" => Member(Early, state: 'Z'),
            "late in another group" => FakeGroupTable.Proc(777, 777, Late),
            "a late zombie" => Member(Late, state: 'Z'),
            _ => Unreadable,
        };
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [G] = probe });
        if (holder is "unreadable and gone")
        {
            _ = table.GonePids.Add(G);
        }

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        string[] signals = killed ? [Term, Kill] : [Term];
        Assert.Equal(signals, table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: !killed), end);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Issue_368_n1_an_empty_scan_with_the_moment_unreadable_gets_the_sigkill_only_with_no_holderAsync(bool holder, bool killed)
    {
        Dictionary<int, ProcProbe> after = holder ? new() { [G] = FakeGroupTable.Proc(777, 777, Early) } : [];
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, after, uptime: null);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        string[] signals = killed ? [Term, Kill] : [Term];
        Assert.Equal(signals, table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: !killed), end);
    }

    [Fact]
    public async Task Issue_368_n1_a_late_member_of_another_session_alone_after_the_sigterm_still_withholds_the_sigkillAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [502] = Member(Late, session: 999) });

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Equal([Term], table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: true), end);
    }

    /// <summary>
    /// #368 n1, the <see cref="ProcessGroup.Alive"/> side of the race, as implemented: a listing after the SIGTERM that
    /// misses the chain's live child ends the wait at once (no fake time passes), and the SIGKILL sent after the empty
    /// scan reaches the child that no listing showed.
    /// </summary>
    [Fact]
    public async Task Issue_368_n1_a_child_the_listings_miss_ends_the_wait_early_and_is_still_reached_by_the_sigkillAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [501] = Member(Early, state: 'Z') });
        Action<string> group = table.OnSignal!;
        bool child = true;
        table.OnSignal = signal =>
        {
            group(signal);
            child = child && signal is not "KILL";
        };
        TimerClock clock = new();
        ProcessGroup.GroupEnd end = default;

        await clock.RunAsync(async () => end = await ProcessGroup.FinishAsync(G, table.Host(clock)), TimeSpan.FromMinutes(1));

        Assert.False(child, "the unlisted child got no SIGKILL");
        Assert.Equal(TimeSpan.Zero, clock.Now);
        Assert.Equal(new ProcessGroup.GroupEnd(1, KillWithheld: false), end);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-5, false)]
    [InlineData(G, true)]
    public async Task Issue_318_an_unknown_group_or_the_launchers_own_is_never_signalledAsync(int pgid, bool own)
    {
        Dictionary<int, ProcProbe> entries = new() { [501] = Member(Early), [502] = FakeGroupTable.Proc(1, 1, Early) };
        FakeGroupTable table = Table(entries, entries);
        if (own)
        {
            table.Own = G;
        }

        ProcessGroup.GroupEnd end = await FinishAsync(table, pgid);

        Assert.Empty(table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(-1, KillWithheld: false), end);
    }

    /// <summary>
    /// #368: the entry count is the one <see cref="ProcessGroup.Alive"/> read n1 left as it was: a first listing with no
    /// live member (a chain's zombie parent, its child not listed) signals nothing.
    /// </summary>
    [Fact]
    public async Task Issue_318_a_group_with_no_live_member_at_its_end_is_not_signalledAsync()
    {
        FakeGroupTable table = Table(new() { [501] = Member(Early, state: 'Z') }, []);

        ProcessGroup.GroupEnd end = await FinishAsync(table);

        Assert.Empty(table.Signals);
        Assert.Equal(new ProcessGroup.GroupEnd(0, KillWithheld: false), end);
    }

    /// <summary>
    /// #313 kept, #318 m3: <see cref="ProcessGroup.LeftBehind"/> on a fake table (moment <see cref="Moment"/>): only early
    /// live members and no holder of the id finish the group; an unreadable entry still there (unrelated or the holder)
    /// finishes nothing, one whose entry is gone is absent; a holder in any state or group, a late member, an unreadable
    /// listing or no member finish nothing.
    /// </summary>
    [Theory]
    [InlineData("early members", true)]
    [InlineData("an unrelated entry unreadable", false)]
    [InlineData("an unrelated entry unreadable and gone", true)]
    [InlineData("the holder unreadable", false)]
    [InlineData("the holder unreadable and gone", true)]
    [InlineData("the holder a zombie", false)]
    [InlineData("the holder in another group", false)]
    [InlineData("a late member", false)]
    [InlineData("a member at the moment", true)]
    [InlineData("the listing unreadable", false)]
    [InlineData("no member", false)]
    public void Issue_318_m3_left_behind_keeps_its_strict_rule_and_reads_a_gone_entry_as_absent(string table, bool left)
    {
        FakeGroupTable fake = new() { Uptime = Moment };
        fake.Entries[501] = Member(Early);
        fake.Entries[502] = Member(Early);
        (int Pid, ProcProbe Probe, bool Gone)? extra = table switch
        {
            "an unrelated entry unreadable" => (9000, Unreadable, false),
            "an unrelated entry unreadable and gone" => (9000, Unreadable, true),
            "the holder unreadable" => (G, Unreadable, false),
            "the holder unreadable and gone" => (G, Unreadable, true),
            "the holder a zombie" => (G, Member(Early, state: 'Z'), false),
            "the holder in another group" => (G, FakeGroupTable.Proc(777, 777, Early), false),
            "a late member" => (503, Member(Late), false),
            "a member at the moment" => (503, Member(Moment), false),
            _ => null,
        };
        if (extra is { } entry)
        {
            fake.Entries[entry.Pid] = entry.Probe;
        }

        if (extra is { Gone: true } gone)
        {
            _ = fake.GonePids.Add(gone.Pid);
        }

        fake.ListingFails = table is "the listing unreadable";
        if (table is "no member")
        {
            fake.Entries.Clear();
            fake.Entries[9000] = FakeGroupTable.Proc(777, 777, Early);
        }

        Assert.Equal(left, ProcessGroup.LeftBehind(G, Moment, fake.Host(TimeProvider.System)));
        Assert.Empty(fake.Signals);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Issue_318_left_behind_never_finishes_the_ids_0_and_1(int pgid)
    {
        FakeGroupTable fake = new() { Uptime = Moment };
        fake.Entries[501] = FakeGroupTable.Proc(pgid, pgid, Early);

        Assert.False(ProcessGroup.LeftBehind(pgid, Moment, fake.Host(TimeProvider.System)));
    }

    /// <summary>
    /// #318 m3: <see cref="ProcFs.Gone"/> on a fake root: an entry that is there (a directory or not) is not gone, a
    /// missing one is, a pid of 0 or less never is.
    /// </summary>
    [Theory]
    [InlineData("dir", 42, false)]
    [InlineData("file", 42, false)]
    [InlineData("missing", 42, true)]
    [InlineData("missing", 0, false)]
    [InlineData("missing", -3, false)]
    public void Issue_318_m3_an_entry_is_gone_only_when_it_is_provably_missing(string entry, int pid, bool gone)
    {
        string root = _dirs.Create("lw-fake-proc");
        string path = Path.Combine(root, "42");
        if (entry is "dir")
        {
            _ = Directory.CreateDirectory(path);
        }
        else if (entry is "file")
        {
            File.WriteAllText(path, "x");
        }

        Assert.Equal(gone, new ProcFs(root).Gone(pid));
    }

    [Fact]
    public void Issue_318_the_pids_are_the_numbered_directories_of_the_root_and_null_when_it_cannot_be_listed()
    {
        string root = _dirs.Create("lw-fake-proc");
        _ = Directory.CreateDirectory(Path.Combine(root, "7"));
        _ = Directory.CreateDirectory(Path.Combine(root, "12"));
        _ = Directory.CreateDirectory(Path.Combine(root, "self"));
        _ = Directory.CreateDirectory(Path.Combine(root, "-4"));
        File.WriteAllText(Path.Combine(root, "99"), "a file, not a process");

        IReadOnlyList<int>? pids = new ProcFs(root).Pids();
        Assert.NotNull(pids);
        Assert.Equal([7, 12], pids.Order());
        Assert.Null(new ProcFs(Path.Combine(root, "missing")).Pids());
    }

    private static Prepared PreparedWith(WorkerGroup group) =>
        new("/bin/true", [], new Dictionary<string, string?>(StringComparer.Ordinal), "true", ScratchDirectory: null) { Group = group };

    /// <summary>
    /// A resolved group <see cref="G"/> counting its survivors on <paramref name="table"/>.
    /// </summary>
    private static WorkerGroup GroupOn(FakeGroupTable table)
    {
        WorkerGroup group = new() { Available = true, Host = table.Host(TimeProvider.System) };
        group.Resolved(G);
        return group;
    }

    /// <summary>
    /// #318 m-b: a run whose SIGKILL was withheld says so (the processes left got the SIGTERM only); one whose SIGKILL
    /// went says what survived it. #368 n2: the survivors are counted on the group's host.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Issue_318_m_b_a_withheld_sigkill_is_named_as_withheld_and_a_sent_one_as_survived(bool withheld)
    {
        FakeGroupTable table = new();
        table.Entries[501] = Member(Early);
        table.Entries[502] = Member(Late);
        table.Entries[503] = Member(Early, state: 'Z');
        WorkerGroup group = GroupOn(table);

        group.Finished(new ProcessGroup.GroupEnd(3, withheld));

        Assert.Equal((3, withheld, 2, false), (group.Leftovers, group.KillWithheld, group.Survivors, group.SurvivorsUnreadable));
        string note = PreparedWith(group).GroupNote()!;
        Assert.Equal(withheld ? ProcessGroup.WithheldNote(2) : ProcessGroup.SurvivedNote(2), note);
        Assert.Equal(withheld, note.Contains("SIGKILL withheld", StringComparison.Ordinal));
    }

    [Fact]
    public void Issue_368_n2_a_group_counts_on_the_hosts_process_table_unless_given_another() =>
        Assert.Same(GroupHost.System, new WorkerGroup().Host);

    /// <summary>
    /// #368 n2: survivors that cannot be counted are noted only when the SIGKILL was withheld.
    /// </summary>
    [Theory]
    [InlineData(true, "process-group: processes left after SIGTERM, SIGKILL withheld (the process listing could not be read)")]
    [InlineData(false, null)]
    public void Issue_368_n2_an_unreadable_listing_is_noted_when_the_sigkill_was_withheld(bool withheld, string? note)
    {
        FakeGroupTable table = new() { ListingFails = true };
        WorkerGroup group = GroupOn(table);

        group.Finished(new ProcessGroup.GroupEnd(2, withheld));

        Assert.Equal((0, true), (group.Survivors, group.SurvivorsUnreadable));
        Assert.Equal(note, PreparedWith(group).GroupNote());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Issue_368_n2_a_readable_listing_with_no_survivor_has_no_note(bool withheld)
    {
        WorkerGroup group = GroupOn(new FakeGroupTable());

        group.Finished(new ProcessGroup.GroupEnd(2, withheld));

        Assert.Equal((0, false), (group.Survivors, group.SurvivorsUnreadable));
        Assert.Null(PreparedWith(group).GroupNote());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Issue_368_n2_a_group_with_no_leftover_never_reads_the_listing(int leftovers)
    {
        WorkerGroup group = GroupOn(new FakeGroupTable { ListingFails = true });

        group.Finished(new ProcessGroup.GroupEnd(leftovers, KillWithheld: true));

        Assert.False(group.SurvivorsUnreadable);
        Assert.Equal(leftovers < 0 ? ProcessGroup.UnknownNote : null, PreparedWith(group).GroupNote());
    }

    /// <summary>
    /// #368 n2: an empty scan that sent no SIGKILL (the holder late or unreadable), then members seen at the count: they
    /// are noted as left with the SIGKILL withheld, never as having survived one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue_368_n2_members_seen_after_an_empty_scan_that_sent_no_sigkill_are_not_survivors_of_oneAsync(bool unreadableHolder)
    {
        ProcProbe holder = unreadableHolder ? Unreadable : FakeGroupTable.Proc(777, 777, Late);
        FakeGroupTable table = Table(new() { [501] = Member(Early) }, new() { [G] = holder });
        ProcessGroup.GroupEnd end = await FinishAsync(table);
        table.Entries[502] = Member(Late);
        WorkerGroup group = GroupOn(table);

        group.Finished(end);

        Assert.Equal([Term], table.Signals);
        Assert.Equal(ProcessGroup.WithheldNote(1), PreparedWith(group).GroupNote());
    }

    /// <summary>
    /// #368 n2: <see cref="Prepared.FinishGroupAsync"/> signals and counts on the group's host.
    /// </summary>
    [Theory]
    [InlineData("the listing unreadable after the sigterm")]
    [InlineData("a survivor of the sigkill")]
    public async Task Issue_368_n2_a_runs_group_is_finished_and_counted_on_its_hostAsync(string how)
    {
        bool unreadable = how.StartsWith("the listing", StringComparison.Ordinal);
        FakeGroupTable table = new() { Uptime = Moment };
        table.Entries[501] = Member(Early);
        table.OnSignal = _ => table.ListingFails = unreadable;
        TimerClock clock = new();
        WorkerGroup group = new() { Available = true, Host = table.Host(clock) };
        group.Resolved(G);
        Prepared prepared = PreparedWith(group);

        await clock.RunAsync(async () => await prepared.FinishGroupAsync(), TimeSpan.FromMinutes(1));

        string[] signals = unreadable ? [Term] : [Term, Kill];
        Assert.Equal(signals, table.Signals);
        Assert.Equal(unreadable ? ProcessGroup.WithheldUnreadableNote() : ProcessGroup.SurvivedNote(1), prepared.GroupNote());
    }

    [Fact]
    public void Issue_318_m_b_the_withheld_note_and_the_empty_ends_read_as_the_design_has_them()
    {
        Assert.Equal(
            "process-group: 3 processes left after SIGTERM, SIGKILL withheld (the group could not be proven the worker's)",
            ProcessGroup.WithheldNote(3));

        // Nothing there at the end's start: no note; a group never signalled: unknown.
        WorkerGroup none = new() { Available = true };
        none.Resolved(G);
        none.Finished(new ProcessGroup.GroupEnd(0, KillWithheld: true));
        Assert.Null(new Prepared("/bin/true", [], new Dictionary<string, string?>(StringComparer.Ordinal), "true", ScratchDirectory: null) { Group = none }.GroupNote());

        WorkerGroup unknown = new() { Available = true };
        unknown.Finished(new ProcessGroup.GroupEnd(-1, KillWithheld: false));
        Assert.Equal(ProcessGroup.UnknownNote, new Prepared("/bin/true", [], new Dictionary<string, string?>(StringComparer.Ordinal), "true", ScratchDirectory: null) { Group = unknown }.GroupNote());
    }
}
