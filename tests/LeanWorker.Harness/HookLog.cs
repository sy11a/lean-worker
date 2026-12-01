using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// P3-05 measurements: a pinned probe plugin listed after <c>lean-worker-guard</c> that logs, one JSON line each, every
/// <c>tool.hook("execute.before"/"execute.after")</c> and <c>permission.hook("evaluate")</c> call it sees
/// (<c>{hook, t, arg}</c>, the argument as JSON after the plugins before it ran), and whether each registration threw.
/// Measurement only: it changes nothing.
/// </summary>
internal static class HookLog
{
    /// <summary>
    /// The probe's plugin folder name (a valid pinned name).
    /// </summary>
    public const string Name = "lwhooklog";

    /// <summary>
    /// The probe's folder: a package.json whose main is index.js, logging to <paramref name="log"/>.
    /// </summary>
    public static IReadOnlyList<PluginFile> Files(string log)
    {
        string path = JsonValue.Create(log).ToJsonString();
        string module = string.Join('\n', [
            "// P3-05 hook log probe (harness). Measurement only.",
            "import { appendFileSync } from \"node:fs\";",
            "const safe = (v) => { try { return JSON.parse(JSON.stringify(v ?? null)); } catch (e) { return \"unserialisable: \" + String(e); } };",
            "const log = (hook, arg) => { try { appendFileSync(" + path + ", JSON.stringify({ hook, t: Date.now(), arg: safe(arg) }) + \"\\n\"); } catch (e) { } };",
            "const reg = (member, name, fn) => { try { member.hook(name, fn); log(\"registered\", name); } catch (e) { log(\"refused\", name + \": \" + String(e)); } };",
            "export default { id: \"lwhooklog\", setup: async (ctx) => {",
            "  reg(ctx.tool, \"execute.before\", async (call) => log(\"before\", call));",
            "  reg(ctx.tool, \"execute.after\", async (call) => log(\"after\", call));",
            "  reg(ctx.permission, \"evaluate\", async (request) => log(\"evaluate\", request));",
            "  return {};",
            "} };",
            string.Empty,
        ]);
        return
        [
            new("package.json", Encoding.UTF8.GetBytes("{\"name\":\"lwhooklog\",\"type\":\"module\",\"main\":\"index.js\"}\n")),
            new("index.js", Encoding.UTF8.GetBytes(module)),
        ];
    }

    /// <summary>
    /// The log's lines as objects (none when the file is missing; a line that is not JSON is kept as <c>{bad}</c>).
    /// </summary>
    public static List<JsonObject> Read(string log)
    {
        List<JsonObject> lines = [];
        if (!File.Exists(log))
        {
            return lines;
        }

        foreach (string line in File.ReadAllLines(log).Where(l => l.Length > 0))
        {
            try
            {
                lines.Add(JsonNode.Parse(line) as JsonObject ?? new JsonObject { ["bad"] = line });
            }
            catch (JsonException)
            {
                lines.Add(new JsonObject { ["bad"] = line });
            }
        }

        return lines;
    }

    /// <summary>
    /// The logged arguments of <paramref name="hook"/> (<c>before</c>, <c>after</c>, <c>evaluate</c>) in order.
    /// </summary>
    public static JsonObject[] Of(IEnumerable<JsonObject> lines, string hook) =>
        [.. lines.Where(l => l["hook"]?.GetValue<string>() == hook).Select(l => l["arg"] as JsonObject ?? [])];

    /// <summary>
    /// A string member of a logged argument, or null.
    /// </summary>
    public static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
