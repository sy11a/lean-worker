using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The real /proc for <see cref="ListenerCheck"/> (Linux).
/// </summary>
internal sealed class RealListenerProc : IListenerProc
{
    public static readonly RealListenerProc Instance = new();

    private RealListenerProc()
    {
    }

    public uint EffectiveUid => NativeMethods.EffectiveUid();

    public string ReadNetTcp(bool ipv6) => File.ReadAllText(ipv6 ? "/proc/net/tcp6" : "/proc/net/tcp");

    public IEnumerable<int> Pids()
    {
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            string name = Path.GetFileName(dir);
            if (name.Length > 0 && name.All(c => char.IsAsciiDigit(c)) && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                yield return pid;
            }
        }
    }

    public string? ReadCgroup(int pid)
    {
        try
        {
            return File.ReadAllText(Path.Combine("/proc", pid.ToString(CultureInfo.InvariantCulture), "cgroup"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> FdTargets(int pid)
    {
        List<string> targets = [];
        try
        {
            foreach (string fd in Directory.EnumerateFileSystemEntries(Path.Combine("/proc", pid.ToString(CultureInfo.InvariantCulture), "fd")))
            {
                try
                {
                    if (new FileInfo(fd).LinkTarget is { } target)
                    {
                        targets.Add(target);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The descriptor closed meanwhile: it does not count.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The process ended, or it is not ours to read: what was seen so far is all there is.
        }

        return targets;
    }
}
