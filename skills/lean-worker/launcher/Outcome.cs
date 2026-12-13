namespace LeanWorker;

/// <summary>
/// What the stream said besides usage: the report, the outcome and bookkeeping.
/// </summary>
internal sealed class Outcome
{
    /// <summary>
    /// The round's own opencode 2 server, captured right after its runtime was resolved (null: the round is not a v2 run,
    /// or it failed before its checks passed). The wake of the chain this round ends goes through it and only it, never a
    /// later round's (issue #261).
    /// </summary>
    public V2Connection? RoundServer;

    /// <summary>
    /// Captures <see cref="RoundServer"/> from <paramref name="o"/>'s current server (right after the round's runtime
    /// was resolved).
    /// </summary>
    public void CaptureRoundServer(Options o)
    {
        ArgumentNullException.ThrowIfNull(o);
        RoundServer = o.Opencode2Server;
    }

    public bool HasResult;
    public bool IsError;

    /// <summary>
    /// The worker harness's own error report — claude's result line with <c>is_error</c> true, an opencode
    /// error event — never the exit-code-derived <see cref="IsError"/>, which a non-zero exit sets on the
    /// v1 opencode runtime even when the run carried a result. The cap gate
    /// (<see cref="LaunchRun.UpstreamRefusalEnd"/>) reads this, not <see cref="IsError"/>.
    /// </summary>
    public bool UpstreamErrorReported;
    public string Report = string.Empty;
    public string? SessionId;
    public string? Subtype;
    public string? TerminalReason;
    public decimal? ReportedCost;
    public long Turns;
    public long Denials;

    /// <summary>
    /// The itemised refusals of a v2 run (spec P5, fed by SessionFollower); null for every other run.
    /// </summary>
    public Refusals? Refused;

    /// <summary>
    /// Z53: the model line of the chain-end's wake — the model that ran and why
    /// (<c>fallback: a -&gt; b: &lt;reason&gt;</c>); null when the chain's first entry ran.
    /// </summary>
    public string? ModelLine;

    /// <summary>
    /// Z74: the review policy's verdict line of the chain-end's wake (<c>review: missing</c>,
    /// <c>review: major-open</c>, <c>review: clean</c>); null for a launch that reviewed nothing.
    /// </summary>
    public string? ReviewLine;

    /// <summary>
    /// <see cref="Refused"/>'s items for summary.json's <c>refused</c>; null for a run that has none (not v2).
    /// </summary>
    public System.Text.Json.Nodes.JsonArray? RefusedItems() => Refused?.ToJson();

    /// <summary>
    /// <see cref="Refused"/>'s lines for the result block; empty for a run that has none.
    /// </summary>
    public IReadOnlyList<string> RefusedLines() => Refused?.Lines() ?? [];

    /// <summary>
    /// W3 (D17): <paramref name="status"/> after the refusal rule. A run with a refused permission request (a v2 run's
    /// <see cref="Refused"/> not empty) that would end <c>success</c> or <c>wrapped-up</c> ends
    /// <see cref="RunEnd.PermissionDenied"/>, unless it ended <c>success</c>, at least one gate is configured
    /// (<paramref name="gates"/>), the gate passed (<paramref name="gateClean"/>: every command clean) and
    /// <paramref name="report"/> has a <c>## Refused actions</c> section naming each refused <c>{action, resource}</c>
    /// (<see cref="ReportSections"/>; refusals not itemised exactly are never excused). While the gate is still to run
    /// on a success (<paramref name="gatePending"/>) the status stays as it is, so the gate runs. No gate configured:
    /// never excused.
    /// </summary>
    public string RefusalStatus(string status, bool gates, bool gatePending, bool gateClean, string report)
    {
        if (status is not (RunEnd.Success or RunEnd.WrappedUp) || Refused is not { } refused || refused.Total is 0)
        {
            return status;
        }

        if (gatePending && gates && status is RunEnd.Success)
        {
            return status;
        }

        bool excused = false;
        if (status is RunEnd.Success && gates && gateClean)
        {
            (IReadOnlyList<(string Action, IReadOnlyList<string> Resources)> items, bool exact) = refused.Itemised();
            excused = exact && ReportSections.CoversRefusals(report, items);
        }

        return excused ? status : RunEnd.PermissionDenied;
    }

    public long Thinking;
    public string? LastMessageId;

    /// <summary>
    /// The provider's stop reason for the last step ("length" when the output limit cut it off).
    /// </summary>
    public string? LastStepReason;

    /// <summary>
    /// The last step's output tokens. Zero when the runtime does not report them, and zero for a
    /// step that produced nothing.
    /// </summary>
    public long LastStepOutput;

    public readonly List<string> Texts = [];

    /// <summary>
    /// The run's context fill gauge (the meter's), fed by the runtime's Parse with each finished step;
    /// null when nothing records the fill (a parse outside a launch).
    /// </summary>
    public FillGauge? Fill;

    /// <summary>
    /// Whether the provider cut the last step off at its output limit and that step produced
    /// nothing: the run was truncated, not finished, and must not be reported as a success. The
    /// stop reason is the runtime's own vocabulary ("length" for the output limit); "no output"
    /// is no final text or no output tokens.
    /// </summary>
    public bool Truncated =>
        (LastStepReason ?? TerminalReason) is "length" && (Report.Length is 0 || LastStepOutput is 0);
}