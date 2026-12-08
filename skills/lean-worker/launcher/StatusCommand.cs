// `status`: the read-only view of runs from their status.json files (docs/research/live-status/
// README.md, sections 4.1 to 4.3): the caller's own runs (the default, through the per-user
// index), one owner's (--owner), every indexed run (--all), this repository's runs (--here, a scan)
// or one run (--run <dir>), as a one-shot plain listing or --json, as a live table (--watch,
// StatusWatch) or as a wait until the runs ended (--wait, StatusWait); --whoami prints the caller's
// owner keys. The one-shot listing and --watch exit 0 when listed (even when runs failed); --wait
// exits with what the runs ended as; every mode exits 2 on a usage error or when no caller
// identity can be found. It writes nothing; a scope that reads the index deletes the pointers of
// runs that provably ended long ago (StatusIndexScan), on its first read only, and nothing else.
// The WAITS section of sessionctl's snapshot (docs/spec/lw-runs-waits.md, N1-N5) rides the default
// machine scope of the one-shot listing and of --watch, and is all `--waits` shows (N5).
// --lanes (issue #344, StatusLanes) is its own one-shot view instead of the run listing: one row
// per lane (a repository checkout with its branch, run chain, owner record and handoff claim),
// with --json gaining the same rows and --decisions adding the per-repository decisions queue.

