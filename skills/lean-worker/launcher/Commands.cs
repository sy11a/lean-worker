// Subcommands besides launching a worker: the worker's pre-tool hook, subscription quota, run
// statistics, the profiles mapping, the merged price book, the context line, the worktree sweep
// and the backlog door. (The pricing of a manual session is CostCommand; the run and wait verbs
// are RunCommand and WaitCommand, dispatched by SessionVerbAsync below.)

using System.Globalization;
using System.Text.Json.Nodes;
using QuotaApi = LeanWorker.Quota;

namespace LeanWorker;

internal static class Commands
{
    private static readonly CultureInfo _ic = CultureInfo.InvariantCulture;

    private static Dictionary<string, string?> Flags(string[] args, params string[] booleans)
    {
        Dictionary<string, string?> d = new(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new LaunchException($"unexpected argument '{args[i]}'");
            }

            if (booleans.Contains(args[i], StringComparer.Ordinal))
            {
                d[args[i]] = null;
            }
            else
            {
                d[args[i]] = i + 1 < args.Length ? args[++i] : throw new LaunchException($"{args[i]} needs a value");
            }
        }
        return d;
    }

    internal static Dictionary<string, string?> ParsedFlags(string[] args, params string[] booleans) => Flags(args, booleans);

    /// <summary>
    /// The runs root the read-only commands read: --runs-root, or ".lean-worker" beside the caller.
    /// </summary>
    private static string RunsRoot(Dictionary<string, string?> f) => f.GetValueOrDefault("--runs-root") ?? ".lean-worker";

    /// <summary>
    /// A file in the runs root that the command needs: its path, or the command's own complaint when it is
    /// missing. Each command names its file and writes its complaint, so neither drifts from the other.
    /// </summary>
    private static string RequiredFile(Dictionary<string, string?> f, string name, Func<string, string> missing)
    {
        string path = Path.Combine(RunsRoot(f), name);
        if (!File.Exists(path))
        {
            throw new LaunchException(missing(path));
        }
        return path;
    }

    /// <summary>
    /// The price book the pricing commands read: the shipped file, the user's and the one in the runs root
    /// (or --prices), merged in that order.
    /// </summary>
    internal static PriceBook LoadPrices(Dictionary<string, string?> f) => PriceBook.Load(RunsRoot(f), f.GetValueOrDefault("--prices"));

    /// <summary>
    /// <c>lw run</c> and <c>lw wait</c> (docs/spec/lw-runs-waits.md, U1, A1): the door of background work and the wait
    /// beside it. Both print one line on stdout and exit 0, or refuse with exit 2 and the reason on stderr; neither
    /// blocks, polls or sleeps. The verb's work is built first — its host with it — so a missing clock or contact
    /// point refuses outside this discipline.
    /// </summary>
    public static async Task<int> SessionVerbAsync(string verb, string[] args)
    {
        Func<Task<string>> work = verb is "run" ? RunCommand.Work(args) : WaitCommand.Work(args);
        try
        {
            string line = await work().ConfigureAwait(false);
            await Console.Out.WriteLineAsync(line).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (VerbExit.Refusable(ex))
        {
            await Console.Error.WriteLineAsync(VerbExit.Refusal(verb, ex)).ConfigureAwait(false);
            return 2;
        }
    }

    /// <summary>
    /// <c>hook --run-dir &lt;dir&gt;</c>: the worker's PreToolUse hook: once the launcher has written wrapup.json, deny
    /// every tool call with its reason. A hook failure must never block the worker; the launcher's budget still applies.
    /// <c>hook session-start</c> (the orchestrator's SessionStart hook, spec T5) is <see cref="SessionStartHook"/>,
    /// dispatched by Program before this.
    /// </summary>
    public static int Hook(string[] args)
    {
        try
        {
            _ = Console.In.ReadToEnd();
            string? runDir = Flags(args).GetValueOrDefault("--run-dir");
            if (runDir is null)
            {
                return 0;
            }

            File.AppendAllText(Path.Combine(runDir, "hook.log"), DateTimeOffset.Now.ToString("o") + Environment.NewLine);
            string marker = Path.Combine(runDir, "wrapup.json");
            if (!File.Exists(marker))
            {
                return 0;
            }

            string reason = Json.Str(Json.ParseLenient(File.ReadAllText(marker)).AsObject(), "reason") ?? Meter.HandoffInstruction;
            Console.Out.Write(new JsonObject
            {
                ["hookSpecificOutput"] = new JsonObject
                {
                    ["hookEventName"] = "PreToolUse",
                    ["permissionDecision"] = "deny",
                    ["permissionDecisionReason"] = reason,
                },
            }.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or LaunchException) { }
        return 0;
    }

    public static int Quota(string[] args)
    {
        Dictionary<string, string?> f = Flags(args, "--json");
        PriceBook prices = LoadPrices(f);
        TimeSpan? maxAge = f.TryGetValue("--max-age", out string? s) && s is not null ? TimeSpan.FromSeconds(int.Parse(s, _ic)) : null;
        List<string> names = f.TryGetValue("--provider", out string? p) && p is not null ? [p] : prices.QuotaProviders();
        if (names.Count is 0)
        {
            throw new LaunchException("no provider in prices.json has a quota adapter");
        }

        JsonArray readings = [];
        foreach (string name in names)
        {
            Provider provider = prices.Provider(name);
            try
            {
                QuotaReading q = QuotaApi.Read(provider, maxAge);
                if (f.ContainsKey("--json"))
                {
                    readings.Add(q.ToJson());
                }
                else
                {
                    Console.Out.WriteLine($"{name}{(q.Level is null ? string.Empty : $" ({q.Level})")}: {q.Line()}");
                    foreach (QuotaWindow? w in q.Windows.Where(w => w.Detail is not null))
                    {
                        Console.Out.WriteLine($"  {w.Name}: {w.Detail}");
                    }

                    (bool ok, string? why) = QuotaApi.Headroom(provider, q);
                    Console.Out.WriteLine($"  headroom for workers: {(ok ? "yes" : "no")} ({why})");
                }
            }
            catch (Exception ex) when (QuotaApi.IsReadFailure(ex) && ex is not LaunchException)
            {
                throw new LaunchException($"quota for {name}: {ex.Message}");
            }
        }
        if (f.ContainsKey("--json"))
        {
            Console.Out.WriteLine(readings.ToJsonString(Json.Indented));
        }

        return 0;
    }

    /// <summary>
    /// <c>cost --claude &lt;session-id|file&gt; [--provider &lt;name&gt;] | --opencode &lt;session-id&gt;</c> (CostCommand,
    /// split out of this class for the architecture gate): the price of a manual session with prices.json.
    /// </summary>
    public static int Cost(string[] args) => CostCommand.Run(args);

    /// <summary>
    /// <c>pr-check [--base &lt;ref&gt;]</c> (Z73, PrCheckCommand): the review policy's pre-CI check — the full
    /// verify tier, then each required review class a finished review of the change with no open MAJOR; exit 0
    /// green, 2 at a miss or a refusal. The verb runs in SessionVerbAsync's discipline: a refusal is exit 2 with its
    /// reason on the error stream, never the launch-failed banner.
    /// </summary>
    public static async Task<int> PrCheckAsync(string[] args)
    {
        try
        {
            await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return await PrCheckCommand.RunAsync(args, Console.Out).ConfigureAwait(false);
        }
        catch (Exception ex) when (VerbExit.Refusable(ex))
        {
            await Console.Error.WriteLineAsync(VerbExit.Refusal("pr-check", ex)).ConfigureAwait(false);
            return 2;
        }
    }

    /// <summary>
    /// <c>backlog next|show|file|link</c> (Z20, Backlog.VerbAsync): the backlog source's only door. The verb
    /// runs in PrCheckAsync's discipline: a refusal is exit 2 with its reason on the error stream, never the
    /// launch-failed banner.
    /// </summary>
    public static async Task<int> SourceDoorAsync(string verb, string[] args)
    {
        try
        {
            await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return await Backlog.VerbAsync(verb, args, Console.Out).ConfigureAwait(false);
        }
        catch (Exception ex) when (VerbExit.Refusable(ex))
        {
            await Console.Error.WriteLineAsync(VerbExit.Refusal(verb, ex)).ConfigureAwait(false);
            return 2;
        }
    }

    /// <summary>
    /// <c>opencode2 install|unit|check|orchestrator|succeed …</c>: the operator's and the tick's commands for the
    /// opencode 2 server (Opencode2Command, whose refusals and exits are its own), dispatched here so Program's
    /// verb switch stays lean. The result stream is flushed first, as every door here does.
    /// </summary>
    public static async Task<int> Opencode2Async(string[] args)
    {
        await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        return await Opencode2Command.RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
    }

    internal static List<StatsRow> StatsRows(IEnumerable<JsonObject> runs)
    {
        return [.. runs.GroupBy(r => (Json.Str(r, "profile") ?? "-", $"{Json.Str(r, "provider") ?? "anthropic"}/{Json.Str(r, "model")}"))
            .OrderBy(g => g.Key.Item1, StringComparer.Ordinal).ThenBy(g => g.Key.Item2, StringComparer.Ordinal)
            .Select(g =>
            {
                // A row counts as a success when no gate ran and the worker succeeded, or when the gate ran
                // and decided clean. Gate rounds that decided continue are in-progress (or stuck/error), not successes.
                // A clean round counts only when its status is success (the LaunchRun.ContinuesChain rule): a clean
                // round W3 made permission-denied, or any other after-gate status change, is not a success.
                int ok = g.Count(r => r["gate"] is JsonObject gate
                    ? Json.Str(gate, "decision") is GateChain.Clean && Json.Str(r, "status") is "success"
                    : Json.Str(r, "status") is "success");
                decimal cost = g.Sum(r => Json.Dec(r, "total_cost_usd") ?? 0);
                List<decimal> quota = [.. g.Select(r => r["quota_used_pct"] as JsonObject).OfType<JsonObject>().Select(q => q.Select(kv => Json.Dec(q, kv.Key) ?? 0).DefaultIfEmpty(0).Max())];
                int wrappedUp = g.Count(r => Json.Str(r, "status") is "wrapped-up");
                int escalations = g.Count(r => Json.Str(r, "escalate_to") is not null);
                decimal? costPerSuccess = ok > 0 ? cost / ok : null;
                decimal? quotaAvg = quota.Count > 0 ? quota.Average() : null;
                return new StatsRow(g.Key.Item1, g.Key.Item2, g.Count(), ok, wrappedUp, escalations, cost, costPerSuccess, quotaAvg);
            }),
        ];
    }

    public static int Stats(string[] args)
    {
        Dictionary<string, string?> f = Flags(args, "--json");
        string path = RequiredFile(f, "runs.jsonl", p => $"no runs recorded yet ({p})");

        DateTimeOffset since = f.GetValueOrDefault("--since") is { } s ? DateTimeOffset.Parse(s, _ic) : DateTimeOffset.MinValue;
        List<JsonObject> runs = [.. File.ReadLines(path).Select(line => Json.TryParseObject(line)).OfType<JsonObject>().Where(r => Json.Str(r, "timestamp") is { } t && DateTimeOffset.Parse(t, _ic) >= since)];
        List<StatsRow> rows = StatsRows(runs);
        if (f.ContainsKey("--json"))
        {
            JsonArray groups = new([.. rows.Select(r => (JsonNode)new ReportRow().Put("profile", r.Profile).Put("model", r.Model).Put("runs", r.Runs)
                .Put("success", r.Success).Put("wrapped_up", r.WrappedUp).Put("escalations", r.Escalations)
                .Put("cost_usd", decimal.Round(r.CostUsd, 6, MidpointRounding.ToEven))
                .Put("cost_per_success_usd", r.CostPerSuccessUsd is { } c ? decimal.Round(c, 6, global::System.MidpointRounding.ToEven) : null)
                .Put("quota_pct_per_run", r.QuotaPctPerRun is { } q ? decimal.Round(q, 2, global::System.MidpointRounding.ToEven) : null)
                .Build()),
            ]);
            JsonObject doc = new()
            {
                ["schema_version"] = Launcher.RunSchemaVersion,
                ["runs_file"] = Path.GetFullPath(path),
                ["since"] = since == DateTimeOffset.MinValue ? null : since.ToString("o"),
                ["cost_basis"] = "list price; list-price equivalent for subscriptions",
                ["groups"] = groups,
            };
            Console.Out.WriteLine(doc.ToJsonString(Json.Indented));
            return 0;
        }
        Console.Out.WriteLine($"{"profile",-16} {"model",-34} {"runs",4} {"ok",4} {"wrap",4} {"esc",4} {"cost",9} {"$/success",9} {"quota%/run",10}");
        foreach (StatsRow r in rows)
        {
            string successCost = r.CostPerSuccessUsd is { } c ? "$" + c.ToString("0.000", _ic) : "-";
            string quotaText = r.QuotaPctPerRun is { } q ? q.ToString("0.0", _ic) : "-";
            string costText = "$" + r.CostUsd.ToString("0.000", _ic);
            string row = string.Create(CultureInfo.InvariantCulture, $"{r.Profile,-16} {r.Model,-34} {r.Runs,4} {r.Success,4} {r.WrappedUp,4} {r.Escalations,4} {costText,9} {successCost,9} {quotaText,10}");
            Console.Out.WriteLine(row);
        }

        Console.Out.WriteLine("cost = list price (list-price equivalent for subscriptions); esc = runs that offered the next model; quota%/run = largest window increase per run.");
        return 0;
    }

    /// <summary>
    /// Lists the profiles the runs root's profiles.json maps, so a delegator reads the local mapping instead of
    /// trusting memory: name, runtime, model (a chain as "a -> b") and the default marked.
    /// </summary>
    public static int Profiles(string[] args)
    {
        Dictionary<string, string?> f = Flags(args, "--json");
        string path = RequiredFile(f, "profiles.json", p => $"no profiles at {p}");

        JsonObject doc;
        try { doc = Json.ParseLenient(File.ReadAllText(path)).AsObject(); }
        catch (Exception ex) { throw new LaunchException($"profiles.json is not valid JSON: {ex.Message}"); }
        string? def = Json.Str(doc, "defaultProfile");
        if (doc["profiles"] is not JsonObject profiles)
        {
            throw new LaunchException($"no \"profiles\" object in {path}");
        }

        // The default first, the rest by name: the same order in both modes.
        List<(string Name, JsonObject? Profile)> rows =
        [
            .. profiles.Where(kv => kv.Key == def)
                .Concat(profiles.Where(kv => kv.Key != def).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                .Select(kv => (kv.Key, kv.Value as JsonObject)),
        ];

        if (f.ContainsKey("--json"))
        {
            return ProfilesJson(rows, def);
        }

        ProfilesTable(rows, def);
        if (def is not null && !profiles.ContainsKey(def))
        {
            Console.Out.WriteLine($"defaultProfile '{def}' not found in {path}");
        }

        return 0;
    }

    private static int ProfilesJson(List<(string Name, JsonObject? Profile)> rows, string? def)
    {
        JsonObject outDoc = new() { ["default"] = def };
        JsonArray list = [];
        foreach ((string name, JsonObject? profile) in rows)
        {
            list.Add(new JsonObject
            {
                ["name"] = name,
                ["runtime"] = profile?["runtime"]?.DeepClone(),
                ["model"] = profile?["model"]?.DeepClone(),
            });
        }

        outDoc["profiles"] = list;
        Console.Out.WriteLine(outDoc.ToJsonString(Json.Indented));
        return 0;
    }

    private static void ProfilesTable(List<(string Name, JsonObject? Profile)> rows, string? def)
    {
        // Column widths follow the widest label and runtime, so a long default name does not shift the columns.
        int w = rows.Count > 0 ? rows.Max(r => r.Name.Length + (r.Name == def ? 10 : 0)) : 18;
        int rw = rows.Count > 0 ? rows.Max(r => (Json.Str(r.Profile, "runtime") ?? "-").Length) : 10;
        foreach ((string name, JsonObject? profile) in rows)
        {
            string label = name == def ? $"{name} (default)" : name;
            string runtime = Json.Str(profile, "runtime") ?? "-";
            Console.Out.WriteLine($"{label.PadRight(w)} {runtime.PadRight(rw)} {ModelText(profile)}");
        }
    }

    private static string ModelText(JsonObject? p)
    {
        if (p?["model"] is JsonArray arr)
        {
            return string.Join(" -> ", arr.Select(x => x is JsonValue v && v.TryGetValue(out string? s) ? s : x?.ToJsonString()));
        }

        // A model that is not a string is a schema surprise worth showing verbatim, not a dash.
        return p?["model"] switch { null => "-", JsonValue v when v.TryGetValue(out string? s) => s, var n => n.ToJsonString() };
    }

    public static int Prices(string[] args)
    {
        Dictionary<string, string?> f = Flags(args);
        PriceBook prices = LoadPrices(f);
        Console.Out.WriteLine("sources (later ones override earlier):");
        foreach (string src in prices.Sources)
        {
            Console.Out.WriteLine($"  {src}");
        }

        Console.Out.WriteLine($"unknown models: {prices.UnknownModel}");
        foreach ((string? key, string? asOf) in prices.Entries())
        {
            bool stale = asOf is not null && DateTimeOffset.TryParse(asOf, _ic, DateTimeStyles.AssumeUniversal, out DateTimeOffset d) && DateTimeOffset.Now - d > TimeSpan.FromDays(90);
            Console.Out.WriteLine($"  {key,-36} as of {asOf ?? "?"}{(stale ? "  <- older than 90 days, check it" : string.Empty)}");
        }
        return 0;
    }

    /// <summary>
    /// context-line [--model &lt;provider/model&gt;] [--json] and context-line fill --transcript &lt;path&gt;
    /// [--model &lt;provider/model&gt;] [--json] for this process: the console, the environment's config
    /// directory and the shipped file next to the launcher.
    /// </summary>
    public static int ContextLineCommand(string[] args) =>
        ContextLineCommand(args, Console.Out, Console.Error, () => ConfigDir.FromEnvironment(), ContextLine.ShippedPath());

    /// <summary>
    /// Prints the merged context line (and one model's resolution with --model). An invalid file, or a config
    /// directory that cannot be resolved, exits 2: the stdout line {"error": ...} with --json, the message on stderr
    /// without.
    /// </summary>
    internal static int ContextLineCommand(string[] args, TextWriter stdout, TextWriter stderr, ConfigDir dir, string shippedFile) =>
        ContextLineCommand(args, stdout, stderr, () => dir, shippedFile);

    private static int ContextLineCommand(string[] args, TextWriter stdout, TextWriter stderr, Func<ConfigDir> configDir, string shippedFile)
    {
        if (args.FirstOrDefault() is "fill")
        {
            return ContextLineFillCommand.Run(Flags(args[1..], "--json"), stdout, stderr, configDir, shippedFile);
        }

        Dictionary<string, string?> f = Flags(args, "--json");
        string? unknown = f.Keys.FirstOrDefault(k => k is not ("--json" or "--model"));
        if (unknown is not null)
        {
            throw new LaunchException($"unknown option '{unknown}' (see --help)");
        }

        bool json = f.ContainsKey("--json");
        string? model = f.GetValueOrDefault("--model");
        if (model is { Length: 0 })
        {
            throw new LaunchException("--model needs a provider/model");
        }

        ContextLine line;
        try { line = ContextLine.Load(configDir(), shippedFile); }
        catch (LaunchException ex)
        {
            if (json)
            {
                stdout.WriteLine(new JsonObject { ["error"] = ex.Message }.ToJsonString());
            }
            else
            {
                stderr.WriteLine($"context-line.json invalid: {ex.Message}");
            }
            return 2;
        }

        ContextLineResolution? resolved = model is null ? null : line.Resolve(model);
        if (json)
        {
            WriteContextLineJson(stdout, line, resolved);
            return 0;
        }

        WriteContextLineText(stdout, line, resolved);
        return 0;
    }

    private static void WriteContextLineJson(TextWriter stdout, ContextLine line, ContextLineResolution? resolved)
    {
        JsonObject doc = line.ToJson();
        if (resolved is not null)
        {
            doc["resolved"] = new JsonObject
            {
                ["model"] = resolved.Model,
                ["line"] = resolved.Line,
                ["window"] = resolved.Window,
                ["source"] = new JsonObject { ["line"] = resolved.LineSource, ["window"] = resolved.WindowSource },
            };
        }

        stdout.WriteLine(doc.ToJsonString());
    }

    private static void WriteContextLineText(TextWriter stdout, ContextLine line, ContextLineResolution? resolved)
    {
        stdout.WriteLine($"shipped: {line.ShippedFile}");
        stdout.WriteLine($"user:    {line.UserFile}{(line.UserFilePresent ? string.Empty : " (none)")}");
        stdout.WriteLine($"default line: {Share(line.Default)} ({line.DefaultSource})");
        stdout.WriteLine(line.Models.Count is 0 ? "models: none" : "models:");
        foreach ((string key, ContextLineModel m) in line.Models.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            stdout.WriteLine($"  {ContextLine.Escape(key),-36} line {(m.Entry.Line is { } l ? $"{Share(l)} ({m.LineSource})" : "default")}, window {WindowText(m.Entry.Window, m.WindowSource)}"
                + (m.Entry.SignedBy is { } s ? $", signed by {ContextLine.Escape(s)}{(m.Entry.Date is { } d ? $" on {ContextLine.Escape(d)}" : string.Empty)}: {ContextLine.Escape(m.Entry.Reason ?? string.Empty)}" : string.Empty));
        }

        if (resolved is null)
        {
            return;
        }

        stdout.WriteLine($"{ContextLine.Escape(resolved.Model)}: line {Share(resolved.Line)} ({resolved.LineSource}), window {WindowText(resolved.Window, resolved.WindowSource)}");
    }

    /// <summary>
    /// The line exactly as the gate compares it: the shortest round-trip digits, never in exponent form, with at
    /// least two decimals (0.4 is 0.40; 0.4000000001 stays 0.4000000001).
    /// </summary>
    internal static string Share(double line)
    {
        string r = line.ToString("R", _ic);
        int e = r.IndexOf('E', StringComparison.Ordinal);
        if (e >= 0)
        {
            r = Positional(r[..e], int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, _ic));
        }

        int dot = r.IndexOf('.', StringComparison.Ordinal);
        int decimals = dot < 0 ? 0 : r.Length - dot - 1;
        return decimals >= 2 ? r : (dot < 0 ? r + "." : r) + new string('0', 2 - decimals);
    }

    /// <summary>
    /// "1.25" with exponent -5 as "0.0000125": the mantissa's digits with the point moved.
    /// </summary>
    private static string Positional(string mantissa, int exponent)
    {
        string sign = mantissa.StartsWith('-') ? "-" : string.Empty;
        string body = mantissa.TrimStart('-');
        int dot = body.IndexOf('.', StringComparison.Ordinal);
        int intDigits = dot < 0 ? body.Length : dot;
        string digits = body.Replace(".", string.Empty, StringComparison.Ordinal);
        int point = intDigits + exponent;
        if (point <= 0)
        {
            return $"{sign}0.{new string('0', -point)}{digits}";
        }

        return point >= digits.Length ? sign + digits + new string('0', point - digits.Length) : $"{sign}{digits[..point]}.{digits[point..]}";
    }

    private static string WindowText(long? window, string? source) => window is { } w ? $"{w.ToString("N0", _ic)} tokens ({source})" : "none";
}