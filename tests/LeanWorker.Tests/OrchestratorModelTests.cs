using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #490, the model pin of <c>LeanWorker opencode2 orchestrator</c> (<see cref="OrchestratorStartRig"/>):
/// <c>--model &lt;providerID&gt;/&lt;modelID&gt;</c> split on its first <c>/</c>, else the git root's profiles.json default
/// opencode profile's model; every unresolvable case is exit 2 before any server request and before the track lock. The
/// model goes into the create body and then to <c>POST /api/session/&lt;id&gt;/model</c> (204), the last step of the
/// start; a failing switch archives the new session and refuses.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class OrchestratorModelTests : IDisposable
{
    private readonly OrchestratorStartRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static JsonObject Model(string provider, string model) => new() { ["id"] = model, ["providerID"] = provider };

    /// <summary>
    /// The model of the create body and the one of the switch body are both <paramref name="provider"/>/<paramref name="model"/>,
    /// with no <c>variant</c> key, and the switch is the last request.
    /// </summary>
    private void AssertPinned(string provider, string model)
    {
        string id = _rig.CreatedId();
        JsonNode? created = JsonNode.Parse(Assert.Single(_rig.Server.Creates).Body!)!["model"];
        Assert.True(JsonNode.DeepEquals(Model(provider, model), created), created?.ToJsonString());
        FakeV2Server.Seen last = _rig.Server.Requests[^1];
        Assert.Equal("POST /api/session/" + id + "/model", last.Method + " " + last.PathAndQuery);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["model"] = Model(provider, model) }, JsonNode.Parse(last.Body!)), last.Body);
    }

    // ---- the split

    [Theory]
    [InlineData("openrouter/anthropic/claude-5", "openrouter", "anthropic/claude-5")]
    [InlineData("a/b/c", "a", "b/c")]
    [InlineData("a/b", "a", "b")]
    public async Task The_model_option_is_split_on_its_first_slash_and_pins_both_callsAsync(string option, string provider, string model)
    {
        string main = await _rig.NewRepoAsync();

        (int code, _, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main), "--model", option);

        Assert.True(code is 0, stderr);
        AssertPinned(provider, model);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("/model")]
    [InlineData("provider/")]
    [InlineData("/")]
    public async Task A_model_option_without_both_parts_is_exit_2_before_any_requestAsync(string option)
    {
        string main = await _rig.NewRepoAsync();

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main), "--model", option);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains($"--model needs a model as <providerID>/<modelID>, split on its first '/', both parts non-empty, but it is \"{option}\": pass --model <providerID>/<modelID>", stderr, StringComparison.Ordinal);
        Assert.Empty(_rig.Server.Requests);
    }

    [Theory]
    [InlineData("--model")]
    [InlineData("--model", "")]
    [InlineData("--model", "a/b", "--model", "c/d")]
    public async Task A_repeated_or_valueless_model_option_is_the_usage_refusalAsync(params string[] args)
    {
        string main = await _rig.NewRepoAsync();

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main), args);

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains(OrchestratorCommand.Usage, stderr, StringComparison.Ordinal);
        Assert.Contains("[--model <providerID>/<modelID>]", OrchestratorCommand.Usage, StringComparison.Ordinal);
        Assert.Empty(_rig.Server.Requests);
    }

    // ---- the default from profiles.json

    [Fact]
    public async Task Without_the_option_the_default_profiles_model_pins_both_callsAsync()
    {
        string main = await _rig.NewRepoAsync();
        V2Fixture.WriteProfiles(main, """{"defaultProfile":"two","profiles":{"one":{"runtime":"opencode","model":"x/y"},"two":{"runtime":"opencode","model":"openrouter/anthropic/claude-5"}}}""");

        (int code, _, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.True(code is 0, stderr);
        AssertPinned("openrouter", "anthropic/claude-5");
    }

    [Fact]
    public async Task The_model_option_needs_no_profiles_jsonAsync()
    {
        string main = await _rig.NewRepoAsync();
        File.Delete(Path.Combine(main, ".lean-worker", "profiles.json"));

        (int code, _, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main), "--model", "p/m");

        Assert.True(code is 0, stderr);
        AssertPinned("p", "m");
    }

    [Theory]
    [InlineData(null, "does not exist")]
    [InlineData("not json", "is not readable profiles.json")]
    [InlineData("[1]", "is not readable profiles.json")]
    [InlineData("null", "is not readable profiles.json")]
    [InlineData("{}", "names no defaultProfile")]
    [InlineData("""{"defaultProfile":"d"}""", "the default profile \"d\" is not found in")]
    [InlineData("""{"defaultProfile":"d","profiles":[]}""", "the default profile \"d\" is not found in")]
    [InlineData("""{"defaultProfile":"d","profiles":{"e":{"runtime":"opencode","model":"a/b"}}}""", "the default profile \"d\" is not found in")]
    [InlineData("""{"defaultProfile":"d","profiles":{"d":{"runtime":"opencode"}}}""", "names no model")]
    [InlineData("""{"defaultProfile":"d","profiles":{"d":{"runtime":"claude","model":"a/b"}}}""", "runs the claude runtime, whose model is not an opencode model")]
    [InlineData("""{"defaultProfile":"d","profiles":{"d":{"model":"a/b"}}}""", "runs the unknown runtime, whose model is not an opencode model")]
    [InlineData("""{"defaultProfile":"d","profiles":{"d":{"runtime":"opencode","model":"sonnet"}}}""", "both parts non-empty, but it is \"sonnet\"")]
    public async Task An_unresolvable_default_model_is_exit_2_before_any_request_and_before_the_track_lockAsync(string? profiles, string expected)
    {
        string main = await _rig.NewRepoAsync();
        if (profiles is null)
        {
            File.Delete(Path.Combine(main, ".lean-worker", "profiles.json"));
        }
        else
        {
            V2Fixture.WriteProfiles(main, profiles);
        }

        // The lock is held: a refusal that came after taking it would be the lock's, not the model's.
        await using FileStream held = await _rig.HoldAsync();
        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main) with { LockWait = TimeSpan.Zero });

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains(expected, stderr, StringComparison.Ordinal);
        Assert.Contains("pass --model <providerID>/<modelID>", stderr, StringComparison.Ordinal);
        Assert.Empty(_rig.Server.Requests);
    }

    // ---- the switch

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_failing_switch_names_the_endpoint_and_archives_the_new_sessionAsync(HttpStatusCode status)
    {
        string main = await _rig.NewRepoAsync();
        _rig.Server.SwitchStatus = status;
        _rig.Server.AnswersPatch = true;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        string id = _rig.CreatedId();
        Assert.Contains($"POST /api/session/{id}/model", stderr, StringComparison.Ordinal);
        Assert.Contains($"after the model switch, the new orchestrator session {id} is archived, and no orchestrator was started", stderr, StringComparison.Ordinal);
        Assert.Equal(["POST /api/session/" + id + "/model", "PATCH /api/session/" + id, "GET /api/session/" + id], _rig.Calls()[^3..], StringComparer.Ordinal);
        Assert.NotNull(_rig.Server.Find(id)!["time"]!["archived"]);
        await _rig.AssertLockFreeAsync();
    }

    [Fact]
    public async Task A_failing_switch_whose_archive_fails_says_archive_it_by_handAsync()
    {
        string main = await _rig.NewRepoAsync();
        _rig.Server.SwitchStatus = HttpStatusCode.NotFound;

        (int code, string stdout, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Contains($"after the model switch, the new orchestrator session {_rig.CreatedId()} could not be archived (", stderr, StringComparison.Ordinal);
        Assert.Contains("archive it by hand, and no orchestrator was started", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_204_is_expected_of_the_switch_only_not_of_the_createAsync()
    {
        string main = await _rig.NewRepoAsync();
        _rig.Server.Before = (request, _) => Task.FromResult(request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath is "/api/session"
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : null);

        (int code, string stdout, _) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.NotEqual(0, code);
        Assert.Empty(stdout);
        Assert.DoesNotContain(_rig.Calls(), c => c.EndsWith("/model", StringComparison.Ordinal));
    }

    // ---- the project context (the review's item 6 pin: c677480's session-scoped reads carry x-opencode-project)

    /// <summary>
    /// The project the fake answers every session with (<see cref="FakeV2Server.Session"/>'s projectID) — what the
    /// orchestrator start learns from the create and sends back on the session-scoped calls.
    /// </summary>
    private const string Project = "global";

    [Fact]
    public async Task The_create_following_get_and_the_switch_carry_x_opencode_projectAsync()
    {
        string main = await _rig.NewRepoAsync();

        (int code, _, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.True(code is 0, stderr);
        string id = _rig.CreatedId();
        FakeV2Server.Seen confirm = Assert.Single(_rig.Server.Requests, r => r.Method is "GET" && r.PathAndQuery == "/api/session/" + id);
        Assert.Equal(Project, confirm.Project);
        FakeV2Server.Seen switchCall = _rig.Server.Requests[^1];
        Assert.Equal("POST /api/session/" + id + "/model", switchCall.Method + " " + switchCall.PathAndQuery);
        Assert.Equal(Project, switchCall.Project);
    }

    // ---- the order

    [Fact]
    public async Task The_switch_comes_after_the_older_holder_check_as_the_last_requestAsync()
    {
        string main = await _rig.NewRepoAsync();

        (int code, _, string stderr) = await OrchestratorStartRig.RunAsync(_rig.Host(main));

        Assert.True(code is 0, stderr);
        Assert.Equal(OrchestratorStartRig.ListTrack, _rig.Calls()[^2]);
        AssertPinned("zai-coding-plan", "glm-5.3-flash");
    }
}
