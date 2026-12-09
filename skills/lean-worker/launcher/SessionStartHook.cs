// `LeanWorker hook session-start [--track <t>]` (spec T5, I2, I3 Claude side, I5; plan P3-11, G8; issue #268): the Claude
// Code SessionStart hook. It records the session as its track's orchestrator, <state>/orchestrators/<track@>.json =
// {schema: 1, track, sessionId, pid, transcriptPath, startedAt, startTicks, bootId}, which `status` shows as a row
// (ClaudeRecordSource) and `opencode2 orchestrator` honours in I3.
//
// A SessionStart hook cannot block the session (A3), so it never fails it: every error is one line on stderr and the
// exit code is 0. Its input is untrusted (SessionStartInput: bounded, strict JSON, each field checked on its own).
//
//   - Track (I2): --track, else LEAN_WORKER_TRACK, else the repository name of the hook's cwd
//     (OrchestratorCommand.DefaultTrackAsync, the opencode side's rule). Not a track (I1), not one a record file can be
//     named after (RunRecords.TrackProblem), or no git repository: no record.
//   - pid: the Claude Code process, not this hook's shell (ClaudeAncestor); none found: no record. Off Linux: no record
//     (the reader could not tell its pid from a reused one). startTicks is that pid's /proc/<pid>/stat starttime, bootId
//     the current boot id: the reader compares both directly (#268).
//   - I3 (G8), under an exclusive lock on <state>/orchestrators/<track@>.lock (OrchestratorFiles), the lock
//     `opencode2 orchestrator` takes around its own I3 check and session create (#273): an existing record of the same
//     session (a resume, clear or compact fires the hook again), or one whose pid is not live by the reader's rule
//     (ClaudeRecordSource.Check: lost, or a regular file whose content was read and holds no usable record), is
//     replaced; a running record of another session, a whole record of the track whose pid cannot be checked (stale,
//     #354: it may be live), a record file whose content could not be read or that is no regular file with one link (a
//     FIFO, a folder; #354: its content is unknown), a record that reads as not there but is not provably gone (#366:
//     a failed stat is no gone answer, the content was never read), or a live opencode
//     orchestrator session of the track (TrackSessions, only when a v2 server is configured, bounded to OpencodeWait and
//     asked under the lock; #388: a server that does not answer within that bound — or cannot be checked at all —
//     refuses, so no record is written: fail closed, the check is the last route to two orchestrators on one track),
//     takes the track. The lock is waited for up to OrchestratorFiles.LockWait; not had, the session is told in its context that
//     it is not recorded, and nothing is written. The lock covers the server check, the reads, the removals and the
//     writes; it is one flock, released by the kernel when its holder dies.
//     A refused session gets no record: the refusal goes into its context (hookSpecificOutput.additionalContext) and to
//     stderr, <track@>+taken.<8 hex of SHA-256 of its session id>.json (the record's fields plus takenBy; #352: the "+"
//     is no track character, so the name is no track's record) makes it a marked row, and `unset LEAN_WORKER_TRACK` is
//     appended to CLAUDE_ENV_FILE (#353: an earlier start of it may have exported the track); a refusal by opencode also
//     removes the session's own earlier record (#272). Every run removes the track's +taken. files and those of the old
//     name <track@>.taken.<8 hex>.json (regular files with one link) whose pid is not live or that are unparseable
//     (#271), and this session's own old-name file; the new holder's own goes too.
//   - Files (OrchestratorFiles): the folder 0700, every file 0600, written atomically, never through a link.
//   - I5: with the record written and CLAUDE_ENV_FILE set, `export LEAN_WORKER_TRACK=<track>` is appended to that file
//     (the track is I1-valid, so it needs no quoting; never through a link), so the session's worker launches carry it.
// The v2 server's password is read only by StatusSources.ConnectApiAsync; it never reaches argv, output or a note (a
// failure is shown by ServerSource.Problem's fixed texts).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class SessionStartHook
{
    public const string Usage = "usage: LeanWorker hook session-start [--track <repo>[/<name>]]";

    public const string EnvFileVariable = "CLAUDE_ENV_FILE";

    /// <summary>
    /// The advice of a refusal by a live holder (<see cref="RefusalOf"/>).
    /// </summary>
    private const string EndIt = "end it or start it with another track";

    /// <summary>
    /// The advice of a refusal by a whole record whose pid cannot be checked (<see cref="RefusalOf"/>, #354): the
    /// record names the session to check.
    /// </summary>
    private const string RemoveIt = "if that session is gone, remove the file and start this session again, or start it with another track";

    /// <summary>
    /// The advice of a refusal by a record entry whose content is unknown and that no session names (<see
    /// cref="RefusalOf"/>, #354, #366): a folder, a FIFO, a device, a second hard link, or a read that answered
    /// nothing — whether a session stands behind it cannot be told here, so the entry is checked and removed by hand.
    /// </summary>
    private const string CheckIt = "check the entry by hand, remove it when no live session holds the track, then start this session again, or start it with another track";

    /// <summary>
    /// How long the opencode 2 check (I3) may take; it runs under the track's lock, so it is also the longest another
    /// hook of the track waits for it.
    /// </summary>
    public static readonly TimeSpan OpencodeWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// What the hook takes from its host, the seam of a test: stdin, stdout, stderr, the environment (the state directory,
    /// LEAN_WORKER_TRACK, CLAUDE_ENV_FILE), /proc (the pid walk and the boot id), its own pid and the clock; the opencode 2
    /// check (null: no v2 server is configured; else the live orchestrator session ids of a track), the I2 repository
    /// rule, and whether this is Linux.
    /// </summary>
    internal sealed record Host(Stream Input, TextWriter Output, TextWriter Error, Func<string, string?> Env, ProcFs Proc, int SelfPid, TimeProvider Clock)
    {
        public Func<string, CancellationToken, Task<IReadOnlyList<string>>>? Opencode { get; init; }

        public Func<string, Task<string>> RepositoryTrack { get; init; } = async dir => await OrchestratorCommand.DefaultTrackAsync(dir).ConfigureAwait(false);

        public bool Linux { get; init; } = OperatingSystem.IsLinux();
    }

    /// <summary>
    /// What one run decided: the track, the files, the record and the boot id it compares with.
    /// </summary>
    private sealed record Plan(SessionStartInput Input, string Track, string Folder, string RecordFile, JsonObject Record, string Boot);

    /// <summary>
    /// This process's host; runtime.json is read here only to know whether a v2 server is configured.
    /// </summary>
    public static Host ForHost()
    {
        return new Host(Console.OpenStandardInput(), Console.Out, Console.Error, name => Environment.GetEnvironmentVariable(name), ProcFs.Host,
            Environment.ProcessId, TimeProvider.System)
        {
            Opencode = OpencodeForHost(),
        };
    }

    private static Func<string, CancellationToken, Task<IReadOnlyList<string>>>? OpencodeForHost()
    {
        RuntimeConfig config;
        try
        {
            config = RuntimeConfig.FromEnvironment();
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            string problem = TerminalText.Clean(ex.Message, 300);
            return (_, _) => throw new LaunchException("runtime.json cannot be read: " + problem);
        }

        if (config.Opencode2 is not { } server)
        {
            return null;
        }

        return async (track, token) =>
        {
            using Opencode2Api api = await StatusSources.ConnectApiAsync(server, token).ConfigureAwait(false);
            TrackSessions sessions = await TrackSessions.FindAsync(api, track, token).ConfigureAwait(false);
            return [.. sessions.Live(SessionMeta.Orchestrator).Select(s => s.Info.Id)];
        };
    }

    /// <summary>
    /// Runs the hook with <paramref name="args"/> (after <c>session-start</c>). Always 0 (A3).
    /// </summary>
    public static async Task<int> RunAsync(string[] args, Host host)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(host);
        List<string> context = [];
        try
        {
            Plan plan = await PlanAsync(args, host).ConfigureAwait(false);
            OrchestratorFiles.EnsureFolder(plan.Folder);
            // The track's lock (#273), held exclusively, shared with `opencode2 orchestrator`; another holder is waited for
            // up to LockWait, then this run writes nothing and tells the session so (a refusal, never a run without it).
            FileStream held = await LockAsync(host, plan, context).ConfigureAwait(false);
            await using (held.ConfigureAwait(false))
            {
                // Under the lock, so an opencode start cannot create its session between this check and the record
                // (#273); bounded to OpencodeWait, so another hook of the track waits at most that long for it.
                string? opencodeHolder = await OpencodeHolderAsync(host, plan.Track, context).ConfigureAwait(false);
                Decide(host, plan, opencodeHolder, context);
            }
        }
        catch (Exception ex) when (ex is LaunchException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or InvalidOperationException or System.Text.Json.JsonException)
        {
            Note(host, ex is LaunchException ? ex.Message : "no record written: " + ex.Message);
        }

        if (context.Count > 0)
        {
            await host.Output.WriteLineAsync(new JsonObject
            {
                ["hookSpecificOutput"] = new JsonObject
                {
                    ["hookEventName"] = "SessionStart",
                    ["additionalContext"] = string.Join('\n', context),
                },
            }.ToJsonString()).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// The budget of the hook's record reads: a file that blocks (a FIFO put there) costs at most 2 s, then reads as not read (#354: the session is refused).
    /// </summary>
    private static ReadBudget NewBudget() => new(TimeSpan.FromSeconds(2), ReadBudget.DefaultFloor);

    private static void Note(Host host, string text) => host.Error.WriteLine("lean-worker hook session-start: " + TerminalText.Clean(text, 1000));

    /// <summary>
    /// The track's lock (<see cref="OrchestratorFiles.LockPath"/>), waited for up to <see cref="OrchestratorFiles.LockWait"/>
    /// on the host's clock. Not had (held past the wait, or a link or other entry at its path): the session is told in its
    /// context that it is not recorded, and the <see cref="IOException"/> goes on (one stderr line, no record).
    /// </summary>
    private static async Task<FileStream> LockAsync(Host host, Plan plan, List<string> context)
    {
        try
        {
            return await HeldFile.OpenAsync(OrchestratorFiles.LockPath(plan.Folder, plan.Track), host.Clock, OrchestratorFiles.LockWait,
                OrchestratorFiles.What, OrchestratorFiles.Rule, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Add($"lean-worker: the lock of track {plan.Track} could not be had, so the track was not checked for another orchestrator and this session is not recorded as its orchestrator");
            throw;
        }
    }

    /// <summary>
    /// The input, the track, the files and the record to write; a <see cref="LaunchException"/> when there is to be none.
    /// </summary>
    private static async Task<Plan> PlanAsync(string[] args, Host host)
    {
        string? trackOption = Parse(args);
        if (!host.Linux)
        {
            throw new LaunchException("no record off Linux (its pid could not be told from a reused one)");
        }

        SessionStartInput input = SessionStartInput.Read(host.Input, warning => Note(host, warning));
        string track = await TrackAsync(trackOption, input, host).ConfigureAwait(false);
        string state = StatusIndex.StateRoot(host.Env)
            ?? throw new LaunchException($"no record: no state directory is known (HOME, XDG_STATE_HOME and {StatusIndex.StateDirVariable} give no absolute path)");
        string recordFile = ClaudeRecordSource.RecordPath(state, track)
            ?? throw new LaunchException($"no record: the track \"{track}\" {RunRecords.TrackProblem(track)}");
        (int pid, ProcStat stat) = ClaudeAncestor.Of(host.Proc, host.SelfPid)
            ?? throw new LaunchException($"no record: no Claude Code process found among this hook's first {ClaudeAncestor.MaxHops} ancestors");
        string boot = host.Proc.BootId() is { Length: <= ClaudeRecordSource.MaxBootId } b && SessionStartInput.PlainId(b)
            ? b
            : throw new LaunchException("no record: the boot id cannot be read");
        JsonObject record = new()
        {
            ["schema"] = 1,
            ["track"] = track,
            ["sessionId"] = input.SessionId,
            ["pid"] = pid,
            ["transcriptPath"] = input.TranscriptPath,
            ["startedAt"] = RunStatus.Stamp(host.Clock.GetUtcNow()),
            ["startTicks"] = stat.StartTicks,
            ["bootId"] = boot,
        };
        return new Plan(input, track, Path.GetDirectoryName(recordFile)!, recordFile, record, boot);
    }

    /// <summary>
    /// I3 under the track's lock: the record written, or the refusal and the <c>.taken.</c> file.
    /// </summary>
    private static void Decide(Host host, Plan plan, string? opencodeHolder, List<string> context)
    {
        OrchestratorFiles.RefuseLink(plan.RecordFile);
        ClaudeRecordSource.Record? existing = StatusFile.Exists(plan.RecordFile) is false
            ? null
            : ClaudeRecordSource.ReadFile(plan.RecordFile, host.Proc, plan.Boot, NewBudget());
        string? refusal = RefusalOf(plan, existing, opencodeHolder);
        string own = OrchestratorFiles.TakenPath(plan.Folder, plan.Track, plan.Input.SessionId);
        RemoveDeadTaken(host, plan, refusal is null ? own : null);
        if (refusal is not null)
        {
            context.Add(refusal);
            Note(host, refusal);
            OrchestratorFiles.WriteAtomic(plan.Folder, own, plan.Record);
            // #353: an earlier start of this session may have held the track and exported it; a later line of the env
            // file wins, so the session's worker launches no longer carry the track.
            AppendEnvFile(host, $"unset {OwnerKeys.TrackVariable}\n", "unset not added");
            // #272: the session's own earlier record (an earlier start of it held the track; a resume, clear or compact
            // fires the hook again after an opencode orchestrator took it) goes, so the track never shows two
            // orchestrators. Only a refusal by opencode can meet it: a Claude holder is another session's record, in
            // that same file.
            if (existing is not null && string.Equals(existing.SessionId, plan.Input.SessionId, StringComparison.Ordinal))
            {
                try
                {
                    _ = RemoveRegular(plan.RecordFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The .taken. file is already written: the line says so, and what was not removed.
                    throw new LaunchException($"{own} was written, but this session's earlier record {plan.RecordFile} could not be removed: {ex.Message}");
                }
            }

            return;
        }

        OrchestratorFiles.WriteAtomic(plan.Folder, plan.RecordFile, plan.Record);
        Note(host, string.Create(CultureInfo.InvariantCulture,
            $"track {plan.Track}: this session ({plan.Input.SessionId}, pid {plan.Record["pid"]?.GetValue<int>()}, {plan.Input.Source ?? "start"}) is its orchestrator"));
        AppendEnvFile(host, $"export {OwnerKeys.TrackVariable}={plan.Track}\n", "not added");
    }

    /// <summary>
    /// I3: the refusal of this session (its <c>takenBy</c> set in the plan's record), or null when it takes the track:
    /// the record of another session at the track's path (<see cref="RecordRefusal"/>: #354, #366), or a live opencode
    /// orchestrator session.
    /// </summary>
    private static string? RefusalOf(Plan plan, ClaudeRecordSource.Record? existing, string? opencodeHolder)
    {
        if (existing is not null && !string.Equals(existing.SessionId, plan.Input.SessionId, StringComparison.Ordinal)
            && RecordRefusal(plan, existing) is { } refusal)
        {
            return refusal;
        }

        return opencodeHolder is null
            ? null
            : Refused(plan, opencodeHolder, $"already has a live orchestrator (opencode session {opencodeHolder})", EndIt);
    }

    /// <summary>
    /// The refusal by the record of another session at the track's path, or null when it names no holder and the hook
    /// may replace it: a running record, a whole record whose pid cannot be checked (#354), a record file whose
    /// content did not come or that is no regular file with one link (<see cref="UnreadableRefusal"/>, #354), or a
    /// record that reads as not there but is not provably gone (<see cref="GoneRefusal"/>, #366).
    /// </summary>
    private static string? RecordRefusal(Plan plan, ClaudeRecordSource.Record existing)
    {
        string holder = existing.SessionId ?? "unknown";
        if (existing is { State: StatusStates.Running, TakenBy: null })
        {
            return Refused(plan, holder, string.Create(CultureInfo.InvariantCulture,
                $"already has a live orchestrator (Claude session {existing.SessionId ?? "(unknown)"}, pid {existing.Pid})"), EndIt);
        }

        // #354: a whole record of this track whose pid cannot be checked (stale) may be a live holder: it takes the
        // track (fails closed), as it refuses `opencode2 orchestrator`.
        if (Unjudged(existing, plan.Track))
        {
            return Refused(plan, holder, string.Create(CultureInfo.InvariantCulture,
                $"has an orchestrator record that cannot be judged ({plan.RecordFile}: {existing.Problem ?? "its state cannot be told"}; Claude session {existing.SessionId ?? "(unknown)"}, pid {existing.Pid})"), RemoveIt);
        }

        return UnreadableRefusal(plan, existing, holder) ?? GoneRefusal(plan, existing, holder);
    }

    /// <summary>
    /// #354, #366: the refusal by a record file whose content did not come (no access, an I/O error, no answer in
    /// time, changed while read, a link or a folder in its place), or that was read and is no record but is no regular
    /// file with one link (a FIFO, a device, a second hard link): a live holder's record may sit behind any of these
    /// shapes, and the refusal names the shape (<see cref="ShapeOf"/>). Null when the entry is a single-link regular
    /// file whose content was read and is no record (Unparseable): it names no holder and is replaced, so one damaged
    /// file does not block every later session.
    /// </summary>
    private static string? UnreadableRefusal(Plan plan, ClaudeRecordSource.Record existing, string holder)
    {
        if (!existing.ReadFailed && (!existing.Unparseable || RegularFile(plan.RecordFile)))
        {
            return null;
        }

        string problem = existing.Problem ?? (existing.ReadFailed ? "the record cannot be read" : "it is not a regular file with one link");
        return Refused(plan, holder, $"has an orchestrator record file {ShapeOf(existing)} ({plan.RecordFile}: {problem})", CheckIt);
    }

    /// <summary>
    /// The shape of the record file behind <see cref="UnreadableRefusal"/>'s refusal, as the read and the entry check
    /// saw it: the content did not come (or is over the read limit) and cannot be read; a length-less entry is empty
    /// or not a regular file (a FIFO, a device); content that came while the entry is no single-link regular file was
    /// read, and the shape is what differs.
    /// </summary>
    private static string ShapeOf(ClaudeRecordSource.Record existing)
    {
        if (existing.ReadFailed || existing.Problem is "the record " + StatusFile.LargeProblem)
        {
            return "that cannot be read";
        }

        return existing.Problem is "the record " + StatusFile.EmptyProblem
            ? "that is empty or not a regular file"
            : "that was read, but is not a regular file with one link";
    }

    /// <summary>
    /// #366: the refusal by a record that reads as not there (no pid, not unparseable, not read-failed) but is not
    /// provably gone: that answer is <c>FileInfo.Exists</c>, false for every failed stat (EIO, ESTALE), so between the
    /// hook's own check and the read's lstat the entry may only have pretended to vanish, and the hook would replace a
    /// record it never read. The reader's own recheck (ClaudeRecordSource.TrackHolder): gone only when a real stat
    /// answers no; a yes or an unanswered stat refuses, for the content was never read. Null when the path provably
    /// names nothing: the hook may replace.
    /// </summary>
    private static string? GoneRefusal(Plan plan, ClaudeRecordSource.Record existing, string holder)
    {
        if (existing.Pid is not null || existing.Unparseable || existing.ReadFailed || StatusFile.Exists(plan.RecordFile) is false)
        {
            return null;
        }

        return Refused(plan, holder, $"has an orchestrator record file that read as not there but is not provably gone ({plan.RecordFile}: {existing.Problem ?? "the record is not there"}; its content was never read)", CheckIt);
    }

    /// <summary>
    /// The refusal sentence of <see cref="RefusalOf"/>: the plan's record's <c>takenBy</c> set to <paramref name="holder"/>,
    /// and "track &lt;track&gt; <paramref name="what"/>; this session is not that track's orchestrator: <paramref name="advice"/>".
    /// </summary>
    private static string Refused(Plan plan, string holder, string what, string advice)
    {
        plan.Record["takenBy"] = holder;
        return $"track {plan.Track} {what}; this session is not that track's orchestrator: {advice}";
    }

    /// <summary>
    /// #354: whether <paramref name="existing"/> is a whole record of <paramref name="track"/> (schema 1, track, pid, no
    /// <c>takenBy</c>) that is neither running nor provably not live: its pid cannot be checked, the start of an old
    /// record's process cannot be read, or an old record has no <c>startedAt</c>.
    /// </summary>
    private static bool Unjudged(ClaudeRecordSource.Record existing, string track) =>
        existing is { State: StatusStates.Stale, Unparseable: false, Pid: not null, TakenBy: null } && string.Equals(existing.Track, track, StringComparison.Ordinal);

    /// <summary>
    /// The track's <c>.taken.</c> files (their names of this track's shape, <see cref="OrchestratorFiles.TakenFiles"/>)
    /// that are regular files with one link and either not live by the reader's rule or (#271) unparseable are removed,
    /// and <paramref name="alsoRemove"/> (the new holder's own, from an earlier refusal) whatever its pid. Unparseable:
    /// read, but no JSON object, no schema 1, track or pid, no <c>takenBy</c>, empty or over 1 MiB; a file that names
    /// another track in its content stays (never another track's), as does one whose name has a <c>.lock</c> beside it
    /// (it may be the record of the track named like it), and one that could not be read now (no answer in time, no
    /// access, changed while read: it may read fine next time). #352: this session's own file of the old name
    /// (<see cref="OrchestratorFiles.LegacyTakenPath"/>) goes on every run, held or refused (a new-name one replaces it),
    /// but only when it names this track and a holder (<c>takenBy</c>): under that name a record of the track
    /// <c>&lt;track&gt;.taken.&lt;8 hex&gt;</c> names its own track and stays.
    /// </summary>
    private static void RemoveDeadTaken(Host host, Plan plan, string? alsoRemove)
    {
        string legacyOwn = OrchestratorFiles.LegacyTakenPath(plan.Folder, plan.Track, plan.Input.SessionId);
        foreach (string file in OrchestratorFiles.TakenFiles(plan.Folder, plan.Track).ToList())
        {
            if (!RegularFile(file))
            {
                continue;
            }

            ClaudeRecordSource.Record taken = ClaudeRecordSource.ReadFile(file, host.Proc, plan.Boot, NewBudget());
            if (Removable(taken, plan.Track, legacyOwn) || string.Equals(file, alsoRemove, StringComparison.Ordinal))
            {
                _ = RemoveRegular(file);
            }
        }
    }

    /// <summary>
    /// Whether the <c>.taken.</c> file <paramref name="taken"/> goes by <see cref="RemoveDeadTaken"/>'s rules (its own
    /// file aside): of this track (or naming none) and unparseable or not live, or this session's own old-name file.
    /// </summary>
    private static bool Removable(ClaudeRecordSource.Record taken, string track, string legacyOwn)
    {
        bool shaped = !taken.Unparseable && taken.Track is not null;
        bool ours = taken.Track is null || string.Equals(taken.Track, track, StringComparison.Ordinal);
        // An old name <track@>.taken.<8 hex>.json (#352) is also the record name of the track "<track>.taken.<8 hex>"
        // (I1 allows it): an unparseable file whose name has a lock beside it (<name>.lock, made by that track's hook,
        // never removed) may be that track's record, and stays. A new name (+taken.) is no track's: the check is a belt.
        bool unparseable = (taken.Unparseable || (shaped && taken.TakenBy is null))
                           && StatusFile.Exists(Path.ChangeExtension(taken.File, ".lock")) is false;
        bool dead = shaped && taken.TakenBy is not null && taken.State is not StatusStates.Running;
        bool oldOwn = string.Equals(taken.File, legacyOwn, StringComparison.Ordinal) && shaped && taken.TakenBy is not null
                      && string.Equals(taken.Track, track, StringComparison.Ordinal);
        return (ours && (unparseable || dead)) || oldOwn;
    }

    /// <summary>
    /// Whether <paramref name="file"/> itself (not followed) is a regular file with one link; false when it is anything
    /// else, gone, or cannot be told.
    /// </summary>
    private static bool RegularFile(string file)
    {
        if (!OperatingSystem.IsLinux() || StatusFile.IsLink(file))
        {
            return false;
        }

        try
        {
            return NativeMethods.EntryOf(file) is { Type: EntryType.Regular, Links: <= 1 };
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes <paramref name="file"/> when it is a regular file with one link (<see cref="RegularFile"/>); whether it
    /// did. A removal that fails throws (the caller's stderr line).
    /// </summary>
    private static bool RemoveRegular(string file)
    {
        if (!RegularFile(file))
        {
            return false;
        }

        File.Delete(file);
        return true;
    }

    /// <summary>
    /// The live opencode orchestrator session of <paramref name="track"/> (I3), or null: none, or no v2 server
    /// configured. #388 (fail closed): a server that does not answer within <see cref="OpencodeWait"/> — or that
    /// cannot be checked at all — refuses the session: the <see cref="LaunchException"/> goes to the caller, which
    /// writes no record and notes the reason in the session's context and on stderr. Today's note-only behaviour is
    /// the last route to two orchestrators on one track.
    /// </summary>
    private static async Task<string?> OpencodeHolderAsync(Host host, string track, List<string> context)
    {
        if (host.Opencode is not { } check)
        {
            return null;
        }

        using CancellationTokenSource timeout = new(OpencodeWait, host.Clock);
        try
        {
            IReadOnlyList<string> live = await check(track, timeout.Token).WaitAsync(OpencodeWait, host.Clock, CancellationToken.None).ConfigureAwait(false);
            return live.Count > 0 ? live[0] : null;
        }
        catch (Exception ex) when (ServerSource.Usable(ex, CancellationToken.None))
        {
            string why = ex is OperationCanceledException or TimeoutException
                ? string.Create(CultureInfo.InvariantCulture, $"no answer within {OpencodeWait.TotalSeconds:0} s")
                : ServerSource.Problem(ex);
            context.Add($"lean-worker: could not check the opencode server for a live orchestrator of track {track} ({why}), so the track was not checked and this session is not recorded as its orchestrator");
            throw new LaunchException($"no record: the opencode server could not be checked for a live orchestrator of track {track} ({why}); this session is not recorded as its orchestrator (fail closed)");
        }
    }

    private static string? Parse(string[] args)
    {
        string? track = null;
        for (int i = 0; i < args.Length; i += 2)
        {
            if (args[i] is "--track" && track is null && i + 1 < args.Length)
            {
                track = OwnerKeys.ValidTrack(args[i + 1])
                    ? args[i + 1]
                    : throw new LaunchException($"no record: --track needs a track <repo> or <repo>/<name> (I1), got \"{ContextLine.Escape(args[i + 1])}\"");
                continue;
            }

            throw new LaunchException(Usage);
        }

        return track;
    }

    /// <summary>
    /// I2: --track, else <see cref="OwnerKeys.TrackVariable"/> (not a track: no record), else the repository name of the
    /// hook's cwd.
    /// </summary>
    private static async Task<string> TrackAsync(string? option, SessionStartInput input, Host host)
    {
        if (option is not null)
        {
            return option;
        }

        if (host.Env(OwnerKeys.TrackVariable) is { Length: > 0 } fromEnv)
        {
            return OwnerKeys.ValidTrack(fromEnv)
                ? fromEnv
                : throw new LaunchException($"no record: {OwnerKeys.TrackVariable} is not a track name <repo> or <repo>/<name> (I1)");
        }

        if (input.Cwd is not { } cwd)
        {
            throw new LaunchException("no record: the hook input has no usable cwd, so the track cannot be told; pass --track or set " + OwnerKeys.TrackVariable);
        }

        try
        {
            return await host.RepositoryTrack(cwd).ConfigureAwait(false);
        }
        catch (LaunchException ex)
        {
            throw new LaunchException("no record: " + ex.Message);
        }
    }

    /// <summary>
    /// I5: <paramref name="line"/> appended to <see cref="EnvFileVariable"/>'s file when it is set (an absolute path; never
    /// through a link, only a regular file with one link): <c>export LEAN_WORKER_TRACK=&lt;track&gt;</c> for the recorded
    /// session, <c>unset LEAN_WORKER_TRACK</c> for a refused one (#353). A failure is a note,
    /// "LEAN_WORKER_TRACK <paramref name="failed"/> ...".
    /// </summary>
    private static void AppendEnvFile(Host host, string line, string failed)
    {
        if (host.Env(EnvFileVariable) is not { Length: > 0 } file)
        {
            return;
        }

        if (!SessionStartInput.PlainPath(file))
        {
            Note(host, $"{OwnerKeys.TrackVariable} {failed}: {EnvFileVariable} is not an absolute path");
            return;
        }

        try
        {
            OrchestratorFiles.Append(file, line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Note(host, $"{OwnerKeys.TrackVariable} {failed} to {EnvFileVariable}: {ex.Message}");
        }
    }
}
