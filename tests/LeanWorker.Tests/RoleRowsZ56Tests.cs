using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z56 (epic #326, slice 3): a run keeps its role; declared test paths bind a tests run (writes only those) and
/// every other role (writes none of them); roles.tests.family and review.crossFamily are enforced; family is a provider
/// key of the price book (D34).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ56Tests : IDisposable
{
    private static readonly TimeSpan _nextSecond = TimeSpan.FromMilliseconds(1100);

    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static string Chain => $"\"chain\": [\"{RepoRig.Haiku}\"]";

    private static string Roles(string testsExtra = "", string review = "") =>
        $"\"roles\": {{\"code\": {{{Chain}}}, \"tests\": {{{Chain}{testsExtra.Replace("tests/", "tests", StringComparison.Ordinal)}}}, \"review\": {{{Chain}}}}}{review}";

    private string Write(string rel) => $"mkdir -p \"$(dirname '{Path.Combine(_rig.Repo, rel)}')\"; printf x > '{Path.Combine(_rig.Repo, rel)}'";

    // ---- a run keeps its role

    [Fact]
    public async Task Continuing_a_run_across_roles_refuses_before_any_side_effectAsync()
    {
        _rig.WriteDoc(Roles());
        (int first, string stdout) = await _rig.LaunchAsync();
        Assert.Equal(0, first);
        string firstDir = RunAsyncGolden.RunDirFrom(stdout);
        string marker = Path.Combine(_rig.Home, "ran");
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync($"touch {marker}", o =>
        {
            o.TaskFile = null;
            o.ContinueFrom = firstDir;
            o.Role = "tests";
        }));

        Assert.Contains("keeps its role", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
    }

    // ---- declared test paths

    [Fact]
    public async Task A_tests_run_writing_outside_the_declared_paths_is_reported_out_of_scope_naming_the_fileAsync()
    {
        // Z56: a tests run keeps to its declared paths — a write outside them ends the run out-of-scope (exit 1).
        _rig.WriteDoc(Roles(", \"paths\": [\"tests/\"]"));

        (int code, string stdout) = await _rig.LaunchAsync(Write("src/App.cs"), o => o.Role = "tests");

        Assert.Equal(1, code);
        Assert.Contains("src/App.cs", stdout, StringComparison.Ordinal);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout));
        Assert.Equal("out-of-scope", s["status"]!.GetValue<string>());
        Assert.Contains("src/App.cs", s["out_of_scope"]!.AsArray().Select(n => n!.GetValue<string>()), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_tests_run_writing_inside_the_declared_paths_is_not_out_of_scopeAsync()
    {
        _rig.WriteDoc(Roles(", \"paths\": [\"tests/\"]"));

        (int code, string stdout) = await _rig.LaunchAsync(Write("tests/AppTests.cs"), o => o.Role = "tests");

        Assert.Equal(0, code);
        Assert.DoesNotContain("out-of-scope", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_code_run_writing_inside_the_declared_test_paths_ends_out_of_scope_naming_the_fileAsync()
    {
        _rig.WriteDoc(Roles(", \"paths\": [\"tests/\"]"));

        (int code, string stdout) = await _rig.LaunchAsync(Write("tests/AppTests.cs"));

        Assert.Equal(1, code);
        Assert.Contains("out-of-scope", stdout, StringComparison.Ordinal);
        Assert.Contains("tests/AppTests.cs", stdout, StringComparison.Ordinal);
        Assert.Equal("out-of-scope", RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_code_run_writing_outside_the_declared_test_paths_is_fineAsync()
    {
        _rig.WriteDoc(Roles(", \"paths\": [\"tests/\"]"));

        (int code, _) = await _rig.LaunchAsync(Write("src/App.cs"));

        Assert.Equal(0, code);
    }

    // ---- roles.tests.family

    [Fact]
    public async Task A_tests_run_whose_picked_model_is_not_of_the_declared_family_refusesAsync()
    {
        _rig.WriteDoc(Roles(", \"family\": \"zai\""));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(configure: o => o.Role = "tests"));

        Assert.Contains("zai", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tests_run_whose_picked_model_is_of_the_declared_family_runs_and_the_key_resolves_from_the_bookAsync()
    {
        _rig.WriteDoc(Roles(", \"family\": \"anthropic\""));

        (int code, _) = await _rig.LaunchAsync(configure: o => o.Role = "tests");

        Assert.Equal(0, code);
    }

    [Fact]
    public async Task An_unknown_family_is_not_a_provider_of_the_price_book_and_refusesAsync()
    {
        _rig.WriteDoc(Roles(", \"family\": \"nosuch-family\""));

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(configure: o => o.Role = "tests"));

        Assert.Contains("nosuch-family", ex.Message, StringComparison.Ordinal);
        Assert.Contains("provider", ex.Message, StringComparison.Ordinal);
    }

    // ---- review.crossFamily + --review-of

    [Fact]
    public async Task A_review_of_the_coders_family_with_cross_family_set_refusesAsync()
    {
        _rig.WriteDoc(Roles(review: ", \"review\": {\"crossFamily\": true}"));
        (int first, string stdout) = await _rig.LaunchAsync();
        Assert.Equal(0, first);
        string coderDir = RunAsyncGolden.RunDirFrom(stdout);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await _rig.LaunchAsync(configure: o =>
        {
            o.Role = "review";
            o.ReviewOf = coderDir;
        }));

        Assert.Contains("crossFamily", ex.Message, StringComparison.Ordinal);
        Assert.Contains("anthropic", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_of_the_coders_family_without_cross_family_runs_and_records_the_reviewed_runAsync()
    {
        _rig.WriteDoc(Roles());
        (int first, string stdout) = await _rig.LaunchAsync();
        Assert.Equal(0, first);
        string coderDir = RunAsyncGolden.RunDirFrom(stdout);
        await Task.Delay(_nextSecond, TimeProvider.System, TestContext.Current.CancellationToken);

        (int code, string review) = await _rig.LaunchAsync(configure: o =>
        {
            o.Role = "review";
            o.ReviewOf = coderDir;
        });

        Assert.Equal(0, code);
        JsonObject s = RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(review));
        Assert.Equal(Path.GetFileName(coderDir), s["review_of"]!.GetValue<string>());
    }
}
