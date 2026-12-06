using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The waits view through `lw status` (docs/spec/lw-runs-waits.md, N1, N4, N5), the command with a fake opencode 2
/// server, a fake terminal and a fake clock: the WAITS section after the run lines of the default machine scope (one-shot
/// and --watch), `--waits` alone (plain, --json, --watch), no section in the other scopes, a stale or missing snapshot,
/// the usage errors of --waits, and the promise that the view writes nothing.
/// </summary>
[Collection("launcher-process-state")]
public sealed class WaitsViewCommandTests : IAsyncDisposable
{
    private const string Header = "waits: lost 2 ignored 1 held 3 (snapshot 2026-11-22T11:59:50Z)";

    private readonly StatusServerRig _rig = new();
    private FakeStatusServer? _joined;

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        _joined?.Dispose();
    }

    private string SnapshotPath => Path.Combine(_rig.Idx.State, "sessionctl", "snapshot.json");

    private void Snapshot(string text)
    {
        Fs.MakeDir(Path.GetDirectoryName(SnapshotPath)!);
        Fs.Write(SnapshotPath, text);
    }

    // With a server: the one fake server with the run "joined" (made once, ended with the test); without: no opencode 2 server.
    private StatusSources Sources(bool server)
    {
        if (!server)
        {
            return new StatusSources(connect: null, _rig.Idx.State, configProblem: null);
        }

        _joined ??= StatusServerRig.JoinedOnly(_rig.AddJoined());
        return _rig.SourcesOf(_joined);
    }

    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string[] Words(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    // ---------- N1: where the section shows ----------

    [Fact]
    public async Task N1_the_default_machine_scope_prints_the_waits_section_after_the_run_linesAsync()
    {
        Snapshot(WaitsViewTests.Full);

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: true), terminal: null);

        Assert.Equal(0, call.Code);
        string[] lines = Lines(call.Output);
        int header = Array.IndexOf(lines, Header);
        Assert.True(header > 0, call.Output);
        Assert.Contains(lines[..header], l => l.Contains("joined", StringComparison.Ordinal));
        Assert.Equal(["STATE", "WAIT", "TRACK", "UNIT/JOB", "DEADLINE", "RENEWED", "NOTE"], Words(lines[header + 1]));
        Assert.Equal(header + 2 + 9, lines.Length);
        Assert.Equal(["overdue", "!", "w2", "alpha", "lw-alpha.r1.service", "2026-11-22T11:00:00Z", "×2", "late", "!"], Words(lines[header + 3]));
    }

    [Fact]
    public async Task N1_json_carries_the_waits_array_beside_the_runsAsync()
    {
        Snapshot(WaitsViewTests.Full);

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: true), terminal: null, "--json");

        Assert.Equal(0, call.Code);
        JsonObject doc = JsonNode.Parse(call.Output)!.AsObject();
        JsonArray waits = doc["waits"]!.AsArray();
        Assert.Equal(9, waits.Count);
        Assert.Equal("overdue !", waits[1]!["state"]!.GetValue<string>());
        Assert.True(waits[1]!["marked"]!.GetValue<bool>());
        Assert.NotNull(doc["runs"]);
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("--owner k:1")]
    [InlineData("--here")]
    [InlineData("--run")]
    public async Task N1_the_all_owner_here_and_run_scopes_add_no_waits_sectionAsync(string scope)
    {
        Snapshot(WaitsViewTests.Full);
        string[] args = Words(scope);
        if (scope is "--here")
        {
            args = [.. args, "--runs-root", _rig.Idx.Root];
        }

        if (scope is "--run")
        {
            args = [.. args, _rig.Idx.Add("solo").Dir];
        }

        StatusSources sources = Sources(server: true);
        foreach (string json in new[] { string.Empty, "--json" })
        {
            string[] all = json.Length is 0 ? args : [.. args, json];
            StatusServerRig.Call call = await _rig.CallAsync(sources, terminal: null, all);

            Assert.Equal(0, call.Code);
            Assert.DoesNotContain("waits", call.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("RENEWED", call.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void N1_the_wait_scope_is_not_the_machine_scope()
    {
        StatusSources server = Sources(server: true);
        StatusCommand.StatusArgs plain = new(Run: null, Here: false, RunsRoot: null, Since: null, Json: false);

        Assert.True(StatusCommand.Machine(plain, server));
        Assert.False(StatusCommand.Machine(plain with { Wait = true }, server));
        Assert.False(StatusCommand.Machine(plain with { All = true }, server));
        Assert.False(StatusCommand.Machine(plain with { Here = true }, server));
        Assert.False(StatusCommand.Machine(plain with { Owner = "k:1" }, server));
        Assert.False(StatusCommand.Machine(plain with { Run = "x" }, server));
    }

    // What the built code does where the spec's "default (machine) scope" is not the machine scope: without a configured
    // opencode 2 server the default scope is the caller's own runs, so no caller identity is exit 2 and no waits section.
    [Fact]
    public async Task N1_without_a_configured_server_the_default_scope_is_the_callers_own_and_has_no_waits_sectionAsync()
    {
        Snapshot(WaitsViewTests.Full);

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: false), terminal: null);

        Assert.Equal(2, call.Code);
        Assert.Contains("cannot tell which session you are", call.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("waits:", call.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task N1_the_default_scope_without_a_snapshot_lists_the_runs_as_ever_and_says_nothing_of_waitsAsync()
    {
        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: true), terminal: null);

        Assert.Equal(0, call.Code);
        Assert.Contains("joined", call.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("waits", call.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("snapshot", call.Output, StringComparison.Ordinal);
    }

    // ---------- N5: --waits ----------

    [Fact]
    public async Task N5_waits_shows_only_the_section_without_a_server_a_caller_or_run_rowsAsync()
    {
        Snapshot(WaitsViewTests.Full);
        _ = _rig.Idx.Add("solo", ["k:1"]);

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: false), terminal: null, "--waits");

        Assert.Equal(0, call.Code);
        string[] lines = Lines(call.Output);
        Assert.Equal(Header, lines[0]);
        Assert.Equal(["STATE", "WAIT", "TRACK", "UNIT/JOB", "DEADLINE", "RENEWED", "NOTE"], Words(lines[1]));
        Assert.Equal(11, lines.Length);
        Assert.DoesNotContain("solo", call.Output, StringComparison.Ordinal);
        Assert.Equal(["held", "!", "w3", "alpha", "-", "2026-11-22T13:00:00Z", "×1", "-"], Words(lines[4]));
    }

    [Fact]
    public async Task N5_waits_json_is_the_document_with_only_the_waits_arrayAsync()
    {
        Snapshot(WaitsViewTests.Full);

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: true), terminal: null, "--waits", "--json");

        Assert.Equal(0, call.Code);
        JsonObject doc = JsonNode.Parse(call.Output)!.AsObject();
        Assert.Equal(["schema", "generated_at", "waits"], doc.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal("2026-11-22T12:00:00.000Z", doc["generated_at"]!.GetValue<string>());
        Assert.Equal(9, doc["waits"]!.AsArray().Count);
        Assert.Null(doc["runs"]);
    }

    [Theory]
    [InlineData("--waits --all")]
    [InlineData("--waits --here")]
    [InlineData("--waits --run /x")]
    [InlineData("--waits --owner k:1")]
    [InlineData("--waits --since 1h")]
    [InlineData("--waits --started-after 2026-11-22T10:00:00Z")]
    [InlineData("--waits --whoami")]
    [InlineData("--waits --wait")]
    [InlineData("--waits --any")]
    [InlineData("--waits --timeout 5m")]
    public async Task N5_waits_takes_no_scope_and_none_of_the_run_window_or_wait_options_exit_2Async(string args)
    {
        Snapshot(WaitsViewTests.Full);

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: true), terminal: null, Words(args));

        Assert.Equal(2, call.Code);
        Assert.Contains("--waits takes no", call.Output, StringComparison.Ordinal);
    }

    // ---------- N4: a stale snapshot ----------

    [Fact]
    public async Task N4_a_stale_snapshot_says_so_in_the_header_and_every_row_reads_stale_none_dropped_or_inventedAsync()
    {
        Snapshot(WaitsViewTests.Full.Replace("2026-11-22T11:59:50Z", "2026-11-22T11:55:00Z", StringComparison.Ordinal));

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: false), terminal: null, "--waits");

        string[] lines = Lines(call.Output);
        Assert.Equal("waits: snapshot stale (5m00s); tick dead?", lines[0]);
        Assert.Equal(11, lines.Length);
        Assert.All(lines[2..], l => Assert.Equal("stale", Words(l)[0]));
        Assert.DoesNotContain("!", call.Output, StringComparison.Ordinal);
        Assert.Equal(["stale", "w2", "alpha", "lw-alpha.r1.service", "2026-11-22T11:00:00Z", "×2", "late"], Words(lines[3]));
    }

    [Fact]
    public async Task N4_a_stale_snapshot_in_the_default_scope_json_marks_nothingAsync()
    {
        Snapshot(WaitsViewTests.Full.Replace("2026-11-22T11:59:50Z", "2026-11-22T11:00:00Z", StringComparison.Ordinal));

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: true), terminal: null, "--json");

        JsonArray waits = JsonNode.Parse(call.Output)!["waits"]!.AsArray();
        Assert.Equal(9, waits.Count);
        Assert.All(waits, w => Assert.Equal("stale", w!["state"]!.GetValue<string>()));
        Assert.All(waits, w => Assert.False(w!["marked"]!.GetValue<bool>()));
    }

    // ---------- a missing or unusable snapshot: what the built code does ----------

    [Fact]
    public async Task N5_waits_without_a_snapshot_says_where_it_looked_exits_0_and_prints_no_tableAsync()
    {
        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: false), terminal: null, "--waits");

        Assert.Equal(0, call.Code);
        Assert.Equal($"lean-worker status: no sessionctl snapshot at {SnapshotPath}; install or enable sessionctl\n", call.Output.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public async Task N5_waits_with_a_snapshot_that_is_not_schema_1_acts_as_if_there_were_noneAsync()
    {
        Snapshot("""{"schema":2,"generatedAt":"2026-11-22T11:59:50Z"}""");

        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: false), terminal: null, "--waits");

        Assert.Equal(0, call.Code);
        Assert.StartsWith("lean-worker status: no sessionctl snapshot at ", call.Output, StringComparison.Ordinal);
    }

    // With --json stdout is the JSON document alone (no waits key); the message line goes to stderr.
    [Fact]
    public async Task N5_waits_json_without_a_snapshot_prints_a_document_with_no_waits_key_and_the_message_line_on_stderrAsync()
    {
        StatusServerRig.Call call = await _rig.CallAsync(Sources(server: false), terminal: null, "--waits", "--json");

        Assert.Equal(0, call.Code);
        JsonObject doc = JsonNode.Parse(call.Output)!.AsObject();
        Assert.Equal(["schema", "generated_at"], doc.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal($"lean-worker status: no sessionctl snapshot at {SnapshotPath}; install or enable sessionctl\n", call.Stderr.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    // ---------- the view writes nothing ----------

    [Fact]
    public async Task N5_no_mode_of_the_view_writes_to_the_store_or_touches_the_snapshotAsync()
    {
        Snapshot(WaitsViewTests.Full);
        string bytes = Fs.Read(SnapshotPath);
        DateTime written = File.GetLastWriteTimeUtc(SnapshotPath);
        string[] before = [.. Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Idx.State, "sessionctl"), "*", SearchOption.AllDirectories)];

        foreach (string[] args in new string[][] { [], ["--json"], ["--waits"], ["--waits", "--json"] })
        {
            _ = await _rig.CallAsync(Sources(server: true), terminal: null, args);
        }

        Assert.Equal(bytes, Fs.Read(SnapshotPath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(SnapshotPath));
        Assert.Equal(before.Order(StringComparer.Ordinal), Directory.EnumerateFileSystemEntries(Path.Combine(_rig.Idx.State, "sessionctl"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    // ---------- --watch ----------

    private async Task<string> WatchAsync(StatusSources sources, params string[] args)
    {
        FakeStatusTerminal terminal = new() { Width = 160, Height = 40 };
        terminal.Press('q');
        StatusServerRig.Call call = await _rig.CallAsync(sources, terminal, args);
        Assert.Equal(0, call.Code);
        return call.Output;
    }

    [Fact]
    public async Task N1_the_default_watch_draws_the_runs_and_the_waits_sectionAsync()
    {
        Snapshot(WaitsViewTests.Full);

        string output = await WatchAsync(Sources(server: true), "--watch");

        Assert.Contains("joined", output, StringComparison.Ordinal);
        Assert.Contains(Header, output, StringComparison.Ordinal);
        Assert.Contains("lw-alpha.r1.service", output, StringComparison.Ordinal);
        Assert.Contains("overdue !", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task N5_waits_watch_draws_only_the_section_and_no_run_rowsAsync()
    {
        Snapshot(WaitsViewTests.Full);

        string output = await WatchAsync(Sources(server: true), "--waits", "--watch");

        Assert.Contains(Header, output, StringComparison.Ordinal);
        Assert.Contains("held !", output, StringComparison.Ordinal);
        Assert.DoesNotContain("joined", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task N4_a_stale_snapshot_in_a_watch_reads_stale_in_every_rowAsync()
    {
        Snapshot(WaitsViewTests.Full.Replace("2026-11-22T11:59:50Z", "2026-11-22T11:50:00Z", StringComparison.Ordinal));

        string output = await WatchAsync(Sources(server: false), "--waits", "--watch");

        Assert.Contains("waits: snapshot stale (10m00s); tick dead?", output, StringComparison.Ordinal);
        Assert.Contains("stale", output.Replace("waits: snapshot stale", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("overdue", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task N5_waits_watch_without_a_snapshot_draws_no_section_and_endsAsync()
    {
        string output = await WatchAsync(Sources(server: false), "--waits", "--watch");

        Assert.DoesNotContain("waits:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("joined", output, StringComparison.Ordinal);
    }
}
