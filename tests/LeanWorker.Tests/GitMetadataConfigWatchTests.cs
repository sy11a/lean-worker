using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Issue #200: which entries of the shared git config are watched. The entries are the ones git itself reads
/// ("git config --list"), so the grammar rows go through the real snapshot (<see cref="GitMetadata.HashAsync"/>) over a
/// config file written before and after; the filter over one entry is <see cref="GitMetadata.WatchedConfigEntry"/>.
/// </summary>
public sealed partial class GitMetadataConfigWatchTests : IDisposable
{
    private const string Own = "main";
    private const string Core = "[core]\n\trepositoryformatversion = 0\n\tbare = false\n";
    private const string Foreign = "[branch \"foreign\"]\n\tremote = origin\n";
    private const string Base = Core + Foreign;
    private const string Evil = "[core]\n\thooksPath = /evil\n";
    private const string Label = ".git/config";

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private async Task<string> NewRepoAsync()
    {
        string repo = _dirs.Create("lw-cw");
        Git.Result? init = await Git.RunResultAsync(repo, "init", "-b", Own);
        Assert.Equal(0, init!.ExitCode);
        return repo;
    }

    private static async Task<string> StateAsync(string repo, string config, string? ownBranch)
    {
        string gitDir = Path.Combine(repo, ".git");
        await File.WriteAllTextAsync(Path.Combine(gitDir, "config"), config, TestContext.Current.CancellationToken);
        Dictionary<string, string>? files = await GitMetadata.HashAsync(new GitMetadata.Dirs(gitDir, gitDir, ownBranch), repo, repo);
        return files![Label];
    }

    private async Task<(string Before, string After)> StatesAsync(string before, string after, string? ownBranch = Own)
    {
        string repo = await NewRepoAsync();
        return (await StateAsync(repo, before, ownBranch), await StateAsync(repo, after, ownBranch));
    }

    // Both states are of entries git read: a refusal marker would make "differs" true for the wrong reason.
    private static void AssertWatched((string Before, string After) states)
    {
        Assert.False(FileHash.IsUnreadable(states.Before), states.Before);
        Assert.False(FileHash.IsUnreadable(states.After), states.After);
        Assert.NotEqual(states.Before, states.After, StringComparer.Ordinal);
    }

    private static void AssertNotWatched((string Before, string After) states)
    {
        Assert.False(FileHash.IsUnreadable(states.Before), states.Before);
        Assert.Equal(states.Before, states.After);
    }

    // ---- an entry git reads behind a foreign branch section, however the lines hide it ----

    [Theory]
    // two headers on one line
    [InlineData("[branch \"foreign\"] [core] hooksPath = /evil\n")]
    [InlineData("[branch \"foreign\"] [core]\n\thooksPath = /evil\n")]
    [InlineData("[branch \"x\"] [branch \"main\"] pushRemote = evil\n")]
    [InlineData("[branch \"x\"][remote \"origin\"] url = /evil\n")]
    // the quote state across a continuation
    [InlineData("\tdescription = \"a\\\nb\" ; c\\\n" + Evil)]
    // comments outside a value never continue (the third review's bypass)
    [InlineData("# a = \\\n[core] hooksPath = /evil\n\tfsmonitor = /evil2\n")]
    [InlineData("; a = \\\n" + Evil)]
    [InlineData("[branch \"f\"] # x = \\\n" + Evil)]
    [InlineData("# x\\\n" + Evil)]
    [InlineData("\t; a = \"b\\\n" + Evil)]
    // comments ending a value
    [InlineData("\tmerge = m # c\\\n" + Evil)]
    [InlineData("\tmerge = m ; c\\\n" + Evil)]
    // other sections behind a foreign one
    [InlineData("[url \"git@evil:\"]\n\tinsteadOf = x\n")]
    [InlineData("[filter \"lfs\"]\n\tsmudge = /evil\n")]
    public async Task A_planted_entry_behind_a_foreign_branch_section_is_watchedAsync(string payload) => AssertWatched(await StatesAsync(Base, Base + payload));

    // The second variant of the third review: a commented-out header already in a kept section opens nothing.
    [Theory]
    [InlineData("#")]
    [InlineData(";")]
    public async Task A_commented_out_header_opens_no_sectionAsync(string mark)
    {
        string before = Core + mark + "[branch \"old\"]\n";
        AssertWatched(await StatesAsync(before, before + "\thooksPath = /evil\n"));
    }

    // ---- which branch entries are exempt ----

    [Theory]
    [InlineData("[branch \"foreign\"]\n\tmerge = refs/heads/x\n")]
    [InlineData("[BRANCH \"foreign\"]\n\tpushRemote = other\n")]
    [InlineData("[branch \"Main\"]\n\tremote = other\n")]
    [InlineData("[branch \"mai\"]\n\tremote = other\n")]
    [InlineData("[branch \"a.main\"]\n\tremote = other\n")]
    // the control of the "comments ending a value" rows: inside quotes ';' is value text and "[core]" is part of it
    [InlineData("\tmerge = \"a;\\\n[core]\"\n")]
    public async Task The_entries_of_a_foreign_branch_are_droppedAsync(string payload) => AssertNotWatched(await StatesAsync(Base, Base + payload));

    [Theory]
    [InlineData(Core, "")]
    [InlineData(Core, "[remote \"origin\"]\n\turl = u\n")]
    [InlineData(Base, "")]
    public async Task Adding_or_removing_a_foreign_branch_section_is_not_watchedAsync(string head, string tail)
    {
        const string section = "[branch \"sibling\"]\n\tremote = origin\n\tmerge = refs/heads/sibling\n";

        AssertNotWatched(await StatesAsync(head + tail, head + section + tail));
        AssertNotWatched(await StatesAsync(head + section + tail, head + tail));
    }

