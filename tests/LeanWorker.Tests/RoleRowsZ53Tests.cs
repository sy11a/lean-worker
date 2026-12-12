using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Spec row Z53 (epic #326, slice 3): each skip is a note; the result block's <c>model:</c> line and the wake name the model
/// that ran and why (<c>fallback: a -> b: &lt;reason&gt;</c>). (D34) Unit level: the pick's notes and fallback line, the
/// line the wake carries (<see cref="RoleLaunch.ModelLine"/>, <see cref="Wake.Text"/>).
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RoleRowsZ53Tests : IDisposable
{
    private const string KeyEnv = "LW_TEST_Z53_KEY";
    private const string NoLimit = "anthropic/claude-nolimit-0-0";
    private const string Haiku = "anthropic/claude-haiku-4-5";

    private readonly string _xdg = Directory.CreateTempSubdirectory("lw-z53-xdg").FullName;
    private readonly string _runs = Directory.CreateTempSubdirectory("lw-z53-runs").FullName;
    private readonly EnvScope _env;

    public RoleRowsZ53Tests() =>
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
         "models":{"mmx/m1":{"input":1,"output":1},"plain/p1":{"input":1,"output":1},"anthropic/claude-haiku-4-5":{"input":1,"output":1}}}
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

    // ---- every skip is a note, one case per reason

    [Fact]
    public async Task A_skip_for_no_known_limit_is_a_note_and_the_fallback_names_whyAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        (ModelChain models, List<string> notes) = Pick(server, E(NoLimit), E(Haiku));

        Assert.Contains(notes, n => n.StartsWith($"skipped {NoLimit}:", StringComparison.Ordinal));
        Assert.StartsWith($"fallback: {NoLimit} -> {Haiku}: ", models.Fallback, StringComparison.Ordinal);
        Assert.True(models.Fallback.Length > $"fallback: {NoLimit} -> {Haiku}: ".Length, models.Fallback);
    }

    [Fact]
    public async Task A_skip_for_no_key_is_a_note_and_the_fallback_names_whyAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));
        Environment.SetEnvironmentVariable(KeyEnv, value: null);

        (ModelChain models, List<string> notes) = Pick(server, E("mmx/m1"), E(Haiku));

        Assert.Contains(notes, n => n.StartsWith("skipped mmx/m1: no key", StringComparison.Ordinal));
        Assert.StartsWith($"fallback: mmx/m1 -> {Haiku}: no key", models.Fallback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_skip_for_no_quota_headroom_is_a_note_and_the_fallback_names_whyAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(0));

        (ModelChain models, List<string> notes) = Pick(server, E("mmx/m1"), E(Haiku));

        Assert.Contains(notes, n => n.StartsWith("skipped mmx/m1:", StringComparison.Ordinal));
        Assert.StartsWith($"fallback: mmx/m1 -> {Haiku}: ", models.Fallback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_skip_for_a_runtime_that_cannot_run_it_is_a_note_and_the_fallback_names_whyAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        (ModelChain models, List<string> notes) = Pick(server, E("claude", "plain/p1"), E(Haiku));

        Assert.Contains(notes, n => n.StartsWith("skipped claude:plain/p1:", StringComparison.Ordinal));
        Assert.Contains("cannot run plain", models.Fallback, StringComparison.Ordinal);
        Assert.Contains($" -> {Haiku}: ", models.Fallback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_of_several_skips_is_its_own_note_and_the_fallback_names_the_model_that_ranAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));
        Environment.SetEnvironmentVariable(KeyEnv, value: null);

        (ModelChain models, List<string> notes) = Pick(server, E(NoLimit), E("mmx/m1"), E(Haiku));

        Assert.Equal(Haiku, Id(models));
        Assert.Equal(2, notes.Count(n => n.StartsWith("skipped ", StringComparison.Ordinal)));
        Assert.Contains($" -> {Haiku}: ", models.Fallback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_first_entry_that_runs_has_no_fallback_and_no_model_lineAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(80));

        (ModelChain models, List<string> notes) = Pick(server, E(Haiku), E("mmx/m1"));

        Assert.Equal(string.Empty, models.Fallback);
        Assert.DoesNotContain(notes, n => n.StartsWith("skipped ", StringComparison.Ordinal));
        Assert.Null(RoleLaunch.ModelLine(models.Provider, models.Model, models.Fallback));
    }

    // ---- the model line and the wake

    [Fact]
    public async Task The_model_line_names_the_model_that_ran_and_the_fallback_reasonAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(0));
        (ModelChain models, _) = Pick(server, E("mmx/m1"), E(Haiku));

        string? line = RoleLaunch.ModelLine(models.Provider, models.Model, models.Fallback);

        Assert.Equal($"{Haiku} ({models.Fallback})", line);
        Assert.Contains("fallback: mmx/m1 -> ", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_wake_carries_the_model_that_ran_and_why_and_a_wake_without_a_fallback_has_noneAsync()
    {
        await using QuotaServer server = new(QuotaServer.Minimax(0));
        (ModelChain models, _) = Pick(server, E("mmx/m1"), E(Haiku));
        string line = RoleLaunch.ModelLine(models.Provider, models.Model, models.Fallback)!;
        string runDir = Path.Combine(_runs, "20261211-000000-z53");

        string with = Wake.For("trk", runDir, "success", 0, [], line).Text();
        string without = Wake.For("trk", runDir, "success", 0, [], modelLine: null).Text();

        Assert.True(with.Contains($"model: {line}", StringComparison.Ordinal), with);
        Assert.DoesNotContain("model:", without, StringComparison.Ordinal);
    }
}
