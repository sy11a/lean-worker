using System.Net;
using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.V2Events;

namespace LeanWorker.Tests;

/// <summary>
/// P3-08 (spec W2, D13, plan G12): <see cref="V2FinalTurn"/> on a fake <see cref="ISessionControl"/>. At the cap: the
/// metadata PATCH (<c>blocked: "budget"</c>), the permissions PATCH (the floor, <c>{*,*,deny}</c>, then only the report
/// write and the run dir's <c>external_directory</c>), exactly one steer (id stable per <c>&lt;track&gt;/&lt;run&gt;/budget</c>),
/// the stop after <see cref="V2FinalTurn.MaxSteps"/> root steps; a failed step stops at once and is named; no steer once
/// the session ended or the run was closed; <see cref="V2FinalTurn.CloseAsync"/> awaits the work under way. Also the
/// follower-level "one steer, never two" and <see cref="Opencode2Api"/>'s PATCH and steer on the wire.
/// </summary>
public sealed class V2FinalTurnTests : IDisposable
{
    private const string Track = "repo/name";
    private const string Run = "20261202-120000-job";
    private const string SessionId = "ses_lwfinal";

    private readonly string _runDir = ResolvedPath.Of(Directory.CreateTempSubdirectory("lw-final-run").FullName);
    private readonly List<WorkerStop> _stops = [];
    private readonly List<string> _log = [];
    private readonly FakeControl _api = new();
    private bool _ended;

    public void Dispose() => RunAsyncGolden.DeleteTempDir(_runDir);

    private SessionMeta Meta => SessionMeta.ForWorker(Track, Run, 1, _runDir);

