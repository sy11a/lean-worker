// Spec Z61, Z64-Z67 (#326, D35): the verify pipeline's one reader. `LeanWorker verify --tier fast|full [--base <ref>]
// [--out <path>]` runs the repository's effective pipeline (Z61: the stacks' required set, the operator's additions and
// the repository's steps, less what the operator waived) and reports per step; the gate calls the fast tier after a
// worker (LaunchConfig.VerifyGate builds this verb into the gate spec) and `pr-check` the full tier before a pull
// request (Z73, slice 5). Refusals exit 2, blocking findings exit 1, otherwise 0.
//
// Tiers: the full tier runs every step of the pipeline with its preset's own argv. The fast tier runs the steps that
// admit it; a step whose entry asks `affected` runs the preset's affected-only form with the changed paths in place of
// `{files}` (Z60), and a preset the repository mapped in `verify.units` (Z64: where the stack has no affected-test tool)
// runs its argv followed by the matched units' argv pieces — nothing matched skips the step with a note. The full tier
// never narrows. The changed paths come from `--base <ref>` (git diff against the ref, plus untracked files) or, without
// one, from the work tree's uncommitted delta (`git status --porcelain`) — the same delta the launcher judges a run by
// (Z33). Without a change set (not a git work tree) nothing narrows: the steps run whole, the safe superset.
//
// A step runs as v1 runs a gate command today: one process, argv only (no shell), the user's environment (Z67's stated
// limit: building a repository runs its build scripts as the user), under the preset's named lock. The lock's file lives
// in the lean-worker config directory — machine scope for every repository, repository scope keyed by the workspace's
// identity — never under the runs root, where a file the gate's trust walks had not hashed would end the run as a trust
// violation. A v2 step that would run inside the tool-shell sandbox is Z66's measured decision (HX-Q-gate-sandboxed);
// the measurement is ahead, so the shipped presets say host and a preset decided for the sandbox refuses here until the
// measured path exists.
//
// The report (`--out`, what the gate reads): one JSON object whose `findings` array holds the blocking failures (the
// gate's count path) and whose last stdout line names it (`verify: <path>`); each step's record carries the preset's
// report kind (exit-code, trx, junit-xml, text) as shipped. v1 reads the verdict from the exit code; the richer report
// kinds name where a later slice reads findings from.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class VerifyCommand
{
    /// <summary>
    /// The last stdout line's prefix the gate's report regex reads.
    /// </summary>
    internal const string ReportLinePrefix = "verify: ";

    private const string FilesPlaceholder = "{files}";

    /// <summary>
    /// The verb: <c>verify --tier fast|full [--base &lt;ref&gt;] [--out &lt;path&gt;]</c> (Z65).
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string? tier = null;
        string? baseRef = null;
        string? outFile = null;
        ArgReader.Read(args, (arg, next) =>
        {
            switch (arg)
            {
                case "--tier":
                    {
                        tier = next();
                        return true;
                    }

                case "--base":
                    {
                        baseRef = next();
                        return true;
                    }

                case "--out":
                    {
                        outFile = next();
                        return true;
                    }

                default:
                    return false;
            }
        });
        if (tier is not ("fast" or "full"))
        {
            throw new LaunchException($"--tier is required and must be fast or full, got {(tier is null ? "nothing" : $"\"{ContextLine.Escape(tier)}\"")} (Z65)");
        }

        string root = await RepoToken.RootAsync(Directory.GetCurrentDirectory()).ConfigureAwait(false) ?? Directory.GetCurrentDirectory();
        RepoConfig config = await RepoConfig.ReadAsync(root).ConfigureAwait(false)
            ?? throw new LaunchException($"no {ContextLine.Escape(RepoConfig.PathIn(root))}: there is no pipeline to verify (a repository declares one with verify.stacks and verify.steps; Z61)");
        return await RunAsync(config, root, tier, baseRef, outFile, output).ConfigureAwait(false);
    }

    /// <summary>
    /// The run over one repository's effective pipeline, from the config a launch (or the verb) already read.
    /// </summary>
    internal static async Task<int> RunAsync(RepoConfig config, string root, string tier, string? baseRef, string? outFile, TextWriter output)
    {
        List<string> steps = [.. config.PipelineSteps()];
        if (steps.Count is 0)
        {
            throw new LaunchException($"{ContextLine.Escape(config.File)}: the effective pipeline is empty (verify.stacks and verify.steps give it its steps; Z61)");
        }

        (List<string>? changed, string changeSource) = await ChangedFilesAsync(root, baseRef).ConfigureAwait(false);
        List<string> warnings = [];
        if (changed is null)
        {
            warnings.Add("no change set (not a git work tree): nothing narrows, every step runs whole");
        }

        List<StepRecord> records = [];
        foreach (string id in steps)
        {
            StepRecord record = await RunStepAsync(config, root, id, tier, changed).ConfigureAwait(false);
            records.Add(record);
            string what = record.Outcome switch
            {
                "skipped" => $"skipped: {record.Note}",
                "pass" => $"pass (exit {Exit(record.ExitCode)})",
                _ => $"{record.Outcome} (exit {Exit(record.ExitCode)})",
            };
            await output.WriteLineAsync($"verify: {id} {what}").ConfigureAwait(false);
            if (record.Outcome is "finding" or "warning")
            {
                foreach (string line in TailLines(record.Tail, 20))
                {
                    await output.WriteLineAsync($"verify:   {line}").ConfigureAwait(false);
                }
            }
        }

        List<StepRecord> findings = [.. records.Where(r => r.Outcome is "finding")];
        warnings.AddRange(records.Where(r => r.Outcome is "warning").Select(r => $"{r.Step} warns (exit {Exit(r.ExitCode)})"));
        warnings.AddRange(records.Where(r => r.Outcome is "skipped").Select(r => $"{r.Step} skipped: {r.Note}"));
        string reportPath = await WriteReportAsync(config, root, tier, baseRef, changeSource, changed, records, findings, warnings, outFile).ConfigureAwait(false);
        foreach (string warning in warnings)
        {
            await output.WriteLineAsync($"verify: note: {warning}").ConfigureAwait(false);
        }

        string last;
        if (outFile is null)
        {
            last = findings.Count is 0 ? "verify: clean" : $"verify: {findings.Count.ToString(CultureInfo.InvariantCulture)} finding(s)";
        }
        else
        {
            last = ReportLinePrefix + reportPath;
        }

        await output.WriteLineAsync(last).ConfigureAwait(false);
        return findings.Count is 0 ? 0 : 1;
    }

    /// <summary>
    /// The changed paths the tiers narrow by (Z64): with <paramref name="baseRef"/>, the paths <c>git diff</c> names
    /// against the ref plus the untracked files; without one, the work tree's uncommitted delta. Null when git cannot
    /// say (not a work tree) and no ref was named; a named ref that git refuses is a refusal (exit 2) — a narrow that
    /// silently ran everything would lie about the fast tier. pr-check reads the same set for the review policy's
    /// class union (Z70) and its own tier (Z73); the one changed-set read of the launcher.
    /// </summary>
    internal static async Task<(List<string>? Changed, string Source)> ChangedFilesAsync(string root, string? baseRef)
    {
        Git.Result? status = await Git.RunUntranslatedResultAsync(root, "status", "--porcelain", "--untracked-files=all").ConfigureAwait(false);
        if (status is null || status.ExitCode is not 0)
        {
            if (baseRef is not null)
            {
                throw new LaunchException($"git status failed in {ContextLine.Escape(root)}: {ContextLine.Escape(GitError(status))}");
            }

            return (null, "none");
        }

        List<string> changed = StatusPaths(status.Stdout);
        string source = "uncommitted";
        if (baseRef is not null)
        {
            Git.Result? diff = await Git.RunUntranslatedResultAsync(root, "diff", "--name-only", baseRef).ConfigureAwait(false);
            if (diff is null || diff.ExitCode is not 0)
            {
                throw new LaunchException($"git diff against \"{ContextLine.Escape(baseRef)}\" failed: {ContextLine.Escape(GitError(diff))}");
            }

            changed.AddRange(diff.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            source = $"diff {baseRef} + untracked";
        }

        return ([.. changed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], source);
    }

    /// <summary>
    /// git's stderr, or the words for a git that could not run at all.
    /// </summary>
    private static string GitError(Git.Result? result) => (result?.Stderr ?? "git is not runnable").Trim();

    /// <summary>
    /// The paths of a <c>git status --porcelain</c> output: every line's path from its fourth column, a rename's old
    /// name beside its new one. Porcelain quotes paths with unusual characters; the quotes come off (the match is a
    /// narrowing, never a security boundary).
    /// </summary>
    private static List<string> StatusPaths(string stdout)
    {
        List<string> paths = [];
        // Porcelain v1 is XY + one space; the path starts at column 3, so no trimming — it would eat the path's first character.
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 4)
            {
                continue;
            }

            string path = line[3..].Replace("\\\"", "\"", StringComparison.Ordinal);
            if (path.Length >= 2 && path.StartsWith('"') && path.EndsWith('"'))
            {
                path = path[1..^1];
            }

            int rename = path.IndexOf(" -> ", StringComparison.Ordinal);
            if (rename >= 0)
            {
                paths.Add(path[..rename]);
                path = path[(rename + 4)..];
            }

            paths.Add(path);
        }

        return paths;
    }

    /// <summary>
    /// One step of the pipeline: its settings (the entry the tiers gave it), its argv for the tier (affected-only form,
    /// units narrowing or the preset's own), and its run under the named lock. A step whose tiers exclude this tier
    /// skips with a note; a preset decided for the v2 tool-shell sandbox refuses until the measured path exists (Z66).
    /// </summary>
    private static async Task<StepRecord> RunStepAsync(RepoConfig config, string root, string id, string tier, List<string>? changed)
    {
        StepSetting setting = config.Step(id);
        if (setting.Command is { } command)
        {
            // An explicit step (pinned, Z13): the repository's own argv, no lock (none is shipped for it), no sandbox
            // decision (Z66 is a preset's). Its network/host are pinned configuration, not a runtime switch.
            return await RunExplicitAsync(root, id, setting, tier, command).ConfigureAwait(false);
        }

        Preset preset = config.Presets.Find(id) ?? throw new LaunchException($"preset \"{ContextLine.Escape(id)}\" is not one verify-presets.json defines (the pipeline named it; Z61)");
        if (preset.Sandboxed)
        {
            throw new LaunchException($"preset \"{ContextLine.Escape(id)}\" is decided for the v2 tool-shell sandbox (Z66), which is not built: the measurement HX-Q-gate-sandboxed is ahead; the step runs on the host until the measurement decides it");
        }

        IReadOnlyList<string> admitted = setting.Tiers ?? preset.Tiers;
        if (!preset.Tiers.Contains(tier, StringComparer.Ordinal) || !admitted.Contains(tier, StringComparer.Ordinal))
        {
            return Skipped(id, preset, $"the step runs only in {string.Join(", ", admitted)}");
        }

        DateTimeOffset started = DateTimeOffset.Now;
        (List<string> argv, string? note) = ArgvFor(config, preset, setting, tier, changed);
        if (note is not null)
        {
            return Skipped(id, preset, note);
        }

        return await RunRecordedAsync(config, root, id, preset, argv, started).ConfigureAwait(false);
    }

    /// <summary>
    /// The run under the step's named lock (none: the run alone), its record the outcome. A start failure is a
    /// <see cref="StartFailedException"/> — the caller refuses the run (exit 2: a step that cannot start is a
    /// configuration mistake, not a finding).
    /// </summary>
    private static async Task<StepRecord> RunRecordedAsync(RepoConfig config, string root, string id, Preset preset, List<string> argv, DateTimeOffset started)
    {
        try
        {
            if (preset.Lock is null)
            {
                (int exitOnly, string tailOnly) = await RunStepProcessAsync(id, argv, root).ConfigureAwait(false);
                return RecordOf(id, preset, exitOnly, tailOnly, started);
            }

            FileStream held = await HoldAsync(config, root, preset.Lock).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable heldDisposal = held.ConfigureAwait(false);
            (int exitCode, string tail) = await RunStepProcessAsync(id, argv, root).ConfigureAwait(false);
            return RecordOf(id, preset, exitCode, tail, started);
        }
        catch (StartFailedException ex)
        {
            throw new LaunchException($"verify step \"{ContextLine.Escape(id)}\" could not start ({string.Join(' ', argv)}): {ContextLine.Escape(ex.Message)}");
        }
    }

    private static StepRecord RecordOf(string id, Preset preset, int exitCode, string tail, DateTimeOffset started) =>
        new(id, preset.Id, exitCode, preset.Failure, OutcomeOf(exitCode, preset.Failure), preset.Report, DateTimeOffset.Now - started, tail, Note: null);

    /// <summary>
    /// An explicit step's run: the repository's pinned argv, no lock, the failure the step states (blocking when it
    /// says nothing). A tier the step does not admit skips it.
    /// </summary>
    private static async Task<StepRecord> RunExplicitAsync(string root, string id, StepSetting setting, string tier, List<string> command)
    {
        if (setting.Tiers is { } tiers && !tiers.Contains(tier, StringComparer.Ordinal))
        {
            return new StepRecord(id, ExplicitKind, ExitCode: null, FailureOf(setting), "skipped", "exit-code", TimeSpan.Zero, string.Empty, $"the step runs only in {string.Join(", ", tiers)}");
        }

        DateTimeOffset started = DateTimeOffset.Now;
        try
        {
            (int exitCode, string tail) = await RunStepProcessAsync(id, [.. command], root).ConfigureAwait(false);
            return new StepRecord(id, ExplicitKind, exitCode, FailureOf(setting), OutcomeOf(exitCode, FailureOf(setting)), "exit-code", DateTimeOffset.Now - started, tail, Note: null);
        }
        catch (StartFailedException ex)
        {
            throw new LaunchException($"verify step \"{ContextLine.Escape(id)}\" could not start ({string.Join(' ', command)}): {ContextLine.Escape(ex.Message)}");
        }
    }

    private const string ExplicitKind = "explicit";

    private static string FailureOf(StepSetting setting) => setting.Failure ?? "blocking";

    /// <summary>
    /// How a step's exit code reads: a pass, a finding (a blocking failure), or a warning.
    /// </summary>
    private static string OutcomeOf(int exitCode, string failure)
    {
        if (exitCode is 0)
        {
            return "pass";
        }

        return failure is "blocking" ? "finding" : "warning";
    }

    /// <summary>
    /// A step the tier does not run, or that has nothing to narrow to: recorded, never a finding.
    /// </summary>
    private static StepRecord Skipped(string id, Preset preset, string note) =>
        new(id, preset.Id, ExitCode: null, preset.Failure, "skipped", preset.Report, TimeSpan.Zero, string.Empty, note);

    /// <summary>
    /// The argv of one preset step in <paramref name="tier"/>: the full tier runs the preset's own argv; the fast tier
    /// runs the affected-only form with the changed paths for <c>{files}</c> when the step asks it, else the units map's
    /// pieces after the preset's argv when the repository mapped this preset (Z64), else the preset's own. Without a
    /// change set nothing narrows.
    /// </summary>
    private static (List<string> Argv, string? Note) ArgvFor(RepoConfig config, Preset preset, StepSetting setting, string tier, List<string>? changed)
    {
        UnitMap? map = config.Units()?.FirstOrDefault(m => m.Preset == preset.Id);
        if (tier is "full" || (!setting.Affected && map is null) || changed is null)
        {
            return ([.. preset.Argv], null);
        }

        if (setting.Affected)
        {
            if (changed.Count is 0)
            {
                return ([], "no changed files for the affected-only form");
            }

            List<string> argv = [];
            foreach (string template in preset.AffectedArgv ?? throw new LaunchException($"preset \"{ContextLine.Escape(preset.Id)}\" has no affected-only form"))
            {
                if (template is FilesPlaceholder)
                {
                    argv.AddRange(changed);
                }
                else
                {
                    argv.Add(template);
                }
            }

            return (argv, null);
        }

        if (changed.Count is 0)
        {
            return ([], "no changed files for the units map");
        }

        List<string> pieces = [.. map!.PiecesFor(changed, static (path, glob) => WriteScope.BuildGlobRegex(glob).IsMatch(path))];
        return pieces.Count is 0
            ? ([], "no unit of the map matches the changed paths (Z64: the map narrows the fast tier only)")
            : ([.. preset.Argv, .. pieces], null);
    }

    /// <summary>
    /// The named lock of one step (Z60), held exclusively for the run: a machine-scope lock file for every repository,
    /// a repository-scope one keyed by the workspace's identity, both in the lean-worker config directory — never in
    /// the runs root, whose files the gate's trust walks hash. HeldFile waits up to two minutes, then refuses.
    /// </summary>
    private static async Task<FileStream> HoldAsync(RepoConfig config, string root, string lockName)
    {
        string scope = config.Presets.LockScope(lockName);
        string file = Path.Combine(ConfigDir.FromEnvironment().Root, "locks",
            scope is "machine" ? lockName + ".lock" : Path.Combine("repo-" + ConfigShape.Sha256(Encoding.UTF8.GetBytes(root))[..12], lockName + ".lock"));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try
        {
            return await HeldFile.OpenAsync(file, TimeProvider.System, TimeSpan.FromMinutes(2), "the verify lock", $" (the lock \"{lockName}\" of the verify pipeline, Z60)", CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new LaunchException($"the verify lock {ContextLine.Escape(file)} is still held after two minutes: another step of lock \"{ContextLine.Escape(lockName)}\" is running ({ContextLine.Escape(ex.Message)})");
        }
    }

    /// <summary>
    /// One process, argv only (no shell), the user's environment (Z67), the workspace as its directory: stdout and
    /// stderr interleaved into a bounded tail (the same shape as the gate's log). No per-step timeout: the gate's own
    /// bounds the chain's call, and a hand run's operator can stop it. A start failure is a
    /// <see cref="StartFailedException"/> (a refusal, exit 2 — a step that cannot start is a configuration mistake,
    /// not a finding).
    /// </summary>
    private static async Task<(int ExitCode, string Tail)> RunStepProcessAsync(string id, List<string> argv, string root)
    {
        const int tailChars = 16_000;
        ProcessStartInfo psi = new()
        {
            FileName = argv[0],
            WorkingDirectory = root,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        for (int i = 1; i < argv.Count; i++)
        {
            psi.ArgumentList.Add(argv[i]);
        }

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new StartFailedException(id, "the process could not be started");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or PlatformNotSupportedException)
        {
            throw new StartFailedException(id, ex.Message);
        }

        using (process)
        {
            object gate = new();
            Queue<string> lines = new();
            int total = 0;
            void Capture(string? line, string? prefix)
            {
                if (line is null)
                {
                    return;
                }

                lock (gate)
                {
                    lines.Enqueue((prefix ?? string.Empty) + line);
                    total += line.Length + 1;
                    while (total > tailChars && lines.Count > 1)
                    {
                        total -= lines.Dequeue().Length + 1;
                    }
                }
            }

            Task stdout = PumpAsync(process.StandardOutput, line => Capture(line, prefix: null));
            Task stderr = PumpAsync(process.StandardError, line => Capture(line, "[stderr] "));
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            lock (gate)
            {
                return (process.ExitCode, string.Join('\n', lines));
            }
        }
    }

    /// <summary>
    /// A verify step that could not start: the launcher refuses the run (exit 2) rather than calling it a finding.
    /// </summary>
    private sealed class StartFailedException(string step, string message) : Exception($"step {step}: {message}");

    private static async Task PumpAsync(TextReader reader, Action<string?> capture)
    {
        try
        {
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                capture(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A stream that dies with its process leaves what it wrote.
        }
    }

    private static IEnumerable<string> TailLines(string tail, int max)
    {
        List<string> lines = [.. tail.Split('\n').Where(l => l.Length > 0)];
        return lines.Count <= max ? lines : [.. lines.TakeLast(max)];
    }

    private static string Exit(int? exitCode) => exitCode?.ToString(CultureInfo.InvariantCulture) ?? "-";

    /// <summary>
    /// One step's record: the pipeline's id, the kind of step (the preset id, or <c>explicit</c> for a pinned command),
    /// how it ended, and the tail of its output.
    /// </summary>
    internal sealed record StepRecord(string Step, string Kind, int? ExitCode, string Failure, string Outcome, string? Report, TimeSpan Duration, string Tail, string? Note);

    /// <summary>
    /// The report the gate reads (and a hand run keeps when <c>--out</c> says so): the tier, the change set and its
    /// source, every step's record, the blocking failures (<c>findings</c> — the gate's count path), and the warnings
    /// and skips. Written only when <paramref name="outFile"/> names a path; the parent folder is made.
    /// </summary>
    private static async Task<string> WriteReportAsync(RepoConfig config, string root, string tier, string? baseRef, string changeSource,
        List<string>? changed, List<StepRecord> records, List<StepRecord> findings, List<string> warnings, string? outFile)
    {
        if (outFile is null)
        {
            return string.Empty;
        }

        JsonArray paths = [];
        foreach (string path in changed ?? [])
        {
            paths.Add(path);
        }

        JsonObject doc = new()
        {
            ["schema"] = 1,
            ["tier"] = tier,
            ["base"] = baseRef,
            ["repository"] = root,
            ["config_sha256"] = config.Sha256,
            ["changes"] = new JsonObject
            {
                ["source"] = changeSource,
                ["paths"] = paths,
            },
            ["steps"] = new JsonArray([.. records.Select(r => RecordNode(r))]),
            ["findings"] = new JsonArray([.. findings.Select(r => RecordNode(r))]),
            ["warnings"] = new JsonArray([.. warnings.Select(w => (JsonNode)w)]),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        await Launcher.WritePlainAsync(outFile, doc.ToJsonString(Json.Indented) + "\n").ConfigureAwait(false);
        return Path.GetFullPath(outFile);
    }

    private static JsonObject RecordNode(StepRecord r)
    {
        return new ReportRow(("step", r.Step), ("kind", r.Kind), ("outcome", r.Outcome), ("exit_code", r.ExitCode), ("failure", r.Failure), ("report", r.Report),
            ("duration_ms", (long)r.Duration.TotalMilliseconds), ("note", r.Note), ("tail", r.Tail.Length is 0 ? null : r.Tail)).Build();
    }
}
