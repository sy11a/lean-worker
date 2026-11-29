namespace LeanWorker.Harness;

/// <summary>
/// What opencode writes into the real home by default, so a case can show that nothing new appeared there (spec S5):
/// the real home's entries whose name starts with <c>.opencode</c> or <c>opencode</c>, and the opencode folders of
/// data, state, config and cache (whether each exists, and its own entries). Other programs, v1 opencode sessions
/// among them, write into the real home on a live machine and a listing cannot tell who wrote, so new entries are
/// reported (test output and <see cref="V1Report"/>), not failed (issue #181); the hard protection is
/// <see cref="V1ReadOnlyBelt"/>.
/// </summary>
internal sealed class RealHomeListing
{
    private static readonly string[] _prefixes = [".opencode", "opencode"];

    private static readonly string[] _folders = [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".cache/opencode"];

    private readonly string _realHome;
    private readonly string _reportFile;
    private readonly HashSet<string> _before;

    /// <summary>
    /// Records the listing of the real home now; reports go to <see cref="V1Report.DefaultFile"/>.
    /// </summary>
    public RealHomeListing()
        : this(V1Report.DefaultFile)
    {
    }

    /// <summary>
    /// Records the listing of the real home now; reports are appended to <paramref name="reportFile"/>.
    /// </summary>
    public RealHomeListing(string reportFile)
    {
        _realHome = HarnessHome.RealHomeOf();
        _reportFile = reportFile;
        _before = List();
    }

    /// <summary>
    /// Reports the opencode entries and folders that appeared in the real home since construction and returns them
    /// (null when none appeared).
    /// </summary>
    public string? Report()
    {
        string[] created = [.. List().Where(entry => !_before.Contains(entry)).Order(StringComparer.Ordinal)];
        if (created.Length is 0)
        {
            return null;
        }

        string report = "real-home listing: opencode entries appeared under the real home (reported, spec S5, issue #181): " + string.Join(", ", created);
        V1Report.Write(_reportFile, report);
        return report;
    }

    private HashSet<string> List()
    {
        HashSet<string> entries = new(StringComparer.Ordinal);
        if (Directory.Exists(_realHome))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(_realHome))
            {
                string name = Path.GetFileName(entry);
                if (_prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    _ = entries.Add(entry);
                }
            }
        }

        foreach (string folder in _folders)
        {
            string dir = Path.GetFullPath(Path.Combine(_realHome, folder));
            if (!Directory.Exists(dir))
            {
                continue;
            }

            _ = entries.Add(dir + " (folder)");
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                _ = entries.Add(entry);
            }
        }

        return entries;
    }
}
