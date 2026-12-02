// The delivery of a v2 run's wake (spec K1-K5, plan G13, A9).
//
// One send: the owner track's orchestrator session is resolved per I7 (TrackSessions: the root sessions that are not
// archived, metadata track = the owner track, role orchestrator, the highest generation; two at that generation are an
// error, never a guess). Found: the session is read once more right before the post and never posted to when it is
// archived or gone (2.4.2 runs an archived session's agent on a synthetic message and keeps it archived, MEASURED.md
// HX-K5-wake-succession d); then POST /api/session/<id>/synthetic {id, text, delivery: "steer"}. An archived or a
// missing session means the target changed (a succession): the owner is resolved once more in the same send, and a
// different session found is sent the same id; none, or the same one, leaves the wake undelivered for the handoff (K5).
// A 409 means the wake was already accepted, by another session (MEASURED.md HX-K5 b, c: the same id to the same
// session is a 200 with no second turn, to another one a 409): an earlier send of this wake reached a predecessor whose
// answer was lost. That is a delivery (route opencode, target AcceptedEarlier) and nothing is sent again (review P3-09
// M1). A server that cannot be listed fails the send (nothing is guessed from it).
//
// The route is chosen once per wake (review P3-09 M2): nothing records which runtime the owner track runs (the run
// records the launching session's runtime only), so the first send that sees an orchestrator session of the track (found,
// and then whatever it answers: delivered, 409, archived or gone) makes the track an opencode track, and no later send of
// the wake uses msg-relay; with no successor yet such a send stays undelivered for the handoff (K5). A track no send has
// seen an orchestrator session of goes through msg-relay to the relay name the run recorded (MSG_RELAY_NAME), else has
// no route (undelivered).
//
// msg-relay is run as today's command line, `msg-relay send <name> --text <text>` (docs/research/live-status/
// current-state.md), from the absolute path the caller resolved (runtime.json's wake.relay, or PATH searched outside the
// run's own trees, WakeRelayPath; review P3-09 M4), argv only, with a time limit; exit 0 is delivered, any other end
// failed (A9). A caller that found no msg-relay says why (relayMissing): the relay route is then none.
//
// The log (K4) is write-ahead (review P3-09 m1): an undelivered line with error "pending" is appended (fsynced) before
// the first send, so a launcher killed during a send or a wait leaves it; a failed send then appends its own undelivered
// line (with why) before the first retry; a delivery appends the delivered line for the same id. Then up to `retries`
// more sends, `retryWait` apart, on the given clock (the defaults 3 and 20 s; the rig passes shorter ones, never through
// the environment). The wake's id is the same on every send. A cancelled delivery (the launcher stopped) ends at once as
// undelivered, with a line naming the stop. A log that cannot be written does not stop the sends; it is noted.

using System.Globalization;

namespace LeanWorker;

internal sealed class WakeSender
{
    public const string Opencode = "opencode";
    public const string Relay = "msg-relay";
    public const string NoRoute = "none";

    /// <summary>
    /// The state status.json records before the first send (<c>wake: pending</c>); the end states are
    /// <see cref="UndeliveredLog.Delivered"/> and <see cref="UndeliveredLog.Undelivered"/>. Also the route and the error of
    /// the write-ahead undelivered line written before the first send.
    /// </summary>
    public const string Pending = "pending";

    /// <summary>
    /// The target of a delivery an opencode session answered with 409: the wake's id was accepted earlier by another
    /// session (a predecessor whose answer was lost, review P3-09 M1).
    /// </summary>
    public const string AcceptedEarlier = "accepted earlier (409)";

    /// <summary>
    /// The command handed to the relay runner when the caller gives none (a test's fake runner); the launcher always
    /// gives an absolute path, and the real runner never starts a bare name (<see cref="WakeRelay"/>).
    /// </summary>
    public const string RelayCommand = "msg-relay";

    public const int DefaultRetries = 3;
    public static readonly TimeSpan DefaultRetryWait = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultRelayTimeout = TimeSpan.FromSeconds(30);

