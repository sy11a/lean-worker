// Live spend meter. The launcher feeds it every usage record the worker streams; it prices each API call with
// the price book and reports when the hard cap is reached so the launcher can stop the worker. It also owns the
// run's context fill gauge (spec C1, C6), which the runtime feeds one finished step at a time, and writes
// <run>/wrapup.json once the fill reaches the model's line (spec W1, C2; the runtime's pre-tool hook then denies
// every tool call). There is no budget share any more: wrapUpAt is removed (W1).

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

            _calls[u.Id] = (u, cost);
            Spent += cost;

            if (!CapReached && Spent >= budget)
            {
                CapReached = true;
                return true;
            }
            return false;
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
            if (WrappedUp)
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
