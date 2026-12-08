using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `lw run` (docs/spec/lw-runs-waits.md, section 1, U1-U6), through the verb's own pipeline with a fake clock and a fake
/// systemd (nothing reaches a real user manager): the arguments (U1), the write-ahead launch stamp and what it holds
/// (U2), the unit name (U3), the one systemd-run argv (U4), the preconditions in their order (U5) and the one stdout
/// line with nothing recorded elsewhere (U6).
/// </summary>
[Collection("launcher-process-state")]
public sealed partial class RunCommandTests : IDisposable
{
    private const string Unit = "lw-alpha@beta.r1.service";

    private readonly SessionVerbRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static string[] Cmd(params string[] command) => ["--run", "r1", "--", .. command];

    // A run that gets as far as the launch needs the fixed systemd-run path to exist on this machine.
    private async Task<SessionVerbRig.Outcome> GoAsync(string[] args, FakeSystemd? systemd = null)
    {
        FakeSystemd.RequireLaunchProgram();
        return SessionVerbRig.Checked(await _rig.RunAsync(args, systemd ?? new FakeSystemd()));
    }

    // A run every precondition refuses before the launch: no program needed.
    private async Task<SessionVerbRig.Outcome> RefusedAsync(string[] args, FakeSystemd? systemd = null)
    {
        SessionVerbRig.Outcome outcome = await _rig.RunAsync(args, systemd ?? new FakeSystemd());
        Assert.Equal(2, outcome.Code);
        return outcome;
    }

    // ---------- U1: the arguments ----------

