using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The watch actions' target and outcome (P3-10 review M2, M3, m9): the target is read again right before the call and
/// a session archived, gone or (a run's row) now another run's between the choice and y is "not sent: target changed",
/// with no call; an archived row and a run's row whose session belongs to another run (session mismatch) are refused at
/// the choice; the message id is made at y and kept with its session and text, so a retry of the same text to the same
/// session after an unknown outcome reuses it and anything else gets a fresh one; a failure before the request is "not
/// sent"; and the watch's quit with an action in flight: the footer says it waits, the final line is the answer, or
/// "outcome unknown" while the call has not answered.
/// </summary>
public sealed partial class StatusWatchActionTests
{
    private const string Archived = "the session is archived";

    private const string Gone = "the server no longer knows the session";

    private static async Task<string> SettledAsync(WatchActions actions)
    {
        await RealTime.UntilAsync(() => !actions.InFlight && !Answer(actions).EndsWith(" ...", StringComparison.Ordinal), "the action's answer");
        return Answer(actions);
    }

    /// <summary>
    /// Opens action <paramref name="action"/> (i, or m with the text "hello") on the first row, up to its confirmation.
    /// </summary>
    private static void Choose(WatchActions actions, IReadOnlyList<StatusRow> rows, char action, string text = "hello")
    {
        Press(actions, rows, Key(action));
        if (action is not 'm')
        {
            return;
        }

        Type(actions, rows, text);
        Press(actions, rows, _enter);
    }

