// A file of the state directory held exclusively while it is written (the wake log, K4; an orchestrator track's lock,
// T5): opened with FileShare.None, which .NET on Unix takes as an exclusive flock(2) (non-blocking), so one writer holds
// it at a time; a held file is tried again every Poll up to the caller's wait, then the open's IOException is thrown.
// Never through a link: a link at the path is refused, and on Linux anything but a regular file with one link, checked
// before every try; callers do not check again after the open. On Linux the open itself never follows a final link
// (m4, #257: O_NOFOLLOW with O_CREAT, then the stream opened on that same inode through /proc/self/fd), so it holds the
// inode at the path at the moment of the open, and every holder of one path holds the same inode as long as nothing
// replaces the path. The launcher never does; a same-user process could, but it can already write the state folder
// (0700, the user's own) directly, so a check of the path after the open would guard against nothing new.

namespace LeanWorker;

internal static class HeldFile
{
    /// <summary>
    /// How often a held file is tried again.
    /// </summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);

    // EPERM on Linux.
    private const int Eperm = 1;

    /// <summary>
    /// The file at <paramref name="path"/> opened readable and writable (made 0600 when missing) and held exclusively,
    /// tried again every <see cref="Poll"/> while another writer holds it, up to <paramref name="wait"/> on
    /// <paramref name="clock"/>. <paramref name="what"/> and <paramref name="rule"/> name what is written, for a refusal
    /// ("a wake line", " (K4)").
    /// </summary>
    public static async Task<FileStream> OpenAsync(string path, TimeProvider clock, TimeSpan wait, string what, string rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);
        FileStreamOptions options = new() { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = V2HomeFiles.Mode600;
        }

        long started = clock.GetTimestamp();
        while (true)
        {
            RefuseOther(path, what, rule);
            try
            {
                return Open(path, options);
            }
            catch (IOException) when (clock.GetElapsedTime(started) < wait)
            {
                // Held by another writer (or a passing failure; a link swapped in since the check fails the open with
                // ELOOP and is refused by the check of the next try): tried again.
            }

            await Task.Delay(Poll, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refuses a symbolic link at <paramref name="path"/> (an <see cref="IOException"/>).
    /// </summary>
    public static void RefuseLink(string path, string what, string rule)
    {
        if (!StatusFile.IsLink(path))
        {
            return;
        }

        throw new IOException($"{ContextLine.Escape(path)} is a symbolic link; {what} is not written through one{rule}");
    }

    /// <summary>
    /// Refuses a link at <paramref name="path"/>, and on Linux anything there but a regular file with one link (nothing
    /// there is fine).
    /// </summary>
    public static void RefuseOther(string path, string what, string rule)
    {
        RefuseLink(path, what, rule);
        if (!IsOther(path))
        {
            return;
        }

        throw new IOException($"{ContextLine.Escape(path)} is not a regular file with one link; {what} is not written to it{rule}");
    }

    /// <summary>
    /// Whether <see cref="RefuseOther"/> refuses <paramref name="path"/>: a symbolic link, or on Linux anything but a
    /// regular file with one link (nothing there is not).
    /// </summary>
    public static bool IsOther(string path)
    {
        return StatusFile.IsLink(path)
               || (OperatingSystem.IsLinux() && NativeMethods.EntryOf(path) is { } entry && !(entry.Type is EntryType.Regular && entry.Links <= 1));
    }

    /// <summary>
    /// One open of <paramref name="path"/>, held exclusively with <paramref name="options"/>. On Linux (m4) the file is
    /// first opened (made 0600 when missing) with <c>O_NOFOLLOW</c> (<see cref="NativeMethods.OpenOrCreateNoFollow"/>,
    /// no lock), and the stream is then opened through that descriptor's <c>/proc/self/fd</c> entry: the same inode,
    /// whatever is at the path by then, with .NET's own exclusive flock; the descriptor is closed after.
    /// </summary>
    private static FileStream Open(string path, FileStreamOptions options)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new FileStream(path, options);
        }

        int fd;
        try
        {
            fd = NativeMethods.OpenOrCreateNoFollow(path, (int)V2HomeFiles.Mode600);
        }
        catch (NativeCallException ex) when (ex.Errno is NativeCallException.Eacces or Eperm)
        {
            // As .NET's own open: no access is not a held file, so it is not waited for.
            throw new UnauthorizedAccessException(ex.Message, ex);
        }

        try
        {
            FileStreamOptions held = new() { Mode = FileMode.Open, Access = options.Access, Share = options.Share };
            return new FileStream("/proc/self/fd/" + fd.ToString(System.Globalization.CultureInfo.InvariantCulture), held);
        }
        finally
        {
            NativeMethods.Close(fd);
        }
    }
}
