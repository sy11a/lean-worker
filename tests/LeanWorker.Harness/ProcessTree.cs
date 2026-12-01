using System.Globalization;

namespace LeanWorker.Harness;

/// <summary>
/// The descendants of a process, read from <c>/proc/&lt;pid&gt;/stat</c> (P3-05 measurement 8: what the server starts
/// outside the tool-shell sandbox).
/// </summary>
internal static class ProcessTree
{
    /// <summary>
    /// Every live descendant of <paramref name="root"/>: its pid, parent and command name.
    /// </summary>
    public static List<(int Pid, int Parent, string Name)> Descendants(int root)
    {
        List<(int Pid, int Parent, string Name)> all = [];
        foreach (string dir in Directory.GetDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && Stat(dir) is { } stat)
            {
                all.Add((pid, stat.Parent, stat.Name));
            }
        }

        HashSet<int> tree = [root];
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach ((int pid, _, _) in all.Where(p => tree.Contains(p.Parent) && !tree.Contains(p.Pid)).ToList())
            {
                grew |= tree.Add(pid);
            }
        }

        return [.. all.Where(p => p.Pid != root && tree.Contains(p.Pid))];
    }

    /// <summary>
    /// Polls the descendants of <paramref name="root"/> every 20 ms until <paramref name="stop"/>; returns
    /// <c>name (pid)</c> of every one seen that is not in <paramref name="known"/>.
    /// </summary>
    public static async Task<List<string>> WatchAsync(int root, HashSet<int> known, CancellationToken stop)
    {
        SortedSet<string> seen = new(StringComparer.Ordinal);
        while (!stop.IsCancellationRequested)
        {
            foreach ((int pid, _, string name) in Descendants(root).Where(p => !known.Contains(p.Pid)))
            {
                _ = seen.Add(name + " (" + pid.ToString(CultureInfo.InvariantCulture) + ")");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, stop);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return [.. seen];
    }

    private static (int Parent, string Name)? Stat(string dir)
    {
        string text;
        try
        {
            text = File.ReadAllText(Path.Combine(dir, "stat"));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        int open = text.IndexOf('(', StringComparison.Ordinal);
        int close = text.LastIndexOf(')');
        if (open < 0 || close < open)
        {
            return null;
        }

        string[] rest = text[(close + 2)..].Split(' ');
        return rest.Length > 1 && int.TryParse(rest[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parent) ? (parent, text[(open + 1)..close]) : null;
    }
}
