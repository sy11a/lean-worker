using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The watch's event overlay (EventOverlay) at a snapshot and at its bounds: #264 m3, a snapshot that holds every change
/// of a session and does not show it running clears the step its events left (a lost execution-end event), unless a
/// step event came after the poll started; #265 m4, a session with nothing left on top of a snapshot is evicted, past
/// MaxEntries permission and inbox items no item is kept, and a bound asks for a full read at most once per
/// CapRefreshPause.
/// </summary>
public sealed class EventOverlayBoundsTests
{
    private static JsonObject Event(string type, string session, JsonObject? more = null)
    {
        JsonObject data = more ?? [];
        data["sessionID"] = session;
        return new JsonObject { ["type"] = type, ["data"] = data };
    }

    private static JsonObject Asked(string session, int n) =>
        Event("permission.asked", session, new JsonObject { ["id"] = "per_" + n.ToString(CultureInfo.InvariantCulture) });

    private static string? Step(EventOverlay overlay, string session) => overlay.View().TryGetValue(session, out EventOverlay.SessionEvents? e) ? e.Step : null;

    [Fact]
    public void A_snapshot_not_showing_the_session_running_clears_a_step_left_by_a_lost_end_event()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        _ = overlay.Apply(Event("session.execution.started", "ses_a"));
        _ = overlay.Apply(Event("session.step.started", "ses_a"));
        string? before = Step(overlay, "ses_a");
        long mark = overlay.Mark();

        overlay.Settle(mark, new HashSet<string>(StringComparer.Ordinal));

        Assert.NotNull(before);
        Assert.Null(Step(overlay, "ses_a"));
    }

    [Fact]
    public void A_step_is_kept_while_the_snapshot_shows_the_session_running_or_a_step_came_after_the_mark()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        _ = overlay.Apply(Event("session.step.started", "ses_run"));
        _ = overlay.Apply(Event("session.step.started", "ses_late"));
        long mark = overlay.Mark();
        // A step of ses_late arrived while the poll ran: the snapshot does not hold it.
        _ = overlay.Apply(Event("session.tool.input.started", "ses_late", new JsonObject { ["name"] = "bash" }));

        overlay.Settle(mark, new HashSet<string>(StringComparer.Ordinal) { "ses_run" });

        Assert.NotNull(Step(overlay, "ses_run"));
        Assert.Equal("bash", Step(overlay, "ses_late"));
    }

    [Fact]
    public void A_session_with_nothing_left_on_top_of_the_snapshot_is_evicted()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        _ = overlay.Apply(Event("session.usage.updated", "ses_cost", new JsonObject { ["cost"] = 0.5 }));
        _ = overlay.Apply(Asked("ses_ask", 1));
        _ = overlay.Apply(Event("session.step.started", "ses_step"));
        int before = overlay.Count;
        long mark = overlay.Mark();

        overlay.Settle(mark, new HashSet<string>(StringComparer.Ordinal) { "ses_step" });

        Assert.Equal(3, before);
        // Only the step (not in a snapshot) keeps its session.
        Assert.Equal(1, overlay.Count);
        Assert.Equal(["ses_step"], overlay.View().Keys, StringComparer.Ordinal);
    }

    [Fact]
    public void Past_MaxSessions_a_full_read_is_asked_for_at_most_once_per_pause()
    {
        FakeClock clock = new(StatusDocs.Now);
        EventOverlay overlay = new(clock);
        for (int i = 0; i < EventOverlay.MaxSessions; i++)
        {
            _ = overlay.Apply(Event("session.usage.updated", "ses_" + i.ToString(CultureInfo.InvariantCulture), new JsonObject { ["cost"] = 0.1 }));
        }

        bool first = overlay.Apply(Event("session.usage.updated", "ses_over1", new JsonObject { ["cost"] = 0.1 }));
        bool second = overlay.Apply(Event("session.usage.updated", "ses_over2", new JsonObject { ["cost"] = 0.1 }));
        clock.Advance(EventOverlay.CapRefreshPause);
        bool afterPause = overlay.Apply(Event("session.usage.updated", "ses_over3", new JsonObject { ["cost"] = 0.1 }));

        Assert.Equal((true, false, true), (first, second, afterPause));
        Assert.Equal(EventOverlay.MaxSessions, overlay.Count);
    }

    [Fact]
    public void Past_MaxEntries_no_item_is_kept_and_a_full_read_is_asked_for_at_most_once_per_pause()
    {
        FakeClock clock = new(StatusDocs.Now);
        EventOverlay overlay = new(clock);
        const int perSession = ServerSource.MaxItems;
        for (int i = 0; i < EventOverlay.MaxEntries; i++)
        {
            _ = overlay.Apply(Asked("ses_" + (i / perSession).ToString(CultureInfo.InvariantCulture), i));
        }

        bool first = overlay.Apply(Asked("ses_more", 1));
        bool second = overlay.Apply(Event("session.inbox.enqueued", "ses_more"));
        clock.Advance(EventOverlay.CapRefreshPause);
        bool afterPause = overlay.Apply(Asked("ses_more", 2));

        Assert.Equal((true, false, true), (first, second, afterPause));
        EventOverlay.SessionEvents more = overlay.View()["ses_more"];
        Assert.Empty(more.Asked);
        Assert.Equal(0, more.InboxDelta);
        // A settled snapshot frees the items: the next one is kept again, with no full read asked for.
        overlay.Settle(overlay.Mark());
        bool kept = overlay.Apply(Asked("ses_more", 3));
        Assert.False(kept);
        Assert.Equal(["per_3"], overlay.View()["ses_more"].Asked, StringComparer.Ordinal);
    }

    [Fact]
    public void Past_MaxEntries_a_reply_and_a_delivery_still_apply_without_asking_for_a_full_read()
    {
        EventOverlay overlay = new(new FakeClock(StatusDocs.Now));
        const int perSession = ServerSource.MaxItems;
        for (int i = 0; i < EventOverlay.MaxEntries; i++)
        {
            _ = overlay.Apply(Asked("ses_" + (i / perSession).ToString(CultureInfo.InvariantCulture), i));
        }

        long version = overlay.Version;
        bool replied = overlay.Apply(Event("permission.replied", "ses_0", new JsonObject { ["requestID"] = "per_0" }));
        bool delivered = overlay.Apply(Event("session.inbox.delivered", "ses_0"));
        // The rate limit is untouched by them: the first refused item still asks for a full read.
        bool asked = overlay.Apply(Asked("ses_0", EventOverlay.MaxEntries));

        Assert.Equal((false, false, true), (replied, delivered, asked));
        EventOverlay.SessionEvents ses0 = overlay.View()["ses_0"];
        Assert.Equal(["per_0"], ses0.Replied, StringComparer.Ordinal);
        Assert.Equal(-1, ses0.InboxDelta);
        Assert.DoesNotContain("per_" + EventOverlay.MaxEntries.ToString(CultureInfo.InvariantCulture), ses0.Asked);
        Assert.Equal(version + 2, overlay.Version);
    }
}
