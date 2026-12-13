using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z72 over a forge source (epic #326, slice 6): the review's minors door (<c>RoleLaunch.ResolveMinorsDoor</c>) reaches a
/// registered forge through <see cref="Backlog.For"/>; a missing gh, an unregistered or a gh-in-the-repository forge refuses closed at
/// launch, before the worker runs (the files provider's landed behaviour, now forge-side); a code run does not need the door.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GithubForgeMinorsDoorTests : IDisposable
{
    private readonly ReviewPolicyRig _rig = ReviewPolicyRig.CreateAsync().GetAwaiter().GetResult();

    private ForgeScene? _scene;

    public void Dispose()
    {
        _scene?.Dispose();
        _rig.Dispose();
    }

    private static string ForgeDoc() => ReviewPolicyRig.Doc(", " + ForgeScene.Section() + ", \"review\": {\"minors\": \"backlog\"}");

    private async Task<ForgeScene> RegisteredAsync()
    {
        _rig.Rig.WriteDoc(ForgeDoc());
        _scene = ForgeScene.Over(_rig.Rig);
        await _scene.RegisterAsync(("repo", ForgeScene.Target));
        return _scene;
    }

    private async Task AssertReviewRefusedBeforeTheWorkerAsync(string coder)
    {
        string marker = Path.Combine(_rig.Rig.Home, "worker-ran");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
        {
            _ = await _rig.LaunchAsync("x", o =>
            {
                o.Role = "review";
                o.ReviewOf = coder;
            }, shell: $"touch '{marker}'");
        });

        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.ExitCodeOf(ex));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_registered_forge_is_the_minors_door_and_each_minor_is_filed_through_gh_over_stdinAsync()
    {
        ForgeScene scene = await RegisteredAsync();
        scene.Answer("issue create", "https://github.com/octo/widgets/issues/41\n");
        string coder = await _rig.CoderAsync();

        (int code, string stdout) = await _rig.ReviewAsync(coder, ReviewPolicyRig.Findings("- MAJOR src/a.cs:1: broken", "- minor src/b.cs:7: a name", "- minor docs/c.md:2: typo $(touch x)"));

        Assert.Equal(0, code);
        Assert.StartsWith("major-open (majors 1, minors 2, filed 2 task(s)", ReviewPolicyRig.BlockLine(stdout), StringComparison.Ordinal);
        Assert.Equal(["issue create", "issue create"], scene.Keys);
        Assert.All(scene.Calls, argv => Assert.Equal(["issue", "create", "--repo", ForgeScene.Target, "--title", "[minor] task", "--body-file", "-"], argv));
        string[] bodies = scene.Stdins("issue create");
        Assert.Equal(2, bodies.Length);
        Assert.All(bodies, b => Assert.Contains("class: minor", b, StringComparison.Ordinal));
        Assert.Contains(bodies, b => b.StartsWith("src/b.cs:7 a name\n", StringComparison.Ordinal));
        Assert.Contains(bodies, b => b.Contains("docs/c.md:2: typo $(touch x)", StringComparison.Ordinal));
        Assert.DoesNotContain(bodies, b => b.Contains("broken", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_missing_gh_refuses_the_review_launch_closed_before_the_worker_runsAsync()
    {
        _rig.Rig.WriteDoc(ForgeDoc());
        _scene = ForgeScene.Over(_rig.Rig, withGh: false);
        await _scene.RegisterAsync(("repo", ForgeScene.Target));
        string coder = await _rig.CoderAsync();

        await AssertReviewRefusedBeforeTheWorkerAsync(coder);

        Assert.False(File.Exists(_scene.Log));
    }

    [Fact]
    public async Task An_unregistered_forge_refuses_the_review_launch_closed_before_the_worker_runs_at_the_config_readAsync()
    {
        _rig.Rig.WriteDoc(ReviewPolicyRig.Doc());
        _scene = ForgeScene.Over(_rig.Rig);
        string coder = await _rig.CoderAsync();
        _rig.Rig.WriteDoc(ReviewPolicyRig.Doc(", " + ForgeScene.Section() + ", \"review\": {\"minors\": \"backlog\"}"));

        await AssertReviewRefusedBeforeTheWorkerAsync(coder);

        Assert.False(File.Exists(_scene.Log));
    }

    [Fact]
    public async Task A_gh_inside_the_repository_does_not_open_the_minors_doorAsync()
    {
        _rig.Rig.WriteDoc(ForgeDoc());
        _scene = ForgeScene.WithGhInTheRepository(_rig.Rig);
        await _scene.RegisterAsync(("repo", ForgeScene.Target));
        string coder = await _rig.CoderAsync();

        await AssertReviewRefusedBeforeTheWorkerAsync(coder);
    }

    [Fact]
    public async Task The_door_is_the_reviews_only_a_code_run_of_a_forge_repository_with_no_gh_does_not_need_itAsync()
    {
        _rig.Rig.WriteDoc(ForgeDoc());
        _scene = ForgeScene.Over(_rig.Rig, withGh: false);
        await _scene.RegisterAsync(("repo", ForgeScene.Target));

        (int code, _) = await _rig.LaunchAsync("DONE");

        Assert.Equal(0, code);
    }

    [Fact]
    public async Task A_review_with_no_minors_never_calls_the_forgeAsync()
    {
        ForgeScene scene = await RegisteredAsync();
        string coder = await _rig.CoderAsync();

        (int code, _) = await _rig.ReviewAsync(coder, ReviewPolicyRig.Findings("- MAJOR src/a.cs:1: broken"));

        Assert.Equal(0, code);
        Assert.False(File.Exists(scene.Log));
    }
}
