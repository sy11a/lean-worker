using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review P3-08 on <see cref="V2FinalTurn"/> (spec W2), with <see cref="V2FinalTurnTests.FakeControl"/> as the session:
/// m1, the budget <c>wrapup.json</c> is written on the caller's thread before the first PATCH, every lock step is
/// attempted whatever another did, each failure asks the stop and is named (the first leading), and the steer goes out
/// only when every step held; m2, the turn's deadline asks the stop once, and nothing once the run was closed; m9, a run
/// dir with a glob character (as written or as its real path) is refused by <see cref="V2FinalTurn.LockRules"/>, so the
/// permissions PATCH fails closed.
/// </summary>
public sealed class V2FinalTurnFailClosedTests : IDisposable
{
    private const string Track = "repo/name";
    private const string Run = "20261202-120000-job";
    private const string SessionId = "ses_lwfinal";
    private const string BookJson = """{ "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }""";

    private readonly string _runDir = ResolvedPath.Of(Directory.CreateTempSubdirectory("lw-final-closed").FullName);
    private readonly V2FinalTurnTests.FakeControl _api = new();
    private readonly List<WorkerStop> _stops = [];
    private readonly List<string> _log = [];

    // Every event of a test in the order it happened: "marker", each call's kind as it starts, "stop" per stop asked.
    private readonly List<string> _order = [];

    public void Dispose() => RunAsyncGolden.DeleteTempDir(_runDir);

    private V2FinalTurn Turn(Action? writeMarker = null, TimeSpan? deadline = null, string? runDir = null)
    {
        string dir = runDir ?? _runDir;
        return new(_api, SessionId, SessionMeta.ForWorker(Track, Run, 1, dir), floor: null, dir, () => false, s => Stop(s), l => Log(l), writeMarker, deadline);
    }

    private void Happened(string what)
    {
        lock (_order)
        {
            _order.Add(what);
        }
    }

    private string[] Order()
    {
        lock (_order)
        {
            return [.. _order];
        }
    }

    private void Stop(WorkerStop stop)
    {
        lock (_stops)
        {
            _stops.Add(stop);
        }

        Happened("stop");
    }

    private WorkerStop[] Stops()
    {
        lock (_stops)
        {
            return [.. _stops];
        }
    }

    private void Log(string line)
    {
        lock (_log)
        {
            _log.Add(line);
        }
    }

    private string[] Logged()
    {
        lock (_log)
        {
            return [.. _log];
        }
    }

    private static void FailIf(bool fail, string message)
    {
        if (!fail)
        {
            return;
        }

        throw new IOException(message);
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

    // ---- m1: the marker first, every lock step attempted, the steer only when all held ----

    [Fact]
    public async Task The_wrapup_marker_is_written_on_the_callers_thread_before_the_first_PATCHAsync()
    {
        Meter meter = new(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _runDir, budget: 50m, wrapUp: false, string.Empty);
        string marker = Path.Combine(_runDir, "wrapup.json");
        bool markerAtFirstPatch = false;
        _api.Before = kind =>
        {
            Happened(kind);
            markerAtFirstPatch |= kind is "metadata" && File.Exists(marker);
        };
        using SemaphoreSlim release = new(0);
        _api.Hold = async kind =>
        {
            if (kind is not "metadata")
            {
                return;
            }

            await release.WaitAsync(TestContext.Current.CancellationToken);
        };
        V2FinalTurn turn = Turn(writeMarker: () =>
        {
            meter.WriteBudgetMarkerFile();
            Happened("marker");
        });

        turn.Reached();

        // Reached returned: the marker is already on disk, whatever the PATCHes do (the first one is held).
        Assert.True(File.Exists(marker), "wrapup.json not written when Reached returned");
        JsonObject written = JsonNode.Parse(await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken))!.AsObject();
        Assert.Equal(Meter.BudgetReason, written["reason"]!.GetValue<string>());
        _ = release.Release();
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        await turn.CloseAsync();

        Assert.True(markerAtFirstPatch);
        Assert.Equal(["marker", "metadata", "permissions", "steer"], Order());
        Assert.Equal(1, turn.Steers);
        Assert.Null(turn.Failure);
        Assert.Empty(Stops());
    }

