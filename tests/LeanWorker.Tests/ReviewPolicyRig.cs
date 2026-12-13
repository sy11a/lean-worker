using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The scene of the review policy rows (epic #326, slice 5, Z70-Z74): a <see cref="RepoRig"/> (a temp git repository, a temp
/// operator home) whose roles config is the one-model chain of Z56's rows, a stub worker whose final text is whatever report a
/// row hands it (the launcher reads that text as the review's findings), and the ledger rows a row writes by hand. Process-global
/// (the environment, the current directory): use only in the "launcher-process-state" collection.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class ReviewPolicyRig : IDisposable
{
    private readonly string _cwd = Directory.GetCurrentDirectory();

    private readonly bool _owns;

    private int _launches;

    private ReviewPolicyRig(RepoRig rig, bool owns)
    {
        Rig = rig;
        _owns = owns;
    }

    public RepoRig Rig { get; }

    public string Repo => Rig.Repo;

    public string Ledger => Path.Combine(Repo, ".lean-worker", "runs.jsonl");

    /// <summary>
    /// The scene over a rig somebody else made (the verify pipeline's, whose configuration folder is already out of the delta);
    /// the caller disposes the rig, not this.
    /// </summary>
    public static ReviewPolicyRig Over(RepoRig rig) => new(rig, owns: false);

    public static async Task<ReviewPolicyRig> CreateAsync()
    {
        ReviewPolicyRig rig = new(await RepoRig.CreateAsync(), owns: true);
        // The configuration folder and its runs are the rig's own files, not a change of the repository's: keep them out of the delta.
        string exclude = Path.Combine(rig.Repo, ".git", "info", "exclude");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        await File.AppendAllTextAsync(exclude, ".lean-worker/\n", TestContext.Current.CancellationToken);
        return rig;
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        if (!_owns)
        {
            return;
        }

        Rig.Dispose();
    }

    /// <summary>
    /// The repository's document: the three roles on the one-model chain, then <paramref name="rest"/> (more keys, with a leading comma).
    /// </summary>
    public static string Doc(string rest = "")
    {
        string chain = $"\"chain\": [\"{RepoRig.Haiku}\"]";
        return $"\"roles\": {{\"code\": {{{chain}}}, \"tests\": {{{chain}}}, \"review\": {{{chain}}}}}{rest}";
    }

    /// <summary>
    /// The backlog section of a files backlog at the scene's root, as a leading-comma document part.
    /// </summary>
    public static string Files => ", " + BacklogScene.FilesSection("\"" + BacklogScene.Root + "\"");

    public string Backlog => Path.Combine(Repo, BacklogScene.Root);

    public string[] Filed => BacklogScene.TaskFolders(Backlog);

    /// <summary>
    /// The stub worker's script: it ends with a result whose text is <paramref name="report"/> (what the launcher reads as the report).
    /// </summary>
    public static string Stream(string report)
    {
        string text = JsonValue.Create(report).ToJsonString().Replace("'", "'\\''", StringComparison.Ordinal);
        return $"printf '%s\\n' '{{\"type\":\"result\",\"subtype\":\"success\",\"terminal_reason\":\"completed\",\"is_error\":false,\"result\":{text},\"session_id\":\"s1\",\"total_cost_usd\":0.01,\"num_turns\":1,\"permission_denials\":[]}}'";
    }

    /// <summary>
    /// One launch of the repository (its runs root is <c>.lean-worker</c>): <paramref name="shell"/> runs first in the launcher's
    /// directory, then the stub ends with <paramref name="report"/> as its text.
    /// </summary>
    public async Task<(int Code, string Stdout)> LaunchAsync(string report, Action<Options>? configure = null, string shell = "true")
    {
        string runs = Path.Combine(Repo, ".lean-worker");
        _ = Directory.CreateDirectory(runs);
        await File.WriteAllTextAsync(Path.Combine(runs, "task.md"), "do nothing", TestContext.Current.CancellationToken);
        return await RunAsyncGolden.RunAsync(runs, RunAsyncGolden.Worker(shell, Stream(report)), o =>
        {
            Directory.SetCurrentDirectory(Repo);
            // Launches within one second would claim the same run dir; a distinct name per launch keeps them apart with no wait.
            o.Name = "launch" + (++_launches).ToString(System.Globalization.CultureInfo.InvariantCulture);
            configure?.Invoke(o);
        }, environment: [(ConfigDir.OverrideVariable, Rig.Config)]);
    }

    /// <summary>
    /// A finished coder run (the code role, which writes <paramref name="writes"/> in the repository first); the run dir.
    /// </summary>
    public async Task<string> CoderAsync(params string[] writes)
    {
        string shell = writes.Length is 0
            ? "true"
            : string.Join("; ", writes.Select(w => $"mkdir -p \"$(dirname '{Path.Combine(Repo, w)}')\"; printf x > '{Path.Combine(Repo, w)}'"));
        (int code, string stdout) = await LaunchAsync("DONE", shell: shell);
        Assert.Equal(0, code);
        return RunAsyncGolden.RunDirFrom(stdout);
    }

    /// <summary>
    /// A review launch of <paramref name="coderDir"/> whose worker ends with <paramref name="report"/>.
    /// </summary>
    public async Task<(int Code, string Stdout)> ReviewAsync(string coderDir, string report, Action<Options>? configure = null)
    {
        (int code, string stdout) = await LaunchAsync(report, o =>
        {
            o.Role = "review";
            o.ReviewOf = coderDir;
            configure?.Invoke(o);
        });
        return (code, stdout);
    }

    public static string Findings(params string[] lines) => "Reviewed.\n\n## Findings\n" + string.Join('\n', lines) + "\n";

    /// <summary>
    /// The result block's <c>review:</c> line (the text after the label), or null when the block has none.
    /// </summary>
    public static string? BlockLine(string stdout) =>
        stdout.Split('\n').FirstOrDefault(l => l.StartsWith("review:", StringComparison.Ordinal))?["review:".Length..].Trim();

    /// <summary>
    /// Appends one row to the runs ledger of the repository (the file <c>pr-check</c> and the rounds accounting read).
    /// </summary>
    public void AppendRow(JsonObject row)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Ledger)!);
        File.AppendAllText(Ledger, row.ToJsonString() + "\n");
    }

    /// <summary>
    /// A finished review's row as the launcher writes it: role, status, run dir, <c>review_of</c> and the verdict section.
    /// </summary>
    public static JsonObject ReviewRow(string run, string verdict, string[] classes, string? reviewOf = null, string status = "success", bool section = true)
    {
        JsonObject row = new()
        {
            ["role"] = "review",
            ["status"] = status,
            ["run_dir"] = "/runs/" + run,
        };
        if (reviewOf is not null)
        {
            row["review_of"] = reviewOf;
        }

        if (section)
        {
            row["review"] = new JsonObject { ["verdict"] = verdict, ["classes"] = new JsonArray([.. classes.Select(c => (JsonNode)c)]) };
        }

        return row;
    }
}
