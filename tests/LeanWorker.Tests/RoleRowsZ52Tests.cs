using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z52 (epic #326, slice 3): the launcher runs the first available entry. Unavailable: no known limit, no quota
/// headroom, no key, a runtime that cannot run it. A quota read that fails assumes headroom (a note); a chain all of whose
/// entries are over their threshold runs its last (a note). (D34)
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ52Tests : IDisposable
{
    private const string KeyEnv = "LW_TEST_Z52_KEY";
    private const string NoLimit = "anthropic/claude-nolimit-0-0";
    private const string Haiku = "anthropic/claude-haiku-4-5";

    private readonly string _xdg = Directory.CreateTempSubdirectory("lw-z52-xdg").FullName;
    private readonly string _runs = Directory.CreateTempSubdirectory("lw-z52-runs").FullName;
    private readonly EnvScope _env;

    public RoleRowsZ52Tests() =>
        _env = new EnvScope(("XDG_CONFIG_HOME", _xdg), ("XDG_CACHE_HOME", Path.Combine(_xdg, "cache")), ("XDG_DATA_HOME", Path.Combine(_xdg, "data")), (KeyEnv, "k"));

    public void Dispose()
    {
        _env.Dispose();
        Directory.Delete(_xdg, recursive: true);
        Directory.Delete(_runs, recursive: true);
    }

    private static string Book(string quotaUrl)
    {
        return """
        {"rates":{"USD":1},
         "providers":{
           "mmx":{"billing":"subscription","anthropicBaseUrl":"http://127.0.0.1:1","keyEnv":"@KEY@","quota":{"adapter":"minimax","url":"@URL@"}},
           "plain":{"billing":"metered"}},
         "models":{"mmx/m1":{"input":1,"output":1},"mmx/m2":{"input":1,"output":1},"plain/p1":{"input":1,"output":1},"anthropic/claude-haiku-4-5":{"input":1,"output":1}}}
        """.Replace("@KEY@", KeyEnv, StringComparison.Ordinal).Replace("@URL@", quotaUrl, StringComparison.Ordinal);
    }

    private static ChainEntry E(string model) => new(Runtime: null, Model: model);

    private static ChainEntry E(string runtime, string model) => new(Runtime: runtime, Model: model);

    private (ModelChain Models, List<string> Notes) Pick(QuotaServer server, params ChainEntry[] entries)
    {
        _ = Directory.CreateDirectory(Path.Combine(_xdg, "lean-worker"));
        File.WriteAllText(Path.Combine(_xdg, "lean-worker", "prices.json"), Book(server.Url));
        File.WriteAllText(Path.Combine(_xdg, "lean-worker", ContextLine.FileName), RunAsyncGolden.TestWindows);
        ModelChain models = ModelChain.Load(runtimeOption: null, profile: null);
        PriceBook prices = PriceBook.Load(_runs, explicitFile: null, adopting: true);
        List<string> notes = [];
        models.Pick(entries, prices, hasKey: true, notes, nameAll: true);
        return (models, notes);
    }

    private static string Id(ModelChain m) => $"{m.Provider}/{m.Model}";

    // ---- the first available entry runs

    [Fact]
    public async Task The_first_available_entry_runs_and_the_later_ones_are_never_touchedAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        (ModelChain models, List<string> notes) = Pick(server, E(Haiku), E("mmx/m1"));

        Assert.Equal(Haiku, Id(models));
        Assert.Equal(0, server.Requests);
        Assert.Equal(string.Empty, models.Fallback);
        Assert.DoesNotContain(notes, n => n.StartsWith("skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_available_entry_with_quota_headroom_runs_ahead_of_the_next_oneAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        (ModelChain models, _) = Pick(server, E("mmx/m1"), E(Haiku));

        Assert.Equal("mmx/m1", Id(models));
        Assert.Equal(1, server.Requests);
        Assert.NotNull(models.QuotaBefore);
    }

    // ---- each skip reason

    [Fact]
    public async Task An_entry_with_no_known_limit_is_skipped_and_the_next_runsAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        (ModelChain models, List<string> notes) = Pick(server, E(NoLimit), E(Haiku));

        Assert.Equal(Haiku, Id(models));
        Assert.Contains(notes, n => n.StartsWith($"skipped {NoLimit}: no context limit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_entry_with_no_quota_headroom_is_skipped_and_the_next_runsAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(0));

        (ModelChain models, List<string> notes) = Pick(server, E("mmx/m1"), E(Haiku));

        Assert.Equal(Haiku, Id(models));
        Assert.Contains(notes, n => n.StartsWith("skipped mmx/m1:", StringComparison.Ordinal));
        Assert.StartsWith("fallback: mmx/m1 -> ", models.Fallback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entry_whose_provider_has_no_key_is_skipped_and_the_next_runsAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));
        Environment.SetEnvironmentVariable(KeyEnv, value: null);

        (ModelChain models, List<string> notes) = Pick(server, E("mmx/m1"), E(Haiku));

        Assert.Equal(Haiku, Id(models));
        Assert.Contains(notes, n => n.StartsWith("skipped mmx/m1: no key", StringComparison.Ordinal));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task An_entry_on_a_runtime_that_cannot_run_it_is_skipped_and_the_next_runsAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        // plain has no Anthropic-compatible endpoint, so the claude runtime cannot run it.
        (ModelChain models, List<string> notes) = Pick(server, E("claude", "plain/p1"), E(Haiku));

        Assert.Equal(Haiku, Id(models));
        Assert.Contains(notes, n => n.StartsWith("skipped claude:plain/p1:", StringComparison.Ordinal) && n.Contains("cannot run plain", StringComparison.Ordinal));
    }

    // ---- the two softenings

    [Fact]
    public async Task A_quota_read_that_fails_assumes_headroom_runs_the_entry_and_says_soAsync()
    {
        await using QuotaServer server = new((string?)null);

        (ModelChain models, List<string> notes) = Pick(server, E("mmx/m1"), E(Haiku));

        Assert.Equal("mmx/m1", Id(models));
        Assert.Contains(notes, n => n.Contains("quota check for mmx failed", StringComparison.Ordinal) && n.EndsWith("assuming headroom", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_chain_all_of_whose_entries_are_over_their_threshold_runs_its_last_and_says_soAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(0));

        (ModelChain models, List<string> notes) = Pick(server, E("mmx/m1"), E("mmx/m2"));

        Assert.Equal("mmx/m2", Id(models));
        Assert.Contains(notes, n => n.StartsWith("every model in the chain is over its quota threshold; using the last (", StringComparison.Ordinal));
    }
}
