using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Z16 (D29): <c>LeanWorker config check [&lt;path&gt;]</c> prints, per key, the effective value, its tier, the class it was
/// honoured under or why it was refused, and the digest; exit 0 on a good file, 2 on a refused one (a file that does not
/// parse is a launch refusal, which Main ends with exit 2).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class ConfigCheckTests : IDisposable
{
    private readonly RepoRig _rig = RepoRig.CreateAsync().GetAwaiter().GetResult();

    public void Dispose() => _rig.Dispose();

    private static async Task<(int Code, string Output)> CheckAsync(params string[] args)
    {
        await using StringWriter output = new();
        int code = await ConfigCommand.CheckAsync(args, output);
        return (code, output.ToString());
    }

    [Fact]
    public async Task A_repository_without_the_file_checks_clean_and_says_it_runs_as_todayAsync()
    {
        (int code, string output) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(0, code);
        Assert.Contains("this repository runs as today", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_good_file_prints_per_key_the_value_tier_class_and_verdict_and_exits_0Async()
    {
        const string text = """
            {"schema": 1, "worktree": {"default": "task"},
             "roles": {"code": {"effort": "high", "tools": ["Read"], "maxBudgetUsd": 2, "chain": ["anthropic/claude-haiku-4-5"]}},
             "verify": {"stacks": ["dotnet"]}, "review": {"rounds": {"major": 2}, "crossFamily": true}}
            """;
        _rig.Write(text);

        (int code, string output) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(0, code);
        Assert.Contains($"config: {_rig.ConfigFile}", output, StringComparison.Ordinal);
        Assert.Contains($"digest: sha256={RepoRig.Sha(text)} code=none registry=not registered", output, StringComparison.Ordinal);
        foreach (string line in new[]
        {
            "roles.code.tools = Read  [tier repository] [class free] honoured",
            "roles.code.maxBudgetUsd = 2  [tier repository] [class free] honoured",
            "roles.code.effort = high  [tier repository] [class free] honoured",
            "roles.code.chain = anthropic/claude-haiku-4-5  [tier repository] [class free] honoured",
            "roles.code.permissionMode = acceptEdits  [tier built-in] [class free] honoured (the launcher's own)",
            "roles.code.commands = Bash(git diff:*) Bash(git status:*) Bash(git log:*) Bash(git show:*)  [tier built-in] [class pinned] honoured (the launcher's own)",
            "roles.code.family = unset  [tier -] [class free] unset",
            "worktree.default = task  [tier repository] [class free] honoured",
            "verify.stacks = dotnet  [tier repository] [class free] honoured",
            "review.rounds.major = 2  [tier repository] [class free] honoured",
            "review.crossFamily = true  [tier repository] [class free] honoured",
        })
        {
            Assert.Contains(line + "\n", output.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        }

        Assert.DoesNotContain("refused", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_operators_tiers_show_as_override_and_machine_and_the_effective_value_is_the_first_setAsync()
    {
        await _rig.RegisterAsync(overrideJson: "{\"roles\": {\"code\": {\"effort\": \"medium\"}}}", defaultsJson: "{\"worktree\": {\"default\": \"checkout\"}, \"roles\": {\"code\": {\"family\": \"anthropic\"}}}");
        _rig.WriteDoc("\"roles\": {\"code\": {\"effort\": \"high\"}}");

        (int code, string output) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(0, code);
        Assert.Contains("roles.code.effort = medium  [tier override] [class free] honoured (the operator's own)", output, StringComparison.Ordinal);
        Assert.Contains("roles.code.family = anthropic  [tier machine]", output, StringComparison.Ordinal);
        Assert.Contains("worktree.default = checkout  [tier machine]", output, StringComparison.Ordinal);
        Assert.Contains("registry=repo", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pinned_value_without_its_pin_is_listed_with_its_class_and_the_refusal_and_exit_2_until_trustedAsync()
    {
        _rig.WriteDoc("\"verify\": {\"steps\": [{\"name\": \"lint\", \"command\": [\"make\", \"lint\"]}]}");

        (int code, string output) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(2, code);
        Assert.Contains("verify.steps[lint] = make lint  [tier repository] [class pinned] refused: a key of the pinned class needs this repository", output, StringComparison.Ordinal);
        Assert.Contains("refused: verify.steps[lint]: refused:", output, StringComparison.Ordinal);
        Assert.Contains($"code={RepoRig.Sha("""{"verify.steps[lint].command":["make","lint"]}""")}", output, StringComparison.Ordinal);

        await using StringWriter w = new();
        _ = await ConfigCommand.RepoAsync(["add", _rig.Repo], w);
        _ = await ConfigCommand.RepoAsync(["trust", _rig.Repo], w);
        (int trusted, string after) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(0, trusted);
        Assert.Contains("verify.steps[lint] = make lint  [tier repository] [class pinned] honoured", after, StringComparison.Ordinal);
        Assert.Contains("registry=repo", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_forge_write_target_is_listed_as_registered_and_refused_without_the_entryAsync()
    {
        _rig.WriteDoc("\"backlog\": {\"provider\": \"github\", \"repository\": \"sy11a/lean-worker\"}");

        (int code, string output) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(2, code);
        Assert.Contains("backlog.repository = sy11a/lean-worker  [tier repository] [class registered] refused:", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_model_the_machine_does_not_know_is_a_refusal_with_exit_2Async()
    {
        _rig.WriteDoc("\"roles\": {\"code\": {\"chain\": [\"anthropic/claude-nope-1\"]}}");

        (int code, string output) = await CheckAsync("check", _rig.Repo);

        Assert.Equal(2, code);
        Assert.Contains("refused: ", output, StringComparison.Ordinal);
        Assert.Contains("anthropic/claude-nope-1", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"schema": 1, "bogus": 1}""")]
    [InlineData("""{"schema": 1,}""")]
    [InlineData("""{"schema": 1, "roles": {"code": {"maxBudgetUsd": 9}}}""")]
    public async Task A_file_that_does_not_parse_is_a_launch_refusal_that_ends_exit_2Async(string text)
    {
        _rig.Write(text);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await CheckAsync("check", _rig.Repo));

        Assert.True(Program.IsLaunchFailure(ex));
    }

    [Fact]
    public async Task A_path_inside_the_repository_is_checked_from_its_root_and_a_bad_use_refusesAsync()
    {
        _rig.WriteDoc("\"worktree\": {\"default\": \"task\"}");
        string sub = Path.Combine(_rig.Repo, "src", "deep");
        Fs.MakeDir(sub);

        (int code, string output) = await CheckAsync("check", sub);

        Assert.Equal(0, code);
        Assert.Contains($"config: {_rig.ConfigFile}", output, StringComparison.Ordinal);
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CheckAsync("check", "a", "b"));
        _ = await Assert.ThrowsAsync<LaunchException>(async () => await CheckAsync("bogus"));
        LaunchException none = await Assert.ThrowsAsync<LaunchException>(async () => await CheckAsync("check", Path.Combine(_rig.Repo, "nowhere")));
        Assert.Contains("no directory", none.Message, StringComparison.Ordinal);
    }
}
