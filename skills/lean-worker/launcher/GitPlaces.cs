// #243, #358: whether a workspace is in a git working tree, outside one, or unknown. "Git failed" is not "no git": a
// workspace is outside git only when git ran and found no repository along the path, or when no git marker (a `.git`
// entry that is not an empty folder, a `HEAD`, a `commondir`) exists in the workspace or any folder above it; every
// other failure of git is an unknown verdict, which the launcher treats as a repository it could not check (no
// `continue:` line, `git_metadata_verified: false`). The probe itself is RepoToken.ProbeAsync (before the worker) and
// RepoToken.Appeared (after it).

using System.Globalization;

namespace LeanWorker;

/// <summary>
/// #243, #358: the workspace's place towards git, from git's own answer and the git markers along the path.
/// <para>
/// A marker is, in the workspace or any folder above it (each name checked with an lstat, so only search permission on
/// the folders is needed, as git needs): an entry named <c>.git</c> (file, folder or link, a dangling one included)
/// unless it is an empty real folder (what <see cref="FloorV2"/>'s mask leaves behind; git skips it too); an entry
/// named <c>HEAD</c> or <c>commondir</c> (git takes a folder that is itself a git dir, an implicit bare repository:
/// a valid <c>HEAD</c> with <c>objects/</c> and <c>refs/</c>, or a <c>commondir</c>). A <c>.git</c> folder that cannot
/// be listed counts as a marker; a name whose lstat fails for another reason than "does not exist" makes the whole
/// path "cannot be judged" (<see cref="Entries"/> null).
/// </para>
/// <para>
/// Stated limits: (gap 1) a marker that already existed and that git ignored (an empty or invalid parent <c>.git</c>
/// folder, a dangling parent <c>.git</c> link, a stray parent <c>HEAD</c>) and is repaired or filled in place during
/// the run is not "new" (an empty <c>.git</c> folder that is filled is: it was recorded as no marker); repairing one
/// above the workspace needs a write outside it. (gap 2) with <c>GIT_CEILING_DIRECTORIES</c> or a filesystem boundary
/// git itself finds no repository past it, and neither does a continuation in the same environment; one that drops the
/// ceiling may. A bare repository: a <c>HEAD</c> or <c>commondir</c> in the workspace makes it Unknown whatever git said
/// (a plain file named <c>HEAD</c> in a folder outside git too: the safe class); one above it with git's "not a git
/// repository (or any" is Outside, as for a parent <c>.git</c> git did not take. The after-pass
/// (<see cref="Appeared"/>) runs once, right after the worker exits: a process the worker left running can still
/// create a marker afterwards.
/// </para>
/// </summary>
internal static class GitPlaces
{
    /// <summary>
    /// The entry names watched in every folder from the workspace up: git's <c>.git</c>, and the two by which git takes
    /// a folder that is itself a git dir.
    /// </summary>
    private static readonly string[] _markers = [".git", "HEAD", "commondir"];

    private const string DotGit = ".git";

    /// <summary>
    /// A plain listing of one folder: dot entries included, an entry that cannot be read an error, nothing recursed.
    /// </summary>
    private static readonly EnumerationOptions _listing = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// The start of git's message when its discovery walked up the whole path and found no repository ("not a git
    /// repository (or any of the parent directories)", "... (or any parent up to mount point ...)"). A broken
    /// <c>gitdir:</c> file gives "not a git repository: &lt;path&gt;" instead, which is not this.
    /// </summary>
    private const string NoRepositoryFound = "not a git repository (or any";

    /// <summary>
    /// The exit code git gives with a fatal error, the "not a git repository" one included.
    /// </summary>
    private const int Fatal = 128;

    /// <summary>
    /// The rule (#243, #358), over <c>git rev-parse --show-toplevel</c> run in <paramref name="workspace"/> (its
    /// messages untranslated; null when git did not start or did not finish) and the git markers along the path
    /// (<see cref="Entries"/>). <see cref="GitPlace.Inside"/>: git exited 0 and named a root.
    /// <see cref="GitPlace.Outside"/>: git did not, and no marker exists in the workspace or any folder above it; or git
    /// ran, exited 128 with "not a git repository (or any ..." (its discovery found no repository) and the workspace
    /// itself has no marker. <see cref="GitPlace.Unknown"/>: everything else — git not started, a timeout, a
    /// dubious-ownership refusal, a corrupt config or <c>gitdir:</c> file, "must be run in a work tree" (a bare
    /// repository), a name on the path that cannot be judged, a marker in the workspace that git did not take (a
    /// <c>.git</c>, a <c>HEAD</c>, a <c>commondir</c>).
    /// </summary>
    internal static GitPlace Classify(Git.Result? result, IReadOnlyList<string>? entries, string workspace)
    {
        if (result is { ExitCode: 0 } ok && ok.Stdout.Trim().Length > 0)
        {
            return GitPlace.Inside;
        }

        if (entries is null)
        {
            return GitPlace.Unknown;
        }

        if (entries.Count is 0)
        {
            return GitPlace.Outside;
        }

        string here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        bool own = entries.Any(e => string.Equals(Path.GetDirectoryName(e), here, StringComparison.Ordinal));
        bool noRepository = result is { ExitCode: Fatal } failed && failed.Stderr.Contains(NoRepositoryFound, StringComparison.Ordinal);
        return noRepository && !own ? GitPlace.Outside : GitPlace.Unknown;
    }

