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
// M1), unless (#310) a session an earlier send of this wake posted to (#316 m1: the post request was sent, whatever its
// answer; a session only tried, archived or gone before any post, is not one) is archived when it is read again: the
// wake then sits on that archived predecessor, so it is undelivered (archived after the post, as #255) and not sent
// again. A server that cannot be listed fails the send (nothing is guessed from it).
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
// run's own trees, WakeRelayPath; review P3-09 M4), argv only, with a time limit; exit 0 is delivered (A9). #311: exits
// 2 and 3 prove nothing was delivered (failed, retried); any other exit after the start (1, 4, a signal's 128 + n, ...)
// may follow a delivery, so it is unknown and final, as a relay killed at its time limit (#256); a relay that could not
// be started failed (retried). A caller that found no msg-relay says why (relayMissing): the relay route is then none.
//
// One sender may deliver several wakes, one at a time (never concurrently): each DeliverAsync starts with no attempts,
// no orchestrator seen, no listing failure and no stopped relay of an earlier wake (#316 m3).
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

    // #311: msg-relay's exit codes, from its source (msg-relay/msg-relay.cs in the tools repository, outside this one): 0 ok;
    // 2 usage, thrown before the registry is read or anything is posted or written; 3 no live session, nothing posted or
    // written; 4 delivery failed (a non-2xx answer, or an HTTP exception such as its 10 s timeout, after which the post
    // may have landed); 1 any other exception (it may come after the inbox file was written). Only 2 and 3 prove that
    // nothing was delivered; every other non-zero exit (also a signal's 128 + n) may follow a delivery.

    /// <summary>
    /// msg-relay's exit code of a delivery.
    /// </summary>
    public const int RelayExitDelivered = 0;

    /// <summary>
    /// msg-relay's exit code of a usage error (#311): nothing was read, posted or written, so the send is retried.
    /// </summary>
    public const int RelayExitUsage = 2;

    /// <summary>
    /// msg-relay's exit code when no live session holds the name (#311): nothing was posted or written; retried.
    /// </summary>
    public const int RelayExitNoLiveSession = 3;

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

    // #260: set when the archived listing reached its bound or failed; the route is then told as before #260.
    private bool _archivedUnlisted;

    // m3: the msg-relay send a stop killed after it had started (it may have delivered); its stop line is unknown.
    private WakeAttempt? _stopped;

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
    /// The sends made so far for the wake being (or last) delivered, in order.
    /// </summary>
    public IReadOnlyList<WakeAttempt> Attempts => _attempts;

    /// <summary>
    /// Sends <paramref name="wake"/> until it is delivered or the retries are spent (K4); returns
    /// <see cref="UndeliveredLog.Delivered"/> or <see cref="UndeliveredLog.Undelivered"/>. Never throws for a failed
    /// send or log; a cancelled <paramref name="cancellationToken"/> (also one cancelled before the call) ends it as
    /// undelivered.
    /// One sender may deliver several wakes, one at a time (not concurrently); each call starts from no per-wake state.
    /// </summary>
    public async Task<string> DeliverAsync(Wake wake, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wake);
        // #316 m3: every field below is per wake (the route is chosen once per wake, M2; the listing is not tried again
        // for this wake's sends, #260; the 409 reads this wake's earlier targets, #310); none survives into the next wake.
        _attempts.Clear();
        _orchestratorSeen = false;
        _archivedUnlisted = false;
        _stopped = null;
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
                        await LogDeliveredAsync(wake, sent, number).ConfigureAwait(false);
                    }

                    return UndeliveredLog.Delivered;
                }

                if (sent.Final)
                {
                    // #255, #256: not sent again; its own line (with why) is written even after an earlier failure's.
                    _ = await TryLogAsync(async log =>
                        await log.FailedAsync(wake, sent.Route, sent.Target, sent.Error ?? "not delivered", CancellationToken.None, sent.Unknown).ConfigureAwait(false)).ConfigureAwait(false);
                    return UndeliveredLog.Undelivered;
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
            await LogStopAsync(wake, logged, last).ConfigureAwait(false);
            return UndeliveredLog.Undelivered;
        }
    }

    /// <summary>
    /// The stop's line of <paramref name="wake"/> (the launcher was stopped mid-send). A msg-relay send the stop killed
    /// after it had started (m3) may have delivered: its line says <c>unknown: true</c>, whether or not an earlier
    /// failure was logged (readers keep the last line). Otherwise a plain undelivered line naming the stop, only when no
    /// failure was logged yet.
    /// </summary>
    private async Task LogStopAsync(Wake wake, bool logged, WakeAttempt? last)
    {
        if (_stopped is { } stopped)
        {
            _stopped = null;
            _attempts.Add(stopped);
            _note(Describe(wake, _attempts.Count, stopped));
            _ = await TryLogAsync(async log => await log.FailedAsync(wake, stopped.Route, stopped.Target,
                stopped.Error ?? "not delivered", CancellationToken.None, unknown: true).ConfigureAwait(false)).ConfigureAwait(false);
            return;
        }

        _note($"wake {wake.Id}: cancelled (the launcher was stopped) before it was delivered");
        if (!logged)
        {
            _ = await TryLogAsync(async log => await log.FailedAsync(wake, last?.Route ?? NoRoute, last?.Target,
                "the launcher was stopped before the wake was delivered", CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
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
                return await SteerAsync(sessions, wake, owner.Info.Id, EarlierTargets(), cancellationToken).ConfigureAwait(false);
            }

            if (!_orchestratorSeen && !_archivedUnlisted)
            {
                // #260: a track whose orchestrator session was archived before any send saw it (a succession under way
                // since before the first send) is an opencode track too.
                try
                {
                    _orchestratorSeen = await TrackSessions.AnyArchivedAsync(async (cursor, token) => await sessions.ListArchivedSessionsAsync(cursor, token).ConfigureAwait(false), wake.Track, SessionMeta.Orchestrator, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (Failed(ex, cancellationToken))
                {
                    // A listing that reached its bound or failed tells nothing: the route is told as before #260 (no
                    // orchestrator seen, so a Claude owner still gets its msg-relay wake), never a failed send. Noted
                    // once; the listing is not tried again for this wake's sends.
                    _archivedUnlisted = true;
                    _note($"wake {wake.Id}: the archived sessions of track {wake.Track} could not be listed to the end, so an archived orchestrator session is not looked for (#260): {ex.Message}");
                }
            }

            if (_orchestratorSeen)
            {
                return Fail(Opencode, target: null,
                    $"no orchestrator session holds track {wake.Track} now (a succession with no successor yet); an earlier send or an archived session showed one, so msg-relay is not used: left for the handoff (K5)");
            }
        }

        return await RelayAsync(wake, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The opencode route: the post to <paramref name="id"/>; a 409 is a delivery accepted earlier (M1); an archived or
    /// gone target re-resolves the owner once and sends to a different session found (K5), else the send fails and the
    /// wake waits for the handoff. <paramref name="earlier"/>: the sessions earlier sends of this wake posted to
    /// (#310, #316 m1; read again on a 409). The attempt's <see cref="WakeAttempt.Posted"/> says whether the post
    /// request was sent to its target.
    /// </summary>
    private static async Task<WakeAttempt> SteerAsync(IWakeSessions sessions, Wake wake, string id, IReadOnlyList<string> earlier, CancellationToken cancellationToken)
    {
        (Post result, string? error, string? holder, bool posted) = await PostAsync(sessions, wake, id, earlier, cancellationToken).ConfigureAwait(false);
        if (result is not Post.Changed)
        {
            return Answered(result, holder ?? id, error, error ?? "not delivered", posted);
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
        // #310: the Changed path's 409 is read against the same earlier targets (the archived id itself was not posted to
        // in this send, so it is one only when an earlier send posted to it).
        (Post again, string? failure, string? held, bool sent) = await PostAsync(sessions, wake, next, earlier, cancellationToken).ConfigureAwait(false);
        return Answered(again, held ?? next, failure, $"{failure} (after {error})", sent);
    }

    /// <summary>
    /// The opencode sessions earlier sends of this wake posted to (#310, #316 m1: <see cref="WakeAttempt.Posted"/>; a
    /// session only tried, archived or gone before any post, never holds the wake): route opencode with a session id
    /// (not the accepted-earlier marker), distinct, in order; at most the sends made.
    /// </summary>
    private List<string> EarlierTargets()
    {
        List<string> targets = [];
        foreach (WakeAttempt made in _attempts)
        {
            if (made.Posted && made.Route is Opencode && made.Target is { Length: > 0 } target && target is not AcceptedEarlier
                && !targets.Contains(target, StringComparer.Ordinal))
            {
                targets.Add(target);
            }
        }

        return targets;
    }

    /// <summary>
    /// The attempt a post to <paramref name="id"/> that did not change target makes: <paramref name="text"/> is the
    /// post's own text (the detail of a delivery, the reason of an archived-after), <paramref name="failed"/> why a
    /// failed one failed. For an archived-after, <paramref name="id"/> is the archived session the wake sits on.
    /// <paramref name="posted"/>: the post request was sent (#316 m1).
    /// </summary>
    private static WakeAttempt Answered(Post result, string id, string? text, string failed, bool posted)
    {
        return result switch
        {
            Post.Delivered => new WakeAttempt(Delivered: true, Opencode, id, Error: null, Detail: text, Posted: posted),
            // #310: the detail is the launcher-log note (a 409 on the first post, or an earlier target not read again).
            Post.AcceptedEarlier => new WakeAttempt(Delivered: true, Opencode, AcceptedEarlier, Error: null, Detail: text, Posted: posted),
            // #255: the post landed on a session archived right after it; never sent again (a resend to the successor
            // would be a 409, read as accepted earlier), left for the handoff (K5). #310: a 409 whose earlier target is
            // archived now is the same (that target was posted to by an earlier send).
            Post.ArchivedAfter => new WakeAttempt(Delivered: false, Opencode, id, text ?? ArchivedAfterReason, Final: true, Posted: posted),
            _ => new WakeAttempt(Delivered: false, Opencode, id, failed, Posted: posted),
        };
    }

    /// <summary>
    /// The reason an undelivered line gives a post that landed on a session archived right after it (#255).
    /// </summary>
    public const string ArchivedAfterReason = "archived after the post";

    private static WakeAttempt Sent(string route, string target) => new(Delivered: true, route, target, Error: null);

    private static WakeAttempt Fail(string route, string? target, string error) => new(Delivered: false, route, target, error);

    /// <summary>
    /// What one post did: delivered; accepted earlier (a 409 ConflictError, M1, #259); the target changed (archived or
    /// gone: never posted to then); delivered to a session found archived right after the post (#255); failed.
    /// </summary>
    private enum Post
    {
        Delivered,
        AcceptedEarlier,
        Changed,
        ArchivedAfter,
        Failed,
    }

    /// <summary>
    /// The <c>_tag</c> of the 409 that means the input id is already on another session (MEASURED.md HX-K5 c).
    /// </summary>
    public const string ConflictTag = "ConflictError";

    /// <summary>
    /// The session <paramref name="id"/> read once more, then the synthetic post, then (#255) the session read again;
    /// with why when it was not delivered, or the note of a delivery whose re-read failed. On a 409 (#310) the sessions
    /// in <paramref name="earlier"/> are read again; Holder is the archived one an archived-after names, else null.
    /// Posted (#316 m1): the post request was sent to <paramref name="id"/>, whatever its answer (also one that failed
    /// or was lost); false when the session was only read (archived, gone, or a read that failed).
    /// </summary>
    private static async Task<(Post Result, string? Error, string? Holder, bool Posted)> PostAsync(IWakeSessions sessions, Wake wake, string id, IReadOnlyList<string> earlier, CancellationToken cancellationToken)
    {
        try
        {
            SessionInfo? session = await sessions.GetSessionAsync(id, cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                return (Post.Changed, $"session {id} is gone", null, false);
            }

            if (session.Archived)
            {
                return (Post.Changed, $"session {id} is archived and is never sent a wake (K3)", null, false);
            }
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            // #259: a 409 on the read is no delivery.
            return (Post.Failed, ex.Message, null, false);
        }

        bool conflict = false;
        try
        {
            await sessions.SteerAsync(id, wake.Id, wake.Text(), cancellationToken).ConfigureAwait(false);
        }
        catch (LaunchException ex) when (ex.HttpStatus is 409 && string.Equals(ex.Tag, ConflictTag, StringComparison.Ordinal))
        {
            // M1, #259: only the measured conflict (the id is on another session) is a delivery accepted earlier.
            conflict = true;
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            // Any other 409 (another _tag, or none) fails the send like any other answer. The request may have landed
            // (its answer lost), so it counts as posted (#316 m1).
            return (Post.Failed, ex.Message, null, true);
        }

        if (conflict)
        {
            (Post result, string? error, string? holder) = await ConflictAsync(sessions, id, earlier, cancellationToken).ConfigureAwait(false);
            return (result, error, holder, true);
        }

        (Post after, string? note) = await ReadAfterAsync(sessions, id, cancellationToken).ConfigureAwait(false);
        return (after, note, null, true);
    }

    /// <summary>
    /// #310: a 409 ConflictError from <paramref name="id"/>: the wake's id is on another session. Each session in
    /// <paramref name="earlier"/> (but <paramref name="id"/>, which by HX-K5 does not hold it) is read again, in order,
    /// with the same bounded read: one archived now holds the wake on an archived predecessor (the succession took it
    /// after an earlier post whose answer was lost), so the wake is <see cref="Post.ArchivedAfter"/>, as #255. None
    /// archived: accepted earlier. A read that fails (also a stop during it) with none archived keeps the delivery, with
    /// <c>archived_after: unknown</c> for the launcher log; a stop's own reason replaces an earlier failed read's (#316
    /// m4). No earlier target (a 409 on the first post: the id came from an earlier launcher process of the same round)
    /// keeps the delivery, with a launcher-log note; earlier targets that were all <paramref name="id"/> itself keep it
    /// with their own note (#316 m2).
    /// </summary>
    private static async Task<(Post Result, string? Error, string? Holder)> ConflictAsync(IWakeSessions sessions, string id, IReadOnlyList<string> earlier, CancellationToken cancellationToken)
    {
        string? unread = null;
        bool any = false;
        foreach (string target in earlier)
        {
            if (string.Equals(target, id, StringComparison.Ordinal))
            {
                continue;
            }

            any = true;
            if (cancellationToken.IsCancellationRequested)
            {
                // m4: the stop's own reason, also after an earlier read failed.
                unread = $"session {target} was not read again (the launcher was stopped)";
                break;
            }

            try
            {
                SessionInfo? held = await sessions.GetSessionAsync(target, cancellationToken).ConfigureAwait(false);
                if (held is { Archived: true })
                {
                    return (Post.ArchivedAfter,
                        $"{ArchivedAfterReason}: session {target}, which an earlier send of this wake posted to, is archived; the 409 {ConflictTag} came from session {id} (the id is already on another session); left for the handoff (K5)",
                        target);
                }
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                // A stop during the read (m4: its own reason, also after an earlier read failed): the 409 itself says
                // the id was accepted, so the wake stays delivered; the loop ends at the next target.
                unread = $"session {target} could not be read again: {ex.Message}";
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {
                // The 409 itself says the id was accepted, so the wake stays delivered unless another earlier target is
                // found archived.
                unread ??= $"session {target} could not be read again: {ex.Message}";
            }
        }

        if (!any)
        {
            // m2: earlier targets that were all the 409's own session are not a first post.
            return earlier.Count > 0
                ? (Post.AcceptedEarlier, $"409 from session {id}: no earlier session other than {id} to read (#310)", null)
                : (Post.AcceptedEarlier, $"409 on the first post (session {id}): the earlier holder is not known to this process (#310)", null);
        }

        return unread is null
            ? (Post.AcceptedEarlier, null, null)
            : (Post.AcceptedEarlier, $"archived_after: unknown (409 from session {id}; {unread})", null);
    }

    /// <summary>
    /// #255: the session <paramref name="id"/> read again after a 200 on its post (the same bounded read as before the
    /// post): archived now, the post landed on a predecessor the succession archived between the read and the post
    /// (2.4.2 runs it and keeps it archived), so the wake is <see cref="Post.ArchivedAfter"/>; a read that fails keeps
    /// the delivery, with <c>archived_after: unknown</c> for the launcher log. A session gone by then is kept as
    /// delivered (2.4.2 deletes, it does not archive, so the succession did not take it).
    /// </summary>
    private static async Task<(Post Result, string? Error)> ReadAfterAsync(IWakeSessions sessions, string id, CancellationToken cancellationToken)
    {
        try
        {
            SessionInfo? after = await sessions.GetSessionAsync(id, cancellationToken).ConfigureAwait(false);
            return after is { Archived: true }
                ? (Post.ArchivedAfter, $"{ArchivedAfterReason}: session {id} answered 200 and was archived when it was read again; left for the handoff (K5)")
                : (Post.Delivered, null);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // Also a stop during the re-read: the post itself was answered 200, so the wake stays delivered.
            return (Post.Delivered, "archived_after: unknown (the session could not be read again: " + ex.Message + ")");
        }
    }

    /// <summary>
    /// The msg-relay route (K3, A9): <c>msg-relay send &lt;name&gt; --text &lt;text&gt;</c>, exit 0 delivered; exit 2 or 3
    /// failed (retried); any other exit after the start unknown and final (#311).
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

        RelayRun run;
        try
        {
            run = await _relay.RunAsync(_relayCommand, ["send", name, "--text", wake.Text()], _relayTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            // #319 m4: by IWakeRelay's contract a runner throws only before the relay started (the real one ends a
            // failure after the start as RelayRun.Faulted), so nothing was run: a plain failure, retried.
            return Fail(Relay, name, "msg-relay failed: " + ex.Message);
        }

        return run switch
        {
            { End: RelayRun.Ending.Exited, ExitCode: RelayExitDelivered } => Sent(Relay, name),
            // #311: exits that prove nothing was delivered fail the send; it is retried (or rerouted) as before.
            { End: RelayRun.Ending.Exited, ExitCode: RelayExitUsage or RelayExitNoLiveSession } =>
                Fail(Relay, name, string.Create(CultureInfo.InvariantCulture, $"msg-relay exited with {run.ExitCode}")),
            // #256: started, then killed on its time limit: it may have delivered (msg-relay has no id), so it is not
            // run again; recorded undelivered, its delivery unknown.
            { End: RelayRun.Ending.KilledOnTimeLimit } => RelayUnknown(name, string.Create(CultureInfo.InvariantCulture,
                $"started and was killed at its time limit of {_relayTimeout.TotalSeconds} s")),
            // m3: started, then killed on a stop: unknown too; the stop itself ends the wake (DeliverAsync logs it).
            { End: RelayRun.Ending.KilledOnStop } => Stopped(name, cancellationToken),
            { End: RelayRun.Ending.NotStarted } => Fail(Relay, name, $"msg-relay ({_relayCommand}) could not be started"),
            // #319 m4: started, then its runner failed: unknown, final, never run again (a retry could post it twice).
            { End: RelayRun.Ending.Faulted } => RelayUnknown(name, "started and its end could not be followed (the runner failed)"),
            // #311: any other exit after the start (1, 4, a signal's 128 + n, ...) may follow a delivery: unknown, final,
            // not run again, as one killed at its time limit (#256); its one undelivered line goes to the handoff (K5).
            _ => RelayUnknown(name, string.Create(CultureInfo.InvariantCulture, $"exited with {run.ExitCode} after it started")),
        };
    }

    /// <summary>
    /// A msg-relay send that started and whose delivery is unknown (#256, #311, m3, #319 m4): undelivered, final, never
    /// run again; <paramref name="what"/> says how it ended.
    /// </summary>
    private WakeAttempt RelayUnknown(string name, string what)
    {
        return new WakeAttempt(Delivered: false, Relay, name,
            $"unknown: msg-relay ({_relayCommand}) {what}; it may have delivered, so it is not run again", Final: true, Unknown: true);
    }

    /// <summary>
    /// m3: a relay that started and was killed on a stop: kept for <see cref="DeliverAsync"/>'s stop line (unknown), and
    /// the stop rethrown. Without a cancelled <paramref name="cancellationToken"/> (a runner's own end) it is a final
    /// unknown attempt, as one killed at its time limit.
    /// </summary>
    private WakeAttempt Stopped(string name, CancellationToken cancellationToken)
    {
        WakeAttempt stopped = RelayUnknown(name, "started and was killed when the launcher was stopped");
        if (!cancellationToken.IsCancellationRequested)
        {
            return stopped;
        }

        _stopped = stopped;
        throw new OperationCanceledException(cancellationToken);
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
    /// Issue #258: the <c>delivered</c> line, tried again <see cref="DeliveredRetryPause"/> apart for up to
    /// <see cref="DeliveredLogWindow"/> in total on the sender's clock (each try keeps the log's own lock wait, so the last
    /// one may end up to one lock wait after the window); a line still not written leaves the reader to reconcile with
    /// status.json's <c>wake</c> (<see cref="UndeliveredWakes"/>). Never throws.
    /// </summary>
    private async Task LogDeliveredAsync(Wake wake, WakeAttempt sent, int attempt)
    {
        long started = _clock.GetTimestamp();
        for (int @try = 1; ; @try++)
        {
            if (await TryLogAsync(async log => await log.DeliveredAsync(wake, sent.Route, sent.Target, attempt, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false))
            {
                return;
            }

            if (_clock.GetElapsedTime(started) + DeliveredRetryPause >= DeliveredLogWindow)
            {
                _note(string.Create(CultureInfo.InvariantCulture,
                    $"wake {wake.Id}: the delivered line was not written after {@try} tries in {DeliveredLogWindow.TotalSeconds} s; status.json's wake (delivered) is what the readers go by (#258)"));
                return;
            }

            await Task.Delay(DeliveredRetryPause, _clock, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// How long the <c>delivered</c> line is tried for in total (#258).
    /// </summary>
    public static readonly TimeSpan DeliveredLogWindow = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The pause between two tries of the <c>delivered</c> line.
    /// </summary>
    public static readonly TimeSpan DeliveredRetryPause = TimeSpan.FromMilliseconds(500);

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
        string outcome = "failed";
        if (sent.Delivered)
        {
            outcome = "delivered";
        }
        else if (sent.Unknown)
        {
            outcome = "unknown";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"wake {wake.Id} send {attempt}: {outcome} ({where}){(sent.Error is { } e ? ": " + e : string.Empty)}{(sent.Detail is { } d ? "; " + d : string.Empty)}");
    }
}
