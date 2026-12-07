// The `<repo>` token in allowedTools / deniedTools: the launcher fills it with `git rev-parse --show-toplevel`
// so a Bash rule can name the absolute repo path without profiles or the price book needing one.

namespace LeanWorker;

internal static class RepoToken
{
    public const string Token = "<repo>";

    /// <summary>
    /// The absolute path of the git working tree that contains <paramref name="cwd"/>; null when git is missing,
    /// fails, or <paramref name="cwd"/> is not inside a working tree.
    /// </summary>
    public static async Task<string?> RootAsync(string cwd)
    {
        string? root = await Git.RunAsync(cwd, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (root is null)
        {
            return null;
        }

        root = root.Trim();
        return root.Length > 0 ? root : null;
    }

    /// <summary>
    /// #243, #358: the workspace's place towards git, taken before the worker. <c>Root</c>: the working tree's root
    /// (null unless inside one, as <see cref="RootAsync"/>). <c>Outside</c>: true only when the workspace is really
    /// outside git (<see cref="GitPlaces.Classify"/>); a null root with <c>Outside</c> false is an unknown verdict (git
    /// failed). <c>Entries</c>: the git markers (<c>.git</c>, <c>HEAD</c>, <c>commondir</c>; <see cref="GitPlaces"/>) along
    /// the path at that moment, for <see cref="Appeared"/>.
    /// </summary>
    public static async Task<(string? Root, bool Outside, IReadOnlyList<string>? Entries)> ProbeAsync(string workspace)
    {
        Git.Result? result = await Git.RunUntranslatedResultAsync(workspace, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        IReadOnlyList<string>? entries = GitPlaces.Entries(workspace);
        GitPlace place = GitPlaces.Classify(result, entries, workspace);
        string? root = place is GitPlace.Inside && result is not null ? result.Stdout.Trim() : null;
        return (root, place is GitPlace.Outside, entries);
    }

    /// <summary>
    /// #243: whether a git marker (a <c>.git</c>, <c>HEAD</c> or <c>commondir</c>) appeared along <paramref name="workspace"/>'s path since
    /// <paramref name="before"/> (from <see cref="ProbeAsync"/>), checked after the worker without running git; true
    /// when that cannot be told (<see cref="GitPlaces.Appeared"/>).
    /// </summary>
    public static bool Appeared(IReadOnlyList<string>? before, string workspace) => GitPlaces.Appeared(before, workspace);

    /// <summary>
    /// #376: the git markers in the launcher state folders <paramref name="tops"/> and the folders below them, taken before
    /// the worker, with the symbolic links to folders there (<see cref="GitPlaces.BelowWithLinks"/>; null when that cannot be
    /// judged), for <see cref="BelowVerdict"/>.
    /// </summary>
    public static IReadOnlyList<string>? MarkersBelow(IEnumerable<string> tops) => GitPlaces.BelowWithLinks(tops);

    /// <summary>
    /// #376 fix round 1: the run-end verdict over the launcher state folders <paramref name="tops"/> since
    /// <paramref name="before"/> (from <see cref="MarkersBelow"/>): unverified when a marker or a link appeared or a scan
    /// could not judge, and the notes to add (<see cref="GitPlaces.BelowVerdict"/>).
    /// </summary>
    public static (bool Unverified, List<string> Notes) BelowVerdict(IReadOnlyList<string>? before, IEnumerable<string> tops) => GitPlaces.BelowVerdict(before, tops);

    /// <summary>
    /// #376: the launcher state folders a run watches below its workspace (<see cref="GitPlaces.StateFolders"/>).
    /// </summary>
    public static List<string> StateFolders(string workspace, string? invoking, string runsRoot) => GitPlaces.StateFolders(workspace, invoking, runsRoot);

    /// <summary>
    /// Replaces every <see cref="Token"/> in each entry with <paramref name="root"/>. An entry containing
    /// <see cref="Token"/> is dropped when <paramref name="root"/> is not usable (never emit the literal token
    /// or a path that carries a shell or glob character). Order is kept; an entry equal to an earlier one after
    /// expansion is dropped (first kept).
    /// </summary>
    public static List<string> Expand(IEnumerable<string> entries, string? root)
        => ExpandCore(entries, root, static _ => null);

    /// <summary>
    /// Like <see cref="Expand"/>, but for deny lists: when <paramref name="root"/> is not usable, the first entry
    /// that contains <see cref="Token"/> stops the launch with a <see cref="LaunchException"/> (a dropped or
    /// broadened deny would lift a guard); entries without the token still pass through.
    /// </summary>
    public static List<string> ExpandDenied(IEnumerable<string> entries, string? root)
    {
        return ExpandCore(entries, root, entry =>
            throw new LaunchException($"deniedTools entry {entry} needs {Token}, but the working tree has no usable root: {root ?? "none"}"));
    }

    private static List<string> ExpandCore(IEnumerable<string> entries, string? root, Func<string, string?> onUnusableRoot)
    {
        bool usable = IsUsableRoot(root);
        List<string> kept = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string entry in entries)
        {
            string? value;
            if (entry.Contains(Token, StringComparison.Ordinal))
            {
                if (usable)
                {
                    value = entry.Replace(Token, root, StringComparison.Ordinal);
                }
                else
                {
                    value = onUnusableRoot(entry);
                    if (value is null)
                    {
                        continue;
                    }
                }
            }
            else
            {
                value = entry;
            }

            if (seen.Add(value))
            {
                kept.Add(value);
            }
        }
        return kept;
    }

    private static bool IsUsableRoot(string? root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        if (root[0] != '/')
        {
            return false;
        }

        if (root.Length is 1 || root[^1] == '/')
        {
            return false;
        }

        foreach (char c in root)
        {
            if (c is '*' or '?' or '[' or ']' or '(' or ')' or '{' or '}' or '\\' or '"' or '\'' or '$' or '`' or ' ' or '\t' or '\n' or '\r' or ':' or ',' or ';' or '|' or '&' or '<' or '>')
            {
                return false;
            }
        }
        return true;
    }
}