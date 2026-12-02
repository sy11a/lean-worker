// The wake step of a run (spec K1-K5, plan G13), after the result block: v2 runs only (v1 and Claude-worker runs keep
// the unit's own completion notice, so a launcher wake would wake twice); LaunchRun skips a round whose gate goes on to another round,
// so a chain wakes once, from its last round. status.json records wake: pending before the first send, then delivered
// or undelivered; the launcher stays up for the retries (WakeSender). The first SIGTERM, SIGINT or SIGHUP during them
// ends the wake as undelivered (its undelivered.jsonl line written) and the launcher goes on to return the run's own
// code; a second one takes its default action. Nothing here throws, and the run's status and exit code stay as they are.

using System.Globalization;

namespace LeanWorker;

internal static class RunWake
{
    /// <summary>
    /// What the wake of an ended run says and where its notes go: the run dir, the run's status, the launcher's exit
    /// code, the refused actions' result-block lines and the launcher's log of the run (<c>stderr.txt.launcher</c>).
    /// </summary>
    internal sealed record Ended(string RunDir, string Status, int ExitCode, IReadOnlyList<string> Refused, string NotePath);

    /// <summary>
    /// Sends the wake of the v2 run <paramref name="run"/> launched with <paramref name="o"/> to its owner track;
    /// nothing for any other run. Returns the wake's end state, null when there was no wake.
    /// </summary>
    public static async Task<string?> SendAsync(Options o, RunStatus? live, Ended run)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(run);
        if (o.Opencode2Server is not { } server || o.OwnerTrack is not { } track)
        {
            return null;
        }

        try
        {
            await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            Wake wake = Wake.For(track, run.RunDir, run.Status, run.ExitCode, run.Refused);
            live?.Wake(WakeSender.Pending);
            UndeliveredLog? log = o.WakeLogPath is { } path ? new UndeliveredLog(path, o.WakeClock) : UndeliveredLog.ForHost();
            using Opencode2Api api = new(server);
            string state = await DeliverAsync(Sender(o, api, RelayName(o, live), log, run.NotePath), wake).ConfigureAwait(false);
            live?.Wake(state);
            if (state is UndeliveredLog.Undelivered)
            {
                string where = log?.LogPath ?? "no undelivered.jsonl (no state directory)";
                await Console.Error.WriteLineAsync($"wake: not delivered to track {track} (id {wake.Id}); see {where} and {run.NotePath} (K4)".AsMemory(), CancellationToken.None).ConfigureAwait(false);
            }

            return state;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            live?.Wake(UndeliveredLog.Undelivered);
            Note(run.NotePath, "wake failed: " + ex.Message);
            return UndeliveredLog.Undelivered;
        }
    }

    /// <summary>
    /// The sender of the run's wake: the server's sessions, msg-relay (runtime.json's <c>wake.relay</c>, else PATH) to
    /// the relay name the run recorded, the log, and the rig's seams (<see cref="Options.WakeRetries"/> and the rest).
    /// </summary>
    private static WakeSender Sender(Options o, IWakeSessions api, string? relayName, UndeliveredLog? log, string notePath)
    {
        return new WakeSender(api, o.WakeRelayRunner ?? new WakeRelay(), o.WakeRelay, relayName, log, o.WakeClock,
            o.WakeRetries ?? WakeSender.DefaultRetries, o.WakeRetryWait, relayTimeout: null, note: line => Note(notePath, line));
    }

    /// <summary>
    /// The relay name the run recorded at its start (status.json's owner), else the one this process's environment gives.
    /// </summary>
    private static string? RelayName(Options o, RunStatus? live)
    {
        RunOwner owner = live?.Owner ?? OwnerKeys.AtLaunch(o.Owner, name => Environment.GetEnvironmentVariable(name), ProcFs.Host);
        return owner.RelayName;
    }

    /// <summary>
    /// <paramref name="sender"/>'s delivery of <paramref name="wake"/>, which the first stop signal cancels (the second
    /// one is left to its default action).
    /// </summary>
    private static async Task<string> DeliverAsync(WakeSender sender, Wake wake)
    {
        using CancellationTokenSource stop = new();
        int signalled = 0;
        using StatusSignals signals = StatusSignals.RegisterStop(() => Stop(ref signalled, stop), ProcFs.Host.IgnoredSignals());
        return await sender.DeliverAsync(wake, stop.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// The handler of a stop signal: the first one cancels <paramref name="stop"/> off the signal thread (so no
    /// continuation runs on it) and holds the default action back; a later one lets it follow.
    /// </summary>
    private static bool Stop(ref int signalled, CancellationTokenSource stop)
    {
        if (Interlocked.Exchange(ref signalled, 1) is 1)
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The wake ended in between.
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// One line of the wake's sends in the run's launcher log, best effort.
    /// </summary>
    private static void Note(string path, string line)
    {
        try
        {
            File.AppendAllText(path, $"{DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)} {line}{Environment.NewLine}", Json.Utf8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Dropped: status.json and undelivered.jsonl still say what became of the wake.
        }
    }
}
