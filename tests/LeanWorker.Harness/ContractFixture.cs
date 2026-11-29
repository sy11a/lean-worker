using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// The contract of one opencode version (spec H3, L2) as recorded in this run, and its comparison with the committed
/// fixture <c>tests/LeanWorker.Harness/fixtures/&lt;version&gt;/</c>: <c>run-lines.json</c> (the shape of every
/// <c>run --format json</c> line type), <c>events.json</c> (the shape of every <c>session.*</c> and
/// <c>permission.*</c> event type of <c>GET /api/event</c>) and <c>api.json</c> (the shape of the read bodies), each an
/// object of name to <see cref="JsonShape"/>. A file that is missing is written from this run, and the case fails so the
/// new fixture is reviewed before it is committed.
/// </summary>
internal sealed class ContractFixture
{
    private static readonly JsonSerializerOptions _indented = new()
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly JsonObject _lines = [];
    private readonly JsonObject _events = [];
    private readonly JsonObject _api = [];
    private readonly List<string> _raw = [];

    /// <summary>
    /// The folder of the committed fixtures: <c>fixtures</c> beside the harness project, found from the test binary's
    /// folder upwards.
    /// </summary>
    public static string Folder
    {
        get
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "LeanWorker.Harness.csproj")))
                {
                    return Path.Combine(dir.FullName, "fixtures");
                }
            }

            throw new InvalidOperationException("no LeanWorker.Harness.csproj above " + AppContext.BaseDirectory);
        }
    }

    /// <summary>
    /// The event types whose fields the launcher and the plugins read (spec C1, K, L1, L4, P5); the fixture holds every
    /// <c>session.*</c> and <c>permission.*</c> type, these are the ones the README names.
    /// </summary>
    public static IReadOnlyList<string> ReadEventTypes { get; } =
    [
        "session.created",
        "session.execution.started",
        "session.execution.succeeded",
        "session.execution.failed",
        "session.execution.interrupted",
        "session.step.started",
        "session.step.ended",
        "session.usage.updated",
        "session.tool.failed",
        "permission.asked",
        "permission.replied",
        "session.inbox.enqueued",
        "session.inbox.delivered",
    ];

    /// <summary>
    /// Adds one <c>run --format json</c> line under its <c>type</c>; a line without one is recorded as
    /// <c>&lt;no type&gt;</c>, which no fixture has.
    /// </summary>
    public void AddLine(JsonObject line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Add(_lines, line["type"] is JsonValue v && v.TryGetValue(out string? type) ? type : "<no type>", line);
    }

    /// <summary>
    /// Adds one event of <c>GET /api/event</c> when its type is a <c>session.*</c> or <c>permission.*</c> type.
    /// </summary>
    public void AddEvent(JsonObject e)
    {
        string? type = EventStream.TypeOf(e);
        if (type is null || !(type.StartsWith("session.", StringComparison.Ordinal) || type.StartsWith("permission.", StringComparison.Ordinal)))
        {
            _raw.Add("(not recorded) " + (type ?? "<no type>") + "\t" + e.ToJsonString());
            return;
        }

        Add(_events, type, e);
    }

    /// <summary>
    /// Adds one body of a read endpoint, named by its request (<c>GET /api/info</c>).
    /// </summary>
    public void AddApi(string request, JsonNode? body) => Add(_api, request, body);

    /// <summary>
    /// Compares this run with the fixture of <paramref name="version"/>: every difference, one line each (empty when it
    /// matches), and the fixture files this run wrote because they were missing.
    /// </summary>
    public (IReadOnlyList<string> Differences, IReadOnlyList<string> Written) Compare(string version)
    {
        List<string> differences = [];
        List<string> written = [];
        string folder = Path.Combine(Folder, version);

        // The values themselves, for reading a difference: beside the test binary only, never in the fixtures (they
        // hold ids and paths of this machine).
        string raw = Path.Combine(AppContext.BaseDirectory, "contract-actual", version, "raw.tsv");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        File.WriteAllLines(raw, _raw);
        foreach ((string file, string label, JsonObject actual) in new[] { ("run-lines.json", "run line type", _lines), ("events.json", "event type", _events), ("api.json", "body", _api) })
        {
            string path = Path.Combine(folder, file);
            if (!File.Exists(path))
            {
                if (actual.Count > 0)
                {
                    Write(path, actual);
                    written.Add(version + "/" + file);
                }

                continue;
            }

            JsonObject expected = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new InvalidOperationException(path + " is not a JSON object");
            int before = differences.Count;
            foreach ((string name, JsonNode? shape) in actual)
            {
                if (!expected.ContainsKey(name))
                {
                    differences.Add(file + ": unknown " + label + " " + name);
                }
                else
                {
                    JsonShape.Diff(file + ": " + name, expected[name], shape, differences);
                }
            }

            foreach ((string name, _) in expected)
            {
                if (!actual.ContainsKey(name))
                {
                    differences.Add(file + ": " + label + " " + name + " was not seen in this run");
                }
            }

            if (differences.Count > before)
            {
                string seen = Path.Combine(AppContext.BaseDirectory, "contract-actual", version, file);
                Write(seen, actual);
                differences.Add(file + ": the shape of this run is in " + seen);
            }
        }

        return (differences, written);
    }

    private static void Write(string path, JsonObject shapes)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonObject sorted = new(shapes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
        File.WriteAllText(path, sorted.ToJsonString(_indented).ReplaceLineEndings("\n") + "\n");
    }

    private void Add(JsonObject into, string name, JsonNode? value)
    {
        _raw.Add(name + "\t" + (value?.ToJsonString() ?? "null"));
        JsonNode shape = JsonShape.Of(value);
        into[name] = into[name] is JsonNode seen ? JsonShape.Merge(seen, shape) : shape;
    }
}
