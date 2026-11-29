using System.Globalization;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Spec 0.2 / H2: what a case must leave as it found it in the real home: the v1 database's size and mtime and the
/// listing of the v1 plugins folder. The database's <c>-wal</c> and <c>-shm</c> files must stay absent when they were
/// absent; when present, a running v1 opencode writes them, so their size and mtime are only reported. It only stats;
/// it never opens the database.
/// </summary>
internal sealed class V1Sentinel
{
    private readonly string _database;
    private readonly string[] _sidecars;
    private readonly string _plugins;
    private readonly string _before;
    private readonly bool[] _sidecarsBefore;
    private readonly string _sidecarReportBefore;

    /// <summary>
    /// Records the state of the real home's v1 files now.
    /// </summary>
    public V1Sentinel()
        : this(HarnessHome.RealHomeOf())
    {
    }

    /// <summary>
    /// Records the state of <paramref name="realHome"/>'s v1 files now.
    /// </summary>
    public V1Sentinel(string realHome)
    {
        _database = Path.Combine(realHome, ".local", "share", "opencode", "opencode.db");
        _sidecars = [_database + "-wal", _database + "-shm"];
        _plugins = Path.Combine(realHome, ".config", "opencode", "plugins");
        _before = Describe();
        _sidecarsBefore = [.. _sidecars.Select(path => File.Exists(path))];
        _sidecarReportBefore = DescribeSidecars();
    }

    /// <summary>
    /// Fails the case when the v1 database or the plugins listing differs from construction time, or when a
    /// <c>-wal</c>/<c>-shm</c> file that was absent appeared.
    /// </summary>
    public void AssertUnchanged()
    {
        string after = Describe();
        string sidecarReportAfter = DescribeSidecars();
        bool sidecarAppeared = _sidecars.Where((path, index) => !_sidecarsBefore[index] && File.Exists(path)).Any();
        Assert.True(
            string.Equals(_before, after, StringComparison.Ordinal) && !sidecarAppeared,
            "the v1 files of the real home changed during the case (spec 0.2, H2)\nbefore:\n" + _before + "\n" + _sidecarReportBefore
                + "\nafter:\n" + after + "\n" + sidecarReportAfter);
    }

    private static string DescribeFile(string label, string path)
    {
        FileInfo file = new(path);
        return file.Exists
            ? label + " " + path + " size=" + file.Length.ToString(CultureInfo.InvariantCulture)
                + " mtime=" + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
            : label + " " + path + " absent";
    }

    private string DescribeSidecars() => string.Join('\n', _sidecars.Select(path => DescribeFile("sidecar", path)));

    private string Describe()
    {
        string plugins = Directory.Exists(_plugins)
            ? string.Join(", ", Directory.EnumerateFileSystemEntries(_plugins).Select(entry => Path.GetFileName(entry)).Order(StringComparer.Ordinal))
            : "absent";
        return DescribeFile("db", _database) + "\nplugins " + _plugins + ": " + plugins;
    }
}
