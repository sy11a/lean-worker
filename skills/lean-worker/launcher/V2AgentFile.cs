// The file-form agent of the opencode 2 server: it registers agents per project directory, reading
// <workspace>/.opencode/agent/<name>.md for a run's project scope and <v2 home>/.config/opencode/agent/<name>.md for the
// home's own scope; a run naming an agent with no file in its scope dies server-side with `Agent not found:
// "lean-worker"` (the config-inline agent block and the run's scratch XDG are not read by the server). `opencode2
// install` seeds the file in the home (no model line: the server's default) and every run restages it there and into the
// run's workspace root with the run's model. PluginPins tolerates the folder (AgentFolder).

namespace LeanWorker;

internal static class V2AgentFile
{
    public const string Name = "lean-worker";

    /// <summary>
    /// The canonical text: primary mode, and <c>model: &lt;provider&gt;/&lt;model&gt;</c> when a run gives one.
    /// </summary>
    public static string Text(string? provider, string? model)
    {
        string modelLine = provider is { Length: > 0 } && model is { Length: > 0 } ? $"model: {Checked(provider)}/{Checked(model)}\n" : string.Empty;
        return "---\n"
            + "description: lean-worker run agent (written by the launcher; overwritten by every install and run)\n"
            + "mode: primary\n"
            + modelLine
            + "---\n\n"
            + "You are a lean-worker worker process. Follow the task prompt exactly; make no changes beyond it.\n";
    }

    // The model line goes into front matter of a file that stays in the live home: a value outside the unit-line
    // charset (A-Z a-z 0-9 / . _ @ + -) or a ':' (model tags such as qwen:7b) — a line break or '---' above all — refuses.
    // A leading '@' and a trailing ':' refuse too: '@' starts no YAML plain scalar, and a trailing ':' turns the
    // scalar into a mapping key — either is a server-side parse error of the staged file, not a security boundary.
    private static string Checked(string value)
    {
        return value.StartsWith('@') || value.EndsWith(':') || !UnitText.Plain(value.Replace(':', '-')) || value.Contains("---", StringComparison.Ordinal)
            ? throw new LaunchException($"the agent file's model line cannot take \"{ContextLine.Escape(value)}\" (only A-Z, a-z, 0-9 and /._@+-: is allowed, no leading @ or trailing :, and no ---)")
            : value;
    }

    /// <summary>
    /// The agent file of <paramref name="home"/>: <c>.config/opencode/agent/lean-worker.md</c>.
    /// </summary>
    public static string PathIn(V2Home home) => Path.Combine(Path.GetDirectoryName(home.ConfigFile)!, PluginPins.AgentFolder, Name + ".md");

    /// <summary>
    /// Writes the agent file into <paramref name="home"/> (folder mode 700 when new, file atomic mode 600), replacing
    /// what is there. A link or file named <c>agent</c>, or a non-regular agent file, refuses (nothing is written through
    /// a link). Linux only.
    /// </summary>
    public static void Stage(V2Home home, string? provider, string? model)
    {
        ArgumentNullException.ThrowIfNull(home);
        if (OperatingSystem.IsWindows())
        {
            throw V2HomeFiles.Unsupported();
        }

        string path = PathIn(home);
        string folder = Path.GetDirectoryName(path)!;
        V2HomeFiles.RefuseNonFolderAt(folder);
        if (PluginPins.Entry(folder) is null)
        {
            _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        }

        V2HomeFiles.WriteAtomic(path, Json.Utf8.GetBytes(Text(provider, model)), V2HomeFiles.Mode600);
    }

    /// <summary>
    /// Writes the agent file into <paramref name="root"/>'s project scope,
    /// <c>&lt;root&gt;/.opencode/agent/lean-worker.md</c> — the write the opencode 2 server's per-project agent
    /// registration reads (measured 2026-12-19: a run whose workspace root is a repository dies server-side with
    /// <c>Agent not found: "lean-worker"</c> unless this file is there). The shared seam of a run's launch prep
    /// (<see cref="OpencodeRuntime"/> stages it for the run's own workspace root) and the succeed verb (the
    /// successor's project scope needs it, spec R7's ladder step 2). Fail loud: a root that is empty, missing, or
    /// that cannot hold the file refuses with a <see cref="LaunchException"/> (exit 2) naming the path, a model
    /// outside the line charset refuses before anything is created, and nothing is written in any refused case.
    /// Nothing is written through a link (the workspace is worker-writable and outlives the run: a link pre-planted
    /// at <c>.opencode/</c>, <c>.opencode/agent/</c> or the agent file itself would carry the write to its target
    /// outside the root) — each of the three is refused when present as a symlink or other non-folder/non-regular
    /// entry, and the file goes through the atomic shape (<see cref="V2HomeFiles.WriteAtomic"/>: a temp file in the
    /// same folder, flushed, renamed over, mode 600). The file is left in place afterwards (an idempotent overwrite
    /// on the next stage). Returns the path written.
    /// </summary>
    public static string StageInWorkspace(string root, string? provider, string? model)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new LaunchException("the workspace root is empty, so the agent file cannot be staged in the project (the opencode 2 server reads file-form agents from <workspace>/.opencode/agent)");
        }

        if (!Directory.Exists(root))
        {
            throw new LaunchException($"the workspace root {ContextLine.Escape(root)} does not exist, so the agent file cannot be staged in the project: the opencode 2 server reads file-form agents from <workspace>/.opencode/agent");
        }

        string path = Path.Combine(root, ".opencode", PluginPins.AgentFolder, Name + ".md");
        // The one text of the agent file (the model line is charset-checked here; a refusal is a LaunchException):
        // computed before anything is created, so a refused model leaves the root untouched.
        string text = Text(provider, model);
        // The project scope folders are refused as they are found (lstat, a symlink not followed), before anything
        // is created: a write through a planted link would land outside the workspace root.
        foreach (string folder in new[] { Path.Combine(root, ".opencode"), Path.GetDirectoryName(path)! })
        {
            if (PluginPins.Entry(folder) is not { } entry || entry.Type is EntryType.Directory)
            {
                continue;
            }

            throw new LaunchException($"{ContextLine.Escape(folder)} is {Kind(entry.Type)} where the agent folder belongs, so the agent file cannot be staged in the workspace root; remove it and retry (nothing is written through a link)");
        }

        try
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"the agent file {ContextLine.Escape(path)} could not be staged in the workspace root ({ex.GetType().Name}): the opencode 2 server reads file-form agents from <workspace>/.opencode/agent — make the root writable and retry");
        }

        V2HomeFiles.WriteAtomic(path, Json.Utf8.GetBytes(text), V2HomeFiles.Mode600);
        return path;
    }

    private static string Kind(EntryType type)
    {
        return type switch
        {
            EntryType.Symlink => "a symlink",
            EntryType.Regular => "a regular file",
            _ => "a device, FIFO or socket",
        };
    }
}
