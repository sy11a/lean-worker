// The one stop of a v2 run (spec W5, L4; plan G3): for the budget cap, the no-usage rule, a metering failure and the
// timeout alike. A SIGKILL of the client leaves the session running (L3), so the stop goes through the API first:
// POST /api/session/<id>/interrupt ({interrupted: false}, or a failed call, goes straight to waiting), then up to
// InterruptWait for the session's end (session.execution.interrupted or outcome: interrupted, the follower's end);
// then SIGTERM to the run client (2.4.2 cancels the work on it) and up to TermWait for the end or the client's exit;
// SIGKILL only after both. Whenever the stop got past the first wait without seeing the end (no client left to signal,
// the client gone after the SIGTERM, or the SIGKILL), it interrupts again and waits up to ConfirmWait, then reads the
// session (GET /api/session/<id>, /api/session/active): a session still busy or active, or one that cannot be read,
// is recorded in StillRunning (the run is never a success then). A stop that began with the session's end already
// recorded (#339: the cap's final turn can steer before the end, and the steer's turn can start after it, on the idle
// session) never reports that end: the wait would be satisfied by it at once, so the stop goes to the confirm — the
// second interrupt, then the watch for a turn seen running and quiet again, then the read; only there can an end after
// the stop be proven. Every step is written to the log, so a harness case can read that no SIGKILL was sent.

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

    /// <summary>
    /// How long it waits for the end after the second interrupt, before it reads the session's state.
    /// </summary>
    public static readonly TimeSpan ConfirmWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The <c>session_state</c> of a run whose session was still running after its stop.
    /// </summary>
    public const string StillRunningState = "still-running";

    // How often the watch of a confirm over an end recorded before the stop (QuietAgainWithinAsync) reads the session.
    private static readonly TimeSpan _pollStep = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// What the stop had to do: <c>interrupt</c> (the session ended on it), <c>term</c> or <c>kill</c>.
    /// </summary>
    public string Reached { get; private set; } = "none";

    /// <summary>
    /// The note of a session still running (busy or active, or unreadable) after the whole stop, or null.
    /// </summary>
    public string? StillRunning { get; private set; }

    /// <summary>
    /// Stops the run whose session's end <paramref name="waitEnded"/> waits for and whose client is
    /// <paramref name="client"/> (null: no client is running any more). <paramref name="endSeenBeforeStop"/> (#339)
    /// says whether the session's end was already recorded when the stop begins (the follower had seen it; a steer
    /// the cap's final turn sent before that end can be delivered after it and start a turn on the idle session):
    /// read once, at the stop's start. Such an end never satisfies the stop: the interrupt still goes out to
    /// whatever runs now, but the wait it would complete on proves nothing, so the stop confirms
    /// (<see cref="ConfirmAsync"/>, its wait the watch instead of <paramref name="waitEnded"/>) — still busy, active
    /// or unreadable there is <see cref="StillRunning"/>, never a success on the end from before the stop.
    /// </summary>
    public async Task StopAsync(IStopTarget? client, Func<CancellationToken, Task> waitEnded, string why, Func<bool>? endSeenBeforeStop = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waitEnded);
        bool endSeen = endSeenBeforeStop?.Invoke() ?? false;
        Write($"stop ({why}): POST /api/session/{sessionId}/interrupt");
        await InterruptAsync(cancellationToken).ConfigureAwait(false);
        Reached = "interrupt";
        if (endSeen)
        {
            // #339: the only end the wait could complete on went by before the stop began; an end after it can only
            // be proven from the session itself (a turn seen running and quiet again, or the read). Fail closed.
            Write("the session's end was already recorded before the stop began; the stop confirms instead of trusting it");
            await ConfirmAsync(waitEnded, why, staleEnd: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await WithinAsync(waitEnded, InterruptWait, cancellationToken).ConfigureAwait(false))
        {
            Write("session ended after the interrupt");
            return;
        }

        if (client?.HasExited is not false)
        {
            Write($"no end within {Seconds(InterruptWait)} s of the interrupt, and no client to signal");
            await ConfirmAsync(waitEnded, why, staleEnd: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        Reached = "term";
        Write($"no end within {Seconds(InterruptWait)} s of the interrupt: SIGTERM to the run client");
        client.Terminate();
        bool? ended = await EndOrExitWithinAsync(waitEnded, client, cancellationToken).ConfigureAwait(false);
        if (ended is true)
        {
            Write("session ended after the SIGTERM");
            return;
        }

        if (ended is false)
        {
            Write("the run client exited after the SIGTERM; the session has not ended");
            await ConfirmAsync(waitEnded, why, staleEnd: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        Reached = "kill";
        Write($"no end within {Seconds(TermWait)} s of the SIGTERM: SIGKILL to the run client");
        client.Kill();
        await ConfirmAsync(waitEnded, why, staleEnd: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task InterruptAsync(CancellationToken cancellationToken)
    {
        try
        {
            bool interrupted = await api.InterruptAsync(sessionId, cancellationToken).ConfigureAwait(false);
            Write(interrupted ? "interrupt: interrupted" : "interrupt: nothing was running (interrupted: false); waiting for the end");
        }
        catch (LaunchException ex)
        {
            Write("interrupt failed: " + ex.Message + "; waiting for the end");
        }
    }

    /// <summary>
    /// The session after a stop that did not see its end: interrupted again, up to <see cref="ConfirmWait"/> for the
    /// end, then read; still busy or active (or unreadable) is <see cref="StillRunning"/>. For a stop that began with
    /// the session's end already recorded (<paramref name="staleEnd"/>, #339) the wait is
    /// <see cref="QuietAgainWithinAsync"/>: the end <paramref name="waitEnded"/> would complete on went by before the
    /// stop began and is not trusted.
    /// </summary>
    private async Task ConfirmAsync(Func<CancellationToken, Task> waitEnded, string why, bool staleEnd, CancellationToken cancellationToken)
    {
        Write($"POST /api/session/{sessionId}/interrupt again");
        await InterruptAsync(cancellationToken).ConfigureAwait(false);
        bool ended = staleEnd
            ? await QuietAgainWithinAsync(ConfirmWait, cancellationToken).ConfigureAwait(false)
            : await WithinAsync(waitEnded, ConfirmWait, cancellationToken).ConfigureAwait(false);
        if (ended)
        {
            Write("session ended after the second interrupt");
            return;
        }

        string? running;
        try
        {
            SessionState? state = await api.SessionStateAsync(sessionId, cancellationToken).ConfigureAwait(false);
            bool active = await api.IsActiveAsync(sessionId, cancellationToken).ConfigureAwait(false);
            running = (active, state?.BusyWithoutIdle is true) switch
            {
                (true, _) => "it is active",
                (false, true) => "it is busy without idle",
                _ => null,
            };
        }
        catch (LaunchException ex)
        {
            running = "its state could not be read: " + ex.Message;
        }

        if (running is null)
        {
            Write("the session is not running any more");
            return;
        }

        StillRunning = $"the opencode 2 session {sessionId} was still running after the stop ({why}; {Reached}): {running}";
        Write(StillRunning);
    }

    /// <summary>
    /// #339: the wait of a confirm for a stop that began with the session's end already recorded (the stale
    /// confirm's callers): within <paramref name="timeout"/> only a turn seen running after the
    /// second interrupt and then quiet again completes it — the only end such a stop can prove came after it began
    /// (the session's own state read, one poll every <see cref="_pollStep"/>). A session quiet the whole time, one
    /// still running at the bound, or one whose state cannot be read, does not complete it (false): the read of
    /// <see cref="ConfirmAsync"/> decides then, fail closed. An unreadable read gives up at once.
    /// </summary>
    private async Task<bool> QuietAgainWithinAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            bool ran = false;
            long start = _clock.GetTimestamp();
            while (_clock.GetElapsedTime(start) < timeout)
            {
                bool? running = await RunningNowAsync(waiting.Token).ConfigureAwait(false);
                if (running is null)
                {
                    return false;
                }

                if (running is true)
                {
                    ran = true;
                }
                else if (ran)
                {
                    return true;
                }

                await Task.Delay(_pollStep, _clock, waiting.Token).ConfigureAwait(false);
            }

            return false;
        }
        finally
        {
            await waiting.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the session is running right now: true when it is active or busy without idle, false when it is
    /// neither, null when its state cannot be read (the watch <see cref="QuietAgainWithinAsync"/> gives up then).
    /// </summary>
    private async Task<bool?> RunningNowAsync(CancellationToken cancellationToken)
    {
        try
        {
            SessionState? state = await api.SessionStateAsync(sessionId, cancellationToken).ConfigureAwait(false);
            bool active = await api.IsActiveAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return active || state?.BusyWithoutIdle is true;
        }
        catch (LaunchException)
        {
            return null;
        }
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
    /// After the SIGTERM: true when the session ended within <see cref="TermWait"/>, false when the client exited
    /// first, null when neither happened.
    /// </summary>
    private async Task<bool?> EndOrExitWithinAsync(Func<CancellationToken, Task> waitEnded, IStopTarget client, CancellationToken cancellationToken)
    {
        using CancellationTokenSource term = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            return await EndOrExitAsync(waitEnded, client, term.Token).WaitAsync(TermWait, _clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            await term.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes when the session ended or the client exited, whichever is first; true when the session ended.
    /// </summary>
    private static async Task<bool> EndOrExitAsync(Func<CancellationToken, Task> waitEnded, IStopTarget client, CancellationToken cancellationToken)
    {
        Task ended = waitEnded(cancellationToken);
        Task first = await Task.WhenAny(ended, client.ExitedAsync(cancellationToken)).ConfigureAwait(false);
        return first == ended && ended.IsCompletedSuccessfully;
    }

    /// <summary>
    /// One step to the log, best effort: a log that cannot be written must not abort the stop halfway (minor 5).
    /// </summary>
    private void Write(string line)
    {
        try
        {
            log(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The stop goes on; StillRunning still records a session that runs on.
        }
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString(CultureInfo.InvariantCulture);
}
