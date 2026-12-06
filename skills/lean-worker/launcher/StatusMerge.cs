// The one table of `status` (spec T1-T3, T8; plan P3-10): the run index's rows, the opencode 2 server's sessions and the
// Claude orchestrator records merged into one row per run or session.
//   - A run's row joins its session by the session id the run recorded (status.json session_id); the session then
//     gives the row's state, and is not listed again on its own.
//   - A session no run joins is a row of its own when its metadata names a track (the launcher's workers and
//     orchestrators), or when it is running or waiting (nothing live is hidden); an idle session of another tool is
//     counted in the header only.
//   - Each Claude record is a row (T5); each undelivered wake whose run the index no longer lists is a row (T8).
// States (T3): a session is waiting (an open permission request; or not running with an undelivered inbox item),
// running (GET /api/session/active, or the events since), interrupted or failed (its outcome; failed also for a
// session left busy without idle and not active: cut by a server restart, S6, once a second look agrees, else stale,
// #265 m2), idle otherwise; lost when the server
// answers 404 for it; stale when the server did not answer (never lost then). A run without a session keeps the
// reader's live state; an ended one is idle or failed by its end (orphaned, lost and gone stay as they are). No state
// comes from a file's age.
// T8 marks (attention without a flag): a budget-exceeded, no-usage or permission-denied run; an undelivered wake (the
// run's status.json says undelivered, or pending while its launcher is gone, or undelivered.jsonl has the wake with no
// delivered line, unless status.json says pending while the launcher lives: that send is in flight); a session whose
// metadata has reloadFailed (R4; the mark names its cause); a live orchestrator session whose location does not show the
// reload plugin active (R1's location check, P3-13). An orchestrator session's fill is C1 from the snapshot (P3-13).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class StatusMerge
{
    public const string WakeMark = "wake undelivered";
    public const string ReloadMark = "reload failed";
    public const string TakenMark = "track-taken";

    /// <summary>
    /// The sources besides the index: the server's last snapshot (null: no opencode 2 server is configured), what the
    /// events said since (watch only), the open wakes and the Claude records.
    /// </summary>
    internal sealed record Inputs(ServerSnapshot? Server, UndeliveredWakes Wakes, IReadOnlyList<ClaudeRecordSource.Record> Records)
    {
        public IReadOnlyDictionary<string, EventOverlay.SessionEvents>? Events { get; init; }

        /// <summary>
        /// Why the run index's latest read failed, with its time (watch only; null while reads succeed): the index's rows
        /// are the last good read's, and the live ones read stale until a read succeeds (M6).
        /// </summary>
        public string? IndexProblem { get; init; }

        /// <summary>
        /// What the Claude records' read could not give (#265 m8: its listing not complete in time, or cut at
        /// <see cref="ClaudeRecordSource.MaxRecords"/>); null when it gave all.
        /// </summary>
        public string? RecordsProblem { get; init; }

        /// <summary>
        /// #266: why a v2 launch would refuse now (the password-inside-home or V3 pin check, run read-only by `status`);
        /// a header problem, never a refusal of `status`. Null when both pass or were not run.
        /// </summary>
        public string? LaunchProblem { get; init; }

        /// <summary>
        /// Whether the listing is drawn as the one table: a v2 server is configured, a Claude record exists, or a wake
        /// is open (undelivered.jsonl; shown even when runtime.json's opencode2 block is broken or removed, the case in
        /// which wakes are not delivered). Without any of these the v1 table is unchanged.
        /// </summary>
        public bool Unified => Server is not null || Records.Count > 0 || Wakes.Open.Count > 0;

        public EventOverlay.SessionEvents? EventsOf(string id) => Events is { } e && e.TryGetValue(id, out EventOverlay.SessionEvents? ev) ? ev : null;
    }

    /// <summary>
    /// Which rows of the other sources a scope adds: none for --run and --here (they read run dirs), all for the
    /// default scope and --all, one track's for --owner track:&lt;t&gt;.
    /// </summary>
    internal sealed record Scope(bool ExtraRows, string? Track);

    /// <summary>
    /// One row's cells in the one table (T2): track, role, state, the current step or tool and since when, the context
    /// fill, the cost, the verdict, and the note (T8 marks first, then the detail).
    /// </summary>
    internal sealed record Cells(string Track, string Role, string State, string Step, DateTimeOffset? Since, string Fill, string Cost, string Verdict, string Note);

    public static Scope ScopeOf(StatusCommand.StatusArgs a)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (a.Run is not null || a.Here)
        {
            return new Scope(ExtraRows: false, Track: null);
        }

        if (a.Owner is { } owner)
        {
            const string prefix = "track:";
            return owner.StartsWith(prefix, StringComparison.Ordinal) && OwnerKeys.ValidTrack(owner[prefix.Length..])
                ? new Scope(ExtraRows: true, owner[prefix.Length..])
                : new Scope(ExtraRows: false, Track: null);
        }

        return new Scope(ExtraRows: true, Track: null);
    }

    /// <summary>
    /// <paramref name="listing"/> with its runs marked (T8) and, for a scope that adds them, the rows of the other
    /// sources; the header note says what a source could not give.
    /// </summary>
    public static StatusScope.Listing Merge(StatusScope.Listing listing, Inputs inputs, Scope scope)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(scope);
        List<StatusRow> rows = [.. listing.Rows.Select(r => Marked(r, inputs))];
        List<string> notes = listing.Note is { } note ? [note] : [];
        if (scope.ExtraRows)
        {
            AddExtraRows(rows, notes, listing, inputs, scope.Track);
        }

        AddSourceNotes(notes, inputs);
        return listing with { Rows = rows, Note = notes.Count > 0 ? string.Join(", ", notes) : null, Unified = inputs };
    }

    /// <summary>
    /// The rows of the server, the records and the wakes no listed run holds, of <paramref name="track"/> (null: all).
    /// </summary>
    private static void AddExtraRows(List<StatusRow> rows, List<string> notes, StatusScope.Listing listing, Inputs inputs, string? track)
    {
        bool InScope(string? t) => track is null || string.Equals(t, track, StringComparison.Ordinal);
        HashSet<string> joined = new(listing.Rows.Select(r => JoinedId(r, inputs.Server)).OfType<string>(), StringComparer.Ordinal);
        (List<StatusRow> sessions, int hidden) = ServerRows(inputs, joined, track);
        rows.AddRange(sessions);
        List<ClaudeRecordSource.Record> records = [.. inputs.Records.Where(r => InScope(r.Track))];
        int deadTaken = records.Count(r => DeadTaken(r));
        rows.AddRange(records.Where(r => !DeadTaken(r)).Select(r => RecordRow(r)));
        HashSet<string> runs = new(listing.Rows.Select(r => r.RunId), StringComparer.Ordinal);
        rows.AddRange(inputs.Wakes.Open.Where(w => !runs.Contains(w.Run) && InScope(w.Track)).Select(w => WakeRow(w)));
        if (hidden > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{hidden} idle opencode 2 sessions of other tools not shown"));
        }

        if (deadTaken is 0)
        {
            return;
        }

        notes.Add(string.Create(CultureInfo.InvariantCulture, $"{deadTaken} lost track-taken records not shown"));
    }

    /// <summary>
    /// #271: a refused session's <c>.taken.</c> file (its name and its <c>takenBy</c>) whose pid is provably not live
    /// (lost) is left out of the table as an idle session of another tool is, and counted in the header. A stale one (its
    /// pid cannot be checked) and one that cannot be read are still rows (#264 m1: nothing that may be live is hidden).
    /// <c>status</c> still only reads: the hook removes the file.
    /// </summary>
    internal static bool DeadTaken(ClaudeRecordSource.Record r)
    {
        ArgumentNullException.ThrowIfNull(r);
        string name = Path.GetFileName(r.File);
        return r.TakenBy is not null && r.State is StatusStates.Lost
               && (name.Contains(ClaudeRecordSource.TakenInfix, StringComparison.Ordinal) || name.Contains(ClaudeRecordSource.LegacyTakenInfix, StringComparison.Ordinal));
    }

    private static void AddSourceNotes(List<string> notes, Inputs inputs)
    {
        if (inputs.IndexProblem is { } index)
        {
            notes.Add(index);
        }

        if (inputs.Server is { Answered: false } stale)
        {
            notes.Add("opencode 2 server stale: " + (stale.Problem ?? "no answer"));
        }
        else if (inputs.Server?.Note is { } serverNote)
        {
            notes.Add("opencode 2 server: " + serverNote);
        }

        int n = inputs.Server?.UncheckedCount ?? 0;
        if (n > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{n} opencode 2 sessions not checked for waiting (read limit or failed read: shown stale)"));
        }

        if (inputs.RecordsProblem is { } records)
        {
            notes.Add(records);
        }

        if (inputs.LaunchProblem is { } launch)
        {
            notes.Add(launch);
        }

        if (inputs.Wakes.Problem is not { } wakes)
        {
            return;
        }

        notes.Add(wakes);
    }

    /// <summary>
    /// The rows with their one-table cells (the time in a step is counted when the table is drawn).
    /// </summary>
    public static List<StatusRow> Fill(IEnumerable<StatusRow> rows, Inputs inputs) =>
        [.. rows.Select(r => Joined(r, inputs.Server) with { Unified = CellsOf(r, inputs) })];

    /// <summary>
    /// A run's row with the session it joins (as the server shows it) or its session mismatch (m9).
    /// </summary>
    private static StatusRow Joined(StatusRow r, ServerSnapshot? server)
    {
        if (r.Session is not null || r.Record is not null || r.Wake is not null || SessionId(r) is not { } id)
        {
            return r;
        }

        if (Mismatch(r, server))
        {
            return r with { SessionMismatch = true };
        }

        return server is not null && server.Sessions.TryGetValue(id, out ServerSession? s) ? r with { JoinedSession = s } : r;
    }

    /// <summary>
    /// The session id a run recorded (status.json <c>session_id</c>), when it is one.
    /// </summary>
    internal static string? SessionId(StatusRow r) =>
        Json.Str(r.Status, "session_id") is { Length: <= ServerSession.MaxId } id && id.StartsWith("ses", StringComparison.Ordinal) ? id : null;

    /// <summary>
    /// The session a run's row joins: the session id the run recorded, unless the server shows that session belongs to
    /// another run (its <c>metadata.run</c> is not the run id: a session mismatch, never joined). A session the server
    /// does not show (lost, or a stale read) cannot be checked here and stays joined by its id; an action on it checks
    /// <c>metadata.run</c> again right before its call (<see cref="WatchActions"/>).
    /// </summary>
    internal static string? JoinedId(StatusRow r, ServerSnapshot? server) => SessionId(r) is { } id && !Mismatch(r, id, server) ? id : null;

    /// <summary>
    /// Whether the run's recorded session is shown by the server as another run's (<c>metadata.run</c> missing or not the
    /// run id).
    /// </summary>
    internal static bool Mismatch(StatusRow r, ServerSnapshot? server) => SessionId(r) is { } id && Mismatch(r, id, server);

    private static bool Mismatch(StatusRow r, string id, ServerSnapshot? server) =>
        server is not null && server.Sessions.TryGetValue(id, out ServerSession? s) && !string.Equals(s.Run, r.RunId, StringComparison.Ordinal);

    /// <summary>
    /// The note of a run whose recorded session belongs to another run.
    /// </summary>
    public const string MismatchNote = "session mismatch";

    /// <summary>
    /// The note of a session that could be waiting unseen (its permission or inbox read skipped or failed).
    /// </summary>
    public const string UncheckedNote = "waiting not checked";

    /// <summary>
    /// The owner track a run recorded (status.json <c>owner_track</c>), when it is a track name.
    /// </summary>
    internal static string? TrackOf(StatusRow r) => Json.Str(r.Status, "owner_track") is { } t && OwnerKeys.ValidTrack(t) ? t : null;

    private static StatusRow Marked(StatusRow r, Inputs inputs)
    {
        List<string> marks = [];
        if (r.Ended && r.State is RunEnd.BudgetExceeded or RunEnd.NoUsage or RunEnd.PermissionDenied)
        {
            marks.Add(r.State);
        }

        if (WakeUndelivered(r, inputs.Wakes))
        {
            marks.Add(WakeMark);
        }

        if (JoinedId(r, inputs.Server) is { } id && inputs.Server is { } server && server.Sessions.TryGetValue(id, out ServerSession? s) && s.ReloadFailed)
        {
            marks.Add(ReloadMarkOf(s));
        }

        return marks.Count is 0 ? r : r with { Marks = marks, Attention = true };
    }

    private static bool WakeUndelivered(StatusRow r, UndeliveredWakes wakes)
    {
        return Json.Str(r.Status, "wake") switch
        {
            UndeliveredLog.Undelivered => true,
            UndeliveredLog.Delivered => false,
            WakeSender.Pending => !r.Live,
            _ => wakes.Has(TrackOf(r), r.RunId),
        };
    }

    /// <summary>
    /// The sessions no run joins, in scope: the launcher's (a track in their metadata) and any that run or wait; with
    /// the count of the idle ones of other tools left out.
    /// </summary>
    private static (List<StatusRow> Rows, int Hidden) ServerRows(Inputs inputs, HashSet<string> joined, string? track)
    {
        List<StatusRow> rows = [];
        int hidden = 0;
        if (inputs.Server is not { } server)
        {
            return (rows, hidden);
        }

        foreach (ServerSession s in server.Sessions.Values.Where(s => !joined.Contains(s.Id)))
        {
            if (track is not null && !string.Equals(s.Track, track, StringComparison.Ordinal))
            {
                continue;
            }

            string state = SessionState(s.Id, server, inputs.EventsOf(s.Id));
            // A running session whose waiting reads are missing reads stale, and is shown all the same.
            bool live = inputs.EventsOf(s.Id)?.Active ?? server.Active.Contains(s.Id);
            if (s.Track is null && state is not (StatusStates.Running or StatusStates.Waiting) && !(server.Answered && live && state is StatusStates.Stale))
            {
                hidden++;
                continue;
            }

            rows.Add(SessionRow(s, state, server));
        }

        return (rows, hidden);
    }

    /// <summary>
    /// R4's mark with its cause when the metadata names one (P3-13).
    /// </summary>
    internal static string ReloadMarkOf(ServerSession s) => s.ReloadFailedCause is { } cause ? $"{ReloadMark} ({cause})" : ReloadMark;

    private static StatusRow SessionRow(ServerSession s, string state, ServerSnapshot server)
    {
        string liveness = state switch
        {
            StatusStates.Running or StatusStates.Waiting => Liveness.Alive,
            StatusStates.Idle when s.Role is SessionMeta.Orchestrator => Liveness.Alive,
            StatusStates.Stale => Liveness.Unknown,
            _ => Liveness.Gone,
        };
        List<string> marks = s.ReloadFailed ? [ReloadMarkOf(s)] : [];
        if (server.ReloadInactive.Contains(s.Id))
        {
            marks.Add(OrchestratorReads.ReloadInactiveMark);
        }
        else if (server.ReloadUnchecked.Contains(s.Id))
        {
            marks.Add(OrchestratorReads.ReloadUncheckedMark);
        }

        string detail = "session " + s.Id + (s.Directory is { } dir ? " in " + dir : string.Empty);
        bool ended = liveness is Liveness.Gone;
        return new StatusRow("session:" + s.Id, s.Run ?? s.Id, state, liveness, Status: null, detail, Time(s.Busy) ?? Time(s.Updated),
            ended ? Time(s.Idle) ?? Time(s.Updated) : null, Attention: marks.Count > 0 || state is StatusStates.Failed or StatusStates.Lost, Quiet: null)
        {
            Session = s,
            Marks = marks,
        };
    }

    private static StatusRow RecordRow(ClaudeRecordSource.Record rec)
    {
        string liveness = rec.State switch
        {
            StatusStates.Running => Liveness.Alive,
            StatusStates.Lost => Liveness.Gone,
            _ => Liveness.Unknown,
        };
        string name = "claude " + (rec.SessionId ?? Path.GetFileNameWithoutExtension(rec.File));
        string detail = rec.Problem ?? string.Create(CultureInfo.InvariantCulture, $"pid {rec.Pid}");
        // Plan G8: a session refused by the track's live holder is marked as T8 marks (never cut, "!" in the verdict).
        List<string> marks = rec.TakenBy is { } holder ? [TakenMark + " (held by " + holder + ")"] : [];
        return new StatusRow("record:" + rec.File, name, rec.State, liveness, Status: null, detail, rec.StartedAt, EndedAt: null,
            Attention: rec.Problem is not null || marks.Count > 0, Quiet: null)
        {
            Record = rec,
            Marks = marks,
        };
    }

    private static StatusRow WakeRow(UndeliveredWakes.Wake w)
    {
        string state = w.Status ?? StatusStates.Unknown;
        string detail = $"wake {w.Id} to track {w.Track} not delivered (see {UndeliveredLog.FileName})";
        return new StatusRow("wake:" + w.Id, w.Run, state, Liveness.Gone, Status: null, detail, StartedAt: null, w.At, Attention: true, Quiet: null)
        {
            Wake = w,
            Marks = [WakeMark],
        };
    }

    /// <summary>
    /// The T3 state of session <paramref name="id"/> in <paramref name="server"/> with the events since.
    /// </summary>
    internal static string SessionState(string id, ServerSnapshot server, EventOverlay.SessionEvents? ev)
    {
        if (!server.Answered)
        {
            return StatusStates.Stale;
        }

        if (!server.Sessions.TryGetValue(id, out ServerSession? s))
        {
            return server.Unknown.Contains(id) ? StatusStates.Lost : StatusStates.Stale;
        }

        bool active = ev?.Active ?? server.Active.Contains(id);
        if (OpenPermissions(id, server, ev) > 0 || (!active && server.InboxOf(id) + (ev?.InboxDelta ?? 0) > 0))
        {
            return StatusStates.Waiting;
        }

        // M1: a session whose permission or inbox read was skipped or failed may be waiting unseen: never idle or
        // running with confidence.
        bool notChecked = server.WaitingUnchecked(id, active);
        if (active)
        {
            return notChecked ? StatusStates.Stale : StatusStates.Running;
        }

        string state = SettledState(s, ev, server);
        return notChecked && state is StatusStates.Idle ? StatusStates.Stale : state;
    }

    /// <summary>
    /// The state of a session that neither runs nor waits: by its outcome (failed also when left busy without idle, a
    /// restart cut, once the snapshot's second look agreed; stale when it could not, #265 m2).
    /// </summary>
    private static string SettledState(ServerSession s, EventOverlay.SessionEvents? ev, ServerSnapshot server)
    {
        return Outcome(s, ev) switch
        {
            "interrupted" => StatusStates.Interrupted,
            "failed" => StatusStates.Failed,
            _ when ev?.Active is null && s.BusyWithoutIdle => server.CutUnchecked.Contains(s.Id) ? StatusStates.Stale : StatusStates.Failed,
            _ => StatusStates.Idle,
        };
    }

    /// <summary>
    /// Whether session <paramref name="id"/>'s waiting reads are missing in <paramref name="server"/> (with the events'
    /// running flag), so its row says <see cref="UncheckedNote"/>.
    /// </summary>
    private static bool Unchecked(string id, ServerSnapshot? server, EventOverlay.SessionEvents? ev)
    {
        if (server is null)
        {
            return false;
        }

        bool active = ev?.Active ?? server.Active.Contains(id);
        return server.WaitingUnchecked(id, active);
    }

    private static int OpenPermissions(string id, ServerSnapshot server, EventOverlay.SessionEvents? ev)
    {
        IReadOnlySet<string> listed = server.PermissionsOf(id);
        if (ev is null)
        {
            return listed.Count;
        }

        return listed.Concat(ev.Asked).Distinct(StringComparer.Ordinal).Count(r => !ev.Replied.Contains(r));
    }

    private static string? Outcome(ServerSession s, EventOverlay.SessionEvents? ev)
    {
        if (ev?.Outcome is not { } o)
        {
            return s.Outcome;
        }

        // An empty outcome: a new execution started since, which cleared it.
        return o.Length is 0 ? null : o;
    }

    private static Cells CellsOf(StatusRow r, Inputs inputs)
    {
        if (r.Session is { } s)
        {
            return SessionCells(r, s, inputs, Note(r, Unchecked(s.Id, inputs.Server, inputs.EventsOf(s.Id)) ? UncheckedNote : null));
        }

        string note = Note(r);

        if (r.Record is { } rec)
        {
            return new Cells(rec.Track ?? "-", "claude", rec.State, "-", Since: null, rec.Fill ?? "-", "-", "-", note);
        }

        if (r.Wake is { } w)
        {
            return new Cells(w.Track, SessionMeta.Worker, EndedState(w.Status ?? StatusStates.Unknown), "-", Since: null, "-", "-", w.Status ?? "-", note);
        }

        return RunCells(r, inputs);
    }

    private static Cells SessionCells(StatusRow r, ServerSession s, Inputs inputs, string note)
    {
        EventOverlay.SessionEvents? ev = inputs.EventsOf(s.Id);
        string state = inputs.Server is { } server ? SessionState(s.Id, server, ev) : r.State;
        (string step, DateTimeOffset? since) = ("-", null);
        if (ev?.Step is { } evStep)
        {
            (step, since) = (evStep, ev.Since);
        }
        else if (state is StatusStates.Running or StatusStates.Waiting)
        {
            (step, since) = (EventOverlay.StepText, Time(s.Busy));
        }

        decimal? cost = ev?.Cost ?? s.Cost;
        // P3-13: an opencode orchestrator's C1 fill from the snapshot (the newest finished step at the last read); else "-".
        string fill = s.Role is SessionMeta.Orchestrator && inputs.Server is { } snapshot && snapshot.Fills.TryGetValue(s.Id, out double share)
            ? OrchestratorReads.FillText(share)
            : "-";
        return new Cells(s.Track ?? "-", s.Role ?? "-", state, step, since, fill, StatusText.Money(cost), Outcome(s, ev) ?? "-", note);
    }

    private static Cells RunCells(StatusRow r, Inputs inputs)
    {
        JsonObject? live = r.Status?["live"] as JsonObject;
        // m9: a recorded session the server shows as another run's is not joined (its state and step are not this run's).
        string? id = JoinedId(r, inputs.Server);
        string? extra = id is not null && Unchecked(id, inputs.Server, inputs.EventsOf(id)) ? UncheckedNote : null;
        string note = Note(r, Mismatch(r, inputs.Server) ? MismatchNote : extra);
        string state = id is not null && inputs.Server is { } server ? SessionState(id, server, inputs.EventsOf(id)) : RunState(r, live);
        // M6: a failed index read leaves this row as last read: a run not known to have ended may have since.
        state = inputs.IndexProblem is not null && !r.Ended ? StatusStates.Stale : state;
        (string step, DateTimeOffset? since) = RunStep(r, live, id is null ? null : inputs.EventsOf(id));
        string cost = r.Status is null ? "-" : StatusText.Money(Json.Dec(live, "cost_usd"));
        string verdict = r.Ended ? r.State : "-";
        return new Cells(TrackOf(r) ?? "-", SessionMeta.Worker, state, step, since, r.Status is null ? "-" : StatusTable.FillText(r), cost, verdict, note);
    }

    /// <summary>
    /// The state of a run without a session: its live state while its launcher lives, idle or failed by its end once
    /// it ended (orphaned, lost and gone as they are), and the reader's state otherwise (unknown, unreadable, ...).
    /// </summary>
    private static string RunState(StatusRow r, JsonObject? live)
    {
        if (r.Live)
        {
            return StatusText.StateText(r, live);
        }

        return r.Ended ? EndedState(r.State) : r.State;
    }

    private static string EndedState(string status)
    {
        if (status is StatusStates.Orphaned or StatusStates.Lost or StatusStates.Gone)
        {
            return status;
        }

        return StatusReader.IsFailure(status) ? StatusStates.Failed : StatusStates.Idle;
    }

    /// <summary>
    /// A run's current step or tool and since when: the events' while it is live, else its status file's running tool,
    /// the gate, or the model step since its last tool ended (or since it started); nothing once it ended.
    /// </summary>
    private static (string Step, DateTimeOffset? Since) RunStep(StatusRow r, JsonObject? live, EventOverlay.SessionEvents? ev)
    {
        if (!r.Live || r.Status is not { } doc)
        {
            return ("-", null);
        }

        if (ev?.Step is { } step)
        {
            return (step, ev.Since);
        }

        if (Json.Str(doc, "phase") is RunPhase.Gate)
        {
            return ("gate", StatusReader.Time(Json.Str(doc, "updated_at")));
        }

        JsonObject? tool = live?["last_tool"] as JsonObject;
        DateTimeOffset? at = StatusReader.Time(Json.Str(tool, "at"));
        return Json.Str(tool, "state") is StreamActivity.Running && Json.Str(tool, "name") is { } name
            ? (name.ToLowerInvariant(), at)
            : (EventOverlay.StepText, at ?? r.StartedAt);
    }

    // The T8 marks first, then what the row's state cannot be sure of (session mismatch, waiting not checked), then the detail.
    private static string Note(StatusRow r, string? extra = null)
    {
        string detail = extra is null ? r.Detail : extra + "; " + r.Detail;
        return r.Marks.Count > 0 ? "! " + string.Join(", ", r.Marks) + "; " + detail : detail;
    }

    /// <summary>
    /// A server time (milliseconds since the epoch) as a time; null outside years 1970 to 9999.
    /// </summary>
    internal static DateTimeOffset? Time(double? ms) =>
        ms is { } v && v >= 0 && v <= 253_402_300_799_999d ? DateTimeOffset.FromUnixTimeMilliseconds((long)v) : null;
}
