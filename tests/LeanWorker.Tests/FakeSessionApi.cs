using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// The <see cref="ISessionApi"/> of a follower or stop test: each <c>GET /api/event</c> subscription plays the next
/// scripted stream (its events, then an end, a drop with an exception, or silence until cancelled; a stream can also
/// fail to open); with no stream left a subscription fails with <see cref="Exhausted"/>. The identity reads answer
/// the scripted identities in order, the last one again once they run out. Every call is recorded with the clock's
/// time.
/// </summary>
internal sealed class FakeSessionApi(TimerClock clock) : ISessionApi
{
    /// <summary>
    /// The server process the follower sees first.
    /// </summary>
    public static readonly ServerIdentity First = new(100, 5000);

    private readonly object _gate = new();
    private readonly Queue<Stream> _streams = new();
    private readonly Queue<Func<ServerIdentity>> _identities = new();
    private Func<ServerIdentity> _identity = () => First;

    private sealed record Stream(IReadOnlyList<JsonObject> Events, Exception? Open, Exception? Then, bool Hang);

    /// <summary>
    /// What a subscription with no scripted stream left throws when it opens.
    /// </summary>
    public Func<Exception> Exhausted { get; set; } = () => new IOException("connection refused");

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c>: busy without idle by default.
    /// </summary>
    public Func<string, SessionState?> State { get; set; } = id => Busy(id);

    public Func<string, bool> Active { get; set; } = _ => false;

    /// <summary>
    /// The interrupt's <c>interrupted</c> flag (or what it throws).
    /// </summary>
    public Func<string, bool> Interrupted { get; set; } = _ => true;

    public Dictionary<string, List<JsonObject>> Messages { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// When set, answers <see cref="MessagesAsync"/> in place of <see cref="Messages"/> (it may throw or wait).
    /// </summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<JsonObject>>>? ReadMessages { get; set; }

    public Dictionary<string, List<string>> Children { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Every call as <c>name id@seconds</c>.
    /// </summary>
    public List<string> Calls { get; } = [];

    public static SessionState Busy(string id) => new(id, Outcome: null, Busy: 10, Idle: null);

    public static SessionState Ended(string id, string outcome = "succeeded") => new(id, outcome, Busy: 10, Idle: 20);

    public static SessionState NotRunning(string id) => new(id, Outcome: null, Busy: null, Idle: null);

    public IReadOnlyList<string> CallsNamed(string name)
    {
        lock (_gate)
        {
            return [.. Calls.Where(c => c.StartsWith(name + " ", StringComparison.Ordinal) || c.StartsWith(name + "@", StringComparison.Ordinal))];
        }
    }

    /// <summary>
    /// The times of the identity reads, in seconds.
    /// </summary>
    public IReadOnlyList<double> IdentityTimes() =>
        [.. CallsNamed("identity").Select(c => double.Parse(c[(c.IndexOf('@', StringComparison.Ordinal) + 1)..], System.Globalization.CultureInfo.InvariantCulture))];

    private void Record(string call)
    {
        lock (_gate)
        {
            Calls.Add(call + "@" + clock.Now.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// A stream of <paramref name="events"/> that then stays silent until it is cancelled.
    /// </summary>
    public FakeSessionApi Hangs(params JsonObject[] events) => Add(new Stream(events, Open: null, Then: null, Hang: true));

    /// <summary>
    /// A stream of <paramref name="events"/> that then drops (an <see cref="IOException"/>, or <paramref name="then"/>).
    /// </summary>
    public FakeSessionApi Drops(Exception? then, params JsonObject[] events) => Add(new Stream(events, Open: null, then ?? new IOException("reset by peer"), Hang: false));

    /// <summary>
    /// A subscription that fails to open with <paramref name="open"/>.
    /// </summary>
    public FakeSessionApi Fails(Exception open) => Add(new Stream([], open, Then: null, Hang: false));

    private FakeSessionApi Add(Stream stream)
    {
        lock (_gate)
        {
            _streams.Enqueue(stream);
        }

        return this;
    }

    /// <summary>
    /// The next identity reads answer these in order (a function may throw); the last one stays.
    /// </summary>
    public FakeSessionApi Identities(params Func<ServerIdentity>[] identities)
    {
        lock (_gate)
        {
            foreach (Func<ServerIdentity> identity in identities)
            {
                _identities.Enqueue(identity);
            }
        }

        return this;
    }

    public async IAsyncEnumerable<JsonObject> EventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Record("events");
        Stream stream;
        lock (_gate)
        {
            stream = _streams.Count > 0 ? _streams.Dequeue() : new Stream([], Exhausted(), Then: null, Hang: false);
        }

        await Task.Yield();
        if (stream.Open is { } open)
        {
            throw open;
        }

        foreach (JsonObject evt in stream.Events)
        {
            yield return evt;
        }

        if (stream.Then is { } then)
        {
            throw then;
        }

        if (stream.Hang)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);
        }
    }

    public Task<SessionState?> SessionStateAsync(string id, CancellationToken cancellationToken)
    {
        Record("state " + id);
        return Task.FromResult(State(id));
    }

    public async Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken)
    {
        Record("messages " + id);
        if (ReadMessages is { } read)
        {
            return await read(id, cancellationToken);
        }

        return Messages.TryGetValue(id, out List<JsonObject>? m) ? m : [];
    }

    public Task<IReadOnlyList<string>> ChildSessionsAsync(string id, CancellationToken cancellationToken)
    {
        Record("children " + id);
        return Task.FromResult<IReadOnlyList<string>>(Children.TryGetValue(id, out List<string>? c) ? c : []);
    }

    public Task<ServerIdentity> ServerIdentityAsync(CancellationToken cancellationToken)
    {
        Record("identity");
        Func<ServerIdentity> next;
        lock (_gate)
        {
            if (_identities.Count > 0)
            {
                _identity = _identities.Dequeue();
            }

            next = _identity;
        }

        return Task.FromResult(next());
    }

    public Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken)
    {
        Record("active " + id);
        return Task.FromResult(Active(id));
    }

    public Task<bool> InterruptAsync(string id, CancellationToken cancellationToken)
    {
        Record("interrupt " + id);
        return Task.FromResult(Interrupted(id));
    }
}
