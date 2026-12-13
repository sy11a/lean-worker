// The wake step of a run (spec K1-K5, plan G13): v2 runs with an owner track only (v1 and Claude-worker runs keep the
// unit's own completion notice, so a launcher wake would wake twice). It runs once per chain, at the chain's end whatever
// ends it (review P3-09 M3): Launcher.RunAsync drives it from the last round, after a round that does not continue the
// chain, and after an exception (status "error", the exit code Program maps the exception to) before it propagates.
// status.json records wake: pending before the first send, then delivered or undelivered (written even under a signal
// hold, m7); the launcher stays up for the retries (WakeSender).
//
// Stop signals (m1): the round arms the wake's handler (WakeStop) before its end is recorded (RunStatus.Finish, or
// Fail on an exception), so from the moment the run's own handlers go there is one: the first SIGTERM, SIGINT or SIGHUP
// cancels the wake, which then ends as undelivered (its write-ahead undelivered.jsonl line already written, or written
// then) and the launcher goes on to return the run's own code; a second one takes its default action. Nothing here
// throws, and the run's status and exit code stay as they are (m6).

using System.Globalization;

namespace LeanWorker;

internal static class RunWake
{
    /// <summary>
    /// The status a wake of a chain that died with an exception says.
    /// </summary>
    public const string ErrorStatus = "error";

    /// <summary>
    /// What the wake of an ended run says and where its notes go: the run dir, the run's status, the launcher's exit
    /// code, the refused actions' result-block lines, the model line of a launch that fell back down its chain (Z53),
    /// the review policy's verdict line of a launch that reviewed a change (Z74), the launcher's log of the run
    /// (<c>stderr.txt.launcher</c>), and the folders a msg-relay found on PATH may not lie in (the run's repository,
    /// worktree and run dir, M4).
    /// </summary>
    internal sealed record Ended(string RunDir, string Status, int ExitCode, IReadOnlyList<string> Refused, string NotePath, IReadOnlyList<string> Excluded, string? ModelLine = null, string? ReviewLine = null);

    /// <summary>
    /// The wake's stop-signal handler and its token (m1). <see cref="Arm"/> never throws; a handler that cannot be
    /// registered leaves the signal its default action.
    /// </summary>
    internal sealed class WakeStop : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private StatusSignals? _signals;
        private int _signalled;

        private WakeStop()
        {
        }

        public CancellationToken Token => _stop.Token;

        /// <summary>
        /// Registers the handler for SIGTERM, SIGINT and SIGHUP (those not inherited as ignored).
        /// </summary>
        public static WakeStop Arm()
        {
            WakeStop stop = new();
            try
            {
                stop._signals = StatusSignals.RegisterStop(() => stop.Signalled(), ProcFs.Host.IgnoredSignals());
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // No handler: the signals keep their default action.
            }

            return stop;
        }

