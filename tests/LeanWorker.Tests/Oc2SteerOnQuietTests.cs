using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The decision table of <c>ops/oc2-steer-on-quiet</c> (issue #492, the steer-on-quiet watchdog for
/// oc2-orch orchestrators), driven as a real bash process against a loopback stub of the fleet
/// server with fixture registry, state and log dirs — the script's <c>STEER_ON_QUIET_*</c> env
/// seams are the contract under test: a frozen streak of two with no worker leg fires the
/// interrupt + steer pair and logs it; a streak of one, changed tokens or a live
/// <c>LeanWorker --task</c> leg does nothing; <c>--dry-run</c> logs and posts nothing; a 404 row is
/// skipped soft; the state file round-trips; a missing runtime is a non-zero config error.
/// </summary>
[Collection("launcher-process-state")]
public sealed class Oc2SteerOnQuietTests : IDisposable
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(60);

    private const string Password = "pw-steer-tests-never-on-a-command-line";
    private const string Sid = "ses_orch-20261221-010000-watchme";

    private readonly TempDirs _dirs = new();
    private readonly StubFleet _server = new();

    public void Dispose()
    {
        _server.Dispose();
        _dirs.Dispose();
    }

    // ---- the decision table

    [Fact]
    public async Task A_frozen_streak_of_two_with_no_worker_leg_fires_the_pair_and_logs_itAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);

        LauncherProcess.Result first = await RunAsync(env);
        Assert.Equal(0, first.ExitCode);
        JsonObject stateOne = await ReadJsonAsync(stateFile);
        Assert.Equal(1, (int)stateOne[Sid]!["streak"]!);
        Assert.Equal(42, (int)stateOne[Sid]!["outputTokens"]!);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        Assert.False(File.Exists(log));

        LauncherProcess.Result second = await RunAsync(env);
        Assert.Equal(0, second.ExitCode);
        StubFleet.Call interrupt = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        StubFleet.Call steer = Assert.Single(_server.Calls, c => c.Path.EndsWith("/synthetic", StringComparison.Ordinal));
        Assert.Equal("POST", interrupt.Method);
        Assert.Equal("POST", steer.Method);
        JsonObject body = JsonNode.Parse(steer.Body!)!.AsObject();
        Assert.Matches("^msg_oc2-unstick-\\d+$", (string)body["id"]!);
        Assert.Equal("continue from disk state", (string)body["text"]!);
        Assert.Equal("steer", (string)body["delivery"]!);

        // The evidence log: one timestamped line with the fired pair, and no secret anywhere.
        string line = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z ", line);
        Assert.Contains(Sid, line, StringComparison.Ordinal);
        Assert.Contains("interrupt=204", line, StringComparison.Ordinal);
        Assert.Contains("steer=200", line, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, await File.ReadAllTextAsync(log, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.DoesNotContain(Password, second.Stdout + second.Stderr, StringComparison.Ordinal);

        // The auth rode as a Basic header (the oc2-continue shape), carrying the password file's
        // value — never the raw password on a command line.
        Assert.All(_server.Calls, c => Assert.Equal("opencode:" + Password, BasicToken(c.Authorization)));

        // The fired session's frozen state is reset.
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(Sid));
    }

    [Fact]
    public async Task A_frozen_streak_of_one_takes_no_actionAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);

        LauncherProcess.Result result = await RunAsync(env);

        Assert.Equal(0, result.ExitCode);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        JsonObject state = await ReadJsonAsync(stateFile);
        Assert.Equal(1, (int)state[Sid]!["streak"]!);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task Changed_tokens_reset_the_streakAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        long output = 42;
        AnswerFrozen(() => output);

        _ = await RunAsync(env);
        output = 99;
        LauncherProcess.Result second = await RunAsync(env);

        Assert.Equal(0, second.ExitCode);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        JsonObject state = await ReadJsonAsync(stateFile);
        Assert.Equal(99, (int)state[Sid]!["outputTokens"]!);
        Assert.Equal(1, (int)state[Sid]!["streak"]!);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task A_live_worker_leg_blocks_the_unstickAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig(legPattern: null);
        AnswerFrozen(42);
        string leg = Path.Combine(_dirs.Create("leg"), "LeanWorker");
        await File.WriteAllTextAsync(leg, "#!/bin/sh\nsleep 30\n", TestContext.Current.CancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(leg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        using Process worker = Process.Start(new ProcessStartInfo(leg, "--task") { UseShellExecute = false })!;
        try
        {
            _ = await RunAsync(env);
            LauncherProcess.Result second = await RunAsync(env);

            Assert.Equal(0, second.ExitCode);
            // The real default pattern (`LeanWorker --task`) matched the leg: both runs stood down.
            Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
            JsonObject state = await ReadJsonAsync(stateFile);
            Assert.Equal(2, (int)state[Sid]!["streak"]!);
            Assert.False(File.Exists(log));
        }
        finally
        {
            worker.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Dry_run_logs_the_actions_and_posts_nothingAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);

        _ = await RunAsync(env, "--dry-run");
        LauncherProcess.Result second = await RunAsync(env, "--dry-run");

        Assert.Equal(0, second.ExitCode);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        string line = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
        Assert.Contains("dry-run", line, StringComparison.Ordinal);
        Assert.Contains(Sid, line, StringComparison.Ordinal);
        Assert.Matches("msg_oc2-unstick-\\d+", line);
        // A rehearsal still builds the frozen-state memory and does not reset it.
        Assert.Equal(2, (int)(await ReadJsonAsync(stateFile))[Sid]!["streak"]!);
    }

    [Fact]
    public async Task A_404_row_is_skipped_soft_while_a_healthy_session_still_firesAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, string registry) = Rig();
        const string gone = "ses_gone-20261221-000000";
        await File.WriteAllTextAsync(Path.Combine(registry, "vanished.json"), RegistryEntryJson(gone, Environment.ProcessId), TestContext.Current.CancellationToken);
        AnswerFrozen(42);

        LauncherProcess.Result first = await RunAsync(env);
        LauncherProcess.Result second = await RunAsync(env);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains(gone, first.Stderr, StringComparison.Ordinal);
        Assert.All(_server.Calls, c => Assert.DoesNotContain(gone + "/interrupt", c.Path, StringComparison.Ordinal));
        StubFleet.Call interrupt = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains(Sid, interrupt.Path, StringComparison.Ordinal);
        Assert.Contains(Sid, Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
        JsonObject state = await ReadJsonAsync(stateFile);
        Assert.False(state.ContainsKey(Sid));
        Assert.False(state.ContainsKey(gone));
    }

    [Fact]
    public async Task The_state_file_round_tripsAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(7);
        await File.WriteAllTextAsync(stateFile,
            new JsonObject { [Sid] = new JsonObject { ["outputTokens"] = 7, ["frozenSince"] = "2026-12-20T23:00:00Z", ["streak"] = 1 } }.ToJsonString(),
            TestContext.Current.CancellationToken);

        // The seeded previous check plus this run's equal tokens = two consecutive checks: fire.
        LauncherProcess.Result seeded = await RunAsync(env);
        Assert.Equal(0, seeded.ExitCode);
        _ = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains("interrupt=204", Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(Sid));

        // The reset half: a seeded entry whose row stopped busy is dropped.
        _server.Answer = (method, path) => method is "GET" && path == "/api/session/" + Sid
            ? (200, Row(Sid, 7, busy: false))
            : (404, "{}");
        await File.WriteAllTextAsync(stateFile,
            new JsonObject { [Sid] = new JsonObject { ["outputTokens"] = 9, ["frozenSince"] = "2026-12-20T23:00:00Z", ["streak"] = 1 } }.ToJsonString(),
            TestContext.Current.CancellationToken);
        LauncherProcess.Result idle = await RunAsync(env);
        Assert.Equal(0, idle.ExitCode);
        Assert.Equal("{}", (await File.ReadAllTextAsync(stateFile, TestContext.Current.CancellationToken)).Trim());
    }

    [Fact]
    public async Task A_missing_runtime_is_a_config_error_and_touches_nothingAsync()
    {
        (Dictionary<string, string> env, _, string log, _) = Rig();
        env["STEER_ON_QUIET_RUNTIME"] = Path.Combine(_dirs.Create("nowhere"), "runtime.json");

        LauncherProcess.Result result = await RunAsync(env);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("runtime.json not found", result.Stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Calls);
        Assert.False(File.Exists(log));
    }

    // ---- the adversarial pack: registry hygiene

    [Fact]
    public async Task A_dead_pid_row_is_skipped_while_a_live_row_still_firesAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, string registry) = Rig();
        // A pid that is gone for certain: a finished child. The script's liveness rule is `ps -p`
        // (the oc2-orch rule) — a dead pid's row must never reach the fleet, its busy flag or
        // stale timestamps notwithstanding.
        using Process corpse = Process.Start(new ProcessStartInfo("/bin/sleep", "0.1") { UseShellExecute = false })!;
        await corpse.WaitForExitAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        int deadPid = corpse.Id;
        const string deadSid = "ses_orch-20261221-020000-deadone";
        await File.WriteAllTextAsync(Path.Combine(registry, "dead.json"), RegistryEntryJson(deadSid, deadPid), TestContext.Current.CancellationToken);

        AnswerFrozen(42);
        LauncherProcess.Result first = await RunAsync(env);
        LauncherProcess.Result second = await RunAsync(env);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.All(_server.Calls, c => Assert.DoesNotContain(deadSid, c.Path, StringComparison.Ordinal));
        StubFleet.Call interrupt = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains(Sid, interrupt.Path, StringComparison.Ordinal);
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(deadSid));
        Assert.Contains(Sid, await File.ReadAllTextAsync(log, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.DoesNotContain(deadSid, await File.ReadAllTextAsync(log, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_non_oc2_orch_source_row_is_skippedAsync()
    {
        (Dictionary<string, string> env, _, string log, string registry) = Rig();
        // Isolate: only the non-oc2-orch rows stay in the registry (the rig's healthy row leaves).
        File.Delete(Path.Combine(registry, "watched.json"));
        // The track filter: LeanWorker's own bookkeeping rows and rows without a source stay out
        // of this watchdog even with a live pid (this test process).
        await File.WriteAllTextAsync(Path.Combine(registry, "lw-row.json"), new JsonObject
        {
            ["schema"] = 1,
            ["track"] = "lean-worker",
            ["sessionId"] = "ses_lw-bookkeeping-0001",
            ["pid"] = Environment.ProcessId,
            ["source"] = "lean-worker",
        }.ToJsonString(), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(registry, "no-source.json"), new JsonObject
        {
            ["schema"] = 1,
            ["track"] = "manual",
            ["sessionId"] = "ses_manual-0002",
            ["pid"] = Environment.ProcessId,
        }.ToJsonString(), TestContext.Current.CancellationToken);

        LauncherProcess.Result result = await RunAsync(env);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(_server.Calls);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task A_row_without_session_id_or_pid_is_skipped_softAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, string registry) = Rig();
        // Isolate: only the half-written rows stay in the registry (the rig's healthy row leaves).
        File.Delete(Path.Combine(registry, "watched.json"));
        await File.WriteAllTextAsync(Path.Combine(registry, "no-sid.json"), new JsonObject
        {
            ["schema"] = 1,
            ["track"] = "watched",
            ["pid"] = Environment.ProcessId,
            ["source"] = "oc2-orch",
        }.ToJsonString(), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(registry, "no-pid.json"), new JsonObject
        {
            ["schema"] = 1,
            ["track"] = "watched",
            ["sessionId"] = "ses_orch-20261221-030000-nopid",
            ["source"] = "oc2-orch",
        }.ToJsonString(), TestContext.Current.CancellationToken);

        LauncherProcess.Result result = await RunAsync(env);

        // Soft: the run exits 0 and touches nothing — a half-written registry row is not a config
        // error, and a run that processed no session never writes the state file.
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(_server.Calls);
        Assert.False(File.Exists(stateFile));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task A_non_json_registry_row_is_skipped_softAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, string registry) = Rig();
        // Isolate: only the garbage row stays in the registry (the rig's healthy row leaves).
        File.Delete(Path.Combine(registry, "watched.json"));
        await File.WriteAllTextAsync(Path.Combine(registry, "garbage.json"), "not-json{{{", TestContext.Current.CancellationToken);

        LauncherProcess.Result result = await RunAsync(env);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("unreadable registry entry", result.Stderr, StringComparison.Ordinal);
        Assert.Empty(_server.Calls);
        Assert.False(File.Exists(stateFile));
        Assert.False(File.Exists(log));
    }

    // ---- the adversarial pack: streak dynamics

    [Fact]
    public async Task A_streak_built_under_a_live_leg_is_preserved_and_fires_when_the_leg_clearsAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);

        // Two frozen checks under a live leg: stand down, but KEEP counting (the state write
        // happens before the leg gate — the leg may end between checks).
        env["STEER_ON_QUIET_LEG_PATTERN"] = "dotnet"; // the test host itself is a live match
        _ = await RunAsync(env);
        _ = await RunAsync(env);
        Assert.Equal(2, (int)(await ReadJsonAsync(stateFile))[Sid]!["streak"]!);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));

        // The leg clears: the preserved streak fires at once, without rebuilding from one.
        env["STEER_ON_QUIET_LEG_PATTERN"] = "zzz-steer-tests-no-leg";
        LauncherProcess.Result third = await RunAsync(env);
        Assert.Equal(0, third.ExitCode);
        StubFleet.Call interrupt = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains(Sid, interrupt.Path, StringComparison.Ordinal);
        string line = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
        Assert.Contains("streak=3", line, StringComparison.Ordinal);
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(Sid));
    }

    [Fact]
    public async Task Tokens_moving_at_the_threshold_reset_the_streak_and_rebuild_before_a_fireAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        long output = 42;
        AnswerFrozen(() => output);

        // The streak reaches the threshold under a live leg and is preserved.
        env["STEER_ON_QUIET_LEG_PATTERN"] = "dotnet";
        _ = await RunAsync(env);
        _ = await RunAsync(env);
        Assert.Equal(2, (int)(await ReadJsonAsync(stateFile))[Sid]!["streak"]!);

        // Tokens move at the threshold: the memory resets to one — a preserved streak never
        // carries over across moving tokens even with the leg now gone.
        output = 99;
        env["STEER_ON_QUIET_LEG_PATTERN"] = "zzz-steer-tests-no-leg";
        LauncherProcess.Result third = await RunAsync(env);
        Assert.Equal(0, third.ExitCode);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        JsonObject state = await ReadJsonAsync(stateFile);
        Assert.Equal(99, (int)state[Sid]!["outputTokens"]!);
        Assert.Equal(1, (int)state[Sid]!["streak"]!);
        Assert.False(File.Exists(log));

        // The rebuild: the second consecutive frozen 99 check is a legitimate fire.
        LauncherProcess.Result fourth = await RunAsync(env);
        Assert.Equal(0, fourth.ExitCode);
        _ = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains("streak=2", Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_fired_pair_does_not_refire_while_the_row_stays_frozenAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);

        _ = await RunAsync(env); // the first frozen check: streak one, no fire
        LauncherProcess.Result second = await RunAsync(env); // the second: fires, state reset

        // The fired session's frozen state was reset: the next run starts from streak one and
        // stands down — an unstick that did not clear the busy flag is never hammered.
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(1, _server.Calls.Count(c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal)));
        Assert.Equal(1, _server.Calls.Count(c => c.Path.EndsWith("/synthetic", StringComparison.Ordinal)));
        _ = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
        LauncherProcess.Result third = await RunAsync(env); // the row is STILL busy + frozen 42
        Assert.Equal(0, third.ExitCode);
        Assert.Equal(1, _server.Calls.Count(c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal)));
        Assert.Equal(1, _server.Calls.Count(c => c.Path.EndsWith("/synthetic", StringComparison.Ordinal)));
        Assert.Equal(1, (int)(await ReadJsonAsync(stateFile))[Sid]!["streak"]!);
    }

    // ---- the adversarial pack: failed pairs keep the state and retry

    /// <summary>
    /// A raw-TCP fleet for the transport-failure case only: HttpListener cannot produce a curl
    /// transport error (an aborted response completes with a status, a mid-close stop either
    /// corrupts the body or races the backlog and hangs the script's timeout-less curl). In
    /// broken mode the interrupt answer promises <c>Content-Length: 999</c> and delivers three
    /// bytes, then closes: curl exits 18 (partial transfer) with no usable status — the script's
    /// <c>if ! call_api</c> branch. <see cref="NormalMode"/> answers everything normally.
    /// </summary>
    private sealed class RawTcpFleet : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepts;

        public RawTcpFleet(string sessionId, long output)
        {
            string row = Row(sessionId, output, busy: true);
            _listener.Start();
            _ = _stop.Token.Register(() => _listener.Stop());
            _accepts = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        _ = ServeAsync(client, sessionId, row, this);
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException or OperationCanceledException)
                {
                    // The stop: the accept loop ends, it never runs the accept again.
                }
            }, CancellationToken.None);
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        }

        public string Url { get; }

        /// <summary>
        /// False: the interrupt is a short transfer (curl exit 18). True: all normal.
        /// </summary>
        public bool NormalMode { get; set; }

        private static async Task ServeAsync(TcpClient client, string sessionId, string row, RawTcpFleet fleet)
        {
            using TcpClient c = client;
            NetworkStream stream = c.GetStream();
            string head = await ReadHeadAsync(stream);
            string method = head.Split(' ')[0];
            string path = head.Split(' ')[1];
            if (!fleet.NormalMode && method is "POST" && path.EndsWith("/interrupt", StringComparison.Ordinal))
            {
                // The promised 999 with three bytes delivered and a close: curl exit 18.
                await stream.WriteAsync(Encoding.UTF8.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 999\r\nConnection: close\r\n\r\n{\"s"), CancellationToken.None);
                return;
            }

            (int status, string payload) = (method, path) switch
            {
                ("GET", var p) when p == "/api/session/" + sessionId => (200, row),
                ("POST", var p) when p.EndsWith("/interrupt", StringComparison.Ordinal) => (204, string.Empty),
                ("POST", var p) when p.EndsWith("/synthetic", StringComparison.Ordinal) => (200, /*lang=json,strict*/ "{\"data\":{\"id\":\"msg_x\"}}"),
                _ => (404, "{}"),
            };
            string answer = "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + (status is 204 ? "No Content" : "OK")
                + "\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(payload).ToString(CultureInfo.InvariantCulture)
                + "\r\nConnection: close\r\n\r\n" + payload;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(answer), CancellationToken.None);
        }

        private static async Task<string> ReadHeadAsync(NetworkStream stream)
        {
            byte[] buffer = new byte[8_192];
            int read = 0;
            while (read < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(read), CancellationToken.None);
                if (n is 0)
                {
                    break;
                }

                read += n;
                if (Encoding.UTF8.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }
            }

            return Encoding.UTF8.GetString(buffer, 0, read);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _listener.Dispose();
            _stop.Dispose();
            _ = _accepts;
        }
    }

    [Fact]
    public async Task An_interrupt_transport_error_posts_no_steer_and_the_next_run_retriesAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, string registry) = Rig();
        // Only the raw-fleet row stays in the registry: this test talks to its own server.
        File.Delete(Path.Combine(registry, "watched.json"));
        const string sid = Sid + "-raw";
        string pwFile = Path.Combine(_dirs.Create("steer-pw-raw"), "password");
        await File.WriteAllTextAsync(pwFile, Password, TestContext.Current.CancellationToken);
        RawTcpFleet raw = new(sid, 42);
        try
        {
            // The runtime points at the raw fleet for this test alone (the stub stays idle).
            env["STEER_ON_QUIET_RUNTIME"] = Path.Combine(_dirs.Create("steer-rt-raw"), "runtime.json");
            await File.WriteAllTextAsync(env["STEER_ON_QUIET_RUNTIME"], new JsonObject
            {
                ["opencode2"] = new JsonObject { ["url"] = raw.Url, ["passwordFile"] = pwFile },
            }.ToJsonString(), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(registry, "watched-raw.json"), RegistryEntryJson(sid, Environment.ProcessId), TestContext.Current.CancellationToken);
            // Seed the previous frozen check: this run is the second consecutive one, so the pair fires.
            await File.WriteAllTextAsync(stateFile,
                new JsonObject { [sid] = new JsonObject { ["outputTokens"] = 42, ["frozenSince"] = "2026-12-21T04:00:00Z", ["streak"] = 1 } }.ToJsonString(),
                TestContext.Current.CancellationToken);

            LauncherProcess.Result first = await RunAsync(env);
            Assert.Equal(0, first.ExitCode);
            string line = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
            Assert.Contains("interrupt=transport-error", line, StringComparison.Ordinal);
            Assert.Contains("steer=-", line, StringComparison.Ordinal);
            // The state was kept: the entry (written before the attempt) survives for the retry.
            Assert.True((await ReadJsonAsync(stateFile)).ContainsKey(sid));

            // The next run fires the whole pair — the preserved streak needs no rebuild.
            raw.NormalMode = true;
            LauncherProcess.Result second = await RunAsync(env);
            Assert.Equal(0, second.ExitCode);
            string[] lines = await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken);
            Assert.Equal(2, lines.Length);
            Assert.Contains("interrupt=204", lines[1], StringComparison.Ordinal);
            Assert.Contains("steer=200", lines[1], StringComparison.Ordinal);
            Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(sid));
        }
        finally
        {
            raw.Dispose();
        }
    }

    [Fact]
    public async Task An_interrupt_http_error_posts_no_steer_and_keeps_the_stateAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);
        // Seed the previous frozen check: this run is the second consecutive one, so the pair fires.
        await File.WriteAllTextAsync(stateFile,
            new JsonObject { [Sid] = new JsonObject { ["outputTokens"] = 42, ["frozenSince"] = "2026-12-21T04:00:00Z", ["streak"] = 1 } }.ToJsonString(),
            TestContext.Current.CancellationToken);
        _server.Answer = (method, path) => method switch
        {
            "GET" when path == "/api/session/" + Sid => (200, Row(Sid, 42, busy: true)),
            "POST" when path == "/api/session/" + Sid + "/interrupt" => (500, /*lang=json,strict*/ "{\"error\":\"boom\"}"),
            _ => (404, "{}"),
        };

        LauncherProcess.Result result = await RunAsync(env);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(_server.Calls, c => c.Path.EndsWith("/synthetic", StringComparison.Ordinal));
        string line = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
        Assert.Contains("interrupt=500", line, StringComparison.Ordinal);
        Assert.Contains("steer=-", line, StringComparison.Ordinal);
        Assert.True((await ReadJsonAsync(stateFile)).ContainsKey(Sid));
    }

    [Fact]
    public async Task A_failed_steer_is_retried_on_the_next_run_with_one_post_per_fireAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);
        int steers = 0;
        // Seed the previous frozen check: the first run is already the second consecutive one.
        await File.WriteAllTextAsync(stateFile,
            new JsonObject { [Sid] = new JsonObject { ["outputTokens"] = 42, ["frozenSince"] = "2026-12-21T04:00:00Z", ["streak"] = 1 } }.ToJsonString(),
            TestContext.Current.CancellationToken);
        _server.Answer = (method, path) => method switch
        {
            "GET" when path == "/api/session/" + Sid => (200, Row(Sid, 42, busy: true)),
            "POST" when path == "/api/session/" + Sid + "/interrupt" => (204, string.Empty),
            "POST" when path.EndsWith("/synthetic", StringComparison.Ordinal) && ++steers is 1
                => (500, /*lang=json,strict*/ "{\"error\":\"boom\"}"),
            "POST" when path.EndsWith("/synthetic", StringComparison.Ordinal)
                => (200, /*lang=json,strict*/ "{\"data\":{\"id\":\"msg_x\"}}"),
            _ => (404, "{}"),
        };

        // Fire one: the interrupt lands, the steer fails. The state must survive (the del is a
        // success-only step) and the log names the failed steer with its id.
        LauncherProcess.Result first = await RunAsync(env);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(1, _server.Calls.Count(c => c.Path.EndsWith("/synthetic", StringComparison.Ordinal)));
        string failed = Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken));
        Assert.Contains("steer=500", failed, StringComparison.Ordinal);
        Assert.Matches("id=msg_oc2-unstick-\\d+", failed);
        Assert.True((await ReadJsonAsync(stateFile)).ContainsKey(Sid));

        // The retry: exactly one more steer (one post per fire, no internal duplication), the
        // ids retry-safe-shaped, the state cleared only by the success.
        LauncherProcess.Result second = await RunAsync(env);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(2, steers);
        Assert.Equal(2, _server.Calls.Count(c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal)));
        Assert.Equal(2, _server.Calls.Count(c => c.Path.EndsWith("/synthetic", StringComparison.Ordinal)));
        string[] lines = await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken);
        Assert.Equal(2, lines.Length);
        Assert.Contains("steer=200", lines[1], StringComparison.Ordinal);
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(Sid));
    }

    // ---- the adversarial pack: env seams, leak safety, the shipped units

    [Fact]
    public async Task Dry_run_at_streak_three_still_posts_nothingAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        AnswerFrozen(42);

        LauncherProcess.Result last = new(0, string.Empty, string.Empty);
        for (int i = 0; i < 3; i++)
        {
            last = await RunAsync(env, "--dry-run");
            Assert.Equal(0, last.ExitCode);
        }

        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        Assert.True(File.Exists(log), "no evidence log after three dry runs; third run's stderr: " + last.Stderr);
        // Run one (streak 1) is no action and logs nothing; runs two and three rehearse the pair.
        string[] lines = await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line => Assert.Contains("dry-run: would POST /interrupt", line, StringComparison.Ordinal));
        Assert.Contains("streak=3", lines[1], StringComparison.Ordinal);
        // The rehearsal keeps counting and never resets: a real run after three dry runs fires at once.
        Assert.Equal(3, (int)(await ReadJsonAsync(stateFile))[Sid]!["streak"]!);
    }

    /// <summary>
    /// FLAGGED (see the report): the override <c>STEER_ON_QUIET_MIN_STREAK=1</c> is accepted and
    /// fires on the FIRST frozen check — the two-consecutive rule (the operator's rule, the
    /// default 2) weakens to one without an explicit note in the script's header. This test pins
    /// the as-is behavior; if the floor moves to 2, this test moves with it.
    /// </summary>
    [Fact]
    public async Task A_min_streak_of_one_fires_on_the_first_frozen_checkAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        env["STEER_ON_QUIET_MIN_STREAK"] = "1";
        AnswerFrozen(42);

        LauncherProcess.Result result = await RunAsync(env);

        Assert.Equal(0, result.ExitCode);
        _ = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains("streak=1", Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(Sid));
    }

    [Fact]
    public async Task A_min_streak_of_three_needs_three_frozen_checksAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        env["STEER_ON_QUIET_MIN_STREAK"] = "3";
        AnswerFrozen(42);

        LauncherProcess.Result first = await RunAsync(env);
        LauncherProcess.Result second = await RunAsync(env);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        Assert.False(File.Exists(log));
        LauncherProcess.Result third = await RunAsync(env);
        Assert.Equal(0, third.ExitCode);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        _ = Assert.Single(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.Contains("streak=3", Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("abc")]
    [InlineData("-1")]
    public async Task A_bad_min_streak_is_a_config_error_and_touches_nothingAsync(string value)
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        env["STEER_ON_QUIET_MIN_STREAK"] = value;
        AnswerFrozen(42);

        LauncherProcess.Result result = await RunAsync(env);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("STEER_ON_QUIET_MIN_STREAK", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("positive integer", result.Stderr, StringComparison.Ordinal);
        Assert.All(_server.Calls, c => Assert.Equal("GET", c.Method));
        Assert.False(File.Exists(stateFile));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task The_auth_header_matches_the_oc2_orch_wire_shape_and_leaks_nothingAsync()
    {
        // The family shape (oc2-orch's `curl -u "opencode:$PW"`): Basic with base64("opencode:" + pw).
        string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + Password));
        (Dictionary<string, string> env, _, string log, _) = Rig();
        AnswerFrozen(42);

        _ = await RunAsync(env);
        _ = await RunAsync(env);

        // One precomputed header for every call of the run (GET, interrupt, steer), byte-identical.
        Assert.NotEmpty(_server.Calls);
        Assert.All(_server.Calls, c => Assert.Equal(expected, c.Authorization));
        string logText = await File.ReadAllTextAsync(log, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Password, logText, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", logText, StringComparison.Ordinal);
        Assert.DoesNotContain("Basic", logText, StringComparison.Ordinal);
        Assert.DoesNotContain(expected, logText, StringComparison.Ordinal);
        // The password never rides a URL path or a request body either.
        Assert.All(_server.Calls, c =>
        {
            Assert.DoesNotContain(Password, c.Path, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, c.Body ?? string.Empty, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// An explicitly EMPTY override is the bash <c>:-</c> default semantics, not the validator's
    /// business: it falls back to the operator's 2 (the safe direction) — pinned here so a change
    /// to strict rejection is a conscious one.
    /// </summary>
    [Fact]
    public async Task An_empty_min_streak_means_the_default_twoAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        env["STEER_ON_QUIET_MIN_STREAK"] = string.Empty;
        AnswerFrozen(42);

        LauncherProcess.Result first = await RunAsync(env);
        LauncherProcess.Result second = await RunAsync(env);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(1, _server.Calls.Count(c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal)));
        Assert.Contains("streak=2", Assert.Single(await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)), StringComparison.Ordinal);
        Assert.False((await ReadJsonAsync(stateFile)).ContainsKey(Sid));
    }

    [Fact]
    public async Task A_busy_row_without_usable_tokens_fails_closedAsync()
    {
        (Dictionary<string, string> env, string stateFile, string log, _) = Rig();
        _server.Answer = (method, path) => method is "GET" && path == "/api/session/" + Sid
            ? (200, /*lang=json,strict*/ "{\"data\":{\"id\":\"" + Sid + "\",\"time\":{\"busy\":1700000000600},\"tokens\":{\"input\":10}}}")
            : (404, "{}");

        LauncherProcess.Result result = await RunAsync(env);

        // A busy row whose tokens.output is missing or non-numeric is not a fire: the frozen
        // tokens are the discriminator, fail closed, skip soft — before any state write.
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("without usable tokens.output", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Calls, c => c.Path.EndsWith("/interrupt", StringComparison.Ordinal));
        Assert.False(File.Exists(stateFile));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public async Task The_shipped_units_match_the_specAsync()
    {
        string service = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "ops", "oc2-steer-on-quiet.service"), TestContext.Current.CancellationToken);
        string timer = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "ops", "oc2-steer-on-quiet.timer"), TestContext.Current.CancellationToken);

        // The operator's ruling: every 5 minutes, no catch-up on wake, a oneshot that runs the
        // checkout's script by the header's install path.
        Assert.Contains("Type=oneshot", service, StringComparison.Ordinal);
        Assert.Contains("ExecStart=%h/Repository_v2/lean-worker/ops/oc2-steer-on-quiet", service, StringComparison.Ordinal);
        Assert.Contains("OnCalendar=*:0/5", timer, StringComparison.Ordinal);
        Assert.Contains("Persistent=false", timer, StringComparison.Ordinal);
        Assert.Contains("Unit=oc2-steer-on-quiet.service", timer, StringComparison.Ordinal);
        // The %h path is the script the header's install steps point at (the checkout this repo is).
        Assert.Equal(Path.Combine(RepoRoot(), "ops", "oc2-steer-on-quiet"), Path.GetFullPath(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) +
            Path.DirectorySeparatorChar + "Repository_v2/lean-worker/ops/oc2-steer-on-quiet"));
        Assert.True(File.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Repository_v2", "lean-worker", "ops", "oc2-steer-on-quiet")));
        // No credential material anywhere in the shipped units.
        Assert.DoesNotContain("password", service + timer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Basic ", service + timer, StringComparison.Ordinal);
    }

    // ---- the rig

    /// <summary>
    /// Writes the runtime.json (pointing at the stub with a fixture password file) and one
    /// oc2-orch registry entry whose pid is this live test process; returns the env map and the
    /// state/log/registry paths. <paramref name="legPattern"/> null leaves the script's real
    /// default pattern in place; a value pins the leg check away from the machine's own state.
    /// </summary>
    private (Dictionary<string, string> Env, string StateFile, string Log, string RegistryDir) Rig(string? legPattern = "zzz-steer-tests-no-leg")
    {
        string pwFile = Path.Combine(_dirs.Create("steer-pw"), "password");
        File.WriteAllText(pwFile, Password);
        string runtimeDir = _dirs.Create("steer-rt");
        string runtime = Path.Combine(runtimeDir, "runtime.json");
        File.WriteAllText(runtime, new JsonObject
        {
            ["opencode2"] = new JsonObject { ["url"] = _server.Url, ["passwordFile"] = pwFile },
        }.ToJsonString());
        string registry = _dirs.Create("steer-registry");
        WriteRegistryEntry(registry, "watched.json", Sid, Environment.ProcessId);
        string stateFile = Path.Combine(_dirs.Create("steer-state"), "state.json");
        string log = Path.Combine(_dirs.Create("steer-log"), "steer-on-quiet.log");
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["STEER_ON_QUIET_RUNTIME"] = runtime,
            ["STEER_ON_QUIET_ORCHESTRATORS"] = registry,
            ["STEER_ON_QUIET_STATEFILE"] = stateFile,
            ["STEER_ON_QUIET_LOG"] = log,
        };
        if (legPattern is not null)
        {
            env["STEER_ON_QUIET_LEG_PATTERN"] = legPattern;
        }

        return (env, stateFile, log, registry);
    }

    /// <summary>
    /// The fleet answers: the busy row with the frozen output, the interrupt 204, the steer 200.
    /// </summary>
    private void AnswerFrozen(long output) => AnswerFrozen(() => output);

    private void AnswerFrozen(Func<long> output)
    {
        _server.Answer = (method, path) => method switch
        {
            "GET" when path == "/api/session/" + Sid => (200, Row(Sid, output(), busy: true)),
            "POST" when path == "/api/session/" + Sid + "/interrupt" => (204, string.Empty),
            "POST" when path == "/api/session/" + Sid + "/synthetic" => (200, /*lang=json,strict*/ "{\"data\":{\"id\":\"msg_x\"}}"),
            _ => (404, "{}"),
        };
    }

    private static string Row(string id, long output, bool busy)
    {
        JsonObject time = new() { ["created"] = 1_700_000_000_000, ["updated"] = 1_700_000_000_500 };
        if (busy)
        {
            time["busy"] = 1_700_000_000_600;
        }

        return new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["id"] = id,
                ["outcome"] = "running",
                ["cost"] = 0,
                ["time"] = time,
                ["tokens"] = new JsonObject
                {
                    ["input"] = 10,
                    ["output"] = output,
                    ["reasoning"] = 0,
                    ["cache"] = new JsonObject { ["read"] = 0, ["write"] = 0 },
                },
            },
        }.ToJsonString();
    }

    private static void WriteRegistryEntry(string dir, string name, string sessionId, int pid) =>
        File.WriteAllText(Path.Combine(dir, name), RegistryEntryJson(sessionId, pid));

    private static string RegistryEntryJson(string sessionId, int pid)
    {
        return new JsonObject
        {
            ["schema"] = 1,
            ["track"] = "watched",
            ["sessionId"] = sessionId,
            ["pid"] = pid,
            ["transcriptPath"] = null,
            ["startedAt"] = "2026-12-21T00:00:00Z",
            ["startTicks"] = null,
            ["bootId"] = null,
            ["handoff"] = null,
            ["source"] = "oc2-orch",
        }.ToJsonString();
    }

    private static string BasicToken(string? authorization)
    {
        Assert.NotNull(authorization);
        Assert.StartsWith("Basic ", authorization, StringComparison.Ordinal);
        return Encoding.UTF8.GetString(Convert.FromBase64String(authorization["Basic ".Length..]));
    }

    private static async Task<JsonObject> ReadJsonAsync(string path) =>
        JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!.AsObject();

    private async Task<LauncherProcess.Result> RunAsync(Dictionary<string, string> env, params string[] args)
    {
        ProcessStartInfo psi = new("/bin/bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dirs.Create("steer-cwd"),
        };
        psi.ArgumentList.Add(ScriptPath());
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach ((string name, string value) in env)
        {
            psi.Environment[name] = value;
        }

        LauncherProcess.Result result = await LauncherProcess.RunAsync(psi, _limit);
        return result;
    }

    private static string ScriptPath() => Path.Combine(RepoRoot(), "ops", "oc2-steer-on-quiet");

    private static string RepoRoot()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ops", "oc2-steer-on-quiet")))
        {
            d = d.Parent;
        }

        return d is null
            ? throw new InvalidOperationException("no repository root with ops/oc2-steer-on-quiet above " + AppContext.BaseDirectory)
            : d.FullName;
    }
}
