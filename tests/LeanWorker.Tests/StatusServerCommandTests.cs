using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The one-shot `status` with an opencode 2 server configured (spec T1-T3; plan P3-10), through the command with a fake
/// server (StatusSources' connect seam) over hand-made runs in an index: the default scope is the whole machine (every
/// indexed run, every session of the server) unless --here, --run, --owner or --wait; the one table and its --json
/// `table` objects; without a server and without a Claude record the v1 listing is byte for byte the same; and the
/// password never in the table, --json or the error stream, also through the real sources of a runtime.json whose
/// server does not answer.
/// </summary>
[Collection("launcher-process-state")]
public sealed class StatusServerCommandTests : IAsyncDisposable
{
    private const string Secret = "hunter2-p3-10-secret";

    private readonly StatusServerRig _rig = new();

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private StatusIndexRig Idx => _rig.Idx;

    /// <summary>
    /// A server with the worker session ses_w (running) of the run "joined" (its id <paramref name="joined"/> in the
    /// session's metadata.run), an orchestrator session of track repo and a running session of another tool whose
    /// directory holds escapes.
    /// </summary>
    private static FakeStatusServer Machine(string joined)
    {
        FakeStatusServer server = new();
        server.Sessions.AddRange([
            FakeStatusServer.Session("ses_w", FakeStatusServer.Meta("repo", run: joined)),
            FakeStatusServer.Session("ses_o", FakeStatusServer.Meta("repo", SessionMeta.Orchestrator, run: "20261202-000000-orch")),
            FakeStatusServer.Session("ses_tool", directory: "/work/\u001b[2Jtool\u0007"),
        ]);
        _ = server.Active.Add("ses_w");
        _ = server.Active.Add("ses_tool");
        return server;
    }

