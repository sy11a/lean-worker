using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The kept message id across a retry that ends before its request (P3-10 follow-up review N2): after a send whose
/// outcome is unknown, a retry of the same text to the same session whose re-check fails, hangs (to the call's 20 s
/// limit, the system timer) or finds the session archived is "not sent" and leaves the id kept, so the next retry
/// reuses the first msg_ id; also with a send to another session in between (the id is kept per session and text).
/// </summary>
public sealed partial class StatusWatchActionTests
{
    public static TheoryData<string, bool> FailedRechecks
    {
        get
        {
            return new TheoryData<string, bool>
            {
                { "fails", false },
                { "archived", false },
                { "hangs", false },
                { "fails", true },
                { "archived", true },
                { "hangs", true },
            };
        }
    }

    // An action's answer once settled, waited for up to 60 s (a hung re-check ends on the call's own 20 s limit).
    private static async Task<string> SettledWithinAsync(WatchActions actions)
    {
        await RealTime.UntilAsync(() => !actions.InFlight && !Answer(actions).EndsWith(" ...", StringComparison.Ordinal), "the action's answer", seconds: 60);
        return Answer(actions);
    }

    /// <summary>
    /// GET /api/session/ses_a as <paramref name="mode"/>[0] says: ok, fails, hangs (until the call's token ends) or
    /// archived.
    /// </summary>
    private static void RecheckOf(FakeStatusServer server, string[] mode)
    {
        server.Route("/api/session/ses_a", async token =>
        {
            await Task.Yield();
            if (mode[0] is "fails")
            {
                throw new LaunchException("harness: the session read is refused");
            }

            if (mode[0] is "hangs")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
                return null;
            }

            JsonObject session = FakeStatusServer.Session("ses_a");
            return new JsonObject { ["data"] = mode[0] is "archived" ? FakeStatusServer.Archived(session) : session };
        });
    }

    [Theory]
    [MemberData(nameof(FailedRechecks))]
    public async Task A_retry_that_ends_before_its_request_keeps_the_unknown_sends_id_for_the_next_retryAsync(string recheck, bool otherSendBetween)
    {
        using FakeStatusServer server = Listed("ses_a", "ses_b");
        // The first steer fails after its request (outcome unknown); every later one answers.
        server.OnSteer = FailsAfterRequest(1);
        string[] mode = ["ok"];
        RecheckOf(server, mode);
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a"), SessionRow("ses_b")];

        Choose(actions, rows, 'm');
        Press(actions, rows, Key('y'));
        string unknown = await SettledAsync(actions);
        mode[0] = recheck;
        Choose(actions, rows, 'm');
        Press(actions, rows, Key('y'));
        string retried = await SettledWithinAsync(actions);
        mode[0] = "ok";
        string? between = null;
        if (otherSendBetween)
        {
            Press(actions, rows, _down);
            Choose(actions, rows, 'm');
            Press(actions, rows, Key('y'));
            between = await SettledAsync(actions);
            Press(actions, rows, Key('k'));
        }

        Choose(actions, rows, 'm');
        Press(actions, rows, Key('y'));
        string last = await SettledAsync(actions);

        string first = server.Steered[0].InputId;
        Assert.Matches(MessageId(), first);
        Assert.StartsWith("outcome unknown (" + first + " may have landed): ", unknown, StringComparison.Ordinal);
        string expectedRetry = recheck switch
        {
            "fails" => "not sent: harness: the session read is refused",
            "archived" => "not sent: target changed (the session is archived)",
            _ => "not sent: no answer in time",
        };
        Assert.Equal(expectedRetry, retried);
        // The retry made no request; the next one reuses the first id.
        (string Id, string InputId, string Text)[] toA = [.. server.Steered.Where(s => s.Id is "ses_a")];
        Assert.Equal(2, toA.Length);
        Assert.All(toA, s => Assert.Equal(first, s.InputId));
        Assert.Equal("message " + first + " sent to ses_a session ses_a", last);
        Assert.Equal(otherSendBetween ? 3 : 2, server.Steered.Length);
        if (otherSendBetween)
        {
            (string id, string inputId, string text) = Assert.Single(server.Steered, s => s.Id is "ses_b");
            Assert.Equal("hello", text);
            Assert.NotEqual(first, inputId, StringComparer.Ordinal);
            Assert.Equal("message " + inputId + " sent to ses_b session ses_b", between);
            Assert.Equal("ses_b", id);
        }
    }
}
