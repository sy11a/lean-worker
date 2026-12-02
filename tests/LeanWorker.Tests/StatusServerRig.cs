using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// What a test of `status` with an opencode 2 server needs (plan P3-10): a StatusIndexRig (runs, index, fake /proc,
/// fake clock), sources whose connect gives a fake server, and one call of the command as a caller with no identity;
/// for --watch with a host whose sleeps take a few real milliseconds and a fake terminal. A call replaces
/// <see cref="Console.Error"/>: use only in the "launcher-process-state" collection.
/// </summary>
internal sealed class StatusServerRig : IDisposable
{
    public StatusIndexRig Idx { get; } = new();

    /// <summary>
    /// What a call gave: its exit code, its output and what it wrote to the error stream.
    /// </summary>
    internal sealed record Call(int Code, string Output, string Stderr);

    public StatusSources SourcesOf(FakeStatusServer server) => new(_ => Task.FromResult<IStatusServer>(server), Idx.State, configProblem: null);

    /// <summary>
    /// The run "joined" (owner k:1, track repo) whose status.json records the session ses_w.
    /// </summary>
    public void AddJoined()
    {
        _ = Idx.Add("joined", ["k:1"], tweak: d =>
        {
            d["session_id"] = "ses_w";
            d["owner_track"] = "repo";
        });
    }

    /// <summary>
    /// A server with only the run's session ses_w, running: a watch's table has the run's row alone.
    /// </summary>
    public static FakeStatusServer JoinedOnly()
    {
        FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo")));
        _ = server.Active.Add("ses_w");
        return server;
    }

    /// <summary>
    /// One call of the command with <paramref name="sources"/>, and (for --watch) <paramref name="terminal"/>.
    /// </summary>
    public async Task<Call> CallAsync(StatusSources sources, FakeStatusTerminal? terminal, params string[] args)
    {
        TextWriter oldErr = Console.Error;
        await using StringWriter err = new();
        await using StringWriter text = new();
        await using TextWriter output = TextWriter.Synchronized(text);
        Console.SetError(err);
        try
        {
            StatusReader reader = new(Idx.Proc.Fs, Idx.Clock, FakeProcRoot.DefaultBoot);
            StatusEnvironment env = new(StatusIndexRig.NoCaller, Idx.Folder) { Sources = sources };
            StatusHost? host = terminal is null ? null : new StatusHost(async (d, t) => await Task.Delay(Short(d), TimeProvider.System, t), terminal, TestContext.Current.CancellationToken);
            int code = await Task.Run(async () => await StatusCommand.RunAsync(args, output, reader, Idx.Root, env, host), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(60), TimeProvider.System, TestContext.Current.CancellationToken);
            return new Call(code, text.ToString(), err.ToString());
        }
        finally
        {
            Console.SetError(oldErr);
        }
    }

    // A watch's sleeps in real time: 50 ms for an interval, 5 ms for its key slice.
    private static TimeSpan Short(TimeSpan delay) => delay >= TimeSpan.FromSeconds(1) ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromMilliseconds(5);

    public void Dispose() => Idx.Dispose();
}