    /// <summary>
    /// The git markers (see the class) in <paramref name="workspace"/> and every folder above it, as full paths, the
    /// workspace's first and, per folder, <c>.git</c>, <c>HEAD</c>, <c>commondir</c>; an empty real <c>.git</c> folder is
    /// left out (so one filled later is new), one that cannot be listed is in. Null when a name cannot be judged (its
    /// lstat failed for another reason than "does not exist").
    /// </summary>
    internal static IReadOnlyList<string>? Entries(string workspace)
    {
        List<string> found = [];
        try
        {
            for (string? dir = Path.GetFullPath(workspace); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                AddMarkers(dir, found);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return found;
    }

    /// <summary>
    /// Adds the git markers (see the class) in <paramref name="dir"/> itself to <paramref name="found"/>; throws when a
    /// name cannot be judged.
    /// </summary>
    private static void AddMarkers(string dir, List<string> found)
    {
        foreach (string name in _markers)
        {
            string path = Path.Combine(dir, name);
            if (KindOf(dir, name) is not { } kind)
            {
                continue;
            }

            if (name is DotGit && kind is EntryType.Directory && IsEmptyFolder(path))
            {
                continue;
            }

            found.Add(path);
        }
    }

    /// <summary>
    /// #376: how many levels below a state folder <see cref="Below"/> looks: the folder itself, its children (the inbox,
    /// the runs folder) and theirs (a task's folder, a run dir).
    /// </summary>
    internal const int BelowDepth = 2;

    /// <summary>
    /// #376: the most folders <see cref="Below"/> examines; more is a path it cannot judge.
    /// </summary>
    internal const int BelowFolders = 100_000;

    /// <summary>
    /// #376: the git markers (see the class) in each of <paramref name="tops"/> (launcher state folders: the workspace's
    /// <c>.lean-worker</c>, the runs root) and in every real folder below one, <see cref="BelowDepth"/> levels down, as full
    /// paths, sorted. A top is taken at its real path (as a later launch resolves it); below it no link is followed (a
    /// symlinked folder is not entered; a <c>.git</c> link is a marker). A top that does not exist has none. Null when a
    /// name cannot be judged, a folder cannot be listed, or more than <see cref="BelowFolders"/> folders lie there.
    /// </summary>
    internal static IReadOnlyList<string>? Below(IEnumerable<string> tops) => Scan(tops, links: false);

    /// <summary>
    /// #376 fix round 1: <see cref="Below"/>'s markers and, as full paths too, every symbolic link to a folder (or a
    /// dangling one) found in the folders it lists (still never entered): a link below <c>.lean-worker</c> would move a
    /// later launch's root (the review's M1). A link named <c>.git</c>, <c>HEAD</c> or <c>commondir</c> is a marker
    /// either way; any other name in the list is a link (<see cref="IsMarker"/>).
    /// </summary>
    internal static IReadOnlyList<string>? BelowWithLinks(IEnumerable<string> tops) => Scan(tops, links: true);

    /// <summary>
    /// Whether an entry of <see cref="BelowWithLinks"/> is a git marker (by its name), not a link.
    /// </summary>
    internal static bool IsMarker(string entry) => _markers.Contains(Path.GetFileName(entry), StringComparer.Ordinal);

    private static IReadOnlyList<string>? Scan(IEnumerable<string> tops, bool links)
    {
        ArgumentNullException.ThrowIfNull(tops);
        SortedSet<string> found = new(StringComparer.Ordinal);
        int folders = 0;
        try
        {
            foreach (string top in tops)
            {
                string real = ResolvedPath.Of(Path.GetFullPath(top));
                if (NativeKind(real) is not EntryType.Directory)
                {
                    continue;
                }

                Queue<(string Dir, int Depth)> pending = new([(real, 0)]);
                while (pending.TryDequeue(out (string Dir, int Depth) next))
                {
                    if (++folders > BelowFolders)
                    {
                        return null;
                    }

                    List<string> here = [];
                    AddMarkers(next.Dir, here);
                    found.UnionWith(here);
                    if (next.Depth < BelowDepth)
                    {
                        foreach (string child in RealFolders(next.Dir))
                        {
                            pending.Enqueue((child, next.Depth + 1));
                        }

                        if (links)
                        {
                            found.UnionWith(FolderLinks(next.Dir));
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or LaunchException)
        {
            return null;
        }

        return [.. found];
    }

    /// <summary>
    /// #376: whether a git marker appeared below <paramref name="tops"/> (<see cref="Below"/>) since
    /// <paramref name="before"/> was taken; true, too, when either scan could not judge.
    /// </summary>
    internal static bool AppearedBelow(IReadOnlyList<string>? before, IEnumerable<string> tops) => NewSince(before, Below(tops));

    /// <summary>
    /// #376: the note when a git marker appeared in the launcher's state folders below the workspace during the run (or
    /// the scan could not tell).
    /// </summary>
    internal const string MarkerAppearedNote = "git: a git marker (.git, HEAD, commondir) appeared in the launcher's state folders (.lean-worker, the runs root) during the run, " +
                                               "or they could not be scanned; its git metadata is not verified and the next launch from there is refused until it is removed";

    /// <summary>
    /// The most entries a note names; the rest are counted.
    /// </summary>
    private const int Named = 5;

    /// <summary>
    /// #376 fix round 1: the run-end verdict over the launcher state folders <paramref name="tops"/>, against
    /// <paramref name="before"/> (<see cref="BelowWithLinks"/> taken before the worker; null when it could not judge):
    /// <c>Unverified</c> when a git marker or a symbolic link to a folder appeared, or either scan could not judge; the
    /// <c>Notes</c> name what appeared (<see cref="MarkerAppearedNote"/> for markers and a scan that could not judge, a
    /// note naming each new link) and, not blamed on the run (m3), the markers and links that were there before it.
    /// </summary>
    internal static (bool Unverified, List<string> Notes) BelowVerdict(IReadOnlyList<string>? before, IEnumerable<string> tops)
    {
        List<string> notes = [];
        if (before is { Count: > 0 })
        {
            notes.Add("git: before the run the launcher's state folders already held " + Names([.. before]) +
                      " (not made by this run; a later --task or --continue-from launch whose path crosses a git marker among them is refused, " +
                      "as is one through a link below the runs root, or for --task below .lean-worker; a link that is the runs root itself " +
                      "is followed while it stays inside its workspace, #373)");
        }

        IReadOnlyList<string>? after = before is null ? null : BelowWithLinks(tops);
        if (before is null || after is null)
        {
            notes.Add(MarkerAppearedNote);
            return (true, notes);
        }

        string[] added = [.. after.Where(e => !before.Contains(e, StringComparer.Ordinal))];
        if (added.Any(e => IsMarker(e)))
        {
            notes.Add(MarkerAppearedNote);
        }

        string[] newLinks = [.. added.Where(e => !IsMarker(e))];
        if (newLinks.Length > 0)
        {
            notes.Add("git: a symbolic link to a folder appeared in the launcher's state folders (.lean-worker, the runs root) during the run: " + Names(newLinks) +
                      "; its git metadata is not verified, and a later launch whose path follows it is refused until it is removed");
        }

        return (added.Length > 0, notes);
    }

    private static string Names(string[] entries)
    {
        string named = string.Join(", ", entries.Take(Named).Select(e => ContextLine.Escape(e)));
        return entries.Length > Named ? named + " and " + (entries.Length - Named).ToString(CultureInfo.InvariantCulture) + " more" : named;
    }

    /// <summary>
    /// Whether <paramref name="after"/> holds a marker <paramref name="before"/> did not; true when either is null (a
    /// scan that could not judge).
    /// </summary>
    private static bool NewSince(IReadOnlyList<string>? before, IReadOnlyList<string>? after)
    {
        if (before is null || after is not { } now)
        {
            return true;
        }

        return now.Any(e => !before.Contains(e, StringComparer.Ordinal));
    }

    /// <summary>
    /// The type of <paramref name="path"/> itself (not followed); null when it does not exist.
    /// </summary>
    private static EntryType? NativeKind(string path)
        => Path.GetDirectoryName(path) is { } dir ? KindOf(dir, Path.GetFileName(path)) : EntryType.Directory;

    /// <summary>
    /// The real folders directly in <paramref name="dir"/> (a symlink, even to a folder, is left out: never followed).
    /// Throws when <paramref name="dir"/> cannot be listed.
    /// </summary>
    private static IEnumerable<string> RealFolders(string dir)
        => [.. new DirectoryInfo(dir).EnumerateDirectories("*", _listing).Where(d => d.LinkTarget is null && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)).Select(d => d.FullName)];

    /// <summary>
    /// #376 fix round 1: the symbolic links directly in <paramref name="dir"/> that lead to a folder or nowhere (a link to a
    /// file is left out), not followed further; a marker name is left to <see cref="AddMarkers"/>. Throws when
    /// <paramref name="dir"/> cannot be listed.
    /// </summary>
    private static List<string> FolderLinks(string dir)
    {
        IEnumerable<FileSystemInfo> links = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", _listing)
            .Where(e => e.LinkTarget is not null && !_markers.Contains(e.Name, StringComparer.Ordinal) && LeadsToFolderOrNowhere(e));
        return [.. links.Select(e => e.FullName)];
    }

    /// <summary>
    /// #376 fix round 3: whether the symbolic link <paramref name="link"/> leads to a folder or nowhere (dangling, a loop, a
    /// path through a non-folder): judged by a stat that follows it and reports "missing", never by <see cref="File.Exists"/>
    /// (true for a dangling link on Linux). Linux: statx following the link (<see cref="NativeMethods.TargetOf"/>); a link
    /// to a regular file or to another kind of entry (a FIFO, a device) is left out; a stat that fails otherwise throws
    /// (the scan cannot judge). Elsewhere: the final target (<see cref="FileSystemInfo.ResolveLinkTarget"/>) is a folder or
    /// does not exist; a target that cannot be resolved counts as nowhere.
    /// </summary>
    private static bool LeadsToFolderOrNowhere(FileSystemInfo link)
    {
        if (OperatingSystem.IsLinux())
        {
            return NativeMethods.TargetOf(link.FullName) is null or EntryType.Directory;
        }

        try
        {
            return link.ResolveLinkTarget(returnFinalTarget: true) is not { } target || Directory.Exists(target.FullName) || !Path.Exists(target.FullName);
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// #376 fix round 3: the type of the entry <paramref name="path"/> itself (an lstat, never followed); null when it does
    /// not exist. Throws when it cannot be examined.
    /// </summary>
    internal static EntryType? EntryKind(string path) => NativeKind(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));

    /// <summary>
    /// #376: the launcher state folders a run watches below its workspace: <paramref name="workspace"/>'s
    /// <c>.lean-worker</c>, the invoking repository's with <c>--worktree</c> (<paramref name="invoking"/>, null without),
    /// and the runs root (<paramref name="runsRoot"/>, from the cwd when relative), each once.
    /// </summary>
    internal static List<string> StateFolders(string workspace, string? invoking, string runsRoot)
    {
        string?[] tops = [Path.Combine(workspace, ".lean-worker"), invoking is null ? null : Path.Combine(invoking, ".lean-worker"), Path.GetFullPath(runsRoot)];
        return [.. tops.OfType<string>().Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The type of <paramref name="name"/> in <paramref name="dir"/> itself (not followed), null when it does not exist.
    /// Linux: an lstat (<see cref="NativeMethods.EntryOf"/>, search permission on the path only); any other failure throws.
    /// Elsewhere (no statx): a listing of <paramref name="dir"/> for that name, which needs read permission on it.
    /// </summary>
    private static EntryType? KindOf(string dir, string name)
    {
        if (OperatingSystem.IsLinux())
        {
            return NativeMethods.EntryOf(Path.Combine(dir, name))?.Type;
        }

        EnumerationOptions options = new()
        {
            AttributesToSkip = FileAttributes.None, // a dot entry is "hidden" on Unix; the default would skip it
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            MatchType = MatchType.Simple,
            // MatchCasing left at PlatformDefault (case-insensitive on macOS and Windows): git on a case-insensitive
            // volume finds `.GIT` or `head`, so this listing must too; over-reporting on a case-sensitive volume fails closed.
            ReturnSpecialDirectories = false,
        };
        FileSystemInfo? found = new DirectoryInfo(dir).EnumerateFileSystemInfos(name, options).FirstOrDefault();
        return found switch
        {
            null => null,
            { LinkTarget: not null } => EntryType.Symlink,
            DirectoryInfo => EntryType.Directory,
            _ => EntryType.Regular,
        };
    }

    /// <summary>
    /// Whether the real folder <paramref name="path"/> has no entry; false when it cannot be listed (it counts as
    /// present).
    /// </summary>
    private static bool IsEmptyFolder(string path)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(path, "*", _listing).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a git marker appeared along <paramref name="workspace"/>'s path since <paramref name="before"/>
    /// (<see cref="Entries"/>) was taken: a new <c>.git</c>, <c>HEAD</c> or <c>commondir</c>, or a <c>.git</c> folder
    /// that was empty and is filled now. True, too, when a name cannot be judged now or could not be before (the caller
    /// cannot tell).
    /// </summary>
    internal static bool Appeared(IReadOnlyList<string>? before, string workspace) => NewSince(before, before is null ? null : Entries(workspace));
}
