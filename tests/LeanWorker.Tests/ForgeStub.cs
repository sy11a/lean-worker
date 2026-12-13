using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// The stub forge of Z22's contract tests: stands on the <see cref="GithubForge.Call"/> seam (as IWakeRelay stands in for
/// msg-relay), records every call's full argv and stdin, and answers by the call's <c>gh</c> subcommand pair
/// (<c>issue view</c>, <c>issue create</c>, <c>pr view</c>, ...). A call nobody scripted fails the row loudly.
/// </summary>
internal sealed class ForgeStub
{
    public const string Gh = "/opt/stub/bin/gh";

    public const string Target = "octo/widgets";

    private readonly Dictionary<string, GithubForge.Answer> _answers = new(StringComparer.Ordinal);

    public List<(string[] Argv, string? Stdin)> Calls { get; } = [];

    public string[] Keys => [.. Calls.Select(c => c.Argv[1] + " " + c.Argv[2])];

    public ForgeStub On(string key, string stdout = "", int exit = 0, string stderr = "")
    {
        _answers[key] = new GithubForge.Answer(exit, stdout, stderr);
        return this;
    }

    public GithubForge.Call Call
    {
        get
        {
            return async (argv, stdin) =>
            {
                await Task.Yield();
                Calls.Add(([.. argv], stdin));
                string key = argv[1] + " " + argv[2];
                return _answers.TryGetValue(key, out GithubForge.Answer? answer)
                    ? answer
                    : throw new InvalidOperationException($"the stub forge has no answer for `gh {key}`");
            };
        }
    }

    public GithubForge Forge(IReadOnlyDictionary<string, string>? labels = null, string repoRoot = "/nonexistent-repo-root") =>
        new(Gh, Target, labels, repoRoot, Call);

    /// <summary>
    /// The JSON of an issue as <c>gh issue view --json number,title,body,labels</c> answers.
    /// </summary>
    public static string Issue(long number = 7, string title = "a title", string body = "", params string[] labels)
    {
        return new JsonObject
        {
            ["number"] = number,
            ["title"] = title,
            ["body"] = body,
            ["labels"] = new JsonArray([.. labels.Select(l => (JsonNode)new JsonObject { ["name"] = l })]),
        }.ToJsonString();
    }

    public static string List(params (long Number, string Title)[] issues) =>
        new JsonArray([.. issues.Select(i => (JsonNode)new JsonObject { ["number"] = i.Number, ["title"] = i.Title })]).ToJsonString();

    public static string State(string state) => new JsonObject { ["state"] = state }.ToJsonString();
}
