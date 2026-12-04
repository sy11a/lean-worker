// What `status` reads of a live opencode orchestrator session besides its listing (spec T2, C1, R1; plan P3-13), the
// answers ServerSource's per-session reads get, read field by field (every answer is untrusted input):
//   - its fill (C1, as the reload plugin computes it): the newest finished assistant step of
//     GET /api/session/<id>/message?order=desc&type=assistant&limit=FillPage (an id and a finish; one whose five fields
//     are all zero is skipped, C6; a newest finished one without valid tokens gives none), its five fields over
//     min(limit.input, limit.context) of the step's own model from GET /api/model for the session's directory. Anything
//     missing gives no fill ("-"), never an error row. The desc order and the type filter are the openapi's
//     (fixtures/2.4.2/openapi.json), not measured; the page is checked newest-first by each message's time.created
//     (#296), and a page that is not (or a message without the time) gives no fill ("-"), never an older one.
//   - its location's plugin list (R1's location check, repeated by status, P3-12's "P3-13's watch"):
//     GET /api/plugin?location[directory]=<directory> must answer for that directory and list lean-worker-reload, a
//     local plugin from its pinned folder (<v2 home>/plugins/lean-worker-reload or below it, as the launch checks match
//     it; a folder of that name elsewhere does not count), with state active. Unlike the launch checks it does not
//     compare the folder's hash nor refuse other plugins (status skips the V3 pin checks, T1): it tells whether the
//     plugin runs there at all.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class OrchestratorReads
{
    /// <summary>
    /// The newest assistant messages read for a fill.
    /// </summary>
    public const int FillPage = 50;

    /// <summary>
    /// The mark of an orchestrator row whose location's plugin list does not show the reload plugin active (T8 style).
    /// </summary>
    public const string ReloadInactiveMark = "reload plugin not active here";

    /// <summary>
    /// The mark of an orchestrator row whose location's plugin list was not checked by the read (its directory past
    /// <see cref="ServerSource.Limits.MaxLocations"/>, the read cut by the deadline or the connection, an answer that
    /// could not be read, or the v2 home not known); never shown together with <see cref="ReloadInactiveMark"/>.
    /// </summary>
    public const string ReloadUncheckedMark = "reload plugin not checked";

    public static string MessagesPath(string id) =>
        "/api/session/" + Uri.EscapeDataString(id) + "/message?order=desc&type=assistant&limit=" + FillPage.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string ModelsPath(string directory) => "/api/model?" + Location(directory);

    public static string PluginsPath(string directory) => "/api/plugin?" + Location(directory);

    private static string Location(string directory) => Uri.EscapeDataString("location[directory]") + "=" + Uri.EscapeDataString(directory);

    /// <summary>
    /// The newest finished assistant step of a newest-first page and its model ("provider/model"), or null: no data
    /// list, no finished step with a positive field, the newest finished one without valid tokens, or its model not named.
    /// </summary>
    public static (StepTokens Tokens, string Model)? NewestStep(JsonNode? answer)
    {
        if (answer is not JsonObject o || o["data"] is not JsonArray data || !NewestFirst(data))
        {
            return null;
        }

        foreach (JsonNode? node in data.Take(FillPage))
        {
            if (node is not JsonObject m || Json.Str(m, "type") is not "assistant" || Json.Str(m, "id") is not { Length: > 0 } || Json.Str(m, "finish") is null)
            {
                continue;
            }

            if (!SessionFollower.ValidTokens(m["tokens"]) || StepTokens.FromV2Message(m) is not { } tokens)
            {
                return null;
            }

            if (tokens.IsEmpty)
            {
                continue;
            }

            return ModelOf(m["model"]) is { } model ? (tokens, model) : null;
        }

        return null;
    }

    /// <summary>
    /// #296: whether the page read is newest-first: every message of it (up to <see cref="FillPage"/>) has a numeric
    /// <c>time.created</c>, none later than the one before it. A server that ignored <c>order=desc</c> (or a message
    /// without the time) gives no fill (<c>-</c>), never an older one.
    /// </summary>
    internal static bool NewestFirst(JsonArray data)
    {
        ArgumentNullException.ThrowIfNull(data);
        double? before = null;
        foreach (JsonNode? node in data.Take(FillPage))
        {
            if (node is not JsonObject m || m["time"] is not JsonObject time || ServerSession.Number(time["created"]) is not { } created)
            {
                return false;
            }

            if (before is { } b && created > b)
            {
                return false;
            }

            before = created;
        }

        return true;
    }

    /// <summary>
    /// The step's share of the divisor, or null when the divisor is unknown or the share is outside 0 to 9.99.
    /// </summary>
    public static double? Share(StepTokens tokens, ModelLimit limit)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(limit);
        if (limit.Divisor is not { } divisor || divisor <= 0)
        {
            return null;
        }

        double share = (double)tokens.Sum / divisor;
        return share is >= 0 and <= 9.99 ? share : null;
    }

    /// <summary>
    /// The FILL cell of a share: rounded percent.
    /// </summary>
    public static string FillText(double share) =>
        Math.Round(share * 100, 0, MidpointRounding.AwayFromZero).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// Why a location's plugin list does not show the reload plugin active there, or null when it does: a local plugin
    /// counts only from its pinned folder, its <c>source.path</c> <c>&lt;v2 home&gt;/plugins/lean-worker-reload</c> or below
    /// it (as <see cref="V2WorkerChecks.CheckPluginList(JsonArray, V2Home, OpencodeVersion, string)"/> matches it); a
    /// folder of that name anywhere else does not. <paramref name="home"/> is the v2 home (runtime.json's
    /// <c>opencode2.home</c>); null (not known) matches nothing.
    /// </summary>
    public static string? ReloadProblem(JsonNode? answer, string directory, string? home = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (home is null)
        {
            return "the v2 home is not known, so the pinned plugin folder cannot be matched";
        }

        if (answer is not JsonObject o || o["data"] is not JsonArray list)
        {
            return "the plugin list has no data array";
        }

        string? location = o["location"] is JsonObject l ? Json.Str(l, "directory") : null;
        try
        {
            V2WorkerChecks.CheckLocation(location, directory, V2WorkerChecks.ReloadName);
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "the plugin list did not answer for this location";
        }

        string pinned = PinnedReloadFolder(home);
        foreach (JsonObject plugin in list.Take(ServerSource.MaxItems).OfType<JsonObject>())
        {
            if (plugin["source"] is not JsonObject source || Json.Str(source, "type") is not "local" || Json.Str(source, "path") is not { } path)
            {
                continue;
            }

            if ((string.Equals(path, pinned, StringComparison.Ordinal) || path.StartsWith(pinned + "/", StringComparison.Ordinal))
                && Json.Str(plugin["state"] as JsonObject, "status") is "active")
            {
                return null;
            }
        }

        return $"{V2WorkerChecks.ReloadName} is not listed active";
    }

    /// <summary>
    /// The reload plugin's pinned folder in the v2 home <paramref name="home"/>: <c>&lt;home&gt;/plugins/lean-worker-reload</c>
    /// (<see cref="V2Home.Plugins"/>), without an ending separator.
    /// </summary>
    public static string PinnedReloadFolder(string home) =>
        Path.TrimEndingDirectorySeparator(Path.Combine(home, "plugins", V2WorkerChecks.ReloadName));

    /// <summary>
    /// "provider/model" of a <c>Model.Ref</c> (<c>{id, providerID}</c>), or null.
    /// </summary>
    private static string? ModelOf(JsonNode? node) =>
        node is JsonObject m && Json.Str(m, "providerID") is { Length: > 0 } provider && Json.Str(m, "id") is { Length: > 0 } id ? provider + "/" + id : null;
}
