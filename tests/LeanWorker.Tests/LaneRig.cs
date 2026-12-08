using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// A temp tree for `status --lanes` (#344): a real git repository <c>repo</c> (branch main, one commit), the
/// launcher's <c>.worktrees/repo/</c> folder beside it, a state directory with the run index and the orchestrator
/// records, and a fake /proc (launcher 100 is alive, launcher 900 is gone). The clock is <see cref="StatusDocs.Now"/>.
/// </summary>
internal sealed class LaneRig : IDisposable
{
    private readonly TempDirs _dirs = new();
    private int _next = 1000;

    private LaneRig()
    {
        string created = _dirs.Create("lw-lanes");
        Base = new DirectoryInfo(created).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? created;
        Main = Path.Combine(Base, "repo");
        State = Path.Combine(Base, "state");
        Proc = new FakeProcRoot();
        Proc.Add(StatusDocs.LauncherPid, StatusDocs.LauncherTicks);
    }

    public string Base { get; }

    public string Main { get; }

    public string State { get; }

    public string Index => Path.Combine(State, "runs");

    public FakeProcRoot Proc { get; }

    public static async Task<LaneRig> CreateAsync()
    {
        LaneRig rig = new();
        await InitAsync(rig.Main);
        return rig;
    }

    public static async Task GitAsync(string dir, params string[] args) => Assert.NotNull(await Git.RunAsync(dir, args));

    /// <summary>
    /// A repository with one commit on branch main.
    /// </summary>
    public static async Task InitAsync(string dir)
    {
        _ = Directory.CreateDirectory(dir);
        await GitAsync(dir, "init", "-q", "-b", "main");
        await GitAsync(dir, "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "base");
    }

    /// <summary>
    /// Where the launcher's layout puts the worktree <paramref name="name"/> of the repository.
    /// </summary>
    public string WorktreePath(string name, string repo = "repo") => Path.Combine(Base, ".worktrees", repo, name);

    /// <summary>
    /// A linked worktree of the repository in the layout folder, on a new branch (detached when null).
    /// </summary>
    public async Task<string> WorktreeAsync(string name, string? branch)
    {
        string path = WorktreePath(name);
        string[] args = branch is null ? ["worktree", "add", "-q", "--detach", path] : ["worktree", "add", "-q", "-b", branch, path];
        await GitAsync(Main, args);
        return path;
    }

    /// <summary>
    /// A fresh directory of this rig, outside the repository.
    /// </summary>
    public string Folder(params string[] parts)
    {
        string path = Path.Combine([Base, .. parts]);
        _ = Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// <c>docs/handoff/<paramref name="name"/></c> of <paramref name="root"/>, last written
    /// <paramref name="ago"/> before now.
    /// </summary>
    public static string Handoff(string root, string name, TimeSpan ago, string text = "# claim\n")
    {
        string folder = Path.Combine(root, "docs", "handoff");
        _ = Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, (StatusDocs.Now - ago).UtcDateTime);
        return path;
    }

    /// <summary>
    /// A run with its pointer in the index: live unless <paramref name="endedAgo"/> is given. Its run dir lies under
    /// <paramref name="runsRoot"/> (default: a folder that belongs to no lane).
    /// </summary>
    public string Run(string name, string? worktree = null, TimeSpan? startedAgo = null, TimeSpan? endedAgo = null, string? track = null,
        string[]? keys = null, string? runsRoot = null, int? launcherPid = null)
    {
        DateTimeOffset started = StatusDocs.Now - (startedAgo ?? TimeSpan.FromMinutes(5));
        string id = StatusIndexRig.Id(started, name);
        bool ended = endedAgo is not null;
        string root = runsRoot ?? Path.Combine(Base, "elsewhere");
        string dir = Path.Combine(root, "runs", id);
        JsonObject doc = StatusDocs.Make(name, phase: ended ? "done" : "worker", launcherPid: launcherPid ?? (ended ? 900 : StatusDocs.LauncherPid),
            worker: StatusDocs.Worker(), end: ended ? StatusDocs.End("success", StatusDocs.Now - endedAgo!.Value) : null, startedAt: started);
        JsonObject run = doc["run"]!.AsObject();
        run["id"] = id;
        run["dir"] = dir;
        run["chain_id"] = id;
        doc["spec"]!["worktree"] = worktree;
        if (track is not null)
        {
            doc["owner_track"] = track;
        }

        _ = StatusDocs.WriteRun(root, id, doc);
        JsonObject pointer = StatusIndexRig.Pointer(dir, id, parent: null, keys ?? [], doc["launcher"]!.DeepClone().AsObject(), started);
        _ = Directory.CreateDirectory(Index);
        File.WriteAllText(Path.Combine(Index, string.Create(CultureInfo.InvariantCulture, $"{started:yyyyMMdd-HHmmss}-{_next++}-r1.json")),
            pointer.ToJsonString());
        return dir;
    }

    /// <summary>
    /// An orchestrator record. A <paramref name="running"/> one has its process in the fake /proc, with
    /// <paramref name="cwd"/> as the process's current directory when given; another is lost.
    /// </summary>
    public void Record(string track, string session, int pid, TimeSpan startedAgo, bool running, string? cwd = null, string? takenBy = null)
    {
        long ticks = pid * 10L;
        JsonObject record = new()
        {
            ["schema"] = 1,
            ["track"] = track,
            ["sessionId"] = session,
            ["pid"] = pid,
            ["startedAt"] = StatusDocs.Stamp(StatusDocs.Now - startedAgo),
            ["startTicks"] = ticks,
            ["bootId"] = FakeProcRoot.DefaultBoot,
        };
        if (takenBy is not null)
        {
            record["takenBy"] = takenBy;
        }

        string folder = Path.Combine(State, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, session + ".json"), record.ToJsonString());
        if (!running)
        {
            return;
        }

        Proc.Add(pid, ticks);
        Cwd(pid, cwd);
    }

