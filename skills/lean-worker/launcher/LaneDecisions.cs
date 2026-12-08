// The decisions queue of `status --lanes --decisions` (issue #344): per repository with a usable
// root, its open needs-decision issues as `gh issue list` reports them, oldest first,
// triage:operator pinned first. A repository gh cannot serve (gh missing, no repository remote, a
// failed call, no answer in time) degrades to one "gh unavailable" note, never an error.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class LaneDecisions
{
    /// <summary>
    /// The one note a repository gets when gh cannot be asked or does not answer usefully.
    /// </summary>
    public const string Unavailable = "gh unavailable";

    private const int TimeoutMs = 15_000;

    private static readonly string[] _arguments =
    [
        "issue", "list", "--state", "open", "--label", "needs-decision", "--limit", "200", "--json", "number,title,labels,createdAt",
    ];

    /// <summary>
    /// One call per repository root, in the order given; a root that is no directory degrades too.
    /// </summary>
    public static async Task<List<LaneDecision>> OfAsync(IEnumerable<string> repoRoots)
    {
        List<LaneDecision> decisions = [];
        HashSet<string> done = new(StringComparer.Ordinal);
        foreach (string root in repoRoots)
        {
            if (!done.Add(root) || !Directory.Exists(root))
            {
                continue;
            }

            (List<LaneIssue>? issues, string? note) = await IssuesAsync(root).ConfigureAwait(false);
            decisions.Add(new LaneDecision(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), issues, note));
        }

        return decisions;
    }

    private static async Task<(List<LaneIssue>? Issues, string? Note)> IssuesAsync(string repoRoot)
    {
        ProcessStartInfo psi = new("gh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repoRoot,
        };
        foreach (string argument in _arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        Process? process = Start(psi);
        if (process is null)
        {
            return (null, Unavailable);
        }

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
        if (!process.WaitForExit(TimeoutMs))
        {
            Kill(process);
            return (null, Unavailable);
        }

        return process.ExitCode is 0 ? Parse(await stdout.ConfigureAwait(false)) : (null, Unavailable);
    }

    /// <summary>
    /// Starts gh; null when it cannot be started at all (not installed).
    /// </summary>
    private static Process? Start(ProcessStartInfo psi)
    {
        try
        {
            return Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or it could not be killed: either way gh did not answer in time.
        }
    }

    private static (List<LaneIssue>? Issues, string? Note) Parse(string stdout)
    {
        try
        {
            if (JsonNode.Parse(stdout) is not JsonArray array)
            {
                return (null, Unavailable);
            }

            List<LaneIssue> issues = [];
            foreach (JsonNode? node in array)
            {
                Issue(node, issues);
            }

            issues.Sort((x, y) => Compare(x, y));
            return (issues, null);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, Unavailable);
        }
    }

    /// <summary>
    /// Adds the issue one array element describes (its number and title are required).
    /// </summary>
    private static void Issue(JsonNode? node, List<LaneIssue> issues)
    {
        if (node is not JsonObject issue)
        {
            return;
        }

        long number = Json.Num(issue["number"]);
        if (number <= 0 || Json.Str(issue, "title") is not { } title)
        {
            return;
        }

        issues.Add(new LaneIssue(number, title, Time(Json.Str(issue, "createdAt")), Triage(issue)));
    }

    /// <summary>
    /// A time as gh writes it (an RFC 3339 stamp); null when it is not one.
    /// </summary>
    private static DateTimeOffset? Time(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at) ? at : null;

    /// <summary>
    /// The issue's triage label: the first triage: label on it, or null.
    /// </summary>
    private static string? Triage(JsonObject issue)
    {
        if (issue["labels"] is not JsonArray labels)
        {
            return null;
        }

        foreach (JsonNode? node in labels)
        {
            if (Name(node) is { Length: > 0 } name && name.StartsWith("triage:", StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// One label as `gh` writes it: a name string, or an object with a name field.
    /// </summary>
    private static string? Name(JsonNode? node)
    {
        return node switch
        {
            JsonValue value when value.TryGetValue(out string? text) => text,
            JsonObject label => Json.Str(label, "name"),
            _ => null,
        };
    }

    /// <summary>
    /// triage:operator pinned first, then oldest first (an issue without a time counts as newest).
    /// </summary>
    private static int Compare(LaneIssue x, LaneIssue y)
    {
        bool xPinned = x.Triage is "triage:operator";
        bool yPinned = y.Triage is "triage:operator";
        if (xPinned != yPinned)
        {
            return xPinned ? -1 : 1;
        }

        return (x.CreatedAt ?? DateTimeOffset.MaxValue).CompareTo(y.CreatedAt ?? DateTimeOffset.MaxValue);
    }
}
