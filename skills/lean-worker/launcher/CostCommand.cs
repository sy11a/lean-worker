// `lw cost` (the pricing of a manual session): one command of the launcher, split out of Commands
// (0003-architecture-gate: the verbs' dispatcher had no coupling budget left for the cost's
// transcript readers). `Commands.Cost` forwards here, so the command's surface is unchanged.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal static partial class CostCommand
{
    private static readonly CultureInfo _ic = CultureInfo.InvariantCulture;

    public static int Run(string[] args)
    {
        Dictionary<string, string?> f = Commands.ParsedFlags(args);
        PriceBook prices = Commands.LoadPrices(f);
        List<(string Provider, Usage Usage)> calls;
        string label;
        if (f.GetValueOrDefault("--claude") is { } claude)
        {
            (calls, label) = ClaudeCalls(claude, f.GetValueOrDefault("--provider") ?? "anthropic");
        }
        else if (f.GetValueOrDefault("--opencode") is { } session)
        {
            calls = OpencodeCalls(session);
            label = $"opencode session {session}";
        }
        else
        {
            throw new LaunchException("cost needs --claude <session-id|file> or --opencode <session-id>");
        }

        decimal total = 0;
        HashSet<string> notes = new(StringComparer.Ordinal);
        Dictionary<string, (int Calls, decimal Cost, long Tokens)> perModel = new(StringComparer.Ordinal);
        foreach ((string? prov, Usage? u) in calls)
        {
            decimal c = prices.Resolve(prov, u.Model, out string? note).Cost(u);
            if (note is not null)
            {
                _ = notes.Add(note);
            }

            total += c;
            string key = $"{prov}/{u.Model}";
            (int curCalls, decimal curCost, long curTokens) = perModel.GetValueOrDefault(key);
            perModel[key] = (curCalls + 1, curCost + c, curTokens + u.Context + u.Output + u.Reasoning);
        }

        Console.Out.WriteLine($"{label}: {calls.Count} API calls, ${total.ToString("0.0000", _ic)} at list price");
        foreach ((string? key, (int Calls, decimal Cost, long Tokens) v) in perModel.OrderByDescending(kv => kv.Value.Cost))
        {
            string billing = Launcher.Billing(prices.Provider(PriceBook.Split(key).Provider), "claude", hasKey: false);
            Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {key}: {v.Calls} calls, {v.Tokens.ToString("N0", _ic)} tokens, ${v.Cost.ToString("0.0000", _ic)} ({billing})"));
        }

        foreach (string n in notes)
        {
            Console.Out.WriteLine($"  note: {n}");
        }

        return 0;
    }

    private static string FindClaudeTranscript(string sessionId)
    {
        string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        string projects = Path.Combine(dir, "projects");
        string? hit = Directory.Exists(projects) ? Directory.EnumerateFiles(projects, sessionId + ".jsonl", SearchOption.AllDirectories).FirstOrDefault() : null;
        return hit ?? throw new LaunchException($"no transcript {sessionId}.jsonl under {projects}");
    }

    private static (List<(string Provider, Usage Usage)> Calls, string Label) ClaudeCalls(string claude, string provider)
    {
        string path = File.Exists(claude) ? claude : FindClaudeTranscript(claude);
        ClaudeRuntime rt = new();
        Dictionary<string, Usage> byId = new(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(path))
        {
            if (!line.Contains("\"usage\"", StringComparison.Ordinal) || Json.TryParseObject(line) is not { } obj)
            {
                continue;
            }

            if (rt.Parse(obj, new Outcome()) is { } u)
            {
                byId[u.Id] = u; // the last record of a message wins
            }
        }

        return ([.. byId.Values.Select(u => (provider, u))], path);
    }

    private static List<(string, Usage)> OpencodeCalls(string session)
    {
        if (!MyRegex().IsMatch(session))
        {
            throw new LaunchException($"not an opencode session id: {session}");
        }

        string output = OpencodeDb(session);
        JsonArray rows = Json.ParseLenient(output) as JsonArray ?? [];
        List<(string, Usage)> calls = [];
        foreach (JsonObject row in rows.OfType<JsonObject>())
        {
            if (Json.Str(row, "tokens") is not { } t || Json.ParseLenient(t) is not JsonObject tok)
            {
                continue;
            }

            JsonObject? cache = tok["cache"] as JsonObject;
            calls.Add((Json.Str(row, "provider") ?? string.Empty, new Usage(Json.Str(row, "id") ?? string.Empty, Json.Str(row, "model") ?? string.Empty,
                Json.Count(tok["input"]), Json.Count(tok["output"]), Json.Count(tok["reasoning"]),
                Json.Count(cache?["read"]), Json.Count(cache?["write"]), 0)));
        }

        if (calls.Count is 0)
        {
            throw new LaunchException($"no assistant messages with usage in opencode session {session}");
        }

        return calls;
    }

    /// <summary>
    /// The assistant messages of <paramref name="session"/> with their usage, from opencode's database.
    /// </summary>
    private static string OpencodeDb(string session)
    {
        string opencode = Launcher.FindOnPath("opencode") ?? throw new LaunchException("'opencode' is not on PATH.");
        string sql = "select id, json_extract(data,'$.providerID') as provider, json_extract(data,'$.modelID') as model, " +
                  $"json_extract(data,'$.tokens') as tokens from message where session_id='{session}' " +
                  "and json_extract(data,'$.role')='assistant' order by time_created";
        ProcessStartInfo psi = new(opencode) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string? a in new[] { "db", sql, "--format", "json" })
        {
            psi.ArgumentList.Add(a);
        }

        // opencode reads its project dir from the inherited PWD env var, so pin it to the launcher's cwd
        psi.Environment["PWD"] = Directory.GetCurrentDirectory();
        _ = psi.Environment.Remove("OLDPWD");

        using Process p = Process.Start(psi) ?? throw new LaunchException("could not start opencode");
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode is not 0)
        {
            throw new LaunchException($"opencode db failed: {p.StandardError.ReadToEnd().Trim()}");
        }

        return output;
    }

    [GeneratedRegex("^ses_[A-Za-z0-9]+$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MyRegex();
}
