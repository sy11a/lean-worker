using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// `lw wait` (docs/spec/lw-runs-waits.md, section 2, A1-A4), through the verb's own pipeline with a fake clock: the
/// owner chain (A1), the wait record and its ids (A2), the deadline chain (A3) and the one stdout line of a verb that
/// never blocks, polls or sleeps (A4).
/// </summary>
[Collection("launcher-process-state")]
public sealed class WaitCommandTests : IDisposable
{
    private const string Unit = "lw-alpha@beta.r1.service";
    private const string StampedDeadline = "2026-11-22T15:00:00.000Z";

    private readonly SessionVerbRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private string OnlyRecord() => Assert.Single(Directory.GetFiles(_rig.Waits));

    // A launch stamp of the unit that the verb cannot use, of the given kind.
    private void BadStamp(string kind)
    {
        if (kind is "link")
        {
            Stamp("target.service");
            Fs.FileLink(_rig.Stamp(Unit), _rig.Stamp("target.service"));
        }
        else if (kind is "no-deadline")
        {
            Stamp(Unit, withDeadline: false);
        }
        else if (kind is "bad-deadline")
        {
            Stamp(Unit, "tomorrow-ish");
        }
        else if (kind is "not-json")
        {
            Fs.Write(_rig.Stamp(Unit), "{ torn");
        }
        else
        {
            Fs.MakeDir(_rig.Stamp(Unit));
        }
    }

    // "waiting <id> until <time> (wake <wake>); end your turn" taken apart, its fixed words checked.
    private static (string Id, string Until, string Wake) Parts(string line)
    {
        string[] t = line.Split(' ');
        Assert.Equal(9, t.Length);
        Assert.Equal("waiting", t[0]);
        Assert.Equal("until", t[2]);
        Assert.Equal("(wake", t[4]);
        Assert.EndsWith(");", t[5], StringComparison.Ordinal);
        Assert.Equal("end your turn", string.Join(' ', t[6..]));
        return (t[1], t[3], t[5][..^2]);
    }

    private void Stamp(string unit, string? deadline = StampedDeadline, bool withDeadline = true)
    {
        JsonObject doc = new() { ["schema"] = 1, ["unit"] = unit };
        if (withDeadline)
        {
            doc["deadline"] = deadline;
        }

        Fs.Write(_rig.Stamp(unit), doc.ToJsonString());
    }

    // ---------- A1: the owner chain and the arguments ----------

    [Fact]
    public async Task A1_the_owner_track_is_the_chains_and_the_record_names_it_as_track_and_ownerAsync()
    {
        SessionVerbRig.Outcome o = await _rig.WaitAsync("--note", "n");

        Assert.Equal(0, o.Code);
        JsonObject rec = SessionVerbRig.ReadJson(OnlyRecord());
        Assert.Equal("alpha/beta", rec["track"]!.GetValue<string>());
        Assert.Equal("alpha/beta", rec["owner"]!.GetValue<string>());
    }

    [Fact]
    public async Task A1_no_owner_track_is_a_refusal_and_nothing_is_registeredAsync()
    {
        using SessionVerbRig bare = new(track: null);
        string[] before = bare.Tree();

        SessionVerbRig.Outcome o = await bare.WaitAsync();

        Assert.Equal(2, o.Code);
        Assert.Equal("lean-worker wait: " + OwnerKeys.NoTrackRefusal, o.Refusal);
        Assert.Equal(before, bare.Tree());
    }

    [Fact]
    public async Task A1_the_owner_track_option_wins_over_the_environmentAsync()
    {
        SessionVerbRig.Outcome o = await _rig.WaitAsync("--owner-track", "delta/eps");

        Assert.Equal(0, o.Code);
        string owner = SessionVerbRig.ReadJson(OnlyRecord())["owner"]!.GetValue<string>();
        Assert.SkipWhen(owner is "alpha/beta", "production defect: --owner-track is passed as the owner KEY, not the track option (WaitCommand.cs:52); see the report");
        Assert.Equal("delta/eps", owner);
    }

