using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z22 (epic #326, slice 6): the REAL runner behind the seam (no stub) over a script standing in for gh — the argv
/// travels as a list with no shell (a hostile word arrives as one argument and runs nothing), stdin carries the text, a
/// non-zero exit, a kill, an unparsable answer and the 30 s limit each end in a refusal (exit 2), and a gh that cannot start
/// refuses.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GithubForgeRunnerTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private (string Gh, string Dir) Script(string body)
    {
        string dir = _dirs.Create("lw-gh-runner");
        string gh = Path.Combine(dir, "gh");
        File.WriteAllText(gh, "#!/bin/sh\n" + body.Replace("@DIR@", dir, StringComparison.Ordinal) + "\n");
        File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (gh, dir);
    }

    private static GithubForge Real(string gh) => new(gh, "octo/widgets", labels: null, "/nonexistent-repo-root");

    [Fact]
    public async Task The_argv_is_a_list_with_no_shell_and_a_hostile_word_arrives_as_one_argument_and_runs_nothingAsync()
    {
        string marker = Path.Combine(_dirs.Create("lw-gh-marker"), "pwned");
        (string gh, string dir) = Script("printf '%s\\n' \"$@\" > '@DIR@/argv'\ncat > '@DIR@/stdin'\nprintf 'https://github.com/octo/widgets/issues/9\\n'");
        string hostile = $"x; touch {marker} $(touch {marker}) `touch {marker}`";

        string id = await Real(gh).FileAsync(new BacklogFinding(hostile, "Title " + hostile, "Body " + hostile));

        Assert.Equal("9", id);
        Assert.False(File.Exists(marker));
        Assert.Equal(["issue", "create", "--repo", "octo/widgets", "--title", $"[{hostile}] task", "--body-file", "-"], await File.ReadAllLinesAsync(Path.Combine(dir, "argv"), TestContext.Current.CancellationToken));
        string stdin = await File.ReadAllTextAsync(Path.Combine(dir, "stdin"), TestContext.Current.CancellationToken);
        Assert.StartsWith("Title " + hostile + "\n\nBody " + hostile + "\n\nclass: " + hostile + "\n", stdin, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_well_formed_answer_over_the_real_runner_maps_to_the_taskAsync()
    {
        (string gh, string dir) = Script("printf '%s\\n' \"$@\" > '@DIR@/argv'\nprintf '%s' '{\"number\": 4, \"title\": \"t\", \"body\": \"class: minor\", \"labels\": [{\"name\": \"bug\"}]}'");

        BacklogTask task = await Real(gh).ReadAsync("4");

        Assert.Equal(("4", "class: minor", "minor"), (task.Id, task.Text, task.Class));
        Assert.Equal(["bug"], task.Labels);
        Assert.Equal(["issue", "view", "4", "--repo", "octo/widgets", "--json", "number,title,body,labels"], await File.ReadAllLinesAsync(Path.Combine(dir, "argv"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_comment_travels_on_stdin_and_the_next_listing_is_readAsync()
    {
        (string gh, string dir) = Script("case \"$2\" in comment) cat > '@DIR@/stdin';; list) printf '[{\"number\": 2, \"title\": \"two\"}]';; esac");
        const string comment = "line one\nline `two` $(three)";

        string done = await Real(gh).MergeLinkAsync("3", new BacklogLink(comment, CloseOnMerge: false));
        (string Id, string Title)? next = await Real(gh).NextAsync();

        Assert.Equal("commented", done);
        Assert.Equal(comment, await File.ReadAllTextAsync(Path.Combine(dir, "stdin"), TestContext.Current.CancellationToken));
        Assert.Equal(("2", "two"), next);
    }

    [Fact]
    public async Task A_non_zero_exit_over_the_real_runner_refuses_with_the_stderr_first_lineAsync()
    {
        (string gh, _) = Script("echo 'gh: HTTP 401' >&2\nexit 4");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Real(gh).ReadAsync("4"));

        BacklogScene.AssertExit2(ex);
        Assert.Contains("HTTP 401", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_killed_call_over_the_real_runner_refuses_and_a_zero_exit_with_a_garbled_answer_refusesAsync()
    {
        (string killedGh, _) = Script("kill -9 $$");
        (string garbledGh, _) = Script("echo 'definitely not json'");

        LaunchException killed = await Assert.ThrowsAsync<LaunchException>(async () => await Real(killedGh).ReadAsync("4"));
        LaunchException garbled = await Assert.ThrowsAsync<LaunchException>(async () => await Real(garbledGh).ReadAsync("4"));
        LaunchException garbledFile = await Assert.ThrowsAsync<LaunchException>(async () => await Real(garbledGh).FileAsync(new BacklogFinding("minor", "t", "b")));

        BacklogScene.AssertExit2(killed);
        BacklogScene.AssertExit2(garbled);
        BacklogScene.AssertExit2(garbledFile);
        Assert.Contains("did not answer", killed.Message, StringComparison.Ordinal);
        Assert.Contains("does not read", garbled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gh_that_cannot_start_refuses_with_exit_2Async()
    {
        string gone = Path.Combine(_dirs.Create("lw-gh-gone"), "gh");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Real(gone).ReadAsync("4"));

        BacklogScene.AssertExit2(ex);
        Assert.Contains("could not start", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_that_does_not_finish_in_the_time_limit_is_killed_and_refusesAsync()
    {
        (string gh, _) = Script("exec sleep 120");
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await Real(gh).ReadAsync("4"));

        BacklogScene.AssertExit2(ex);
        Assert.Contains("did not finish in 30000 ms", ex.Message, StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(90));
    }
}
