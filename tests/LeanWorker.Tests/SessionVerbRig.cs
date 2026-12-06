using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// What a test of <c>lw run</c> / <c>lw wait</c> (docs/spec/lw-runs-waits.md) needs: a temp state directory with
/// the sessionctl store (<c>launches/ waits/ outbox/ bin/</c> and an executable <c>bin/lw-edge</c>), a worktree folder
/// the edge hook is not in, a caller directory, a fake clock, and the process environment of the caller (the track
/// chain reads it) set through an <see cref="EnvScope"/> — so use only in the "launcher-process-state" collection.
/// The verbs' pipelines are private; they are called through reflection with a host of the test's own (fake clock,
/// environment lookup, fake systemd), so nothing reaches a real systemd or the developer's own state. A refusal is
/// turned into exit 2 the way <c>Commands.SessionVerbAsync</c> does, through <see cref="VerbExit"/>.
/// </summary>
internal sealed class SessionVerbRig : IDisposable
{
    public const string Track = "alpha/beta";
    public const string CallerSession = "sess-1";

    private readonly TempDirs _dirs = new();
    private readonly EnvScope _env;

    public SessionVerbRig(string? track = Track, string stateName = "state", bool store = true)
    {
        Base = _dirs.Create("lw-sv");
        State = Path.Combine(Base, stateName);
        Worktree = Path.Combine(Base, "work");
        Cwd = Path.Combine(Base, "cwd");
        Fs.MakeDir(Worktree);
        Fs.MakeDir(Cwd);
        Fs.MakeDir(State);
        Clock = new FakeClock(StatusDocs.Now);
        _env = EnvScope.Clean(("LEAN_WORKER_TRACK", track), (StateDirScope.Variable, State), ("HOME", Base), ("XDG_STATE_HOME", null));
        if (!store)
        {
            return;
        }

        CreateStore();
    }

    /// <summary>
    /// What a verb gave: the exit code (0 launched/waiting, 2 refused), the one stdout line, what it logged on the error
    /// stream and the refusal's own line.
    /// </summary>
    internal sealed record Outcome(int Code, string Line, string Log, string Refusal);

    public string Base { get; }

    public string State { get; }

    public string Worktree { get; set; }

    public string Cwd { get; }

    public FakeClock Clock { get; }

    public string Root => Path.Combine(State, "sessionctl");

    public string Launches => Path.Combine(Root, "launches");

    public string Waits => Path.Combine(Root, "waits");

    public string Edge => Path.Combine(Root, "bin", "lw-edge");

    public string Config => Path.Combine(Root, "config.json");

    public Dictionary<string, string?> HostVariables { get; } = new(StringComparer.Ordinal);

    public static JsonObject ReadJson(string path) => JsonNode.Parse(Fs.Bytes(path))!.AsObject();

    public void CreateStore()
    {
        foreach (string folder in new[] { "launches", "waits", "outbox", "bin" })
        {
            Fs.MakeDir(Path.Combine(Root, folder));
        }

        Fs.Write(Edge, "#!/bin/sh\nexit 0\n");
        Fs.SetExecutable(Edge, executable: true);
    }

    /// <summary>
    /// Replaces the folder <paramref name="name"/> of the store by a link to a real folder elsewhere.
    /// </summary>
    public void LinkFolder(string name)
    {
        string path = Path.Combine(Root, name);
        string target = Path.Combine(Base, "elsewhere-" + name);
        Fs.MakeDir(target);
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }

        Fs.DirLink(path, target);
    }

    public string Stamp(string unit) => Path.Combine(Launches, unit + ".json");

    /// <summary>
    /// Every entry under the rig's base folder (state, worktree, caller directory; folders with a trailing slash),
    /// sorted: what a verb left behind.
    /// </summary>
    public string[] Tree()
    {
        return [.. Directory.EnumerateFileSystemEntries(Base, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(Base, p) + Suffix(p))
            .Order(StringComparer.Ordinal),];
    }

    public async Task<Outcome> RunAsync(string[] args, FakeSystemd systemd)
    {
        RunCommand.Host host = new(Clock, name => HostVariable(name), Cwd, _ => Task.FromResult<string?>(null), _ => Task.FromResult<string?>(Worktree), systemd.Seam);
        Outcome outcome = await InvokeAsync("run", typeof(RunCommand), "LaunchAsync", args, host);
        return Checked(outcome);
    }

    public async Task<Outcome> WaitAsync(params string[] args)
    {
        WaitCommand.Host host = new(Clock, name => HostVariable(name), Cwd);
        return Checked(await InvokeAsync("wait", typeof(WaitCommand), "RegisterAsync", args, host));
    }

    /// <summary>
    /// The outcome itself, after the invariant of every verb run: a success has no refusal line, a refusal has one.
    /// </summary>
    public static Outcome Checked(Outcome outcome)
    {
        Assert.Equal(outcome.Code is 0, outcome.Refusal.Length is 0);
        return outcome;
    }

    public void Dispose()
    {
        _env.Dispose();
        _dirs.Dispose();
    }

    private static string Suffix(string path)
    {
        bool folder = Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null;
        return folder ? "/" : string.Empty;
    }

    private static async Task<Outcome> InvokeAsync(string verb, Type type, string method, string[] args, object host)
    {
        MethodInfo m = type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!;
        await using StringWriter log = new();
        try
        {
            string line = await (Task<string>)m.Invoke(null, [args, host, log])!;
            return new Outcome(0, line, log.ToString(), string.Empty);
        }
        catch (Exception ex) when (VerbExit.Refusable(ex))
        {
            return new Outcome(2, string.Empty, log.ToString(), VerbExit.Refusal(verb, ex));
        }
    }

    private string? HostVariable(string name)
    {
        if (HostVariables.TryGetValue(name, out string? value))
        {
            return value;
        }

        return name switch
        {
            StateDirScope.Variable => State,
            "CLAUDE_CODE_SESSION_ID" => CallerSession,
            _ => null,
        };
    }
}