    private readonly IWakeSessions? _sessions;
    private readonly IWakeRelay _relay;
    private readonly string _relayCommand;
    private readonly string? _relayName;
    private readonly string? _relayMissing;
    private readonly UndeliveredLog? _log;
    private readonly TimeProvider _clock;
    private readonly int _retries;
    private readonly TimeSpan _retryWait;
    private readonly TimeSpan _relayTimeout;
    private readonly Action<string> _note;
    private readonly List<WakeAttempt> _attempts = [];

    // M2: set by the first send that sees an orchestrator session of the track; msg-relay is never used after it.
    private bool _orchestratorSeen;

    /// <summary>
    /// A sender to the owner sessions of <paramref name="sessions"/> (null: no opencode 2 server to ask), else through
    /// <paramref name="relay"/> running <paramref name="relayCommand"/> (null: <see cref="RelayCommand"/>) to
    /// <paramref name="relayName"/> (null: none recorded), logging to <paramref name="log"/> (null: no state directory,
    /// nothing is logged, which is noted), with <paramref name="retries"/> retries <paramref name="retryWait"/> apart on
    /// <paramref name="clock"/>; <paramref name="note"/> gets one line per send and per log failure.
    /// <paramref name="relayMissing"/> (null: msg-relay is there) says why no msg-relay may be run: the relay route is
    /// then none.
    /// </summary>
    public WakeSender(IWakeSessions? sessions, IWakeRelay relay, string? relayCommand, string? relayName, UndeliveredLog? log,
        TimeProvider? clock = null, int retries = DefaultRetries, TimeSpan? retryWait = null, TimeSpan? relayTimeout = null, Action<string>? note = null,
        string? relayMissing = null)
    {
        ArgumentNullException.ThrowIfNull(relay);
        ArgumentOutOfRangeException.ThrowIfNegative(retries);
        _sessions = sessions;
        _relay = relay;
        _relayCommand = relayCommand ?? RelayCommand;
        _relayName = relayName;
        _relayMissing = relayMissing;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _retries = retries;
        _retryWait = retryWait ?? DefaultRetryWait;
        _relayTimeout = relayTimeout ?? DefaultRelayTimeout;
        _note = note ?? (_ => { });
    }

    /// <summary>
    /// The sends made so far, in order.
    /// </summary>
    public IReadOnlyList<WakeAttempt> Attempts => _attempts;

