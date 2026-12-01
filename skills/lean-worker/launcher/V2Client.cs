// One v2 run's client side (spec L1-L4, W5, S6): the API client of the verified connection, the follower reading
// GET /api/event on a task of its own, the stop (V2Stop) and the drive WorkerProcess runs the client with. The follower
// is subscribed before the client starts; after the client step the run waits for the session's end (bounded), then
// stops the follower. The steps the follower and the stop take are appended to <run>/stderr.txt.launcher.

using System.Globalization;

namespace LeanWorker;

internal sealed class V2Client
{
    /// <summary>
    /// How long the run waits for the session's end after the client step returned (the stop already waited).
    /// </summary>
    public static readonly TimeSpan EndWait = TimeSpan.FromSeconds(30);

    private readonly Opencode2Api _api;
    private readonly CancellationTokenSource _cancel;
    private readonly Task _following;
    private readonly Action<string> _log;

    private V2Client(Opencode2Api api, SessionFollower follower, V2Drive drive, Prepared prepared, CancellationTokenSource cancel, Task following, Action<string> log)
    {
        _api = api;
        Follower = follower;
        Drive = drive;
        Prepared = prepared;
        _cancel = cancel;
        _following = following;
        _log = log;
    }

    public SessionFollower Follower { get; }

    public V2Drive Drive { get; }

    public Prepared Prepared { get; }

    /// <summary>
    /// The session's end once <see cref="FinishAsync"/> returned; null when it did not end in time.
    /// </summary>
    public SessionEnd? End { get; private set; }

    /// <summary>
    /// Subscribes the follower for session <paramref name="sessionId"/> and returns once its first event stream is
    /// open (a failure of that first connection is thrown: exit 8 for a server that does not answer).
    /// </summary>
    public static async Task<V2Client> StartAsync(V2Connection server, string sessionId, Prepared client, Meter meter, Outcome outcome,
                                                  RunStatus? live, string model, string logPath)
    {
        object gate = new();
        void Log(string line)
        {
            lock (gate)
            {
                File.AppendAllText(logPath, $"{DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)} opencode 2: {line}{Environment.NewLine}", Json.Utf8);
            }
        }

        Opencode2Api api = new(server);
        V2Drive? drive = null;
        SessionFollower follower = new(api, sessionId, meter, outcome, live, model, reason => drive?.Request(reason), Log);
        V2Stop stop = new(api, sessionId, Log);
        drive = new V2Drive(follower.Ended, (target, why) => stop.StopAsync(target, follower.Ended, why));
        CancellationTokenSource cancel = new();
        Task following = Task.Run(() => follower.RunAsync(cancel.Token));
        try
        {
            await follower.Connected.ConfigureAwait(false);
        }
        catch
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            cancel.Dispose();
            api.Dispose();
            throw;
        }

        return new V2Client(api, follower, drive, client, cancel, following, Log);
    }

    /// <summary>
    /// After the client step: the session's end (up to <see cref="EndWait"/>), then the follower stopped and the API
    /// client released.
    /// </summary>
    public async Task FinishAsync()
    {
        Task ended = Follower.Ended;
        if (await Task.WhenAny(ended, Task.Delay(EndWait)).ConfigureAwait(false) == ended)
        {
            End = await Follower.Ended.ConfigureAwait(false);
        }
        else
        {
            _log($"the session did not end within {EndWait.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s after the client step");
        }

        await _cancel.CancelAsync().ConfigureAwait(false);
        try
        {
            await _following.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LaunchException or HttpRequestException or IOException or OperationCanceledException)
        {
            _log("follower stopped: " + ex.Message);
        }

        _cancel.Dispose();
        _api.Dispose();
    }

    /// <summary>
    /// The outcome of a v2 run from its session's end (not the client's exit, L1): a result needs text, a last step
    /// that did not ask for tools and <c>succeeded</c>; a session that did not succeed, a metering failure, or a
    /// session resumed after a server restart (its cut call redone) is an error, never a clean success.
    /// </summary>
    public static void Finish(Outcome o, SessionEnd? end, SessionFollower follower)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(follower);
        bool succeeded = end?.Outcome is "succeeded";
        o.HasResult = succeeded && o.Texts.Count > 0 && o.LastStepReason is not "tool-calls";
        if (o.LastStepReason is "length")
        {
            o.TerminalReason = "length";
        }

        o.TerminalReason ??= end?.Outcome;
        o.IsError = !succeeded || follower.MeteringFailed || follower.ResumedAfterRestart is not null;
        o.Report = string.Join('\n', o.Texts).Trim();
        o.Subtype = o.IsError ? "error" : "success";
    }
}
