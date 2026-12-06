// The real path of an absolute path, every symlink in it resolved (like `realpath -m`), so a guard compares where a
// path leads, not how it is spelled. The launcher's own copy of the harness's RealPath (issue #203): the launcher
// must not depend on the harness.

using System.Globalization;

namespace LeanWorker;

/// <summary>
/// Components are walked left to right from the root: <c>.</c> and empty ones are dropped; <c>..</c> goes to the parent
/// of the path resolved so far (the physical tree, not the spelling); a symlink component is replaced by its target's
/// components (from the root when the target is absolute, otherwise from the link's folder); any other component is
/// appended. A component that does not exist is appended as it is, so a path whose tail does not exist yet resolves to
/// its longest existing prefix's real path plus the rest.
/// </summary>
internal static class ResolvedPath
{
    /// <summary>
    /// The most symlinks one resolution follows (Linux's MAXSYMLINKS); more counts as a loop.
    /// </summary>
    public const int MaxLinks = 40;

    private const FileAttributes Missing = (FileAttributes)(-1);

    /// <summary>
    /// The real path of <paramref name="path"/>. Throws <see cref="LaunchException"/> (fail closed) when the path is
    /// not absolute, when more than <see cref="MaxLinks"/> symlinks are followed (a loop), or when a component cannot
    /// be examined or a link cannot be read.
    /// </summary>
    public static string Of(string path) => Resolve(path, followed: null);

    /// <summary>
    /// The real path of <paramref name="path"/> as <see cref="Of"/> gives it (failing closed and bounded the same way),
    /// and in <paramref name="links"/> every symlink the resolution followed, in order, each at its real location (the
    /// real path of its folder plus its own name, the link itself not followed), so a caller can judge where each hop
    /// of a chain sits, not only where the chain ends.
    /// </summary>
    public static string OfWithLinks(string path, out IReadOnlyList<string> links)
    {
        List<string> followed = [];
        string real = Resolve(path, followed);
        links = followed;
        return real;
    }

    private static string Resolve(string path, List<string>? followed)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new LaunchException($"{ContextLine.Escape(path)} is not an absolute path");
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
                throw new LaunchException($"more than {MaxLinks.ToString(CultureInfo.InvariantCulture)} symlinks resolving {ContextLine.Escape(path)} (a loop)");
            }

            followed?.Add(next);
            Push(pending, target);
            if (Path.IsPathFullyQualified(target))
            {
                current = Path.GetPathRoot(target) ?? "/";
            }
        }

        return current;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="dir"/> or under it (both real paths).
    /// </summary>
    public static bool IsAtOrUnder(string path, string dir)
    {
        ArgumentNullException.ThrowIfNull(path);
        string trimmed = Path.TrimEndingDirectorySeparator(dir);
        if (Path.EndsInDirectorySeparator(trimmed))
        {
            // The file system root ("/") keeps its separator: every absolute path is under it.
            return path.StartsWith(trimmed, StringComparison.Ordinal);
        }

        return string.Equals(path, trimmed, StringComparison.Ordinal)
            || path.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>
    /// A folder as it is spelled (made full) and as its real path, so a check holds for both.
    /// </summary>
    public static IEnumerable<string> Spellings(string folder)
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
            return Of(full);
        }
        catch (LaunchException)
        {
            // A folder that cannot be resolved excludes only its spelled form.
            return full;
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> itself (its last component, not followed: lstat) is a symlink; false when it does
    /// not exist. Throws <see cref="LaunchException"/> (fail closed) when it cannot be examined.
    /// </summary>
    public static bool IsLink(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            FileAttributes attributes = new FileInfo(path).Attributes;
            return attributes != Missing && attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"cannot examine {ContextLine.Escape(path)}: {ContextLine.Escape(ex.Message)}");
        }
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
    /// exist. Throws <see cref="LaunchException"/> when it cannot be examined.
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
                : throw new LaunchException($"the symlink {ContextLine.Escape(candidate)} has no readable target (resolving {ContextLine.Escape(path)})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"cannot resolve {ContextLine.Escape(path)} at {ContextLine.Escape(candidate)}: {ContextLine.Escape(ex.Message)}");
        }
    }
}
