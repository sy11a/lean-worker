using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-05 N2: every git call of the launcher carries <c>-c submodule.recurse=false</c>, and every <c>status</c> and
/// <c>diff</c> carries <c>--ignore-submodules=all</c> right after the subcommand (<see cref="Git.NoRecursion"/>), but
/// for <see cref="WorktreeSweep"/>'s two commit-to-commit diffs, which name <c>--ignore-submodules=none</c>; a nested
/// repository's clean filter never runs under the launcher's status; and <see cref="WriteScope.GitSymlinks"/> reports
/// every symlink under the git allow-list folders a v2 sandbox may write.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GitRecursionTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("status --porcelain", "status --ignore-submodules=all --porcelain")]
    [InlineData("diff --quiet HEAD", "diff --ignore-submodules=all --quiet HEAD")]
    [InlineData("--literal-pathspecs diff --name-only", "--literal-pathspecs diff --ignore-submodules=all --name-only")]
    [InlineData("-c a=b -C dir status", "-c a=b -C dir status --ignore-submodules=all")]
    [InlineData("--no-pager -c x=y diff", "--no-pager -c x=y diff --ignore-submodules=all")]
    [InlineData("diff --ignore-submodules=none a b", "diff --ignore-submodules=none a b")]
    [InlineData("status --ignore-submodules=dirty", "status --ignore-submodules=dirty")]
    [InlineData("log -1 status", "log -1 status")]
    [InlineData("ls-files -z", "ls-files -z")]
    [InlineData("rev-parse --show-toplevel", "rev-parse --show-toplevel")]
    [InlineData("-c", "-c")]
    public void NoRecursion_adds_the_option_after_a_status_or_diff_subcommand_only(string args, string expected) =>
        Assert.Equal(expected.Split(' '), Git.NoRecursion(args.Split(' ')));

    [Fact]
    public void The_only_launcher_calls_that_name_an_ignore_submodules_of_their_own_are_the_sweeps_two_commit_diffs()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "skills")))
        {
            dir = dir.Parent;
        }

        string launcher = Path.Combine(dir!.FullName, "skills", "lean-worker", "launcher");
        Dictionary<string, int> named = new(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(launcher, "*.cs"))
        {
            int count = File.ReadAllText(file).Split("\"--ignore-submodules=").Length - 1;
            if (count > 0)
            {
                named[Path.GetFileName(file)] = count;
            }

            // Only Git starts a git process.
            string text = File.ReadAllText(file);
            Assert.True(Path.GetFileName(file) is "Git.cs" || (!text.Contains("new(\"git\")", StringComparison.Ordinal) && !text.Contains("ProcessStartInfo(\"git\"", StringComparison.Ordinal)), file);
        }

        // Git.cs names it once: its own IgnoreSubmodules constant (=all).
        Assert.Equal(new Dictionary<string, int>(StringComparer.Ordinal) { ["Git.cs"] = 1, ["WorktreeSweep.cs"] = 2 }, named);
        Assert.Equal("--ignore-submodules=all", Git.IgnoreSubmodules);
        string sweep = File.ReadAllText(Path.Combine(launcher, "WorktreeSweep.cs"));
        Assert.Contains("\"diff\", \"--ignore-submodules=none\", \"--quiet\", head, defaultBranch", sweep, StringComparison.Ordinal);
        Assert.Contains("\"diff\", \"--ignore-submodules=none\", \"--no-renames\", \"--name-only\", \"-z\", mergeBase, head", sweep, StringComparison.Ordinal);
    }

    /// <summary>
    /// A git on PATH that logs each call's arguments (one line, joined by a unit separator) and runs the real one.
    /// </summary>
    private (EnvScope Path, string Log) RecordingGit()
    {
        string real = Launcher.FindOnPath("git") ?? throw new InvalidOperationException("git is not on PATH");
        string folder = _dirs.Create("lw-gitrec");
        string log = Path.Combine(folder, "calls.log");
        string script = "#!/bin/sh\n(IFS=$(printf '\\037'); printf '%s\\n' \"$*\") >> '" + log + "'\nexec '" + real + "' \"$@\"\n";
        string file = Path.Combine(folder, "git");
        File.WriteAllText(file, script);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (new EnvScope(("PATH", folder + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"))), log);
    }

    private async Task<string> RepoAsync()
    {
        string repo = ResolvedPath.Of(_dirs.Create("lw-gitrec-repo"));
        _ = await Git.RunAsync(repo, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a\n", Token);
        _ = await Git.RunAsync(repo, "add", "a.txt");
        _ = await Git.RunAsync(repo, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base");
        return repo;
    }

    [Fact]
    public async Task Every_call_unpinned_or_pinned_carries_no_recursion_and_every_status_and_diff_ignores_submodulesAsync()
    {
        string repo = await RepoAsync();
        (EnvScope path, string log) = RecordingGit();
        using (path)
        {
            _ = await Git.RunResultAsync(repo, "status", "--porcelain");
            _ = await Git.RunResultAsync(repo, "diff", "--quiet", "HEAD");
            _ = await Git.RunResultAsync(repo, "log", "-1");
            Git.Pin pin = new(Path.Combine(repo, ".git"), repo, Path.Combine(repo, ".git"));
            _ = await Git.RunPinnedResultAsync(pin, "status", "--porcelain", "-z");
            _ = await Git.RunPinnedResultAsync(pin, "--literal-pathspecs", "diff", "--name-only");
            _ = await WriteScope.TakeAsync(repo);
        }

        string[][] calls = [.. (await File.ReadAllLinesAsync(log, Token)).Select(l => l.Split('\u001f'))];
        Assert.True(calls.Length >= 6, calls.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.All(calls, c =>
        {
            int at = Array.IndexOf(c, "submodule.recurse=false");
            Assert.True(at > 0 && c[at - 1] is "-c", string.Join(' ', c));
            int sub = Array.FindIndex(c, a => a is "status" or "diff");
            Assert.True(sub < 0 || string.Equals(c[sub + 1], Git.IgnoreSubmodules, StringComparison.Ordinal), string.Join(' ', c));
        });
        Assert.Contains(calls, c => c.Contains("status", StringComparer.Ordinal) && c.Contains("--git-dir=" + Path.Combine(repo, ".git"), StringComparer.Ordinal));
    }

    // ---- WriteScope.GitSymlinks ----

    [Fact]
    public void Every_symlink_under_logs_and_objects_of_both_git_dirs_is_reported_and_none_elsewhere()
    {
        string common = _dirs.Create("lw-gitrec-common");
        string own = Path.Combine(common, "worktrees", "w");
        foreach (string folder in (string[])["logs/refs/heads", "objects/ab", "refs/heads", "hooks"])
        {
            _ = Directory.CreateDirectory(Path.Combine(common, folder));
        }

        _ = Directory.CreateDirectory(Path.Combine(own, "logs"));
        _ = File.CreateSymbolicLink(Path.Combine(common, "logs", "refs", "heads", "main"), "/etc/passwd");
        _ = File.CreateSymbolicLink(Path.Combine(common, "objects", "ab", "cdef"), "/tmp/x");
        _ = Directory.CreateSymbolicLink(Path.Combine(own, "logs", "HEAD"), "/home");
        _ = File.CreateSymbolicLink(Path.Combine(common, "refs", "heads", "x"), "/etc/passwd");
        _ = File.CreateSymbolicLink(Path.Combine(common, "hooks", "pre-commit"), "/bin/true");
        File.WriteAllText(Path.Combine(common, "objects", "ab", "plain"), "x");
        WriteScope.Snapshot before = new(common, new Dictionary<string, string>(StringComparer.Ordinal), new GitMetadata.Dirs(common, own));

        List<string> links = WriteScope.GitSymlinks(before, string.Empty);

        string[] expected =
        [
            Path.Combine(common, "logs", "refs", "heads", "main"), Path.Combine(common, "objects", "ab", "cdef"), Path.Combine(own, "logs", "HEAD"),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), links, StringComparer.Ordinal);
        Assert.Equal(["logs", "objects"], FloorV2.GitWritableFolders, StringComparer.Ordinal);
    }

    [Fact]
    public void A_logs_folder_that_is_itself_a_link_is_reported_and_not_followed()
    {
        string common = _dirs.Create("lw-gitrec-linked");
        string elsewhere = _dirs.Create("lw-gitrec-else");
        _ = File.CreateSymbolicLink(Path.Combine(elsewhere, "inner"), "/etc/passwd");
        _ = Directory.CreateSymbolicLink(Path.Combine(common, "logs"), elsewhere);
        WriteScope.Snapshot before = new(common, new Dictionary<string, string>(StringComparer.Ordinal), new GitMetadata.Dirs(common, Own: null));

        Assert.Equal([Path.Combine(common, "logs")], WriteScope.GitSymlinks(before, string.Empty));
    }

    [Fact]
    public void A_snapshot_without_git_dirs_reports_nothing() =>
        Assert.Empty(WriteScope.GitSymlinks(new WriteScope.Snapshot(_dirs.Create("lw-gitrec-none"), new Dictionary<string, string>(StringComparer.Ordinal)), string.Empty));
}
