namespace LeanWorker;

/// <summary>
/// A launch's wake as its rounds see it (spec K1-K5, review P3-09 M3, m1, m6): one wake per launch, so its stop handler
/// is kept on the launch's <see cref="Options"/> (<see cref="Options.WakeStop"/>): armed by the round that records the
/// chain's end (or a failure) before the record lets the run's own handlers go, and let go by the wake, which
/// <see cref="Launcher.RunAsync"/> sends at the chain's end through the round that ends it (LaunchRun reaches both through
/// <see cref="V2Client"/>). Whether there is a wake, and the server it goes through, is that round's own opencode 2
/// server (issue #261), never the shared options' current one. Nothing here throws.
/// </summary>
internal static class RoundWake
{
    /// <summary>
    /// Arms the launch's wake stop handler once, for a round that is a v2 run (<paramref name="server"/>, its own) with
    /// an owner track (<paramref name="o"/>) and a run dir.
    /// </summary>
    public static void Arm(Options o, V2Connection? server, string runDir)
    {
        ArgumentNullException.ThrowIfNull(o);
        if (o.WakeStop is not null || server is null || o.OwnerTrack is null || string.IsNullOrEmpty(runDir))
        {
            return;
        }

        o.WakeStop = RunWake.WakeStop.Arm();
    }

    /// <summary>
    /// The wake of the chain the round in <paramref name="runDir"/> ends, through that round's own
    /// <paramref name="server"/> (null: no wake), with <paramref name="end"/> (the status and the launcher's exit code),
    /// the refused actions of <paramref name="outcome"/>, its sends noted next to <paramref name="stderrPath"/>; a
    /// msg-relay found on PATH may not lie in any of <paramref name="excluded"/> (the run's repository, worktree and run
    /// dir; null or empty ones are skipped). The armed stop handler is let go after it. Returns the wake's end state, null
    /// when there was none (<see cref="V2Client.WakeOwnerAsync(Options, V2Connection?, RunStatus?, string, ValueTuple{string, int}, Outcome, ValueTuple{string, bool}, IReadOnlyList{string}?, RunWake.WakeStop?)"/>).
    /// </summary>
    public static async Task<string?> SendAsync(Options o, V2Connection? server, RunStatus? live, string runDir, (string Status, int ExitCode) end, Outcome outcome,
        string stderrPath, IReadOnlyList<string?> excluded)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(excluded);
        RunWake.WakeStop? stop = o.WakeStop;
        o.WakeStop = null;
        using (stop)
        {
            string[] folders = [.. excluded.OfType<string>().Where(p => p.Length > 0)];
            return await V2Client.WakeOwnerAsync(o, server, live, runDir, end, outcome, (stderrPath, ChainGoesOn: false), folders, stop).ConfigureAwait(false);
        }
    }
}
