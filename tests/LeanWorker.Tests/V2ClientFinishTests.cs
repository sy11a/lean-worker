using System.Runtime.CompilerServices;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec L1, L2, S6, W5; minor 1 and 2 of round 3): the outcome of a v2 run comes from its session's end, never the
/// client's exit. <see cref="V2Client.Finish(Outcome, SessionEnd, bool, bool)"/> makes a session that did not succeed,
/// a metering failure or a resumed session an error; the run's <see cref="V2Client.Finish(Outcome, List{string})"/>
/// returns <c>crashed</c> or <c>error</c> for every such run (a resumed, still-running or unmetered run), which
/// LaunchRun never turns into <c>wrapped-up</c>. The instance is made without its constructor and its results set as
/// <see cref="V2Client.RunAsync"/> leaves them.
/// </summary>
public sealed class V2ClientFinishTests
{
    private static Outcome Done(string? finish = "stop")
    {
        Outcome o = new() { LastStepReason = finish };
        o.Texts.Add("DONE");
        return o;
    }

    private static V2Client Client(SessionEnd? end, bool meteringFailed = false, string? resumed = null, string? stillRunning = null)
    {
        V2Client client = (V2Client)RuntimeHelpers.GetUninitializedObject(typeof(V2Client));
        Set(client, nameof(V2Client.End), end);
        Set(client, nameof(V2Client.MeteringFailed), meteringFailed);
        Set(client, nameof(V2Client.ResumedAfterRestart), resumed);
        Set(client, nameof(V2Client.StillRunning), stillRunning);
        Set(client, nameof(V2Client.Notes), (IReadOnlyList<string>)["a note"]);
        return client;
    }

    private static void Set(V2Client client, string property, object? value) =>
        typeof(V2Client).GetProperty(property)!.SetValue(client, value);

    // #121b: the final step's own reason decides, whatever the session's end says and whatever text came before.
    [Theory]
    [InlineData("error", 0, false)]
    [InlineData("content-filter", 0, false)]
    [InlineData("other", 0, false)]
    [InlineData("unknown", 0, false)]
    [InlineData("error", 5, true)]
    [InlineData("length", 0, true)]
    public void A_final_step_on_an_error_reason_with_no_output_voids_the_earlier_text(string reason, long output, bool hasResult)
    {
        Outcome o = Done(reason);
        o.LastStepOutput = output;

        V2Client.Finish(o, new SessionEnd("succeeded", Note: null), meteringFailed: false, resumed: false);

        Assert.Equal(hasResult, o.HasResult);
        Assert.Equal(reason, o.TerminalReason);
        // "length" with no output keeps its text as a result here and is stopped by Outcome.Truncated instead.
        Assert.Equal(reason is "length", o.Truncated);
    }

    [Fact]
    public void A_succeeded_session_with_text_is_a_clean_result()
    {
        Outcome o = Done();

        V2Client.Finish(o, new SessionEnd("succeeded", Note: null), meteringFailed: false, resumed: false);

        Assert.True(o.HasResult);
        Assert.False(o.IsError);
        Assert.Equal(("success", "succeeded", "DONE"), (o.Subtype, o.TerminalReason, o.Report));
    }

    [Theory]
    [InlineData("failed", false, false)]
    [InlineData("interrupted", false, false)]
    [InlineData(SessionEnd.Crashed, false, false)]
    [InlineData(null, false, false)]
    [InlineData("succeeded", true, false)]
    [InlineData("succeeded", false, true)]
    public void A_session_that_did_not_succeed_a_metering_failure_or_a_resumed_session_is_an_error(string? outcome, bool meteringFailed, bool resumed)
    {
        Outcome o = Done();

        V2Client.Finish(o, outcome is null ? null : new SessionEnd(outcome, Note: null), meteringFailed, resumed);

        Assert.True(o.IsError);
        Assert.Equal("error", o.Subtype);
    }

    [Fact]
    public void A_last_step_that_asked_for_tools_has_no_result()
    {
        Outcome o = Done("tool-calls");

        V2Client.Finish(o, new SessionEnd("succeeded", Note: null), meteringFailed: false, resumed: false);

        Assert.False(o.HasResult);
    }

    [Fact]
    public void A_clean_run_has_no_status_of_its_own()
    {
        List<string> notes = [];

        Assert.Null(Client(new SessionEnd("succeeded", Note: null)).Finish(Done(), notes));
        Assert.Equal(["a note"], notes, StringComparer.Ordinal);
    }

    [Fact]
    public void A_crashed_end_is_crashed() =>
        Assert.Equal("crashed", Client(new SessionEnd(SessionEnd.Crashed, SessionFollower.RestartedNote)).Finish(Done(), []));

    [Theory]
    [InlineData(true, null, null)]
    [InlineData(false, "resumed after a server restart; the cut call was redone: model call a1 (m)", null)]
    [InlineData(false, null, "the opencode 2 session ses_root was still running after the stop (timeout; kill): it is active")]
    public void A_metering_failure_a_resumed_or_a_still_running_run_is_error_even_when_the_session_succeeded(bool meteringFailed, string? resumed, string? stillRunning)
    {
        Outcome o = Done();

        string? status = Client(new SessionEnd("succeeded", Note: null), meteringFailed, resumed, stillRunning).Finish(o, []);

        Assert.Equal("error", status);
        Assert.True(o.IsError);
        Assert.NotEqual("success", o.Subtype, StringComparer.Ordinal);
    }

    [Fact]
    public void A_still_running_run_without_any_end_is_error() =>
        Assert.Equal("error", Client(end: null, stillRunning: "the opencode 2 session ses_root was still running after the stop (timeout; kill): it is active").Finish(Done(), []));
}