    /// <summary>
    /// Gives the fake process <paramref name="pid"/> the current directory <paramref name="target"/> (null: none).
    /// </summary>
    public void Cwd(int pid, string? target)
    {
        if (target is null)
        {
            return;
        }

        _ = Directory.CreateSymbolicLink(Path.Combine(Proc.Root, pid.ToString(CultureInfo.InvariantCulture), "cwd"), target);
    }

    /// <summary>
    /// One call of the status command from <paramref name="cwd"/> (default: the main checkout).
    /// </summary>
    public async Task<(int Code, string Output)> CallAsync(string? cwd, params string[] args)
    {
        StatusReader reader = new(Proc.Fs, new FakeClock(StatusDocs.Now), FakeProcRoot.DefaultBoot);
        StatusEnvironment env = new(_ => null, Index) { Sources = new StatusSources(connect: null, State, configProblem: null) };
        await using StringWriter output = new();
        int code = await StatusCommand.RunAsync(args, output, reader, cwd ?? Main, env);
        return (code, output.ToString());
    }

    /// <summary>
    /// The `--lanes --json` document from <paramref name="cwd"/>.
    /// </summary>
    public async Task<JsonObject> DocumentAsync(string? cwd = null, params string[] more)
    {
        (int code, string output) = await CallAsync(cwd, ["--lanes", "--json", .. more]);
        Assert.Equal(0, code);
        return JsonNode.Parse(output)!.AsObject();
    }

    public static List<JsonObject> Lanes(JsonObject document) => [.. document["lanes"]!.AsArray().Select(lane => lane!.AsObject())];

    public static JsonObject Lane(JsonObject document, string path) => Assert.Single(Lanes(document), lane => (string?)lane["path"] == path);

    public static string[] RunNames(JsonObject lane) => [.. lane["runs"]!.AsArray().Select(run => (string)run!["name"]!).Order(StringComparer.Ordinal)];

    public static string[] Flags(JsonObject lane) => [.. lane["flags"]!.AsArray().Select(flag => (string)flag!)];

    public void Dispose()
    {
        Proc.Dispose();
        _dirs.Dispose();
    }
}
