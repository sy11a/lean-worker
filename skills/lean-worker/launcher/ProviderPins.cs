// Spec V3, the provider key (P3-04, plan G1: provider blocks live in the v2 home's global config): opencode.json may
// hold "provider" for providers bundled in the binary, checked strictly. Each entry (an id of [A-Za-z0-9._-], at most
// 64) may hold only name, options and models; "npm" refuses (no SDK installed at run time). options may hold only
// baseURL (https://, or http:// to a loopback host; no user info), apiKey (exactly "{env:NAME}": no literal key on
// disk) and headers (plain strings). models.<m> may hold only name, limit ({context, input, output} as non-negative
// integers), headers (plain strings; the zai affinity headers v1 sets) and options (an object without baseURL, apiKey,
// headers or npm). Anything else refuses.
//
// Substitution (CheckText): opencode substitutes "{env:...}" and "{file:...}" in the config's raw text, keys included,
// so a header name, a model id or an option could carry a variable or a file's content to any https:// host. Neither
// may appear anywhere in the file (its raw text, and every key and string of the parsed document, so an escaped form
// is caught too; either case), except as the whole value of a provider's options.apiKey, and that value may only be
// {env:<ID>_API_KEY}, <ID> being that provider's own id upper-cased with '-' turned into '_' (provider.zai-coding-plan:
// {env:ZAI_CODING_PLAN_API_KEY}), so one provider's key cannot be sent to another provider's baseURL; never a password
// variable of the server (Opencode2Runtime.PasswordVariables, UnitText.PasswordVariables) nor any OPENCODE_* name.
//
// baseURL pin (#231, ProviderOrigins): a baseURL names a host pinned for that provider id, so the key can reach only
// the pinned hosts: http:// to a loopback host for every provider (a local proxy or a test stub; the key never leaves
// the machine), and every remote origin must be https:// and on the provider's list in provider-origins.json — the
// shipped one next to the launcher holds each known provider's own API origin, the operator's file in the lean-worker
// config directory replaces a provider's list. A missing, unreadable or malformed surface refuses every baseURL (fail
// closed), as does a baseURL outside the list: exit 2, naming the provider and the origin. A provider with no entry
// may reach no remote host at all.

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

    [GeneratedRegex(@"^\{env:(?<name>[A-Z][A-Z0-9_]*_API_KEY)\}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EnvKey();

    // An apiKey value as it stands in the raw text: the whole JSON string "{env:NAME}".
    [GeneratedRegex(@"\G""\{env:(?<name>[A-Z][A-Z0-9_]*_API_KEY)\}""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RawEnvKey();

    private static readonly string[] _markers = ["{env:", "{file:"];

    private const string ApiKeyRule = "{env:<ID>_API_KEY}, <ID> the provider's own id upper-cased with - turned into _, not a server password variable nor OPENCODE_*";

    /// <summary>
    /// The one variable the apiKey of provider <paramref name="providerId"/> may name: <c>&lt;ID&gt;_API_KEY</c>, the id
    /// upper-cased (invariant) with <c>-</c> turned into <c>_</c>.
    /// </summary>
    internal static string KeyVariable(string providerId)
    {
        ArgumentNullException.ThrowIfNull(providerId);
        return providerId.ToUpperInvariant().Replace('-', '_') + "_API_KEY";
    }

    /// <summary>
    /// The variable the apiKey value of provider <paramref name="providerId"/> names: <c>{env:NAME}</c> with NAME
    /// exactly <see cref="KeyVariable"/> of that provider, a name that is no password variable of the server and no
    /// <c>OPENCODE_*</c> name; else null.
    /// </summary>
    internal static string? ApiKeyName(string value, string providerId)
    {
        ArgumentNullException.ThrowIfNull(value);
        Match m = EnvKey().Match(value);
        string name = m.Groups["name"].Value;
        return m.Success && string.Equals(name, KeyVariable(providerId), StringComparison.Ordinal) && AllowedName(name) ? name : null;
    }

    private static bool AllowedName(string name)
    {
        return !name.StartsWith("OPENCODE_", StringComparison.Ordinal)
               && !Opencode2Runtime.PasswordVariables.Contains(name, StringComparer.Ordinal)
               && !UnitText.PasswordVariables.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>
    /// The V3 substitution check of the global config <paramref name="file"/>: <paramref name="text"/> is its raw text,
    /// <paramref name="doc"/> its parsed document. <c>{env:</c> and <c>{file:</c> (either case) refuse anywhere, keys
    /// included, but as the whole value of <c>provider.&lt;id&gt;.options.apiKey</c> that <see cref="ApiKeyName"/>
    /// allows; in the raw text each such value must stand as the plain JSON string <c>"{env:NAME}"</c>.
    /// </summary>
    public static void CheckText(string text, JsonObject doc, string file)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(doc);
        List<string> names = [];
        Substitutions(doc, [], names, file);
        int at = 0;
        while (NextMarker(text, at) is { } found)
        {
            Match raw = RawEnvKey().Match(text, Math.Max(found - 1, 0));
            if (found is 0 || !raw.Success || raw.Index != found - 1 || !names.Remove(raw.Groups["name"].Value))
            {
                string line = (text.AsSpan(0, found).Count('\n') + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                throw new LaunchException($"{file}: line {line} holds {{env:...}} or {{file:...}} outside a provider's options.apiKey (V3: opencode substitutes both in the whole file, keys included; apiKey may only be {ApiKeyRule}); remove it");
            }

            at = found + 1;
        }
    }

    private static int? NextMarker(string text, int from)
    {
        int next = -1;
        foreach (string marker in _markers)
        {
            int i = text.IndexOf(marker, from, StringComparison.OrdinalIgnoreCase);
            next = i >= 0 && (next < 0 || i < next) ? i : next;
        }

        return next >= 0 ? next : null;
    }

    private static bool HasMarker(string s) => _markers.Any(m => s.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every key and string of <paramref name="node"/> (at <paramref name="path"/>) without a marker, but an allowed
    /// apiKey value, whose name is added to <paramref name="names"/>.
    /// </summary>
    private static void Substitutions(JsonNode? node, List<string> path, List<string> names, string file)
    {
        switch (node)
        {
            case JsonObject o:
                {
                    foreach ((string key, JsonNode? value) in o)
                    {
                        path.Add(key);
                        if (HasMarker(key))
                        {
                            throw Substituted(file, path, "a key");
                        }

                        Substitutions(value, path, names, file);
                        path.RemoveAt(path.Count - 1);
                    }

                    break;
                }

            case JsonArray a:
                {
                    path.Add("[]");
                    foreach (JsonNode? item in a)
                    {
                        Substitutions(item, path, names, file);
                    }

                    path.RemoveAt(path.Count - 1);
                    break;
                }

            case JsonValue v when v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? s) && HasMarker(s):
                {
                    bool apiKey = path.Count is 4 && path[0] is "provider" && path[2] is "options" && path[3] is "apiKey";
                    names.Add(apiKey && ApiKeyName(s, path[1]) is { } name ? name : throw Substituted(file, path, apiKey ? "apiKey" : "a value"));
                    break;
                }
        }
    }

    private static LaunchException Substituted(string file, List<string> path, string what) =>
        new($"{file}: {what} at {ContextLine.Escape(string.Join('.', path))} holds {{env:...}} or {{file:...}} (V3: opencode substitutes both in the whole file, keys included; only a provider's options.apiKey may, as {ApiKeyRule}); fix or remove it");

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
                Options(Obj(entry["options"], at + ".options", file), id, at + ".options", file);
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

    private static void Options(JsonObject options, string id, string at, string file)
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

            // #231: the key may only reach a host pinned for this provider (ProviderOrigins; fail closed: a surface
            // that cannot be read refuses too). Loaded only when a baseURL stands, so a config without one never
            // needs the surface.
            if (!ProviderOrigins.ForHost().Allows(id, uri))
            {
                string origin = uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort
                    ? string.Empty
                    : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                throw Refuse(file, at + ".baseURL", $"names {ContextLine.Escape(origin)}, which is not pinned for provider {id} (V3, #231: a provider's key may only reach its pinned hosts); add the origin to the provider's list in provider-origins.json (the operator's file replaces the shipped list) or remove the baseURL override");
            }
        }

        if (options.ContainsKey("apiKey")
            && !(options["apiKey"] is JsonValue v && v.GetValueKind() is JsonValueKind.String && v.TryGetValue(out string? key) && ApiKeyName(key, id) is not null))
        {
            throw Refuse(file, at + ".apiKey", $"must be exactly {{env:{KeyVariable(id)}}}: {ApiKeyRule} (no literal key on disk)");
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