using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StatusCommand
{
    public const string Usage = "status [--owner <key> | --all | --here [--runs-root <dir>] | --run <dir>] [--since <dur>] [--started-after <t>] "
                                + "[--json | --watch [--bell] | --wait [--expect <n>] [--any] [--timeout <dur>] [--grace <dur>]] [--interval <s>] "
                                + "| status --whoami [--key]";

    /// <summary>
    /// --since for ended and legacy rows of --here and --all when none is given.
    /// </summary>
    public static readonly TimeSpan DefaultSince = StatusScope.DefaultSince;

    /// <summary>
    /// What `status` says when nothing tells who the caller is.
    /// </summary>
    internal const string NoCaller = "cannot tell which session you are; pass --owner, --here or --all";

    /// <summary>
    /// The longest usage-error message printed (it may echo an argument).
    /// </summary>
    private const int MessageLimit = 300;

    /// <summary>
    /// The parsed arguments: the run dir (--run) or the scan (--here), its runs root, --since and
    /// --json; the index scopes (--all, --owner), the --whoami mode (with --key), the --wait and
    /// --watch modes and their options, and --started-after.
    /// </summary>
    internal sealed record StatusArgs(string? Run, bool Here, string? RunsRoot, string? Since, bool Json)
    {
        public bool All { get; init; }

        public string? Owner { get; init; }

        public bool Whoami { get; init; }

        public bool Key { get; init; }

        public bool Wait { get; init; }

        public bool Watch { get; init; }

        /// <summary>
        /// --waits: only the WAITS section (N5).
        /// </summary>
        public bool WaitsOnly { get; init; }

        public bool Any { get; init; }

        public bool Bell { get; init; }

        /// <summary>
        /// --interval in seconds; null for the default.
        /// </summary>
        public int? Interval { get; init; }

        public TimeSpan? Timeout { get; init; }

        public TimeSpan? Grace { get; init; }

        public int? Expect { get; init; }

        public DateTimeOffset? StartedAfter { get; init; }

        /// <summary>
        /// --lanes: the lane view (issue #344, StatusLanes) instead of the run listing.
        /// </summary>
        public bool Lanes { get; init; }

        /// <summary>
        /// --decisions: the lanes view's decisions queue (a `gh` call per repository).
        /// </summary>
        public bool Decisions { get; init; }
    }

    /// <summary>
    /// The command with its inputs: the output, the reader (its /proc, clock, boot id and scan
    /// budget; the machine's own is <see cref="StatusReader.Host"/>), the directory it is called
    /// in, the environment (the caller's variables and the index folder; the process's own is
    /// <see cref="StatusEnvironment.Host"/>) and, for --wait and --watch, the host (the sleep, the
    /// terminal and a token; the process's own is <see cref="StatusHost.For"/>; without one, both
    /// are refused with exit 2). Without an environment
    /// (<see cref="StatusEnvironment.None"/>) there is no caller identity and no index, so only
    /// --run and --here list anything.
    /// </summary>
    internal static async Task<int> RunAsync(string[] args, TextWriter output, StatusReader reader, string cwd, StatusEnvironment? env = null,
        StatusHost? host = null)
    {
        env ??= StatusEnvironment.None;
        StatusArgs a;
        TimeSpan? since;
        try
        {
            a = Parse(args);
            since = a.Since is { } s ? ParseDuration(s) : null;
        }
        catch (LaunchException ex)
        {
            // The message may echo an argument (an unknown option, a --since value).
            await output.WriteLineAsync($"lean-worker status: {TerminalText.Clean(ex.Message, MessageLimit)}; usage: {Usage}").ConfigureAwait(false);
            return 2;
        }

        if (a.Whoami)
        {
            return await WhoamiAsync(output, a.Key, OwnerKeys.CallerOf(env.Variable, reader.Proc)).ConfigureAwait(false);
        }

        if (a.Lanes)
        {
            return await StatusLanes.RunAsync(a, output, reader, cwd, env).ConfigureAwait(false);
        }

        if ((a.Wait || a.Watch) && host is null)
        {
            // A caller that gives no host (no sleep, no terminal) gets the one-shot modes only.
            await output.WriteLineAsync($"lean-worker status: {(a.Wait ? "--wait" : "--watch")} needs a host to sleep and draw on; usage: {Usage}").ConfigureAwait(false);
            return 2;
        }

        return await RunScopeAsync(a, since, output, reader, cwd, env, host).ConfigureAwait(false);
    }

    /// <summary>
    /// The read of the scope and the mode it runs in: --wait and --watch repeat, --waits shows only
    /// the WAITS section, the rest is the one-shot listing.
    /// </summary>
    private static async Task<int> RunScopeAsync(StatusArgs a, TimeSpan? since, TextWriter output, StatusReader reader, string cwd,
        StatusEnvironment env, StatusHost? host)
    {
        DateTimeOffset now = reader.Clock.GetUtcNow();
        // T1: with an opencode 2 server configured, the default scope is the whole machine (every indexed run, every
        // session of the server); --wait keeps the caller's own runs (a script waits for what it launched).
        bool machine = Machine(a, env.Sources);
        StatusArgs scope = machine ? a with { All = true } : a;
        StatusScope.Listing? read = await StatusScope.ReadAsync(scope, cwd, reader, env, now, since, reap: true).ConfigureAwait(false);
        if (read is null && !a.WaitsOnly)
        {
            string message = a.Run is not null
                ? $"no run dir {TerminalText.Clean(Path.GetFullPath(a.Run, cwd), StatusText.ScopeLimit)}; usage: {Usage}"
                : NoCaller;
            await output.WriteLineAsync("lean-worker status: " + message).ConfigureAwait(false);
            return 2;
        }

        // N5: --waits needs no caller (the view is sessionctl's snapshot alone); its watch feeds on an empty scope.
        StatusScope.Listing listing = read ?? EmptyWaits();
        string? contextLineError = HeaderError(env);
        if (host is not null && (a.Wait || a.Watch))
        {
            // Every later read of --wait and --watch reaps nothing; a --waits watch falls back to the empty scope.
            async Task<StatusScope.Listing?> ReadAgainAsync()
            {
                StatusScope.Listing? later = await ReadScopeAsync(scope, cwd, reader, env, since, machine, a.WaitsOnly).ConfigureAwait(false);
                if (later is null && a.WaitsOnly)
                {
                    return EmptyWaits();
                }

                return Named(later, machine);
            }

            return await RepeatAsync(a, Named(listing, machine)!, async () => await ReadAgainAsync().ConfigureAwait(false),
                new Inputs(output, reader, env, host, contextLineError)
                {
                    Waits = machine || a.WaitsOnly,
                    WaitsOnly = a.WaitsOnly,
                }).ConfigureAwait(false);
        }

        if (a.WaitsOnly)
        {
            // N5: --waits (one-shot) shows only the WAITS section — sessionctl's snapshot alone, no run listing.
            return await WaitsOnlyAsync(a, output, env, now).ConfigureAwait(false);
        }

        listing = await UnifyAsync(Named(listing, machine)!, a, env.Sources, reader).ConfigureAwait(false);
        StatusListing.Shown shown = StatusListing.Select(listing, reader, now, a.StartedAfter);
        // N1: the waits section rides the default (machine) scope of the one-shot listing, when the snapshot exists.
        WaitsView.Section? waits = machine ? WaitsView.Read(env.Sources.StateRoot, now) : null;
        await StatusListing.PrintAsync(output, a.Json, listing, shown, now, a.Since ?? "24h", contextLineError, waits).ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// The empty scope a --waits watch feeds on (N5: no run rows, the WAITS section only).
    /// </summary>
    private static StatusScope.Listing EmptyWaits() =>
        new("waits", [], Since: null, OwnerColumn: false, Caller: null, "waits", Note: null);

    /// <summary>
    /// Every later read of --wait and --watch reaps nothing.
    /// </summary>
    private static async Task<StatusScope.Listing?> ReadScopeAsync(StatusArgs scope, string cwd, StatusReader reader, StatusEnvironment env,
        TimeSpan? since, bool machine, bool waitsOnly)
    {
        StatusScope.Listing? read = await StatusScope.ReadAsync(scope, cwd, reader, env, reader.Clock.GetUtcNow(), since, reap: false).ConfigureAwait(false);
        if (read is null && waitsOnly)
        {
            return EmptyWaits();
        }

        return Named(read, machine);
    }

    /// <summary>
    /// The --waits scope (N5): only the WAITS section, plain or as the --json document's waits array.
    /// Never triggers a tick, never delivers, never writes the store.
    /// </summary>
    private static async Task<int> WaitsOnlyAsync(StatusArgs a, TextWriter output, StatusEnvironment env, DateTimeOffset now)
    {
        WaitsView.Section? section = WaitsView.Read(env.Sources.StateRoot, now);
        string path = SessionCtl.Root(env.Sources.StateRoot) is { } root ? Path.Combine(root, SessionCtl.SnapshotName) : "no state directory is known";
        if (section is null)
        {
            // N5: a human line is a diagnostic, never stdout content — under --json the document is
            // the only stdout there is, so the line goes to the error stream.
            TextWriter sink = a.Json ? Console.Error : output;
            await sink.WriteLineAsync($"lean-worker status: no sessionctl snapshot at {TerminalText.Clean(path, StatusText.ScopeLimit)}; install or enable sessionctl").ConfigureAwait(false);
            if (!a.Json)
            {
                return 0;
            }
        }

        if (a.Json)
        {
            JsonObject doc = new()
            {
                ["schema"] = StatusText.ListSchema,
                ["generated_at"] = RunStatus.Stamp(now),
            };
            if (section is not null)
            {
                doc["waits"] = WaitsView.JsonRows(section);
            }

            await output.WriteLineAsync(doc.ToJsonString(Json.Indented)).ConfigureAwait(false);
            return 0;
        }

        await output.WriteLineAsync(section!.Header).ConfigureAwait(false);
        foreach (string line in WaitsView.PlainLines(section))
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// T1: the default scope (no --owner, --all, --here or --run) is the whole machine when an opencode 2 server is
    /// configured; --wait keeps the caller's own runs.
    /// </summary>
    internal static bool Machine(StatusArgs a, StatusSources sources) =>
        sources.ServerConfigured && !a.Wait && a.Run is null && !a.Here && !a.All && a.Owner is null;

    /// <summary>
    /// The listing of the whole-machine scope named so.
    /// </summary>
    private static StatusScope.Listing? Named(StatusScope.Listing? listing, bool machine) =>
        machine && listing is not null ? listing with { Scope = "whole machine (" + listing.Scope + ")", Name = "machine" } : listing;

    /// <summary>
    /// The header's error lines: an invalid <c>context-line.json</c> (C3) and an invalid <c>runtime.json</c>.
    /// </summary>
    private static string? HeaderError(StatusEnvironment env)
    {
        string? contextLine = env.ContextLineError() is { } reason ? ContextLineErrorLine(reason) : null;
        string? runtime = env.Sources.ConfigProblem is { } problem ? $"{RuntimeConfig.FileName} invalid: {TerminalText.Clean(problem, MessageLimit)}" : null;
        return contextLine is not null && runtime is not null ? contextLine + "; " + runtime : contextLine ?? runtime;
    }

    /// <summary>
    /// The one-shot listing as the one table (spec T1) when the other sources give one: the server read once (its rows
    /// stale when it does not answer), the wakes and records read, and merged (<see cref="StatusMerge"/>); else the
    /// listing as it is (the v1 table).
    /// </summary>
    internal static async Task<StatusScope.Listing> UnifyAsync(StatusScope.Listing listing, StatusArgs a, StatusSources sources, StatusReader reader)
    {
        if (!sources.ServerConfigured && sources.StateRoot is null)
        {
            return listing;
        }

        // #264 m12: the live runs' and the window's sessions are looked up first, within the lookups' bound.
        List<string> wanted = StatusListing.Wanted(listing, reader, reader.Clock.GetUtcNow(), a.StartedAfter);
        StatusMerge.Inputs inputs = await sources.ReadAsync(reader, wanted, CancellationToken.None).ConfigureAwait(false);
        return inputs.Unified ? StatusMerge.Merge(listing, inputs, StatusMerge.ScopeOf(a)) : listing;
    }

    /// <summary>
    /// The header's error line for an invalid <c>context-line.json</c>, cleaned for the terminal.
    /// </summary>
    internal static string ContextLineErrorLine(string reason) =>
        $"{ContextLine.FileName} invalid: {TerminalText.Clean(reason, MessageLimit)}";

    /// <summary>
    /// What --wait and --watch run with: the reader, the environment and host, the header's error
    /// line and whether the waits section rides the scope (N1: the default machine scope; --waits
    /// shows only the section).
    /// </summary>
    private sealed record Inputs(TextWriter Output, StatusReader Reader, StatusEnvironment Env, StatusHost Host, string? ContextLineError)
    {
        public bool Waits { get; init; }

        public bool WaitsOnly { get; init; }
    }

    /// <summary>
    /// --wait (StatusWait) or --watch (StatusWatch) from the first read of the scope.
    /// </summary>
    private static async Task<int> RepeatAsync(StatusArgs a, StatusScope.Listing first, Func<Task<StatusScope.Listing?>> read, Inputs inputs)
    {
        TimeSpan interval = a.Interval is { } seconds ? TimeSpan.FromSeconds(seconds) : StatusWait.DefaultInterval;
        if (a.Wait)
        {
            StatusWait.Settings wait = new(interval, a.Timeout ?? StatusWait.DefaultTimeout, a.Grace ?? StatusWait.DefaultGrace, a.StartedAfter, a.Expect, a.Any);
            return await new StatusWait(inputs.Reader, inputs.Host, inputs.Output, wait).RunAsync(first, read).ConfigureAwait(false);
        }

        StatusWatch.Settings watch = new(interval, a.StartedAfter, a.Bell, Color: string.IsNullOrEmpty(inputs.Env.Variable("NO_COLOR")))
        {
            ContextLineError = inputs.ContextLineError,
            Sources = inputs.Env.Sources,
            Scope = StatusMerge.ScopeOf(a),
            Waits = inputs.Waits,
            WaitsOnly = inputs.WaitsOnly,
        };
        return await new StatusWatch(inputs.Reader, inputs.Host, inputs.Output, watch).RunAsync(first, read).ConfigureAwait(false);
    }

    private static async Task<int> WhoamiAsync(TextWriter output, bool key, OwnerKeys.Caller caller)
    {
        if (caller.Keys.Count is 0 || caller.Key is null)
        {
            await output.WriteLineAsync("lean-worker status: " + NoCaller).ConfigureAwait(false);
            return 2;
        }

        IReadOnlyList<string> keys = key ? [caller.Key] : caller.Keys;
        foreach (string k in keys)
        {
            await output.WriteLineAsync(TerminalText.Clean(k, OwnerKeys.MaxLength)).ConfigureAwait(false);
        }

        return 0;
    }

    internal static StatusArgs Parse(string[] args) => StatusOptions.Parse(args);

    /// <summary>
    /// A duration: a whole number and a unit, s, m, h or d (e.g. 90m, 24h, 7d).
    /// </summary>
    internal static TimeSpan ParseDuration(string text) => StatusOptions.ParseDuration(text);
}
