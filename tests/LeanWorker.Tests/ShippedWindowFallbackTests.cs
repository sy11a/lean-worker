using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The shipped price book's window as the last fallback of a launch's context limit (#428): runtime limit, then
/// context-line.json window, then <c>PriceBook.ShippedWindows()</c>, then unknown. The cache of the shipped parse is
/// process-wide, so these rows run in the launcher-process-state collection (no parallel run) and put it back.
/// </summary>
[Collection("launcher-process-state")]
public sealed class ShippedWindowFallbackTests : IDisposable
{
    private const string Source = "prices.json window (shipped)";
    private const string Relay = "openrouter-relay";
    private const string Sonnet = "anthropic/claude-sonnet-5.5";

    private static readonly FieldInfo _cacheField = typeof(PriceBook).GetField("_shippedWindows", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("PriceBook._shippedWindows is gone: update this test");

    private readonly TempDirs _dirs = new();

    public ShippedWindowFallbackTests() => _cacheField.SetValue(obj: null, value: null);

    public void Dispose()
    {
        _cacheField.SetValue(obj: null, value: null);
        _dirs.Dispose();
    }

    // No user context-line.json and an empty XDG config home, unless the row writes an opencode config into it.
    private EnvScope Isolated(out string xdg)
    {
        xdg = _dirs.Create("lw-shipped-xdg");
        string config = _dirs.Create("lw-shipped-config");
        return new EnvScope((ConfigDir.OverrideVariable, config), ("XDG_CONFIG_HOME", xdg));
    }

    private static ContextLine ShippedLine() => ContextLine.Load(ConfigDir.FromEnvironment());

    private static JsonObject ShippedBookJson() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "prices.json")))!.AsObject();

    [Theory]
    [InlineData("opencode")]
    [InlineData("claude")]
    public void A_model_with_only_a_shipped_book_window_resolves_it_and_names_the_source(string runtime)
    {
        using EnvScope env = Isolated(out _);
        ContextLine line = ShippedLine();

        // Precondition: context-line.json gives this model nothing, so the book is the only source left.
        Assert.Null(line.Resolve(FillGauge.Key(Relay, Sonnet)).Window);

        ModelLimit limit = FillGauge.LimitFor(line, runtime, Relay, Sonnet);
        FillGauge gauge = FillGauge.ForLaunch(line, runtime, Relay, Sonnet);

        Assert.True(limit.IsKnown);
        Assert.Equal(1000000, limit.Divisor);
        Assert.Equal(Source, limit.Source);
        Assert.Equal(1000000, gauge.Limit.Divisor);
        Assert.Equal(Source, gauge.Limit.Source);
    }

    [Fact]
    public void A_runtime_limit_wins_over_the_shipped_book_window()
    {
        using EnvScope env = Isolated(out string xdg);
        string dir = Path.Combine(xdg, "opencode");
        Directory.CreateDirectory(dir);
        JsonObject config = new()
        {
            ["provider"] = new JsonObject
            {
                [Relay] = new JsonObject
                {
                    ["models"] = new JsonObject
                    {
                        [Sonnet] = new JsonObject
                        {
                            ["limit"] = new JsonObject { ["context"] = 123456 },
                        },
                    },
                },
            },
        };
        File.WriteAllText(Path.Combine(dir, "opencode.json"), config.ToJsonString());

        ModelLimit limit = FillGauge.LimitFor(ShippedLine(), "opencode", Relay, Sonnet);

        Assert.Equal(123456, limit.Divisor);
        Assert.Equal(ModelLimits.OpencodeConfig, limit.Source);
    }

    [Fact]
    public void A_context_line_window_wins_over_the_shipped_book_window()
    {
        string config = _dirs.Create("lw-shipped-userline");
        File.WriteAllText(Path.Combine(config, ContextLine.FileName),
            $$$$"""{"schema":1,"models":{"{{{{Relay}}}}/{{{{Sonnet}}}}":{"window":222222}}}""");
        using EnvScope env = new((ConfigDir.OverrideVariable, config), ("XDG_CONFIG_HOME", _dirs.Create("lw-shipped-xdg2")));

        ModelLimit limit = FillGauge.LimitFor(ShippedLine(), "claude", Relay, Sonnet);

        Assert.Equal(222222, limit.Divisor);
        Assert.NotEqual(Source, limit.Source, StringComparer.Ordinal);
        Assert.StartsWith("context-line.json window", limit.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_the_book_declares_no_window_for_stays_windowless_and_a_launch_of_it_is_refused()
    {
        using EnvScope env = Isolated(out _);
        ContextLine line = ShippedLine();

        Assert.False(FillGauge.LimitFor(line, "opencode", Relay, "no/such-model").IsKnown);
        _ = Assert.Throws<LaunchException>(() => FillGauge.ForLaunch(line, "opencode", Relay, "no/such-model"));
    }

    [Theory]
    [InlineData("anthropic/claude-sonnet-5.5", 1000000)]
    [InlineData("google/gemini-3.1-pro-preview", 1048576)]
    [InlineData("anthropic/claude-opus-5.5", 1000000)]
    public void The_shipped_prices_json_declares_the_relays_windows(string model, long window)
    {
        JsonObject relay = ShippedBookJson()["providers"]![Relay]!.AsObject();

        Assert.Equal("metered", relay["billing"]!.GetValue<string>());
        Assert.Equal(window, relay["windows"]![model]!.GetValue<long>());
        Assert.Equal(window, PriceBook.ShippedWindows()[$"{Relay}/{model}"]);
    }

    [Fact]
    public void The_shipped_windows_are_exactly_the_providers_declared_ones_and_a_provider_without_windows_adds_none()
    {
        JsonObject providers = ShippedBookJson()["providers"]!.AsObject();
        int declared = providers.Sum(kv => kv.Value?["windows"] is JsonObject w ? w.Count : 0);

        Assert.Equal(declared, PriceBook.ShippedWindows().Count);
        Assert.All(PriceBook.ShippedWindows().Keys, k => Assert.StartsWith(Relay + "/", k, StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_shipped_file_leaves_the_windows_empty_and_the_model_windowless_without_a_crash()
    {
        // Needs the real context-line.json (read from the real base directory) before the base moves.
        using EnvScope env = Isolated(out _);
        ContextLine line = ShippedLine();
        string empty = _dirs.Create("lw-shipped-nobook");
        object? original = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
        try
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", empty + Path.DirectorySeparatorChar);
            _cacheField.SetValue(obj: null, value: null);

            Assert.False(File.Exists(PriceBook.ShippedPath()));
            Assert.Empty(PriceBook.ShippedWindows());
            Assert.False(FillGauge.LimitFor(line, "opencode", Relay, Sonnet).IsKnown);
        }
        finally
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", original);
            _cacheField.SetValue(obj: null, value: null);
        }

        Assert.Equal(1000000, FillGauge.LimitFor(line, "opencode", Relay, Sonnet).Divisor);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_parse_and_later_calls_serve_the_same_resultAsync()
    {
        using SemaphoreSlim go = new(0, 8);
        Task<IReadOnlyDictionary<string, long>>[] callers =
        [
            .. Enumerable.Range(0, 8).Select(async _ =>
            {
                await go.WaitAsync(TestContext.Current.CancellationToken);
                return PriceBook.ShippedWindows();
            }),
        ];
        _ = go.Release(8);
        IReadOnlyDictionary<string, long>[] results = await Task.WhenAll(callers);

        // Every caller got the very same instance, and so does a call afterwards (identity only;
        // the double-checked lock in PriceBook is what guarantees the single parse).
        Assert.All(results, r => Assert.Same(results[0], r));
        Assert.Same(results[0], PriceBook.ShippedWindows());
        Assert.NotEmpty(results[0]);
    }
}