    /// <summary>
    /// Sends <paramref name="wake"/> until it is delivered or the retries are spent (K4); returns
    /// <see cref="UndeliveredLog.Delivered"/> or <see cref="UndeliveredLog.Undelivered"/>. Never throws for a failed
    /// send or log; a cancelled <paramref name="cancellationToken"/> (also one cancelled before the call) ends it as
    /// undelivered.
    /// </summary>
    public async Task<string> DeliverAsync(Wake wake, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wake);
        // m1: on disk before the first send; a delivery appends its delivered line after it.
        bool ahead = await TryLogAsync(async log =>
            await log.FailedAsync(wake, Pending, target: null, Pending, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
        bool logged = false;
        WakeAttempt? last = null;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WakeAttempt sent = await SendOnceAsync(wake, cancellationToken).ConfigureAwait(false);
                last = sent;
                _attempts.Add(sent);
                _note(Describe(wake, attempt, sent));
                int number = attempt;
                if (sent.Delivered)
                {
                    if (ahead || logged)
                    {
                        _ = await TryLogAsync(async log => await log.DeliveredAsync(wake, sent.Route, sent.Target, number, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                    }

                    return UndeliveredLog.Delivered;
                }

                // K4: the failure, with why, on disk before the first retry (and before the wait for it).
                logged = logged || await TryLogAsync(async log =>
                    await log.FailedAsync(wake, sent.Route, sent.Target, sent.Error ?? "not delivered", CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                if (attempt > _retries)
                {
                    return UndeliveredLog.Undelivered;
                }

                await Task.Delay(_retryWait, _clock, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _note($"wake {wake.Id}: cancelled (the launcher was stopped) before it was delivered");
            if (!logged)
            {
                _ = await TryLogAsync(async log => await log.FailedAsync(wake, last?.Route ?? NoRoute, last?.Target,
                    "the launcher was stopped before the wake was delivered", CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            }

            return UndeliveredLog.Undelivered;
        }
    }

    /// <summary>
    /// One send of <paramref name="wake"/> (K3, K5): to the owner's orchestrator session when one is found; when none is,
    /// failed for the handoff once an earlier send saw one (M2), else through msg-relay when a relay name is recorded,
    /// else none. Only a cancelled <paramref name="cancellationToken"/> throws.
    /// </summary>
    public async Task<WakeAttempt> SendOnceAsync(Wake wake, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wake);
        if (_sessions is { } sessions)
        {
            TrackSession? owner;
            try
            {
                owner = await OwnerAsync(sessions, wake.Track, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (Failed(ex, cancellationToken))
            {
                return Fail(Opencode, target: null, "the owner's orchestrator session could not be resolved (I7): " + ex.Message);
            }

            if (owner is not null)
            {
                _orchestratorSeen = true;
                return await SteerAsync(sessions, wake, owner.Info.Id, cancellationToken).ConfigureAwait(false);
            }

            if (_orchestratorSeen)
            {
                return Fail(Opencode, target: null,
                    $"no orchestrator session holds track {wake.Track} now (a succession with no successor yet); an earlier send saw one, so msg-relay is not used: left for the handoff (K5)");
            }
        }

        return await RelayAsync(wake, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The opencode route: the post to <paramref name="id"/>; a 409 is a delivery accepted earlier (M1); an archived or
    /// gone target re-resolves the owner once and sends to a different session found (K5), else the send fails and the
    /// wake waits for the handoff.
    /// </summary>
    private static async Task<WakeAttempt> SteerAsync(IWakeSessions sessions, Wake wake, string id, CancellationToken cancellationToken)
    {
        (Post result, string? error) = await PostAsync(sessions, wake, id, cancellationToken).ConfigureAwait(false);
        if (result is not Post.Changed)
        {
            return result switch
            {
                Post.Delivered => Sent(Opencode, id),
                Post.AcceptedEarlier => Sent(Opencode, AcceptedEarlier),
                _ => Fail(Opencode, id, error ?? "not delivered"),
            };
        }

        TrackSession? successor;
        try
        {
            successor = await OwnerAsync(sessions, wake.Track, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            return Fail(Opencode, id, $"{error}; the owner could not be resolved again (I7): {ex.Message}");
        }

        if (successor is null || string.Equals(successor.Info.Id, id, StringComparison.Ordinal))
        {
            return Fail(Opencode, id, $"{error}; no other orchestrator session holds track {wake.Track}: left for the handoff (K5)");
        }

        string next = successor.Info.Id;
        (Post again, string? failure) = await PostAsync(sessions, wake, next, cancellationToken).ConfigureAwait(false);
        return again switch
        {
            Post.Delivered => Sent(Opencode, next),
            Post.AcceptedEarlier => Sent(Opencode, AcceptedEarlier),
            _ => Fail(Opencode, next, $"{failure} (after {error})"),
        };
    }

    private static WakeAttempt Sent(string route, string target) => new(Delivered: true, route, target, Error: null);

    private static WakeAttempt Fail(string route, string? target, string error) => new(Delivered: false, route, target, error);

    /// <summary>
    /// What one post did: delivered; accepted earlier (a 409, M1); the target changed (archived or gone: never posted to
    /// then); failed.
    /// </summary>
    private enum Post
    {
        Delivered,
        AcceptedEarlier,
        Changed,
        Failed,
    }

    /// <summary>
    /// The session <paramref name="id"/> read once more, then the synthetic post, with why when it was not delivered.
    /// </summary>
    private static async Task<(Post Result, string? Error)> PostAsync(IWakeSessions sessions, Wake wake, string id, CancellationToken cancellationToken)
    {
        try
        {
            SessionInfo? session = await sessions.GetSessionAsync(id, cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                return (Post.Changed, $"session {id} is gone");
            }

            if (session.Archived)
            {
                return (Post.Changed, $"session {id} is archived and is never sent a wake (K3)");
            }

            await sessions.SteerAsync(id, wake.Id, wake.Text(), cancellationToken).ConfigureAwait(false);
            return (Post.Delivered, null);
        }
        catch (LaunchException ex) when (ex.HttpStatus is 409)
        {
            return (Post.AcceptedEarlier, null);
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            return (Post.Failed, ex.Message);
        }
    }

    /// <summary>
    /// The msg-relay route (K3, A9): <c>msg-relay send &lt;name&gt; --text &lt;text&gt;</c>, exit 0 delivered.
    /// </summary>
    private async Task<WakeAttempt> RelayAsync(Wake wake, CancellationToken cancellationToken)
    {
        string why = _sessions is null ? "no opencode 2 server was asked" : $"no orchestrator session holds track {wake.Track}";
        if (_relayName is not { Length: > 0 } name)
        {
            return Fail(NoRoute, target: null, $"{why}, and the run recorded no relay name ({OwnerKeys.RelayNameVariable}) for msg-relay: no owner to wake");
        }

        if (_relayMissing is { } missing)
        {
            return Fail(NoRoute, name, $"{why}, and no msg-relay may be run: {missing}");
        }

        if (name.StartsWith('-'))
        {
            return Fail(Relay, name, "the relay name starts with '-', which msg-relay would read as an option");
        }

        int? code;
        try
        {
            code = await _relay.RunAsync(_relayCommand, ["send", name, "--text", wake.Text()], _relayTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            return Fail(Relay, name, "msg-relay failed: " + ex.Message);
        }

        return code switch
        {
            0 => Sent(Relay, name),
            null => Fail(Relay, name, string.Create(CultureInfo.InvariantCulture,
                $"msg-relay ({_relayCommand}) could not be started or did not end within {_relayTimeout.TotalSeconds} s")),
            { } exit => Fail(Relay, name, string.Create(CultureInfo.InvariantCulture, $"msg-relay exited with {exit}")),
        };
    }

    /// <summary>
    /// I7: the orchestrator session of <paramref name="track"/> with the highest generation that is not archived, or null.
    /// </summary>
    private static async Task<TrackSession?> OwnerAsync(IWakeSessions sessions, string track, CancellationToken cancellationToken)
    {
        TrackSessions found = await TrackSessions.FindAsync(sessions, track, cancellationToken).ConfigureAwait(false);
        return found.Current(SessionMeta.Orchestrator);
    }

    /// <summary>
    /// A failure a send turns into a failed attempt: everything but a cancellation of <paramref name="cancellationToken"/>
    /// (a call's own time limit is a failure) and the runtime's fatal ones.
    /// </summary>
    private static bool Failed(Exception ex, CancellationToken cancellationToken)
    {
        return ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException)
               && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested);
    }

    /// <summary>
    /// Runs one log write; true when it was written. A failure (or no log) is noted, never thrown.
    /// </summary>
    private async Task<bool> TryLogAsync(Func<UndeliveredLog, Task> write)
    {
        if (_log is not { } log)
        {
            _note("wake: no state directory is known, so undelivered.jsonl cannot be written (K4)");
            return false;
        }

        try
        {
            await write(log).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _note($"wake: {log.LogPath} could not be written: {ex.Message}");
            return false;
        }
    }

    private static string Describe(Wake wake, int attempt, WakeAttempt sent)
    {
        string where = sent.Target is null ? sent.Route : $"{sent.Route} {sent.Target}";
        return string.Create(CultureInfo.InvariantCulture,
            $"wake {wake.Id} send {attempt}: {(sent.Delivered ? "delivered" : "failed")} ({where}){(sent.Error is { } e ? ": " + e : string.Empty)}");
    }
}