    /// <summary>
    /// A steer that fails after the request was made, <paramref name="times"/> times, then answers.
    /// </summary>
    private static Func<string, string, string, CancellationToken, Task> FailsAfterRequest(int times)
    {
        int left = times;
        return async (_, _, _, token) =>
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (Interlocked.Decrement(ref left) < 0)
            {
                return;
            }

            throw new HttpRequestException("reset after the request");
        };
    }

    [Theory]
    [InlineData('i', Archived)]
    [InlineData('i', Gone)]
    [InlineData('m', Archived)]
    [InlineData('m', Gone)]
    public async Task A_target_archived_or_gone_between_the_choice_and_y_is_not_sentAsync(char action, string change)
    {
        using FakeStatusServer server = Listed("ses_a");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Choose(actions, rows, action);
        // A successor archives the session (or it goes) while the confirmation is open.
        if (change is Archived)
        {
            _ = FakeStatusServer.Archived(server.Sessions[0]);
        }
        else
        {
            server.Sessions.Clear();
        }

        Press(actions, rows, Key('y'));
        string answer = await SettledAsync(actions);

        Assert.Equal("not sent: target changed (" + change + ")", answer);
        Assert.Contains("/api/session/ses_a", server.Asked, StringComparer.Ordinal);
        Assert.Empty(server.Interrupted);
        Assert.Empty(server.Steered);
    }

    [Theory]
    [InlineData('i')]
    [InlineData('m')]
    public async Task A_run_rows_session_that_became_another_runs_between_the_choice_and_y_is_not_sentAsync(char action)
    {
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_r", FakeStatusServer.Meta("repo", run: "run-r")));
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [StatusMergeTests.Run("run-r", "ses_r")];

        Choose(actions, rows, action);
        server.Sessions[0] = FakeStatusServer.Session("ses_r", FakeStatusServer.Meta("repo", run: "run-other"));
        Press(actions, rows, Key('y'));
        string answer = await SettledAsync(actions);

        Assert.Equal("not sent: target changed (session mismatch: the session is no longer run run-r's)", answer);
        Assert.Empty(server.Interrupted);
        Assert.Empty(server.Steered);
    }

    [Theory]
    [InlineData('i')]
    [InlineData('m')]
    public void An_archived_session_row_or_a_run_row_joined_to_an_archived_session_is_refused_at_the_choice(char action)
    {
        using FakeStatusServer server = Listed("ses_a", "ses_r");
        // One watch per row list: a watch whose selected row went away refuses with NoSelection instead (#264 m10).
        WatchActions sessionActions = NewActions(server, Token);
        WatchActions runActions = NewActions(server, Token);
        StatusRow session = SessionRow("ses_a") with { Session = new ServerSession("ses_a") { Archived = true } };
        StatusRow run = StatusMergeTests.Run("run-r", "ses_r") with { JoinedSession = new ServerSession("ses_r") { Archived = true, Run = "run-r" } };

        Press(sessionActions, [session], Key(action));
        string[] sessionRefused = [.. sessionActions.Footer()];
        Press(runActions, [run], Key(action));
        string[] runRefused = [.. runActions.Footer()];

        Assert.Equal([WatchActions.Keys, "session ses_a is archived and is not acted on (K3)"], sessionRefused, StringComparer.Ordinal);
        Assert.Equal([WatchActions.Keys, "session ses_r is archived and is not acted on (K3)"], runRefused, StringComparer.Ordinal);
        Assert.Empty(server.Asked);
    }

    [Theory]
    [InlineData('i')]
    [InlineData('m')]
    public async Task A_run_row_whose_session_belongs_to_another_run_is_refused_with_session_mismatchAsync(char action)
    {
        // m9: the run recorded ses_m, which the server shows as run-other's: not joined, and not acted on.
        using FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_m", FakeStatusServer.Meta("repo", run: "run-other")));
        _ = server.Active.Add("ses_m");
        StatusMerge.Inputs inputs = StatusMergeTests.Inputs(await StatusMergeTests.SnapshotAsync(server, "ses_m"));
        StatusScope.Listing merged = StatusMerge.Merge(StatusMergeTests.Listing(since: null, StatusMergeTests.Run("run-m", "ses_m")), inputs, new StatusMerge.Scope(ExtraRows: true, Track: null));
        List<StatusRow> rows = StatusMerge.Fill(merged.Rows, inputs);
        using FakeStatusServer calls = Listed("ses_m");
        WatchActions actions = NewActions(calls, Token);

        Assert.Equal("run-m", rows[0].Name);
        Assert.True(rows[0].SessionMismatch);
        Press(actions, rows, Key(action));

        Assert.Equal([WatchActions.Keys, "session mismatch: the session run run-m recorded belongs to another run; not acted on"], actions.Footer(), StringComparer.Ordinal);
        Assert.Empty(calls.Asked);
    }

    [Fact]
    public async Task The_message_id_is_made_at_y_and_shown_with_the_sendAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnSteer = async (_, _, _, token) => await release.Task.WaitAsync(token);
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Choose(actions, rows, 'm');
        string confirm = actions.Footer()[0];
        Press(actions, rows, Key('y'));
        string sending = Answer(actions);
        await RealTime.UntilAsync(() => server.Steered.Length is 1, "the steer");
        release.SetResult();
        string answer = await SettledAsync(actions);

        string id = server.Steered[0].InputId;
        Assert.DoesNotContain("msg_", confirm, StringComparison.Ordinal);
        Assert.Equal("sending " + id + " to ses_a session ses_a ...", sending);
        Assert.Equal("message " + id + " sent to ses_a session ses_a", answer);
    }

    [Fact]
    public async Task A_send_whose_outcome_is_unknown_is_retried_with_the_same_id_and_a_settled_one_is_notAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        server.OnSteer = FailsAfterRequest(2);
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];
        List<string> answers = [];

        // Two sends of "hello" whose outcome is unknown, the third lands, then "hello" once more.
        for (int i = 0; i < 4; i++)
        {
            Choose(actions, rows, 'm');
            Press(actions, rows, Key('y'));
            answers.Add(await SettledAsync(actions));
        }

        string[] ids = [.. server.Steered.Select(s => s.InputId)];
        Assert.Equal(4, ids.Length);
        Assert.StartsWith("outcome unknown (" + ids[0] + " may have landed): ", answers[0], StringComparison.Ordinal);
        Assert.Equal(ids[0], ids[1]);
        Assert.StartsWith("outcome unknown (" + ids[0] + " may have landed): ", answers[1], StringComparison.Ordinal);
        Assert.Equal(ids[0], ids[2]);
        Assert.Equal("message " + ids[0] + " sent to ses_a session ses_a", answers[2]);
        // Settled: the same text again is a new message.
        Assert.NotEqual(ids[0], ids[3], StringComparer.Ordinal);
        Assert.Matches(MessageId(), ids[3]);
    }

    [Theory]
    [InlineData("another text")]
    [InlineData("another session")]
    public async Task After_an_unknown_outcome_another_text_or_session_gets_a_fresh_idAsync(string other)
    {
        using FakeStatusServer server = Listed("ses_a", "ses_b");
        server.OnSteer = FailsAfterRequest(1);
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a"), SessionRow("ses_b")];

        Choose(actions, rows, 'm');
        Press(actions, rows, Key('y'));
        string unknown = await SettledAsync(actions);
        if (other is "another session")
        {
            Press(actions, rows, _down);
        }

        Choose(actions, rows, 'm', other is "another text" ? "hello!" : "hello");
        Press(actions, rows, Key('y'));
        _ = await SettledAsync(actions);

        Assert.StartsWith("outcome unknown (", unknown, StringComparison.Ordinal);
        Assert.Equal(2, server.Steered.Length);
        Assert.NotEqual(server.Steered[0].InputId, server.Steered[1].InputId, StringComparer.Ordinal);
        Assert.Equal(other is "another session" ? "ses_b" : "ses_a", server.Steered[1].Id);
    }

    [Theory]
    [InlineData('i')]
    [InlineData('m')]
    public async Task A_failure_before_the_request_is_not_sentAsync(char action)
    {
        using FakeStatusServer server = Listed("ses_a");
        // The re-check fails: neither call is made.
        server.Fail("/api/session/ses_a", "harness: the session read is refused");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Choose(actions, rows, action);
        Press(actions, rows, Key('y'));
        string answer = await SettledAsync(actions);

        Assert.Equal("not sent: harness: the session read is refused", answer);
        Assert.Empty(server.Steered);
        Assert.Empty(server.Interrupted);
    }

    [Fact]
    public async Task Quitting_with_an_action_in_flight_says_so_and_the_final_line_is_its_answer_or_outcome_unknownAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnInterrupt = async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return true;
        };
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('i'), Key('y'));
        await RealTime.UntilAsync(() => server.Interrupted.Length is 1, "the interrupt");
        string? beforeQuit = null;
        await RealTime.UntilAsync(() => (beforeQuit = actions.FinalLine()) is not null, "the line of an action in flight");
        actions.Quitting();
        string[] footer = [.. actions.Footer()];
        string? abandoned = actions.FinalLine();
        release.SetResult();
        string answer = await SettledAsync(actions);

        Assert.Equal("quitting: waiting up to 20 s for the answer of the action in flight; q again to abandon it", footer[0]);
        Assert.Equal("outcome unknown: the interrupt of ses_a session ses_a was abandoned before it answered", abandoned);
        Assert.Equal(abandoned, beforeQuit);
        Assert.Equal("interrupted ses_a session ses_a", answer);
        Assert.Equal(answer, actions.FinalLine());
    }

    [Fact]
    public async Task Without_a_quit_an_answered_action_leaves_no_final_lineAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('i'), Key('y'));
        string answer = await SettledAsync(actions);

        Assert.Equal("interrupted ses_a session ses_a", answer);
        Assert.Null(actions.FinalLine());
    }
}
