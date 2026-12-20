using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The <c>opencode2 succeed</c> verb's contract (spec R7 slice 1-2, design §3.3-3.4) through
/// <see cref="SuccessionCommand.RunAsync"/> with its in-process host: a fake server (the verified connection), a temp
/// state root and a temp v2 home. The decisions that need the real host's context-line, registry or handoff reads
/// (a spawn) are pinned over the fake read model in <see cref="SuccessionPlanTests"/>; here: the argument contract,
/// the server-check exit codes, the exit codes and shapes of a skip and a refusal, <c>--dry-run</c> reading only, and
/// the succession lock.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class SuccessionCommandTests : IDisposable
{
    private const string Track = "repo/main";

    private readonly TempDirs _dirs = new();
    private readonly string _base;
    private readonly string _state;
    private readonly FakeV2Server _server = new();

    public SuccessionCommandTests()
    {
        _base = ResolvedPath.Of(_dirs.Create("lw-succeed"));
        _state = Path.Combine(_base, "state");
        _ = Directory.CreateDirectory(_state);
        _ = Directory.CreateDirectory(Path.Combine(_base, "realhome"));
    }

    public void Dispose()
    {
        _server.Dispose();
        _dirs.Dispose();
    }

    private string LockPath => Path.Combine(_state, "tracks", "repo@main.succession.lock");

    private SuccessionCommand.Host HostFor(TimeProvider clock, bool withState = true, Func<CancellationToken, Task<(V2Connection, V2Home)>>? connect = null)
    {
        return new SuccessionCommand.Host(
            connect ?? (_ => Task.FromResult((V2Connection.ForTest(new Uri(FakeV2Server.Url), "pw", "lean-worker-opencode2.service", "2.4.2", _server),
                V2Home.Create(Path.Combine(_base, "v2"), Path.Combine(_base, "realhome"))))),
            name => withState && name == StatusIndex.StateDirVariable ? _state : null,
            clock);
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(string[] args, SuccessionCommand.Host? host = null)
    {
        await using StringWriter output = new();
        await using StringWriter error = new();
        int exit = await SuccessionCommand.RunAsync(args, output, error, host ?? HostFor(TimeProvider.System));
        return (exit, output.ToString(), error.ToString());
    }

    private void AddOrchestrator(string id, int generation = 1)
    {
        string metadata = $$"""{"track":"{{Track}}","role":"orchestrator","run":"r1","generation":{{generation.ToString(CultureInfo.InvariantCulture)}},"handoff":"/work/repo/.lean-worker/handoff.md"}""";
        _server.Sessions.Add(FakeV2Server.Session(id, "/work/repo", (JsonObject)JsonNode.Parse(metadata)!));
    }

    private static async Task<FileStream> HoldAsync(string path)
    {
        FileStream held = await HeldFile.OpenAsync(path, TimeProvider.System, TimeSpan.FromSeconds(1), "the lock", " (test)", CancellationToken.None);
        return held;
    }

    // ---- the argument contract -------------------------------------------------------------------------------

    [Fact]
    public async Task No_track_is_a_usage_refusal_exit_2_before_the_server_is_askedAsync()
    {
        (int exit, string output, string error) = await RunAsync([], HostFor(TimeProvider.System, connect: _ => throw new InvalidOperationException("connected")));

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains(SuccessionCommand.Usage, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--track")]
    [InlineData("--track", "")]
    [InlineData("--track", "repo/main", "--track", "repo/other")]
    [InlineData("--track", "repo/main", "--json", "--json")]
    [InlineData("--track", "repo/main", "--dry-run", "--dry-run")]
    [InlineData("--track", "repo/main", "--now")]
    [InlineData("repo/main")]
    public async Task A_malformed_argument_list_is_a_usage_refusalAsync(params string[] args)
    {
        (int exit, string output, string error) = await RunAsync(args);

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains(SuccessionCommand.Usage, error, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    [Theory]
    [InlineData("a/b/c")]
    [InlineData("bad track")]
    [InlineData("/main")]
    public async Task A_track_that_is_not_a_track_name_is_refused_naming_the_ruleAsync(string track)
    {
        (int exit, _, string error) = await RunAsync(["--track", track]);

        Assert.Equal(2, exit);
        Assert.Contains("--track needs a track", error, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    // ---- the server checks -------------------------------------------------------------------------------------

    [Theory]
    [InlineData(LaunchRefused.ServerDown)]
    [InlineData(LaunchRefused.VersionRefused)]
    public async Task A_refused_server_check_exits_with_its_own_code_and_prints_the_reason_and_detailAsync(int code)
    {
        // The documented behavior of a sandboxed caller whose user bus is masked (the smoke's probe 4): the verified
        // connection refuses with exit 8, and the verb passes the code through untouched.
        SuccessionCommand.Host host = HostFor(TimeProvider.System, connect: _ => throw new LaunchRefusedException(code, "the server cannot be verified", "the user bus is masked"));

        (int exit, string output, string error) = await RunAsync(["--track", Track, "--dry-run", "--json"], host);

        Assert.Equal(code, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("lean-worker opencode2 succeed: the server cannot be verified", error, StringComparison.Ordinal);
        Assert.Contains("the user bus is masked", error, StringComparison.Ordinal);
        Assert.False(File.Exists(LockPath));
    }

    [Fact]
    public async Task An_unusable_v2_home_is_a_refusal_exit_2Async()
    {
        SuccessionCommand.Host host = HostFor(TimeProvider.System, connect: _ => throw new LaunchException("the v2 home is not usable"));

        (int exit, _, string error) = await RunAsync(["--track", Track], host);

        Assert.Equal(2, exit);
        Assert.Contains("the v2 home is not usable", error, StringComparison.Ordinal);
    }

    // ---- skip, refuse: exit codes and the --json shape -----------------------------------------------------------

    [Fact]
    public async Task A_track_with_no_session_is_a_skip_exit_0_with_the_plain_lineAsync()
    {
        (int exit, string output, string error) = await RunAsync(["--track", Track]);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        Assert.StartsWith("opencode2 succeed: track repo/main: skip: ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_says_so_in_the_plain_lineAsync()
    {
        (int exit, string output, _) = await RunAsync(["--track", Track, "--dry-run"]);

        Assert.Equal(0, exit);
        Assert.StartsWith("opencode2 succeed (dry run): track repo/main: skip: ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_json_of_a_skip_has_exactly_the_contract_keysAsync(bool dryRun)
    {
        string[] args = dryRun ? ["--track", Track, "--json", "--dry-run"] : ["--track", Track, "--json"];

        (int exit, string output, string error) = await RunAsync(args);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);
        JsonObject json = (JsonObject)JsonNode.Parse(output)!;
        Assert.Equal(["track", "decision", "reason", "predecessor", "successor", "resume", "needsAttention", "dryRun"], [.. json.Select(p => p.Key)]);
        Assert.Equal(Track, json["track"]!.GetValue<string>());
        Assert.Equal("skip", json["decision"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(json["reason"]!.GetValue<string>()));
        Assert.Null(json["predecessor"]);
        Assert.Null(json["successor"]);
        Assert.False(json["resume"]!.GetValue<bool>());
        Assert.False(json["needsAttention"]!.GetValue<bool>());
        Assert.Equal(dryRun, json["dryRun"]!.GetValue<bool>());
        _ = Assert.Single(output.TrimEnd().Split('\n'));
    }

    [Fact]
    public async Task A_worker_only_track_is_a_skip_not_a_refusalAsync()
    {
        _server.Sessions.Add(FakeV2Server.Session("ses_w", "/work/repo", (JsonObject)JsonNode.Parse($$"""{"track":"{{Track}}","role":"worker","run":"r2","generation":1}""")!));

        (int exit, string output, _) = await RunAsync(["--track", Track]);

        Assert.Equal(0, exit);
        Assert.Contains(": skip: ", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_live_orchestrators_are_a_refusal_exit_2_with_the_reason_on_stderr_onlyAsync()
    {
        AddOrchestrator("ses_a");
        AddOrchestrator("ses_b");

        (int exit, string output, string error) = await RunAsync(["--track", Track]);

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("lean-worker opencode2 succeed: refused: ", error, StringComparison.Ordinal);
        Assert.Contains("two live orchestrators", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_with_json_prints_the_decision_object_on_stdoutAsync()
    {
        // The exit code of a --json refusal is not pinned: the verb returns 0 here while its header says "a refusal
        // exits 2" (reported to the writer as an open contract question).
        AddOrchestrator("ses_a");
        AddOrchestrator("ses_b");

        (_, string output, _) = await RunAsync(["--track", Track, "--json", "--dry-run"]);

        JsonObject json = (JsonObject)JsonNode.Parse(output)!;
        Assert.Equal("refuse", json["decision"]!.GetValue<string>());
        Assert.Contains("two live orchestrators", json["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(json["dryRun"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_verb_only_reads_the_server_it_never_creates_patches_or_postsAsync()
    {
        AddOrchestrator("ses_a");

        _ = await RunAsync(["--track", Track, "--dry-run"]);

        Assert.NotEmpty(_server.Requests);
        Assert.All(_server.Requests, r => Assert.Equal("GET", r.Method));
        Assert.Empty(_server.Creates);
    }

    // ---- the succession lock ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_verb_takes_the_succession_lock_in_a_private_tracks_folder_and_frees_it_afterAsync()
    {
        (int exit, _, _) = await RunAsync(["--track", Track]);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(LockPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(LockPath)!));
        await using FileStream again = await HoldAsync(LockPath);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_second_verb_while_the_lock_is_held_waits_then_refuses_exit_2_naming_the_lockAsync()
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
        await using FileStream held = await HoldAsync(LockPath);

        (int exit, string output, string error) = await RunAsync(["--track", Track], HostFor(new ScaledClock()));

        Assert.Equal(2, exit);
        Assert.Equal(string.Empty, output);
        Assert.Contains("the succession lock of track repo/main", error, StringComparison.Ordinal);
        Assert.Contains("another tick or verb holds it", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_lock_of_another_track_does_not_hold_this_one_backAsync()
    {
        string other = Path.Combine(_state, "tracks", "repo@other.succession.lock");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        await using FileStream held = await HoldAsync(other);

        (int exit, _, _) = await RunAsync(["--track", Track], HostFor(new ScaledClock()));

        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task A_symbolic_link_for_the_tracks_folder_is_refusedAsync()
    {
        string target = Path.Combine(_base, "elsewhere");
        _ = Directory.CreateDirectory(target);
        _ = Directory.CreateSymbolicLink(Path.Combine(_state, "tracks"), target);

        (int exit, _, string error) = await RunAsync(["--track", Track]);

        Assert.Equal(2, exit);
        Assert.Contains("is a symbolic link", error, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public async Task A_host_with_no_state_directory_decides_without_a_lockAsync()
    {
        (int exit, string output, _) = await RunAsync(["--track", Track], HostFor(TimeProvider.System, withState: false));

        Assert.Equal(0, exit);
        Assert.Contains(": skip: ", output, StringComparison.Ordinal);
        Assert.False(Path.Exists(Path.Combine(_state, "tracks")));
    }
}
