// #243, #358: whether a workspace is in a git working tree, outside one, or unknown. "Git failed" is not "no git": a
// workspace is outside git only when git ran and found no repository along the path, or when no git marker (a `.git`
// entry that is not an empty folder, a `HEAD`, a `commondir`) exists in the workspace or any folder above it; every
// other failure of git is an unknown verdict, which the launcher treats as a repository it could not check (no
// `continue:` line, `git_metadata_verified: false`). The probe itself is RepoToken.ProbeAsync (before the worker) and
// RepoToken.Appeared (after it).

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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return found;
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
        EnumerationOptions options = new()
        {
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };
        try
        {
            return !Directory.EnumerateFileSystemEntries(path, "*", options).Any();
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
    internal static bool Appeared(IReadOnlyList<string>? before, string workspace)
    {
        if (before is null || Entries(workspace) is not { } after)
        {
            return true;
        }

        return after.Any(e => !before.Contains(e, StringComparer.Ordinal));
    }
}
