using System.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The two actions of `status --watch` on v2 (spec T4; plan P3-10, WatchActions) over a fake server that lists the
/// target sessions (so the re-check right before each call finds them): i and m each need y and any other key cancels;
/// the session is fixed when the action is chosen, whatever the rows are at the confirmation; up/down (k/j) select, and
/// a run's recorded session (its metadata.run the run's id) is its row's target, a row without one is refused; one
/// action at a time, each on a connection of its own, with its 20 s limit (the system timer: the one test of it waits
/// 20 s), after which its outcome is unknown; a fresh msg_lw id per message, the typed text kept printable and bounded;
/// the answers shown never carry an exception's text; and the key q returns at once while an action is in flight (the
/// watch decides to wait, StatusServerWatchTests), the end of the actions' token cancelling the call. Real time is used
/// only to wait for the actions' own tasks.
/// </summary>
public sealed partial class StatusWatchActionTests
{
    private static readonly ConsoleKeyInfo _enter = new('\r', ConsoleKey.Enter, shift: false, alt: false, control: false);
    private static readonly ConsoleKeyInfo _escape = new('\u001b', ConsoleKey.Escape, shift: false, alt: false, control: false);
    private static readonly ConsoleKeyInfo _backspace = new('\b', ConsoleKey.Backspace, shift: false, alt: false, control: false);
    private static readonly ConsoleKeyInfo _down = new('\0', ConsoleKey.DownArrow, shift: false, alt: false, control: false);
    private static readonly ConsoleKeyInfo _bell = new('\u0007', ConsoleKey.G, shift: false, alt: false, control: true);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ConsoleKeyInfo Key(char c)
    {
        ConsoleKey key = char.IsAsciiLetterOrDigit(c) ? (ConsoleKey)char.ToUpperInvariant(c) : ConsoleKey.Oem1;
        return new ConsoleKeyInfo(c, key, shift: false, alt: false, control: false);
    }

    private static StatusRow SessionRow(string id)
    {
        return new StatusRow("session:" + id, id, StatusStates.Running, Liveness.Alive, Status: null, "session " + id, StartedAt: null, EndedAt: null, Attention: false, Quiet: null)
        {
            Session = new ServerSession(id),
        };
    }

    /// <summary>
    /// A server listing the sessions <paramref name="ids"/> (no metadata), so GET /api/session/&lt;id&gt; finds each.
    /// </summary>
    internal static FakeStatusServer Listed(params string[] ids)
    {
        FakeStatusServer server = new();
        server.Sessions.AddRange(ids.Select(id => FakeStatusServer.Session(id)));
        return server;
    }

    private static WatchActions NewActions(FakeStatusServer server, CancellationToken stop) =>
        new(_ => Task.FromResult<(IStatusServer?, string?)>((server, null)), stop);

    private static void Press(WatchActions actions, IReadOnlyList<StatusRow> rows, params ConsoleKeyInfo[] keys)
    {
        foreach (ConsoleKeyInfo key in keys)
        {
            Assert.Equal(WatchActions.Outcome.None, actions.Key(key, rows));
        }
    }

    private static void Type(WatchActions actions, IReadOnlyList<StatusRow> rows, string text) => Press(actions, rows, [.. text.Select(c => Key(c))]);

    private static string Answer(WatchActions actions) => actions.Footer() is [_, string answer] ? answer : "(no answer)";

    [GeneratedRegex("^msg_lw[0-9a-f]{24}$", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex MessageId();

    [Fact]
    public async Task An_interrupt_needs_y_and_any_other_key_cancels_itAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('i'));
        string prompt = actions.Footer()[0];
        Press(actions, rows, Key('n'));

        Assert.StartsWith("interrupt ses_a session ses_a?", prompt, StringComparison.Ordinal);
        Assert.Contains("y to confirm", prompt, StringComparison.Ordinal);
        Assert.Equal([WatchActions.Keys, "interrupt not sent"], actions.Footer(), StringComparer.Ordinal);
        Assert.Empty(server.Interrupted);

        Press(actions, rows, Key('i'), Key('y'));
        await RealTime.UntilAsync(() => Answer(actions).StartsWith("interrupted ", StringComparison.Ordinal), "the interrupt's answer");

        Assert.Equal(["ses_a"], server.Interrupted, StringComparer.Ordinal);
        Assert.Equal("interrupted ses_a session ses_a", Answer(actions));
        Assert.True(server.Disposed, "the action's connection was not closed");
    }

