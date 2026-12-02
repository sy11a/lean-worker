using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// What a test of `status` with an opencode 2 server needs (plan P3-10): a StatusIndexRig (runs, index, fake /proc,
/// fake clock), sources whose connect gives a fake server, and one call of the command as a caller with no identity;
/// for --watch with a host whose sleeps take a few real milliseconds and a fake terminal. A call replaces
/// <see cref="Console.Error"/>: use only in the "launcher-process-state" collection.
/// </summary>
/// <remarks>
/// A call can outlive its test: a watch test that fails before it awaits its watch leaves the call running, with
/// <see cref="Console.Error"/> still swapped for the call's writer. The next test of the collection (a launch that
/// writes its warnings to <see cref="Console.Error"/>, say) then wrote to that writer after the call disposed it
/// (ObjectDisposedException), or saved it as the writer to restore. So every call ends on the rig's own token, and
/// <see cref="DisposeAsync"/> cancels it and waits for every call to end (restoring the writer) before the next test
/// starts; and a call restores the writer it replaced only while its own is still the one in place.
/// </remarks>
internal sealed class StatusServerRig : IAsyncDisposable
{
    // How long the end of a test waits for its calls to end once cancelled.
    private static readonly TimeSpan _endWait = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _end = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private readonly List<Task> _calls = [];

    // The watches' host token: ended by the end of the test, or by EndWatches (a line-mode watch has no key to quit).
    private readonly CancellationTokenSource _host;

    public StatusServerRig() => _host = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);

    /// <summary>
    /// Ends every watch running as the host's token would (a stop of the process): the watch returns and its call
    /// gives its output.
    /// </summary>
    public void EndWatches() => _host.Cancel();

    public StatusIndexRig Idx { get; } = new();

    /// <summary>
    /// What a call gave: its exit code, its output and what it wrote to the error stream.
    /// </summary>
    internal sealed record Call(int Code, string Output, string Stderr);

    public StatusSources SourcesOf(FakeStatusServer server) => new(_ => Task.FromResult<IStatusServer>(server), Idx.State, configProblem: null);

    /// <summary>
    /// The run "joined" (owner k:1, track repo) whose status.json records the session ses_w; returns its run id (the
    /// <c>metadata.run</c> its session must hold to be joined).
    /// </summary>
    public string AddJoined()
    {
        return Idx.Add("joined", ["k:1"], tweak: d =>
        {
            d["session_id"] = "ses_w";
            d["owner_track"] = "repo";
        }).Id;
    }

    /// <summary>
    /// A server with only the session ses_w of run <paramref name="run"/>, running: a watch's table has the run's row alone.
    /// </summary>
    public static FakeStatusServer JoinedOnly(string run)
    {
        FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo", run: run)));
        _ = server.Active.Add("ses_w");
        return server;
    }

    /// <summary>
    /// One call of the command with <paramref name="sources"/>, and (for --watch) <paramref name="terminal"/>.
    /// </summary>
    public async Task<Call> CallAsync(StatusSources sources, FakeStatusTerminal? terminal, params string[] args)
    {
        // Set when this call restored the error writer: what the end of the test waits for.
        TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_calls)
        {
            _calls.Add(ended.Task);
        }

        try
        {
            return await CallCoreAsync(sources, terminal, args);
        }
        finally
        {
            ended.SetResult();
        }
    }

    private async Task<Call> CallCoreAsync(StatusSources sources, FakeStatusTerminal? terminal, string[] args)
    {
        CancellationToken end = _end.Token;
        TextWriter oldErr = Console.Error;
        await using StringWriter err = new();
        await using StringWriter text = new();
        await using TextWriter output = TextWriter.Synchronized(text);
        Console.SetError(err);
        TextWriter mine = Console.Error;
        Task<int>? run = null;
        try
        {
            StatusReader reader = new(Idx.Proc.Fs, Idx.Clock, FakeProcRoot.DefaultBoot);
            StatusEnvironment env = new(StatusIndexRig.NoCaller, Idx.Folder) { Sources = sources };
            StatusHost? host = terminal is null ? null : new StatusHost(async (d, t) => await Task.Delay(Short(d), TimeProvider.System, t), terminal, _host.Token);
            run = Task.Run(async () => await StatusCommand.RunAsync(args, output, reader, Idx.Root, env, host), end);
            int code = await run.WaitAsync(TimeSpan.FromSeconds(60), TimeProvider.System, end);
            return new Call(code, text.ToString(), err.ToString());
        }
        finally
        {
            // A call given up on (its time or the end of the test) is waited for before its writers go.
            if (run?.IsCompleted is false)
            {
                _ = await Task.WhenAny(run, Task.Delay(_endWait, TimeProvider.System, CancellationToken.None));
            }

            if (ReferenceEquals(Console.Error, mine))
            {
                Console.SetError(oldErr);
            }
        }
    }

    // A watch's sleeps in real time: 50 ms for an interval, 5 ms for its key slice.
    private static TimeSpan Short(TimeSpan delay) => delay >= TimeSpan.FromSeconds(1) ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Ends every call still running (a test that failed before awaiting its watch) and waits for them, so no call holds
    /// <see cref="Console.Error"/> into the next test; then removes the runs.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        Task[] calls;
        lock (_calls)
        {
            calls = [.. _calls];
        }

        _ = await Task.WhenAny(Task.WhenAll(calls), Task.Delay(_endWait, TimeProvider.System, CancellationToken.None));
        _host.Dispose();
        _end.Dispose();
        Idx.Dispose();
    }
}