        /// <summary>
        /// The handler: the first signal cancels the wake off the signal thread (so no continuation runs on it) and holds
        /// the default action back; a later one lets it follow.
        /// </summary>
        private bool Signalled()
        {
            if (Interlocked.Exchange(ref _signalled, 1) is 1)
            {
                return false;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _stop.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // The wake ended in between.
                }
            }, CancellationToken.None);
            return true;
        }

        public void Dispose()
        {
            _signals?.Dispose();
            _signals = null;
            _stop.Dispose();
        }
    }

    /// <summary>
    /// Sends the wake of the v2 run <paramref name="run"/> launched with <paramref name="o"/> to its owner track through
    /// <paramref name="server"/>, the server of the round that ends the chain (#261); nothing without one or without an
    /// owner track. <paramref name="stop"/> is the handler the round armed (null: one is armed here; the caller disposes
    /// its own). Returns the wake's end state, null when there was no wake. Never throws.
    /// </summary>
    public static async Task<string?> SendAsync(Options o, V2Connection? server, RunStatus? live, Ended run, WakeStop? stop = null)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(run);
        if (server is null || o.OwnerTrack is not { } track)
        {
            return null;
        }

        using WakeStop? own = stop is null ? WakeStop.Arm() : null;
        CancellationToken token = (stop ?? own)!.Token;
        string? state = null;
        Wake? wake = null;
        UndeliveredLog? log = null;
        try
        {
            // #262: a stdout that cannot be flushed (a closed pipe) is noted and does not stop the send.
            try
            {
                await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception flush) when (flush is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                Note(run.NotePath, "wake: stdout could not be flushed before the send: " + flush.Message);
            }

            wake = Wake.For(track, run.RunDir, run.Status, run.ExitCode, run.Refused, run.ModelLine, run.ReviewLine);
            live?.Wake(WakeSender.Pending);
            log = o.WakeLogPath is { } path ? new UndeliveredLog(path, o.WakeClock) : UndeliveredLog.ForHost();
            (string? command, string? missing) = RelayCommand(o, run.Excluded);
            using Opencode2Api api = new(server);
            state = await Sender(o, api, (command, missing, RelayName(o, live)), log, run.NotePath).DeliverAsync(wake, token).ConfigureAwait(false);
            if (state is UndeliveredLog.Undelivered)
            {
                // m7: best effort; a closed stderr must not reach the catch below, whose route-none line would replace
                // the sender's own final line (its route, its reason, its unknown flag).
                string where = log?.LogPath ?? "no undelivered.jsonl (no state directory)";
                await ErrorLineAsync($"wake: not delivered to track {ContextLine.Escape(track)} (id {wake.Id}); see {ContextLine.Escape(where)} and {ContextLine.Escape(run.NotePath)} (K4)").ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // Never silently nothing (M3): the launcher log and the error stream both say the wake ended undelivered, and
            // (#262) undelivered.jsonl gets a line for it, best effort, so K4's readers see it too.
            Note(run.NotePath, "wake failed: " + ex.Message);
            await FailedLineAsync(o, wake, log, ex, run.NotePath).ConfigureAwait(false);
            await ErrorLineAsync($"wake: not delivered to track {ContextLine.Escape(track)}: {ContextLine.Escape(ex.Message)}; see {ContextLine.Escape(run.NotePath)} (K4)").ConfigureAwait(false);
        }
        finally
        {
            state ??= UndeliveredLog.Undelivered;
            live?.Wake(state);
        }

        return state;
    }

    /// <summary>
    /// The sender of the run's wake: the server's sessions, msg-relay (<paramref name="relay"/>: the command, why there
    /// is none, the relay name the run recorded), the log, and the rig's seams (<see cref="Options.WakeRetries"/> and the
    /// rest).
    /// </summary>
    private static WakeSender Sender(Options o, IWakeSessions api, (string? Command, string? Missing, string? Name) relay, UndeliveredLog? log, string notePath)
    {
        return new WakeSender(api, o.WakeRelayRunner ?? new WakeRelay(), relay.Command, relay.Name, log, o.WakeClock,
            o.WakeRetries ?? WakeSender.DefaultRetries, o.WakeRetryWait, relayTimeout: null, note: line => Note(notePath, line), relayMissing: relay.Missing);
    }

    /// <summary>
    /// M4: runtime.json's <c>wake.relay</c> (absolute, checked when it was read), else msg-relay found on PATH outside
    /// <paramref name="excluded"/> (<see cref="WakeRelayPath"/>, or the rig's lookup); with why there is none.
    /// </summary>
    private static (string? Command, string? Missing) RelayCommand(Options o, IReadOnlyList<string> excluded)
    {
        if (o.WakeRelay is { } configured)
        {
            return (configured, null);
        }

        string? found = o.WakeRelayLookup is { } lookup
            ? lookup(excluded)
            : WakeRelayPath.Find(Environment.GetEnvironmentVariable("PATH"), excluded);
        return found is { } command
            ? (command, null)
            : (null, $"runtime.json names no wake.relay, and no PATH entry outside the run's repository, worktree and run dir has an executable {WakeSender.RelayCommand}");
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
    /// #262: the undelivered.jsonl line of a wake step that failed outright, best effort: nothing when the wake itself
    /// could not be built (the launcher log and stderr still say it), the log the step had or the one it would have had,
    /// a write that fails noted in the launcher log. Never throws.
    /// </summary>
    private static async Task FailedLineAsync(Options o, Wake? wake, UndeliveredLog? log, Exception failure, string notePath)
    {
        if (wake is null)
        {
            Note(notePath, "wake: no undelivered.jsonl line: the wake could not be built");
            return;
        }

        try
        {
            log ??= o.WakeLogPath is { } path ? new UndeliveredLog(path, o.WakeClock) : UndeliveredLog.ForHost();
            if (log is null)
            {
                Note(notePath, "wake: no state directory is known, so undelivered.jsonl cannot be written (K4)");
                return;
            }

            _ = await log.FailedAsync(wake, WakeSender.NoRoute, target: null, "the wake step failed: " + failure.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            Note(notePath, $"wake: {log?.LogPath ?? UndeliveredLog.FileName} could not be written: {ex.Message}");
        }
    }

    /// <summary>
    /// One line on the error stream, best effort (a closed or broken stream drops it; the launcher log still says it).
    /// </summary>
    internal static async Task ErrorLineAsync(string line)
    {
        try
        {
            await Console.Error.WriteLineAsync(line.AsMemory(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception write) when (write is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // The launcher log line still says it.
        }
    }

    /// <summary>
    /// One line of the wake's sends in the run's launcher log, best effort.
    /// </summary>
    internal static void Note(string path, string line)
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