    [Fact]
    public async Task A_message_is_typed_needs_y_and_is_sent_as_a_steer_with_a_fresh_msg_id_each_timeAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('m'));
        Type(actions, rows, "hi thereX");
        // Backspace takes the X; a control character and a bidi override are not typed.
        Press(actions, rows, _backspace, _bell, Key((char)0x202E), _enter);
        string confirm = actions.Footer()[0];
        Press(actions, rows, Key('y'));
        await RealTime.UntilAsync(() => server.Steered.Length is 1 && Answer(actions).StartsWith("message ", StringComparison.Ordinal), "the first message");
        Press(actions, rows, Key('m'));
        Type(actions, rows, "again");
        Press(actions, rows, _enter, Key('y'));
        await RealTime.UntilAsync(() => server.Steered.Length is 2, "the second message");

        Assert.Equal("send 8 characters to ses_a session ses_a? y to confirm, any other key cancels", confirm);
        (string id, string inputId, string text) = server.Steered[0];
        Assert.Equal("ses_a", id);
        Assert.Equal("hi there", text);
        Assert.Matches(MessageId(), inputId);
        Assert.Matches(MessageId(), server.Steered[1].InputId);
        Assert.NotEqual(inputId, server.Steered[1].InputId, StringComparer.Ordinal);
        Assert.Equal("again", server.Steered[1].Text);
        Assert.Empty(server.Interrupted);
    }

    [Fact]
    public void An_empty_message_is_not_offered_and_Escape_or_another_key_at_the_confirmation_sends_nothing()
    {
        using FakeStatusServer server = new();
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('m'), Key(' '), _enter);
        string stillTyping = actions.Footer()[0];
        Press(actions, rows, _escape);
        string[] afterEscape = [.. actions.Footer()];
        Press(actions, rows, Key('m'), Key('x'), _enter, Key('n'));

        Assert.StartsWith("message (Enter to finish, Esc cancels): ", stillTyping, StringComparison.Ordinal);
        Assert.Equal([WatchActions.Keys, "message cancelled"], afterEscape, StringComparer.Ordinal);
        Assert.Equal([WatchActions.Keys, "message not sent"], actions.Footer(), StringComparer.Ordinal);
        Assert.Empty(server.Steered);
    }

    [Fact]
    public void A_message_stops_at_its_longest_and_the_prompt_shows_its_end()
    {
        using FakeStatusServer server = new();
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('m'));
        Type(actions, rows, new string('a', WatchActions.MaxMessage) + "bbb");
        string typing = actions.Footer()[0];
        Press(actions, rows, _enter);

        Assert.EndsWith("a_", typing, StringComparison.Ordinal);
        Assert.Contains("send 2000 characters", actions.Footer()[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_session_is_fixed_when_the_action_is_chosen_whatever_the_rows_are_at_the_confirmationAsync()
    {
        using FakeStatusServer server = Listed("ses_a", "ses_b");
        WatchActions actions = NewActions(server, Token);
        StatusRow a = SessionRow("ses_a");
        StatusRow b = SessionRow("ses_b");

        // Chosen on a, confirmed while a is no longer listed.
        Press(actions, [a, b], Key('i'));
        Press(actions, [b], Key('y'));
        await RealTime.UntilAsync(() => server.Interrupted.Length is 1, "the interrupt");
        // Chosen on b (selected with down), confirmed after the rows changed their order.
        Press(actions, [a, b], _down, Key('m'), Key('x'), _enter);
        Press(actions, [b, a], Key('y'));
        await RealTime.UntilAsync(() => server.Steered.Length is 1, "the message");

        Assert.Equal(["ses_a"], server.Interrupted, StringComparer.Ordinal);
        Assert.Equal("ses_b", server.Steered[0].Id);
    }

    [Fact]
    public async Task Up_and_down_or_k_and_j_select_the_row_and_a_runs_recorded_session_is_its_targetAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        server.Sessions.Add(FakeStatusServer.Session("ses_r", FakeStatusServer.Meta("repo", run: "run-r")));
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a"), StatusMergeTests.Run("run-r", "ses_r"), StatusMergeTests.Run("run-none")];

        int first = actions.IndexIn(rows);
        Press(actions, rows, Key('j'), Key('j'), Key('j'));
        int last = actions.IndexIn(rows);
        Press(actions, rows, Key('i'));
        string[] refused = [.. actions.Footer()];
        Press(actions, rows, Key('k'), Key('i'), Key('y'));
        await RealTime.UntilAsync(() => server.Interrupted.Length is 1, "the interrupt");

        Assert.Equal((0, 2), (first, last));
        Assert.Equal([WatchActions.Keys, "this row has no opencode 2 session to act on"], refused, StringComparer.Ordinal);
        Assert.Equal(["ses_r"], server.Interrupted, StringComparer.Ordinal);
        Assert.Equal(1, actions.IndexIn(rows));
        // The selection follows its row when a row is added above it.
        Assert.Equal(2, actions.IndexIn([SessionRow("ses_new"), .. rows]));
    }

    [Fact]
    public async Task One_action_runs_at_a_time_and_a_second_is_refused_until_the_first_answeredAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnInterrupt = async (session, token) =>
        {
            await release.Task.WaitAsync(token);
            return session.Length > 0;
        };
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('i'), Key('y'));
        await RealTime.UntilAsync(() => server.Interrupted.Length is 1, "the first interrupt to start");
        Press(actions, rows, Key('i'), Key('y'));
        string refused = Answer(actions);
        Press(actions, rows, Key('m'), Key('x'), _enter, Key('y'));
        string refusedMessage = Answer(actions);
        release.SetResult();
        await RealTime.UntilAsync(() => Answer(actions).StartsWith("interrupted", StringComparison.Ordinal), "the first answer");
        Press(actions, rows, Key('i'), Key('y'));
        await RealTime.UntilAsync(() => server.Interrupted.Length is 2, "the next interrupt");

        Assert.Equal("an action is still running; try again when it answered", refused);
        Assert.Equal(refused, refusedMessage);
        Assert.Empty(server.Steered);
    }

    [Fact]
    public async Task The_answers_of_a_call_that_found_nothing_running_could_not_connect_or_failed_are_shown_without_its_textAsync()
    {
        using FakeStatusServer nothing = Listed("ses_a");
        nothing.OnInterrupt = (_, _) => Task.FromResult(false);
        using FakeStatusServer failing = Listed("ses_a");
        failing.OnSteer = (_, _, _, _) => throw new InvalidOperationException("password hunter2 leaked");
        WatchActions first = NewActions(nothing, Token);
        WatchActions second = new(_ => Task.FromResult<(IStatusServer?, string?)>((null, "the opencode 2 server cannot be reached")), Token);
        WatchActions third = NewActions(failing, Token);
        WatchActions fourth = new(_ => throw new HttpRequestException("hunter2"), Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(first, rows, Key('i'), Key('y'));
        Press(second, rows, Key('i'), Key('y'));
        Press(third, rows, Key('m'), Key('x'), _enter, Key('y'));
        Press(fourth, rows, Key('i'), Key('y'));
        await RealTime.UntilAsync(() => new[] { first, second, third, fourth }.All(a => !Answer(a).EndsWith(" ...", StringComparison.Ordinal)), "the four answers");

        Assert.Equal("nothing was running in ses_a session ses_a (interrupted: false)", Answer(first));
        Assert.Equal("not sent: the opencode 2 server cannot be reached", Answer(second));
        // M3: the steer was sent and failed: it may have landed; its id is named for the retry.
        string id = failing.Steered[0].InputId;
        Assert.Equal("outcome unknown (" + id + " may have landed): the opencode 2 server's answer could not be used; ses_a session ses_a; m with the same text retries with the same id",
            Answer(third));
        // The connection failed: nothing was sent.
        Assert.Equal("not sent: the opencode 2 server's answer could not be used", Answer(fourth));
        Assert.All(new[] { first, second, third, fourth }, a => Assert.DoesNotContain("hunter2", Answer(a), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_call_that_never_answers_is_ended_by_its_20_second_limitAsync()
    {
        using FakeStatusServer server = Listed("ses_a");
        server.OnInterrupt = async (session, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return session.Length > 0;
        };
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];
        Stopwatch watch = Stopwatch.StartNew();

        Press(actions, rows, Key('i'), Key('y'));
        await RealTime.UntilAsync(() => Answer(actions).StartsWith("outcome unknown", StringComparison.Ordinal), "the limit", seconds: 60);
        TimeSpan took = watch.Elapsed;

        Assert.Equal(TimeSpan.FromSeconds(20), WatchActions.CallWait);
        // M3: the interrupt was sent: past the limit its outcome is unknown, never "failed".
        Assert.Equal("outcome unknown (the interrupt may have landed): no answer in time; ses_a session ses_a", Answer(actions));
        Assert.InRange(took, TimeSpan.FromSeconds(19), TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task Quit_with_an_action_in_flight_returns_at_once_and_the_end_of_the_watch_cancels_the_callAsync()
    {
        TaskCompletionSource<CancellationToken> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using FakeStatusServer server = Listed("ses_a");
        server.OnInterrupt = async (session, token) =>
        {
            seen.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            return session.Length > 0;
        };
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        WatchActions actions = NewActions(server, stop.Token);
        StatusRow[] rows = [SessionRow("ses_a")];

        Press(actions, rows, Key('i'), Key('y'));
        CancellationToken call = await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, Token);
        WatchActions.Outcome quit = actions.Key(Key('q'), rows);
        bool cancelledBefore = call.IsCancellationRequested;
        await stop.CancelAsync();
        await RealTime.UntilAsync(() => call.IsCancellationRequested && !actions.InFlight, "the call's cancellation");

        Assert.Equal(WatchActions.Outcome.Quit, quit);
        Assert.False(cancelledBefore);
        // M3: the interrupt was sent before the cancellation: its outcome is unknown.
        Assert.Equal("outcome unknown (the interrupt may have landed): the opencode 2 server's answer could not be used; ses_a session ses_a", Answer(actions));
    }
}
