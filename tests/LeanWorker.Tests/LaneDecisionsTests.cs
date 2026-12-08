using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The decisions queue of `status --lanes --decisions` (#344) against a stub <c>gh</c> that is the only thing on the
/// front of PATH: it records its arguments in its working directory, prints that directory's <c>gh.out</c> and exits
/// with its <c>gh.exit</c>. The real gh is never asked. PATH is process state, hence the collection.
/// </summary>
[Collection("launcher-process-state")]
public sealed class LaneDecisionsTests : IDisposable
{
    private const string Script = """
        #!/bin/sh
        printf '%s\n' "$@" > gh.args
        [ -f gh.out ] && cat gh.out
        [ -f gh.exit ] && exit "$(cat gh.exit)"
        exit 0
        """;

    private readonly TempDirs _dirs = new();
    private readonly EnvScope _path;

    public LaneDecisionsTests()
    {
        string bin = _dirs.Create("lw-gh-bin");
        Stub(bin);
        _path = new EnvScope(("PATH", bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")));
    }

    public void Dispose()
    {
        _path.Dispose();
        _dirs.Dispose();
    }

    private static void Stub(string bin)
    {
        string gh = Path.Combine(bin, "gh");
        File.WriteAllText(gh, Script.ReplaceLineEndings("\n") + "\n");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string[] Keys(JsonObject o) => [.. o.Select(p => p.Key)];

    private string Repo(string? stdout, int exit = 0)
    {
        string root = _dirs.Create("lw-gh-repo");
        Answer(root, stdout, exit);
        return root;
    }

    private static void Answer(string root, string? stdout, int exit = 0)
    {
        if (stdout is not null)
        {
            File.WriteAllText(Path.Combine(root, "gh.out"), stdout);
        }

        File.WriteAllText(Path.Combine(root, "gh.exit"), exit.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string Issue(int number, string? created, params string[] labels)
    {
        JsonObject issue = new()
        {
            ["number"] = number,
            ["title"] = "issue " + number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["createdAt"] = created,
            ["labels"] = new JsonArray([.. labels.Select(l => (JsonNode?)new JsonObject { ["name"] = l })]),
        };
        return issue.ToJsonString();
    }

    private static async Task<LaneDecision> OneAsync(string root) => Assert.Single(await LaneDecisions.OfAsync([root]));

    private static void Degraded(LaneDecision decision)
    {
        Assert.Equal("gh unavailable", decision.Note);
        Assert.Null(decision.Issues);
    }

    [Fact]
    public async Task Gh_is_asked_once_per_repository_in_its_root_for_the_open_decisionsAsync()
    {
        string root = Repo("[]");

        LaneDecision decision = Assert.Single(await LaneDecisions.OfAsync([root, root, Path.Combine(root, "no-such-root")]));

        Assert.Equal(Path.GetFileName(root), decision.Repo);
        Assert.Null(decision.Note);
        Assert.Empty(decision.Issues!);
        Assert.Equal(["issue", "list", "--state", "open", "--label", "needs-decision", "--limit", "200", "--json", "number,title,labels,createdAt"],
            await File.ReadAllLinesAsync(Path.Combine(root, "gh.args"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("[]", 1)]
    [InlineData("", 0)]
    [InlineData("not json", 0)]
    [InlineData("{\"message\":\"Bad credentials\"}", 0)]
    public async Task A_gh_that_fails_or_answers_unusably_degrades_to_the_noteAsync(string stdout, int exit) =>
        Degraded(await OneAsync(Repo(stdout, exit)));

    [Fact]
    public async Task A_gh_that_is_not_installed_degrades_to_the_noteAsync()
    {
        string root = Repo("[]");
        using EnvScope none = new(("PATH", _dirs.Create("lw-gh-none")));

        Degraded(await OneAsync(root));
        Assert.False(File.Exists(Path.Combine(root, "gh.args")));
    }

    [Fact]
    public async Task One_repository_that_degrades_leaves_the_others_answeredAsync()
    {
        string broken = Repo(stdout: null, exit: 4);
        string fine = Repo("[" + Issue(1, "2026-01-01T00:00:00Z") + "]");

        List<LaneDecision> decisions = await LaneDecisions.OfAsync([broken, fine]);

        Assert.Equal(2, decisions.Count);
        Degraded(decisions[0]);
        Assert.Equal(1, Assert.Single(decisions[1].Issues!).Number);
    }

    [Fact]
    public async Task Operator_triage_is_pinned_first_and_each_part_is_oldest_firstAsync()
    {
        string[] issues =
        [
            Issue(1, "2026-05-01T00:00:00Z", "triage:batch"),
            Issue(2, created: null),
            Issue(3, "2026-09-01T00:00:00Z", "needs-decision", "triage:operator"),
            Issue(4, "2026-01-01T00:00:00Z"),
            Issue(5, "2026-08-01T00:00:00Z", "triage:operator"),
            Issue(6, "2026-02-01T00:00:00Z", "triage:later"),
        ];

        LaneDecision decision = await OneAsync(Repo("[" + string.Join(',', issues) + "]"));

        Assert.Equal([5L, 3L, 4L, 6L, 1L, 2L], decision.Issues!.Select(i => i.Number));
        Assert.Equal("triage:operator triage:operator - triage:later triage:batch -", string.Join(' ', decision.Issues!.Select(i => i.Triage ?? "-")));
    }

    [Fact]
    public async Task Labels_may_be_names_and_an_element_without_a_number_or_title_is_left_outAsync()
    {
        const string Answered = """
            [ 7, null, {"title":"no number"}, {"number":8},
              {"number":9,"title":"kept","createdAt":"yesterday","labels":["bug","triage:first","triage:second"]} ]
            """;

        LaneIssue issue = Assert.Single((await OneAsync(Repo(Answered))).Issues!);

        Assert.Equal(new LaneIssue(9, "kept", CreatedAt: null, "triage:first"), issue);
    }

    [Fact]
    public async Task The_document_carries_the_issue_rows_per_repositoryAsync()
    {
        using LaneRig rig = await LaneRig.CreateAsync();
        Answer(rig.Main, "[" + Issue(2, "2026-02-01T00:00:00Z") + "," + Issue(3, "2026-03-01T00:00:00Z", "triage:operator") + "]");

        JsonObject doc = await rig.DocumentAsync(cwd: null, "--decisions");
        (int code, string plain) = await rig.CallAsync(cwd: null, "--lanes", "--decisions");

        JsonObject repo = Assert.Single(doc["decisions"]!.AsArray())!.AsObject();
        Assert.Equal(["repo", "issues"], Keys(repo));
        Assert.Equal("repo", (string?)repo["repo"]);
        JsonObject first = repo["issues"]![0]!.AsObject();
        Assert.Equal(["number", "title", "created_at", "triage"], Keys(first));
        Assert.Equal(3, (long)first["number"]!);
        Assert.Equal("issue 3", (string?)first["title"]);
        Assert.Equal(StatusDocs.Stamp(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)), (string?)first["created_at"]);
        Assert.Equal("triage:operator", (string?)first["triage"]);
        Assert.Null(repo["issues"]![1]!["triage"]);
        Assert.Equal(0, code);
        Assert.Contains("decisions repo: 2 open needs-decision\n  #3  2026-03-01  triage:operator  issue 3\n  #2  2026-02-01  -  issue 2\n", plain,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_gh_is_a_note_in_the_document_and_the_view_still_exits_0Async()
    {
        using LaneRig rig = await LaneRig.CreateAsync();
        Answer(rig.Main, stdout: null, exit: 1);

        JsonObject doc = await rig.DocumentAsync(cwd: null, "--decisions");
        (int code, string plain) = await rig.CallAsync(cwd: null, "--lanes", "--decisions");

        JsonObject repo = Assert.Single(doc["decisions"]!.AsArray())!.AsObject();
        Assert.Equal(["repo", "note"], Keys(repo));
        Assert.Equal("gh unavailable", (string?)repo["note"]);
        Assert.Equal(0, code);
        Assert.Contains("decisions repo: gh unavailable\n", plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_decisions_gh_is_never_askedAsync()
    {
        using LaneRig rig = await LaneRig.CreateAsync();

        JsonObject doc = await rig.DocumentAsync();

        Assert.Null(doc["decisions"]);
        Assert.False(File.Exists(Path.Combine(rig.Main, "gh.args")));
    }
}
