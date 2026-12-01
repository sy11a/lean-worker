using System.Text.Json.Nodes;
using Xunit;
using static LeanWorker.Tests.V2Events;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec L1, S6; plan G16): the follower's tool ends (<c>session.tool.success</c>, <c>session.tool.failed</c>) on a
/// fake <see cref="ISessionApi"/>: a failure the permission layer rejected counts a denial on any followed session, any
/// other end does not; a tool end of the root closes the root's open tool call (so the call cut by a restart names no
/// tool), a child's tool end leaves the root's open call as it is. (Its own class: SessionFollowerTests is large.)
/// </summary>
public sealed class SessionFollowerToolTests : IDisposable
{
    private const string BookJson = """{ "rates": {"USD": 1}, "models": { "anthropic/m": { "input": 1000000, "output": 0 } } }""";
    private const string Child = "ses_child";

    private readonly TimerClock _clock = new();
    private readonly FakeSessionApi _api;
    private readonly string _dir = Directory.CreateTempSubdirectory("lw-follower-tool").FullName;
    private readonly Outcome _outcome = new();
    private readonly List<WorkerStop> _stops = [];
    private readonly SessionFollower _follower;

    public SessionFollowerToolTests()
    {
        _api = new FakeSessionApi(_clock);
        Meter meter = new(PriceBook.FromJson(JsonNode.Parse(BookJson)!.AsObject()), "anthropic", _dir, budget: 1_000_000_000_000m, wrapUpAt: null, string.Empty);
        _follower = new SessionFollower(_api, Root, meter, _outcome, live: null, Model, r =>
        {
            lock (_stops)
            {
                _stops.Add(r);
            }
        }, _ => { }, _clock);
    }

    public void Dispose() => RunAsyncGolden.DeleteTempDir(_dir);

    private async Task<SessionEnd?> FollowAsync()
    {
        await _clock.RunAsync(async () => await _follower.RunAsync(TestContext.Current.CancellationToken), limit: null);
        return _follower.End;
    }

    private static readonly Func<ServerIdentity> _first = () => FakeSessionApi.First;

    private static readonly Func<ServerIdentity> _other = () => new ServerIdentity(101, 7000);

    [Fact]
    public async Task Only_a_tool_failure_rejected_by_the_permission_layer_counts_a_denial_on_the_root_or_a_childAsync()
    {
        _ = _api.Hangs(Connected(), Started(), Created(Child, Root),
            ToolStarted(Root, "c1", "bash"), ToolFailed(Root, "c1", "permission.rejected"),
            ToolStarted(Root, "c2", "read"), ToolFailed(Root, "c2", "tool.execution"),
            ToolStarted(Root, "c3", "edit"), ToolSucceeded(Root, "c3"),
            ToolSucceeded(Root, "never-started"),
            ToolStarted(Child, "k1", "bash"), ToolFailed(Child, "k1", "permission.rejected"),
            ToolFailed("ses_other", "o1", "permission.rejected"),
            Succeeded());

        SessionEnd? end = await FollowAsync();

        Assert.Equal("succeeded", end?.Outcome);
        Assert.Equal(2, _outcome.Denials);
        Assert.False(_follower.MeteringFailed);
        Assert.Empty(_stops);
    }

    [Fact]
    public async Task A_tool_end_without_its_call_id_is_a_metering_failureAsync()
    {
        JsonObject failed = ToolFailed(Root, "c1", "permission.rejected");
        _ = failed["data"]!.AsObject().Remove("id");
        _ = _api.Hangs(Connected(), Started(), ToolStarted(Root, "c1", "bash"), failed, Succeeded());

        _ = await FollowAsync();

        Assert.True(_follower.MeteringFailed);
        Assert.Contains(_follower.Notes, n => n.Contains("session.tool.failed", StringComparison.Ordinal) && n.Contains("no valid id", StringComparison.Ordinal));
        Assert.Equal(0, _outcome.Denials);
        Assert.Contains(WorkerStop.MeteringFailure, _stops);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_root_tool_end_closes_the_open_call_so_the_cut_call_after_a_restart_names_no_toolAsync(bool failed)
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), StepStarted(Root, "a1"), ToolStarted(Root, "c1", "bash"),
            failed ? ToolFailed(Root, "c1", "tool.execution") : ToolSucceeded(Root, "c1"));
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Active = _ => true;

        _ = await FollowAsync();

        string resumed = Assert.IsType<string>(_follower.ResumedAfterRestart);
        Assert.Contains("model call a1", resumed, StringComparison.Ordinal);
        Assert.DoesNotContain("tool call", resumed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_child_tool_end_leaves_the_root_open_call_named_in_the_cut_callAsync()
    {
        _ = _api.Identities(_first, _other);
        _ = _api.Drops(then: null, Connected(), Started(), Created(Child, Root), StepStarted(Root, "a1"), ToolStarted(Root, "c1", "bash"),
            ToolStarted(Child, "k1", "read"), ToolSucceeded(Child, "k1"));
        _ = _api.Hangs(Connected(), Succeeded());
        _api.Active = _ => true;

        _ = await FollowAsync();

        string resumed = Assert.IsType<string>(_follower.ResumedAfterRestart);
        Assert.EndsWith("model call a1 (m), tool call bash c1", resumed, StringComparison.Ordinal);
    }
}