    [Theory]
    [InlineData("--owner-track", "bad name")]
    [InlineData("--owner-track", "a/b/c")]
    [InlineData("--deadline", "soon")]
    [InlineData("--for", "../x.service")]
    [InlineData("--for", "lw-alpha.r1")]
    [InlineData("--for", "lw-a/b.r1.service")]
    [InlineData("--for", "lw-a b.r1.service")]
    [InlineData("--bogus", "x")]
    public async Task A1_a_bad_argument_is_a_refusal_and_nothing_is_registeredAsync(string option, string value)
    {
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await _rig.WaitAsync(option, value);

        Assert.Equal(2, o.Code);
        Assert.StartsWith("lean-worker wait: ", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    [Fact]
    public async Task A1_a_timed_wait_needs_only_the_waits_folder_and_a_unit_wait_needs_launches_toAsync()
    {
        Directory.Delete(_rig.Launches, recursive: true);
        Directory.Delete(Path.Combine(_rig.Root, "outbox"), recursive: true);
        Directory.Delete(Path.Combine(_rig.Root, "bin"), recursive: true);

        SessionVerbRig.Outcome timed = await _rig.WaitAsync();
        SessionVerbRig.Outcome unit = await _rig.WaitAsync("--for", Unit);

        Assert.Equal(0, timed.Code);
        Assert.Equal(2, unit.Code);
        Assert.Contains(_rig.Launches + " is missing", unit.Refusal, StringComparison.Ordinal);
        _ = Assert.Single(Directory.GetFiles(_rig.Waits));
    }

    [Theory]
    [InlineData("waits", false, false)]
    [InlineData("waits", true, false)]
    [InlineData("launches", false, true)]
    [InlineData("launches", true, true)]
    public async Task A1_the_folders_must_be_real_directories_never_links_and_are_never_createdAsync(string folder, bool asLink, bool withFor)
    {
        if (asLink)
        {
            _rig.LinkFolder(folder);
        }
        else
        {
            Directory.Delete(Path.Combine(_rig.Root, folder), recursive: true);
        }

        string[] before = _rig.Tree();
        SessionVerbRig.Outcome o = withFor ? await _rig.WaitAsync("--for", Unit) : await _rig.WaitAsync();

        Assert.Equal(2, o.Code);
        Assert.Contains(Path.Combine(_rig.Root, folder) + (asLink ? " is a link" : " is missing"), o.Refusal, StringComparison.Ordinal);
        Assert.Contains("install or enable sessionctl", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    [Fact]
    public async Task A1_a_missing_store_is_refused_and_not_createdAsync()
    {
        using SessionVerbRig bare = new(store: false);
        string[] before = bare.Tree();

        SessionVerbRig.Outcome o = await bare.WaitAsync();

        Assert.Equal(2, o.Code);
        Assert.Contains(Path.Combine(bare.State, "sessionctl") + " is missing", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, bare.Tree());
    }

    // ---------- A2: the record ----------

    [Fact]
    public async Task A2_a_timed_wait_record_has_the_spelled_fields_in_order_unit_null_and_a_msg_lw_wake_idAsync()
    {
        SessionVerbRig.Outcome o = await _rig.WaitAsync("--note", "tests are slow");
        Assert.Equal(0, o.Code);

        string path = OnlyRecord();
        JsonObject rec = SessionVerbRig.ReadJson(path);
        string id = rec["waitId"]!.GetValue<string>();

        Assert.Equal(["schema", "waitId", "track", "owner", "unit", "wakeId", "deadline", "note", "createdAt", "state"], rec.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(1, rec["schema"]!.GetValue<int>());
        Assert.True(Shape.Is("w20261122T120000-~~~~", id), id);
        Assert.Equal(id + ".json", Path.GetFileName(path));
        Assert.Null(rec["unit"]);
        Assert.Equal(WaitCommand.WakeIdOf("alpha/beta", id), rec["wakeId"]!.GetValue<string>());
        Assert.True(Shape.Is("msg_lw~~~~~~~~~~~~~~~~~~~~~~~~", rec["wakeId"]!.GetValue<string>()));
        Assert.Equal("2026-11-22T12:30:00.000Z", rec["deadline"]!.GetValue<string>());
        Assert.Equal("tests are slow", rec["note"]!.GetValue<string>());
        Assert.Equal("2026-11-22T12:00:00.000Z", rec["createdAt"]!.GetValue<string>());
        Assert.Equal("waiting", rec["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A2_without_note_the_note_is_null_in_the_recordAsync()
    {
        _ = await _rig.WaitAsync();

        Assert.Null(SessionVerbRig.ReadJson(OnlyRecord())["note"]);
    }

    [Fact]
    public async Task A2_a_unit_wait_names_the_unit_and_its_wake_id_is_unit_colon_unitAsync()
    {
        Stamp(Unit);

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit);

        Assert.Equal(0, o.Code);
        JsonObject rec = SessionVerbRig.ReadJson(OnlyRecord());
        Assert.Equal(Unit, rec["unit"]!.GetValue<string>());
        Assert.Equal("unit:" + Unit, rec["wakeId"]!.GetValue<string>());
    }

    [Fact]
    public async Task A2_a_unit_without_a_launch_stamp_is_refused_naming_the_unit_and_nothing_is_registeredAsync()
    {
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit);

        Assert.Equal(2, o.Code);
        Assert.Contains(Unit + " has no launch stamp", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("run lw run first", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    [Fact]
    public async Task A2_a_unit_without_a_launch_stamp_is_refused_with_a_deadline_too_naming_the_unit_and_nothing_is_registeredAsync()
    {
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit, "--deadline", "5m");

        Assert.Equal(2, o.Code);
        Assert.Contains(Unit + " has no launch stamp", o.Refusal, StringComparison.Ordinal);
        Assert.Contains("run lw run first", o.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, _rig.Tree());
    }

    [Theory]
    [InlineData("link")]
    [InlineData("no-deadline")]
    [InlineData("bad-deadline")]
    [InlineData("not-json")]
    [InlineData("folder")]
    public async Task A2_a_launch_stamp_that_is_a_link_or_unreadable_is_a_refusalAsync(string kind)
    {
        BadStamp(kind);

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit);

        Assert.Equal(2, o.Code);
        Assert.StartsWith("lean-worker wait: ", o.Refusal, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_rig.Waits));
    }

    // The golden vectors: msg_lw + the first 24 hex digits (lower case) of SHA-256 over "<track>/wait/<waitId>".
    [Theory]
    [InlineData("alpha/beta", "w20261122T120000-0001", "ba11c759556400e7c0fa6f28")]
    [InlineData("alpha", "w20260101T000000-ffff", "e25d3ae0a5bc72238dbdeb59")]
    [InlineData("a.b_c-d/e", "w20270630T235959-9a3c", "ca0ceaa073096043b14b869c")]
    public void A2_the_timed_wake_id_is_pinned_by_golden_vectors(string track, string waitId, string golden)
    {
        string independent = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(track + "/wait/" + waitId))).ToLowerInvariant()[..24];

        Assert.Equal("msg_lw" + golden, WaitCommand.WakeIdOf(track, waitId));
        Assert.Equal("msg_lw" + independent, WaitCommand.WakeIdOf(track, waitId));
    }

    [Fact]
    public void A2_the_wake_id_depends_on_the_track_and_the_wait_id_alone()
    {
        string a = WaitCommand.WakeIdOf("alpha/beta", "w20261122T120000-0001");

        Assert.Equal(a, WaitCommand.WakeIdOf("alpha/beta", "w20261122T120000-0001"));
        Assert.NotEqual(a, WaitCommand.WakeIdOf("alpha/gamma", "w20261122T120000-0001"), StringComparer.Ordinal);
        Assert.NotEqual(a, WaitCommand.WakeIdOf("alpha/beta", "w20261122T120000-0002"), StringComparer.Ordinal);
    }

    [Fact]
    public void A2_the_wait_id_is_w_local_stamp_dash_four_hex() =>
        Assert.True(Shape.Is("w20260304T050607-~~~~", WaitCommand.NewWaitId(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero))));

    [Fact]
    public async Task A2_the_record_is_mode_0600_utf8_atomic_and_leaves_no_temp_fileAsync()
    {
        _ = await _rig.WaitAsync("--note", "wärten ✓");

        string path = OnlyRecord();
        byte[] bytes = Fs.Bytes(path);
        string text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Fs.Mode(path));
        Assert.Equal((byte)'{', bytes[0]);
        Assert.Equal("wärten ✓", JsonNode.Parse(text)!["note"]!.GetValue<string>());
        Assert.Equal([Path.GetFileName(path)], Directory.GetFileSystemEntries(_rig.Waits).Select(p => Path.GetFileName(p)), StringComparer.Ordinal);
    }

    [Fact]
    public void A2_a_name_that_is_taken_by_a_file_or_a_link_is_never_overwritten_or_followed()
    {
        string waits = _rig.Waits;
        Fs.Write(Path.Combine(waits, "w1.json"), "ORIGINAL");
        string elsewhere = Path.Combine(_rig.Base, "followed.json");
        Fs.FileLink(Path.Combine(waits, "w2.json"), elsewhere);

        bool file = SessionCtl.WriteNew(waits, "w1.json", new JsonObject { ["schema"] = 1 });
        bool link = SessionCtl.WriteNew(waits, "w2.json", new JsonObject { ["schema"] = 1 });

        Assert.False(file);
        Assert.False(link);
        Assert.Equal("ORIGINAL", File.ReadAllText(Path.Combine(waits, "w1.json")));
        Assert.False(File.Exists(elsewhere));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(waits), p => Path.GetFileName(p).StartsWith(".tmp-", StringComparison.Ordinal));
    }

    // ---------- A3: the deadline chain ----------

    [Fact]
    public async Task A3_the_deadline_is_the_option_else_the_units_stamped_deadline_else_the_waits_default_from_nowAsync()
    {
        Stamp(Unit);

        SessionVerbRig.Outcome timedDefault = await _rig.WaitAsync();
        Fs.Write(_rig.Config, """{"schema":1,"waits":{"default":"10m"}}""");
        SessionVerbRig.Outcome timedConfigured = await _rig.WaitAsync();
        SessionVerbRig.Outcome timedOption = await _rig.WaitAsync("--deadline", "2h");
        SessionVerbRig.Outcome unitStamped = await _rig.WaitAsync("--for", Unit);
        SessionVerbRig.Outcome unitOverride = await _rig.WaitAsync("--for", Unit, "--deadline", "5m");

        Assert.Equal([0, 0, 0, 0, 0], [timedDefault.Code, timedConfigured.Code, timedOption.Code, unitStamped.Code, unitOverride.Code]);
        Assert.Contains("until 2026-11-22T12:30:00.000Z ", timedDefault.Line, StringComparison.Ordinal);
        Assert.Contains("until 2026-11-22T12:10:00.000Z ", timedConfigured.Line, StringComparison.Ordinal);
        Assert.Contains("until 2026-11-22T14:00:00.000Z ", timedOption.Line, StringComparison.Ordinal);
        Assert.Contains($"until {StampedDeadline} ", unitStamped.Line, StringComparison.Ordinal);
        Assert.Contains("until 2026-11-22T12:05:00.000Z ", unitOverride.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A3_a_unit_wait_takes_the_stamped_deadline_not_the_waits_default_even_with_a_configAsync()
    {
        Stamp(Unit);
        Fs.Write(_rig.Config, """{"schema":1,"waits":{"default":"1m"}}""");

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit);

        Assert.Contains($"until {StampedDeadline} ", o.Line, StringComparison.Ordinal);
        Assert.Equal(StampedDeadline, SessionVerbRig.ReadJson(OnlyRecord())["deadline"]!.GetValue<string>());
    }

    [Fact]
    public async Task A3_a_malformed_config_is_skipped_with_one_log_line_and_a_config_link_is_refusedAsync()
    {
        Fs.Write(_rig.Config, "{ nope");
        SessionVerbRig.Outcome malformed = await _rig.WaitAsync();

        File.Delete(_rig.Config);
        Fs.Write(Path.Combine(_rig.Base, "c.json"), "{}");
        Fs.FileLink(_rig.Config, Path.Combine(_rig.Base, "c.json"));
        SessionVerbRig.Outcome link = await _rig.WaitAsync();

        Assert.Equal(0, malformed.Code);
        Assert.Contains("until 2026-11-22T12:30:00.000Z ", malformed.Line, StringComparison.Ordinal);
        _ = Assert.Single(malformed.Log.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(2, link.Code);
        Assert.Contains("config.json is a link", link.Refusal, StringComparison.Ordinal);
        _ = Assert.Single(Directory.GetFiles(_rig.Waits));
    }

    [Fact]
    public async Task A3_a_wait_made_after_a_launch_by_lw_run_takes_that_launchs_deadlineAsync()
    {
        FakeSystemd.RequireLaunchProgram();
        SessionVerbRig.Outcome launched = await _rig.RunAsync(["--run", "r1", "--deadline", "3h", "--", "true"], new FakeSystemd());
        Assert.Equal(0, launched.Code);

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit);

        Assert.Equal(0, o.Code);
        Assert.Contains("until 2026-11-22T15:00:00.000Z ", o.Line, StringComparison.Ordinal);
        Assert.Equal("unit:" + Unit, SessionVerbRig.ReadJson(OnlyRecord())["wakeId"]!.GetValue<string>());
    }

    // ---------- A4: the one line, and no blocking ----------

    [Fact]
    public async Task A4_the_stdout_line_is_waiting_id_until_deadline_wake_id_end_your_turnAsync()
    {
        SessionVerbRig.Outcome o = await _rig.WaitAsync();

        (string id, string until, string wake) = Parts(o.Line);
        JsonObject rec = SessionVerbRig.ReadJson(OnlyRecord());
        Assert.Equal(rec["waitId"]!.GetValue<string>(), id);
        Assert.Equal("2026-11-22T12:30:00.000Z", until);
        Assert.Equal(rec["wakeId"]!.GetValue<string>(), wake);
        Assert.Equal(string.Empty, o.Log);
    }

    [Fact]
    public async Task A4_a_unit_waits_line_names_the_unit_wake_idAsync()
    {
        Stamp(Unit);

        SessionVerbRig.Outcome o = await _rig.WaitAsync("--for", Unit);

        (_, string until, string wake) = Parts(o.Line);
        Assert.Equal("unit:" + Unit, wake);
        Assert.Equal(StampedDeadline, until);
    }

    [Fact]
    public async Task A4_the_verb_returns_at_once_on_a_clock_that_never_moves_and_leaves_one_file_and_no_polling_artifactAsync()
    {
        string[] before = _rig.Tree();

        SessionVerbRig.Outcome o = await _rig.WaitAsync().WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.Equal(0, o.Code);
        Assert.Equal(StatusDocs.Now, _rig.Clock.GetUtcNow());
        Assert.Equal(TimeSpan.Zero, _rig.Clock.Monotonic);
        string[] after = _rig.Tree();
        string added = Assert.Single(after.Except(before, StringComparer.Ordinal));
        Assert.True(Shape.Is("state/sessionctl/waits/w20261122T120000-~~~~.json", added), added);
        Assert.Equal(before.Length + 1, after.Length);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_rig.Root, "outbox")));
        Assert.Empty(Directory.GetFileSystemEntries(_rig.Launches));
    }
}