    private static JsonArray Floor()
    {
        return
        [
            new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "ask" },
            new JsonObject { ["action"] = "shell", ["resource"] = "*", ["effect"] = "allow" },
            new JsonObject { ["action"] = "read", ["resource"] = "*", ["effect"] = "allow" },
            new JsonObject { ["action"] = "edit", ["resource"] = "*", ["effect"] = "allow" },
            new JsonObject { ["action"] = "external_directory", ["resource"] = "/tmp/*", ["effect"] = "allow" },
        ];
    }

    private V2FinalTurn Turn(JsonArray? floor = null, ISessionControl? api = null) =>
        new(api ?? _api, SessionId, Meta, floor ?? Floor(), _runDir, () => Volatile.Read(ref _ended), s => Stop(s), l => Log(l));

    private void Stop(WorkerStop stop)
    {
        lock (_stops)
        {
            _stops.Add(stop);
        }
    }

    private void Log(string line)
    {
        lock (_log)
        {
            _log.Add(line);
        }
    }

    private WorkerStop[] Stops()
    {
        lock (_stops)
        {
            return [.. _stops];
        }
    }

    private string[] Logged()
    {
        lock (_log)
        {
            return [.. _log];
        }
    }

    /// <summary>
    /// Waits (up to 30 s) until <paramref name="done"/> holds.
    /// </summary>
    private static async Task UntilAsync(Func<bool> done, string what)
    {
        for (int i = 0; i < 3000 && !done(); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }

        Assert.True(done(), "timed out waiting for " + what);
    }

    /// <summary>
    /// A session control that records each call (its kind, id, body) in order; a call can be held or made to throw.
    /// </summary>
    internal sealed class FakeControl : ISessionControl
    {
        private readonly object _gate = new();
        private readonly List<(string Kind, string Id, JsonObject? Body, string? InputId, string? Text)> _calls = [];
        private int _active;

        /// <summary>
        /// Runs inside each call after it is recorded, before <see cref="Hold"/>: may throw (the call fails).
        /// </summary>
        public Action<string>? Before { get; set; }

        /// <summary>
        /// Runs inside each call after <see cref="Before"/>: may wait (null: return at once).
        /// </summary>
        public Func<string, Task>? Hold { get; set; }

        /// <summary>
        /// Calls running at once at most (each call counts while its hook runs).
        /// </summary>
        public int MaxActive { get; private set; }

        public int Finished { get; private set; }

        public IReadOnlyList<(string Kind, string Id, JsonObject? Body, string? InputId, string? Text)> Calls
        {
            get
            {
                lock (_gate)
                {
                    return [.. _calls];
                }
            }
        }

        public string[] Kinds => [.. Calls.Select(c => c.Kind)];

        public async Task PatchSessionAsync(string id, JsonObject body, CancellationToken cancellationToken)
        {
            string kind = PatchKind(body);
            await RecordAsync((kind, id, (JsonObject)body.DeepClone(), null, null));
            Log(kind);
        }

        public async Task SteerAsync(string id, string inputId, string text, CancellationToken cancellationToken)
        {
            await RecordAsync(("steer", id, null, inputId, text));
            Log("steer");
        }

        /// <summary>
        /// The calls that returned without an exception, in order.
        /// </summary>
        public List<string> Returned { get; } = [];

        private void Log(string kind)
        {
            lock (_gate)
            {
                Returned.Add(kind);
            }
        }

        private static string PatchKind(JsonObject body)
        {
            if (body.ContainsKey("metadata"))
            {
                return "metadata";
            }

            return body.ContainsKey("permissions") ? "permissions" : "patch";
        }

        private async Task RecordAsync((string Kind, string Id, JsonObject? Body, string? InputId, string? Text) call)
        {
            lock (_gate)
            {
                _calls.Add(call);
                MaxActive = Math.Max(MaxActive, ++_active);
            }

            try
            {
                Before?.Invoke(call.Kind);
                if (Hold is { } hold)
                {
                    await hold(call.Kind);
                }
            }
            finally
            {
                lock (_gate)
                {
                    _active--;
                    Finished++;
                }
            }
        }
    }

    // ---- the order ----

    [Fact]
    public async Task At_the_cap_the_metadata_PATCH_then_the_permissions_PATCH_then_one_steer_are_sent_in_orderAsync()
    {
        V2FinalTurn turn = Turn();
        Assert.False(turn.Started);

        turn.Reached();
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        await turn.CloseAsync();

        Assert.True(turn.Started);
        Assert.Equal(1, turn.Steers);
        Assert.Null(turn.Failure);
        Assert.Equal(["metadata", "permissions", "steer"], _api.Kinds);
        Assert.Equal(1, _api.MaxActive);
        Assert.All(_api.Calls, c => Assert.Equal(SessionId, c.Id));
        Assert.Empty(Stops());
        Assert.Contains("the budget cap's final turn: session blocked, permissions locked, one steer sent", Logged(), StringComparer.Ordinal);

        JsonObject metadata = _api.Calls[0].Body!;
        Assert.Equal(["metadata"], metadata.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.True(JsonNode.DeepEquals(Meta.WithBudgetBlock().ToJson(), metadata["metadata"]), metadata.ToJsonString());
        Assert.Equal("budget", metadata["metadata"]!["blocked"]!.GetValue<string>());

        JsonObject permissions = _api.Calls[1].Body!;
        Assert.Equal(["permissions"], permissions.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.True(JsonNode.DeepEquals(V2FinalTurn.LockRules(Floor(), _runDir), permissions["permissions"]), permissions.ToJsonString());

        (_, _, _, string? inputId, string? text) = _api.Calls[2];
        Assert.Equal(SessionMeta.BudgetSteerId(Track, Run), inputId);
        Assert.Equal(V2FinalTurn.SteerText(_runDir), text);
    }

    [Fact]
    public async Task The_turn_asks_the_stop_once_after_MaxSteps_root_steps_past_the_capAsync()
    {
        V2FinalTurn turn = Turn();

        turn.RootStepEnded();                       // before the cap: not counted
        turn.Reached();
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        for (int i = 1; i < V2FinalTurn.MaxSteps; i++)
        {
            turn.RootStepEnded();
        }

        Assert.Empty(Stops());
        turn.RootStepEnded();
        Assert.Equal([WorkerStop.Meter], Stops());
        turn.RootStepEnded();
        turn.RootStepEnded();
        await turn.CloseAsync();

        Assert.Equal(3, V2FinalTurn.MaxSteps);
        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Contains("the budget cap's final turn: 3 steps ended after the cap; stopping the session", Logged(), StringComparer.Ordinal);
    }

    [Fact]
    public void Root_steps_before_the_cap_never_ask_the_stop()
    {
        V2FinalTurn turn = Turn();

        for (int i = 0; i < 10; i++)
        {
            turn.RootStepEnded();
        }

        Assert.Empty(Stops());
        Assert.Empty(_api.Calls);
    }

    // ---- one steer, never two ----

    [Fact]
    public async Task However_often_the_cap_is_reported_one_lock_and_one_steer_are_sentAsync()
    {
        V2FinalTurn turn = Turn();

        _ = Parallel.For(0, 64, _ => turn.Reached());
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        for (int i = 0; i < 10; i++)
        {
            turn.Reached();
        }

        await turn.CloseAsync();
        turn.Reached();

        Assert.Equal(1, turn.Steers);
        Assert.Equal(["metadata", "permissions", "steer"], _api.Kinds);
    }

    [Fact]
    public async Task The_steer_id_is_stable_per_track_run_and_budget_and_never_a_wake_idAsync()
    {
        FakeControl second = new();
        V2FinalTurn one = Turn();
        V2FinalTurn two = Turn(api: second);

        one.Reached();
        two.Reached();
        await UntilAsync(() => _api.Finished is 3 && second.Finished is 3, "both steers");

        string id = _api.Calls[2].InputId!;
        Assert.Equal(id, second.Calls[2].InputId);
        Assert.Equal(SessionMeta.BudgetSteerId(Track, Run), id);
        Assert.NotEqual(SessionMeta.MessageId(Track, Run), id, StringComparer.Ordinal);
    }

    [Fact]
    public void The_steer_text_names_the_report_path_and_the_handoff()
    {
        string text = V2FinalTurn.SteerText(_runDir);

        Assert.StartsWith("The dollar budget of this run is spent. Every tool call is now refused, except writing " + Path.Combine(_runDir, "report.md") + ". ", text, StringComparison.Ordinal);
        Assert.EndsWith(Meter.HandoffInstruction, text, StringComparison.Ordinal);
    }

    // ---- fail closed ----

    // A failed PATCH does not skip the other (review P3-08 m1): both are attempted, metadata then permissions.
    [Theory]
    [InlineData("metadata", "the metadata PATCH (blocked: budget)", "metadata permissions", 0)]
    [InlineData("permissions", "the permissions PATCH (deny all but the report write)", "metadata permissions", 0)]
    [InlineData("steer", "the steer asking for the report", "metadata permissions steer", 1)]
    public async Task A_failed_step_asks_the_stop_at_once_names_the_step_and_sends_nothing_moreAsync(string failing, string step, string sent, int steers)
    {
        _api.Before = kind =>
        {
            if (!string.Equals(kind, failing, StringComparison.Ordinal))
            {
                return;
            }

            throw new LaunchException("HTTP 500\nsecond line");
        };
        V2FinalTurn turn = Turn();

        turn.Reached();
        await UntilAsync(() => Stops().Length > 0, "the stop");
        await turn.CloseAsync();

        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Equal(sent.Split(' '), _api.Kinds);
        Assert.Equal(steers, turn.Steers);
        string failure = turn.Failure!;
        Assert.Equal($"the budget cap's final turn: {step} failed, so the session was stopped at once (W2, fail closed): HTTP 500\\nsecond line", failure);
        Assert.Contains(failure, Logged(), StringComparer.Ordinal);
        Assert.DoesNotContain(Logged(), l => l.Contains("one steer sent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_call_that_throws_any_exception_fails_closed_tooAsync()
    {
        _api.Before = _ => throw new HttpRequestException("connection reset");
        V2FinalTurn turn = Turn();

        turn.Reached();
        await UntilAsync(() => Stops().Length > 0, "the stop");
        await turn.CloseAsync();

        // Both PATCHes attempted (m1), each failure noted and each asking the stop; the joined note leads with the first.
        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal([WorkerStop.Meter, WorkerStop.Meter], Stops());
        Assert.Equal(0, turn.Steers);
        Assert.Equal(
            "the budget cap's final turn: the metadata PATCH (blocked: budget) failed, so the session was stopped at once (W2, fail closed): connection reset; "
            + "the budget cap's final turn: the permissions PATCH (deny all but the report write) failed, so the session was stopped at once (W2, fail closed): connection reset",
            turn.Failure);
    }

    // ---- the session's end and the close ----

    [Fact]
    public async Task No_steer_is_sent_once_the_session_endedAsync()
    {
        Volatile.Write(ref _ended, value: true);
        V2FinalTurn turn = Turn();

        turn.Reached();
        await UntilAsync(() => Logged().Length > 0, "the log line");
        await turn.CloseAsync();

        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(0, turn.Steers);
        Assert.Empty(Stops());
        Assert.Null(turn.Failure);
        Assert.Equal(["the budget cap's final turn: the session ended before the steer; none was sent"], Logged());
    }

    [Fact]
    public async Task The_session_ending_during_the_lock_stops_the_steerAsync()
    {
        _api.Before = kind =>
        {
            if (kind is not "permissions")
            {
                return;
            }

            Volatile.Write(ref _ended, value: true);
        };
        V2FinalTurn turn = Turn();

        turn.Reached();
        await UntilAsync(() => Logged().Length > 0, "the log line");
        await turn.CloseAsync();

        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(0, turn.Steers);
    }

    [Fact]
    public async Task Closed_before_the_cap_nothing_is_ever_sentAsync()
    {
        V2FinalTurn turn = Turn();

        Task closed = turn.CloseAsync();
        Assert.True(closed.IsCompletedSuccessfully);
        await closed;
        turn.Reached();
        turn.Reached();
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Empty(_api.Calls);
        Assert.Equal(0, turn.Steers);
        Assert.Empty(Stops());
        Assert.True(turn.CloseAsync().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_close_while_the_lock_is_in_flight_waits_for_it_and_no_steer_followsAsync()
    {
        using SemaphoreSlim entered = new(0);
        using SemaphoreSlim release = new(0);
        _api.Hold = async kind =>
        {
            if (kind is not "metadata")
            {
                return;
            }

            _ = entered.Release();
            await release.WaitAsync(TestContext.Current.CancellationToken);
        };
        V2FinalTurn turn = Turn();
        turn.Reached();
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "the PATCH never started");

        Task closing = turn.CloseAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.False(closing.IsCompleted, "the close did not wait for the PATCH in flight");
        _ = release.Release();
        await closing.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        // The lock under way ends as a unit (its second PATCH included) before the close returns; no steer is sent.
        string[] atClose = _api.Kinds;
        int finished = _api.Finished;
        Assert.Equal(["metadata", "permissions"], atClose);
        Assert.Equal(atClose.Length, finished);
        Assert.Equal(0, turn.Steers);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.Equal(atClose, _api.Kinds);
    }

    [Fact]
    public async Task A_close_during_the_lock_is_logged_as_such_not_as_an_end_before_the_steerAsync()
    {
        // #248 (1): the run's end (CloseAsync) arrives while the metadata PATCH is held.
        using SemaphoreSlim entered = new(0);
        using SemaphoreSlim release = new(0);
        _api.Hold = async kind =>
        {
            if (kind is not "metadata")
            {
                return;
            }

            _ = entered.Release();
            await release.WaitAsync(TestContext.Current.CancellationToken);
        };
        V2FinalTurn turn = Turn();
        turn.Reached();
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "the PATCH never started");

        Task closing = turn.CloseAsync();
        _ = release.Release();
        await closing.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(0, turn.Steers);
        Assert.Equal(["the budget cap's final turn: the session ended during the lock; the lock was completed, no steer was sent"], Logged());
    }

    [Fact]
    public async Task A_close_during_the_lock_with_a_failed_lock_step_is_logged_as_suchAsync()
    {
        // #248 (minor 7b): the run's end arrives while the metadata PATCH is held, then the permissions PATCH fails.
        using SemaphoreSlim entered = new(0);
        using SemaphoreSlim release = new(0);
        _api.Before = kind =>
        {
            if (kind is not "permissions")
            {
                return;
            }

            throw new LaunchException("HTTP 500");
        };
        _api.Hold = async kind =>
        {
            if (kind is not "metadata")
            {
                return;
            }

            _ = entered.Release();
            await release.WaitAsync(TestContext.Current.CancellationToken);
        };
        V2FinalTurn turn = Turn();
        turn.Reached();
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "the PATCH never started");

        Task closing = turn.CloseAsync();
        _ = release.Release();
        await closing.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(0, turn.Steers);
        string failure = turn.Failure!;
        Assert.StartsWith("the budget cap's final turn: the permissions PATCH (deny all but the report write) failed", failure, StringComparison.Ordinal);
        Assert.Contains(failure, Logged(), StringComparer.Ordinal);
        _ = Assert.Single(Logged(), l => l.Equals("the budget cap's final turn: the session ended during the lock; a lock step failed, no steer was sent", StringComparison.Ordinal));
        Assert.DoesNotContain(Logged(), l => l.Contains("the lock was completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_lock_is_noted_active_once_after_the_metadata_PATCH_and_before_the_permissions_PATCH_is_sentAsync()
    {
        // #251: refusals after the lock count from the permissions PATCH on.
        List<string> order = [];
        _api.Before = kind =>
        {
            lock (order)
            {
                order.Add(kind);
            }
        };
        V2FinalTurn turn = Turn();
        turn.LockActive = () =>
        {
            lock (order)
            {
                order.Add("lock-active");
            }
        };

        turn.Reached();
        await UntilAsync(() => turn.Steers is 1, "the steer");
        await turn.CloseAsync();

        lock (order)
        {
            Assert.Equal(["metadata", "lock-active", "permissions", "steer"], order);
        }
    }

    [Fact]
    public async Task A_lock_active_callback_that_throws_is_logged_and_the_lock_and_steer_go_onAsync()
    {
        V2FinalTurn turn = Turn();
        turn.LockActive = () => throw new InvalidOperationException("boom");

        turn.Reached();
        await UntilAsync(() => turn.Steers is 1, "the steer");
        await turn.CloseAsync();

        Assert.Equal(["metadata", "permissions", "steer"], _api.Kinds);
        Assert.Null(turn.Failure);
        Assert.Empty(Stops());
        Assert.Contains("the budget cap's final turn: the lock could not be noted for the refusals: boom", Logged(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_close_while_the_steer_is_in_flight_waits_for_itAsync()
    {
        using SemaphoreSlim entered = new(0);
        using SemaphoreSlim release = new(0);
        _api.Hold = async kind =>
        {
            if (kind is not "steer")
            {
                return;
            }

            _ = entered.Release();
            await release.WaitAsync(TestContext.Current.CancellationToken);
        };
        V2FinalTurn turn = Turn();
        turn.Reached();
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "the steer never started");

        Task closing = turn.CloseAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.False(closing.IsCompleted, "the close did not wait for the steer in flight");
        _ = release.Release();
        await closing.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(3, _api.Finished);
        Assert.Equal(1, turn.Steers);
    }

    // ---- LockRules ----

    /// <summary>
    /// The effect of the last rule matching <paramref name="action"/> on <paramref name="resource"/> (last-wins, as
    /// opencode matches; '*' any text), or null when none matches.
    /// </summary>
    private static string? Effect(JsonArray rules, string action, string resource)
    {
        string? effect = null;
        foreach (JsonNode? rule in rules)
        {
            if (Glob(rule!["action"]!.GetValue<string>(), action) && Glob(rule["resource"]!.GetValue<string>(), resource))
            {
                effect = rule["effect"]!.GetValue<string>();
            }
        }

        return effect;
    }

    private static bool Glob(string pattern, string text)
    {
        string regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, regex, System.Text.RegularExpressions.RegexOptions.Singleline, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void LockRules_are_the_floor_then_deny_all_then_only_the_report_write_and_the_run_dirs_external_directory()
    {
        JsonArray floor = Floor();
        string floorText = floor.ToJsonString();
        string report = Path.Combine(_runDir, "report.md");

        JsonArray rules = V2FinalTurn.LockRules(floor, _runDir);

        Assert.Equal(floorText, floor.ToJsonString());
        Assert.True(JsonNode.DeepEquals(floor, new JsonArray([.. rules.Take(floor.Count).Select(r => r!.DeepClone())])), rules.ToJsonString());
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "deny" }, rules[floor.Count]), rules.ToJsonString());
        string[] after = [.. rules.Skip(floor.Count + 1).Select(r => r!["action"]!.GetValue<string>() + " " + r["resource"]!.GetValue<string>() + " " + r["effect"]!.GetValue<string>())];
        Assert.Equal(
            ["edit " + report + " allow", "write " + report + " allow", "external_directory " + _runDir + " allow", "external_directory " + _runDir + "/* allow", "external_directory " + report + " allow"],
            after);
    }

    [Theory]
    [InlineData("shell", "ls")]
    [InlineData("shell", "*")]
    [InlineData("read", "a.cs")]
    [InlineData("edit", "a.cs")]
    [InlineData("write", "/work/x.md")]
    [InlineData("external_directory", "/tmp/x")]
    [InlineData("webfetch", "https://example.com")]
    [InlineData("task", "x")]
    public void Last_wins_nothing_the_floor_allowed_survives_the_lock(string action, string resource)
    {
        JsonArray rules = V2FinalTurn.LockRules(Floor(), _runDir);

        Assert.NotEqual("deny", Effect(Floor(), action, resource), StringComparer.Ordinal);
        Assert.Equal("deny", Effect(rules, action, resource));
    }

    [Fact]
    public void Under_the_lock_only_the_report_write_and_the_run_dirs_external_directory_are_allowed()
    {
        JsonArray rules = V2FinalTurn.LockRules(Floor(), _runDir);
        string report = Path.Combine(_runDir, "report.md");

        Assert.Equal("allow", Effect(rules, "edit", report));
        Assert.Equal("allow", Effect(rules, "write", report));
        Assert.Equal("allow", Effect(rules, "external_directory", _runDir));
        Assert.Equal("allow", Effect(rules, "external_directory", _runDir + "/report.md"));
        Assert.Equal("deny", Effect(rules, "read", report));
        Assert.Equal("deny", Effect(rules, "edit", Path.Combine(_runDir, "summary.json")));
        Assert.Equal("deny", Effect(rules, "write", Path.Combine(_runDir, "report.md.bak")));
        Assert.Equal("deny", Effect(rules, "external_directory", Path.GetDirectoryName(_runDir)!));
        Assert.Equal("deny", Effect(rules, "shell", report));
    }

    [Fact]
    public void Without_a_floor_the_lock_starts_with_deny_all()
    {
        JsonArray rules = V2FinalTurn.LockRules(floor: null, _runDir);

        Assert.True(JsonNode.DeepEquals(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "deny" }, rules[0]));
        Assert.Equal(6, rules.Count);
    }

    [Fact]
    public void A_run_dir_reached_through_a_link_is_allowed_as_written_and_as_its_real_path()
    {
        string links = Directory.CreateTempSubdirectory("lw-final-link").FullName;
        try
        {
            string link = Path.Combine(links, "run");
            _ = Directory.CreateSymbolicLink(link, _runDir);

            JsonArray rules = V2FinalTurn.LockRules(floor: null, link + "/");

            Assert.Equal(11, rules.Count);
            foreach (string root in (string[])[link, _runDir])
            {
                Assert.Equal("allow", Effect(rules, "write", Path.Combine(root, "report.md")));
                Assert.Equal("allow", Effect(rules, "external_directory", root));
            }
        }
        finally
        {
            RunAsyncGolden.DeleteTempDir(links);
        }
    }

    // ---- the follower: one steer, never two ----

    private const string BookJson = """{ "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }""";

    [Fact]
    public async Task The_follower_starts_the_final_turn_at_the_cap_once_and_counts_root_steps_after_itAsync()
    {
        TimerClock clock = new();
        Meter capped = new(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _runDir, budget: 50m, wrapUp: false, string.Empty);
        FakeSessionApi events = new FakeSessionApi(clock).Hangs(Connected(), Started(),
            StepEnded(Root, "a1", 100),                                     // the cap
            StepEnded(Root, "a2", 100), StepEnded(Root, "a3", 100),
            StepEnded(Root, "a4", 100),                                     // the third root step after the cap: the stop
            StepEnded(Root, "a5", 100), StepEnded(Root, "a6", 100), StepEnded(Root, "a7", 100), Succeeded());
        SessionFollower follower = new(events, Root, capped, new Outcome(), live: null, Model, s => Stop(s), l => Log(l), clock);
        V2FinalTurn turn = new(_api, Root, Meta, Floor(), _runDir, () => false, s => Stop(s), l => Log(l));
        follower.FinalTurn = turn;

        await clock.RunAsync(async () => await follower.RunAsync(TestContext.Current.CancellationToken));
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        await turn.CloseAsync();

        Assert.True(capped.CapReached);
        Assert.Equal(700m, capped.Spent);
        Assert.Equal(1, turn.Steers);
        Assert.Equal(["metadata", "permissions", "steer"], _api.Kinds);
        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.False(follower.MeteringFailed);
    }

    [Fact]
    public async Task Without_a_final_turn_the_follower_asks_the_stop_at_the_cap_as_beforeAsync()
    {
        TimerClock clock = new();
        Meter capped = new(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _runDir, budget: 50m, wrapUp: false, string.Empty);
        FakeSessionApi events = new FakeSessionApi(clock).Hangs(Connected(), Started(), StepEnded(Root, "a1", 100), Succeeded());
        SessionFollower follower = new(events, Root, capped, new Outcome(), live: null, Model, s => Stop(s), l => Log(l), clock);

        await clock.RunAsync(async () => await follower.RunAsync(TestContext.Current.CancellationToken));

        Assert.Null(follower.FinalTurn);
        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Empty(_api.Calls);
    }

    // ---- Opencode2Api on the wire ----

    private static Opencode2Api Api(FakeV2Server server) =>
        new(V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw-final", "lean-worker-opencode2.service", "2.4.2", server));

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "")]
    [InlineData(HttpStatusCode.OK, "{\"data\":{}}")]
    public async Task A_PATCH_answering_204_or_200_is_acceptedAsync(HttpStatusCode status, string body)
    {
        using FakeV2Server server = new();
        server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(status is HttpStatusCode.NoContent ? new HttpResponseMessage(status) : FakeV2Server.Answer(status, body));
        using Opencode2Api api = Api(server);
        JsonObject patch = new() { ["metadata"] = SessionMeta.ForWorker(Track, Run, 1, _runDir).WithBudgetBlock().ToJson() };

        await api.PatchSessionAsync("ses_x", patch, TestContext.Current.CancellationToken);

        FakeV2Server.Seen seen = Assert.Single(server.Requests);
        Assert.Equal("PATCH", seen.Method);
        Assert.Equal("/api/session/ses_x", seen.PathAndQuery);
        Assert.True(JsonNode.DeepEquals(patch, JsonNode.Parse(seen.Body!)), seen.Body);
        Assert.False(seen.DirectoryHeader);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task A_PATCH_answering_anything_else_throwsAsync(HttpStatusCode status)
    {
        using FakeV2Server server = new();
        server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(status, "{}"));
        using Opencode2Api api = Api(server);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await api.PatchSessionAsync("ses_x", new JsonObject { ["permissions"] = new JsonArray() }, TestContext.Current.CancellationToken));

        Assert.Equal((int)status, ex.HttpStatus);
        Assert.Contains("PATCH /api/session/ses_x", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_steer_is_a_POST_to_synthetic_with_its_id_text_and_steer_delivery_and_needs_a_200Async()
    {
        using FakeV2Server server = new();
        server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(FakeV2Server.Answer(HttpStatusCode.OK, "{\"data\":{}}"));
        using Opencode2Api api = Api(server);

        await api.SteerAsync("ses_x", "msg_lwabc", "write the report", TestContext.Current.CancellationToken);

        FakeV2Server.Seen seen = Assert.Single(server.Requests);
        Assert.Equal("POST", seen.Method);
        Assert.Equal("/api/session/ses_x/synthetic", seen.PathAndQuery);
        JsonObject body = JsonNode.Parse(seen.Body!)!.AsObject();
        Assert.Equal(["id", "text", "delivery"], body.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal("msg_lwabc", body["id"]!.GetValue<string>());
        Assert.Equal("write the report", body["text"]!.GetValue<string>());
        Assert.Equal("steer", body["delivery"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_steer_answering_204_is_not_acceptedAsync()
    {
        using FakeV2Server server = new();
        server.Before = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.NoContent));
        using Opencode2Api api = Api(server);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await api.SteerAsync("ses_x", "msg_lwabc", "t", TestContext.Current.CancellationToken));

        Assert.Equal(204, ex.HttpStatus);
    }
}
