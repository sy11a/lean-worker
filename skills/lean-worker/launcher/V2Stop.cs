// The one stop of a v2 run (spec W5, L4; plan G3): for the budget cap, the no-usage rule, a metering failure and the
// timeout alike. A SIGKILL of the client leaves the session running (L3), so the stop goes through the API first:
// POST /api/session/<id>/interrupt ({interrupted: false}, or a failed call, goes straight to waiting), then up to
// InterruptWait for the session's end (session.execution.interrupted or outcome: interrupted, the follower's end);
// then SIGTERM to the run client (2.4.2 cancels the work on it) and up to TermWait for the end or the client's exit;
// SIGKILL only after both. Every step is written to the log, so a harness case can read that no SIGKILL was sent.

using System.Globalization;

namespace LeanWorker;

internal sealed class V2Stop(ISessionApi api, string sessionId, Action<string> log, TimeProvider? clock = null)
{
    /// <summary>
    /// How long the stop waits for the session's end after the interrupt (W5: 30 s).
    /// </summary>
    public static readonly TimeSpan InterruptWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long it waits after the SIGTERM before the SIGKILL.
    /// </summary>
    public static readonly TimeSpan TermWait = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// What the stop had to do: <c>interrupt</c> (the session ended on it), <c>term</c> or <c>kill</c>.
    /// </summary>
    public string Reached { get; private set; } = "none";

    /// <summary>
    /// Stops the run whose session's end <paramref name="waitEnded"/> waits for and whose client is
    /// <paramref name="client"/> (null: no client is running any more).
    /// </summary>
    public async Task StopAsync(IStopTarget? client, Func<CancellationToken, Task> waitEnded, string why, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waitEnded);
        log($"stop ({why}): POST /api/session/{sessionId}/interrupt");
        try
        {
            bool interrupted = await api.InterruptAsync(sessionId, cancellationToken).ConfigureAwait(false);
            log(interrupted ? "interrupt: interrupted" : "interrupt: nothing was running (interrupted: false); waiting for the end");
        }
        catch (LaunchException ex)
        {
            log("interrupt failed: " + ex.Message + "; waiting for the end");
        }

        Reached = "interrupt";
        if (await WithinAsync(waitEnded, InterruptWait, cancellationToken).ConfigureAwait(false))
        {
            log("session ended after the interrupt");
            return;
        }

        if (client?.HasExited is not false)
        {
            log($"no end within {Seconds(InterruptWait)} s of the interrupt, and no client to signal");
            return;
        }

        Reached = "term";
        log($"no end within {Seconds(InterruptWait)} s of the interrupt: SIGTERM to the run client");
        client.Terminate();
        if (await WithinAsync(async token => await EndOrExitAsync(waitEnded, client, token).ConfigureAwait(false), TermWait, cancellationToken).ConfigureAwait(false))
        {
            log("stopped after the SIGTERM");
            return;
        }

        Reached = "kill";
        log($"no end within {Seconds(TermWait)} s of the SIGTERM: SIGKILL to the run client");
        client.Kill();
    }

    /// <summary>
    /// Whether <paramref name="wait"/> completes within <paramref name="timeout"/>; what it waits on is cancelled after.
    /// </summary>
    private async Task<bool> WithinAsync(Func<CancellationToken, Task> wait, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await wait(waiting.Token).WaitAsync(timeout, _clock, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            await waiting.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes when the session ended or the client exited, whichever is first; true when the session ended.
    /// </summary>
    private static async Task<bool> EndOrExitAsync(Func<CancellationToken, Task> waitEnded, IStopTarget client, CancellationToken cancellationToken)
    {
        Task ended = waitEnded(cancellationToken);
        Task first = await Task.WhenAny(ended, client.ExitedAsync(cancellationToken)).ConfigureAwait(false);
        return first == ended;
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString(CultureInfo.InvariantCulture);
}