    [Fact]
    public async Task A_marker_write_that_throws_fails_closed_names_it_still_locks_and_sends_no_steerAsync()
    {
        _api.Before = kind => Happened(kind);
        V2FinalTurn turn = Turn(writeMarker: () => throw new IOException("disk full"));

        turn.Reached();
        Assert.Equal([WorkerStop.Meter], Stops()); // asked at once, on the caller's thread
        await UntilAsync(() => _api.Finished is 2, "the two PATCHes");
        await turn.CloseAsync();

        Assert.Equal(["stop", "metadata", "permissions"], Order());
        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(0, turn.Steers);
        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Equal("the budget cap's final turn: the wrapup.json write (budget) failed, so the session was stopped at once (W2, fail closed): disk full", turn.Failure);
        Assert.Contains(turn.Failure, Logged(), StringComparer.Ordinal);
        Assert.DoesNotContain(Logged(), l => l.Contains("one steer sent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_metadata_PATCH_asks_the_stop_and_still_attempts_the_permissions_PATCHAsync()
    {
        _api.Before = kind =>
        {
            Happened(kind);
            FailIf(kind is "metadata", "HTTP 500");
        };
        V2FinalTurn turn = Turn(writeMarker: () => Happened("marker"));

        turn.Reached();
        await UntilAsync(() => _api.Finished is 2, "the two PATCHes");
        await turn.CloseAsync();

        Assert.Equal(["marker", "metadata", "stop", "permissions"], Order());
        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(["permissions"], _api.Returned);
        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Equal(0, turn.Steers);
        Assert.Equal("the budget cap's final turn: the metadata PATCH (blocked: budget) failed, so the session was stopped at once (W2, fail closed): HTTP 500", turn.Failure);
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("metadata")]
    [InlineData("permissions")]
    [InlineData("marker metadata")]
    [InlineData("metadata permissions")]
    [InlineData("marker metadata permissions")]
    public async Task No_steer_is_sent_unless_every_lock_step_heldAsync(string failing)
    {
        string[] fails = failing.Split(' ');
        _api.Before = kind => FailIf(fails.Contains(kind, StringComparer.Ordinal), "refused " + kind);
        V2FinalTurn turn = Turn(writeMarker: () => FailIf(fails.Contains("marker", StringComparer.Ordinal), "refused marker"));

        turn.Reached();
        await UntilAsync(() => _api.Finished is 2, "the two PATCHes");
        await turn.CloseAsync();

        Assert.Equal(["metadata", "permissions"], _api.Kinds);
        Assert.Equal(0, turn.Steers);
        Assert.Equal(fails.Length, Stops().Length);
        Assert.All(Stops(), s => Assert.Equal(WorkerStop.Meter, s));

        // One note per failed step, in the steps' order, the first leading the joined text.
        string[] notes = turn.Failure!.Split("; ");
        Assert.Equal(fails.Length, notes.Length);
        for (int i = 0; i < fails.Length; i++)
        {
            Assert.EndsWith(": refused " + fails[i], notes[i], StringComparison.Ordinal);
        }
    }

    // ---- m2: the time bound (real time: the deadline runs on TimeProvider.System; each negative check waits well
    //      past the deadline under test, so a late timer can only make it pass, never fail) ----

    [Fact]
    public void The_deadline_is_three_minutes() => Assert.Equal(TimeSpan.FromMinutes(3), V2FinalTurn.Deadline);

    [Fact]
    public async Task A_turn_past_its_deadline_asks_the_stop_exactly_onceAsync()
    {
        V2FinalTurn turn = Turn(deadline: TimeSpan.FromMilliseconds(200));

        turn.Reached();
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        await UntilAsync(() => Stops().Length > 0, "the deadline's stop");
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, TestContext.Current.CancellationToken);
        turn.Reached();
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, TestContext.Current.CancellationToken);
        await turn.CloseAsync();

        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Equal(1, turn.Steers);
        Assert.Null(turn.Failure);
        Assert.Contains("the budget cap's final turn: not ended 0.2 s after the cap; stopping the session", Logged(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_turn_closed_before_its_deadline_asks_nothing_when_it_passesAsync()
    {
        V2FinalTurn turn = Turn(deadline: TimeSpan.FromMilliseconds(300));

        turn.Reached();
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        await turn.CloseAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1300), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Empty(Stops());
        Assert.DoesNotContain(Logged(), l => l.Contains("not ended", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_deadline_after_the_steps_stop_and_the_close_asks_nothing_moreAsync()
    {
        V2FinalTurn turn = Turn(deadline: TimeSpan.FromMilliseconds(300));

        turn.Reached();
        await UntilAsync(() => _api.Finished is 3, "the lock and the steer");
        for (int i = 0; i < V2FinalTurn.MaxSteps; i++)
        {
            turn.RootStepEnded();
        }

        Assert.Equal([WorkerStop.Meter], Stops());
        await turn.CloseAsync(); // the one stop runs once the turn ended
        await Task.Delay(TimeSpan.FromMilliseconds(1300), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.DoesNotContain(Logged(), l => l.Contains("not ended", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_the_cap_no_deadline_runsAsync()
    {
        _ = Turn(deadline: TimeSpan.FromMilliseconds(50));

        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Empty(Stops());
        Assert.Empty(_api.Calls);
    }

    // ---- m9: a glob character in the run dir fails closed ----

    [Theory]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a[b")]
    [InlineData("a]b")]
    [InlineData("[ab]")]
    public void LockRules_refuse_a_run_dir_with_a_glob_character_as_written(string name)
    {
        string dir = Path.Combine(_runDir, name);
        _ = Directory.CreateDirectory(dir);

        ArgumentException ex = Assert.Throws<ArgumentException>(() => V2FinalTurn.LockRules(floor: null, dir));
        Assert.Equal("runDir", ex.ParamName);
        Assert.Contains("glob character", ex.Message, StringComparison.Ordinal);

        // Not on disk at all: refused the same way.
        _ = Assert.Throws<ArgumentException>(() => V2FinalTurn.LockRules(floor: null, Path.Combine(_runDir, "missing", name)));
    }

    [Theory]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a[b")]
    [InlineData("a]b")]
    public void LockRules_refuse_a_run_dir_whose_real_path_has_a_glob_character(string name)
    {
        string real = Path.Combine(_runDir, name);
        _ = Directory.CreateDirectory(real);
        string link = Path.Combine(_runDir, "plain");
        _ = Directory.CreateSymbolicLink(link, real);

        Assert.DoesNotContain(link, c => c is '*' or '?' or '[' or ']');
        ArgumentException ex = Assert.Throws<ArgumentException>(() => V2FinalTurn.LockRules(floor: null, link));
        Assert.Contains(real, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LockRules_accept_a_run_dir_without_a_glob_character()
    {
        string dir = Path.Combine(_runDir, "a-b.c_d e");
        _ = Directory.CreateDirectory(dir);

        Assert.Equal(6, V2FinalTurn.LockRules(floor: null, dir).Count);
    }

    [Fact]
    public async Task A_run_dir_with_a_glob_character_fails_the_permissions_PATCH_closed_and_asks_the_stopAsync()
    {
        string dir = Path.Combine(_runDir, "run[1]");
        _ = Directory.CreateDirectory(dir);
        V2FinalTurn turn = Turn(runDir: dir);

        turn.Reached();
        await UntilAsync(() => Stops().Length > 0, "the stop");
        await turn.CloseAsync();

        // The rules are refused before the PATCH goes out: only the metadata PATCH reached the server, no steer.
        Assert.Equal(["metadata"], _api.Kinds);
        Assert.Equal([WorkerStop.Meter], Stops());
        Assert.Equal(0, turn.Steers);
        Assert.StartsWith("the budget cap's final turn: the permissions PATCH (deny all but the report write) failed, so the session was stopped at once (W2, fail closed): ", turn.Failure, StringComparison.Ordinal);
        Assert.Contains("glob character", turn.Failure, StringComparison.Ordinal);
    }
}
