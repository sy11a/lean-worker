using System.Reflection;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Issue #200: the parse of "git config --list --show-origin --no-includes -z", pinned to the record bytes git printed
/// (captured by run 20261207-215454-ls5), and the state of a config git refuses.
/// </summary>
public sealed partial class GitMetadataConfigWatchTests
{
    private const string O = "file:/r/.git/config";

    // The captured config and the captured output, with the origin left as a placeholder.
    private const string FixtureConfig =
        "[core]\n\tk = v\n\tbare\n[alias]\n\tlg = log --graph \\\n\t\t--oneline --decorate\n[include]\n\tpath = /home/admin/.gitconfig-included-example\n";

    private const string FixtureOutput =
        "{0}\0core.k\nv\0{0}\0core.bare\0{0}\0alias.lg\nlog --graph \t\t--oneline --decorate\0{0}\0include.path\n/home/admin/.gitconfig-included-example\0";

    private static readonly Func<string, List<(string Origin, string Key, string? Value)>> _parse =
        typeof(GitMetadata).GetMethod("ParseEntries", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<string, List<(string Origin, string Key, string? Value)>>>();

    private static string Captured(string origin) => FixtureOutput.Replace("{0}", origin, StringComparison.Ordinal);

    private async Task<(string Path, string Output)> ListAsync(string config)
    {
        string repo = await NewRepoAsync();
        string path = Path.Combine(repo, "fixture.config");
        await File.WriteAllTextAsync(path, config, TestContext.Current.CancellationToken);
        Git.Result? list = await Git.RunResultAsync(repo, "config", "--file", path, "--list", "--show-origin", "--no-includes", "-z");
        Assert.Equal(0, list!.ExitCode);
        return (path, list.Stdout);
    }

    [Fact]
    public async Task Git_prints_the_captured_record_bytesAsync()
    {
        (string path, string output) = await ListAsync(FixtureConfig);

        Assert.Equal(Captured("file:" + path), output);
    }

    // A backslash continuation joins the lines (no line feed in the value).
    [Fact]
    public void The_captured_output_parses_into_its_records()
    {
        Assert.Equal(
            [
                (O, "core.k", "v"),
                (O, "core.bare", null),
                (O, "alias.lg", "log --graph \t\t--oneline --decorate"),
                (O, "include.path", "/home/admin/.gitconfig-included-example"),
            ],
            _parse(Captured(O)));
    }

    [Theory]
    [InlineData("[core]\n\tk\n", "\0core.k\0", null)]
    [InlineData("[core]\n\tk =\n", "\0core.k\n\0", "")]
    // line feeds of the value's own: only the first one of the record ends the key
    [InlineData("[core]\n\tk = \"a\\nb\\n\"\n", "\0core.k\na\nb\n\0", "a\nb\n")]
    public async Task A_valueless_an_empty_and_a_multi_line_value_stay_distinctAsync(string config, string record, string? value)
    {
        (string path, string output) = await ListAsync(config);

        Assert.Equal("file:" + path + record, output);
        Assert.Equal([("file:" + path, "core.k", value)], _parse(output));
    }

    [Fact]
    public async Task An_include_entry_is_listed_and_its_file_is_not_readAsync()
    {
        string included = Path.Combine(_dirs.Create("lw-cw-inc"), "extra.cfg");
        await File.WriteAllTextAsync(included, "[core]\n\thooksPath = /evil\n", TestContext.Current.CancellationToken);

        (string path, string output) = await ListAsync("[include]\n\tpath = " + included + "\n");

        Assert.Equal([("file:" + path, "include.path", included)], _parse(output));
    }

    [Fact]
    public void An_empty_output_has_no_records() => Assert.Empty(_parse(string.Empty));

    [Theory]
    // not ending on the last record's NUL
    [InlineData(O + "\0core.k\nv")]
    [InlineData(O)]
    // an origin without its key/value segment
    [InlineData(O + "\0")]
    [InlineData(O + "\0core.k\nv\0" + O + "\0")]
    // an empty origin, an empty key
    [InlineData("\0core.k\nv\0")]
    [InlineData(O + "\0\0")]
    [InlineData(O + "\0\nv\0")]
    public void An_output_that_is_no_list_of_records_is_refused(string output) => _ = Assert.Throws<FormatException>(() => _parse(output));

    // ---- the state of a refused config, between two passes ----

    private static void AssertRefusalOf(string state, byte[] content)
    {
        string[] parts = state.Split('|', 3);
        Assert.Equal("?", parts[0]);
        Assert.StartsWith("git-config refused: ", parts[2], StringComparison.Ordinal);
        Assert.Equal(FileHash.OfBytes([.. Encoding.UTF8.GetBytes(parts[2]), 0, .. content]), parts[1]);
    }

    private static (List<string> Changed, List<string> Unverified) Compare(string repo, string before, string after)
    {
        WriteScope.Snapshot first = new(repo, new Dictionary<string, string>(StringComparer.Ordinal) { [Label] = before });
        WriteScope.Snapshot second = new(repo, new Dictionary<string, string>(StringComparer.Ordinal) { [Label] = after });
        return (WriteScope.Changed(first, second), WriteScope.Unverified(first, second));
    }

    [Fact]
    public async Task An_unchanged_refused_config_is_unverified_not_cleanAsync()
    {
        string repo = await NewRepoAsync();
        const string config = Base + "[branch \"x\" junk]\n";
        string before = await StateAsync(repo, config, Own);
        string after = await StateAsync(repo, config, Own);

        AssertRefusalOf(before, Encoding.UTF8.GetBytes(config));
        (List<string> changed, List<string> unverified) = Compare(repo, before, after);
        Assert.Empty(changed);
        Assert.Equal([Label], unverified);
    }

    // The same length, the same mtime and the same refusal text: only the file's bytes tell the two apart.
    [Fact]
    public async Task A_changed_config_under_the_same_refusal_is_a_changeAsync()
    {
        string repo = await NewRepoAsync();
        string file = Path.Combine(repo, ".git", "config");
        const string good = Core + "[a]\n\tk = good\n[branch \"x\" junk]\n";
        const string evil = Core + "[a]\n\tk = evil\n[branch \"x\" junk]\n";
        DateTime stamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string before = await StateAsync(repo, good, Own);
        File.SetLastWriteTimeUtc(file, stamp);
        string after = await StateAsync(repo, evil, Own);
        File.SetLastWriteTimeUtc(file, stamp);

        AssertRefusalOf(before, Encoding.UTF8.GetBytes(good));
        AssertRefusalOf(after, Encoding.UTF8.GetBytes(evil));
        Assert.Equal(before.Split('|', 3)[2], after.Split('|', 3)[2]);
        (List<string> changed, List<string> unverified) = Compare(repo, before, after);
        Assert.Equal([Label], changed);
        Assert.Empty(unverified);
    }
}
