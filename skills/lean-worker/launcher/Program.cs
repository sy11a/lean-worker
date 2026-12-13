// LeanWorker: runs one well-scoped task in a separate, minimal-context worker process (Claude Code `claude -p`
// or opencode `opencode run`) and prints a compact report with token usage and cost.
//
// Settings resolve in this order: command-line option > profile in <runs-root>/profiles.json > built-in default.
// Project notes (<runs-root>/project.md) are given to every worker unless --no-project-notes;
// a per-task --system file is appended after them.
//
// Spend is metered live from the worker's stream with the price book (prices.json). Once the context fill reaches the
// model's line (context-line.json, spec W1) a pre-tool hook blocks every tool call, so the worker's last message is a
// handoff; at the budget the launcher stops the worker.
//
// Exit codes (spec W6, RunEnd): 0 = worker finished without error (or a gate chain ended clean), 1 = every failed end
// (an error, truncated, budget-exceeded, no-usage, out-of-scope, ...),
// 2 = launcher failed or the launch was refused, 3 = worker wrapped up at the line and left a handoff (continue with
// --continue-from <run>), 4 = a gate chain ended stuck, 5 = a gate chain ended in an error,
// 8 = the opencode 2 server does not answer (or refuses the password, or gives no version), 9 = its version is not
// accepted (opencode-versions.json).

namespace LeanWorker;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            return args.FirstOrDefault() switch
            {
                // The orchestrator's SessionStart hook (spec T5) never fails its session: always 0 (A3).
                "hook" when args is [_, "session-start", ..] => await SessionStartHook.RunAsync(args[2..], SessionStartHook.ForHost()).ConfigureAwait(false),
                "hook" => Commands.Hook(args[1..]),
                "quota" => Commands.Quota(args[1..]),
                "cost" => Commands.Cost(args[1..]),
                "stats" => Commands.Stats(args[1..]),
                "profiles" => Commands.Profiles(args[1..]),
                "prices" => Commands.Prices(args[1..]),
                "context-line" => Commands.ContextLineCommand(args[1..]),
                "status" => await StatusCommand.RunAsync(args[1..], Console.Out, StatusReader.Host(), Directory.GetCurrentDirectory(), StatusEnvironment.Host(),
                    StatusHost.For(TimeProvider.System)).ConfigureAwait(false),
                // `lw run` and `lw wait` (docs/spec/lw-runs-waits.md, U1, A1) join the verb switch beside `status`
                // through Commands, which carries the rest of the non-launch verbs.
                "run" or "wait" => await Commands.SessionVerbAsync(args[0], args[1..]).ConfigureAwait(false),
                "sweep-worktrees" => await WorktreeSweep.RunAsync(args[1..]).ConfigureAwait(false),
                "sweep-runs" => SweepRunsCommand.Run(args[1..], Console.Out, Console.Error),
                "repo" => await ConfigCommand.RepoAsync(args[1..], Console.Out).ConfigureAwait(false),
                "config" when args is [_, "check", ..] => await ConfigCommand.CheckAsync(args[1..], Console.Out).ConfigureAwait(false),
                // The verify pipeline's one reader (Z65): the gate's fast tier and pr-check's full tier both call this.
                "verify" => await VerifyCommand.RunAsync(args[1..], Console.Out).ConfigureAwait(false),
                // The review policy's pre-CI check (Z73), dispatched through Commands like the other read verbs.
                "pr-check" => await Commands.PrCheckAsync(args[1..]).ConfigureAwait(false),
                // The backlog source's only door (Z20): `backlog next|show|file|link` over the seam, dispatched
                // like run and wait, so a launch's option parser never sees the verb (a `--task <file>` launch
                // does not pass this door and is not refused).
                "backlog" when args is [_, var verb, .. var rest] => await Commands.SourceDoorAsync(verb, rest).ConfigureAwait(false),
                "opencode2" => await Opencode2Command.RunAsync(args[1..], Console.Out, Console.Error).ConfigureAwait(false),
                _ => await Launcher.RunAsync(Options.Parse(args)).ConfigureAwait(false),
            };
        }
        catch (LaunchRefusedException ex)
        {
            // Spec S4, V1, W6 (plan G19): the server checks of a v2 launch exit with their own code, 8 or 9; the reason
            // goes to the error stream, the spec's fixed text to the result stream.
            await Console.Out.WriteLineAsync($"LEAN-WORKER LAUNCH FAILED: {ex.Message}").ConfigureAwait(false);
            if (ex.Detail is { } detail)
            {
                await Console.Error.WriteLineAsync($"lean-worker: {detail}").ConfigureAwait(false);
            }

            return ex.ExitCode;
        }
        catch (Exception ex) when (IsLaunchFailure(ex))
        {
            await Console.Out.WriteLineAsync($"LEAN-WORKER LAUNCH FAILED: {ex.Message}").ConfigureAwait(false);
            return LaunchFailedExitCode;
        }
    }

    /// <summary>
    /// The exit code of a launch Main reports as failed (LEAN-WORKER LAUNCH FAILED).
    /// </summary>
    internal const int LaunchFailedExitCode = 2;

    /// <summary>
    /// The exit code of an exception Main does not catch: the runtime aborts the process (SIGABRT, 128 + 6).
    /// </summary>
    internal const int UnhandledExitCode = 134;

    /// <summary>
    /// The exceptions Main reports as a failed launch (exit <see cref="LaunchFailedExitCode"/>).
    /// </summary>
    internal static bool IsLaunchFailure(Exception ex)
    {
        return ex is LaunchException or System.Text.Json.JsonException or FormatException or OverflowException
            or IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception;
    }

    /// <summary>
    /// The exit code the launcher ends with when <paramref name="ex"/> leaves <see cref="Launcher.RunAsync"/>: a refused
    /// server check's own (8, 9), <see cref="LaunchFailedExitCode"/> for a failed launch, else
    /// <see cref="UnhandledExitCode"/>. The wake of a chain that died says it (review P3-09 M3).
    /// </summary>
    internal static int ExitCodeOf(Exception ex)
    {
        return ex switch
        {
            LaunchRefusedException refused => refused.ExitCode,
            _ when IsLaunchFailure(ex) => LaunchFailedExitCode,
            _ => UnhandledExitCode,
        };
    }
}