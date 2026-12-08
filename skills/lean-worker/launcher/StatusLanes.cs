// `status --lanes` (issue #344): the lane view, read-only, one row per lane. A lane is a checkout of
// a repository — the main tree, or one of the sibling worktrees the launcher creates under
// <parent>/.worktrees/<repo>/<name> (WorktreeRun) — with its branch, its run chain (the runs the
// run index already lists: matched by the worktree a run recorded in its status file, else, for a
// run without one, by its run dir or its owner track to the main tree), its owner (the orchestrator
// record the session-start hook wrote for the lane's track, judged live against /proc: pid with
// start ticks and boot id, plus the process's own current directory) and the repository's handoff
// claim (LaneClaims). Lanes the caller's own repository does not name come from the runs
// themselves. A run, or an index row, that no lane takes is not dropped: it is counted and shown
// as unplaced (report-only), so the awareness header cannot undercount. A successful view exits 0,
// flags included; --decisions adds the per-repository
// decisions queue (LaneDecisions) and --json turns the same rows into the document's lanes array
// (LaneJson). The view writes nothing: no restart, no enforcement, no file of its own.

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StatusLanes
{
    /// <summary>
    /// The longest value of each column the plain output prints (repo, lane, branch, runs, owner,
    /// claim, flags); a longer one is cut with a trailing <see cref="TerminalText.CutMark"/>.
    /// </summary>
    private static readonly int[] _cells = [24, 28, 24, 28, 48, 80, 120];

    private const int Columns = 7;

    /// <summary>
    /// The view: the runs the index already lists, the orchestrator records under the state
    /// directory, the caller's repository and every worktree the runs name — one row per lane.
    /// </summary>
    public static async Task<int> RunAsync(StatusCommand.StatusArgs a, TextWriter output, StatusReader reader, string cwd, StatusEnvironment env)
    {
        DateTimeOffset now = reader.Clock.GetUtcNow();
        ReadBudget budget = reader.NewBudget();
        (List<StatusRow> rows, bool _) = StatusIndexScan.Read(env.IndexFolder, keys: null, reader, budget, reap: false);
        List<ClaudeRecordSource.Record> records = ClaudeRecordSource.Read(env.Sources.StateRoot, reader, reader.NewBudget()).Records;
        (List<Lane> lanes, List<StatusRow> unplaced) = await LanesAsync(rows, records, cwd, reader, budget).ConfigureAwait(false);
        List<LaneDecision>? decisions = a.Decisions
            ? await LaneDecisions.OfAsync(lanes.Select(lane => lane.RepoRoot).OfType<string>()).ConfigureAwait(false)
            : null;
        if (a.Json)
        {
            await output.WriteLineAsync(LaneJson.Document(now, lanes, unplaced, decisions).ToJsonString(Json.Indented)).ConfigureAwait(false);
            return 0;
        }

        await PlainAsync(output, lanes, unplaced, decisions).ConfigureAwait(false);
        return 0;
    }

    // ---- the lanes

    private static async Task<(List<Lane> Lanes, List<StatusRow> Unplaced)> LanesAsync(List<StatusRow> rows, List<ClaudeRecordSource.Record> records, string cwd,
        StatusReader reader, ReadBudget budget)
    {
        Dictionary<string, LaneBuilder> lanes = new(StringComparer.Ordinal);
        await AddCallerAsync(lanes, cwd, budget).ConfigureAwait(false);
        AddRunWorktrees(rows, lanes);
        await BranchesAsync(lanes).ConfigureAwait(false);
        List<StatusRow> unplaced = AttachRuns(rows, lanes);
        AttachOwners(records, lanes);
        Census(lanes.Values, reader);
        AttachClaims(lanes.Values, budget);
        LaneFlags.Attach(lanes.Values, records);
        return ([
            .. lanes.Values
                .OrderBy(lane => lane.Repo.Length is 0 ? 1 : 0)
                .ThenBy(lane => lane.Repo, StringComparer.Ordinal)
                .ThenBy(lane => lane.Main ? 0 : 1)
                .ThenBy(lane => Path.GetFileName(lane.Path), StringComparer.Ordinal)
                .Select(lane => lane.Built()),
        ], unplaced);
    }

    /// <summary>
    /// Every worktree a run recorded, with the main tree its .worktrees layout names.
    /// </summary>
    private static void AddRunWorktrees(List<StatusRow> rows, Dictionary<string, LaneBuilder> lanes)
    {
        foreach (StatusRow row in rows)
        {
            if (FullOf(Json.Str(row.Status?["spec"] as JsonObject, "worktree")) is not { } worktree)
            {
                continue;
            }

            AddWorktree(lanes, worktree, repo: null);
            if (RepoRootOfWorktree(worktree) is { } repoRoot && Directory.Exists(repoRoot) && !StatusFile.IsLink(repoRoot))
            {
                AddMain(lanes, repoRoot);
            }
        }
    }

    /// <summary>
    /// The caller's repository: the main tree and the sibling worktrees, or, when the caller itself
    /// works in a worktree of the layout, that worktree beside its repository's main tree.
    /// </summary>
    private static async Task AddCallerAsync(Dictionary<string, LaneBuilder> lanes, string cwd, ReadBudget budget)
    {
        if (await RepoToken.RootAsync(cwd).ConfigureAwait(false) is not { } root)
        {
            return;
        }

        if (RepoRootOfWorktree(root) is { } repoRoot && Directory.Exists(repoRoot) && !StatusFile.IsLink(repoRoot))
        {
            AddMain(lanes, repoRoot);
            AddBeside(lanes, root, repoRoot, budget);
            return;
        }

        AddMain(lanes, root);
        AddSiblings(lanes, root, budget);
    }

    /// <summary>
    /// The worktree <paramref name="caller"/> sits in and every worktree beside it (the plain
    /// directories of its folder), each named after <paramref name="repoRoot"/>'s repository.
    /// </summary>
    private static void AddBeside(Dictionary<string, LaneBuilder> lanes, string caller, string repoRoot, ReadBudget budget)
    {
        string repo = Path.GetFileName(Path.TrimEndingDirectorySeparator(repoRoot));
        AddWorktree(lanes, caller, repo);
        string? holder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(caller));
        AddEach(lanes, Plain(budget, holder), repo);
    }

    /// <summary>
    /// The worktrees of <paramref name="repoRoot"/>'s own layout folder
    /// (<c>&lt;parent&gt;/.worktrees/&lt;repo&gt;/</c>); none when the repository has no place for
    /// one (the file system root, say).
    /// </summary>
    private static void AddSiblings(Dictionary<string, LaneBuilder> lanes, string repoRoot, ReadBudget budget)
    {
        (string parent, string repo) place;
        try
        {
            place = WorktreeRun.RepoPlace(repoRoot);
        }
        catch (LaunchException)
        {
            return;
        }

        string folder = Path.Combine(place.parent, WorktreeRun.WorktreesFolder, place.repo);
        AddEach(lanes, Plain(budget, folder), place.repo);
    }

    private static void AddEach(Dictionary<string, LaneBuilder> lanes, List<string>? worktrees, string repo)
    {
        if (worktrees is null)
        {
            return;
        }

        foreach (string worktree in worktrees)
        {
            AddWorktree(lanes, worktree, repo);
        }
    }

    /// <summary>
    /// The plain directories of <paramref name="folder"/> under the scan's budget; null when the
    /// folder cannot be listed.
    /// </summary>
    private static List<string>? Plain(ReadBudget budget, string? folder) =>
        budget.Run(() => PlainDirs(folder), out List<string>? dirs) && dirs is not null ? dirs : null;

    private static List<string>? PlainDirs(string? folder)
    {
        try
        {
            if (folder is null || !Directory.Exists(folder) || StatusFile.IsLink(folder))
            {
                return [];
            }

            List<string> dirs = [];
            foreach (string entry in Directory.EnumerateDirectories(folder))
            {
                if (!StatusFile.IsLink(entry))
                {
                    dirs.Add(entry);
                }
            }

            return dirs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void AddMain(Dictionary<string, LaneBuilder> lanes, string repoRoot)
    {
        if (FullOf(repoRoot) is not { } full || lanes.ContainsKey(full))
        {
            return;
        }

        lanes[full] = new LaneBuilder(full, full, Path.GetFileName(Path.TrimEndingDirectorySeparator(full)), main: true);
    }

    private static void AddWorktree(Dictionary<string, LaneBuilder> lanes, string worktree, string? repo)
    {
        if (FullOf(worktree) is not { } full || lanes.ContainsKey(full))
        {
            return;
        }

        string? repoRoot = RepoRootOfWorktree(full);
        string name = repo ?? (repoRoot is { } root ? Path.GetFileName(Path.TrimEndingDirectorySeparator(root)) : string.Empty);
        lanes[full] = new LaneBuilder(full, repoRoot, name, main: false);
    }

    /// <summary>
    /// <paramref name="path"/> in its full normal form, or null when it names nothing usable.
    /// </summary>
    private static string? FullOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// The repository root of a worktree of the launcher's layout
    /// (<c>&lt;parent&gt;/.worktrees/&lt;repo&gt;/&lt;name&gt;</c> → <c>&lt;parent&gt;/&lt;repo&gt;</c>);
    /// null when the path does not sit in one.
    /// </summary>
    private static string? RepoRootOfWorktree(string worktree)
    {
        string full = Path.TrimEndingDirectorySeparator(worktree);
        string name = Path.GetFileName(full);
        string? holder = Path.GetDirectoryName(full);
        string repo = holder is null ? string.Empty : Path.GetFileName(holder);
        string? folder = holder is null ? null : Path.GetDirectoryName(holder);
        if (name.Length is 0 || repo.Length is 0 || folder is null
            || !Path.GetFileName(folder).Equals(WorktreeRun.WorktreesFolder, StringComparison.Ordinal))
        {
            return null;
        }

        string? parent = Path.GetDirectoryName(folder);
        return parent is { Length: > 0 } ? Path.Combine(parent, repo) : null;
    }

    private static async Task BranchesAsync(Dictionary<string, LaneBuilder> lanes)
    {
        foreach (LaneBuilder lane in lanes.Values)
        {
            lane.Branch = await BranchAsync(lane.Path).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The branch a checkout has (<c>git rev-parse --abbrev-ref HEAD</c>; detached HEAD says so);
    /// "-" when git cannot be asked.
    /// </summary>
    private static async Task<string> BranchAsync(string path)
    {
        try
        {
            if (!Directory.Exists(path) || StatusFile.IsLink(path))
            {
                return "-";
            }

            string? name = (await Git.RunAsync(path, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false))?.Trim();
            if (name is not { Length: > 0 })
            {
                return "-";
            }

            return name is "HEAD" ? "detached" : name;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return "-";
        }
    }

    // ---- the runs of a lane

    /// <summary>
    /// Adds every row to the lane it belongs to, and returns the rows nothing places: a run whose
    /// status file records no worktree that names a lane here and whose run dir and owner track
    /// name no main lane (and a row the index could not read, which has neither) lands in no lane
    /// at all — counted and shown as unplaced instead of vanishing.
    /// </summary>
    private static List<StatusRow> AttachRuns(List<StatusRow> rows, Dictionary<string, LaneBuilder> lanes)
    {
        List<StatusRow> unplaced = [];
        foreach (StatusRow row in rows)
        {
            if (FullOf(Json.Str(row.Status?["spec"] as JsonObject, "worktree")) is { } worktree && lanes.TryGetValue(worktree, out LaneBuilder? lane))
            {
                lane.Runs.Add(row);
                continue;
            }

            if (MainFor(row, lanes) is not { } main)
            {
                unplaced.Add(row);
                continue;
            }

            main.Runs.Add(row);
        }

        return unplaced;
    }

    /// <summary>
    /// The main-tree lane a run without a recorded worktree belongs to: the one whose
    /// <c>.lean-worker</c> holds its run dir, else the one its owner track's repository names.
    /// </summary>
    private static LaneBuilder? MainFor(StatusRow row, Dictionary<string, LaneBuilder> lanes)
    {
        LaneBuilder? byDir = ByDir(row, lanes);
        if (byDir is not null)
        {
            return byDir;
        }

        string? repo = Lane.TrackRepo(Json.Str(row.Status, "owner_track")) ?? Lane.TrackRepo(TrackKey(row));
        return repo is null ? null : lanes.Values.FirstOrDefault(lane => lane.Main && lane.Repo == repo);
    }

    /// <summary>
    /// The run's own first owner key when it is a track key, else null.
    /// </summary>
    private static string? TrackKey(StatusRow row)
    {
        return row.OwnerKey is { } key && key.StartsWith(OwnerKeys.TrackPrefix, StringComparison.Ordinal)
            ? key[OwnerKeys.TrackPrefix.Length..]
            : null;
    }

    private static LaneBuilder? ByDir(StatusRow row, Dictionary<string, LaneBuilder> lanes)
    {
        if (FullOf(row.Dir) is not { } dir)
        {
            return null;
        }

        foreach (LaneBuilder lane in lanes.Values)
        {
            if (!lane.Main)
            {
                continue;
            }

            string root = Path.Combine(lane.Path, ".lean-worker");
            if (dir.Equals(root, StringComparison.Ordinal) || dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return lane;
            }
        }

        return null;
    }

    // ---- the owner of a lane

    private static void AttachOwners(List<ClaudeRecordSource.Record> records, Dictionary<string, LaneBuilder> lanes)
    {
        if (lanes.Count is 0)
        {
            return;
        }

        foreach (ClaudeRecordSource.Record record in records)
        {
            OwnerFor(record, lanes)?.Own(record);
        }
    }

    /// <summary>
    /// The lane a holder record's track names: a track <c>repo/name</c> names the worktree lane
    /// whose folder is <c>name</c>, a track <c>repo</c> the main-tree lane of <c>repo</c>.
    /// </summary>
    private static LaneBuilder? OwnerFor(ClaudeRecordSource.Record record, Dictionary<string, LaneBuilder> lanes)
    {
        if (record.TakenBy is not null)
        {
            return null;
        }

        string? repo = Lane.TrackRepo(record.Track);
        if (repo is null)
        {
            return null;
        }

        string? name = Lane.TrackName(record.Track);
        return name is { Length: > 0 }
            ? lanes.Values.FirstOrDefault(lane => !lane.Main && lane.Repo == repo && Path.GetFileName(lane.Path) == name)
            : lanes.Values.FirstOrDefault(lane => lane.Main && lane.Repo == repo);
    }

    /// <summary>
    /// The /proc census of a lane's owner: where its process works now, and whether that is the
    /// lane itself (null when the owner is not running or the census cannot be taken).
    /// </summary>
    private static void Census(IEnumerable<LaneBuilder> lanes, StatusReader reader)
    {
        foreach (LaneBuilder lane in lanes)
        {
            if (lane.Owner is { } owner && owner.State is StatusStates.Running && owner.Pid is { } pid)
            {
                lane.OwnerCwd = reader.Proc.Cwd(pid);
                lane.OwnerCwdMatch = lane.OwnerCwd is { } value
                    ? Path.TrimEndingDirectorySeparator(value).Equals(Path.TrimEndingDirectorySeparator(lane.Path), StringComparison.Ordinal)
                    : null;
            }
        }
    }

    private static void AttachClaims(IEnumerable<LaneBuilder> lanes, ReadBudget budget)
    {
        Dictionary<string, LaneClaim?> claims = new(StringComparer.Ordinal);
        foreach (LaneBuilder lane in lanes)
        {
            string root = lane.RepoRoot ?? lane.Path;
            if (!claims.TryGetValue(root, out LaneClaim? claim))
            {
                claim = LaneClaims.Of(root, budget);
                claims[root] = claim;
            }

            lane.Claim = claim;
        }
    }

    // ---- the output

    private static async Task PlainAsync(TextWriter output, List<Lane> lanes, List<StatusRow> unplaced, List<LaneDecision>? decisions)
    {
        int live = lanes.Count(lane => lane.Runs.Any(row => row.Live));
        int flagged = lanes.Count(lane => lane.Flags.Count > 0);
        string noLane = unplaced.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $", {unplaced.Count} runs in no lane")
            : string.Empty;
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"lean-worker status: lanes, {lanes.Count} lanes, {live} with live runs, {flagged} flagged{noLane}")).ConfigureAwait(false);
        if (lanes.Count > 0)
        {
            await TableAsync(output, lanes).ConfigureAwait(false);
        }

        await DecisionsAsync(output, decisions).ConfigureAwait(false);
    }

    private static async Task TableAsync(TextWriter output, List<Lane> lanes)
    {
        List<string[]> cells =
        [
            ["REPO", "LANE", "BRANCH", "RUNS", "OWNER", "CLAIM", "FLAGS"],
            .. lanes.Select(lane => Cells(lane)),
        ];
        foreach (string line in TableLayout.PlainLines(Columns, cells, (cell, width, column) => Padded(cell, width, column)))
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }
    }

    private static string Padded(string cell, int width, int column) => column is Columns - 1 ? cell : cell.PadRight(width);

    private static string[] Cells(Lane lane)
    {
        int live = lane.Runs.Count(row => row.Live);
        int ended = lane.Runs.Count(row => row.Ended);
        string runs = lane.Runs.Count is 0 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{live} live, {ended} ended");
        return
        [
            TerminalText.Clean(lane.Repo.Length > 0 ? lane.Repo : "-", _cells[0]),
            TerminalText.Clean(lane.Main ? "main" : Path.GetFileName(lane.Path), _cells[1]),
            TerminalText.Clean(lane.Branch, _cells[2]),
            TerminalText.Clean(runs, _cells[3]),
            TerminalText.Clean(OwnerCell(lane), _cells[4]),
            TerminalText.Clean(ClaimCell(lane), _cells[5]),
            TerminalText.Clean(lane.Flags.Count > 0 ? string.Join(", ", lane.Flags) : "-", _cells[6]),
        ];
    }

    private static string OwnerCell(Lane lane)
    {
        if (lane.Owner is not { } owner)
        {
            return "-";
        }

        string cell = Id(owner.SessionId) is { Length: > 0 } id ? $"{owner.State} {id}" : owner.State;
        if (lane.OwnerCwdMatch is false)
        {
            cell += " (cwd elsewhere)";
        }

        return cell;
    }

    private static string Id(string? session)
    {
        if (string.IsNullOrEmpty(session))
        {
            return string.Empty;
        }

        return session.Length > 8 ? session[..8] : session;
    }

    private static string ClaimCell(Lane lane)
    {
        if (lane.Claim is not { } claim)
        {
            return "-";
        }

        string root = lane.RepoRoot ?? lane.Path;
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return claim.Path.StartsWith(prefix, StringComparison.Ordinal) ? Path.GetRelativePath(root, claim.Path) : claim.Path;
    }

    private static async Task DecisionsAsync(TextWriter output, List<LaneDecision>? decisions)
    {
        if (decisions is null)
        {
            return;
        }

        foreach (LaneDecision repo in decisions)
        {
            await output.WriteLineAsync(RepoLine(repo)).ConfigureAwait(false);
            if (repo.Issues is null)
            {
                continue;
            }

            foreach (LaneIssue issue in repo.Issues)
            {
                await output.WriteLineAsync(IssueLine(issue)).ConfigureAwait(false);
            }
        }
    }

    private static string RepoLine(LaneDecision repo)
    {
        if (repo.Issues is null)
        {
            return $"decisions {TerminalText.Clean(repo.Repo, 80)}: {repo.Note}";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"decisions {TerminalText.Clean(repo.Repo, 80)}: {repo.Issues.Count} open needs-decision");
    }

    private static string IssueLine(LaneIssue issue)
    {
        string day = issue.CreatedAt is { } at ? at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-";
        return TerminalText.Clean(string.Create(CultureInfo.InvariantCulture,
            $"  #{issue.Number}  {day}  {issue.Triage ?? "-"}  {issue.Title}"), 300);
    }
}
