// Spec V3, the provider key (P3-04, plan G1: provider blocks live in the v2 home's global config): opencode.json may
// hold "provider" for providers bundled in the binary, checked strictly. Each entry (an id of [A-Za-z0-9._-], at most
// 64) may hold only name, options and models; "npm" refuses (no SDK installed at run time). options may hold only
// baseURL (https://, or http:// to a loopback host; no user info), apiKey (exactly "{env:NAME}", NAME of [A-Z0-9_]:
// no literal key on disk) and headers (plain strings). models.<m> may hold only name, limit ({context, input, output}
// as non-negative integers), headers (plain strings; the zai affinity headers v1 sets) and options (an object without
// baseURL, apiKey, headers or npm). A plain string is one without "{env:" and "{file:" (opencode substitutes both in
// any config string, so a header could carry a file's content or a variable to the provider). Anything else refuses.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal static partial class ProviderPins
{
    private static readonly string[] _entryKeys = ["name", "options", "models"];
    private static readonly string[] _optionKeys = ["baseURL", "apiKey", "headers"];
    private static readonly string[] _modelKeys = ["name", "limit", "headers", "options"];
    private static readonly string[] _limitKeys = ["context", "input", "output"];
    private static readonly string[] _modelOptionRefused = ["baseURL", "apiKey", "headers", "npm"];

    // \z, not $: $ also matches before a final newline.
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProviderId();

    [GeneratedRegex(@"^\{env:[A-Z0-9_]+\}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EnvKey();

    /// <summary>
    /// The V3 check of <paramref name="node"/>, the global config's <c>provider</c> value in <paramref name="file"/>;
    /// each failure a <see cref="LaunchException"/> (exit 2) naming the path.
    /// </summary>
    public static void Check(JsonNode? node, string file)
    {
        JsonObject providers = Obj(node, "provider", file);
        foreach ((string id, JsonNode? value) in providers)
        {
            string at = "provider." + id;
            if (!ProviderId().IsMatch(id))
            {
                throw Refuse(file, at, "the provider id is not [A-Za-z0-9._-]{1,64}");
            }

            JsonObject entry = Obj(value, at, file);
            if (entry.ContainsKey("npm"))
            {
                throw Refuse(file, at + ".npm", "only providers bundled in the binary are allowed (no SDK is installed at run time)");
            }

            Keys(entry, _entryKeys, at, file);
            if (entry.ContainsKey("name"))
            {
                _ = Plain(entry["name"], at + ".name", file);
            }

            if (entry.ContainsKey("options"))
            {
                Options(Obj(entry["options"], at + ".options", file), at + ".options", file);
            }

            if (entry.ContainsKey("models"))
            {
                foreach ((string model, JsonNode? m) in Obj(entry["models"], at + ".models", file))
                {
                    Model(m, $"{at}.models.{model}", file);
                }
            }
        }
    }

    private static void Options(JsonObject options, string at, string file)
    {
        Keys(options, _optionKeys, at, file);
        if (options.ContainsKey("baseURL"))
        {
            string url = Plain(options["baseURL"], at + ".baseURL", file);
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.UserInfo.Length > 0
                || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                throw Refuse(file, at + ".baseURL", "must be an https:// URL, or http:// to a loopback host, without user info");
            }
        }

        if (options.ContainsKey("apiKey")
            && !(options["apiKey"] is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? key) && EnvKey().IsMatch(key)))
        {
            throw Refuse(file, at + ".apiKey", "must be exactly {env:NAME} with NAME of [A-Z0-9_] (no literal key on disk)");
        }

        if (!options.ContainsKey("headers"))
        {
            return;
        }

        Headers(options["headers"], at + ".headers", file);
    }

    private static void Model(JsonNode? node, string at, string file)
    {
        JsonObject model = Obj(node, at, file);
        Keys(model, _modelKeys, at, file);
        if (model.ContainsKey("name"))
        {
            _ = Plain(model["name"], at + ".name", file);
        }

        if (model.ContainsKey("limit"))
        {
            JsonObject limit = Obj(model["limit"], at + ".limit", file);
            Keys(limit, _limitKeys, at + ".limit", file);
            foreach ((string k, JsonNode? n) in limit)
            {
                if (!(n is JsonValue v && v.GetValueKind() is JsonValueKind.Number && v.TryGetValue(out long l) && l >= 0))
                {
                    throw Refuse(file, $"{at}.limit.{k}", "must be a non-negative integer");
                }
            }
        }

        if (model.ContainsKey("headers"))
        {
            Headers(model["headers"], at + ".headers", file);
        }

        if (model.ContainsKey("options"))
        {
            JsonObject options = Obj(model["options"], at + ".options", file);
            if (options.Select(p => p.Key).FirstOrDefault(k => _modelOptionRefused.Contains(k, StringComparer.Ordinal)) is { } refused)
            {
                throw Refuse(file, $"{at}.options.{refused}", "is not allowed in a model's options");
            }

            NoSubstitution(options, at + ".options", file);
        }
    }

    private static void Headers(JsonNode? node, string at, string file)
    {
        foreach ((string name, JsonNode? value) in Obj(node, at, file))
        {
            _ = Plain(value, $"{at}.{name}", file);
        }
    }

    private static void NoSubstitution(JsonNode? node, string at, string file)
    {
        switch (node)
        {
            case JsonObject o:
                {
                    foreach ((string k, JsonNode? v) in o)
                    {
                        NoSubstitution(v, $"{at}.{k}", file);
                    }

                    break;
                }

            case JsonArray a:
                {
                    foreach (JsonNode? v in a)
                    {
                        NoSubstitution(v, at + "[]", file);
                    }

                    break;
                }

            case JsonValue v when v.GetValueKind() is JsonValueKind.String:
                {
                    _ = Plain(v, at, file);
                    break;
                }
        }
    }

    private static string Plain(JsonNode? node, string at, string file)
    {
        if (node is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? s))
        {
            throw Refuse(file, at, $"must be a string, got {ContextLine.Kind(node)}");
        }

        return s.Contains("{env:", StringComparison.Ordinal) || s.Contains("{file:", StringComparison.Ordinal)
            ? throw Refuse(file, at, "must be a plain string ({env:...} and {file:...} are substituted by opencode)")
            : s;
    }

    private static JsonObject Obj(JsonNode? node, string at, string file) =>
        node as JsonObject ?? throw Refuse(file, at, $"must be an object, got {ContextLine.Kind(node)}");

    private static void Keys(JsonObject o, string[] allowed, string at, string file)
    {
        if (o.Select(p => p.Key).FirstOrDefault(k => !allowed.Contains(k, StringComparer.Ordinal)) is not { } other)
        {
            return;
        }

        throw Refuse(file, $"{at}.{other}", $"is not allowed (only {string.Join(", ", allowed)})");
    }

    private static LaunchException Refuse(string file, string at, string why) =>
        new($"{file}: {ContextLine.Escape(at)} {why} (V3: provider blocks hold only bundled providers' name, options and models); fix or remove it");
}
