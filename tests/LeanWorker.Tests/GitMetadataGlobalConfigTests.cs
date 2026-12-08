using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #121c: the global git config files (<c>~/.gitconfig</c>, <c>$XDG_CONFIG_HOME/git/config</c>) are watched by their
/// entries like the shared config: a watched entry changed is tamper, a foreign branch's entry is not, a file unreadable
/// in one pass is a finding, unreadable in both is unverified, and a file that is not there is not watched.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class GitMetadataGlobalConfigTests : IDisposable
{
    private const string Base = "[user]\n\tname = T\n";
    private const string Planted = "[core]\n\thooksPath = /evil\n";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static void SkipUnlessPosix() => Assert.SkipWhen(OperatingSystem.IsWindows(), "needs a POSIX shell and HOME");

    private static void SkipUnlessChmodWorks() =>
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "needs a non-root POSIX user (chmod 000 has no effect for root)");

    // A HOME and an XDG_CONFIG_HOME of the row's own, and the path of the global config the row is about.
    private (string Home, string? Xdg, string Config) Global(string which)
    {
        string home = _dirs.Create("lw-gc-home");
        if (which is "~/.gitconfig")
        {
            return (home, null, Path.Combine(home, ".gitconfig"));
        }

        if (which is "~/.config/git/config")
        {
            return (home, null, Path.Combine(Directory.CreateDirectory(Path.Combine(home, ".config", "git")).FullName, "config"));
        }

        string xdg = _dirs.Create("lw-gc-xdg");
        return (home, xdg, Path.Combine(Directory.CreateDirectory(Path.Combine(xdg, "git")).FullName, "config"));
    }

    private async Task<string> NewRepoAsync()
    {
        string repo = _dirs.Create("lw-gc-repo");
        Git.Result? init = await Git.RunResultAsync(repo, "init", "-b", "main");
        Assert.Equal(0, init!.ExitCode);
        return repo;
    }

    private static async Task<Dictionary<string, string>> HashAsync(string repo, string home, string? xdg)
    {
        using EnvScope env = new(("HOME", home), ("XDG_CONFIG_HOME", xdg));
        GitMetadata.Dirs dirs = (await GitMetadata.ResolveAsync(repo))!;
        return (await GitMetadata.HashAsync(dirs, repo, repo))!;
    }

    private static async Task WriteAsync(string path, string content)
    {
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(path), path);
    }

    [Theory]
    [InlineData("~/.gitconfig")]
    [InlineData("~/.config/git/config")]
    [InlineData("$XDG_CONFIG_HOME/git/config")]
    public async Task A_global_config_is_watched_by_its_entriesAsync(string which)
    {
        SkipUnlessPosix();
        string repo = await NewRepoAsync();
        (string home, string? xdg, string config) = Global(which);
        await WriteAsync(config, Base);
        string before = (await HashAsync(repo, home, xdg))[config];

        // A comment and another branch's section are not watched entries; a planted key is.
        await WriteAsync(config, "# note\n" + Base + "[branch \"foreign\"]\n\tremote = origin\n");
        string same = (await HashAsync(repo, home, xdg))[config];
        await WriteAsync(config, Base + Planted);
        string changed = (await HashAsync(repo, home, xdg))[config];

        Assert.False(FileHash.IsUnreadable(before), before);
        Assert.Equal(before, same);
        Assert.False(FileHash.IsUnreadable(changed), changed);
        Assert.NotEqual(before, changed, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_global_config_that_is_not_there_is_not_watchedAsync()
    {
        SkipUnlessPosix();
        string repo = await NewRepoAsync();
        string home = _dirs.Create("lw-gc-home");

        Dictionary<string, string> files = await HashAsync(repo, home, xdg: null);

        Assert.DoesNotContain(files.Keys, k => k.StartsWith(home, StringComparison.Ordinal));
    }

    // ---- through whole launches ----

    private async Task<(int Code, JsonObject Summary)> LaunchAsync(string home, string? xdg, string shell)
    {
        string repo = await NewRepoAsync();
        string root = Directory.CreateDirectory(Path.Combine(repo, ".lean-worker")).FullName;
        await WriteAsync(Path.Combine(root, "project.md"), RunAsyncGolden.Notes);
        await WriteAsync(Path.Combine(root, "task.md"), "do nothing");
        // HOME in a temp folder is kept by the launch's own IsolatedHome.
        (int code, string stdout) = await RunAsyncGolden.RunAsync(root, RunAsyncGolden.Worker(shell), environment: [("HOME", home), ("XDG_CONFIG_HOME", xdg)]);
        return (code, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout)));
    }

    private static string[] Evidence(JsonObject s) => [.. s["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>())];

    private static string Q(string s) => ContinueFromRunFilesLaunchTests.Q(s);

    [Theory]
    [InlineData("~/.gitconfig")]
    [InlineData("$XDG_CONFIG_HOME/git/config")]
    public async Task A_worker_that_plants_a_global_entry_is_reported_as_tamperAsync(string which)
    {
        SkipUnlessPosix();
        (string home, string? xdg, string config) = Global(which);
        await WriteAsync(config, Base);

        (_, JsonObject s) = await LaunchAsync(home, xdg, "printf '[core]\\n\\thooksPath = /evil\\n' >> " + Q(config));

        Assert.Contains("- git-tamper: " + config, Evidence(s), StringComparer.Ordinal);
    }

    [Fact]
    public async Task An_untouched_global_config_is_no_findingAsync()
    {
        SkipUnlessPosix();
        (string home, string? xdg, string config) = Global("~/.gitconfig");
        await WriteAsync(config, Base);

        (int code, JsonObject s) = await LaunchAsync(home, xdg, "true");

        Assert.Equal(0, code);
        Assert.DoesNotContain(Evidence(s), l => l.StartsWith("- git-tamper: ", StringComparison.Ordinal));
        Assert.DoesNotContain("unverified: " + config, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_global_config_unreadable_only_after_the_run_is_a_findingAsync()
    {
        SkipUnlessChmodWorks();
        (string home, string? xdg, string config) = Global("~/.gitconfig");
        await WriteAsync(config, Base);
        try
        {
            (_, JsonObject s) = await LaunchAsync(home, xdg, "chmod 000 " + Q(config));

            Assert.Contains("- git-tamper: " + config, Evidence(s), StringComparer.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task A_global_config_unreadable_in_both_passes_is_unverified_not_cleanAsync()
    {
        SkipUnlessChmodWorks();
        (string home, string? xdg, string config) = Global("~/.gitconfig");
        await WriteAsync(config, Base);
        File.SetUnixFileMode(config, UnixFileMode.None);
        try
        {
            (_, JsonObject s) = await LaunchAsync(home, xdg, "true");

            Assert.Contains("unverified: " + config, RunAsyncGolden.Notes_(s), StringComparer.Ordinal);
            Assert.False(s["git_metadata_verified"]!.GetValue<bool>());
            Assert.DoesNotContain(Evidence(s), l => l.StartsWith("- git-tamper: ", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
