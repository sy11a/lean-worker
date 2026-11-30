// The file operations of `opencode2 install` and `opencode2 unit` (spec 0.5, S1): every file written atomically (a
// temp name in the same folder, flushed, renamed over), never through a link; folders and the binary link swapped in
// with rename(2), the old entry removed after the swap. Linux only (the callers check first).

using System.Security.Cryptography;

namespace LeanWorker;

internal static class V2HomeFiles
{
    public const UnixFileMode Mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const UnixFileMode Mode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode Mode644 = Mode600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    public const UnixFileMode Mode755 = Mode700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="path"/> atomically with <paramref name="mode"/>: a new file
    /// under a temp name in the same folder, flushed, then renamed over the path. A symlink, folder or other non-regular
    /// entry at the path refuses (<see cref="LaunchException"/>); the temp file never stays behind.
    /// </summary>
    public static void WriteAtomic(string path, byte[] content, UnixFileMode mode)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(content);
        if (OperatingSystem.IsWindows())
        {
            throw Unsupported();
        }

        RefuseNonRegularAt(path);
        ReplaceThroughTemp(path, $"cannot write {ContextLine.Escape(path)}", temp => WriteNewFile(temp, content, mode));
    }

    /// <summary>
    /// Creates <paramref name="path"/> (it must not exist) with <paramref name="content"/>, flushed to disk, mode
    /// <paramref name="mode"/>.
    /// </summary>
    private static void WriteNewFile(string path, byte[] content, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            throw Unsupported();
        }

        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode };
        using (FileStream stream = new(path, options))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        File.SetUnixFileMode(path, mode);
    }

    /// <summary>
    /// Has <paramref name="create"/> make the new entry under a temp name next to <paramref name="path"/>, then renames
    /// it over <paramref name="path"/> in one step; an I/O failure is a <see cref="LaunchException"/> starting with
    /// <paramref name="failure"/>, and the temp entry never stays behind.
    /// </summary>
    private static void ReplaceThroughTemp(string path, string failure, Action<string> create)
    {
        string temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".tmp-" + Token());
        try
        {
            create(temp);
            NativeMethods.Rename(temp, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"{failure}: {ContextLine.Escape(ex.Message)}");
        }
        finally
        {
            RemoveIfPresent(temp);
        }
    }

    /// <summary>
    /// Writes <paramref name="files"/> (relative paths already checked) into the new folder <paramref name="folder"/>:
    /// folders mode 755, files mode 644, none written twice.
    /// </summary>
    public static void WriteTree(string folder, IReadOnlyList<PluginFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (OperatingSystem.IsWindows())
        {
            throw Unsupported();
        }

        _ = Directory.CreateDirectory(folder, Mode755);
        foreach (PluginFile file in files)
        {
            string path = Path.Combine(folder, file.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!, Mode755);
            FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = Mode644 };
            using FileStream stream = new(path, options);
            stream.Write(file.Content);
        }
    }

    /// <summary>
    /// Refuses a symlink, folder or other non-regular entry at <paramref name="path"/> (nothing there is fine).
    /// </summary>
    public static void RefuseNonRegularAt(string path)
    {
        if (PluginPins.Entry(path) is not { } e || e.Type is EntryType.Regular)
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)} is {Kind(e.Type)}, not a regular file; remove it and run the command again (nothing is written through a link)");
    }

    /// <summary>
    /// Refuses a symlink, file or other non-folder entry at <paramref name="path"/> (nothing there is fine).
    /// </summary>
    public static void RefuseNonFolderAt(string path)
    {
        if (PluginPins.Entry(path) is not { } e || e.Type is EntryType.Directory)
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)} in the v2 home is {Kind(e.Type)}, not a folder; remove it and install again");
    }

    /// <summary>
    /// Puts the folder <paramref name="fresh"/> at <paramref name="target"/>: an entry already there is renamed aside,
    /// <paramref name="fresh"/> renamed into place, and the old entry removed (put back if the second rename fails).
    /// </summary>
    public static void Swap(string fresh, string target)
    {
        string? aside = null;
        if (PluginPins.Entry(target) is not null)
        {
            aside = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileName(target) + ".old-" + Token());
            NativeMethods.Rename(target, aside);
        }

        try
        {
            NativeMethods.Rename(fresh, target);
        }
        catch (IOException)
        {
            if (aside is not null)
            {
                NativeMethods.Rename(aside, target);
            }

            throw;
        }

        if (aside is null)
        {
            return;
        }

        RemoveIfPresent(aside);
    }

    /// <summary>
    /// Points the link <paramref name="link"/> at <paramref name="target"/> atomically: a new link under a temp name in
    /// the same folder, renamed over the old one. A folder at <paramref name="link"/> refuses.
    /// </summary>
    public static void ReplaceLink(string link, string target)
    {
        if (PluginPins.Entry(link) is { Type: EntryType.Directory })
        {
            throw new LaunchException($"{ContextLine.Escape(link)} is a folder, not the link to the binary; remove it and install again");
        }

        ReplaceThroughTemp(link, $"cannot point {ContextLine.Escape(link)} at {ContextLine.Escape(target)}", temp => File.CreateSymbolicLink(temp, target));
    }

    /// <summary>
    /// Removes <paramref name="path"/> when it exists: a folder with its content (links inside are removed, not
    /// followed), anything else as one entry (a symlink itself, never its target).
    /// </summary>
    public static void RemoveIfPresent(string path)
    {
        switch (PluginPins.Entry(path)?.Type)
        {
            case null:
                return;
            case EntryType.Directory:
                {
                    Directory.Delete(path, recursive: true);
                    return;
                }

            default:
                {
                    File.Delete(path);
                    return;
                }
        }
    }

    /// <summary>
    /// The refusal of a file operation off Unix (the v2 home's modes and links are Unix ones).
    /// </summary>
    public static LaunchException Unsupported() => new("the opencode2 commands run on Linux only");

    /// <summary>
    /// A random name part for temp entries.
    /// </summary>
    public static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static string Kind(EntryType type)
    {
        return type switch
        {
            EntryType.Symlink => "a symlink",
            EntryType.Directory => "a folder",
            EntryType.Regular => "a regular file",
            _ => "a device, FIFO or socket",
        };
    }
}