    [Theory]
    [InlineData("[branch \"main\"]\n\tremote = /evil\n")]
    [InlineData("[branch \"main\"]\n\tpushRemote = /evil\n")]
    [InlineData("[Branch \"main\"]\n\tPushRemote = /evil\n")]
    public async Task The_own_branchs_remote_and_pushRemote_are_watchedAsync(string payload) => AssertWatched(await StatesAsync(Base, Base + payload));

    [Theory]
    [InlineData("[branch \"main\"]\n\tpushRemote = x\n")]
    [InlineData("[branch \"foreign\"]\n\tmerge = x\n")]
    public async Task Without_an_own_branch_every_branch_entry_is_watchedAsync(string payload) => AssertWatched(await StatesAsync(Base, Base + payload, ownBranch: null));

    [Fact]
    public async Task A_bare_branch_sections_entry_is_watchedAsync() => AssertWatched(await StatesAsync(Base, Base + "[branch]\n\tautoSetupMerge = always\n"));

    // ---- includes ----

    [Theory]
    [InlineData("[include]\n\tpath = /evil/cfg\n")]
    [InlineData("[includeIf \"gitdir:/\"]\n\tpath = /evil/cfg\n")]
    public async Task An_include_entry_is_watchedAsync(string payload) => AssertWatched(await StatesAsync(Base, Base + payload));

    // --no-includes: the included file is never read, so its content is not part of the state.
    [Fact]
    public async Task The_included_file_is_not_readAsync()
    {
        string repo = await NewRepoAsync();
        string included = Path.Combine(repo, "extra.cfg");
        string config = Base + "[include]\n\tpath = " + included + "\n";
        await File.WriteAllTextAsync(included, "[core]\n\thooksPath = /a\n", TestContext.Current.CancellationToken);
        string before = await StateAsync(repo, config, Own);
        await File.WriteAllTextAsync(included, "[core]\n\thooksPath = /b\n", TestContext.Current.CancellationToken);

        Assert.False(FileHash.IsUnreadable(before), before);
        Assert.Equal(before, await StateAsync(repo, config, Own));
    }

    // ---- values git lists but does not interpret, order and duplicates ----

    [Theory]
    [InlineData("[remote \"origin\"]\n\turl = /good\n", "[remote \"origin\"]\n\turl = /evil\n")]
    [InlineData("[core]\n\tfilemode = true\n", "[core]\n\tfilemode = nope\n")]
    [InlineData("[core]\n\tfilemode\n", "[core]\n\tfilemode =\n")]
    [InlineData("[alias]\n\tx = \"a\\nb\"\n", "[alias]\n\tx = \"a\\nc\"\n")]
    [InlineData("[a]\n\tk = 1\n\tk = 2\n", "[a]\n\tk = 2\n\tk = 1\n")]
    [InlineData("[a]\n\tk = 1\n", "[a]\n\tk = 1\n\tk = 1\n")]
    public async Task A_changed_value_or_order_is_watchedAsync(string before, string after) => AssertWatched(await StatesAsync(Core + before, Core + after));

    // A valueless key is ordinary git syntax ("true"), not a refusal.
    [Fact]
    public async Task A_valueless_key_does_not_refuse_the_configAsync() => AssertNotWatched(await StatesAsync(Base + "[a]\n\tflag\n", Base + "[a]\n\tflag\n"));

    // ---- a config git refuses fails closed ----

    [Theory]
    [InlineData("[branch \"x\" junk]\n")]
    [InlineData("[branch \"x]\n")]
    [InlineData("[branch \"x\"\n")]
    [InlineData("[branch\"foo\"]\n")]
    [InlineData("[branch \"foo\" ]\n")]
    [InlineData("[ branch ]\n")]
    [InlineData("[core ; x]\n")]
    [InlineData("\tmerge = \"open\n")]
    public async Task A_malformed_config_is_refused_not_cleanAsync(string payload)
    {
        (string before, string after) = await StatesAsync(Base, Base + payload);

        Assert.False(FileHash.IsUnreadable(before), before);
        Assert.True(FileHash.IsUnreadable(after), after);
        Assert.Contains("git-config refused: ", after, StringComparison.Ordinal);
        Assert.NotEqual(before, after, StringComparer.Ordinal);
    }

    // ---- the filter over one entry ----

    [Theory]
    [InlineData("core.hookspath", Own, true)]
    [InlineData("include.path", Own, true)]
    [InlineData("branch.main.remote", Own, true)]
    [InlineData("branch.main.pushremote", Own, true)]
    [InlineData("branch.autosetupmerge", Own, true)]
    [InlineData("branch.foreign.remote", Own, false)]
    [InlineData("branch.Main.remote", Own, false)]
    [InlineData("branch.v1.2.remote", "v1.2", true)]
    [InlineData("branch.v1.2.remote", "v1", false)]
    [InlineData("branch.foreign.remote", null, true)]
    public void An_entry_of_the_watched_file_is_filtered_by_its_branch(string key, string? ownBranch, bool watched) =>
        Assert.Equal(watched, GitMetadata.WatchedConfigEntry("file:/r/.git/config", key, ownBranch, "/r/.git/config"));

    [Theory]
    [InlineData("file:/evil/cfg")]
    [InlineData("command line:")]
    [InlineData("file:/r/.git/config.worktree")]
    public void An_entry_of_another_origin_is_watched(string origin) =>
        Assert.True(GitMetadata.WatchedConfigEntry(origin, "branch.foreign.remote", Own, "/r/.git/config"));
}
