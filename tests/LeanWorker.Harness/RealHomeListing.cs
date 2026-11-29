using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// What opencode writes into the real home by default, so a case can show that nothing new appeared there (spec S5):
/// the real home's entries whose name starts with <c>.opencode</c> or <c>opencode</c>, and the opencode folders of
/// data, state, config and cache (whether each exists, and its own entries). Other programs write into the real home
/// on a live machine, so the rest of it is not watched.
/// </summary>
internal sealed class RealHomeListing
{
    private static readonly string[] _prefixes = [".opencode", "opencode"];

    private static readonly string[] _folders = [".local/share/opencode", ".local/state/opencode", ".config/opencode", ".cache/opencode"];

    private readonly string _realHome;
    private readonly HashSet<string> _before;

    /// <summary>
    /// Records the listing of the real home now.
    /// </summary>
    public RealHomeListing()
    {
        _realHome = HarnessHome.RealHomeOf();
        _before = List();
    }

    /// <summary>
    /// Fails the case when an opencode entry or folder appeared in the real home since construction.
    /// </summary>
    public void AssertNothingCreated()
    {
        string[] created = [.. List().Where(entry => !_before.Contains(entry)).Order(StringComparer.Ordinal)];
        Assert.True(created.Length is 0, "opencode entries appeared under the real home during the case: " + string.Join(", ", created));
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
