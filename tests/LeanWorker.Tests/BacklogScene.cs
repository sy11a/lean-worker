using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The scene the files backlog tests share (epic #326, the files provider pulled forward to slice 5): a repository whose
/// <c>.lean-worker/config.json</c> names a files backlog, the adapter <see cref="Backlog.For"/> resolves from it, and the
/// small synchronous file reads the async test bodies assert with.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class BacklogScene
{
    public const string Root = "docs/backlog";

    /// <summary>
    /// The <c>backlog</c> section of a files backlog at <paramref name="rootJson"/> (a JSON value, quotes included).
    /// </summary>
    public static string FilesSection(string rootJson) => "\"backlog\": {\"provider\": \"files\", \"root\": " + rootJson + "}";

    /// <summary>
    /// Writes a files backlog's config at <paramref name="root"/> and returns the config read and the adapter resolved from it.
    /// </summary>
    public static async Task<(RepoConfig Config, FilesBacklog Adapter)> FilesAsync(RepoRig rig, string root = Root)
    {
        RepoConfig config = await rig.HonouredAsync(FilesSection("\"" + root + "\""));
        FilesBacklog adapter = Assert.IsType<FilesBacklog>(Backlog.For(config));
        return (config, adapter);
    }

    public static string AbsoluteRoot(RepoRig rig, string root = Root) => Path.Combine(rig.Repo, root);

    /// <summary>
    /// The task folders directly under <paramref name="root"/> (none when the root does not exist), by name.
    /// </summary>
    public static string[] TaskFolders(string root) =>
        Directory.Exists(root) ? [.. Directory.GetDirectories(root).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal)] : [];

    public static string TaskFile(string root, string id) => Path.Combine(root, id, ContinueFrom.TaskFile);

    public static string ReadTask(string root, string id) => File.ReadAllText(TaskFile(root, id));

    public static void WriteLabels(string root, string text)
    {
        _ = Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, FilesBacklog.LabelsFile), text);
    }

    public static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    /// <summary>
    /// The lines of the <paramref name="heading"/> section of a task text (the heading to the next <c>## </c> heading).
    /// </summary>
    public static string[] Section(string text, string heading)
    {
        string[] lines = Lines(text);
        int start = Array.IndexOf(lines, heading);
        Assert.True(start >= 0, $"no section {heading}");
        return [.. lines.Skip(start).Take(1).Concat(lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal)))];
    }

    /// <summary>
    /// The shipped <c>templates/task.md</c>: the shape a <c>--task</c> file has.
    /// </summary>
    public static string ShippedTaskTemplate()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "skills", "lean-worker", "templates", "task.md")))
        {
            d = d.Parent;
        }

        return File.ReadAllText(Path.Combine(d!.FullName, "skills", "lean-worker", "templates", "task.md"));
    }

    /// <summary>
    /// Asserts a refusal that Main ends with exit 2.
    /// </summary>
    public static void AssertExit2(Exception ex)
    {
        Assert.True(Program.IsLaunchFailure(ex));
        Assert.Equal(2, Program.ExitCodeOf(ex));
    }
}
