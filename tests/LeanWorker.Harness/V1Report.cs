using System.Globalization;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Where the v1 sentinel and the real-home listing report what changed (issue #181): the test output of the running
/// test and, appended, a report file (by default <c>measure/v1-sentinel.txt</c> beside the test binary).
/// </summary>
internal static class V1Report
{
    private static readonly object _gate = new();

    /// <summary>
    /// The default report file: <c>bin/&lt;configuration&gt;/net8.0/measure/v1-sentinel.txt</c>.
    /// </summary>
    public static string DefaultFile => Path.Combine(AppContext.BaseDirectory, "measure", "v1-sentinel.txt");

    /// <summary>
    /// Writes <paramref name="text"/> to the test output and appends it, headed by the test's name, to
    /// <paramref name="file"/>.
    /// </summary>
    public static void Write(string file, string text)
    {
        string test = TestContext.Current.Test?.TestDisplayName ?? "(no test)";
        string entry = "== " + TimeProvider.System.GetUtcNow().ToString("O", CultureInfo.InvariantCulture) + " " + test + "\n" + text + "\n";
        TestContext.Current.TestOutputHelper?.WriteLine(entry);
        lock (_gate)
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.AppendAllText(file, entry);
        }
    }
}
