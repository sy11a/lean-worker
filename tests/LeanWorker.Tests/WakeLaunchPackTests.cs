using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.WakeLaunchRig;

namespace LeanWorker.Tests;

/// <summary>
/// The wakes pack (#259, #262) through <see cref="V2Client.WakeOwnerAsync"/> against <see cref="FakeV2Server"/> (the
/// real <see cref="Opencode2Api"/> and <see cref="V2Call"/>): only a 409 on the post whose <c>_tag</c> is
/// <c>ConflictError</c> is a delivery accepted earlier; another tag, none, or a 409 on the read before the post fails
/// the send (#259). A stdout that cannot be flushed is noted and the wake still goes; a wake step that throws writes an
/// <c>undelivered.jsonl</c> line (or notes why it could not); a failure around the step is noted in the launcher log and
/// on stderr (#262).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class WakeLaunchPackTests : IDisposable
{
    private const string StepFailed = "test: the wake step failed";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    /// <summary>
    /// The wake of a fresh run dir sent once through <paramref name="server"/> (<see cref="WakeLaunchRig.V2Options"/>,
    /// then <paramref name="configure"/>), with Console.Error captured (into <paramref name="stderr"/> when given): its
    /// end state, the options, the run dir and what went to stderr.
    /// </summary>
    private async Task<(string? State, Options O, string RunDir, string Stderr)> WakeOnceAsync(FakeV2Server server, Action<Options>? configure = null,
        RunWake.WakeStop? stop = null, StringWriter? stderr = null)
    {
        Options o = V2Options(_dirs, server);
        configure?.Invoke(o);
        string runDir = Path.Combine(_dirs.Create("lw-wake-runs"), "20261203-090000-pack");
        _ = Directory.CreateDirectory(runDir);
        TextWriter oldError = Console.Error;
        await using StringWriter own = new();
        StringWriter error = stderr ?? own;
        Console.SetError(error);
        try
        {
            string? state = await V2Client.WakeOwnerAsync(o, o.Opencode2Server, live: null, runDir, ("success", 0), new Outcome(),
                (Path.Combine(runDir, "stderr.txt"), ChainGoesOn: false), excluded: null, stop);
            return (state, o, runDir, error.ToString());
        }
        finally
        {
            Console.SetError(oldError);
        }
    }

    private static async Task<JsonObject[]> LinesAsync(Options o)
    {
        if (!File.Exists(o.WakeLogPath!))
        {
            return [];
        }

        string[] lines = await File.ReadAllLinesAsync(o.WakeLogPath!, TestContext.Current.CancellationToken);
        return [.. lines.Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())];
    }

    [Theory]
    [InlineData("{\"_tag\":\"SessionBusyError\"}")]
    [InlineData("{\"message\":\"conflict\"}")]
    [InlineData("not json")]
    public async Task Issue_259_a_409_on_the_post_without_the_ConflictError_tag_is_a_failed_send_not_accepted_earlierAsync(string body)
    {
        using FakeV2Server server = Server(orchestrator: true);
        server.Before = (r, _) => Task.FromResult(IsSynthetic(r) ? FakeV2Server.Answer(HttpStatusCode.Conflict, body) : null);

        (string? state, Options o, string runDir, _) = await WakeOnceAsync(server);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        _ = Assert.Single(server.Requests, r => IsSynthetic(r));
        JsonObject last = (await LinesAsync(o))[^1];
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.Opencode, Orchestrator), (Str(last, "state"), Str(last, "route"), Str(last, "target")));
        Assert.Contains("409", Str(last, "error"), StringComparison.Ordinal);
        Assert.DoesNotContain(WakeSender.AcceptedEarlier, LauncherLog(runDir), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue_259_a_409_on_the_read_before_the_post_is_a_failed_send_even_with_the_ConflictError_tagAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        server.Before = (r, _) => Task.FromResult(r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/api/session/" + Orchestrator
            ? FakeV2Server.Answer(HttpStatusCode.Conflict, "{\"_tag\":\"ConflictError\"}")
            : AcceptSynthetic(r));

        (string? state, Options o, string runDir, _) = await WakeOnceAsync(server);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        Assert.Contains("409", Str((await LinesAsync(o))[^1], "error"), StringComparison.Ordinal);
        Assert.DoesNotContain(WakeSender.AcceptedEarlier, LauncherLog(runDir), StringComparison.Ordinal);
    }

    /// <summary>
    /// A stdout whose flush throws (a closed pipe).
    /// </summary>
    private sealed class UnflushableWriter : StringWriter
    {
        public override void Flush() => throw new IOException("test: stdout is closed");

        public override Task FlushAsync() => throw new IOException("test: stdout is closed");
    }

    [Fact]
    public async Task Issue_262_a_stdout_that_cannot_be_flushed_is_noted_and_the_wake_is_still_sentAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        TextWriter oldOut = Console.Out;
        await using UnflushableWriter broken = new();
        Console.SetOut(broken);
        (string? State, Options O, string RunDir, string Stderr) sent;
        try
        {
            sent = await WakeOnceAsync(server);
        }
        finally
        {
            Console.SetOut(oldOut);
        }

        Assert.Equal(UndeliveredLog.Delivered, sent.State);
        _ = OnePostBody(server, sent.RunDir, "success", 0);
        Assert.Contains("wake: stdout could not be flushed before the send: test: stdout is closed", LauncherLog(sent.RunDir), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue_262_a_wake_step_that_throws_writes_its_undelivered_line_with_route_noneAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);

        (string? state, Options o, string runDir, string stderr) = await WakeOnceAsync(server, o => o.WakeRelayLookup = _ => throw new InvalidOperationException(StepFailed));

        Assert.Equal(UndeliveredLog.Undelivered, state);
        JsonObject line = Assert.Single(await LinesAsync(o));
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.NoRoute), (Str(line, "state"), Str(line, "route")));
        Assert.Null(line["target"]);
        Assert.Equal("the wake step failed: " + StepFailed, Str(line, "error"));
        Assert.Equal(Wake.IdOf(Track, Path.GetFileName(runDir)), Str(line, "id"));
        Assert.Contains("wake failed: " + StepFailed, LauncherLog(runDir), StringComparison.Ordinal);
        Assert.Contains("wake: not delivered to track " + Track + ": " + StepFailed, stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue_262_a_wake_step_that_throws_with_an_unwritable_log_notes_that_the_line_could_not_be_writtenAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        string file = Path.Combine(_dirs.Create("lw-wake-file"), "not-a-folder");
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);

        (string? state, _, string runDir, string stderr) = await WakeOnceAsync(server, o =>
        {
            o.WakeLogPath = Path.Combine(file, UndeliveredLog.FolderName, UndeliveredLog.FileName);
            o.WakeRelayLookup = _ => throw new InvalidOperationException(StepFailed);
        });

        Assert.Equal(UndeliveredLog.Undelivered, state);
        string log = LauncherLog(runDir);
        Assert.Contains("wake failed: " + StepFailed, log, StringComparison.Ordinal);
        Assert.Contains("could not be written", log, StringComparison.Ordinal);
        Assert.Contains("wake: not delivered to track " + Track, stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue_262_a_failure_around_the_wake_step_is_noted_in_the_launcher_log_and_on_stderrAsync()
    {
        using FakeV2Server server = Server(orchestrator: true);
        // A stop handler already let go: reading its token throws before RunWake's own catch.
        RunWake.WakeStop stop = RunWake.WakeStop.Arm();
        stop.Dispose();

        (string? state, _, string runDir, string stderr) = await WakeOnceAsync(server, stop: stop);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.DoesNotContain(server.Requests, r => IsSynthetic(r));
        Assert.Contains("wake failed: ", LauncherLog(runDir), StringComparison.Ordinal);
        Assert.Contains("wake: not delivered to track " + Track + ": ", stderr, StringComparison.Ordinal);
        Assert.Contains("see " + Path.Combine(runDir, "stderr.txt.launcher"), stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stderr whose every write throws (a closed stream); counts the writes tried.
    /// </summary>
    private sealed class BrokenErrorWriter : StringWriter
    {
        private int _writes;

        public int Writes => Volatile.Read(ref _writes);

        public override void Write(char value) => throw Broken();

        public override void Write(string? value) => throw Broken();

        public override void Write(ReadOnlySpan<char> buffer) => throw Broken();

        public override void WriteLine(string? value) => throw Broken();

        public override void WriteLine(ReadOnlySpan<char> buffer) => throw Broken();

        public override Task WriteLineAsync(string? value) => throw Broken();

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) => throw Broken();

        private IOException Broken()
        {
            _ = Interlocked.Increment(ref _writes);
            return new IOException("test: stderr is closed");
        }
    }

    /// <summary>
    /// A msg-relay runner whose relay is always killed at its time limit (#256: unknown).
    /// </summary>
    private sealed class TimeLimitRelay : IWakeRelay
    {
        public Task<RelayRun> RunAsync(string command, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(RelayRun.KilledOnTimeLimit);
    }

    /// <summary>
    /// Review m7: at an undelivered end, a stderr that throws does not reach the wake step's catch, so the sender's own
    /// last line (msg-relay, unknown) stays the last one and no route-none line follows it.
    /// </summary>
    [Fact]
    public async Task Review_m7_a_stderr_that_throws_at_an_undelivered_end_leaves_the_senders_unknown_relay_line_lastAsync()
    {
        using FakeV2Server server = Server(orchestrator: false);
        using EnvScope env = EnvScope.Clean((OwnerKeys.RelayNameVariable, "track-relay"));
        await using BrokenErrorWriter broken = new();

        (string? state, Options o, string runDir, _) = await WakeOnceAsync(server, o => o.WakeRelayRunner = new TimeLimitRelay(), stderr: broken);

        Assert.Equal(UndeliveredLog.Undelivered, state);
        Assert.True(broken.Writes > 0, "the undelivered end wrote nothing to stderr");
        JsonObject[] lines = await LinesAsync(o);
        Assert.DoesNotContain(lines, l => Str(l, "route") is WakeSender.NoRoute);
        JsonObject last = lines[^1];
        Assert.Equal((UndeliveredLog.Undelivered, WakeSender.Relay, "track-relay"), (Str(last, "state"), Str(last, "route"), Str(last, "target")));
        Assert.True(last["unknown"]?.GetValue<bool>(), last.ToJsonString());
        Assert.DoesNotContain("wake failed: ", LauncherLog(runDir), StringComparison.Ordinal);
    }
}
