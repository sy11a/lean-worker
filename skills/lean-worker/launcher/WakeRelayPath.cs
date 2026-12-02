// Where the wake's msg-relay is when runtime.json names no wake.relay (spec K3, review P3-09 M4). .NET's Process looks
// a bare file name up in the host's folder and the current directory before PATH, and a relative PATH entry resolves
// against the current directory too: both are the run's repository as often as not, which a worker can write. So the
// launcher never hands Process a bare name: it searches PATH itself, only its absolute entries, and takes the first
// msg-relay there whose real path (every symlink resolved) and every link on the way to it lie outside the run's
// repository, worktree and run dir, and that is a regular file with an execute bit. Its real path is what runs. None
// found: no relay route (the wake stays undelivered for the handoff).

namespace LeanWorker;

internal static class WakeRelayPath
{
    /// <summary>
    /// The real path of <see cref="WakeSender.RelayCommand"/> on <paramref name="path"/> (a PATH value; null: none)
    /// outside every one of <paramref name="excluded"/> (absolute folders; empty ones are skipped), or null when no
    /// absolute entry holds one. Never throws.
    /// </summary>
    public static string? Find(string? path, IReadOnlyList<string> excluded)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        List<string> roots = [.. excluded.Where(e => e.Length > 0 && Path.IsPathFullyQualified(e)).SelectMany(e => Spellings(e))];
        foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Candidate(entry, roots) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// The real path of msg-relay in the PATH entry <paramref name="entry"/> when it qualifies, else null.
    /// </summary>
    private static string? Candidate(string entry, List<string> roots)
    {
        if (!Path.IsPathFullyQualified(entry))
        {
            return null;
        }

        try
        {
            string spelled = Path.GetFullPath(Path.Join(entry, WakeSender.RelayCommand));
            if (Inside(spelled, roots))
            {
                return null;
            }

            string real = ResolvedPath.OfWithLinks(spelled, out IReadOnlyList<string> links);
            if (Inside(real, roots) || links.Any(link => Inside(link, roots)))
            {
                return null;
            }

            return Runnable(real) ? real : null;
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // An entry that cannot be examined is skipped, like one without msg-relay.
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="real"/> (no symlink left in it) is a regular file with an execute bit.
    /// </summary>
    private static bool Runnable(string real)
    {
        if (OperatingSystem.IsLinux())
        {
            if (NativeMethods.EntryOf(real) is not { } entry || entry.Type is not EntryType.Regular)
            {
                return false;
            }
        }
        else if (!File.Exists(real))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(real) & Execute) is not UnixFileMode.None;
    }

    private static bool Inside(string path, List<string> roots) => roots.Exists(root => ResolvedPath.IsAtOrUnder(path, root));

    /// <summary>
    /// A folder as it is spelled (made full) and as its real path, so a check holds for both.
    /// </summary>
    private static IEnumerable<string> Spellings(string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        yield return full;
        string real = RealOrSelf(full);
        if (string.Equals(real, full, StringComparison.Ordinal))
        {
            yield break;
        }

        yield return real;
    }

    /// <summary>
    /// The real path of <paramref name="full"/>, or <paramref name="full"/> itself when it cannot be resolved.
    /// </summary>
    private static string RealOrSelf(string full)
    {
        try
        {
            return ResolvedPath.Of(full);
        }
        catch (LaunchException)
        {
            return full;
        }
    }
}
