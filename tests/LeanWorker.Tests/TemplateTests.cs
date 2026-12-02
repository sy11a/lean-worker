using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

public class TemplateTests
{
    private static string Templates()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "skills", "lean-worker", "templates")))
        {
            d = d.Parent;
        }

        return Path.Combine(d!.FullName, "skills", "lean-worker", "templates");
    }

    /// <summary>
    /// W1/G11: wrapUpAt is removed, and a v2 run with it is refused, so no shipped template may carry the key, in any
    /// profile or at the top level (the JSON templates parsed, the others read as text).
    /// </summary>
    [Fact]
    public void No_template_carries_wrapUpAt()
    {
        string[] files = Directory.GetFiles(Templates());
        Assert.Contains(files, f => Path.GetFileName(f) is "profiles.json");
        Assert.Contains(files, f => Path.GetFileName(f) is "profiles-chains.json");
        foreach (string file in files)
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("wrapUpAt", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("wrap-up-at", text, StringComparison.OrdinalIgnoreCase);
            if (Path.GetExtension(file) is not ".json")
            {
                continue;
            }

            JsonObject doc = JsonNode.Parse(text)!.AsObject();
            Assert.False(doc.ContainsKey("wrapUpAt"), file);
            foreach ((string name, JsonNode? profile) in doc["profiles"]?.AsObject() ?? [])
            {
                Assert.False(profile!.AsObject().ContainsKey("wrapUpAt"), $"{Path.GetFileName(file)}: profile {name}");
            }
        }
    }

    [Fact]
    public void Chain_template_ends_every_chain_in_claude_and_prices_every_model()
    {
        JsonNode doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Templates(), "profiles-chains.json")))!;
        JsonNode priceDoc = JsonNode.Parse(File.ReadAllText(Path.Combine(Templates(), "..", "launcher", "prices.json")))!;
        PriceBook book = PriceBook.FromJson(priceDoc.AsObject());
        foreach ((string? name, JsonNode? p) in doc["profiles"]!.AsObject())
        {
            if (p!["model"] is not JsonArray arr)
            {
                continue;
            }

            List<string> chain = [.. arr.Select(m => m!.GetValue<string>())];
            Assert.True(chain.Count >= 2 && (chain[^1].StartsWith("claude-", StringComparison.Ordinal) || PriceBook.IsAlias(chain[^1])), $"{name}: {string.Join(',', chain)}");
            foreach (string id in chain)
            {
                int slash = id.IndexOf('/', StringComparison.Ordinal);
                (string prov, string model) = slash >= 0 ? (id[..slash], id[(slash + 1)..]) : ("anthropic", id);
                string priced = book.ResolveAlias(prov, model);
                string pricedProv = priceDoc["providers"]?[prov]?["priceAs"]?.GetValue<string>() ?? prov;
                Assert.True(priceDoc["models"]?[$"{pricedProv}/{priced}"] is not null, $"{name}: {id} has no price-book entry");
            }
        }
    }
}
