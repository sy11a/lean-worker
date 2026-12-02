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
    /// The run dir <paramref name="value"/> names: itself when it is a directory or no run id (the caller's own
    /// not-found error then names what was given); else the run dir the index's pointers name for that run id
    /// (<paramref name="env"/> gives the state directory, <see cref="StatusIndex.Folder"/>), or <paramref name="value"/>
    /// unchanged when none does. A pointer is not authenticated (a worker of the same user can write one), so the run
    /// dir it names is used only when <see cref="Accepted"/> (a real folder named for the run id, under one of
    /// <paramref name="runsRoots"/>' <c>runs</c> folders or a track folder of the index folder, whose own status.json
    /// names the run id); any other pointer is skipped, as if absent. Two different accepted run dirs under one run id
    /// are a <see cref="LaunchException"/> (exit 2): the caller names the run dir instead.
    /// </summary>
    public static string Resolve(string value, Func<string, string?> env, IReadOnlyCollection<string> runsRoots)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(runsRoots);
        if (Directory.Exists(value) || OwnerKeys.RunId(value) is not { } run || StatusIndex.Folder(env) is not { } folder)
        {
            return value;
        }

        ReadBudget budget = ReadBudget.Default();
        (List<string> names, _) = StatusIndex.List(folder, budget);
        IEnumerable<string> named = names.Order(StringComparer.Ordinal)
            .Select(name => PointerOf(folder, name, budget))
            .OfType<StatusIndexScan.Pointer>()
            .Where(p => string.Equals(p.RunId, run, StringComparison.Ordinal))
            .Select(p => p.RunDir)
            .Distinct(StringComparer.Ordinal)
            .Select(dir => budget.Run(() => AcceptedRun(dir, run, folder, runsRoots), out string? real) ? real : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<string> dirs = [.. named];
        return dirs.Count switch
        {
            0 => value,
            1 => dirs[0],
            _ => throw new LaunchException($"--continue-from {ContextLine.Escape(run)}: the run index names {dirs.Count.ToString(CultureInfo.InvariantCulture)} run dirs for that run id " +
                                           $"({string.Join(", ", dirs.Select(d => ContextLine.Escape(d)))}); pass the run dir instead"),
        };
    }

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
    public static string? MissingReport(string runDir)
    {
        _ = ReadReport(runDir, out string? problem);
        return problem;
    }

    /// <summary>
    /// The bytes of the report of the run in <paramref name="runDir"/> (<see cref="MissingReport"/>'s rules; an empty
    /// regular file gives none); a report the rules refuse is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    public static byte[] Report(string runDir) => ReadReport(runDir, out string? problem) ?? throw new LaunchException(problem!);

    /// <summary>
    /// <see cref="Report"/> as UTF-8 text, a leading byte order mark dropped.
    /// </summary>
    public static string ReportText(string runDir) => Json.Utf8.GetString(Report(runDir)).TrimStart((char)0xFEFF);

    /// <summary>
    /// The runs roots a <c>--continue-from</c> run id's pointer may lead into, known before the workspace is: the given
    /// runs root (<paramref name="runsRoot"/>, else <c>.lean-worker</c>) as an absolute path from <paramref name="cwd"/>
    /// and, when relative, from <paramref name="cwd"/>'s git root; without a given one, also the <c>.lean-worker</c> of
    /// every worktree of that repository (as <c>status --here</c> reads them).
    /// </summary>
    public static async Task<IReadOnlyCollection<string>> KnownRunsRootsAsync(string? runsRoot, string cwd)
    {
        string given = runsRoot ?? ".lean-worker";
        List<string> roots = [Path.GetFullPath(given, cwd)];
        if (!Path.IsPathFullyQualified(given) && await RepoToken.RootAsync(cwd).ConfigureAwait(false) is { } gitRoot)
        {
            roots.Add(Path.GetFullPath(given, gitRoot));
        }

        if (runsRoot is null)
        {
            roots.AddRange(await StatusScope.WorktreeRunsRootsAsync(cwd, roots[0], ReadBudget.Default()).ConfigureAwait(false));
        }

        return [.. roots.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Copies the report of the run in <paramref name="previousRunDir"/> to <c>previous-report.md</c> in
    /// <paramref name="inbox"/> (made when missing; an earlier copy is replaced) and returns the copy's path. The report
    /// is read under <see cref="MissingReport"/>'s rules again (a report the rules refuse is a
    /// <see cref="LaunchException"/>, exit 2), and the bytes read are what is written: a link never reaches the copy.
    /// </summary>
    public static string CopyReport(string previousRunDir, string inbox)
    {
        byte[] report = Report(previousRunDir);
        _ = Directory.CreateDirectory(inbox);
        string target = Path.Combine(inbox, PreviousReportFile);
        File.WriteAllBytes(target, report);
        return target;
    }

    /// <summary>
    /// The report.md in <paramref name="runDir"/> read under <see cref="MissingReport"/>'s rules, through the same read
    /// (Linux: one descriptor opened without following a link; elsewhere <see cref="ReadByPath"/>): (bytes, null) is
    /// the report, (null, null) none there, (null, reason) a refusal. W2/W3 read a v2 worker's own report.md with it.
    /// </summary>
    internal static (byte[]? Bytes, string? Reason) ReadRunReport(string runDir)
    {
        string path = Path.Combine(runDir, ReportFile);
        return OperatingSystem.IsLinux() ? ReadOnce(path) : ReadByPath(path);
    }

    /// <summary>
    /// <see cref="ReadRunReport"/> as trimmed UTF-8 text (a leading byte order mark dropped), or null with
    /// <paramref name="problem"/> null (none there) or the refusal's reason.
    /// </summary>
    internal static string? RunReportText(string runDir, out string? problem)
    {
        (byte[]? bytes, problem) = ReadRunReport(runDir);
        return bytes is null ? null : Json.Utf8.GetString(bytes).TrimStart((char)0xFEFF).Trim();
    }

    private static byte[]? ReadReport(string runDir, out string? problem)
    {
        string path = Path.Combine(runDir, ReportFile);
        string shown = ContextLine.Escape(Path.GetFullPath(path));
        (byte[]? bytes, string? reason) = ReadRunReport(runDir);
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

    private static (byte[]? Bytes, string? Reason) ReadHandle(string path)
    {
        int fd;
        try
        {
            fd = NativeMethods.OpenNonBlocking(path, noFollow: true);
        }
        catch (NativeCallException ex) when (ex.Errno is Enoent or Enotdir)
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
    /// Internal so tests call it directly on Linux to cover this fallback.
    /// </summary>
    internal static (byte[]? Bytes, string? Reason) ReadByPath(string path)
    {
        if (StatusFile.Exists(path) is false)
        {
            return (null, null);
        }

        // An empty regular file (not a link) is a report with nothing in it; the status reader refuses empty files.
        FileInfo info = new(path);
        if (!StatusFile.IsLink(path) && info.Exists && info.Length is 0 && !info.Attributes.HasFlag(FileAttributes.Device))
        {
            return ([], null);
        }

        StatusFile.Content content = StatusFile.Read(path);
        return content.Bytes is { } bytes && bytes.Length <= ReportLimit
            ? (bytes, null)
            : (null, content.Bytes is not null ? "is larger than 1 MiB" : content.Problem ?? "does not exist");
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
    internal static string? AcceptedRun(string runDir, string run, string indexFolder, IReadOnlyCollection<string> runsRoots)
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

            StatusFile.Content status = StatusFile.ReadHere(Path.Combine(real, RunStatus.FileName));
            return status.Bytes is { } bytes && StatusFile.ParseObject(bytes, out _) is { } doc
                   && string.Equals(Json.Str(doc["run"] as JsonObject, "id"), run, StringComparison.Ordinal)
                ? real
                : null;
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

    private static StatusIndexScan.Pointer? PointerOf(string folder, string name, ReadBudget budget)
    {
        StatusFile.Content content = StatusFile.Read(Path.Combine(folder, name), budget);
        return content.Bytes is { } bytes && StatusFile.ParseObject(bytes, out _) is { } doc ? StatusIndexScan.Parse(name, doc) : null;
    }
}