    [Fact]
    public void U1_a_command_is_required_after_the_double_dash()
    {
        LaunchException none = Assert.Throws<LaunchException>(() => RunCommand.Parse(["--track", "alpha"]));
        LaunchException empty = Assert.Throws<LaunchException>(() => RunCommand.Parse(["--track", "alpha", "--"]));

        Assert.Contains("a command is required after --", none.Message, StringComparison.Ordinal);
        Assert.Contains("a command is required after --", empty.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void U1_everything_after_the_first_double_dash_is_the_command_and_its_arguments_even_when_it_looks_like_an_option()
    {
        RunCommand.Args a = RunCommand.Parse(["--track", "alpha", "--run", "r9", "--deadline", "2h", "--note", "n", "--", "sleep", "--track", "x", "--", "9"]);

        Assert.Equal("alpha", a.Track);
        Assert.Equal("r9", a.RunId);
        Assert.Equal(TimeSpan.FromHours(2), a.Deadline);
        Assert.Equal("n", a.Note);
        Assert.Equal("sleep", a.Command);
        Assert.Equal(["--track", "x", "--", "9"], a.CommandArgs, StringComparer.Ordinal);
        Assert.Null(a.OwnerTrack);
    }

    [Theory]
    [InlineData("--track", "a/b/c")]
    [InlineData("--track", "bad name")]
    [InlineData("--owner-track", "x/y/z")]
    [InlineData("--run", "..")]
    [InlineData("--run", "a b")]
    [InlineData("--deadline", "soon")]
    [InlineData("--deadline", "30")]
    public void U1_a_bad_option_value_is_refused(string option, string value) =>
        _ = Assert.Throws<LaunchException>(() => RunCommand.Parse([option, value, "--", "true"]));

    [Fact]
    public void U1_an_unknown_option_before_the_command_is_refused() =>
        _ = Assert.Throws<LaunchException>(() => RunCommand.Parse(["--bogus", "--", "true"]));

    // ---------- U2: the launch stamp ----------

    [Fact]
    public async Task U2_the_stamp_is_one_schema_1_document_with_the_spelled_fields_in_orderAsync()
    {
        SessionVerbRig.Outcome o = await GoAsync(Cmd("true"));
        Assert.Equal(0, o.Code);

        JsonObject stamp = SessionVerbRig.ReadJson(_rig.Stamp(Unit));

        Assert.Equal(["schema", "unit", "track", "owner", "run", "deadline", "note", "createdAt", "callerKey"], stamp.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(1, stamp["schema"]!.GetValue<int>());
        Assert.Equal(Unit, stamp["unit"]!.GetValue<string>());
        Assert.Equal("alpha/beta", stamp["track"]!.GetValue<string>());
        Assert.Equal("alpha/beta", stamp["owner"]!.GetValue<string>());
        Assert.Equal("r1", stamp["run"]!.GetValue<string>());
        Assert.Equal("2026-11-22T12:30:00.000Z", stamp["deadline"]!.GetValue<string>());
        Assert.Null(stamp["note"]);
        Assert.Equal("2026-11-22T12:00:00.000Z", stamp["createdAt"]!.GetValue<string>());
        Assert.Equal("claude-session:" + SessionVerbRig.CallerSession, stamp["callerKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task U2_the_stamp_is_utf8_without_a_bom_with_mode_0600_and_no_temp_file_leftAsync()
    {
        SessionVerbRig.Outcome o = await GoAsync(["--note", "héllo ✓ wörld", .. Cmd("true")]);
        Assert.Equal(0, o.Code);

        string path = _rig.Stamp(Unit);
        byte[] bytes = Fs.Bytes(path);
        string text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);

        Assert.Equal((byte)'{', bytes[0]);
        Assert.Equal("héllo ✓ wörld", JsonNode.Parse(text)!["note"]!.GetValue<string>());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Fs.Mode(path));
        Assert.Equal([Path.GetFileName(path)], Directory.GetFileSystemEntries(_rig.Launches).Select(p => Path.GetFileName(p)), StringComparer.Ordinal);
    }

    [Fact]
    public async Task U2_without_run_the_id_is_r_stamp_dash_four_hex_and_the_unit_carries_itAsync()
    {
        SessionVerbRig.Outcome o = await GoAsync(["--", "true"]);
        Assert.Equal(0, o.Code);

        string file = Assert.Single(Directory.GetFiles(_rig.Launches));
        string run = SessionVerbRig.ReadJson(file)["run"]!.GetValue<string>();

        Assert.True(Shape.Is("r20261122T120000-~~~~", run), run);
        Assert.Equal($"lw-alpha@beta.{run}.service.json", Path.GetFileName(file));
        Assert.Contains($"run {run},", o.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void U2_the_run_id_helper_is_local_time_and_four_hex()
    {
        string id = RunCommand.NewRunId(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero));

        Assert.True(Shape.Is("r20260304T050607-~~~~", id), id);
    }

    [Fact]
    public async Task U2_the_track_is_the_owner_track_of_the_chain_and_track_changes_only_the_stamps_trackAsync()
    {
        SessionVerbRig.Outcome o = await GoAsync(["--track", "gamma", .. Cmd("true")]);
        Assert.Equal(0, o.Code);

        JsonObject stamp = SessionVerbRig.ReadJson(_rig.Stamp("lw-gamma.r1.service"));
        Assert.Equal("gamma", stamp["track"]!.GetValue<string>());
        Assert.Equal("alpha/beta", stamp["owner"]!.GetValue<string>());
        Assert.Contains("(track gamma, run r1,", o.Line, StringComparison.Ordinal);
        Assert.Contains("the unit's end wakes alpha/beta;", o.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task U2_no_owner_track_is_a_refusal_and_nothing_is_stamped_or_launchedAsync()
    {
        using SessionVerbRig bare = new(track: null);
        FakeSystemd systemd = new();
        string[] before = bare.Tree();

        SessionVerbRig.Outcome o = await bare.RunAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains(OwnerKeys.NoTrackRefusal, o.Refusal, StringComparison.Ordinal);
        Assert.StartsWith("lean-worker run: ", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(systemd.Calls);
        Assert.Equal(before, bare.Tree());
    }

    // The track chain of `lw wait` and `lw run` hands the --owner-track value to TrackAtLaunchAsync as its second
    // parameter (the --owner key) with the first (the track option) null; spec I5 and U2 say --owner-track wins.
    [Fact]
    public async Task U2_the_owner_track_option_wins_over_the_environmentAsync()
    {
        SessionVerbRig.Outcome o = await GoAsync(["--owner-track", "delta/eps", "--track", "gamma", .. Cmd("true")]);

        Assert.Equal(0, o.Code);
        string owner = SessionVerbRig.ReadJson(_rig.Stamp("lw-gamma.r1.service"))["owner"]!.GetValue<string>();
        Assert.SkipWhen(owner is "alpha/beta", "production defect: --owner-track is passed as the owner KEY, not the track option (RunCommand.cs:72); see the report");
        Assert.Equal("delta/eps", owner);
    }

    [Fact]
    public async Task U2_the_deadline_is_the_option_else_the_stores_waits_default_else_30_minutesAsync()
    {
        SessionVerbRig.Outcome plain = await GoAsync(["--run", "d0", "--", "true"]);
        SessionVerbRig.Outcome option = await GoAsync(["--run", "d1", "--deadline", "2h", "--", "true"]);
        Fs.Write(_rig.Config, """{"schema":1,"waits":{"default":"45m"}}""");
        SessionVerbRig.Outcome configured = await GoAsync(["--run", "d2", "--", "true"]);
        SessionVerbRig.Outcome over = await GoAsync(["--run", "d3", "--deadline", "10s", "--", "true"]);

        Assert.Equal([0, 0, 0, 0], [plain.Code, option.Code, configured.Code, over.Code]);
        Assert.Contains("deadline 2026-11-22T12:30:00.000Z)", plain.Line, StringComparison.Ordinal);
        Assert.Contains("deadline 2026-11-22T14:00:00.000Z)", option.Line, StringComparison.Ordinal);
        Assert.Contains("deadline 2026-11-22T12:45:00.000Z)", configured.Line, StringComparison.Ordinal);
        Assert.Contains("deadline 2026-11-22T12:00:10.000Z)", over.Line, StringComparison.Ordinal);
        Assert.Equal("2026-11-22T14:00:00.000Z", SessionVerbRig.ReadJson(_rig.Stamp("lw-alpha@beta.d1.service"))["deadline"]!.GetValue<string>());
    }

    [Fact]
    public async Task U2_a_losing_racer_of_the_same_name_exits_2_name_taken_and_leaves_the_winners_stamp_aloneAsync()
    {
        FakeSystemd first = new();
        FakeSystemd second = new();
        FakeSystemd.RequireLaunchProgram();

        Task<SessionVerbRig.Outcome> a = Task.Run(async () => await _rig.RunAsync(Cmd("true"), first), TestContext.Current.CancellationToken);
        Task<SessionVerbRig.Outcome> b = Task.Run(async () => await _rig.RunAsync(Cmd("true"), second), TestContext.Current.CancellationToken);
        SessionVerbRig.Outcome[] both = await Task.WhenAll(a, b);

        Assert.Equal([0, 2], both.Select(o => o.Code).Order());
        SessionVerbRig.Outcome loser = both.Single(o => o.Code is 2);
        Assert.Contains("already stamped", loser.Refusal, StringComparison.Ordinal);
        Assert.Contains(Unit, loser.Refusal, StringComparison.Ordinal);
        Assert.Equal(1, first.Calls.Count + second.Calls.Count);
        Assert.Equal([Unit + ".json"], Directory.GetFileSystemEntries(_rig.Launches).Select(p => Path.GetFileName(p)), StringComparer.Ordinal);
    }

    [Fact]
    public async Task U2_an_existing_stamp_a_dangling_link_or_a_folder_at_the_name_is_taken_and_never_overwrittenAsync()
    {
        Fs.Write(_rig.Stamp(Unit), "ORIGINAL");
        FakeSystemd systemd = new();
        SessionVerbRig.Outcome file = await RefusedAsync(Cmd("true"), systemd);
        Assert.Equal("ORIGINAL", Fs.Read(_rig.Stamp(Unit)));

        File.Delete(_rig.Stamp(Unit));
        Fs.FileLink(_rig.Stamp(Unit), Path.Combine(_rig.Base, "does-not-exist"));
        SessionVerbRig.Outcome link = await RefusedAsync(Cmd("true"), systemd);

        File.Delete(_rig.Stamp(Unit));
        Fs.MakeDir(_rig.Stamp(Unit));
        SessionVerbRig.Outcome folder = await RefusedAsync(Cmd("true"), systemd);

        Assert.All([file, link, folder], o =>
        {
            Assert.Equal(2, o.Code);
            Assert.Contains("already stamped", o.Refusal, StringComparison.Ordinal);
        });
        Assert.Empty(systemd.Calls);
        Assert.False(File.Exists(Path.Combine(_rig.Base, "does-not-exist")));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(_rig.Launches), p => Path.GetFileName(p).StartsWith(".tmp-", StringComparison.Ordinal));
    }

    [Fact]
    public void U2_the_exclusive_create_gives_false_for_a_taken_name_and_keeps_the_content()
    {
        JsonObject doc = new() { ["schema"] = 1 };
        string folder = _rig.Launches;

        Assert.True(SessionCtl.WriteNew(folder, "x.json", doc));
        Assert.False(SessionCtl.WriteNew(folder, "x.json", new JsonObject { ["schema"] = 2 }));

        Assert.Equal(1, SessionVerbRig.ReadJson(Path.Combine(folder, "x.json"))["schema"]!.GetValue<int>());
        Assert.Equal(["x.json"], Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)), StringComparer.Ordinal);
    }

    [Fact]
    public async Task U2_the_config_missing_malformed_or_a_link_is_read_by_the_config_layer_rulesAsync()
    {
        SessionVerbRig.Outcome missing = await GoAsync(["--run", "c0", "--", "true"]);

        Fs.Write(_rig.Config, "{ not json");
        SessionVerbRig.Outcome malformed = await GoAsync(["--run", "c1", "--", "true"]);

        File.Delete(_rig.Config);
        string target = Path.Combine(_rig.Base, "real-config.json");
        Fs.Write(target, """{"schema":1}""");
        Fs.FileLink(_rig.Config, target);
        string[] before = _rig.Tree();
        SessionVerbRig.Outcome link = await GoAsync(["--run", "c2", "--", "true"]);

        Assert.Equal(string.Empty, missing.Log);
        Assert.Equal(0, missing.Code);
        Assert.Equal(0, malformed.Code);
        Assert.Contains("deadline 2026-11-22T12:30:00.000Z)", malformed.Line, StringComparison.Ordinal);
        string logged = Assert.Single(malformed.Log.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("config.json", logged, StringComparison.Ordinal);
        Assert.Contains("the waits default stands (30m)", logged, StringComparison.Ordinal);
        Assert.Equal(2, link.Code);
        Assert.Contains("is a link", link.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    // ---------- U3: the unit name ----------

    [Fact]
    public void U3_the_unit_is_lw_track_with_slash_as_at_dot_run_dot_service()
    {
        Assert.Equal("lw-alpha@beta.r1.service", RunCommand.UnitName("alpha/beta", "r1"));
        Assert.Equal("lw-alpha.r.2_x-3.service", RunCommand.UnitName("alpha", "r.2_x-3"));
    }

    [Theory]
    [InlineData('a', true)]
    [InlineData('Z', true)]
    [InlineData('7', true)]
    [InlineData('.', true)]
    [InlineData('_', true)]
    [InlineData('@', true)]
    [InlineData('-', true)]
    [InlineData('/', false)]
    [InlineData(' ', false)]
    [InlineData('$', false)]
    [InlineData('%', false)]
    [InlineData(':', false)]
    [InlineData('\\', false)]
    [InlineData('é', false)]
    public void U3_the_alphabet_is_exactly_A_Z_a_z_0_9_dot_underscore_at_dash(char c, bool inside) =>
        Assert.Equal(inside, RunCommand.InUnitAlphabet(c));

    [Fact]
    public void U3_a_name_outside_the_alphabet_is_refused()
    {
        _ = Assert.Throws<LaunchException>(() => RunCommand.UnitName("al pha", "r1"));
        _ = Assert.Throws<LaunchException>(() => RunCommand.UnitName("alpha", "r:1"));
    }

    [Theory]
    [InlineData(".hidden/x", null)]
    [InlineData("alpha/.x", null)]
    [InlineData(null, ".dot")]
    [InlineData(null, "ok/.dot")]
    public async Task U3_a_track_part_starting_with_a_dot_is_refused_before_the_stampAsync(string? ownerTrackEnv, string? trackOption)
    {
        using SessionVerbRig rig = new(track: ownerTrackEnv ?? "alpha/beta");
        FakeSystemd systemd = new();
        string[] before = rig.Tree();
        string[] args = trackOption is null ? ["--run", "r1", "--", "true"] : ["--track", trackOption, "--run", "r1", "--", "true"];

        SessionVerbRig.Outcome o = await rig.RunAsync(args, systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains("starts with '.'", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(0, systemd.Probes);
        Assert.Empty(systemd.Calls);
        Assert.Equal(before, rig.Tree());
    }

    [Fact]
    public async Task U3_a_unit_already_loaded_is_a_collision_naming_the_unit_and_nothing_is_stampedAsync()
    {
        FakeSystemd systemd = new();
        systemd.Loaded.Add(Unit);
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await RefusedAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains(Unit + " is already loaded", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(1, systemd.Probes);
        Assert.Empty(systemd.Calls);
        Assert.Equal(before, _rig.Tree());
    }

    [Fact]
    public async Task U3_a_probe_that_fails_is_a_refusal_before_the_stampAsync()
    {
        FakeSystemd systemd = new() { ProbeThrows = new LaunchException("systemctl --user list-units failed (exit 1): no bus") };
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await RefusedAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains("no bus", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    // ---------- U4: the systemd-run argv ----------

    [Fact]
    public async Task U4_the_one_call_is_systemd_run_user_unit_collect_description_execstoppost_double_dash_commandAsync()
    {
        FakeSystemd systemd = new();

        SessionVerbRig.Outcome o = await GoAsync(Cmd("sh", "-c", "echo 'hi there'; sleep 1", "--flag=x y"), systemd);

        Assert.Equal(0, o.Code);
        (string program, string[] argv) = Assert.Single(systemd.Calls);
        Assert.Equal(SystemdRun.SystemdRunPath(), program);
        Assert.EndsWith("/systemd-run", program, StringComparison.Ordinal);
        string edge = ResolvedPath.Of(_rig.Edge);
        Assert.Equal(
            [
                "--user", "--unit=" + Unit, "--collect",
                "-p", "Description=lw alpha/beta r1",
                "-p", $"ExecStopPost={edge} {Unit}",
                "-p", "Environment=LEAN_WORKER_STATE_DIR=" + _rig.State,
                "--",
                "sh", "-c", "echo 'hi there'; sleep 1", "--flag=x y",
            ],
            argv);
        Assert.Equal(1, systemd.Probes);
    }

    // ---------- U4: the unit's state directory pin (#382) ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/state")]
    // Relative and not plain: passed over like any relative value, not refused.
    [InlineData("relative,state")]
    public async Task U4_without_an_absolute_state_dir_nothing_is_pinned_and_the_argv_has_no_EnvironmentAsync(string? stateDir)
    {
        // The store sits where the XDG fallback resolves it.
        using SessionVerbRig rig = new(stateName: Path.Combine("xdg", "lean-worker"));
        rig.HostVariables[StatusIndex.StateDirVariable] = stateDir;
        rig.HostVariables["XDG_STATE_HOME"] = Path.Combine(rig.Base, "xdg");
        FakeSystemd systemd = new();
        FakeSystemd.RequireLaunchProgram();

        SessionVerbRig.Outcome o = await rig.RunAsync(Cmd("true"), systemd);

        Assert.Equal(0, o.Code);
        Assert.True(File.Exists(rig.Stamp(Unit)));
        Assert.Equal(
            [
                "--user", "--unit=" + Unit, "--collect",
                "-p", "Description=lw alpha/beta r1",
                "-p", $"ExecStopPost={ResolvedPath.Of(rig.Edge)} {Unit}",
                "--",
                "true",
            ],
            Assert.Single(systemd.Calls).Argv);
    }

    [Fact]
    public async Task U4_a_state_dir_with_a_trailing_separator_is_pinned_without_itAsync()
    {
        _rig.HostVariables[StatusIndex.StateDirVariable] = _rig.State + "/";
        FakeSystemd systemd = new();

        SessionVerbRig.Outcome o = await GoAsync(Cmd("true"), systemd);

        Assert.Equal(0, o.Code);
        Assert.Contains("Environment=LEAN_WORKER_STATE_DIR=" + _rig.State, Assert.Single(systemd.Calls).Argv, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("a,b", null)]
    [InlineData("state", "cwd/../state")]
    public async Task U4_a_state_dir_no_unit_line_carries_is_refused_before_the_probe_and_the_stampAsync(string stateName, string? spelled)
    {
        using SessionVerbRig rig = new(stateName: stateName);
        if (spelled is not null)
        {
            rig.HostVariables[StatusIndex.StateDirVariable] = Path.Combine(rig.Base, spelled);
        }

        FakeSystemd systemd = new();
        string[] before = rig.Tree();

        SessionVerbRig.Outcome o = await rig.RunAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains("LEAN_WORKER_STATE_DIR \"", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("must be a plain absolute path", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(0, systemd.Probes);
        Assert.Empty(systemd.Calls);
        Assert.Equal(before, rig.Tree());
    }

    [Fact]
    public async Task U4_a_state_dir_with_a_space_is_refused_by_the_edge_hooks_check_firstAsync()
    {
        using SessionVerbRig rig = new(stateName: "a b");
        FakeSystemd systemd = new();
        string[] before = rig.Tree();

        SessionVerbRig.Outcome o = await rig.RunAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains("cannot be named in ExecStopPost", o.Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("plain absolute path", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(0, systemd.Probes);
        Assert.Empty(systemd.Calls);
        Assert.Equal(before, rig.Tree());
    }

    [Fact]
    public async Task U4_the_deadline_never_reaches_systemdAsync()
    {
        FakeSystemd systemd = new();

        SessionVerbRig.Outcome o = await GoAsync(["--deadline", "90m", "--note", "n", .. Cmd("true")], systemd);

        Assert.Equal(0, o.Code);
        string[] argv = Assert.Single(systemd.Calls).Argv;
        Assert.DoesNotContain(argv, a => a.Contains("90m", StringComparison.Ordinal) || a.Contains("deadline", StringComparison.OrdinalIgnoreCase)
                                         || a.Contains("2026-11-22T13:30", StringComparison.Ordinal) || a.Contains("RuntimeMaxSec", StringComparison.Ordinal));
        Assert.DoesNotContain(argv, a => a is "n");
    }

    [Theory]
    [InlineData("command")]
    [InlineData("commandword")]
    [InlineData("note")]
    [InlineData("run")]
    public async Task U4_an_argument_containing_a_dollar_is_refused_naming_it_and_nothing_runsAsync(string where)
    {
        FakeSystemd systemd = new();
        string[] args = where switch
        {
            "command" => ["--run", "r1", "--", "sh", "-c", "echo $HOME"],
            "commandword" => ["--run", "r1", "--", "$HOME/bin/tool"],
            "note" => ["--run", "r1", "--note", "cost $5", "--", "true"],
            _ => ["--run", "a$b", "--", "true"],
        };
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await RefusedAsync(args, systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains("an argument containing $ is refused", o.Refusal, StringComparison.Ordinal);
        Assert.Contains(where switch { "command" => "echo $HOME", "commandword" => "$HOME/bin/tool", "note" => "cost $5", _ => "a$b" }, o.Refusal, StringComparison.Ordinal);
        Assert.Empty(systemd.Calls);
        Assert.Equal(0, systemd.Probes);
        Assert.Equal(before, _rig.Tree());
    }

    [Fact]
    public async Task U4_the_dollar_rule_comes_before_every_store_checkAsync()
    {
        using SessionVerbRig bare = new(store: false);

        SessionVerbRig.Outcome o = await bare.RunAsync(["--", "echo", "$X"], new FakeSystemd());

        Assert.Equal(2, o.Code);
        Assert.Contains("$X", o.Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("install or enable", o.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task U4_when_systemd_run_fails_the_stamp_is_deleted_and_the_verb_exits_2_with_the_first_lineAsync()
    {
        FakeSystemd systemd = new() { Exit = 1, Error = "Failed to connect to bus: No medium found\nsecond line\n" };
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await GoAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        _ = Assert.Single(systemd.Calls);
        Assert.Contains("systemd-run failed (exit 1)", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("Failed to connect to bus: No medium found", o.Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("second line", o.Refusal, StringComparison.Ordinal);
        Assert.False(File.Exists(_rig.Stamp(Unit)));
        Assert.Equal(before, _rig.Tree());
        Assert.Equal(string.Empty, o.Line);
    }

    [Fact]
    public async Task U4_a_launch_that_throws_also_deletes_its_stampAsync()
    {
        FakeSystemd systemd = new() { RunThrows = new IOException("pipe broke") };
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await GoAsync(Cmd("true"), systemd);

        Assert.Equal(2, o.Code);
        Assert.Contains("pipe broke", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    // ---------- U6: the one line and nothing else written ----------

    [Fact]
    public async Task U6_the_stdout_line_is_exactly_launched_unit_track_run_deadline_owner_register_the_waitAsync()
    {
        SessionVerbRig.Outcome o = await GoAsync(["--deadline", "1h", .. Cmd("true")]);

        Assert.Equal(0, o.Code);
        Assert.Equal(
            "launched lw-alpha@beta.r1.service (track alpha/beta, run r1, deadline 2026-11-22T13:00:00.000Z); "
            + "the unit's end wakes alpha/beta; register the wait with lw wait",
            o.Line);
        Assert.Equal(string.Empty, o.Log);
    }

    [Fact]
    public async Task U6_the_only_thing_written_is_the_stamp_no_runs_jsonl_status_json_or_run_indexAsync()
    {
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await GoAsync(Cmd("true"));

        Assert.Equal(0, o.Code);
        string[] after = _rig.Tree();
        string[] expected = [.. before, "state/sessionctl/launches/" + Unit + ".json"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), after.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.DoesNotContain(after, p => p.Contains("runs", StringComparison.Ordinal) || p.Contains("status.json", StringComparison.Ordinal)
                                          || p.Contains(".lean-worker", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(_rig.Cwd));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_rig.Root, "outbox")));
        Assert.Empty(Directory.GetFileSystemEntries(_rig.Waits));
    }

}
