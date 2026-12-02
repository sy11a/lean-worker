// A file of the state directory held exclusively while it is written (the wake log, K4; an orchestrator track's lock,
// T5): opened with FileShare.None, which .NET on Unix takes as an exclusive flock(2) (non-blocking), so one writer holds
// it at a time; a held file is tried again every Poll up to the caller's wait, then the open's IOException is thrown.
// Never through a link: a link at the path is refused, and on Linux anything but a regular file with one link, checked
// before every try (and by the caller again after the open).

namespace LeanWorker;

internal static class HeldFile
{
    /// <summary>
    /// How often a held file is tried again.
    /// </summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);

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
                return new FileStream(path, options);
            }
            catch (IOException) when (clock.GetElapsedTime(started) < wait)
            {
                // Held by another writer (or a passing failure): tried again.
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
        if (!OperatingSystem.IsLinux() || NativeMethods.EntryOf(path) is not { } entry || (entry.Type is EntryType.Regular && entry.Links <= 1))
        {
            return;
        }

        throw new IOException($"{ContextLine.Escape(path)} is not a regular file with one link; {what} is not written to it{rule}");
    }
}
