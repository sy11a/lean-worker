// Live spend meter. The launcher feeds it every usage record the worker streams; it prices each API call with
// the price book and reports when the hard cap is reached. The cap is a final turn, not a kill (W2, D13): on v1 and
// Claude runs (G12) the meter writes <run>/wrapup.json with the budget reason (the runtime's pre-tool hook then denies
// every tool call) and says when the one extra step is over (FinalStepOver), so the launcher stops the worker then; a
// v2 run's final turn is V2FinalTurn's. It also owns the run's context fill gauge (spec C1, C6), which the runtime
// feeds one finished step at a time, and writes <run>/wrapup.json once the fill reaches the model's line (spec W1, C2).
// There is no budget share any more: wrapUpAt is removed (W1).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class Meter(PriceBook prices, string provider, string runDir, decimal budget, bool wrapUp, string handoffText, FillGauge? fill = null)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (Usage Usage, decimal Cost)> _calls = [];
    private readonly List<string> _order = [];

    /// <summary>
    /// The run's context fill gauge (locked on its own); null for a meter built without one.
    /// </summary>
    public FillGauge? Fill { get; } = fill;

    /// <summary>
    /// The gauge's current reading, or <see cref="FillReading.None"/> without a gauge.
    /// </summary>
    public FillReading FillReading => Fill?.Reading ?? FillReading.None;

    /// <summary>
    /// The run's line recorded with each fill (the built-in default without a gauge).
    /// </summary>
    public double FillLine => Fill?.Line ?? ContextLine.BuiltInDefault;

    /// <summary>
    /// The live fill keys of status.json (<see cref="FillReading.AddLive"/>).
    /// </summary>
    public void AddLiveFillTo(JsonObject live) => FillReading.AddLive(live, FillLine);

    /// <summary>
    /// The fill keys of summary.json and the ledger (<see cref="FillReading.AddSummary"/>).
    /// </summary>
    public void AddFillTo(JsonObject summary) => FillReading.AddSummary(summary, FillLine);

    public decimal Spent { get; private set; }
    public bool WrappedUp { get; private set; }
    public bool CapReached { get; private set; }
    public List<string> Notes { get; } = [];
    public string WrapUpFile => Path.Combine(runDir, "wrapup.json");

    /// <summary>
    /// Adds or replaces one API call's usage (a call can be reported more than once; the last report wins).
    /// Returns true when the hard cap has just been reached.
    /// </summary>
    public bool Add(Usage u)
    {
        lock (_lock)
        {
            ModelPrice price;
            string? note;
            try { price = prices.Resolve(provider, u.Model, out note); }
            catch (LaunchException ex)
            {
                // The model was checked before launch; one the stream reports on top of it must still count.
                ModelPrice? dearest = prices.Dearest();
                if (dearest is null)
                {
                    throw;
                }

                price = dearest;
                note = $"{ex.Message}; priced as the dearest model to keep the budget safe";
            }
            if (note is not null && !Notes.Contains(note))
            {
                Notes.Add(note);
            }

            decimal cost = price.Cost(u);
            if (_calls.TryGetValue(u.Id, out (Usage Usage, decimal Cost) prev))
            {
                Spent -= prev.Cost;
            }
            else
            {
                _order.Add(u.Id);
            }

            bool known = _calls.ContainsKey(u.Id);
            _calls[u.Id] = (u, cost);
            Spent += cost;

            if (!CapReached && Spent >= budget)
            {
                CapReached = true;
                _capCall = u.Id;
                _preCapCalls = [.. _calls.Keys];
                return true;
            }

            TrackAfterCap(u.Id, known);
            return false;
        }
    }

    /// <summary>
    /// G12, under the lock: a call first seen after the cap; the first is the final step, any other a step beyond it.
    /// </summary>
    private void TrackAfterCap(string id, bool known)
    {
        if (!CapReached || known || _preCapCalls.Contains(id) || string.Equals(id, _capCall, StringComparison.Ordinal))
        {
            return;
        }

        if (_finalCall is null)
        {
            _finalCall = id;
            _finalNew = true;
        }
        else if (!string.Equals(id, _finalCall, StringComparison.Ordinal))
        {
            _beyondFinal = true;
        }
    }

    // The gauge's step count at the last MeterLine: a line finished a step when the count grew since (the runtime's
    // Parse, right before MeterLine on the same stream thread, is what feeds the gauge).
    private long _stepsSeen;

    /// <summary>
    /// One metered line of a v1 or Claude run, called right after the runtime parsed it (<paramref name="priced"/>: its
    /// usage, null for none); true when the worker is to be stopped now. Whether the line finished a step is read from
    /// the gauge (its step count grew since the last call).
    /// The cap (W6: checked first, budget-exceeded before no-usage) is a final turn, not a kill (W2, G12):
    /// <c>wrapup.json</c> with the budget reason makes the existing Claude hook and v1 plugin deny every tool call, one
    /// more step may give the report, then <see cref="FinalStepOver"/> stops the worker. A marker that cannot be written
    /// throws (the pump's metering failure stops the worker at once, fail closed). A run without that block
    /// (<see cref="CapFinalTurn"/> false) is stopped at the cap. A step with all-zero numbers is a usage line and can
    /// complete the no-usage streak.
    /// </summary>
    public bool MeterLine(Usage? priced)
    {
        long steps = Fill?.Steps ?? 0;
        bool finishedStep = steps > _stepsSeen;
        _stepsSeen = steps;
        if (priced is not null && Add(priced))
        {
            if (!CapFinalTurn)
            {
                return true;
            }

            WriteBudgetMarker();
            return false;
        }

        return FinalStepOver(priced, finishedStep) || StopForNoUsage();
    }

    // G12: the call that reached the cap, the calls known then, the first call after it (the final step) and whether a
    // further call was seen.
    private string? _capCall;
    private HashSet<string> _preCapCalls = new(StringComparer.Ordinal);
    private string? _finalCall;
    private bool _finalNew;
    private bool _beyondFinal;

    /// <summary>
    /// G12: whether a v1 or Claude run's cap gets its final turn: only with wrap-up on, the runs whose runtime installs
    /// the hook (Claude) or the plugin switch (opencode v1) that denies tool calls once <c>wrapup.json</c> exists. A run
    /// without that block keeps the immediate stop at the cap (no step runs with its tools unblocked).
    /// </summary>
    public bool CapFinalTurn => wrapUp;

    /// <summary>
    /// The reason <c>wrapup.json</c> carries at the cap (W2, G12): the Claude hook and the v1 plugin show it when they
    /// deny a tool call.
    /// </summary>
    public const string BudgetReason = "The dollar budget of this run is spent. Tool calls are now blocked. ";

    /// <summary>
    /// G12 (v1 and Claude runs): the cap's final turn. Writes <c>wrapup.json</c> with the budget reason (the existing
    /// Claude hook and v1 plugin then deny every tool call), so one more step can give the report before the hard stop
    /// (<see cref="FinalStepOver"/>). Called once, on the line whose usage reached the cap. A write that fails is noted
    /// and thrown (the caller's metering failure: the worker is stopped at once, fail closed); the run still ends
    /// <c>budget-exceeded</c>.
    /// </summary>
    public void WriteBudgetMarker()
    {
        try
        {
            WriteBudgetMarkerFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock)
            {
                Notes.Add("the budget cap's final turn: writing wrapup.json failed, so the worker was stopped at once (G12): " + EvidenceBlock.OneLine(ex.Message));
            }

            throw;
        }
    }

    /// <summary>
    /// Writes <c>wrapup.json</c> with the budget reason, nothing else (no note): G12's <see cref="WriteBudgetMarker"/>,
    /// and on v2 the follower thread at the cap, before the final turn's lock (W2, review P3-08 m1: the guard treats the
    /// marker as blocked, so the gap until the PATCHes land is closed by a local write). Throws when the write fails.
    /// </summary>
    public void WriteBudgetMarkerFile()
    {
        lock (_lock)
        {
            File.WriteAllText(WrapUpFile, new JsonObject
            {
                ["at"] = DateTimeOffset.Now.ToString("o"),
                ["spent_usd"] = Spent,
                ["budget_usd"] = budget,
                ["reason"] = BudgetReason + handoffText,
            }.ToJsonString(Json.Indented), Json.Utf8);
        }
    }

    /// <summary>
    /// G12: whether the hard stop after the cap's final step is due, on the line (metered after <see cref="Add"/>, or
    /// with no usage) that carried <paramref name="u"/> (null: none) and finished a step of the gauge when
    /// <paramref name="finishedStep"/>. Never more than one extra step:
    /// <list type="bullet">
    /// <item>a second call first seen after the cap is due at once (Claude reports a call at its start: the call after
    /// the final one is stopped there, before it gives any output; Claude's result line follows a final step that ends
    /// the turn, so that step is not cut);</item>
    /// <item>the final call finishing on the line it was first seen on is due (opencode v1 reports a call only when it
    /// ends: the step after it would otherwise run whole before it is seen);</item>
    /// <item>a finished step without usage, or of a call known before the cap other than the cap's own, is due (fail
    /// closed); the cap's own call finishing (Claude: the cap reached at its start) is not.</item>
    /// </list>
    /// False before the cap.
    /// </summary>
    public bool FinalStepOver(Usage? u, bool finishedStep)
    {
        lock (_lock)
        {
            if (!CapReached)
            {
                return false;
            }

            bool firstSeenNow = _finalNew;
            _finalNew = false;
            if (_beyondFinal)
            {
                return true;
            }

            if (!finishedStep)
            {
                return false;
            }

            if (u is null)
            {
                return true;
            }

            if (string.Equals(u.Id, _capCall, StringComparison.Ordinal))
            {
                return false;
            }

            return !string.Equals(u.Id, _finalCall, StringComparison.Ordinal) || firstSeenNow;
        }
    }

    /// <summary>
    /// The W1 wrap-up: true, once, when wrap-up is on for the run and the gauge's last fill (C1; C4 for Claude) has
    /// reached the run's line (<c>context-line.json</c>, C2); <c>wrapup.json</c> is then written (the Claude hook and
    /// the v1 plugin read its <c>reason</c> and deny every tool call). A stale fill counts as its last value. Called
    /// on the stream thread right after a finished step fed the gauge; the gauge is read before the meter's lock is
    /// taken, so the two locks are never held together. Without a gauge, or with wrap-up off, never.
    /// </summary>
    public bool CheckLine()
    {
        if (!wrapUp || Fill is not { } gauge || gauge.Last?.Fill is not { } fill || fill.Share < gauge.Line)
        {
            return false;
        }

        lock (_lock)
        {
            // After the cap no wrap-up: the cap's final turn is under way (W2; on v1/Claude its wrapup.json carries the
            // budget reason, which a wrap-up must not overwrite), and the run is budget-exceeded.
            if (WrappedUp || CapReached)
            {
                return false;
            }

            // The state follows the marker: a write that fails throws (an IOException or UnauthorizedAccessException,
            // which both callers take as a metering failure: v1's pump and the v2 follower stop the run, which ends as
            // error), so a run never claims a wrap-up it has no wrapup.json for.
            CultureInfo ic = CultureInfo.InvariantCulture;
            string reason = string.Create(ic, $"Context nearly full ({fill.Share:P0} of the window; the line is {gauge.Line:P0}). Tool calls are now blocked. ") + handoffText;
            File.WriteAllText(WrapUpFile, new JsonObject
            {
                ["at"] = DateTimeOffset.Now.ToString("o"),
                ["fill"] = fill.ToJson(gauge.Line),
                ["spent_usd"] = Spent,
                ["budget_usd"] = budget,
                ["reason"] = reason,
            }.ToJsonString(Json.Indented), Json.Utf8);
            WrappedUp = true;
            return true;
        }
    }

    /// <summary>
    /// Whether the launcher stopped the worker for the C6 rule (<see cref="StopForNoUsage"/>).
    /// </summary>
    public bool NoUsageStopped
    {
        get
        {
            lock (_lock)
            {
                return _noUsageStopped;
            }
        }
    }

    private bool _noUsageStopped;

    /// <summary>
    /// The C6 stop (spec C6, W6): true, once, when <see cref="NoUsageRule.EndRun"/> is on and the gauge's streak
    /// of steps without token numbers has reached <see cref="NoUsageRule.Steps"/>; the caller then stops the worker
    /// the way it does at the hard cap. False once the cap was reached (that stop is already under way and the
    /// run is <c>budget-exceeded</c>). Called on the stream thread after the line fed the gauge; the gauge is read
    /// before the meter's lock is taken, so the two locks are never held together.
    /// </summary>
    public bool StopForNoUsage()
    {
        if (!NoUsageRule.EndRun || Fill is not { } gauge || !gauge.NoUsageRun)
        {
            return false;
        }

        lock (_lock)
        {
            if (_noUsageStopped || CapReached)
            {
                return false;
            }

            _noUsageStopped = true;
            return true;
        }
    }

    public List<Usage> Calls()
    {
        lock (_lock)
        {
            return new List<Usage>([.. _order.Select(id => _calls[id].Usage)]);
        }
    }

    public const string HandoffInstruction =
        "Stop working. Make your next message the final report, and put this block first:\n" +
        "HANDOFF\n" +
        "- Done: what is finished and verified\n" +
        "- Remaining: what is left, in order\n" +
        "- Files touched: paths, and whether each edit is complete or half-done\n" +
        "- State: does it build, do the tests pass, as far as you know\n" +
        "- Next step: the first thing a fresh worker should do";
}
