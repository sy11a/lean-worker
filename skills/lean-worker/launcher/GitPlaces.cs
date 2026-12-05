// #243, #358: whether a workspace is in a git working tree, outside one, or unknown. "Git failed" is not "no git": a
// workspace is outside git only when git ran and found no repository along the path, or when no `.git` entry exists
// in the workspace or any folder above it; every other failure of git is an unknown verdict, which the launcher treats
// as a repository it could not check (no `continue:` line, `git_metadata_verified: false`). The probe itself is
// RepoToken.ProbeAsync (before the worker) and RepoToken.Appeared (after it).

namespace LeanWorker;

internal static class GitPlaces
{
    /// <summary>
    /// The entry name git looks for in every folder from the workspace up.
    /// </summary>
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
    /// messages untranslated; null when git did not start or did not finish) and the <c>.git</c> entries along the
    /// path (<see cref="Entries"/>). <see cref="GitPlace.Inside"/>: git exited 0 and named a root.
    /// <see cref="GitPlace.Outside"/>: git did not, and no <c>.git</c> entry (file, folder or link) exists in the
    /// workspace or any folder above it; or git ran, exited 128 with "not a git repository (or any ..." (its discovery
    /// found no repository) and the workspace itself has no <c>.git</c> entry. <see cref="GitPlace.Unknown"/>:
    /// everything else — git not started, a timeout, a dubious-ownership refusal, a corrupt config or <c>gitdir:</c>
    /// file, a folder of the path that cannot be listed, a <c>.git</c> entry in the workspace that git did not take.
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
    /// The <c>.git</c> entries (any kind, a dangling link included) in <paramref name="workspace"/> and every folder
    /// above it, as full paths; null when a folder of the path cannot be listed (the caller cannot tell).
    /// </summary>
    internal static IReadOnlyList<string>? Entries(string workspace)
    {
        EnumerationOptions options = new()
        {
            AttributesToSkip = FileAttributes.None, // a dot entry is "hidden" on Unix; the default would skip it
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            MatchType = MatchType.Simple,
            ReturnSpecialDirectories = false,
        };
        List<string> found = [];
        try
        {
            for (string? dir = Path.GetFullPath(workspace); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                found.AddRange(Directory.EnumerateFileSystemEntries(dir, DotGit, options));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        return found;
    }

    /// <summary>
    /// Whether a <c>.git</c> entry appeared along <paramref name="workspace"/>'s path since <paramref name="before"/>
    /// (<see cref="Entries"/>) was taken. True, too, when the path cannot be listed now or could not be before (the
    /// caller cannot tell).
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
