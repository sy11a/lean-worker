using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The watch actions after a redraw and after an interrupt whose outcome is unknown: #264 m10, when the selected row goes
/// away nothing is selected and i or m is refused (never landing on another row) until up/down selects a row; #267, a
/// retried interrupt whose re-check shows another Busy time (a new turn began since) is refused once, and one whose
/// re-check shows the same Busy time goes ahead.
/// </summary>
public sealed partial class StatusWatchActionTests
{
    private const double FirstTurn = 1_700_000_002_000;

    [Theory]
    [InlineData('i')]
    [InlineData('m')]
    public void When_the_selected_row_goes_away_an_action_is_refused_until_a_row_is_selected_again(char action)
    {
        using FakeStatusServer server = Listed("ses_a", "ses_b");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] both = [SessionRow("ses_a"), SessionRow("ses_b")];
        StatusRow[] onlyA = [SessionRow("ses_a")];

        // The first draw selects row 0; down selects ses_b, which then goes away.
        int first = actions.IndexIn(both);
        Press(actions, both, _down);
        int gone = actions.IndexIn(onlyA);
        Press(actions, onlyA, Key(action));
        string[] refused = [.. actions.Footer()];
        Press(actions, onlyA, _down, Key(action));
        string prompt = actions.Footer()[0];

        Assert.Equal(0, first);
        Assert.Equal(-1, gone);
        Assert.Equal([WatchActions.Keys, WatchActions.NoSelection], refused, StringComparer.Ordinal);
        Assert.Equal(0, actions.IndexIn(onlyA));
        Assert.StartsWith(action is 'i' ? "interrupt ses_a session ses_a?" : "message (Enter to finish", prompt, StringComparison.Ordinal);
        Assert.Empty(server.Asked);
    }

    [Theory]
    [InlineData('i')]
    [InlineData('m')]
    public void The_no_selection_answer_raises_the_version_once_more_than_a_key_without_effect(char action)
    {
        using FakeStatusServer server = Listed("ses_a", "ses_b");
        WatchActions actions = NewActions(server, Token);
        StatusRow[] both = [SessionRow("ses_a"), SessionRow("ses_b")];
        StatusRow[] onlyA = [SessionRow("ses_a")];
        _ = actions.IndexIn(both);
        Press(actions, both, _down);
        _ = actions.IndexIn(onlyA);

        long before = actions.Version;
        _ = actions.Key(Key('x'), onlyA);
        long afterOther = actions.Version;
        _ = actions.Key(Key(action), onlyA);
        long afterAction = actions.Version;

        // Key bumps once for any key; the no-selection answer bumps once more, so the footer redraws with it.
        Assert.Equal(1, afterOther - before);
        Assert.Equal(2, afterAction - afterOther);
        Assert.Equal(WatchActions.NoSelection, actions.Footer()[1]);
    }

    /// <summary>
    /// An interrupt of ses_a (busy since <see cref="FirstTurn"/>) whose first call fails after its request: outcome unknown.
    /// </summary>
    private static async Task<(FakeStatusServer Server, WatchActions Actions, StatusRow[] Rows, string Unknown)> UnknownInterruptAsync()
    {
        FakeStatusServer server = new();
        server.Sessions.Add(FakeStatusServer.Session("ses_a", busy: FirstTurn));
        int calls = 0;
        server.OnInterrupt = async (_, token) =>
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            return Interlocked.Increment(ref calls) is 1 ? throw new HttpRequestException("reset after the request") : true;
        };
        WatchActions actions = NewActions(server, Token);
        StatusRow[] rows = [SessionRow("ses_a")];
        Press(actions, rows, Key('i'), Key('y'));
        string unknown = await SettledAsync(actions);
        return (server, actions, rows, unknown);
    }

    [Fact]
    public async Task A_retried_interrupt_after_a_new_turn_began_is_refused_and_choosing_again_interrupts_the_new_turnAsync()
    {
        (FakeStatusServer server, WatchActions actions, StatusRow[] rows, string unknown) = await UnknownInterruptAsync();
        using FakeStatusServer owned = server;
        // The first interrupt may have landed; a new turn began since.
        server.Sessions[0] = FakeStatusServer.Session("ses_a", busy: FirstTurn + 60_000);

        Press(actions, rows, Key('i'), Key('y'));
        string refused = await SettledAsync(actions);
        Press(actions, rows, Key('i'), Key('y'));
        string again = await SettledAsync(actions);

        Assert.StartsWith("outcome unknown", unknown, StringComparison.Ordinal);
        Assert.Equal("not sent: the session's turn changed since; choose again", refused);
        Assert.Equal("interrupted ses_a session ses_a", again);
        Assert.Equal(["ses_a", "ses_a"], server.Interrupted, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_retried_interrupt_of_the_same_turn_goes_aheadAsync()
    {
        (FakeStatusServer server, WatchActions actions, StatusRow[] rows, string unknown) = await UnknownInterruptAsync();
        using FakeStatusServer owned = server;

        Press(actions, rows, Key('i'), Key('y'));
        string retried = await SettledAsync(actions);

        Assert.StartsWith("outcome unknown", unknown, StringComparison.Ordinal);
        Assert.Equal("interrupted ses_a session ses_a", retried);
        Assert.Equal(["ses_a", "ses_a"], server.Interrupted, StringComparer.Ordinal);
    }
}
