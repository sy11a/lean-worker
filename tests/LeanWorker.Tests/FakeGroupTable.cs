using System.Globalization;

namespace LeanWorker.Tests;

/// <summary>
/// A fake process table for <see cref="GroupHost"/> (#318): entries by pid (a probe each), the pids whose entry is
/// provably gone, a listing that can fail, the time since boot, the launcher's own group, and every signal recorded in
/// order (<c>"TERM 500"</c>). <see cref="OnSignal"/> changes the table when a signal is sent (what the group does on
/// it); <see cref="SignalFails"/> makes a signal throw. No real process is read or signalled.
/// </summary>
internal sealed class FakeGroupTable
{
    private readonly object _gate = new();
    private readonly List<string> _signals = [];

    /// <summary>
    /// The entries of the table: pid to its stat probe (a pid not here is not listed).
    /// </summary>
    public Dictionary<int, ProcProbe> Entries { get; } = [];

    /// <summary>
    /// The pids whose <c>/proc/&lt;pid&gt;</c> is provably gone (<see cref="GroupHost.Gone"/>).
    /// </summary>
    public HashSet<int> GonePids { get; } = [];

    public bool ListingFails { get; set; }

    public long? Uptime { get; set; }

    public int Own { get; set; } = -1;

    public Action<string>? OnSignal { get; set; }

    public Func<string, Exception?>? SignalFails { get; set; }

    /// <summary>
    /// The signals sent, in order: <c>"&lt;signal&gt; &lt;pgid&gt;"</c>.
    /// </summary>
    public string[] Signals
    {
        get
        {
            lock (_gate)
            {
                return [.. _signals];
            }
        }
    }

    /// <summary>
    /// A live (or <paramref name="state"/>) process in group <paramref name="pgrp"/> and session <paramref name="session"/>
    /// started at <paramref name="start"/>.
    /// </summary>
    public static ProcProbe Proc(int pgrp, int session, long start, char state = 'S') =>
        ProcProbe.Present(new ProcStat(state, pgrp, session, start));

    /// <summary>
    /// The host over this table, its waits on <paramref name="clock"/>.
    /// </summary>
    public GroupHost Host(TimeProvider clock)
    {
        return new()
        {
            Pids = () => ListPids(),
            Stat = pid => StatOf(pid),
            Gone = pid => IsGone(pid),
            UptimeTicks = () => Uptime,
            Signal = async (pgid, signal) => await SignalAsync(pgid, signal),
            Clock = clock,
            OwnGroup = () => Own,
        };
    }

    private List<int>? ListPids()
    {
        lock (_gate)
        {
            return ListingFails ? null : [.. Entries.Keys.Order()];
        }
    }

    private ProcProbe StatOf(int pid)
    {
        lock (_gate)
        {
            return Entries.TryGetValue(pid, out ProcProbe probe) ? probe : ProcProbe.Absent;
        }
    }

    private bool IsGone(int pid)
    {
        lock (_gate)
        {
            return GonePids.Contains(pid);
        }
    }

    private Task SignalAsync(int pgid, string signal)
    {
        lock (_gate)
        {
            _signals.Add(signal + " " + pgid.ToString(CultureInfo.InvariantCulture));
        }

        if (SignalFails?.Invoke(signal) is { } failure)
        {
            return Task.FromException(failure);
        }

        lock (_gate)
        {
            OnSignal?.Invoke(signal);
        }

        return Task.CompletedTask;
    }
}
