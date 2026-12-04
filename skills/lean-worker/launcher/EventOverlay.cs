// What `status --watch` learns from GET /api/event between two reads of the server (spec T4: the table refreshes from
// the event stream). The events change a session's running flag (session.execution.started / .succeeded / .failed /
// .interrupted), its outcome, its open permission requests (permission.asked / permission.replied), its inbox
// (session.inbox.enqueued / .delivered), its cost (session.usage.updated) and its current step or tool
// (session.step.started, session.tool.input.started with the tool's name, session.tool.success / .failed back to the
// step); every other type is ignored (the table depends on none: unlike the follower, an unknown type is no failure).
// Each event's fields are untrusted and checked one by one; one that does not fit is dropped.
//
// Concurrency: the event reader applies events and the watch's poller swaps in new snapshots on other threads, the
// draw loop takes views; every member holds one lock, and a view is a copy. Ordering between a snapshot and the events:
// every change carries the sequence number of the event that made it; a poll takes the current number when it starts
// (Mark) and, when its snapshot lands, drops the changes older than that (Settle), since the snapshot read after them
// already holds their effect. A change that arrived while the poll ran stays on top of the snapshot until the next one.
// The step is not in a snapshot at all, so it is kept until the session's execution ends, or until a snapshot that
// holds every change of the session says it is not active (#264 m3: a lost execution-end event leaves no step counting
// on an idle session). At most MaxSessions sessions and MaxEntries permission and inbox items in all are tracked; an
// event past either asks for a full read instead, at most once per CapRefreshPause (#265 m4); a session whose changes a
// snapshot holds and that has no step is evicted at that snapshot. An ended execution asks for a full read too (m-a): a
// session running at the last snapshot had its inbox unread, so it shows stale ("waiting not checked") until the next one.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class EventOverlay(TimeProvider clock)
{
    /// <summary>
    /// The most sessions tracked.
    /// </summary>
    public const int MaxSessions = 5000;

    /// <summary>
    /// The most permission and inbox items tracked over all sessions (#265 m4).
    /// </summary>
    public const int MaxEntries = 20_000;

    /// <summary>
    /// The shortest time between two full reads asked for because a bound was reached (#265 m4).
    /// </summary>
    public static readonly TimeSpan CapRefreshPause = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest step or tool text kept.
    /// </summary>
    public const int MaxStep = 64;

    /// <summary>
    /// The step text while a model call runs (no tool).
    /// </summary>
    public const string StepText = "step";

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    private long _seq;
    private long _version;
    private int _entries;
    private long? _capAskedAt;

    /// <summary>
    /// What the events say about one session on top of the last snapshot: running or not (null: no event since),
    /// the outcome (an empty string: cleared by a new execution), the permission requests asked and answered since, the
    /// inbox items added minus delivered, the cost, and the step or tool with when it began.
    /// </summary>
    internal sealed record SessionEvents(bool? Active, string? Outcome, IReadOnlySet<string> Asked, IReadOnlySet<string> Replied, int InboxDelta,
        decimal? Cost, string? Step, DateTimeOffset? Since);

    /// <summary>
    /// Counts every change (the draw loop redraws when it moved).
    /// </summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>
    /// The sequence number a poll starts at.
    /// </summary>
    public long Mark()
    {
        lock (_gate)
        {
            return _seq;
        }
    }

    /// <summary>
    /// A snapshot from a poll that started at <paramref name="mark"/> landed: the changes it already holds are dropped.
    /// With <paramref name="active"/> (the snapshot's running sessions), a session whose running flag the snapshot holds
    /// and that it does not show running loses its step (#264 m3); a session left with nothing on top of the snapshot is
    /// evicted (#265 m4).
    /// </summary>
    public void Settle(long mark, IReadOnlySet<string>? active = null)
    {
        lock (_gate)
        {
            List<string> empty = [];
            foreach ((string id, Entry e) in _sessions)
            {
                e.Settle(mark, active?.Contains(id));
                if (e.Empty)
                {
                    empty.Add(id);
                }
            }

            foreach (string id in empty)
            {
                _ = _sessions.Remove(id);
            }

            _entries = _sessions.Values.Sum(e => e.Items);
        }
    }

    /// <summary>
    /// How many sessions are tracked now.
    /// </summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>
    /// Applies one event; true when it asks for a full read of the server (a new session, an event past
    /// <see cref="MaxSessions"/> or <see cref="MaxEntries"/> at most once per <see cref="CapRefreshPause"/>, or an
    /// execution that ended: the session's inbox was not read while it ran, m-a).
    /// </summary>
    public bool Apply(JsonObject ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        string? type = ServerSession.Str(ev, "type", 128);
        if (type is "session.created")
        {
            return true;
        }

        if (ev["data"] is not JsonObject data || ServerSession.Str(data, "sessionID", ServerSession.MaxId) is not { } id || type is null)
        {
            return false;
        }

        DateTimeOffset now = clock.GetUtcNow();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out Entry? e))
            {
                if (_sessions.Count >= MaxSessions)
                {
                    return CapRefresh();
                }

                e = new Entry();
                _sessions[id] = e;
            }

            long seq = ++_seq;
            bool room = _entries < MaxEntries;
            int before = e.Items;
            if (e.Apply(type, data, seq, now, room))
            {
                _ = Interlocked.Increment(ref _version);
            }

            _entries += e.Items - before;
            if (!room && Entry.Adds(type))
            {
                // The item was not tracked: a full read gives it (rate-limited).
                return CapRefresh();
            }
        }

        return type is "session.execution.succeeded" or "session.execution.failed" or "session.execution.interrupted";
    }

    // #265 m4: a bound was reached; a full read is asked for at most once per CapRefreshPause. Called under the lock.
    private bool CapRefresh()
    {
        long now = clock.GetTimestamp();
        if (_capAskedAt is { } at && clock.GetElapsedTime(at, now) < CapRefreshPause)
        {
            return false;
        }

        _capAskedAt = now;
        return true;
    }

    /// <summary>
    /// A copy of what the events say, per session.
    /// </summary>
    public IReadOnlyDictionary<string, SessionEvents> View()
    {
        lock (_gate)
        {
            return _sessions.ToDictionary(p => p.Key, p => p.Value.View(), StringComparer.Ordinal);
        }
    }

    private sealed class Entry
    {
        private readonly Dictionary<string, long> _asked = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _replied = new(StringComparer.Ordinal);
        private readonly List<(long Seq, int Delta)> _inbox = [];
        private (bool Value, long Seq)? _active;
        private (string Value, long Seq)? _outcome;
        private (decimal Value, long Seq)? _cost;
        private string? _step;
        private DateTimeOffset? _since;
        private long _stepSeq;

        /// <summary>
        /// The permission and inbox items held.
        /// </summary>
        public int Items => _asked.Count + _replied.Count + _inbox.Count;

        /// <summary>
        /// Nothing on top of the snapshot: no change, no step.
        /// </summary>
        public bool Empty => _active is null && _outcome is null && _cost is null && _step is null && Items is 0;

        public bool Apply(string type, JsonObject data, long seq, DateTimeOffset now, bool room)
        {
            if (type is "session.execution.started")
            {
                _active = (true, seq);
                _outcome = (string.Empty, seq);
                Step(StepText, now, seq);
                return true;
            }

            if (type is "session.execution.succeeded" or "session.execution.failed" or "session.execution.interrupted")
            {
                _active = (false, seq);
                _outcome = (type["session.execution.".Length..], seq);
                (_step, _since) = (null, null);
                return true;
            }

            if (type is "session.step.started" or "session.tool.success" or "session.tool.failed")
            {
                Step(StepText, now, seq);
                return true;
            }

            if (type is "session.tool.input.started")
            {
                Step(ServerSession.Str(data, "name", 1024) is { } name ? TerminalText.Clean(name, MaxStep) : "tool", now, seq);
                return true;
            }

            if (type is "session.usage.updated")
            {
                return ApplyCost(data, seq);
            }

            // #265 m4: past the overlay's MaxEntries no item that adds one is kept (the caller asks for a full read); a
            // reply or a delivery, which removes one, still applies (it stays bounded by the per-session MaxItems).
            return (room || !Adds(type)) && ApplyItem(type, data, seq);
        }

        /// <summary>
        /// An event that adds a waiting item (refused past the overlay's MaxEntries).
        /// </summary>
        public static bool Adds(string type) => type is "permission.asked" or "session.inbox.enqueued";

        private bool ApplyItem(string type, JsonObject data, long seq)
        {
            if (type is "permission.asked" && ServerSession.Str(data, "id", ServerSession.MaxId) is { } asked && _asked.Count < ServerSource.MaxItems)
            {
                _asked[asked] = seq;
                return true;
            }

            if (type is "permission.replied" && ServerSession.Str(data, "requestID", ServerSession.MaxId) is { } replied && _replied.Count < ServerSource.MaxItems)
            {
                _replied[replied] = seq;
                return true;
            }

            if (type is not ("session.inbox.enqueued" or "session.inbox.delivered") || _inbox.Count >= ServerSource.MaxItems)
            {
                return false;
            }

            _inbox.Add((seq, type.EndsWith("enqueued", StringComparison.Ordinal) ? 1 : -1));
            return true;
        }

        private bool ApplyCost(JsonObject data, long seq)
        {
            if (ServerSession.Number(data["cost"]) is not { } cost || cost is < 0 or > 1_000_000)
            {
                return false;
            }

            _cost = ((decimal)cost, seq);
            return true;
        }

        private void Step(string text, DateTimeOffset now, long seq)
        {
            _stepSeq = seq;
            if (string.Equals(_step, text, StringComparison.Ordinal) && _since is not null)
            {
                return;
            }

            (_step, _since) = (text, now);
        }

        /// <summary>
        /// The changes up to <paramref name="mark"/> dropped; with <paramref name="active"/> false (the snapshot does not
        /// show the session running), no newer running flag and no step event since the mark, the step too (#264 m3).
        /// </summary>
        public void Settle(long mark, bool? active)
        {
            _active = _active is { Seq: var a } && a <= mark ? null : _active;
            if (active is false && _active is null && _stepSeq <= mark)
            {
                (_step, _since) = (null, null);
            }

            _outcome = _outcome is { Seq: var o } && o <= mark ? null : _outcome;
            _cost = _cost is { Seq: var c } && c <= mark ? null : _cost;
            Drop(_asked, mark);
            Drop(_replied, mark);
            _ = _inbox.RemoveAll(x => x.Seq <= mark);
        }

        private static void Drop(Dictionary<string, long> map, long mark)
        {
            foreach (string key in map.Where(p => p.Value <= mark).Select(p => p.Key).ToList())
            {
                _ = map.Remove(key);
            }
        }

        public SessionEvents View()
        {
            return new SessionEvents(_active?.Value, _outcome?.Value, new HashSet<string>(_asked.Keys, StringComparer.Ordinal),
                new HashSet<string>(_replied.Keys, StringComparer.Ordinal), _inbox.Sum(x => x.Delta), _cost?.Value, _step, _since);
        }
    }
}
