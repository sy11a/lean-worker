using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// One run of the session-start hook (spec T5) through <see cref="SessionStartHook.Host"/>: a fake /proc whose chain is
/// the hook (<see cref="Self"/>, LeanWorker) under a shell (<see cref="Shell"/>, bash) under Claude Code
/// (<see cref="Claude"/>), a temp state directory, a fixed clock, the repository rule and the opencode check as the test
/// sets them. Every run must exit 0 and never print <see cref="Password"/>.
/// </summary>
internal sealed class SessionStartRig : IDisposable
{
    public const int Self = 900;
    public const int Shell = 800;
    public const int Claude = 700;
    public const long ClaudeTicks = 70_000;
    public const string Session = "sess-own";
    public const string Track = "repo";
    public const string Transcript = "/home/u/.claude/projects/p/t.jsonl";
    public const string Cwd = "/work/repo";
    public const string Password = "pw-hook-secret-7d1";
    public const string Prefix = "lean-worker hook session-start: ";

    public static readonly DateTimeOffset Now = StatusDocs.Now;

    private readonly TempDirs _dirs = new();

    public SessionStartRig()
    {
        Base = ResolvedPath.Of(_dirs.Create("lw-hook"));
        State = Path.Combine(Base, "state");
        Env[StatusIndex.StateDirVariable] = State;
        Proc.Add(Self, 90_000, comm: "LeanWorker", ppid: Shell);
        Proc.Add(Shell, 80_000, comm: "bash", ppid: Claude);
        Proc.Add(Claude, ClaudeTicks, comm: "claude", ppid: 1);
    }

    public string Base { get; }

    public string State { get; }

    public FakeProcRoot Proc { get; } = new();

    public Dictionary<string, string?> Env { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The directories the repository rule (I2) was asked about.
    /// </summary>
    public List<string> AskedDirs { get; } = [];

    /// <summary>
    /// The repository rule's answer; <see cref="RepositoryProblem"/> set: it throws that instead.
    /// </summary>
    public string RepositoryTrack { get; set; } = Track;

    public string? RepositoryProblem { get; set; }

    public Func<string, CancellationToken, Task<IReadOnlyList<string>>>? Opencode { get; set; }

    public bool Linux { get; set; } = true;

    public string Folder => Path.Combine(State, ClaudeRecordSource.FolderName);

    public string RecordFile(string track = Track) => ClaudeRecordSource.RecordPath(State, track)!;

    public string TakenFile(string session, string track = Track) => OrchestratorFiles.TakenPath(Folder, track, session);

    /// <summary>
    /// The hook input; a null field is left out.
    /// </summary>
    public static string Input(string session = Session, string? transcript = Transcript, string? cwd = Cwd, string? source = "startup")
    {
        JsonObject o = new() { ["session_id"] = session };
        if (transcript is not null)
        {
            o["transcript_path"] = transcript;
        }

        if (cwd is not null)
        {
            o["cwd"] = cwd;
        }

        if (source is not null)
        {
            o["source"] = source;
        }

        o["hook_event_name"] = "SessionStart";
        return o.ToJsonString();
    }

    internal sealed record Result(string Output, string Error)
    {
        public string[] ErrorLines => Error.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        /// <summary>
        /// The additionalContext of the one SessionStart output line.
        /// </summary>
        public string Context
        {
            get
            {
                JsonObject o = JsonNode.Parse(Assert.Single(Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)))!.AsObject();
                JsonObject specific = Assert.Single(o).Value!.AsObject();
                Assert.Equal("SessionStart", specific["hookEventName"]!.GetValue<string>());
                return specific["additionalContext"]!.GetValue<string>();
            }
        }
    }

    /// <summary>
    /// The hook's clock (default: fixed at <see cref="Now"/>).
    /// </summary>
    public TimeProvider Clock { get; set; } = new FakeClock(Now);

    public async Task<Result> RunAsync(string? stdin = null, string[]? args = null)
    {
        Result result = await RunBytesAsync(Encoding.UTF8.GetBytes(stdin ?? Input()), args);
        return result;
    }

    public async Task<Result> RunBytesAsync(byte[] stdin, string[]? args = null)
    {
        await using MemoryStream input = new(stdin);
        await using StringWriter output = new();
        await using StringWriter error = new();
        SessionStartHook.Host host = new(input, output, error, name => Env.GetValueOrDefault(name), Proc.Fs, Self, Clock)
        {
            Opencode = Opencode,
            RepositoryTrack = async dir =>
            {
                AskedDirs.Add(dir);
                await Task.Yield();
                return RepositoryProblem is { } problem ? throw new LaunchException(problem) : RepositoryTrack;
            },
            Linux = Linux,
        };

        int code = await SessionStartHook.RunAsync(args ?? [], host);

        Assert.Equal(0, code);
        Assert.DoesNotContain(Password, output + "\n" + error, StringComparison.Ordinal);
        Assert.All(error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), l => Assert.StartsWith(Prefix, l, StringComparison.Ordinal));
        return new Result(output.ToString(), error.ToString());
    }

    public JsonObject ReadRecord(string? file = null) => JsonNode.Parse(File.ReadAllText(file ?? RecordFile()))!.AsObject();

    /// <summary>
    /// A record (or, with <paramref name="takenBy"/>, a refused session's file) as the hook writes one.
    /// </summary>
    public void WriteRecord(string file, string session, int pid, long ticks, string boot = FakeProcRoot.DefaultBoot, string? takenBy = null, string track = Track)
    {
        _ = Directory.CreateDirectory(Folder);
        JsonObject o = new()
        {
            ["schema"] = 1,
            ["track"] = track,
            ["sessionId"] = session,
            ["pid"] = pid,
            ["transcriptPath"] = null,
            ["startedAt"] = StatusDocs.Stamp(Now - TimeSpan.FromHours(1)),
            ["startTicks"] = ticks,
            ["bootId"] = boot,
        };
        if (takenBy is not null)
        {
            o["takenBy"] = takenBy;
        }

        File.WriteAllText(file, o.ToJsonString());
    }

    public void Dispose()
    {
        Proc.Dispose();
        _dirs.Dispose();
    }
}
