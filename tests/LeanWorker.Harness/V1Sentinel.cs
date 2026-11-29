using System.Globalization;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Spec 0.2 / H2, issue #181: what a case reports about the real home's v1 files: the v1 database's size and mtime,
/// its <c>-wal</c> and <c>-shm</c> files and the listing of the v1 plugins folder, before and after. Other v1 sessions
/// write the shared database all the time and a stat cannot tell who wrote, so differences are reported (test output
/// and <see cref="V1Report"/>), not failed; the hard protection is <see cref="V1ReadOnlyBelt"/>. The plugins listing
/// stays a hard check when the real home's <c>.config/opencode</c> is not read-only (or missing). It only stats; it
/// never opens the database.
/// </summary>
internal sealed class V1Sentinel
{
    private readonly string _database;
    private readonly string[] _sidecars;
    private readonly string _plugins;
    private readonly string _reportFile;
    private readonly bool _pluginsHard;
    private readonly string _filesBefore;
    private readonly string _pluginsBefore;

    /// <summary>
    /// Records the state of the real home's v1 files now; reports go to <see cref="V1Report.DefaultFile"/>.
    /// </summary>
    public V1Sentinel()
        : this(HarnessHome.RealHomeOf(), V1Report.DefaultFile)
    {
    }

    /// <summary>
    /// Records the state of <paramref name="realHome"/>'s v1 files now; reports are appended to
    /// <paramref name="reportFile"/>.
    /// </summary>
    public V1Sentinel(string realHome, string reportFile)
    {
        _database = Path.Combine(realHome, ".local", "share", "opencode", "opencode.db");
        _sidecars = [_database + "-wal", _database + "-shm"];
        string config = Path.Combine(realHome, ".config", "opencode");
        _plugins = Path.Combine(config, "plugins");
        _reportFile = reportFile;
        _pluginsHard = !Directory.Exists(config) || !V1ReadOnlyBelt.IsReadOnly(config);
        _filesBefore = DescribeFiles();
        _pluginsBefore = DescribePlugins();
    }

    /// <summary>
    /// Reports what differs from construction time and returns it (null when nothing differs). Fails the case only
    /// when the plugins listing changed and the plugins folder is not read-only.
    /// </summary>
    public string? Report()
    {
        string filesAfter = DescribeFiles();
        string pluginsAfter = DescribePlugins();
        bool filesChanged = !string.Equals(_filesBefore, filesAfter, StringComparison.Ordinal);
        bool pluginsChanged = !string.Equals(_pluginsBefore, pluginsAfter, StringComparison.Ordinal);
        if (!filesChanged && !pluginsChanged)
        {
            return null;
        }

        string report = "v1 sentinel: the v1 files of the real home differ (reported, spec 0.2, H2, issue #181)\nbefore:\n"
            + _filesBefore + "\n" + _pluginsBefore + "\nafter:\n" + filesAfter + "\n" + pluginsAfter;
        V1Report.Write(_reportFile, report);
        Assert.False(pluginsChanged && _pluginsHard, "the v1 plugins listing changed and " + _plugins + " is not read-only:\n" + report);
        return report;
    }

    private static string DescribeFile(string label, string path)
    {
        FileInfo file = new(path);
        return file.Exists
            ? label + " " + path + " size=" + file.Length.ToString(CultureInfo.InvariantCulture)
                + " mtime=" + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
            : label + " " + path + " absent";
    }

    private string DescribeFiles() =>
        DescribeFile("db", _database) + "\n" + string.Join('\n', _sidecars.Select(path => DescribeFile("sidecar", path)));

    private string DescribePlugins()
    {
        string plugins = Directory.Exists(_plugins)
            ? string.Join(", ", Directory.EnumerateFileSystemEntries(_plugins).Select(entry => Path.GetFileName(entry)).Order(StringComparer.Ordinal))
            : "absent";
        return "plugins " + _plugins + ": " + plugins;
    }
}
