// Spec Z70-Z74 (#325, D36): the review policy doing — the launcher's half of the review chain. Z70: a change's
// class is the union of three sources, any one of which is enough — the task's labels (mapped back to classes
// through the files backlog's labels.json, inverted), a `class:` line in the task file, and the run's own delta
// paths against the effective `review.classes` globs (WriteScope's glob reader, the slice-4 changed-set read for
// the delta). The operator's machine-wide minimum classes are always required; a repository answering one with
// none refuses at the read (RepoConfig.ValidateReview), and the operator's override fixes a repository's globs by
// lookup. Z71: a review ends with a findings section the launcher reads strictly — `## Findings`, then one line
// per finding, `- MAJOR <path>:<line>: <text>` or `- minor <path>:<line>: <text>`; a section that cannot be read
// counts as no review. The rounds of a review chain are counted from the runs ledger (the review rows whose
// `review_of` names a run of the reviewed run's ancestry); past `review.rounds.major` the verdict says the chain
// stopped. Z72: minors are filed, not re-reviewed — each becomes a task of class `minor` in the backlog source
// (the files provider); with no source the verdict keeps them and says `minors: not filed`. The verdict's line is
// what the review launch's result block, summary and wake carry (`review: missing`, `review: major-open`, Z74) and
// what `pr-check` (Z73) checks per required class.

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal static partial class ReviewPolicy
{
    /// <summary>
    /// One finding of a review's findings section: its severity (MAJOR or minor), its file:line and its text.
    /// </summary>
    internal sealed record Finding(string Severity, string Path, int Line, string Text);

    private static readonly Dictionary<string, string> _emptyMap = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^class:\s*(?<list>.+)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClassLine();

    [GeneratedRegex(@"^labels:\s*(?<list>.+)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LabelsLine();

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,64}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClassToken();

    [GeneratedRegex(@"^-\s+(?<severity>MAJOR|minor)\s+(?<path>[^:\s]+):(?<line>[0-9]+):\s*(?<text>\S.*)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FindingLine();

    /// <summary>
    /// Z71: the findings section of a review's report, read strictly. A <c>## Findings</c> heading opens it; the
    /// next heading or the end of the report closes it; between them only blank lines and finding lines may stand.
    /// Anything else — a missing section, prose, a shape that does not parse, a line number of 0 — is a review the
    /// launcher cannot read: null, and the verdict is <c>missing</c> (Z74's word for no review).
    /// </summary>
    internal static IReadOnlyList<Finding>? ReadFindings(string report)
    {
        List<string> lines = [.. report.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')];
        int start = lines.FindIndex(l => l.TrimEnd() is "## Findings");
        if (start < 0)
        {
            return null;
        }

        List<Finding> findings = [];
        for (int i = start + 1; i < lines.Count; i++)
        {
            string line = lines[i];
            if (line.StartsWith('#'))
            {
                break;
            }

            if (line.TrimEnd().Length is 0)
            {
                continue;
            }

            Match m = FindingLine().Match(line);
            if (!m.Success)
            {
                return null;
            }

            int line_ = int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture);
            if (line_ is 0)
            {
                return null;
            }

            findings.Add(new Finding(m.Groups["severity"].Value, m.Groups["path"].Value, line_, m.Groups["text"].Value.TrimEnd()));
        }

        return findings;
    }

    /// <summary>
    /// Z70: the change's required classes — the union of the three sources over <paramref name="taskText"/> (a
    /// <c>class:</c> line and the task's labels, the latter mapped through the repository's label map) and
    /// <paramref name="deltaPaths"/> (the classes whose effective globs match any path), plus the operator's
    /// machine-wide minimum classes, which are always required. A repository's class with no globs is required by
    /// the task sources alone (any one source is enough); a delta of null (no change set could be read) contributes
    /// nothing from the paths — never a guess.
    /// </summary>
    internal static IReadOnlyList<string> RequiredClasses(RepoConfig config, string? taskText, IReadOnlyList<string>? deltaPaths)
    {
        SortedSet<string> classes = new(StringComparer.Ordinal);
        foreach (string cls in config.MinimumClasses())
        {
            _ = classes.Add(cls);
        }

        foreach (string cls in TaskClasses(taskText, LabelMap(config)))
        {
            _ = classes.Add(cls);
        }

        if (deltaPaths is not null)
        {
            foreach ((string cls, IReadOnlyList<string> globs) in config.ReviewClasses())
            {
                if (globs.Count > 0 && deltaPaths.Any(path => globs.Any(glob => WriteScope.BuildGlobRegex(glob).IsMatch(path))))
                {
                    _ = classes.Add(cls);
                }
            }
        }

        return [.. classes];
    }

    /// <summary>
    /// The classes a task's own text names: every <c>class:</c> line's comma-separated tokens, and the
    /// <c>labels:</c> line's tokens mapped back to classes through the repository's label map (a label that maps to
    /// nothing contributes nothing; the <c>class:</c> line is the direct spelling).
    /// </summary>
    internal static IReadOnlyList<string> TaskClasses(string? taskText, IReadOnlyDictionary<string, string> labelToClass)
    {
        if (taskText is null)
        {
            return [];
        }

        SortedSet<string> classes = new(StringComparer.Ordinal);
        foreach (string raw in taskText.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            Match classLine = ClassLine().Match(line);
            Match labelsLine = LabelsLine().Match(line);
            bool byLabel;
            Match hit;
            if (classLine.Success)
            {
                hit = classLine;
                byLabel = false;
            }
            else if (labelsLine.Success)
            {
                hit = labelsLine;
                byLabel = true;
            }
            else
            {
                continue;
            }

            foreach (string token in hit.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string? cls;
                if (byLabel)
                {
                    cls = labelToClass.GetValueOrDefault(token);
                }
                else
                {
                    cls = ClassToken().IsMatch(token) ? token : null;
                }

                if (cls is not null)
                {
                    _ = classes.Add(cls);
                }
            }
        }

        return [.. classes];
    }

    /// <summary>
    /// The label-to-class map the task labels' source reads: the files backlog's labels.json (Z23) inverted. A
    /// repository that does not file through <c>files</c> has no map (the labels source contributes nothing); a
    /// labels.json that is there but does not read refuses (a narrow that silently passes would lie), and a label
    /// two classes map refuses too — an ambiguous label could carry the wrong class into the union.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> LabelMap(RepoConfig config)
    {
        if (config.Repo.Backlog?.Provider is not Backlog.FilesProvider)
        {
            return _emptyMap;
        }

        FilesBacklog files = (FilesBacklog)Backlog.For(config);
        Dictionary<string, string> inverted = new(StringComparer.Ordinal);
        foreach ((string cls, string label) in files.ReadLabels().OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            _ = inverted.TryAdd(label, cls) ? 0 : throw new LaunchException(
                $"{ContextLine.Escape(Path.Combine(files.Root, FilesBacklog.LabelsFile))}: the label \"{ContextLine.Escape(label)}\" maps two classes (\"{ContextLine.Escape(inverted[label])}\" and \"{ContextLine.Escape(cls)}\"); the task labels' source cannot tell them apart");
        }

        return inverted;
    }

    /// <summary>
    /// Z71: the round of a review launch — the review rows of the runs ledger whose <c>review_of</c> names a run of
    /// the reviewed run's ancestry (the reviewed run itself and everything it continued, followed through
    /// <c>continuesFrom</c>), plus this one. Past <paramref name="limit"/> the chain is exhausted. A link that is not
    /// in this ledger is a note on the verdict, not a lower count presented as whole.
    /// </summary>
    internal static async Task<(int Round, bool Exhausted, string? Note)> RoundsAsync(string? runsJsonl, string reviewedRunId, int limit)
    {
        List<JsonObject> rows = [];
        if (runsJsonl is not null && File.Exists(runsJsonl))
        {
            foreach (string line in await File.ReadAllLinesAsync(runsJsonl, Json.Utf8, CancellationToken.None).ConfigureAwait(false))
            {
                if (Json.TryParseObject(line) is { } row)
                {
                    rows.Add(row);
                }
            }
        }

        Dictionary<string, JsonObject> byId = new(StringComparer.Ordinal);
        foreach (JsonObject row in rows)
        {
            if (Json.Str(row, "run_dir") is { } dir)
            {
                byId[ContinueFrom.RunOf(dir)] = row;
            }
        }

        HashSet<string> ancestry = new(StringComparer.Ordinal) { reviewedRunId };
        Queue<string> frontier = new();
        frontier.Enqueue(reviewedRunId);
        string? unresolved = null;
        while (frontier.TryDequeue(out string? id))
        {
            if (!byId.TryGetValue(id, out JsonObject? row))
            {
                unresolved ??= id == reviewedRunId ? null : id;
                continue;
            }

            if (Json.Str(row, "continuesFrom") is { } prev && ancestry.Add(prev))
            {
                frontier.Enqueue(prev);
            }
        }

        int count = rows.Count(row => Json.Str(row, "role") is "review" && Json.Str(row, "review_of") is { } reviewed && ancestry.Contains(reviewed));
        int round = count + 1;
        string? note = unresolved is null ? null
            : $"the chain's run {unresolved} is not in this runs root; the round count may be low";
        return (round, round > limit, note);
    }

    /// <summary>
    /// The review policy's verdict over one review launch: the strict read of its findings (Z71), the classes the
    /// change carried (Z70), the minors' fate (Z72 — <paramref name="MinorsState"/> names it: filed, not filed, or
    /// null when there were none) and the rounds accounting (Z71). The verdict is <c>clean</c> (readable findings,
    /// no MAJOR), <c>major-open</c> (a MAJOR stands — the fix-and-follow-up chain's word) or <c>missing</c>
    /// (findings the launcher cannot read count as no review).
    /// </summary>
    internal sealed record Outcome(string Verdict, string? Note, IReadOnlyList<Finding> Majors, IReadOnlyList<Finding> Minors,
        IReadOnlyList<string> Classes, int Round, int Limit, string? MinorsState, IReadOnlyList<string> MinorsFiled, bool Exhausted)
    {
        /// <summary>
        /// The line the result block and the wake carry (Z74): the verdict and the counts, never a finding's text —
        /// the report and summary.json hold those.
        /// </summary>
        internal string Line()
        {
            if (Verdict is "missing")
            {
                return $"missing ({Note ?? "the findings section could not be read"})";
            }

            string stopped = Verdict is "major-open" && Exhausted ? "; stopped: review.rounds.major reached" : string.Empty;
            return $"{Verdict} (majors {Majors.Count.ToString(CultureInfo.InvariantCulture)}, {MinorsText()}; rounds {Round.ToString(CultureInfo.InvariantCulture)} of {Limit.ToString(CultureInfo.InvariantCulture)}{stopped})";
        }

        private string MinorsText() => Minors.Count is 0 ? "minors 0" : $"minors {Minors.Count.ToString(CultureInfo.InvariantCulture)}, {MinorsState ?? "not filed"}";

        internal JsonObject ToJson()
        {
            JsonObject doc = new()
            {
                ["verdict"] = Verdict,
                ["majors"] = Majors.Count,
                ["minors"] = Minors.Count,
                ["classes"] = new JsonArray([.. Classes.Select(c => (JsonNode)c)]),
                ["round"] = Round,
                ["rounds_major"] = Limit,
            };
            if (Minors.Count > 0)
            {
                doc["minors_state"] = MinorsState ?? "not filed";
            }

            if (MinorsFiled.Count > 0)
            {
                doc["minors_filed"] = new JsonArray([.. MinorsFiled.Select(id => (JsonNode)id)]);
            }

            if (Exhausted)
            {
                doc["rounds_exhausted"] = true;
            }

            if (Note is { } note)
            {
                doc["note"] = note;
            }

            return doc;
        }
    }
}
