using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The opencode 2 server's answers as hostile values (spec T1; plan P3-10: every answer is untrusted input): a session
/// with one field of the wrong type, out of range, too long or deeply nested is read without a crash, that field
/// dropped, the healthy session beside it shown as usual, the plain lines and the --json document bounded and free of
/// escapes; huge lists are bounded (MaxItems); wrong items of the permission and inbox lists are dropped or counted;
/// and hostile events change nothing they should not.
/// </summary>
public sealed partial class StatusHostileValueTests
{
    private const string Healthy = "ses_healthy";

    // One hostile field each on the session ses_hostile (track repo unless the field is the track).
    private static readonly Dictionary<string, Action<JsonObject>> _serverFields = new(StringComparer.Ordinal)
    {
        ["location-string"] = s => s["location"] = "/work",
        ["location-array"] = s => s["location"] = new JsonArray("/work"),
        ["directory-number"] = s => s["location"]!["directory"] = 5,
        ["directory-huge"] = s => s["location"]!["directory"] = "/" + new string('d', 100_000),
        ["directory-escapes"] = s => s["location"]!["directory"] = "/work/\u001b[2J\u001b]0;x\u0007\r\n",
        ["time-string"] = s => s["time"] = "now",
        ["time-array"] = s => s["time"] = new JsonArray(1, 2),
        ["busy-string"] = s => s["time"]!["busy"] = "1",
        ["busy-object"] = s => s["time"]!["busy"] = new JsonObject(),
        ["busy-infinite"] = s => s["time"]!["busy"] = JsonNode.Parse("1e400"),
        ["busy-negative"] = s => s["time"]!["busy"] = -1e300,
        ["idle-huge"] = s => s["time"]!["idle"] = 1e300,
        ["updated-bool"] = s => s["time"]!["updated"] = true,
        ["archived-string"] = s => s["time"]!["archived"] = "yes",
        ["outcome-number"] = s => s["outcome"] = 3,
        ["outcome-huge"] = s => s["outcome"] = new string('f', 100_000),
        ["outcome-unknown"] = s => s["outcome"] = "exploded",
        ["cost-string"] = s => s["cost"] = "free",
        ["cost-negative"] = s => s["cost"] = -5,
        ["cost-huge"] = s => s["cost"] = 1e300,
        ["cost-infinite"] = s => s["cost"] = JsonNode.Parse("-1e400"),
        ["metadata-string"] = s => s["metadata"] = "meta",
        ["metadata-array"] = s => s["metadata"] = new JsonArray(1),
        ["track-number"] = s => s["metadata"]!["track"] = 5,
        ["track-path"] = s => s["metadata"]!["track"] = "../../etc",
        ["track-escapes"] = s => s["metadata"]!["track"] = "re\u001b[31mpo",
        ["role-admin"] = s => s["metadata"]!["role"] = "admin",
        ["role-object"] = s => s["metadata"]!["role"] = new JsonObject { ["x"] = 1 },
        ["run-path"] = s => s["metadata"]!["run"] = "../../x",
        ["run-escapes"] = s => s["metadata"]!["run"] = "run\u001b[2J",
        ["generation-zero"] = s => s["metadata"]!["generation"] = 0,
        ["generation-fraction"] = s => s["metadata"]!["generation"] = 1.5,
        ["generation-huge"] = s => s["metadata"]!["generation"] = 1e20,
        ["generation-string"] = s => s["metadata"]!["generation"] = "1",
        ["rundir-relative"] = s => s["metadata"]!["runDir"] = "runs/x",
        ["rundir-number"] = s => s["metadata"]!["runDir"] = 7,
        ["reload-failed-object"] = s => s["metadata"]!["reloadFailed"] = new JsonObject { ["why"] = "\u001b[2J" },
        ["metadata-nested"] = s => s["metadata"]!["deep"] = Nested(500),
        ["session-nested"] = s => s["deep"] = Nested(500),
        ["metadata-wide"] = s =>
        {
            for (int i = 0; i < 5000; i++)
            {
                s["metadata"]!["k" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = i;
            }
        },
    };

    private static JsonNode Nested(int depth)
    {
        JsonObject root = [];
        JsonObject at = root;
        for (int i = 0; i < depth; i++)
        {
            JsonObject next = [];
            at["n"] = next;
            at = next;
        }

        return root;
    }

    public static TheoryData<string> ServerFields => [.. _serverFields.Keys];

    private static CancellationToken ServerToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// The one table of a run joined to the hostile session and the session rows beside it: the merged listing's
    /// plain lines and --json document.
    /// </summary>
    private static async Task<(List<string> Lines, string Json, ServerSnapshot Snapshot)> TableOfAsync(FakeStatusServer server)
    {
        ServerSnapshot snapshot = await new ServerSource(server, new FakeClock(StatusDocs.Now)).ReadAsync(["ses_hostile", "ses_missing"], ServerToken);
        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(snapshot);
        StatusScope.Listing merged = StatusMerge.Merge(StatusMergeTests.Listing(since: null, StatusMergeTests.Run("run-h", "ses_hostile")), inputs,
            new StatusMerge.Scope(ExtraRows: true, Track: null));
        List<StatusRow> rows = StatusMerge.Fill(merged.Rows, inputs);
        List<string> lines = UnifiedTable.Lines(rows, StatusDocs.Now);
        string json = StatusText.Document(rows, StatusDocs.Now, "test", caller: null).ToJsonString();
        return (lines, json, snapshot);
    }

    private static void AssertBounded(List<string> lines)
    {
        Assert.All(lines, line =>
        {
            Assert.True(line.Length <= 1000, "a line of " + line.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " characters");
            Assert.DoesNotContain(line, c => TerminalText.Unsafe(c));
        });
    }

    [Theory]
    [MemberData(nameof(ServerFields))]
    public async Task A_hostile_session_field_is_dropped_and_the_table_is_drawn_bounded_and_cleanAsync(string field)
    {
        using FakeStatusServer server = new();
        JsonObject hostile = FakeStatusServer.Session("ses_hostile", FakeStatusServer.Meta("repo"));
        _serverFields[field](hostile);
        server.Sessions.AddRange([hostile, FakeStatusServer.Session(Healthy, FakeStatusServer.Meta("repo", run: "20261202-000000-healthy"))]);
        _ = server.Active.Add(Healthy);

        (List<string> lines, string json, ServerSnapshot snapshot) = await TableOfAsync(server);

        Assert.True(snapshot.Answered, field);
        Assert.True(snapshot.Sessions.ContainsKey("ses_hostile"), field);
        AssertBounded(lines);
        Assert.Contains(lines, l => l.Contains("20261202-000000-healthy", StringComparison.Ordinal) && l.Contains("running", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("run-h", StringComparison.Ordinal));
        Assert.True(json.Length < 2_000_000, field);
        ServerSession read = snapshot.Sessions["ses_hostile"];
        Assert.True(read.Directory is null or { Length: <= ServerSession.MaxPath }, field);
        Assert.True(read.Cost is null or (>= 0m and <= 1_000_000m), field);
        Assert.True(read.Generation is null or >= 1, field);
        Assert.True(read.Track is null || OwnerKeys.ValidTrack(read.Track), field);
        Assert.True(read.Run is null || OwnerKeys.RunId(read.Run) == read.Run, field);
    }

    public static TheoryData<string> HostileIds => ["id-number", "id-object", "id-null", "id-empty", "id-long", "id-prefix", "item-string", "item-array"];

    [Theory]
    [MemberData(nameof(HostileIds))]
    public async Task A_listed_item_without_a_usable_id_is_counted_never_shownAsync(string how)
    {
        using FakeStatusServer server = new();
        JsonNode item = how switch
        {
            "item-string" => JsonValue.Create("ses_x"),
            "item-array" => new JsonArray("ses_x"),
            _ => FakeStatusServer.Session("ses_x"),
        };
        if (item is JsonObject o)
        {
            o["id"] = how switch
            {
                "id-number" => 5,
                "id-object" => new JsonObject { ["id"] = "ses_x" },
                "id-null" => null,
                "id-empty" => string.Empty,
                "id-long" => "ses" + new string('x', ServerSession.MaxId),
                _ => "x_ses",
            };
        }

        server.Answer("/api/session?", new JsonObject { ["data"] = new JsonArray(item, FakeStatusServer.Session(Healthy)) });
        _ = server.Active.Add(Healthy);

        (List<string> lines, _, ServerSnapshot snapshot) = await TableOfAsync(server);

        Assert.Equal([Healthy], snapshot.Sessions.Keys, StringComparer.Ordinal);
        Assert.Contains("1 listed sessions not usable", snapshot.Note, StringComparison.Ordinal);
        AssertBounded(lines);
    }

    [Fact]
    public async Task Huge_lists_are_bounded_and_wrong_items_droppedAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.AddRange([FakeStatusServer.Session("ses_a"), FakeStatusServer.Session(Healthy)]);
        JsonObject active = [];
        for (int i = 0; i < 20_000; i++)
        {
            active["ses_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = i;
        }

        active["not-a-session"] = 1;
        active["ses" + new string('x', 200)] = 1;
        server.Answer("/api/session/active", new JsonObject { ["data"] = active });
        server.Answer("/api/session/ses_a/inbox", new JsonObject { ["data"] = new JsonArray([.. Enumerable.Range(0, 20_000).Select(i => (JsonNode?)i)]) });
        server.Answer("/api/session/" + Healthy + "/inbox", new JsonObject { ["data"] = new JsonObject() });
        server.Answer("/api/permission/request", new JsonObject
        {
            ["data"] = new JsonArray(
                new JsonObject { ["id"] = 5, ["sessionID"] = Healthy },
                new JsonObject { ["id"] = "per_1", ["sessionID"] = new JsonArray() },
                new JsonObject { ["id"] = "per_" + new string('p', 200), ["sessionID"] = Healthy },
                "per_2",
                null),
        });

        (List<string> lines, _, ServerSnapshot snapshot) = await TableOfAsync(server);

        Assert.True(snapshot.Answered);
        Assert.Equal(ServerSource.MaxItems, snapshot.Active.Count);
        Assert.DoesNotContain("not-a-session", snapshot.Active);
        Assert.Empty(snapshot.Permissions);
        Assert.Equal(0, snapshot.InboxOf(Healthy));
        Assert.Contains("1 server reads failed", snapshot.Note, StringComparison.Ordinal);
        AssertBounded(lines);
    }

    [Fact]
    public async Task An_inbox_longer_than_the_bound_counts_as_the_boundAsync()
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_a"));
        server.Inbox["ses_a"] = ServerSource.MaxItems + 5;

        (_, _, ServerSnapshot snapshot) = await TableOfAsync(server);

        Assert.Equal(ServerSource.MaxItems, snapshot.InboxOf("ses_a"));
    }

    public static TheoryData<string> HostileEvents => [.. _hostileEvents];

    private static readonly string[] _hostileEvents =
    [
        "{}",
        "{\"type\":5,\"data\":{\"sessionID\":\"ses_e\"}}",
        "{\"type\":\"session.execution.started\"}",
        "{\"type\":\"session.execution.started\",\"data\":\"x\"}",
        "{\"type\":\"session.execution.started\",\"data\":{\"sessionID\":5}}",
        "{\"type\":\"session.execution.started\",\"data\":{\"sessionID\":\"\"}}",
        "{\"type\":\"permission.asked\",\"data\":{\"sessionID\":\"ses_e\",\"id\":{\"x\":1}}}",
        "{\"type\":\"permission.replied\",\"data\":{\"sessionID\":\"ses_e\",\"requestID\":[1]}}",
        "{\"type\":\"session.usage.updated\",\"data\":{\"sessionID\":\"ses_e\",\"cost\":\"lots\"}}",
        "{\"type\":\"session.usage.updated\",\"data\":{\"sessionID\":\"ses_e\",\"cost\":-1}}",
        "{\"type\":\"session.usage.updated\",\"data\":{\"sessionID\":\"ses_e\",\"cost\":1e300}}",
        "{\"type\":\"session.unknown.kind\",\"data\":{\"sessionID\":\"ses_e\"}}",
    ];

    [Theory]
    [MemberData(nameof(HostileEvents))]
    public void A_hostile_event_changes_nothing(string json)
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));

        bool refresh = overlay.Apply(JsonNode.Parse(json)!.AsObject());

        Assert.False(refresh);
        Assert.Equal(0, overlay.Version);
        Assert.All(overlay.View().Values, ev =>
        {
            Assert.Null(ev.Active);
            Assert.Null(ev.Cost);
            Assert.Empty(ev.Asked);
            Assert.Empty(ev.Replied);
        });
    }

    [Fact]
    public void A_tool_name_with_escapes_or_of_any_length_is_cleaned_and_cut()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));

        _ = overlay.Apply(JsonNode.Parse("{\"type\":\"session.tool.input.started\",\"data\":{\"sessionID\":\"ses_e\",\"name\":\"\\u001b[2J" + new string('b', 900) + "\"}}")!.AsObject());
        string? step = overlay.View()["ses_e"].Step;
        _ = overlay.Apply(JsonNode.Parse("{\"type\":\"session.tool.input.started\",\"data\":{\"sessionID\":\"ses_f\",\"name\":\"" + new string('b', 2000) + "\"}}")!.AsObject());

        Assert.NotNull(step);
        Assert.True(step.Length <= EventOverlay.MaxStep);
        Assert.DoesNotContain(step, c => TerminalText.Unsafe(c));
        Assert.Equal("tool", overlay.View()["ses_f"].Step);
    }
}
