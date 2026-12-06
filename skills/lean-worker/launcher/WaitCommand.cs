// `lw wait` (docs/spec/lw-runs-waits.md, section 2, A1-A4): registers one wait record for the
// calling session in the store's waits/ folder and exits at once — it never blocks, never polls,
// never sleeps; the model reads the one line and ends its turn (K6), the wake arrives later as a
// delivered message (A5 is the fabric's contract: the tick for an opencode owner, the Stop-hook
// sender for a Claude one). Exit 0 waiting, 2 refused with the reason on stderr.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class WaitCommand
{
    public const string Usage = "wait [--for <unit>] [--deadline <dur>] [--note <text>] [--owner-track <o>]";

    /// <summary>
    /// The verb with its inputs: the clock, the environment and the repository-name lookup (lookups,
    /// so a test drives the track chain; the repository name may be left out). The process's own is
    /// <see cref="Host.For"/>.
    /// </summary>
    internal sealed record Host(TimeProvider Clock, Func<string, string?> Env, string Cwd, Func<string, Task<string?>>? RepositoryName = null)
    {
        public static Host For()
        {
            return new Host(TimeProvider.System, name => Environment.GetEnvironmentVariable(name), Directory.GetCurrentDirectory(),
                async dir => await Git.RepositoryNameAsync(dir).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// The parsed arguments.
    /// </summary>
    internal sealed record Args(string? For, TimeSpan? Deadline, string? Note, string? OwnerTrack);

    /// <summary>
    /// The verb's work (A1-A4): builds the verb's host — the clock, the environment and the caller's
    /// directory — then gives the pipeline that registers the wait and returns the one stdout line
    /// (A4).
    /// </summary>
    internal static Func<Task<string>> Work(string[] args)
    {
        Host host = Host.For();
        return async () => await RegisterAsync(args, host, Console.Error).ConfigureAwait(false);
    }

    /// <summary>
    /// The verb's pipeline (A1-A4): registers the wait record, then gives the one stdout line (A4)
    /// — 0 waiting, 2 refused with the reason on <paramref name="errors"/>.
    /// </summary>
    private static async Task<string> RegisterAsync(string[] args, Host host, TextWriter errors)
    {
        Args a = Parse(args);

        // A1: the owner track per the I5 chain; none is a refusal — an unresolvable address is the lost-wake defect by
        // construction (S4), so lw wait never registers a wake it cannot address.
        string owner = (await OwnerKeys.TrackAtLaunchAsync(option: a.OwnerTrack, ownerOption: null, host.Cwd, OwnerKeys.EnvOf(host.Env),
            host.RepositoryName, errors, required: true).ConfigureAwait(false)) ?? throw new LaunchException(OwnerKeys.NoTrackRefusal);
        DateTimeOffset now = host.Clock.GetUtcNow();

        // U5's store rules, in lw run's order: the folders this verb needs — waits/ always, launches/ when --for names
        // a unit — then the store's config.
        string root = SessionCtl.RequireRoot(host.Env);
        string? unit = a.For;
        SessionCtl.CheckStore(root, unit is null ? [SessionCtl.WaitsName] : [SessionCtl.WaitsName, SessionCtl.LaunchesName]);
        TimeSpan waitsDefault = SessionCtl.LoadWaitsDefault(root, errors);

        string waitId = NewWaitId(host.Clock.GetLocalNow());
        DateTimeOffset deadline = DeadlineOf(a, root, unit, waitsDefault, now);
        string wakeId = unit is { } u ? "unit:" + u : WakeIdOf(owner, waitId);
        JsonObject record = new()
        {
            ["schema"] = 1,
            ["waitId"] = waitId,
            ["track"] = owner,
            ["owner"] = owner,
            ["unit"] = unit,
            ["wakeId"] = wakeId,
        };
        SessionCtl.AddRecordTail(record, deadline, a.Note, now);
        record["state"] = "waiting";
        string folder = Path.Combine(root, SessionCtl.WaitsName);
        if (!SessionCtl.WriteNew(folder, waitId + ".json", record))
        {
            throw new LaunchException($"the wait name {waitId} is taken in {folder}; try again");
        }

        // A4: one line on stdout; the model reads it and ends its turn. Nothing here blocks, polls or sleeps.
        return $"waiting {waitId} until {RunStatus.Stamp(deadline)} (wake {wakeId}); end your turn";
    }

    /// <summary>
    /// A3: --deadline overrides; without it the stamped deadline of the --for unit, else the store's
    /// waits default counted from now. A2 holds whatever the source: a --for unit must have a launch
    /// stamp, so the stamp is read even when --deadline gives the value. The deadline is a
    /// declaration, never a timeout (0.4).
    /// </summary>
    private static DateTimeOffset DeadlineOf(Args a, string root, string? unit, TimeSpan waitsDefault, DateTimeOffset now)
    {
        if (unit is null)
        {
            return now + (a.Deadline ?? waitsDefault);
        }

        DateTimeOffset stamped = StampedDeadline(root, unit);
        return a.Deadline is { } given ? now + given : stamped;
    }

    /// <summary>
    /// The arguments of the verb (A1).
    /// </summary>
    internal static Args Parse(string[] args)
    {
        string? @for = null;
        TimeSpan? deadline = null;
        string? note = null;
        string? ownerTrack = null;
        ArgReader.Read(args, (arg, next) =>
        {
            switch (arg)
            {
                case "--for":
                    {
                        @for = CheckUnit(next());
                        return true;
                    }

                case "--deadline":
                    {
                        deadline = StatusOptions.ParseDuration(next(), "--deadline");
                        return true;
                    }

                case "--note":
                    {
                        note = next();
                        return true;
                    }

                case "--owner-track":
                    {
                        ownerTrack = next();
                        return true;
                    }

                default:
                    return false;
            }
        });
        if (ownerTrack is { } track && !OwnerKeys.ValidTrack(track))
        {
            throw new LaunchException($"--owner-track needs a track <repo> or <repo>/<name>, each part 1 to {OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._-");
        }

        return new Args(@for, deadline, note, ownerTrack);
    }

    /// <summary>
    /// A unit name as `--for` may hold it: 1 to 255 characters of systemd's unit-name alphabet ending in .service
    /// (the name `lw run` stamps, U3); the check keeps the stamp lookup inside the launches folder.
    /// </summary>
    internal static string CheckUnit(string unit)
    {
        if (unit.Length is > 8 and <= 255 && unit.EndsWith(".service", StringComparison.Ordinal) && unit.All(c => RunCommand.InUnitAlphabet(c)))
        {
            return unit;
        }

        throw new LaunchException($"--for needs a unit name like lw-<track@>.<run>.service, not '{ContextLine.Escape(unit)}'");
    }

    /// <summary>
    /// The launch stamp of <paramref name="unit"/> (A2: no stamp, no edge, no promise — tier 1 wakes
    /// only house work) and its deadline (A3). A link at the stamp's path, a stamp that is not a
    /// regular file, or one without a readable deadline is a refusal.
    /// </summary>
    private static DateTimeOffset StampedDeadline(string root, string unit)
    {
        string path = Path.Combine(root, SessionCtl.LaunchesName, unit + ".json");
        if (StatusFile.IsLink(path))
        {
            throw new LaunchException($"{path} is a link; a launch stamp must be a regular file (O1's no-links rule)");
        }

        if (!File.Exists(path))
        {
            throw new LaunchException($"{unit} has no launch stamp ({path}); a wait wakes a unit's end only when lw run stamped it (A2); run lw run first");
        }

        try
        {
            JsonObject stamp = ContextLine.Document(ContextLine.Read(path, optional: false) ?? string.Empty, path);
            return Json.Str(stamp, "deadline") is { } deadline
                   && DateTimeOffset.TryParse(deadline, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTimeOffset at)
                ? at
                : throw new LaunchException($"the launch stamp of {unit} names no readable deadline (RFC 3339 UTC expected)");
        }
        catch (LaunchException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                  or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            throw new LaunchException($"the launch stamp of {unit} cannot be read: {TerminalText.Clean(ex.Message, 200)}");
        }
    }

    /// <summary>
    /// The wait id (A2): w, the local-time stamp of the second and four hex digits, the run-id style.
    /// </summary>
    internal static string NewWaitId(DateTimeOffset localNow) => SessionCtl.RecordId('w', localNow);

    /// <summary>
    /// The wake id of a timed wait (A2): msg_lw and the first 24 hex digits of SHA-256 of
    /// &lt;track&gt;/wait/&lt;waitId&gt; — stable across every tick retry (S1's dedupe).
    /// </summary>
    internal static string WakeIdOf(string track, string waitId)
    {
        byte[] hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{track}/wait/{waitId}"));
        return "msg_lw" + Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
