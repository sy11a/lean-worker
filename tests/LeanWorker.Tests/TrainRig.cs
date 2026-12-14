using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The scene of the worktree policy's rows (epic #326, slice 7, Z30-Z35): a bare origin, a clone of it as the invoking
/// repository (origin/HEAD set; one commit) with its <c>.lean-worker</c> folder as the runs root, and the layout
/// <c>&lt;root&gt;/.worktrees/repo/&lt;token&gt;</c> beside it. Whole launches run the stub worker through
/// <see cref="RunAsyncGolden"/>. Process-global (the environment and the working directory): use only in the
/// "launcher-process-state" collection.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class TrainRig : IDisposable
{
    private int _launches;

    private TrainRig()
    {
    }

    public TempDirs Dirs { get; } = new();

    public string Root { get; private set; } = string.Empty;

    public string Repo { get; private set; } = string.Empty;

    public string Setup => Path.Combine(Repo, ".lean-worker");

    public string WorktreesFolder => Path.Combine(Root, ".worktrees", "repo");

    public string ClaimsFolder => Path.Combine(WorktreesFolder, ".claims");

    public string WorktreePath(string token) => Path.Combine(WorktreesFolder, token);

    public string ClaimFile(string token) => Path.Combine(ClaimsFolder, token + ".lock");

    public static async Task<TrainRig> CreateAsync()
    {
        TrainRig rig = new();
        rig.Root = ResolvedPath.Of(rig.Dirs.Create("lw-train"));
        string origin = Path.Combine(rig.Root, "origin.git");
        rig.Repo = Path.Combine(rig.Root, "repo");
        _ = await GitAsync(rig.Root, "init", "--bare", "-b", "main", origin);
        _ = await GitAsync(rig.Root, "clone", origin, rig.Repo);
        _ = await GitAsync(rig.Repo, "config", "user.name", "Test");
        _ = await GitAsync(rig.Repo, "config", "user.email", "test@example.com");
        _ = await GitAsync(rig.Repo, "config", "commit.gpgsign", "false");
        await CommitAsync(rig.Repo, "README.md", "base\n", "base");
        _ = await GitAsync(rig.Repo, "push", "-u", "origin", "main");
        _ = await GitAsync(rig.Repo, "remote", "set-head", "origin", "-a");
        rig.WriteSetup("profiles.json", "{\"profiles\":{}}");
        rig.WriteSetup("project.md", "project notes\n");
        return rig;
    }

    public static async Task<string> GitAsync(string dir, params string[] args)
    {
        Git.Result result = await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");
        Assert.True(result.ExitCode is 0, $"git {string.Join(' ', args)} failed: {result.Stderr}");
        return result.Stdout.Trim();
    }

    public static async Task<Git.Result> GitResultAsync(string dir, params string[] args) =>
        await Git.RunResultAsync(dir, args) ?? throw new InvalidOperationException("git did not run");

    public static async Task CommitAsync(string dir, string file, string content, string message)
    {
        string path = Path.Combine(dir, file);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
        _ = await GitAsync(dir, "add", "--", file);
        _ = await GitAsync(dir, "commit", "-m", message);
    }

    public void WriteSetup(string relative, string content)
    {
        string path = Path.Combine(Setup, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// Writes the repository's <c>config.json</c> (<c>{"schema": 1, &lt;body&gt;}</c>).
    /// </summary>
    public void WriteConfig(string body) => WriteSetup(RepoConfig.FileName, "{\"schema\": 1, " + body + "}");

    public async Task<bool> BranchExistsAsync(string branch) =>
        (await GitResultAsync(Repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch)).ExitCode is 0;

    public async Task<string> WorktreeListAsync()
    {
        string list = await GitAsync(Repo, "worktree", "list", "--porcelain");
        return list;
    }

    /// <summary>
    /// Nothing of the train was made: no worktree folder at the token, no branch, no entry in git's list.
    /// </summary>
    public async Task AssertNothingMadeAsync(string token)
    {
        Assert.False(Directory.Exists(WorktreePath(token)), "a worktree folder was made");
        Assert.False(await BranchExistsAsync(token), "a branch was made");
        Assert.DoesNotContain("/.worktrees/", await WorktreeListAsync(), StringComparison.Ordinal);
    }

    public static string Success(string before = "") => before + "\n" + RunAsyncGolden.SuccessStream;

    public static string Failure(string before = "") => before + "\n" + RunAsyncGolden.ErrorStream;

    public static string Lines(JsonObject summary) => string.Join('\n', summary["evidence_lines"]!.AsArray().Select(n => n!.GetValue<string>()));

    /// <summary>
    /// A whole launch of the stub worker in this repository (the working directory is the repository, as an operator's
    /// is); <paramref name="task"/> is the task's text. A refusal comes out as the <see cref="LaunchException"/>.
    /// </summary>
    public async Task<(int Code, string Stdout, JsonObject Summary)> LaunchAsync(string script, Action<Options>? configure = null, string task = "do nothing")
    {
        await File.WriteAllTextAsync(Path.Combine(Setup, "task.md"), task, TestContext.Current.CancellationToken);
        int n = Interlocked.Increment(ref _launches);
        (int code, string stdout) = await RunAsyncGolden.RunAsync(Setup, script, o =>
        {
            o.Name = "run" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Directory.SetCurrentDirectory(Repo);
            configure?.Invoke(o);
        });
        return (code, stdout, RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout)));
    }

    /// <summary>
    /// The launch must refuse, as a launch failure (exit 2); the refusal comes back.
    /// </summary>
    public async Task<LaunchException> RefusedAsync(string script, Action<Options>? configure = null, string task = "do nothing")
    {
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LaunchAsync(script, configure, task));
        Assert.True(Program.IsLaunchFailure(ex));
        return ex;
    }

    public void Dispose() => Dirs.Dispose();
}
