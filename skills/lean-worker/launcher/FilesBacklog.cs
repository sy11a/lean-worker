// Spec Z22, Z23, Z24 (D31; Q8's ruling): the `files` backlog provider, pulled forward to slice 5 so review minors
// file from the first day (Z72 stands on it; slice 5's policy wires it). A files backlog is a folder of task files
// in the inbox's format (<root>/<task>/task.md, the shape of .lean-worker/inbox) under the configured root — a
// plain relative path inside the repository (Z24, held by the parse and Backlog.For). File makes the folders it
// needs and writes one task per finding, never over an existing one. The triage classes are universal; the
// repository's class-to-label map (labels.json in the root, strict, schema 1) is read when present, and a class
// with no mapping is filed with the class in the title (Z23). Reading a task and linking a change are the
// backlog verbs' (slice 6); the adapter refuses them here by name.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class FilesBacklog : IBacklog
{
    /// <summary>
    /// The repository's class-to-label map (Z23): strict JSON beside the tasks it maps.
    /// </summary>
    public const string LabelsFile = "labels.json";

    private const int MaxLabels = 32;
    private const int MaxClassLength = 64;
    private const int NameClassLength = 40;
    private const int Attempts = 5;

    public FilesBacklog(string root) => Root = root;

    /// <summary>
    /// The absolute root of the tasks (inside the repository; <see cref="Backlog.For"/> resolved it).
    /// </summary>
    public string Root { get; }

    /// <summary>
    /// Not built on this tree: the task files are written here, and <c>backlog next</c> names them
    /// (<see cref="TaskIds"/>); the task text's read keeps this refusal until the files half's verbs are
    /// pinned — the forge half carries the read today (Z20-Z22).
    /// </summary>
    public Task<BacklogTask> ReadAsync(string id)
    {
        throw new LaunchException(
            $"backlog read is not built yet: the backlog verbs land in slice 6 (Z20-Z22); the task is {ContextLine.Escape(TaskPath(id))}");
    }

    /// <summary>
    /// Z23, Z72's need: the finding to a task of its triage class — one folder and task.md per finding, folders made
    /// as needed, nothing overwritten. The title carries the class's mapped label, the class itself when the
    /// repository maps none, and a <c>class:</c> line names the class for the review policy's union read (Z70).
    /// </summary>
    public async Task<string> FileAsync(BacklogFinding finding)
    {
        _ = finding.Class.Length is 0 ? throw new LaunchException("a finding needs a triage class") : 0;
        _ = finding.Title.Length is 0 ? throw new LaunchException($"a finding needs a title (class {finding.Class})") : 0;
        IReadOnlyDictionary<string, string> labels = ReadLabels();
        string tag = labels.TryGetValue(finding.Class, out string? label) ? label : finding.Class;
        string text = TaskText(finding, tag, mapped: !string.Equals(tag, finding.Class, StringComparison.Ordinal));
        for (int attempt = 1; ; attempt++)
        {
            string name = TaskName(finding.Class);
            string taskFile = TaskPath(name);
            try
            {
                _ = Directory.CreateDirectory(Path.Combine(Root, name));
                FileStream stream = new(taskFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(Json.Utf8.GetBytes(text), CancellationToken.None).ConfigureAwait(false);
                }

                return name;
            }
            catch (IOException) when (attempt < Attempts && File.Exists(taskFile))
            {
                // The same name was taken under us; the next round draws a fresh suffix.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                throw new LaunchException($"the files backlog could not write {ContextLine.Escape(taskFile)}: {ContextLine.Escape(ex.Message)}");
            }
        }
    }

    /// <summary>
    /// Not built: the closing on merge and the comment go through slice 6's <c>backlog link</c> verb (Z20-Z22).
    /// </summary>
    public Task LinkAsync(string id, BacklogLink link)
    {
        throw new LaunchException(
            $"backlog link is not built yet: the backlog verbs land in slice 6 (Z20-Z22); the task is {ContextLine.Escape(TaskPath(id))}");
    }

    /// <summary>
    /// The task ids in the root — a folder of the root that holds a task file — oldest first (the folder's
    /// name carries the UTC stamp, <see cref="TaskName"/>). This is <c>backlog next</c>'s read over files (Z20);
    /// the task texts stay <see cref="ReadAsync"/>'s, which keeps its not-yet-built refusal until the files
    /// half's verbs are pinned.
    /// </summary>
    public string[] TaskIds()
    {
        return Directory.Exists(Root)
            ? [.. Directory.GetDirectories(Root).Select(d => Path.GetFileName(d)).Where(n => File.Exists(TaskPath(n))).Order(StringComparer.Ordinal)]
            : [];
    }

    /// <summary>
    /// Z23: the repository's class-to-label map, read when present. Absent, the map is empty and every class is
    /// filed with the class in the title.
    /// </summary>
    public IReadOnlyDictionary<string, string> ReadLabels()
    {
        string file = Path.Combine(Root, LabelsFile);
        byte[]? bytes = ConfigShape.ReadBytes(file, optional: true, LabelsFile);
        if (bytes is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        JsonObject doc = ConfigShape.Document(bytes, file, "labels");
        JsonObject labels = ConfigShape.Object(doc, "labels", file, string.Empty)
            ?? throw new LaunchException($"{ContextLine.Escape(file)}: labels must be an object of class to label");
        if (labels.Count > MaxLabels)
        {
            throw new LaunchException($"{ContextLine.Escape(file)}: labels holds {labels.Count.ToString(CultureInfo.InvariantCulture)} entries, over {MaxLabels.ToString(CultureInfo.InvariantCulture)}");
        }

        Dictionary<string, string> map = new(StringComparer.Ordinal);
        foreach ((string cls, _) in labels)
        {
            string where = $"{ContextLine.Escape(file)}: labels.{ContextLine.Escape(cls)}";
            _ = cls.Length is not (0 or > MaxClassLength) && cls.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':')
                ? 0
                : throw new LaunchException($"{where} is \"{ContextLine.Escape(cls)}\", which is not a triage class of [A-Za-z0-9._:-]{{1,{MaxClassLength.ToString(CultureInfo.InvariantCulture)}}}");
            map[cls] = ConfigShape.Str(labels, cls, file, "labels")!;
        }

        return map;
    }

    /// <summary>
    /// The task file of <paramref name="name"/> (the id of a files task is its folder's name under the root).
    /// </summary>
    private string TaskPath(string name) => Path.Combine(Root, name, ContinueFrom.TaskFile);

    /// <summary>
    /// The task text in the inbox's format: the class in the title (its label when the repository maps one, Z23),
    /// the finding as the goal, and the template's standing boundaries and report shape.
    /// </summary>
    private static string TaskText(BacklogFinding finding, string tag, bool mapped)
    {
        string body = finding.Body.EndsWith('\n') ? finding.Body : finding.Body + "\n";
        return "# Task: [" + tag + "] " + finding.Title + "\n\nclass: " + finding.Class + "\n"
            + (mapped ? "labels: " + tag + "\n" : string.Empty)
            + "\n## Goal\n" + body
            + "\n## Boundaries\n"
            + "- Do not commit, push, or change configuration, CI or dependencies unless stated here.\n"
            + "- If the task turns out to need a decision not covered here, stop and say so in the report.\n"
            + "\n## Report (at most 30 lines)\n"
            + "- What you did\n"
            + "- Files changed\n"
            + "- How you verified it (commands and their result)\n"
            + "- What did not work or was left undone\n"
            + "- Open questions for the orchestrator\n";
    }

    /// <summary>
    /// A task folder's name: the triage class (safe characters only), a UTC stamp and a fresh hex suffix, so two
    /// findings of one second cannot collide.
    /// </summary>
    private static string TaskName(string cls)
    {
        string sane = new([.. cls.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')]);
        sane = sane.Length > NameClassLength ? sane[..NameClassLength] : sane;
        sane = sane.Trim('.', '-');
        if (sane.Length is 0)
        {
            sane = "task";
        }

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
        return $"{sane}-{stamp}-{suffix}";
    }
}
