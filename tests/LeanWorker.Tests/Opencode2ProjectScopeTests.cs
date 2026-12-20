using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The project scoping across instances (the 2026-12-20 review's MAJOR): the learned project map belongs to one
/// <see cref="Opencode2Api"/>, so a fresh instance goes without <c>x-opencode-project</c> until it is seeded — the
/// worker run's create+confirm live on one instance (Opencode2Runtime) and the follower, the stop and the final turn
/// open their own (V2Client), which the confirmed session's <see cref="SessionInfo.ProjectId"/> seeds. The pin: a
/// state read on a fresh instance is scoped once the session was learned (the seeded-follower shape); without the
/// seed it goes without the header (the pre-scoping shape — what the fleet 2.4.2 answers with a scaffold row).
/// </summary>
public sealed class Opencode2ProjectScopeTests : IDisposable
{
    private const string Password = "pw-project-scope-secret-1a";
    private const string Unit = "lean-worker-opencode2.service";
    private const string WorkDir = "/work/repo";

    /// <summary>
    /// The project the fake answers every session with (<see cref="FakeV2Server.Session"/>'s projectID).
    /// </summary>
    private const string Project = "global";

    private static readonly SessionMeta _meta = SessionMeta.ForWorker("repo/name", "20261130-120000-job", 1, "/work/repo/.lean-worker/runs/20261130-120000-job");

    private readonly FakeV2Server _server = new();

    public void Dispose() => _server.Dispose();

    private Opencode2Api Api() => new(V2Connection.ForTest(new Uri(FakeV2Server.Url), Password, Unit, "2.4.2", _server));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Id => _meta.SessionId();

    [Fact]
    public async Task A_state_read_on_a_fresh_instance_is_scoped_once_the_session_was_learnedAsync()
    {
        // The run's create shape: create and confirm on one instance, whose answers teach its map.
        using Opencode2Api creating = Api();
        SessionInfo created = await creating.CreateSessionAsync(Id, _meta, WorkDir, Token);
        SessionInfo confirmed = await creating.ConfirmAsync(created, Id, _meta, WorkDir, Token);
        Assert.Equal(Project, confirmed.ProjectId);

        // The seeded-follower shape of fix 1: a fresh instance seeded from the confirmed session reads scoped.
        using Opencode2Api seeded = Api();
        seeded.Seed(confirmed.Id, confirmed.ProjectId);
        _ = await seeded.SessionStateAsync(Id, Token);
        FakeV2Server.Seen state = _server.Requests[^1];
        Assert.Equal("GET /api/session/" + Id, state.Method + " " + state.PathAndQuery);
        Assert.Equal(Project, state.Project);

        // The control: a fresh instance of no learned session goes without the header (the pre-scoping shape).
        using Opencode2Api fresh = Api();
        _ = await fresh.SessionStateAsync(Id, Token);
        FakeV2Server.Seen unseeded = _server.Requests[^1];
        Assert.Equal("GET /api/session/" + Id, unseeded.Method + " " + unseeded.PathAndQuery);
        Assert.Null(unseeded.Project);
    }
}
