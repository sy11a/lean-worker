// Spec T6 (plan P3-06, G10): where a v2 run's record lives. A v2 run's record directory is
// <state>/runs/<track@>/<run>/ (<state> = StatusIndex.StateRoot: LEAN_WORKER_STATE_DIR, else
// $XDG_STATE_HOME/lean-worker, else ~/.local/state/lean-worker); <track@> is the run's owner track with every '/'
// written as '@' (spec I1, D6), and the literal folder "_" for a run without a track. The worktree keeps
// .lean-worker/inbox/ only; v1 and Claude runs keep <runs-root>/runs/<run>/ (phase 5 moves them). The index pointer
// files stay directly in <state>/runs/ and name either layout (their run_dir is absolute), so the index readers list
// both; `sweep-runs` (SweepRunsCommand) removes old records of this layout only.

namespace LeanWorker;

internal static class RunRecords
{
    /// <summary>
    /// The track folder of a run without a track.
    /// </summary>
    public const string NoTrackFolder = "_";

    /// <summary>
    /// The character a track's '/' is written as on disk (spec I1).
    /// </summary>
    public const char Separator = '@';

    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Why <paramref name="track"/> cannot name a record folder, or null when it can: it must be a track name
    /// (<see cref="OwnerKeys.ValidTrack"/>: one or two parts of <c>[A-Za-z0-9._-]</c>, so no control character, no
    /// '/' inside a part, no '@'), and no part may start with '.' (no <c>.</c> or <c>..</c> part, no hidden folder),
    /// which the track rules alone allow.
    /// </summary>
    public static string? TrackProblem(string track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (!OwnerKeys.ValidTrack(track))
        {
            return "is not a track name (<repo> or <repo>/<name>, each part 1 to " +
                   $"{OwnerKeys.TrackPartLength} characters of A-Z, a-z, 0-9 and ._-)";
        }

        return track.Split('/').Any(part => part.StartsWith('.'))
            ? "has a part that starts with '.', which a run record folder cannot be named after (T6)"
            : null;
    }

    /// <summary>
    /// The record folder name of <paramref name="track"/> (null: no track, <see cref="NoTrackFolder"/>): the track with
    /// every '/' written as '@'. A track <see cref="TrackProblem"/> refuses is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    public static string TrackFolder(string? track)
    {
        if (track is null)
        {
            return NoTrackFolder;
        }

        return TrackProblem(track) is { } problem
            ? throw new LaunchException($"the owner track \"{ContextLine.Escape(track)}\" {problem}")
            : track.Replace('/', Separator);
    }

    /// <summary>
    /// The track a record folder name stands for: null for <see cref="NoTrackFolder"/>; false when
    /// <paramref name="folder"/> is no record folder name (it would not come back from <see cref="TrackFolder"/>).
    /// </summary>
    public static bool TryTrackOf(string folder, out string? track)
    {
        ArgumentNullException.ThrowIfNull(folder);
        track = null;
        if (folder is NoTrackFolder)
        {
            return true;
        }

        string candidate = folder.Replace(Separator, '/');
        if (TrackProblem(candidate) is not null)
        {
            return false;
        }

        track = candidate;
        return true;
    }

    /// <summary>
    /// The folder of the index and of the v2 records: <c>&lt;state&gt;/runs</c>.
    /// </summary>
    public static string RunsFolder(string stateRoot) => Path.Combine(stateRoot, "runs");

    /// <summary>
    /// The folder a v2 run of <paramref name="track"/> claims its run dir in: <c>&lt;state&gt;/runs/&lt;track@&gt;</c>.
    /// </summary>
    public static string TrackRuns(string stateRoot, string? track) => Path.Combine(RunsFolder(stateRoot), TrackFolder(track));

    /// <summary>
    /// <see cref="TrackRuns(Func{string, string?}, string?)"/> for this process's environment.
    /// </summary>
    public static string TrackRunsForHost(string? track) => TrackRuns(name => Environment.GetEnvironmentVariable(name), track);

    /// <summary>
    /// <see cref="TrackRuns(string, string?)"/> for the environment <paramref name="env"/> (<see cref="StatusIndex.StateRoot"/>); a
    /// <see cref="LaunchException"/> (exit 2) when no state directory is known or the track is refused. Nothing is
    /// made here.
    /// </summary>
    public static string TrackRuns(Func<string, string?> env, string? track)
    {
        ArgumentNullException.ThrowIfNull(env);
        string state = StatusIndex.StateRoot(env)
            ?? throw new LaunchException($"a v2 run's record goes under the state directory (T6), and none is known: HOME, XDG_STATE_HOME and {StatusIndex.StateDirVariable} give no absolute path");
        return TrackRuns(state, track);
    }

    /// <summary>
    /// Makes <c>&lt;state&gt;/runs</c> and its track folder <paramref name="trackRuns"/> when they are missing (mode
    /// 0700); either one that is a symbolic link is a <see cref="LaunchException"/>: a run's record is never written
    /// through a link.
    /// </summary>
    public static void Ensure(string trackRuns)
    {
        ArgumentNullException.ThrowIfNull(trackRuns);
        string runs = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(trackRuns))!;
        foreach (string folder in (string[])[runs, trackRuns])
        {
            if (StatusFile.IsLink(folder))
            {
                throw new LaunchException($"{ContextLine.Escape(folder)} is a symbolic link; a run record is not written through one (T6)");
            }

            _ = OperatingSystem.IsWindows() ? Directory.CreateDirectory(folder) : Directory.CreateDirectory(folder, FolderMode);
        }
    }
}