    // The runs "joined" and "other-owner"; returns the joined run's id.
    private string AddRuns()
    {
        string joined = _rig.AddJoined();
        _ = Idx.Add("other-owner", ["k:2"]);
        return joined;
    }

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "--json" }, true)]
    [InlineData(new[] { "--watch" }, true)]
    [InlineData(new[] { "--since", "2h" }, true)]
    [InlineData(new[] { "--wait" }, false)]
    [InlineData(new[] { "--here" }, false)]
    [InlineData(new[] { "--run", "/x" }, false)]
    [InlineData(new[] { "--owner", "k:1" }, false)]
    [InlineData(new[] { "--owner", "track:repo" }, false)]
    [InlineData(new[] { "--all" }, false)]
    public void The_default_scope_is_the_whole_machine_only_with_a_server_and_no_scope_or_wait(IReadOnlyList<string> args, bool machine)
    {
        using FakeStatusServer server = new();
        StatusCommand.StatusArgs a = StatusCommand.Parse([.. args]);

        Assert.Equal(machine, StatusCommand.Machine(a, _rig.SourcesOf(server)));
        Assert.False(StatusCommand.Machine(a, StatusSources.None));
    }

    [Fact]
    public async Task With_a_server_the_default_lists_the_whole_machine_as_one_table_and_without_one_it_needs_a_callerAsync()
    {
        using FakeStatusServer server = Machine(AddRuns());

        StatusServerRig.Call with = await _rig.CallAsync(_rig.SourcesOf(server), terminal: null);
        StatusServerRig.Call without = await _rig.CallAsync(StatusSources.None, terminal: null);

        Assert.Equal(0, with.Code);
        string[] lines = StatusIndexRig.Lines(with.Output);
        Assert.Contains("whole machine (", lines[0], StringComparison.Ordinal);
        Assert.Equal(["TRACK", "ROLE", "STATE", "NAME", "STEP", "TIME", "FILL", "COST", "VERDICT", "NOTE"], lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        string joined = Assert.Single(lines, l => l.Contains("ses_w", StringComparison.Ordinal) || l.Contains("joined", StringComparison.Ordinal));
        Assert.StartsWith("repo", joined, StringComparison.Ordinal);
        Assert.Contains("running", joined, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("other-owner", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("20261202-000000-orch", StringComparison.Ordinal) && l.Contains("orch", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("ses_tool", StringComparison.Ordinal));
        Assert.DoesNotContain("\u001b", with.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", with.Output, StringComparison.Ordinal);
        Assert.Equal(2, without.Code);
        Assert.Contains(StatusCommand.NoCaller, without.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_owner_scope_with_a_server_lists_that_owners_runs_and_no_session_rowAsync()
    {
        using FakeStatusServer server = Machine(AddRuns());

        StatusServerRig.Call call = await _rig.CallAsync(_rig.SourcesOf(server), terminal: null, "--owner", "k:1");

        string row = Assert.Single(StatusIndexRig.Rows(call.Output)[1..]);
        Assert.Equal(0, call.Code);
        Assert.DoesNotContain("whole machine", call.Output, StringComparison.Ordinal);
        Assert.Contains("joined", row, StringComparison.Ordinal);
        Assert.Contains("running", row, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_json_rows_carry_a_table_object_and_the_session_rows_their_keyAsync()
    {
        using FakeStatusServer server = Machine(AddRuns());
        server.Fail("/api/session/ses_o/inbox");

        StatusServerRig.Call call = await _rig.CallAsync(_rig.SourcesOf(server), terminal: null, "--json");

        JsonObject doc = JsonNode.Parse(call.Output)!.AsObject();
        List<JsonObject> rows = StatusIndexRig.JsonRows(call.Output);
        Assert.All(rows, r => Assert.NotNull(r["table"]));
        JsonObject joined = Assert.Single(rows, r => r["run"]?["name"]?.GetValue<string>() is "joined");
        Assert.Equal("index", joined["table"]!["source"]!.GetValue<string>());
        Assert.Equal("running", joined["table"]!["state"]!.GetValue<string>());
        Assert.Equal("repo", joined["table"]!["track"]!.GetValue<string>());
        JsonObject orch = Assert.Single(rows, r => r["key"]?.GetValue<string>() is "s:ses_o");
        Assert.Equal("server", orch["table"]!["source"]!.GetValue<string>());
        Assert.Equal("ses_o", orch["table"]!["session_id"]!.GetValue<string>());
        Assert.Equal("orchestrator", orch["table"]!["role"]!.GetValue<string>());
        Assert.Contains("1 server reads failed", doc["note"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_server_or_a_record_the_v1_listing_is_the_same_byte_for_byteAsync()
    {
        _ = AddRuns();
        _ = Idx.Add("ended", ["k:1"], endedAgo: TimeSpan.FromMinutes(3), status: "error");
        StatusSources files = new(connect: null, Idx.State, configProblem: null);
        string[][] calls = [["--all"], ["--all", "--json"], ["--owner", "k:1"], ["--owner", "k:1", "--json"]];

        foreach (string[] args in calls)
        {
            StatusServerRig.Call none = await _rig.CallAsync(StatusSources.None, terminal: null, args);
            StatusServerRig.Call withFiles = await _rig.CallAsync(files, terminal: null, args);

            Assert.Equal(0, none.Code);
            Assert.Equal(none.Output, withFiles.Output);
            Assert.DoesNotContain("TRACK", none.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("\"table\"", none.Output, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Writes undelivered.jsonl under the rig's state directory with <paramref name="lines"/>.
    /// </summary>
    private void WakeLog(params string[] lines)
    {
        string log = UndeliveredLog.PathIn(Idx.State);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, string.Concat(lines.Select(l => l + "\n")));
    }

    [Theory]
    [InlineData("no server")]
    [InlineData("a broken opencode2 block")]
    public async Task An_open_wake_without_a_server_makes_the_one_table_with_its_marksAsync(string how)
    {
        string joined = AddRuns();
        WakeLog(StatusMergeTests.WakeLine(joined, "undelivered"), StatusMergeTests.WakeLine("20261202-000000-gone", "undelivered", "msg_lw02"));
        // M4: runtime.json's opencode2 block removed (no server) or broken (a config problem): the wakes are not delivered
        // in exactly these cases, and their marks stay on the table.
        StatusSources sources = new(connect: null, Idx.State, configProblem: how is "no server" ? null : "runtime.json: the opencode2 block cannot be used");

        StatusServerRig.Call call = await _rig.CallAsync(sources, terminal: null, "--all");

        string[] lines = StatusIndexRig.Lines(call.Output);
        Assert.Equal(0, call.Code);
        Assert.Contains(lines, l => l.StartsWith("TRACK", StringComparison.Ordinal));
        string run = Assert.Single(lines, l => l.Contains("joined", StringComparison.Ordinal));
        Assert.Contains(StatusMerge.WakeMark, run, StringComparison.Ordinal);
        Assert.Contains(" !", run, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("20261202-000000-gone", StringComparison.Ordinal) && l.Contains(StatusMerge.WakeMark, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wake_log_without_an_open_wake_leaves_the_v1_listing_the_same_byte_for_byteAsync()
    {
        string joined = AddRuns();
        WakeLog(StatusMergeTests.WakeLine(joined, "undelivered"), StatusMergeTests.WakeLine(joined, "delivered"));
        StatusSources files = new(connect: null, Idx.State, configProblem: null);

        foreach (string[] args in new[] { new[] { "--all" }, ["--all", "--json"], ["--owner", "k:1"] })
        {
            StatusServerRig.Call none = await _rig.CallAsync(StatusSources.None, terminal: null, args);
            StatusServerRig.Call withLog = await _rig.CallAsync(files, terminal: null, args);

            Assert.Equal(0, withLog.Code);
            Assert.Equal(none.Output, withLog.Output);
            Assert.DoesNotContain("TRACK", withLog.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_claude_record_alone_makes_the_one_tableAsync()
    {
        _ = AddRuns();
        // M5: the record's pid is a process started (an hour ago, 50 s after the boot) before the record's startedAt.
        Idx.Proc.Boot(StatusDocs.Now - TimeSpan.FromHours(1));
        string folder = Path.Combine(Idx.State, ClaudeRecordSource.FolderName);
        _ = Directory.CreateDirectory(folder);
        JsonObject record = new()
        {
            ["schema"] = 1,
            ["track"] = "repo",
            ["sessionId"] = "c0ffee",
            ["pid"] = StatusDocs.LauncherPid,
            ["startedAt"] = StatusDocs.Stamp(StatusDocs.Now),
        };
        await File.WriteAllTextAsync(Path.Combine(folder, "repo@.json"), record.ToJsonString(), Token);

        StatusServerRig.Call call = await _rig.CallAsync(new StatusSources(connect: null, Idx.State, configProblem: null), terminal: null, "--all");

        string[] lines = StatusIndexRig.Lines(call.Output);
        Assert.Equal(0, call.Code);
        Assert.Contains(lines, l => l.Contains("claude c0ffee", StringComparison.Ordinal) && l.Contains("running", StringComparison.Ordinal));
        Assert.StartsWith("TRACK", lines[1], StringComparison.Ordinal);
    }

    // Where a failure whose text holds the password is made: the connection, the list, the active set, an inbox read.
    private static readonly Dictionary<string, Action<FakeStatusServer>> _secretFailures = new(StringComparer.Ordinal)
    {
        ["connect"] = _ => { },
        ["list"] = s => s.Route("/api/session?", _ => throw new InvalidOperationException(Secret)),
        ["active"] = s => s.Route("/api/session/active", _ => throw new HttpRequestException(Secret)),
        ["inbox"] = s => s.Route("/api/session/ses_o/inbox", _ => throw new IOException(Secret)),
    };

    public static TheoryData<string> SecretPaths => [.. _secretFailures.Keys];

    [Theory]
    [MemberData(nameof(SecretPaths))]
    public async Task A_failure_whose_text_holds_the_password_never_shows_itAsync(string where)
    {
        using FakeStatusServer server = Machine(AddRuns());
        _secretFailures[where](server);
        StatusSources sources = where is "connect"
            ? new StatusSources(_ => throw new HttpRequestException("Basic opencode:" + Secret), Idx.State, configProblem: null)
            : _rig.SourcesOf(server);

        StatusServerRig.Call plain = await _rig.CallAsync(sources, terminal: null);
        StatusServerRig.Call json = await _rig.CallAsync(sources, terminal: null, "--json");

        Assert.Equal(0, plain.Code);
        Assert.Equal(0, json.Code);
        foreach (string text in new[] { plain.Output, plain.Stderr, json.Output, json.Stderr })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        }

        Assert.Contains(where is "inbox" ? "1 server reads failed" : "opencode 2 server stale", plain.Output, StringComparison.Ordinal);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task The_real_sources_of_a_server_that_does_not_answer_show_it_stale_and_never_the_passwordAsync()
    {
        _ = AddRuns();
        string config = Idx.Outside();
        string passwordFile = Path.Combine(config, "server.password");
        await File.WriteAllTextAsync(passwordFile, Secret + "\n", Token);
        File.SetUnixFileMode(passwordFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        int port;
        using (TcpListener probe = new(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        JsonObject runtime = new()
        {
            ["schema"] = 1,
            ["opencodeDefault"] = "v1",
            ["opencode2"] = new JsonObject
            {
                ["url"] = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture),
                ["home"] = Path.Combine(config, "v2home"),
                ["passwordFile"] = passwordFile,
            },
        };
        await File.WriteAllTextAsync(Path.Combine(config, RuntimeConfig.FileName), runtime.ToJsonString(), Token);
        using EnvScope env = EnvScope.Clean((ConfigDir.OverrideVariable, config), (StatusIndex.StateDirVariable, Idx.State));
        StatusSources sources = StatusSources.Host(name => Environment.GetEnvironmentVariable(name));

        StatusServerRig.Call plain = await _rig.CallAsync(sources, terminal: null);
        StatusServerRig.Call json = await _rig.CallAsync(sources, terminal: null, "--json");

        Assert.True(sources.ServerConfigured);
        Assert.Equal(0, plain.Code);
        Assert.Equal(0, json.Code);
        Assert.Contains("opencode 2 server stale", plain.Output, StringComparison.Ordinal);
        Assert.Contains("whole machine", plain.Output, StringComparison.Ordinal);
        foreach (string text in new[] { plain.Output, plain.Stderr, json.Output, json.Stderr })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_real_sources_pass_runtime_jsons_opencode2_home_as_the_v2_home_of_the_reload_checkAsync()
    {
        // #295: the location check matches <home>/plugins/lean-worker-reload, so status must know the configured home.
        string config = Idx.Outside();
        string home = Path.Combine(config, "v2home");
        JsonObject runtime = new()
        {
            ["schema"] = 1,
            ["opencodeDefault"] = "v1",
            ["opencode2"] = new JsonObject
            {
                ["url"] = "http://127.0.0.1:1",
                ["home"] = home,
                ["passwordFile"] = Path.Combine(config, "server.password"),
            },
        };
        await File.WriteAllTextAsync(Path.Combine(config, RuntimeConfig.FileName), runtime.ToJsonString(), Token);
        using EnvScope env = EnvScope.Clean((ConfigDir.OverrideVariable, config), (StatusIndex.StateDirVariable, Idx.State));

        StatusSources sources = StatusSources.Host(name => Environment.GetEnvironmentVariable(name));

        Assert.True(sources.ServerConfigured);
        Assert.Equal(home, sources.V2Home);
    }
}
