using System.Globalization;

namespace LeanWorker.Harness;

/// <summary>
/// Issue #203: the real path of an absolute path, with a symlink in any component resolved (like <c>realpath -m</c>),
/// so the harness guard compares where a path really leads, not its spelling. Components are walked left to right
/// from the root: <c>.</c> and empty ones are dropped; <c>..</c> goes to the parent of the path resolved so far (so it
/// follows the physical tree, not the spelling); a component that is a symlink is replaced by its target's components
/// (from the root when the target is absolute, otherwise from the link's folder); any other component is appended.
/// A component that does not exist is appended as it is, so a path whose tail does not exist yet resolves to its
/// longest existing prefix's real path plus the rest.
/// </summary>
internal static class RealPath
{
    /// <summary>
    /// The most symlinks one resolution follows (Linux's MAXSYMLINKS); more counts as a loop.
    /// </summary>
    public const int MaxLinks = 40;

    private const FileAttributes Missing = (FileAttributes)(-1);

    /// <summary>
    /// The real path of <paramref name="path"/>. Throws <see cref="InvalidOperationException"/> (fail closed) when the
    /// path is not absolute, when more than <see cref="MaxLinks"/> symlinks are followed (a loop) or when a component
    /// cannot be examined or a link cannot be read.
    /// </summary>
    public static string Resolve(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException("harness guard: " + path + " is not an absolute path; nothing is started");
        }

        Stack<string> pending = new();
        Push(pending, path);
        string current = Path.GetPathRoot(path) ?? "/";
        int links = 0;
        while (pending.Count > 0)
        {
            string component = pending.Pop();
            if (component is "" or ".")
            {
                continue;
            }

            if (component is "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            string next = Path.Join(current, component);
            string? target = LinkTargetOf(next, path);
            if (target is null)
            {
                current = next;
                continue;
            }

            if (++links > MaxLinks)
            {
                throw new InvalidOperationException("harness guard: more than " + MaxLinks.ToString(CultureInfo.InvariantCulture) + " symlinks resolving " + path + " (a loop); nothing is started");
            }

            Push(pending, target);
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target) ?? "/";
            }
        }

        return current;
    }

    private static void Push(Stack<string> pending, string path)
    {
        string[] components = path.Split(Path.DirectorySeparatorChar);
        for (int i = components.Length - 1; i >= 0; i--)
        {
            pending.Push(components[i]);
        }
    }

    /// <summary>
    /// The target of <paramref name="candidate"/> when it is a symlink; null when it is something else or does not
    /// exist. Throws <see cref="InvalidOperationException"/> when it cannot be examined.
    /// </summary>
    private static string? LinkTargetOf(string candidate, string path)
    {
        try
        {
            FileInfo info = new(candidate);
            FileAttributes attributes = info.Attributes;
            if (attributes == Missing || !attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            string? target = info.LinkTarget;
            return target is { Length: > 0 }
                ? target
                : throw new InvalidOperationException("harness guard: the symlink " + candidate + " has no readable target resolving " + path + "; nothing is started");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("harness guard: cannot resolve " + path + " at " + candidate + " (" + ex.GetType().Name + ": " + ex.Message + "); nothing is started", ex);
        }
    }
}
