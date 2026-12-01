using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec W5, S6; review minor C): what the stop of a v2 run waits for, V2Client's own-end wait, through a full
/// in-process v2 launch against <see cref="FakeV2Server"/> (Options.ServerHandler) with a stub run client. The
/// session's own end the follower brings during the stop ends the wait at once (no session read); after the follower's
/// crashed end (the client gone while the session was not running) the server's state decides, read every second, an
/// unreadable state being no end; a follower that died without an end has the server read the same way (a session the
/// server no longer has is ended). The launcher's log (<c>stderr.txt.launcher</c>) shows the stop saw the end after its
/// first interrupt, never its 30 s wait running out.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class V2ClientOwnEndTests : IDisposable
{
    private const string Track = "repo/oc2-end";
    private const string EndedAfterInterrupt = "session ended after the interrupt";
    private const string NoEnd = "no end within";

    private readonly TempDirs _dirs = new();
    private readonly string _marker;

    public V2ClientOwnEndTests() => _marker = Path.Combine(_dirs.Create("lw-oc2-end-mark"), "client-ran");

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// What the fake server saw, counted in its <c>Before</c> hook.
    /// </summary>
    private sealed class Seen
    {
        private int _interrupts;
        private int _readsAfterStop;

        public int Interrupts => Volatile.Read(ref _interrupts);

        public int ReadsAfterStop => Volatile.Read(ref _readsAfterStop);

        public void Interrupt() => Interlocked.Increment(ref _interrupts);

        public int ReadAfterStop() => Interlocked.Increment(ref _readsAfterStop);
    }

    private static bool IsInterrupt(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/interrupt", StringComparison.Ordinal);

    /// <summary>
    /// <c>GET /api/session/&lt;id&gt;</c> (not the active list, not a sub-route).
    /// </summary>
    private static bool IsSessionRead(HttpRequestMessage request)
    {
        string path = request.RequestUri!.AbsolutePath;
        const string Prefix = "/api/session/";
        return request.Method == HttpMethod.Get && path.StartsWith(Prefix, StringComparison.Ordinal)
               && !path[Prefix.Length..].Contains('/', StringComparison.Ordinal) && path != Prefix + "active";
    }

    /// <summary>
    /// The server's hook: interrupts are counted; the session reads once <paramref name="stopAt"/> interrupts were made
    /// (the stop's) are counted and answered by <paramref name="answer"/> (null: the fake server's own answer).
    /// </summary>
    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>> Hook(Seen seen, int stopAt, Func<int, HttpResponseMessage?> answer)
    {
        return (request, _) =>
        {
            if (IsInterrupt(request))
            {
                seen.Interrupt();
            }
            else if (IsSessionRead(request) && seen.Interrupts >= stopAt)
            {
                return Task.FromResult(answer(seen.ReadAfterStop()));
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };
    }

    private async Task WaitForClientAsync(CancellationToken cancellationToken)
    {
        for (int i = 0; i < 1500 && !File.Exists(_marker); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, cancellationToken);
        }
    }

    private static string SessionId(FakeV2Server server) => server.Sessions[0]["id"]!.GetValue<string>();

    /// <summary>
    /// The client of the v2 home: reads its prompt, touches the marker, then runs <paramref name="then"/>.
    /// </summary>
    private void WriteClient(string home, string then)
    {
        string script = Path.Combine(_dirs.Create("lw-oc2-end-client"), "opencode");
        File.WriteAllText(script, "#!/bin/sh\ncat >/dev/null\ntouch '" + _marker + "'\n" + then + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _ = Directory.CreateDirectory(Path.Combine(home, "bin"));
        _ = File.CreateSymbolicLink(Path.Combine(home, "bin", "opencode"), script);
    }

    /// <summary>
    /// One v2 launch against <paramref name="server"/> with the client running <paramref name="then"/> after its marker;
    /// returns the exit code, the run dir's summary and the launcher's log.
    /// </summary>
    private async Task<(int Code, JsonObject Summary, string Log)> LaunchAsync(FakeV2Server server, string then)
    {
        (string repo, string root) = await RunHardeningOpencode2Tests.NewRepoAsync(_dirs);
        (string config, string state, string home) = RunHardeningOpencode2Tests.Opencode2Files(_dirs, RunHardeningOpencode2Tests.RuntimeJson());
        Opencode2WorkerSessionTests.WriteValidGlobalConfig(home);
        _dirs.Track(Path.Combine(Path.GetDirectoryName(repo)!, ".worktrees", Path.GetFileName(repo)));
        WriteClient(home, then);
        (int code, string stdout) = await RunHardeningOpencode2Tests.LaunchAsync(root, RunHardeningOpencode2Tests.OpencodeSuccess, (config, state), o =>
        {
            o.Name = "end";
            o.Worktree = "oc2-end-wt";
            o.WorktreeBase = "HEAD";
            o.Opencode = "v2";
            o.OwnerTrack = Track;
            o.ServerHandler = server;
            o.AcceptedVersions = OpencodeVersions.ForTest(["2.4.2"]);
        });
        string runDir = RunAsyncGolden.RunDirFrom(stdout);
        string logFile = Path.Combine(runDir, "stderr.txt.launcher");
        string log = File.Exists(logFile) ? await File.ReadAllTextAsync(logFile, Token) : string.Empty;
        return (code, RunAsyncGolden.Summary(runDir), log);
    }

    private static string Why(JsonObject summary, string log) =>
        "status " + summary["status"]?.ToJsonString() + ", notes " + summary["notes"]?.ToJsonString() + "\nlauncher log:\n" + log;

    private static string[] Notes(JsonObject summary) => [.. summary["notes"]!.AsArray().Select(n => n!.GetValue<string>())];

    /// <summary>
    /// Connected, the root's execution started once the client ran, then an event type 2.4.2 does not have (a metering
    /// failure: the stop), then, once the stop's interrupt came, the session's own interrupted end.
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> UnknownThenInterruptedAsync(FakeV2Server server, Seen seen, Func<CancellationToken, Task> clientRan,
                                                                                 [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string id = SessionId(server);
        yield return V2Events.Connected();
        await clientRan(cancellationToken);
        yield return V2Events.Started(id);
        yield return V2Events.Of("session.lw-unknown", id, shape: "session.execution.started");
        for (int i = 0; i < 1500 && seen.Interrupts is 0; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, cancellationToken);
        }

        yield return V2Events.Of("session.execution.interrupted", id);
        await Task.Delay(TimeSpan.FromMinutes(2), TimeProvider.System, cancellationToken);
    }

    [Fact]
    public async Task The_session_own_end_during_the_stop_ends_the_wait_without_reading_the_sessionAsync()
    {
        Seen seen = new();
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };
        server.Before = Hook(seen, stopAt: 1, _ => null);
        server.Events = token => UnknownThenInterruptedAsync(server, seen, async t => await WaitForClientAsync(t), token);

        (int code, JsonObject summary, string log) = await LaunchAsync(server, "sleep 2");

        string why = Why(summary, log);
        Assert.True(summary["status"]!.GetValue<string>() is "error", why);
        Assert.NotEqual(0, code);
        Assert.Contains(Notes(summary), n => n.Contains("unknown opencode 2 event type session.lw-unknown", StringComparison.Ordinal));
        Assert.Contains("stop (metering failure): POST /api/session/", log, StringComparison.Ordinal);
        Assert.Contains(EndedAfterInterrupt, log, StringComparison.Ordinal);
        Assert.DoesNotContain(NoEnd, log, StringComparison.Ordinal);
        Assert.Equal(1, seen.Interrupts);
        Assert.Equal(0, seen.ReadsAfterStop);
    }

    /// <summary>
    /// Connected, then silence: the session never runs (no busy time), so the client's early exit ends the run crashed.
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> SilentAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return V2Events.Connected();
        await Task.Delay(TimeSpan.FromMinutes(2), TimeProvider.System, cancellationToken);
    }

    /// <summary>
    /// The <paramref name="n"/>th session read after the stop: the first fails (HTTP 500), the second finds the session
    /// as it is (not ended), from the third on it has ended (busy, then idle).
    /// </summary>
    private static HttpResponseMessage? FailsThenEnds(FakeV2Server server, int n)
    {
        if (n is 1)
        {
            return FakeV2Server.Answer(HttpStatusCode.InternalServerError, "{}");
        }

        if (n < 3)
        {
            return null;
        }

        JsonObject time = server.Sessions[0]["time"]!.AsObject();
        time["busy"] = 1;
        time["idle"] = 2;
        return null;
    }

    [Fact]
    public async Task After_a_crashed_end_the_server_state_decides_read_every_second_an_unreadable_one_being_no_endAsync()
    {
        Seen seen = new();
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };
        // Interrupt 1 is the follower's after the client's exit, 2 the stop's. Read 1 after it fails (HTTP 500), read 2
        // finds the session not ended, read 3 finds it ended.
        server.Before = Hook(seen, stopAt: 2, n => FailsThenEnds(server, n));
        server.Events = token => SilentAsync(token);
        DateTimeOffset start = DateTimeOffset.UtcNow;

        (_, JsonObject summary, string log) = await LaunchAsync(server, "exit 3");

        string why = Why(summary, log);
        Assert.True(summary["status"]!.GetValue<string>() is "crashed", why);
        Assert.Contains(Notes(summary), n => n.Contains("the run client exited with code 3 and the session is not running", StringComparison.Ordinal));
        Assert.Contains("stop (the run ended without the session's own end): POST /api/session/", log, StringComparison.Ordinal);
        Assert.Contains(EndedAfterInterrupt, log, StringComparison.Ordinal);
        Assert.DoesNotContain(NoEnd, log, StringComparison.Ordinal);
        Assert.Equal(2, seen.Interrupts);
        Assert.Equal(3, seen.ReadsAfterStop);
        Assert.True(DateTimeOffset.UtcNow - start < V2Stop.InterruptWait, "took " + (DateTimeOffset.UtcNow - start));
    }

    /// <summary>
    /// Connected, the root's execution started once the client ran, then the stream breaks with an exception the
    /// follower does not expect: it dies without an end (a metering failure, the stop).
    /// </summary>
    private static async IAsyncEnumerable<JsonObject> DiesAsync(FakeV2Server server, Func<CancellationToken, Task> clientRan,
                                                               [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return V2Events.Connected();
        await clientRan(cancellationToken);
        yield return V2Events.Started(SessionId(server));
        throw new InvalidOperationException("boom in the stream");
    }

    [Fact]
    public async Task A_follower_that_died_without_an_end_has_the_server_read_and_a_session_it_no_longer_has_is_endedAsync()
    {
        Seen seen = new();
        using FakeV2Server server = new() { Pid = Environment.ProcessId, Instructions = new(StringComparer.Ordinal) };
        server.Before = Hook(seen, stopAt: 1, _ => FakeV2Server.Answer(HttpStatusCode.NotFound, "{\"error\":\"not found\"}"));
        server.Events = token => DiesAsync(server, async t => await WaitForClientAsync(t), token);

        (_, JsonObject summary, string log) = await LaunchAsync(server, "sleep 2");

        string why = Why(summary, log);
        Assert.True(summary["status"]!.GetValue<string>() is "error", why);
        Assert.Contains(Notes(summary), n => n.Contains("boom in the stream", StringComparison.Ordinal));
        Assert.Contains("stop (metering failure): POST /api/session/", log, StringComparison.Ordinal);
        Assert.Contains(EndedAfterInterrupt, log, StringComparison.Ordinal);
        Assert.DoesNotContain(NoEnd, log, StringComparison.Ordinal);
        Assert.Equal(1, seen.ReadsAfterStop);
    }
}
