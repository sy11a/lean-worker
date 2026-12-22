// Spec W4 (plan P3-07): a continued run. `--continue-from <run>` names a stopped run by its run dir, or by its run id,
// which the per-user run index resolves (its pointers name either record layout, T6: <runs-root>/runs/<run>/ or
// <state>/runs/<track@>/<run>/). The previous run's report.md is copied into the continued run's inbox as
// previous-report.md (a previous run without one is refused, exit 2), and the run records which run it continues
// (continuesFrom, its run id) and its generation (the previous one's + 1; a run that continues nothing is generation
// 1), in summary.json, status.json and, for a v2 run, its worker session's metadata.
// A pointer is untrusted input (a worker of the same user can plant one), so the run dir it names is used only when it
// is a real folder named for the run id, directly in a known runs root's runs/ or a track folder of <state>/runs/ (real
// paths), whose own status.json names that run id; any other pointer is skipped. The run dir used is the real path so
// validated, never the pointer's own path. The report is handed on only when it is a regular file, not a link,
// directly in the run dir, of at most ReportLimit (1 MiB) bytes; else exit 2. On Linux it is opened once without
// following a link on its last part, checked on that descriptor and read from it (the cap on the bytes read).
// #245 (Linux): a run dir accepted from a pointer is pinned. The validation opens it once (O_DIRECTORY|O_NOFOLLOW),
// checks that the descriptor is the folder at the validated path, reads status.json relative to it (openat, O_NOFOLLOW)
// and records its device, inode and birth time (#374 n2: a folder deleted and created again can come back with the same
// inode number but not with the creation's new birth time, and a filesystem that reports no birth time refuses — fail
// closed); every later read of the report opens the run dir again the same way, refuses it
// unless it is that same folder, re-reads status.json relative to it and reads report.md relative to it. A parent
// folder or the run dir renamed after the check (a real folder moved into its place) cannot redirect a read: it is
// refused, naming the path. The location check (the real path under a runs root) runs before the validating open; a
// parent folder swapped between the two is caught after the open: the kernel's path of the open folder
// (/proc/self/fd/<fd>) must be the path that was checked, else the run dir is refused (and when /proc cannot be read,
// too). #359: summary.json (the #114 verdict) and task.md (handed on to the new worker) are read the same way
// (RunFileText): through the pinned run dir, under the report's refusals. What remains: off Linux nothing is pinned
// (the fallback reads by path, ReadByPath, and a folder renamed between the check and the read is followed); a run dir
// given as a path, not a run id, is not pinned either (no validation precedes it; only the last part of report.md,
// summary.json and task.md is not followed, on Linux).
// #372: which of the two a value is follows its spelling alone (RunIdForm): a value without a directory separator that
// is a run id is looked up in the run index only, and a run id the index does not resolve is refused (exit 2); a folder
// of that name (./<run-id>/, <repo>/<run-id>/) is never taken for it, and a bare run id is never read unpinned
// (UnpinnedRunId). Everything else (a '/' anywhere, a trailing one too; ".", ".."; a name that is no run id) is a path.
// #373: the workspace root of a continued run is never git's root of a run dir in a known runs root or the state
// directory: it is the workspace that owns that runs root (ContinueRoot, which states the rule), a git marker below it
// down to the run dir is refused, and the pin is checked again afterwards (RootRefusal). Off Linux the root and marker
// rules run too; only the pin check does not (nothing is pinned).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class ContinueFrom
{
    /// <summary>
    /// The name the previous run's report gets in the continued run's inbox.
    /// </summary>
    public const string PreviousReportFile = "previous-report.md";

    /// <summary>
    /// The report file of a run dir.
    /// </summary>
    public const string ReportFile = "report.md";

    /// <summary>
    /// The generation of a run that continues nothing.
    /// </summary>
    public const int FirstGeneration = 1;

    /// <summary>
    /// The most bytes of a previous run's report.md the continuation hands on (the status reader's cap,
    /// <see cref="StatusFile.ReadLimit"/>, 1 MiB).
    /// </summary>
    public const int ReportLimit = StatusFile.ReadLimit;

    /// <summary>
    /// <see cref="Resolve(string, Func{string, string?}, IReadOnlyCollection{string})"/> with no runs root known: only a
    /// pointer of the v2 layout (<c>&lt;state&gt;/runs/&lt;track@&gt;/&lt;run&gt;/</c>) can be accepted.
    /// </summary>
    public static string Resolve(string value, Func<string, string?> env) => Resolve(value, env, []);

    /// <summary>
    /// The run dir <paramref name="value"/> names: itself, unchanged, when it is a path (<see cref="RunIdForm"/> null;
    /// the caller's own not-found error then names what was given); else, a run id (#372), the run dir the index's
    /// pointers name for it (<paramref name="env"/> gives the state directory, <see cref="StatusIndex.Folder"/>), never a
    /// folder of that name. A pointer is not authenticated (a worker of the same user can write one), so the run
    /// dir it names is used only when <see cref="Accepted"/> (a real folder named for the run id, under one of
    /// <paramref name="runsRoots"/>' <c>runs</c> folders or a track folder of the index folder, whose own status.json
    /// names the run id); any other pointer is skipped, as if absent. No state directory, no accepted run dir, or two
    /// different accepted run dirs under one run id are a <see cref="LaunchException"/> (exit 2) that says how to give
    /// the run dir as a path instead.
    /// </summary>
    public static string Resolve(string value, Func<string, string?> env, IReadOnlyCollection<string> runsRoots) =>
        ResolveRun(value, env, runsRoots).Path;

    /// <summary>
    /// <see cref="Resolve(string, Func{string, string?}, IReadOnlyCollection{string})"/> with what was validated: a run
    /// dir accepted from a pointer carries, on Linux, the device, inode and birth time of the folder whose status.json
    /// named the run (<see cref="ValidatedRun.Folder"/>, #245, #374 n2), which every later read of its report checks
    /// (<see cref="MissingReport(string, ValidatedRun?)"/>); <paramref name="value"/> returned unchanged carries none.
    /// </summary>
    internal static ValidatedRun ResolveRun(string value, Func<string, string?> env, IReadOnlyCollection<string> runsRoots)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(runsRoots);
        if (RunIdForm(value) is not { } run)
        {
            return new ValidatedRun(value, Folder: null);
        }

        if (StatusIndex.Folder(env) is not { } folder)
        {
            throw new LaunchException(UnknownRun(run, "there is no run index to look it up in (no state directory)"));
        }

        ReadBudget budget = ReadBudget.Default();
        (List<string> names, _) = StatusIndex.List(folder, budget);
        IEnumerable<ValidatedRun> named = names.Order(StringComparer.Ordinal)
            .Select(name => PointerOf(folder, name, budget))
            .OfType<StatusIndexScan.Pointer>()
            .Where(p => string.Equals(p.RunId, run, StringComparison.Ordinal))
            .Select(p => p.RunDir)
            .Distinct(StringComparer.Ordinal)
            .Select(dir => budget.Run(() => AcceptedRunDir(dir, run, folder, runsRoots), out ValidatedRun? accepted) ? accepted : null)
            .OfType<ValidatedRun>()
            .Distinct();
        // One path validated twice as two different folders (renamed between the two checks) counts as two: refused.
        List<ValidatedRun> dirs = [.. named];
        return dirs.Count switch
        {
            0 => throw new LaunchException(UnknownRun(run, "the run index knows no run dir for that run id (a pointer that fails the checks is skipped)")),
            1 => dirs[0],
            _ => throw new LaunchException($"--continue-from {ContextLine.Escape(run)}: the run index names {dirs.Count.ToString(CultureInfo.InvariantCulture)} run dirs for that run id " +
                                           $"({string.Join(", ", dirs.Select(d => ContextLine.Escape(d.Path)))}); pass the run dir instead"),
        };
    }

    /// <summary>
    /// #372: the run id <paramref name="value"/> is when it is spelled as one and not as a path, else null (a path). A
    /// path has a directory separator anywhere (<c>/</c>, a trailing one too, as in <c>&lt;run-id&gt;/</c> or
    /// <c>./&lt;run-id&gt;</c>; on Windows <c>\</c> as well), or is <c>.</c> or <c>..</c>, or is no run id; a run id is
    /// 1 to 196 letters, digits, dots, underscores and dashes (<see cref="OwnerKeys.RunId"/>), as a run dir's name. A
    /// run id is looked up in the run index only (<see cref="ResolveRun"/>): a folder of that name is never taken for it.
    /// </summary>
    internal static string? RunIdForm(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) || value.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            ? null
            : OwnerKeys.RunId(value);
    }

    /// <summary>
    /// W4, #372: the run dir a <c>--continue-from</c> <paramref name="value"/> names, from <paramref name="cwd"/>: a run
    /// id (<see cref="RunIdForm"/>) through the run index only (<see cref="ResolveRun"/>, under the runs roots known
    /// from <paramref name="cwd"/>, <see cref="KnownRunsRootsAsync"/>; pinned on Linux), never retried as a folder; a
    /// path as given, or, when it is relative and misses under <paramref name="cwd"/>, against its git root
    /// (<see cref="Workspace.ResolveRelativeAsync"/>), nothing pinned.
    /// </summary>
    internal static async Task<ValidatedRun> ResolveGivenAsync(string value, string? runsRoot, string cwd, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (RunIdForm(value) is null)
        {
            return new ValidatedRun(await Workspace.ResolveRelativeAsync(value, cwd).ConfigureAwait(false), Folder: null);
        }

        IReadOnlyCollection<string> runsRoots = await KnownRunsRootsAsync(runsRoot, cwd).ConfigureAwait(false);
        return ResolveRun(value, env, runsRoots);
    }

    /// <summary>
    /// #372: why the run id <paramref name="run"/> cannot be continued (<paramref name="why"/>), and how to give a path.
    /// </summary>
    private static string UnknownRun(string run, string why)
    {
        string shown = ContextLine.Escape(run);
        return $"--continue-from {shown}: {why}. A value without a '/' is a run id and is looked up in the run index only " +
               $"(#372: a folder named {shown} is never taken for it); to continue a run dir by its path, give the path " +
               $"(--continue-from ./{shown}, or its absolute path)";
    }

    /// <summary>
    /// #372: the refusal of a read of <paramref name="runDir"/> that is a bare run id (<see cref="RunIdForm"/>) with
    /// nothing <paramref name="pinned"/>: a run id is read only through the run dir the index resolved, never as
    /// <c>&lt;cwd&gt;/&lt;run-id&gt;/</c>; null for a path or a pinned read.
    /// </summary>
    private static string? UnpinnedRunId(string runDir, ValidatedRun? pinned)
    {
        if (pinned is not null || RunIdForm(runDir) is not { } run)
        {
            return null;
        }

        string shown = ContextLine.Escape(run);
        return $"--continue-from {shown}: a run id is read only through the run dir the run index resolved (#372), never as a folder of the current directory; " +
               $"give the run dir as a path (./{shown}, or its absolute path) to read it there";
    }

    /// <summary>
    /// #373: the workspace root of the continued run in <paramref name="runDir"/>, under <see cref="ContinueRoot"/>'s rule
    /// (never git on the run dir's own path for a run dir in a known runs root or the state directory; a git marker below
    /// the root refused; #243's verdict, an unknown one refused; the pin of <paramref name="pinned"/> checked again), the
    /// runs roots known from <paramref name="cwd"/> with no runs root given and the state directory of the process
    /// environment. A refusal is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    internal static async Task<string> WorkspaceRootAsync(string runDir, ValidatedRun? pinned, string cwd) =>
        (await ContinueRoot.PlaceAsync(runDir, pinned, runsRoot: null, cwd, name => Environment.GetEnvironmentVariable(name)).ConfigureAwait(false)).Root;

    /// <summary>
    /// #373: why <paramref name="root"/> (the workspace root <see cref="ContinueRoot"/> placed the run in, when it holds
    /// the run dir; else null) is not the workspace root of the run dir <paramref name="pinned"/> validated, or null when
    /// it is: the validated real path must still lie at or under the real path of <paramref name="root"/>, resolved again
    /// after the marker check (a folder of the root's path swapped meanwhile), and, on Linux, the run dir opened again
    /// after the root was found must still be the folder that was validated (device, inode and birth time, the path
    /// naming it, the kernel's path the checked one, its status.json naming the run; <see cref="ReadPinned"/>). Off Linux nothing is
    /// pinned (<see cref="ValidatedRun.Folder"/> null): only the first check runs here, while the root rule and the marker
    /// rule (<see cref="ContinueRoot"/>), which need no pin, run on every platform.
    /// </summary>
    internal static string? RootRefusal(ValidatedRun pinned, string? root)
    {
        ArgumentNullException.ThrowIfNull(pinned);
        string shown = ContextLine.Escape(pinned.Path);
        const string Ending = " (#373: the workspace root must be proven to hold the run dir that was validated); look at that run dir and launch again";
        try
        {
            if (root is not null && !ResolvedPath.IsAtOrUnder(pinned.Path, ResolvedPath.Of(Path.GetFullPath(root))))
            {
                return $"--continue-from: the workspace root {ContextLine.Escape(root)} does not hold the run dir {shown} (a folder changed while it was checked)" + Ending;
            }
        }
        catch (LaunchException ex)
        {
            return $"--continue-from: the workspace root {ContextLine.Escape(root!)} of the run dir {shown} cannot be resolved ({ex.Message})" + Ending;
        }

        if (pinned.Folder is not { } folder || !OperatingSystem.IsLinux())
        {
            return null;
        }

        string? why = PinStillHolds(pinned.Path, folder);
        return why is null ? null : $"--continue-from: after git found the workspace root, the run dir {shown} {why}" + Ending;
    }

    /// <summary>
    /// #373 (Linux): null when the run dir at <paramref name="path"/>, opened again under a deadline, is still the
    /// <paramref name="folder"/> that was validated (<see cref="ReadPinned"/>), else why not.
    /// </summary>
    private static string? PinStillHolds(string path, FolderId folder)
    {
        try
        {
            if (!ReadBudget.Default().Run(() => ReadPinned(path, RunOf(path), folder, file: null), out PinnedRead? read) || read is null)
            {
                return "did not answer in time";
            }

            return read.Folder is null ? read.Reason ?? "cannot be read" : null;
        }
        catch (IOException)
        {
            return "cannot be read";
        }
    }

    /// <summary>
    /// #374 n1: the <c>--continue-from</c> value that names the run in <paramref name="runDir"/> on the printed
    /// <c>continue:</c> and <c>escalate:</c> lines: its run id when the run index resolves that run id, from
    /// <paramref name="cwd"/>, to this very run dir (<see cref="ResolveRun"/>, so the next launch takes the pinned route),
    /// else its absolute path (never pinned). Any failure of the lookup gives the path.
    /// </summary>
    internal static async Task<string> ContinueValueAsync(string runDir, string? runsRoot, string cwd, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(runDir);
        string full = Path.GetFullPath(runDir);
        string run = RunOf(full);
        if (RunIdForm(run) is null)
        {
            return full;
        }

        try
        {
            IReadOnlyCollection<string> runsRoots = await KnownRunsRootsAsync(runsRoot, cwd).ConfigureAwait(false);
            return SamePath(ResolveRun(run, env, runsRoots).Path, ResolvedPath.Of(full)) ? run : full;
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return full;
        }
    }

    /// <summary>
    /// What tells the validated run dir from a folder moved into its place (#245): its device (major, minor), inode
    /// and birth time (#374 n2 — a folder deleted and created again can come back with the same inode number, but the
    /// creation gives it a new birth time).
    /// </summary>
    internal readonly record struct FolderId(uint DevMajor, uint DevMinor, ulong Inode, (long Sec, uint Nsec) Birth)
    {
        public static FolderId Of(NativeMethods.FileIdentity identity)
        {
            return identity.Birth is { } birth
                ? new FolderId(identity.DevMajor, identity.DevMinor, identity.Inode, birth)
                : throw new IOException("statx did not report the folder's birth time, so the folder cannot be pinned");
        }
    }

    /// <summary>
    /// A run dir as <see cref="AcceptedRunDir"/> validated it: its real <c>Path</c> and, on Linux, the <c>Folder</c>
    /// (device, inode and birth time, #245 and #374 n2) whose status.json named the run; null off Linux (nothing pinned,
    /// the fallback reads by path) and for a run dir that was given, not looked up.
    /// </summary>
    internal sealed record ValidatedRun(string Path, FolderId? Folder);

    /// <summary>
    /// The run id of the run in <paramref name="runDir"/> (its folder name).
    /// </summary>
    public static string RunOf(string runDir) => Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDir)));

    /// <summary>
    /// The generation of a run that continues the one whose summary is <paramref name="previous"/>: its
    /// <c>generation</c> + 1; a summary without one (written before W4, or by a run that continued nothing) counts as
    /// generation 1.
    /// </summary>
    public static int Generation(JsonObject? previous)
    {
        int prior = previous?["generation"] is JsonValue value && value.TryGetValue(out int g) && g >= FirstGeneration ? g : FirstGeneration;
        return prior == int.MaxValue ? prior : prior + 1;
    }

    /// <summary>
    /// Why the run in <paramref name="runDir"/> cannot be continued for want of a usable report, or null when it has
    /// one: the continuation hands the report on (W4), so a run without one, or whose report.md is not a regular file
    /// directly in the run dir (a link, a folder, a device) or is larger than <see cref="ReportLimit"/>, is refused
    /// (exit 2).
    /// </summary>
    public static string? MissingReport(string runDir) => MissingReport(runDir, pinned: null);

    /// <summary>
    /// <see cref="MissingReport(string)"/> of a run dir <see cref="ResolveRun"/> validated (<paramref name="pinned"/>;
    /// null for one that was given): on Linux the run dir is opened once and refused unless it is the folder that was
    /// validated (#245); a <paramref name="runDir"/> other than <paramref name="pinned"/>'s path is refused.
    /// </summary>
    public static string? MissingReport(string runDir, ValidatedRun? pinned)
    {
        _ = ReadReport(runDir, pinned, out string? problem);
        return problem;
    }

    /// <summary>
    /// The bytes of the report of the run in <paramref name="runDir"/> (<see cref="MissingReport(string)"/>'s rules; an
    /// empty regular file gives none, on Linux); a report the rules refuse is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    public static byte[] Report(string runDir) => Report(runDir, pinned: null);

    /// <summary>
    /// <see cref="Report(string)"/> under <see cref="MissingReport(string, ValidatedRun?)"/>'s rules.
    /// </summary>
    public static byte[] Report(string runDir, ValidatedRun? pinned) => ReadReport(runDir, pinned, out string? problem) ?? throw new LaunchException(problem!);

    /// <summary>
    /// <see cref="Report(string)"/> as UTF-8 text, a leading byte order mark dropped.
    /// </summary>
    public static string ReportText(string runDir) => ReportText(runDir, pinned: null);

    /// <summary>
    /// <see cref="Report(string, ValidatedRun?)"/> as UTF-8 text, a leading byte order mark dropped.
    /// </summary>
    public static string ReportText(string runDir, ValidatedRun? pinned) => Json.Utf8.GetString(Report(runDir, pinned)).TrimStart((char)0xFEFF);

    /// <summary>
    /// The runs roots a <c>--continue-from</c> run id's pointer may lead into, known before the workspace is: the given
    /// runs root (<paramref name="runsRoot"/>, else <c>.lean-worker</c>) as an absolute path from <paramref name="cwd"/>
    /// and, when relative, from <paramref name="cwd"/>'s git root; without a given one, also the <c>.lean-worker</c> of
    /// every worktree of that repository (as <c>status --here</c> reads them).
    /// </summary>
    public static async Task<IReadOnlyCollection<string>> KnownRunsRootsAsync(string? runsRoot, string cwd)
    {
        string workspace = await RepoToken.RootAsync(cwd).ConfigureAwait(false) ?? cwd;
        IReadOnlyList<(string Root, string Owner)> owners = await RunsRootOwnersAsync(runsRoot, cwd, workspace).ConfigureAwait(false);
        return [.. owners.Select(o => o.Root).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// #373: the runs roots of <see cref="KnownRunsRootsAsync"/>, each with the workspace that owns it: the given runs
    /// root (from <paramref name="cwd"/>, and, when relative, from <paramref name="workspace"/>, the cwd's git root or the
    /// cwd itself) is owned by <paramref name="workspace"/>; a worktree's <c>.lean-worker</c> by that worktree.
    /// </summary>
    internal static async Task<IReadOnlyList<(string Root, string Owner)>> RunsRootOwnersAsync(string? runsRoot, string cwd, string workspace)
    {
        string given = runsRoot ?? ".lean-worker";
        List<(string Root, string Owner)> owners = [(Path.GetFullPath(given, cwd), workspace)];
        if (!Path.IsPathFullyQualified(given))
        {
            owners.Add((Path.GetFullPath(given, workspace), workspace));
        }

        if (runsRoot is null)
        {
            List<string> worktrees = await StatusScope.WorktreeRunsRootsAsync(cwd, owners[0].Root, ReadBudget.Default()).ConfigureAwait(false);
            owners.AddRange(worktrees.Select(root => (root, Path.GetDirectoryName(root) ?? root)));
        }

        return owners;
    }

    /// <summary>
    /// Copies the report of the run in <paramref name="previousRunDir"/> to <c>previous-report.md</c> in
    /// <paramref name="inbox"/> (made when missing; an earlier copy is replaced) and returns the copy's path. The report
    /// is read under <see cref="MissingReport(string)"/>'s rules again (a report the rules refuse is a
    /// <see cref="LaunchException"/>, exit 2), and the bytes read are what is written: a link never reaches the copy.
    /// </summary>
    public static string CopyReport(string previousRunDir, string inbox) => CopyReport(previousRunDir, inbox, pinned: null);

    /// <summary>
    /// <see cref="CopyReport(string, string)"/>, the report read under <see cref="MissingReport(string, ValidatedRun?)"/>'s
    /// rules (#245).
    /// </summary>
    public static string CopyReport(string previousRunDir, string inbox, ValidatedRun? pinned)
    {
        byte[] report = Report(previousRunDir, pinned);
        _ = Directory.CreateDirectory(inbox);
        string target = Path.Combine(inbox, PreviousReportFile);
        File.WriteAllBytes(target, report);
        return target;
    }

    /// <summary>
    /// The report.md in <paramref name="runDir"/> read under <see cref="MissingReport(string)"/>'s rules, through the same read
    /// (Linux: one descriptor opened without following a link; elsewhere <see cref="ReadByPath"/>): (bytes, null) is
    /// the report, (null, null) none there, (null, reason) a refusal. W2/W3 read a v2 worker's own report.md with it.
    /// </summary>
    internal static (byte[]? Bytes, string? Reason) ReadRunReport(string runDir) => ReadRunFile(runDir, ReportFile);

    /// <summary>
    /// The file <paramref name="file"/> directly in <paramref name="runDir"/> read as <see cref="ReadRunReport"/> reads
    /// report.md (Linux: one descriptor opened without following a link, a regular file, at most
    /// <see cref="ReportLimit"/> bytes; elsewhere <see cref="ReadByPath"/>).
    /// </summary>
    private static (byte[]? Bytes, string? Reason) ReadRunFile(string runDir, string file)
    {
        string path = Path.Combine(runDir, file);
        return OperatingSystem.IsLinux() ? ReadOnce(path) : ReadByPath(path);
    }

    /// <summary>
    /// #359: the text (UTF-8, a leading byte order mark dropped) of <paramref name="file"/> (<see cref="SummaryFile"/>,
    /// <see cref="TaskFile"/>) of the previous run in <paramref name="runDir"/>, read as its report.md is read
    /// (<see cref="MissingReport(string, ValidatedRun?)"/>'s rules): through the run dir opened once and checked to be the
    /// folder <paramref name="pinned"/> validated (device, inode and birth time, the path still naming it, the kernel's path,
    /// status.json naming the run) when it was pinned (Linux, a run id resolved from the index); else, as the report,
    /// without following a link on its last part (Linux) or by path (<see cref="ReadByPath"/>, elsewhere). Null when the
    /// file is not there (the caller keeps its own meaning of a missing file); a read the rules refuse (the run dir not
    /// the one validated, a link, not a regular file, over <see cref="ReportLimit"/>, no answer in time) is a
    /// <see cref="LaunchException"/> (exit 2) naming the file and why. #372: a bare run id with nothing pinned is
    /// refused before any read (<see cref="UnpinnedRunId"/>), as in <see cref="MissingReport(string, ValidatedRun?)"/>.
    /// </summary>
    public static string? RunFileText(string runDir, ValidatedRun? pinned, string file)
    {
        ArgumentNullException.ThrowIfNull(runDir);
        ArgumentNullException.ThrowIfNull(file);
        if (UnpinnedRunId(runDir, pinned) is { } unpinned)
        {
            throw new LaunchException(unpinned);
        }

        (byte[]? bytes, string? reason) = pinned is null ? ReadRunFile(runDir, file) : ReadValidated(runDir, pinned, file);
        if (bytes is not null)
        {
            return Json.Utf8.GetString(bytes).TrimStart((char)0xFEFF);
        }

        return reason is null
            ? null
            : throw new LaunchException($"--continue-from: the previous run's {ContextLine.Escape(Path.GetFullPath(Path.Combine(runDir, file)))} {reason} " +
                                        $"(#359: it is read only as a regular file, not a link, directly in the run dir that was validated, of at most {ReportLimit.ToString(CultureInfo.InvariantCulture)} bytes); " +
                                        "look at that run dir, or start a fresh run with --task instead");
    }

    /// <summary>
    /// The summary file of a run dir (the continuation's verdict, #114, reads it; #359).
    /// </summary>
    public const string SummaryFile = "summary.json";

    /// <summary>
    /// The task file of a run dir (the continuation hands it on to the new worker; #359).
    /// </summary>
    public const string TaskFile = "task.md";

    /// <summary>
    /// <see cref="ReadRunReport"/> as trimmed UTF-8 text (a leading byte order mark dropped), or null with
    /// <paramref name="problem"/> null (none there) or the refusal's reason.
    /// </summary>
    internal static string? RunReportText(string runDir, out string? problem)
    {
        (byte[]? bytes, problem) = ReadRunReport(runDir);
        return bytes is null ? null : Json.Utf8.GetString(bytes).TrimStart((char)0xFEFF).Trim();
    }

    private static byte[]? ReadReport(string runDir, ValidatedRun? pinned, out string? problem)
    {
        problem = UnpinnedRunId(runDir, pinned);
        if (problem is not null)
        {
            return null;
        }

        string path = Path.Combine(runDir, ReportFile);
        string shown = ContextLine.Escape(Path.GetFullPath(path));
        (byte[]? bytes, string? reason) = pinned is null ? ReadRunReport(runDir) : ReadValidated(runDir, pinned, ReportFile);
        if (bytes is not null)
        {
            problem = null;
            return bytes;
        }

        problem = reason is null
            ? $"--continue-from needs the previous run's {ReportFile}, and {shown} does not exist (W4): " +
              "that run left no report to continue from; start a fresh run with --task instead"
            : $"--continue-from: the previous run's {shown} {reason} (W4: the report is handed on only when it " +
              $"is a regular file, not a link, directly in the run dir, of at most {ReportLimit.ToString(CultureInfo.InvariantCulture)} bytes); " +
              "look at that run dir, or start a fresh run with --task instead";
        return null;
    }

    /// <summary>
    /// #245, #359: <paramref name="file"/> (report.md, summary.json, task.md) of the run dir <paramref name="pinned"/>
    /// names, read as <see cref="ReadPinned"/> reads it, under a deadline, when the run dir was pinned (Linux); else (off
    /// Linux, or nothing pinned) <see cref="ReadRunFile"/>, the fallback by path. A <paramref name="runDir"/> other than
    /// the validated path is refused.
    /// </summary>
    private static (byte[]? Bytes, string? Reason) ReadValidated(string runDir, ValidatedRun pinned, string file)
    {
        if (!SamePath(Path.GetFullPath(runDir), Path.GetFullPath(pinned.Path)))
        {
            return (null, $"cannot be read: {ContextLine.Escape(runDir)} is not the run dir that was validated ({ContextLine.Escape(pinned.Path)})");
        }

        if (pinned.Folder is not { } folder || !OperatingSystem.IsLinux())
        {
            return ReadRunFile(runDir, file);
        }

        try
        {
            return ReadBudget.Default().Run(() => ReadPinned(pinned.Path, RunOf(pinned.Path), folder, file), out PinnedRead? read) && read is not null
                ? (read.Bytes, read.Reason)
                : (null, "did not answer in time");
        }
        catch (IOException)
        {
            return (null, "cannot be read");
        }
    }

    /// <summary>
    /// What <see cref="ReadPinned"/> found: the folder opened (null when it was refused, <c>Reason</c> then says why),
    /// and the file read relative to it (<c>Bytes</c>; both null when it is not there).
    /// </summary>
    private sealed record PinnedRead(FolderId? Folder, byte[]? Bytes, string? Reason);

    /// <summary>
    /// Linux (#245, #374 n2): the run dir <paramref name="dir"/> opened once (<c>O_DIRECTORY|O_NOFOLLOW</c>); refused
    /// unless that descriptor is the folder <paramref name="expected"/> names (device, inode and birth time; any folder
    /// when null) and the folder at <paramref name="dir"/> after the open, and unless its status.json, read relative to
    /// the descriptor (<see cref="ReadAt"/>), names <paramref name="run"/>; then <paramref name="file"/> (when given) is
    /// read relative to the same descriptor. A filesystem that reports no birth time refuses too (fail closed: without
    /// one, a folder deleted and created again with the same inode number cannot be told from the validated one). Every
    /// refusal names the path.
    /// </summary>
    private static PinnedRead ReadPinned(string dir, string run, FolderId? expected, string? file)
    {
        string shown = ContextLine.Escape(dir);
        if (OpenRunDir(dir, shown, out int dirFd) is { } refused)
        {
            return refused;
        }

        try
        {
            (FolderId? pinned, string? why) = CheckPinned(dirFd, dir, run, expected);
            if (pinned is not { } folder)
            {
                return RefusedDir(why ?? $"its run dir {shown} cannot be read");
            }

            if (file is null)
            {
                return new PinnedRead(folder, Bytes: null, Reason: null);
            }

            (byte[]? content, string? reason) = ReadAt(dirFd, file);
            return new PinnedRead(folder, content, reason);
        }
        catch (IOException)
        {
            return RefusedDir($"its run dir {shown} cannot be read");
        }
        finally
        {
            NativeMethods.Close(dirFd);
        }
    }

    private static PinnedRead RefusedDir(string why) => new(Folder: null, Bytes: null, "cannot be read: " + why);

    /// <summary>
    /// Linux (#245): the run dir <paramref name="dir"/> opened with <c>O_DIRECTORY|O_NOFOLLOW</c> into
    /// <paramref name="dirFd"/> (the caller closes it); null when it opened, else the refusal, naming the path
    /// (<paramref name="shown"/>), and <paramref name="dirFd"/> is -1.
    /// </summary>
    private static PinnedRead? OpenRunDir(string dir, string shown, out int dirFd)
    {
        dirFd = -1;
        try
        {
            dirFd = NativeMethods.OpenDirectoryNoFollow(dir);
            return null;
        }
        catch (NativeCallException ex) when (ex.Errno is Eloop)
        {
            return RefusedDir($"its run dir {shown} is a symbolic link");
        }
        catch (NativeCallException ex) when (ex.Errno is Enotdir)
        {
            // On Linux O_DIRECTORY|O_NOFOLLOW on a symlink fails with ENOTDIR, not ELOOP: an lstat tells the two apart.
            return RefusedDir(IsSymlink(dir)
                ? $"its run dir {shown} is a symbolic link"
                : $"its run dir {shown} is not a folder");
        }
        catch (NativeCallException ex) when (ex.Errno is Enoent)
        {
            return RefusedDir($"its run dir {shown} is gone");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return RefusedDir($"its run dir {shown} cannot be opened");
        }
    }

    /// <summary>
    /// Whether <paramref name="dir"/> itself is a symbolic link (an lstat, as in <see cref="CheckPinned"/>); false when
    /// that cannot be told (the refusal then says "not a folder").
    /// </summary>
    private static bool IsSymlink(string dir)
    {
        try
        {
            return NativeMethods.IdentityOf(dir) is { Type: EntryType.Symlink };
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Linux (#245, #374 n2): the folder open on <paramref name="dirFd"/>, checked: a folder, the one
    /// <paramref name="expected"/> names (device, inode and birth time; any when null), the folder at
    /// <paramref name="dir"/> after the open (an lstat), and its status.json, read relative to the descriptor
    /// (<see cref="ReadAt"/>), names <paramref name="run"/>. (folder, null) when it passes; (null, why) naming the path
    /// otherwise. A filesystem that reports no birth time refuses (see <see cref="ReadPinned"/>). Throws
    /// <see cref="IOException"/> when statx fails.
    /// </summary>
    private static (FolderId? Folder, string? Why) CheckPinned(int dirFd, string dir, string run, FolderId? expected)
    {
        string shown = ContextLine.Escape(dir);
        NativeMethods.FileIdentity opened = NativeMethods.IdentityOf(dirFd, birth: true);
        if (opened.Type is not EntryType.Directory)
        {
            return (null, $"its run dir {shown} is not a folder");
        }

        if (opened.Birth is not { } birth)
        {
            return (null, $"its run dir {shown} does not report its birth time, so it cannot be pinned " +
                          "(a folder deleted and created again can come back with the same inode); " +
                          "pass the run directory as a path instead, or move the state dir to a filesystem that reports birth time");
        }

        FolderId folder = new(opened.DevMajor, opened.DevMinor, opened.Inode, birth);
        if (expected is { } validated && folder != validated)
        {
            return (null, $"its run dir {shown} is not the folder that was validated (another device, inode or birth time: renamed or recreated since the check)");
        }

        if (NativeMethods.IdentityOf(dir, birth: true) is not { Type: EntryType.Directory, Birth: not null } there || FolderId.Of(there) != folder)
        {
            return (null, $"its run dir {shown} changed while it was opened");
        }

        // The location check (the real path under a runs root) ran before this open: a parent folder swapped between the
        // two would pin a folder outside the runs roots. The kernel's own path of the open folder must be the path that
        // was checked; a path that cannot be read (no /proc) refuses as well.
        if (OpenedPath(dirFd) is not { } openedAt || !SamePath(openedAt, dir))
        {
            return (null, $"its run dir {shown} is not at the path that was checked (a parent folder changed since the check)");
        }

        string status = ContextLine.Escape(Path.Combine(dir, RunStatus.FileName));
        (byte[]? bytes, string? problem) = ReadAt(dirFd, RunStatus.FileName);
        if (bytes is null)
        {
            return (null, $"its run dir's {status} {problem ?? "does not exist"}");
        }

        return NamesRun(bytes, run) ? (folder, null) : (null, $"its run dir's {status} does not name the run {ContextLine.Escape(run)}");
    }

    /// <summary>
    /// Linux (#245): the path the kernel gives the folder open on <paramref name="dirFd"/> (the link
    /// <c>/proc/self/fd/&lt;fd&gt;</c>), null when it cannot be read.
    /// </summary>
    internal static string? OpenedPath(int dirFd)
    {
        try
        {
            return new FileInfo(string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{dirFd}")).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the status.json <paramref name="bytes"/> are a JSON object whose <c>run.id</c> is <paramref name="run"/>.
    /// </summary>
    private static bool NamesRun(byte[]? bytes, string run)
    {
        return bytes is not null && StatusFile.ParseObject(bytes, out _) is { } doc
               && string.Equals(Json.Str(doc["run"] as JsonObject, "id"), run, StringComparison.Ordinal);
    }

    /// <summary>
    /// Linux (#245): the file <paramref name="name"/> directly in the folder open on <paramref name="dirFd"/>, opened
    /// relative to it (<c>openat</c>, <c>O_NOFOLLOW</c>, <c>O_NONBLOCK</c>) and read as <see cref="ReadOpen"/> reads it:
    /// (bytes, null), (null, null) when it is not there, (null, reason) a refusal.
    /// </summary>
    private static (byte[]? Bytes, string? Reason) ReadAt(int dirFd, string name) =>
        OpenAndRead(() => NativeMethods.OpenAtNoFollow(dirFd, name), notDirIsAbsent: false);

    /// <summary>
    /// Linux: opens a file through <paramref name="open"/> and reads it as <see cref="ReadOpen"/> reads it: (null, null)
    /// when the open fails with <c>ENOENT</c> (or <c>ENOTDIR</c> when <paramref name="notDirIsAbsent"/>), "is a symbolic
    /// link" on <c>ELOOP</c>, "cannot be read" on any other I/O or argument failure.
    /// </summary>
    private static (byte[]? Bytes, string? Reason) OpenAndRead(Func<int> open, bool notDirIsAbsent)
    {
        int fd;
        try
        {
            fd = open();
        }
        catch (NativeCallException ex) when (ex.Errno is Enoent || (notDirIsAbsent && ex.Errno is Enotdir))
        {
            return (null, null);
        }
        catch (NativeCallException ex) when (ex.Errno is Eloop)
        {
            return (null, "is a symbolic link");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return (null, "cannot be read");
        }

        return ReadOpen(fd);
    }

    // <errno.h> on Linux (the same values on x86_64 and aarch64).
    private const int Enoent = 2;
    private const int Enotdir = 20;
    private const int Eloop = 40;

    /// <summary>
    /// Linux: report.md read through one descriptor, under a deadline: opened with <c>O_NOFOLLOW</c> (a link on its last
    /// part fails the open) and <c>O_NONBLOCK</c>, checked on that descriptor to be a regular file, and read from it up
    /// to <see cref="ReportLimit"/> + 1 bytes, the cap checked on the bytes actually read; no check by path precedes the
    /// open. (bytes, null) is the report; (null, null) is none there; (null, reason) is a refusal.
    /// </summary>
    private static (byte[]? Bytes, string? Reason) ReadOnce(string path)
    {
        try
        {
            return ReadBudget.Default().Run(() => ReadHandle(path), out (byte[]? Bytes, string? Reason) read) ? read : (null, "did not answer in time");
        }
        catch (IOException)
        {
            return (null, "cannot be read");
        }
    }

    private static (byte[]? Bytes, string? Reason) ReadHandle(string path) =>
        OpenAndRead(() => NativeMethods.OpenNonBlocking(path, noFollow: true), notDirIsAbsent: true);

    /// <summary>
    /// Linux: the file open on <paramref name="fd"/> (closed here) checked on that descriptor to be a regular file and
    /// read up to <see cref="ReportLimit"/> + 1 bytes, the cap checked on the bytes actually read.
    /// </summary>
    private static (byte[]? Bytes, string? Reason) ReadOpen(int fd)
    {
        try
        {
            if (!NativeMethods.StatOf(fd).Regular)
            {
                return (null, "is not a regular file");
            }

            byte[] buffer = new byte[ReportLimit + 1];
            int total = NativeMethods.ReadFully(fd, buffer);
            return total > ReportLimit ? (null, "is larger than 1 MiB") : (buffer[..total], null);
        }
        catch (IOException)
        {
            return (null, "cannot be read");
        }
        finally
        {
            NativeMethods.Close(fd);
        }
    }

    /// <summary>
    /// Elsewhere (.NET 8 has no <c>O_NOFOLLOW</c> or file-type check on a handle without P/Invoke): the layered checks
    /// of <see cref="StatusFile"/>, which also re-check the length on the handle and stop the read one byte past it.
    /// Every zero-length entry is refused ("is empty or not a regular file"), an empty regular file too (#246): .NET
    /// reports a FIFO or a character device as length 0 without the Device attribute, and telling an empty regular file
    /// from one would need an lstat P/Invoke this fallback does not have. (On Linux an empty regular report.md is a report
    /// with nothing in it.) <see cref="StatusFile.ReadLimit"/> is <see cref="ReportLimit"/>, so the status reader's cap
    /// is the report's. Internal so tests call it directly on Linux to cover this fallback.
    /// </summary>
    internal static (byte[]? Bytes, string? Reason) ReadByPath(string path)
    {
        if (StatusFile.Exists(path) is false)
        {
            return (null, null);
        }

        StatusFile.Content content = StatusFile.Read(path);
        return content.Bytes is { } bytes ? (bytes, null) : (null, content.Problem ?? "does not exist");
    }

    /// <summary>
    /// Whether the run dir <paramref name="runDir"/> an index pointer names for <paramref name="run"/> may be continued:
    /// it is a real folder (no link on its last part) named <paramref name="run"/>, whose real path lies directly in
    /// the real <c>runs</c> folder of one of <paramref name="runsRoots"/> or in a track folder
    /// (<see cref="RunRecords.TryTrackOf"/>) of the real <paramref name="indexFolder"/>, and whose own status.json (read
    /// as <see cref="StatusFile"/> reads it) names <paramref name="run"/> as its run id. Any failure is a no.
    /// </summary>
    internal static bool Accepted(string runDir, string run, string indexFolder, IReadOnlyCollection<string> runsRoots) =>
        AcceptedRun(runDir, run, indexFolder, runsRoots) is not null;

    /// <summary>
    /// The real path <see cref="Accepted"/> validated for <paramref name="runDir"/>, or null when it is not accepted. The
    /// caller uses this path, never <paramref name="runDir"/>: a folder above the pointer's path swapped for a link after
    /// the check cannot lead the launcher into a run dir it never validated.
    /// </summary>
    internal static string? AcceptedRun(string runDir, string run, string indexFolder, IReadOnlyCollection<string> runsRoots) =>
        AcceptedRunDir(runDir, run, indexFolder, runsRoots)?.Path;

    /// <summary>
    /// <see cref="AcceptedRun"/> with what was validated (#245). On Linux the run dir's status.json is read through the
    /// run dir opened once (<see cref="ReadPinned"/>: <c>O_DIRECTORY|O_NOFOLLOW</c>, the descriptor the folder at the
    /// real path after the open, status.json read relative to it), and the result carries that folder's device, inode
    /// and birth time (#374 n2); off Linux status.json is read by path and nothing is pinned.
    /// </summary>
    internal static ValidatedRun? AcceptedRunDir(string runDir, string run, string indexFolder, IReadOnlyCollection<string> runsRoots)
    {
        try
        {
            if (!string.Equals(Path.GetFileName(runDir), run, StringComparison.Ordinal) || StatusFile.IsLink(runDir) || !Directory.Exists(runDir))
            {
                return null;
            }

            string real = ResolvedPath.Of(runDir);
            if (!string.Equals(Path.GetFileName(real), run, StringComparison.Ordinal) || Path.GetDirectoryName(real) is not { } parent)
            {
                return null;
            }

            bool v1 = runsRoots.Any(root => Path.IsPathFullyQualified(root) && SamePath(parent, ResolvedPath.Of(Path.Combine(root, "runs"))));
            bool v2 = Path.GetDirectoryName(parent) is { } trackParent && SamePath(trackParent, ResolvedPath.Of(indexFolder))
                      && RunRecords.TryTrackOf(Path.GetFileName(parent), out _);
            if (!v1 && !v2)
            {
                return null;
            }

            return StatusNamesRun(real, run);
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The real run dir <paramref name="real"/> accepted when its own status.json names <paramref name="run"/>: on Linux
    /// read through the run dir opened once (<see cref="ReadPinned"/>), the folder pinned (#245); off Linux by path
    /// (<see cref="StatusFile.ReadHere"/>), nothing pinned. Null otherwise.
    /// </summary>
    private static ValidatedRun? StatusNamesRun(string real, string run)
    {
        if (OperatingSystem.IsLinux())
        {
            return ReadPinned(real, run, expected: null, file: null).Folder is { } folder ? new ValidatedRun(real, folder) : null;
        }

        return NamesRun(StatusFile.ReadHere(Path.Combine(real, RunStatus.FileName)).Bytes, run) ? new ValidatedRun(real, Folder: null) : null;
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

    private static StatusIndexScan.Pointer? PointerOf(string folder, string name, ReadBudget budget)
    {
        StatusFile.Content content = StatusFile.Read(Path.Combine(folder, name), budget);
        return content.Bytes is { } bytes && StatusFile.ParseObject(bytes, out _) is { } doc ? StatusIndexScan.Parse(name, doc) : null;
    }
}
