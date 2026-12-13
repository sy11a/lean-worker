// Spec Z22, Z23, Z24, D27, D31 (slice 6, the forge half of the backlog source): the `github` adapter behind
// the seam IBacklog. Every call goes through `gh` by argv (ArgumentList, no shell), under the operator's own
// login — no token, no identity is passed; gh authenticates as it does for the operator. The executable is
// resolved exactly as WakeRelayPath resolves msg-relay (Z22): PATH's absolute entries only, the real path
// (every symlink resolved) a regular executable outside the repository, refuse-closed when none qualifies.
// The coordinates (owner/name) come from the operator's registry entry (D27's registered class): Backlog.For
// refuses closed when the entry is missing or ambiguous and when the config's target is not the entry's — a
// forge's coordinates are free to READ and registered to WRITE (Z24). The filing carries the triage class's
// mapped label (backlog.labels, Z23) in the issue's title; a class with no mapping is filed with the class in
// the title; the finding's own text travels in the body, over stdin, never on a command line (Z25). The
// closing on merge reads the forge's own merge state through the same discipline and closes only when the
// forge says the change merged — the closure is the forge's act, never the launcher's guess (D36's spirit);
// a merge state that cannot be read refuses, never guesses.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal sealed partial class GithubForge : IBacklog
{
    /// <summary>
    /// The executable the adapter resolves on PATH (its bare name, never run as one — Z22's resolution law).
    /// </summary>
    public const string Command = "gh";

    private const int TimeoutMs = 30_000;
    private const int MaxIdLength = 18;
    private const int MaxIssues = 100;

    [GeneratedRegex(@"\A(?:https?://\S+/)?(?:(?:issues|pull)/)?(?<number>[0-9]+)\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex IssueId();

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,64}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScopeToken();

    /// <summary>
    /// How one call of the forge ended: its exit code and streams. A non-zero exit, a stream that cannot be
    /// read or a time limit is an unreadable answer — the caller refuses, never guesses.
    /// </summary>
    internal sealed record Answer(int Exit, string StdOut, string StdErr);

    /// <summary>
    /// One call of the forge: the full argv (the resolved executable first, then the arguments — no shell),
    /// the text handed over stdin (null: none — Z25 keeps the task text off the command line), and the
    /// answer. The seam the contract tests stand a stub forge on, as IWakeRelay stands in for msg-relay.
    /// </summary>
    internal delegate Task<Answer> Call(IReadOnlyList<string> argv, string? stdin);

    private static readonly Dictionary<string, string> _noLabels = new(StringComparer.Ordinal);

    private readonly Call _call;

    /// <summary>
    /// The forge over <paramref name="target"/> (<c>owner/name</c>, the registry entry's write target), filing
    /// with <paramref name="labels"/> (the repository's <c>backlog.labels</c> class-to-label map, Z23), reading
    /// the change's branch from <paramref name="repoRoot"/> (the launcher's own git), calling
    /// <paramref name="gh"/> — the path <see cref="WakeRelayPath.FindCommand"/> resolved (null runner: the real
    /// one, by argv with a time limit).
    /// </summary>
    public GithubForge(string gh, string target, IReadOnlyDictionary<string, string>? labels, string repoRoot, Call? call = null)
    {
        Gh = gh;
        Target = target;
        Labels = labels ?? _noLabels;
        RepoRoot = repoRoot;
        _call = call ?? RunAsync;
    }

    /// <summary>
    /// The resolved gh (an absolute path outside the repository; Z22).
    /// </summary>
    public string Gh { get; }

    /// <summary>
    /// The write target the registry entry approves (<c>owner/name</c>; Z24).
    /// </summary>
    public string Target { get; }

    /// <summary>
    /// The repository's class-to-label map (Z23); absent, empty — every class files with the class.
    /// </summary>
    public IReadOnlyDictionary<string, string> Labels { get; }

    /// <summary>
    /// The repository root the link's branch is read from (the launcher's own git).
    /// </summary>
    public string RepoRoot { get; }

    /// <summary>
    /// Read (Z20): the task id — an issue number — to its text (the issue's body, the worker's input), its
    /// triage class (the body's <c>class:</c> line and the labels mapped back through the repository's label
    /// map; one distinct class, else null — never a guess between several), the labels it carries and the
    /// scope it declares (a <c>scope:</c> line). An answer that does not read refuses (exit 2).
    /// </summary>
    public async Task<BacklogTask> ReadAsync(string id)
    {
        string number = TaskId(id);
        Answer answer = await _call([Gh, "issue", "view", number, "--repo", Target, "--json", "number,title,body,labels"], stdin: null).ConfigureAwait(false);
        _ = answer.Exit is 0 ? 0 : throw Unreadable($"backlog read: the forge did not answer for task {ContextLine.Escape(number)}", answer);
        JsonObject issue = Parse(answer, $"backlog read: the forge's answer for task {ContextLine.Escape(number)} does not read");
        long viewed = Json.Num(issue["number"]);
        _ = viewed.ToString(CultureInfo.InvariantCulture) == number
            ? 0
            : throw new LaunchException($"backlog read: the forge answered for issue {viewed.ToString(CultureInfo.InvariantCulture)}, not {ContextLine.Escape(number)}");
        _ = Json.Str(issue, "title") is { Length: > 0 } ? 0 : throw Unreadable($"backlog read: the forge gave no title for task {ContextLine.Escape(number)}", answer);
        string body = Json.Str(issue, "body") ?? string.Empty;
        List<string> labels = IssueLabels(issue, answer);
        return new BacklogTask(number, body, ClassOf(body, labels), labels, ScopeOf(body));
    }

    /// <summary>
    /// File (Z20, Z23): the finding to a new task of its triage class. The issue's title carries the class's
    /// mapped label, the class itself when the repository maps none (Z23's letter: the class in the title);
    /// the finding's own text — title line, body, the <c>class:</c> line and the mapped <c>labels:</c> line —
    /// travels in the issue body over stdin, never on a command line (Z25). Returns the new task's id; an
    /// answer that does not read refuses.
    /// </summary>
    public async Task<string> FileAsync(BacklogFinding finding)
    {
        _ = finding.Class.Length is 0 ? throw new LaunchException("a finding needs a triage class") : 0;
        _ = finding.Title.Length is 0 ? throw new LaunchException($"a finding needs a title (class {finding.Class})") : 0;
        string tag = Labels.TryGetValue(finding.Class, out string? label) ? label : finding.Class;
        bool mapped = !string.Equals(tag, finding.Class, StringComparison.Ordinal);
        string body = (finding.Title + "\n\n" + finding.Body
            + "\n\nclass: " + finding.Class + "\n" + (mapped ? "labels: " + tag + "\n" : string.Empty)).TrimEnd() + "\n";
        Answer answer = await _call([Gh, "issue", "create", "--repo", Target, "--title", "[" + tag + "] task", "--body-file", "-"], body).ConfigureAwait(false);
        _ = answer.Exit is 0 ? 0 : throw Unreadable($"backlog file: the forge did not file the finding (class {finding.Class})", answer);
        string filed = answer.StdOut.Trim();
        return IssueId().Match(filed) is { Success: true } match
            ? match.Groups["number"].Value
            : throw Unreadable($"backlog file: the forge's answer names no task (\"{ContextLine.Escape(filed)}\")", answer);
    }

    /// <summary>
    /// Link (Z20): the change to the task — the comment (over stdin, Z25), and the closing on merge: the
    /// forge's own merge state for the repository's current branch is read through the same discipline and
    /// the task is closed only when it says MERGED (D36: the closure is the forge's act, never the launcher's
    /// guess). A state that cannot be read refuses (exit 2), never guesses.
    /// </summary>
    public async Task LinkAsync(string id, BacklogLink link) => await MergeLinkAsync(id, link).ConfigureAwait(false);

    /// <summary>
    /// The link's doing, as the verb reports it (the seam's <see cref="LinkAsync"/> discards this): what was
    /// commented, and whether the forge closed the task or the merge state said not yet.
    /// </summary>
    internal async Task<string> MergeLinkAsync(string id, BacklogLink link)
    {
        string number = TaskId(id);
        bool close = link.CloseOnMerge is true;
        string? comment = link.Comment;
        _ = comment is { Length: > 0 } || close
            ? 0
            : throw new LaunchException($"backlog link: the link needs a comment on stdin or the closing on merge (--close-on-merge); task {ContextLine.Escape(number)} got neither");
        List<string> done = [];
        if (comment is { Length: > 0 })
        {
            Answer posted = await _call([Gh, "issue", "comment", number, "--repo", Target, "--body-file", "-"], comment).ConfigureAwait(false);
            _ = posted.Exit is 0 ? 0 : throw Unreadable($"backlog link: the forge did not take the comment for task {ContextLine.Escape(number)}", posted);
            done.Add("commented");
        }

        if (!close)
        {
            return string.Join(", ", done);
        }

        string? branch = (await Git.RunAsync(RepoRoot, "branch", "--show-current").ConfigureAwait(false))?.Trim();
        _ = branch is { Length: > 0 } ? 0 : throw new LaunchException($"backlog link: the merge state cannot be read: git names no current branch in {ContextLine.Escape(RepoRoot)}");
        Answer change = await _call([Gh, "pr", "view", branch, "--repo", Target, "--json", "state"], stdin: null).ConfigureAwait(false);
        _ = change.Exit is 0 ? 0 : throw Unreadable($"backlog link: the forge's merge state for {ContextLine.Escape(branch)} did not read", change);
        JsonObject doc = Parse(change, $"backlog link: the forge's merge state for {ContextLine.Escape(branch)} does not read");
        string state = Json.Str(doc, "state") ?? throw Unreadable($"backlog link: the forge's merge state for {ContextLine.Escape(branch)} names no state", change);
        if (state is not "MERGED")
        {
            done.Add($"not closed (merge state {state}; the forge closes when it merges)");
            return string.Join(", ", done);
        }

        Answer closed = await _call([Gh, "issue", "close", number, "--repo", Target], stdin: null).ConfigureAwait(false);
        _ = closed.Exit is 0 ? 0 : throw Unreadable($"backlog link: the forge did not close task {ContextLine.Escape(number)}", closed);
        done.Add($"closed on merge of {ContextLine.Escape(branch)}");
        return string.Join(", ", done);
    }

    /// <summary>
    /// The next task of <c>backlog next</c>: the forge's open issues, the smallest number first (the oldest
    /// open task); null when the forge has none. An answer that does not read refuses.
    /// </summary>
    internal async Task<(string Id, string Title)?> NextAsync()
    {
        Answer answer = await _call([Gh, "issue", "list", "--repo", Target, "--state", "open", "--limit", MaxIssues.ToString(CultureInfo.InvariantCulture), "--json", "number,title"], stdin: null).ConfigureAwait(false);
        _ = answer.Exit is 0 ? 0 : throw Unreadable("backlog next: the forge did not list its tasks", answer);
        if (JsonNode.Parse(answer.StdOut) is not JsonArray issues)
        {
            throw Unreadable("backlog next: the forge's list does not read", answer);
        }

        List<(long Number, string Title)> open = [];
        foreach (JsonNode? node in issues)
        {
            // Refuse-closed: a row that does not fully read is an unreadable answer, never a task silently dropped.
            if (node is not JsonObject issue || Json.Num(issue["number"]) <= 0 || Json.Str(issue, "title") is not { Length: > 0 } title)
            {
                throw Unreadable("backlog next: the forge's list names a task that does not read", answer);
            }

            open.Add((Json.Num(issue["number"]), title));
        }

        (long Number, string Title)? next = open.OrderBy(openTask => openTask.Number).Select(openTask => ((long Number, string Title)?)(openTask.Number, openTask.Title)).FirstOrDefault();
        return next is { } found ? (found.Number.ToString(CultureInfo.InvariantCulture), found.Title) : null;
    }

    /// <summary>
    /// The task id on the verb's command line: an issue number, an optional <c>#</c> before it. Anything else
    /// refuses — a task id is never handed to argv unchecked.
    /// </summary>
    private static string TaskId(string id)
    {
        string number = id.StartsWith('#') ? id[1..] : id;
        return number.Length is > 0 and <= MaxIdLength && number.All(digit => char.IsAsciiDigit(digit))
            ? number
            : throw new LaunchException($"backlog task \"{ContextLine.Escape(id)}\" is not a forge task id (an issue number)");
    }

    private static JsonObject Parse(Answer answer, string what) =>
        Json.TryParseObject(answer.StdOut) ?? throw Unreadable(what, answer);

    private static List<string> IssueLabels(JsonObject issue, Answer answer)
    {
        if (issue["labels"] is not JsonArray array)
        {
            throw Unreadable("backlog read: the forge's answer names no labels", answer);
        }

        List<string> names = [];
        foreach (JsonNode? node in array)
        {
            string? name = node switch
            {
                JsonValue value when value.TryGetValue(out string? text) => text,
                JsonObject label => Json.Str(label, "name"),
                _ => null,
            };
            if (name is { Length: > 0 })
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// The task's triage class: the body's <c>class:</c> and <c>labels:</c> lines (the one parser of Z70's
    /// task sources, <see cref="ReviewPolicy.TaskClasses"/>), the labels the forge carries mapped back through
    /// the repository's label map. One distinct class says it; several or none stay null — never a guess
    /// between several.
    /// </summary>
    private string? ClassOf(string body, IReadOnlyList<string> labels)
    {
        Dictionary<string, string> inverted = new(StringComparer.Ordinal);
        foreach ((string cls, string label) in Labels)
        {
            _ = inverted.TryAdd(label, cls);
        }

        SortedSet<string> classes = new([.. ReviewPolicy.TaskClasses(body, inverted)], StringComparer.Ordinal);
        foreach (string label in labels)
        {
            if (inverted.TryGetValue(label, out string? cls))
            {
                _ = classes.Add(cls);
            }
        }

        return classes.Count is 1 ? classes.Min : null;
    }

    /// <summary>
    /// The scope the task declares (Z30's "the scope the adapter read"): a <c>scope:</c> line's token, or null.
    /// </summary>
    private static string? ScopeOf(string body)
    {
        foreach (string raw in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("scope:", StringComparison.Ordinal) && line["scope:".Length..].Trim() is { Length: > 0 } token && ScopeToken().IsMatch(token))
            {
                return token;
            }
        }

        return null;
    }

    private static LaunchException Unreadable(string what, Answer answer)
    {
        string detail = answer.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        return new LaunchException(detail.Length > 0 ? $"{what}: {ContextLine.Escape(detail)}" : $"{what} (gh exited {answer.Exit.ToString(CultureInfo.InvariantCulture)})");
    }

    /// <summary>
    /// The real runner: the resolved absolute path, the arguments on ArgumentList — no shell ever — the
    /// operator's own environment (its gh login is the operator's), a time limit; the call that does not
    /// finish is killed and its answer is an unreadable one.
    /// </summary>
    private static async Task<Answer> RunAsync(IReadOnlyList<string> argv, string? stdin)
    {
        Process process;
        try
        {
            process = ProcessRun.Start(argv, redirectStdin: stdin is not null) ?? throw Unstartable();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new LaunchException($"the forge call could not start {ContextLine.Escape(argv[0])}: {ContextLine.Escape(ex.Message)}");
        }

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            process.StandardInput.Close();
        }

        if (!process.WaitForExit(TimeoutMs))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone, or it could not be killed: either way the forge did not answer in time.
            }

            return new Answer(-1, string.Empty, $"the call did not finish in {TimeoutMs.ToString(CultureInfo.InvariantCulture)} ms");
        }

        return new Answer(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));

        static LaunchException Unstartable() => new("the forge call could not start");
    }
}
