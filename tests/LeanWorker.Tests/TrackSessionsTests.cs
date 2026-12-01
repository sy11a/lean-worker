using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The sessions of one track (spec I7, I3, K3) through fake pages (the ISessionPages seam): paging by cursor to the
/// end, the sessions of other tracks (and sessions of no metadata) skipped, a session that names the track with
/// another metadata shape a failure, archived sessions skipped, the highest generation, a tie an error, and the
/// refusals of a repeated cursor and of more than 100 pages. The request side of the paging (the first page's filters,
/// cursor-only later pages) is in <see cref="Opencode2ApiTests"/>.
/// </summary>
public sealed class TrackSessionsTests
{
    private const string Track = "repo";
    private const string Handoff = "/work/repo/.lean-worker/handoff.md";

    /// <summary>
    /// Fake pages: page i (0-based) answers <c>Pages[i]</c>, with <c>next</c> the cursor of the page after it, or the
    /// cursor <see cref="NextOf"/> gives; the cursors asked for are recorded.
    /// </summary>
    private sealed class Pages(params IReadOnlyList<SessionInfo>[] pages) : ISessionPages
    {
        public List<string?> Asked { get; } = [];

        public Func<int, string?>? NextOf { get; init; }

        public Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken)
        {
            Asked.Add(cursor);
            int index = Asked.Count - 1;
            string? next = null;
            if (NextOf is { } of)
            {
                next = of(index);
            }
            else if (index + 1 < pages.Length)
            {
                next = "cur" + (index + 1).ToString(CultureInfo.InvariantCulture);
            }

            return Task.FromResult(new SessionPage(index < pages.Length ? pages[index] : [], next));
        }
    }

    private static SessionInfo Info(string id, JsonObject? metadata, bool archived = false) =>
        SessionInfo.Read(FakeV2Server.Session(id, "/work/repo", metadata, archived), "test");

    private static SessionInfo Orchestrator(string id, int generation, string track = Track, bool archived = false) =>
        Info(id, SessionMeta.ForOrchestrator(track, "run-" + id, generation, Handoff, generation > 1 ? "ses_prev" : null).ToJson(), archived);

    private static SessionInfo Worker(string id, string track = Track) =>
        Info(id, SessionMeta.ForWorker(track, "run-" + id, 1, "/work/repo/.lean-worker/runs/run-" + id).ToJson());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task It_pages_by_cursor_to_the_end_and_keeps_the_tracks_sessions_in_orderAsync()
    {
        Pages pages = new([Orchestrator("ses_1", 1, archived: true), Worker("ses_2")], [Worker("ses_3", "other")], [Orchestrator("ses_4", 2)]);

        TrackSessions found = await TrackSessions.FindAsync(pages, Track, Token);

        Assert.Equal(new string?[] { null, "cur1", "cur2" }, pages.Asked, StringComparer.Ordinal);
        Assert.Equal(3, found.Pages);
        Assert.Equal(Track, found.Track);
        Assert.Equal(["ses_2", "ses_4"], found.Sessions.Select(s => s.Info.Id), StringComparer.Ordinal);
        Assert.Equal("worker", found.Sessions[0].Meta.Role);
    }

    [Fact]
    public async Task Sessions_of_other_tracks_and_without_metadata_are_skipped_whatever_their_metadataAsync()
    {
        Pages pages = new([
            Info("ses_none", metadata: null),
            Info("ses_foreign", new JsonObject { ["anything"] = true }),
            Info("ses_other", new JsonObject { ["track"] = "repo/other", ["junk"] = 1 }),
            Info("ses_numeric", new JsonObject { ["track"] = 5 }),
            Orchestrator("ses_mine", 1),
        ]);

        TrackSessions found = await TrackSessions.FindAsync(pages, Track, Token);

        TrackSession only = Assert.Single(found.Sessions);
        Assert.Equal("ses_mine", only.Info.Id);
    }

    [Fact]
    public async Task A_session_that_names_the_track_with_another_metadata_shape_failsAsync()
    {
        Pages pages = new([Orchestrator("ses_ok", 1), Info("ses_bad", new JsonObject { ["track"] = Track, ["role"] = "orchestrator" })]);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await TrackSessions.FindAsync(pages, Track, Token));

        Assert.StartsWith("the metadata of session ses_bad", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_archived_session_is_skipped_even_with_a_broken_shapeAsync()
    {
        Pages pages = new([Info("ses_arch", new JsonObject { ["track"] = Track, ["x"] = 1 }, archived: true), Orchestrator("ses_live", 1)]);

        TrackSessions found = await TrackSessions.FindAsync(pages, Track, Token);

        Assert.Equal(["ses_live"], found.Sessions.Select(s => s.Info.Id), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Live_lists_the_role_and_Current_is_the_highest_generationAsync()
    {
        Pages pages = new([Orchestrator("ses_g1", 1), Worker("ses_w"), Orchestrator("ses_g3", 3), Orchestrator("ses_g2", 2)]);

        TrackSessions found = await TrackSessions.FindAsync(pages, Track, Token);

        Assert.Equal(["ses_g1", "ses_g3", "ses_g2"], found.Live(SessionMeta.Orchestrator).Select(s => s.Info.Id), StringComparer.Ordinal);
        Assert.Equal(["ses_w"], found.Live(SessionMeta.Worker).Select(s => s.Info.Id), StringComparer.Ordinal);
        Assert.Equal("ses_g3", found.Current(SessionMeta.Orchestrator)!.Info.Id);
        Assert.Equal("ses_w", found.Current(SessionMeta.Worker)!.Info.Id);
    }

    [Fact]
    public async Task Current_is_null_when_the_role_has_no_live_sessionAsync()
    {
        TrackSessions found = await TrackSessions.FindAsync(new Pages([Worker("ses_w")]), Track, Token);

        Assert.Empty(found.Live(SessionMeta.Orchestrator));
        Assert.Null(found.Current(SessionMeta.Orchestrator));
    }

    [Fact]
    public async Task Two_sessions_of_the_highest_generation_are_an_errorAsync()
    {
        TrackSessions found = await TrackSessions.FindAsync(new Pages([Orchestrator("ses_a", 2), Orchestrator("ses_b", 1)], [Orchestrator("ses_c", 2)]), Track, Token);

        LaunchException ex = Assert.Throws<LaunchException>(() => found.Current(SessionMeta.Orchestrator));

        Assert.Equal("track repo has 2 orchestrator sessions of generation 2 that are not archived (ses_a, ses_c)", ex.Message);
    }

    [Fact]
    public async Task A_cursor_that_repeats_is_refusedAsync()
    {
        Pages pages = new([Worker("ses_1")], [Worker("ses_2")], [Worker("ses_3")]) { NextOf = i => i < 2 ? "same" : null };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await TrackSessions.FindAsync(pages, Track, Token));

        Assert.Equal("the opencode 2 server gave the same session cursor twice while listing track repo (I7)", ex.Message);
        Assert.Equal(new string?[] { null, "same" }, pages.Asked, StringComparer.Ordinal);
    }

    [Fact]
    public async Task One_hundred_pages_are_read_and_a_hundred_and_first_is_refusedAsync()
    {
        Pages exactly = new([]) { NextOf = i => i < TrackSessions.MaxPages - 1 ? "c" + i.ToString(CultureInfo.InvariantCulture) : null };
        Pages endless = new([]) { NextOf = i => "c" + i.ToString(CultureInfo.InvariantCulture) };

        TrackSessions found = await TrackSessions.FindAsync(exactly, Track, Token);
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await TrackSessions.FindAsync(endless, Track, Token));

        Assert.Equal(100, TrackSessions.MaxPages);
        Assert.Equal(100, found.Pages);
        Assert.Equal(100, endless.Asked.Count);
        Assert.Equal("the opencode 2 server lists more than 5000 root sessions that are not archived (100 pages read); archive old sessions before looking up track repo (I7)", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b/c")]
    public async Task A_track_that_is_not_a_track_name_is_refused_before_any_pageAsync(string track)
    {
        Pages pages = new([Worker("ses_1")]);

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await TrackSessions.FindAsync(pages, track, Token));

        Assert.Contains("is not a track name", ex.Message, StringComparison.Ordinal);
        Assert.Empty(pages.Asked);
    }
}
