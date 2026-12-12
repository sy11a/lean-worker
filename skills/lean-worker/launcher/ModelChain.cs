using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The model a launch runs and its runtime: the first entry of the launch's chain that is available (Z52) — a
/// model with a known context limit (C5), a key on this machine, a runtime that can run it, and quota headroom.
/// Loaded before any side effect of the launch: <see cref="Load"/> reads <c>context-line.json</c> (an invalid
/// file refuses the launch, C3) and the runtime policy, <see cref="Pick"/> picks the entry and <see cref="Gauge"/>
/// resolves its limit (an unknown one refuses the launch, C5). #127's seam: a mid-run hand-over reads this same
/// chain and the same availability rule; nothing here builds the hand-over (spec Z54).
/// </summary>
internal sealed class ModelChain
{
    private readonly ContextLine _line;
    private readonly RuntimePolicy _policy;

    private ModelChain(ContextLine line, RuntimePolicy policy)
    {
        _line = line;
        _policy = policy;
        RuntimeName = policy.Initial;
    }

    /// <summary>
    /// The context line (C2, C3: an invalid file throws <see cref="LaunchException"/>, exit 2), then the runtime
    /// policy (--runtime, then runtimeByProvider[provider], then the profile's runtime, then the provider's default).
    /// </summary>
    public static ModelChain Load(string? runtimeOption, JsonObject? profile) =>
        new(ContextLine.Load(ConfigDir.FromEnvironment()), RuntimePolicy.Load(runtimeOption, profile));

    /// <summary>
    /// Z3: whether <paramref name="model"/> (<c>provider/model</c>, or a bare id of Anthropic, an alias resolved) is a model this
    /// machine knows with a context limit (C5), under <paramref name="runtime"/> or, when none is named, the runtime the policy
    /// picks for the model's provider.
    /// </summary>
    public bool KnowsModel(string model, string? runtime, PriceBook prices)
    {
        (string prov, string mdl) = PriceBook.Split(model);
        string runtimeName = runtime ?? _policy.For(prices.Provider(prov)).Name;
        return FillGauge.LimitFor(_line, runtimeName, prov, prices.ResolveAlias(prov, mdl)).IsKnown;
    }

    public string Provider { get; private set; } = string.Empty;

    public string Model { get; private set; } = string.Empty;

    /// <summary>
    /// Why the model was picked ("first in chain", the quota's reason); empty for a single model.
    /// </summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>
    /// Z53: the fallback line of the pick — <c>fallback: a -&gt; b: &lt;reason&gt;</c> over the entries from the
    /// chain's head to the one that ran, with the last skip's reason; empty when the first entry ran.
    /// </summary>
    public string Fallback { get; private set; } = string.Empty;

    /// <summary>
    /// The picked model's quota reading before the run, when one was read.
    /// </summary>
    public QuotaReading? QuotaBefore { get; private set; }

    /// <summary>
    /// The picked model's runtime (before <see cref="Pick"/>: the runtime before any model is picked).
    /// </summary>
    public string RuntimeName { get; private set; }

    public IRuntime? Runtime { get; private set; }

    /// <summary>
    /// True when the runtime came from the provider's default.
    /// </summary>
    public bool RuntimeDefaulted { get; private set; }

    /// <summary>
    /// Z51, Z52: picks the first available entry of <paramref name="entries"/>. An entry is unavailable — all
    /// known before any side effect — when its model has no known context limit (C5, <see cref="KnowsModel"/>'s
    /// resolution), its runtime cannot run it, its provider has no key on this machine (<see cref="Runtimes.HasKey"/>),
    /// or, when <paramref name="family"/> is set (the tests role's, Z56), it is a model of another family: a chain
    /// that cannot satisfy the family refuses rather than fall back out of it. A model over its quota threshold is
    /// skipped like an unavailable one; when every model with a limit is over it, the last of them is used and the
    /// note names it. A quota read that fails assumes headroom (a note). Each skip is a note, and
    /// <see cref="Fallback"/> names the model that ran and why. A chain whose entries are ALL unavailable refuses
    /// (exit 2): with <paramref name="nameAll"/> every entry with its reason, else C5's refusal for the first. A
    /// single entry is never skipped past: its unknown limit is refused (exit 2, C5) before its quota is read. The
    /// skip notes go to <paramref name="notes"/>.
    /// </summary>
    public void Pick(IReadOnlyList<ChainEntry> entries, PriceBook prices, bool hasKey, List<string> notes, string? family = null, bool nameAll = false)
    {
        List<Skip> passed = [];
        List<(string Entry, string Why)> unavailable = [];
        Candidate? overQuota = null;
        string? overQuotaWhy = null;
        string? pendingSkip = null;
        bool skippedNoLimit = false;
        for (int i = 0; i < entries.Count; i++)
        {
            ChainEntry entry = entries[i];
            string shown = entry.ToString();
            (Provider info, string runtimeName, IRuntime runtime, bool defaulted) = RuntimeOf(prices, entry);
            if (UnavailableReason(entry, info, prices, runtimeName, family) is { } why)
            {
                // A single entry is refused here (C5 and the rest), before its quota is read.
                _ = entries.Count > 1 ? true : throw SingleEntryRefusal(entries[0], prices, why);
                passed.Add(new Skip(i, shown, why));
                unavailable.Add((shown, why));
                notes.Add($"skipped {shown}: {why}");
                skippedNoLimit |= why.StartsWith("no context limit", StringComparison.Ordinal);
                continue;
            }

            // A quota skip is noted once a later model is tried; the last over-quota model is used instead.
            notes.AddRange(pendingSkip is null ? [] : [pendingSkip]);
            string reason = (entries.Count, i) switch
            {
                (0, _) or (1, _) => string.Empty,
                (_, 0) => "first in chain",
                _ => "next in chain",
            };
            (string prov, string mdl) = PriceBook.Split(entry.Model);
            Candidate candidate = new(i, prov, mdl, shown, reason, Quota: null, runtimeName, runtime, defaulted);
            (bool ok, Candidate checkedOne, string? quotaWhy) = CheckQuota(candidate, info, hasKey, notes);
            if (ok)
            {
                Use(checkedOne, passed);
                return;
            }

            (overQuota, overQuotaWhy) = (checkedOne, quotaWhy);
            passed.Add(new Skip(i, shown, quotaWhy!));
            pendingSkip = $"skipped {shown}: {quotaWhy}";
        }

        if (overQuota is not null)
        {
            UseLastOverQuota(overQuota, overQuotaWhy, passed, skippedNoLimit, prices, notes);
            return;
        }

        throw AllUnavailable(entries, prices, unavailable, nameAll);
    }

    /// <summary>
    /// The picked model's fill gauge (<see cref="FillGauge.ForLaunch(ContextLine, string, string, string)"/>):
    /// an unknown limit refuses the launch with exit 2 (C5).
    /// </summary>
    public FillGauge Gauge(PriceBook prices) => FillGauge.ForLaunch(_line, RuntimeName, Provider, prices.ResolveAlias(Provider, Model));

    /// <summary>
    /// The provider, runtime and runtime-default of one chain entry: the entry's own <c>{runtime, model}</c> (Z51)
    /// when it names one, else the policy's for its provider (--runtime, then runtimeByProvider[provider], then the
    /// profile's runtime, then the provider's default).
    /// </summary>
    private (Provider Info, string RuntimeName, IRuntime Runtime, bool Defaulted) RuntimeOf(PriceBook prices, ChainEntry entry)
    {
        Provider info = prices.Provider(PriceBook.Split(entry.Model).Provider);
        if (entry.Runtime is { } named)
        {
            return (info, named, Runtimes.Get(named), false);
        }

        (string name, IRuntime runtime, bool defaulted) = _policy.For(info);
        return (info, name, runtime, defaulted);
    }

    /// <summary>
    /// Why an entry is unavailable (Z52), or null when it can run: a model of another family than the tests role's
    /// (Z56), a runtime that cannot run it, no key for its provider on this machine, no known context limit (C5).
    /// </summary>
    private string? UnavailableReason(ChainEntry entry, Provider info, PriceBook prices, string runtimeName, string? family)
    {
        (string prov, string mdl) = PriceBook.Split(entry.Model);
        if (family is not null && prov != family)
        {
            return $"not the {family} family (Z56)";
        }

        if (CannotRun(prices, prov, runtimeName) is { } cannot)
        {
            return cannot;
        }

        if (!Runtimes.HasKey(info))
        {
            return $"no key for provider {prov}";
        }

        return FillGauge.LimitFor(_line, runtimeName, prov, prices.ResolveAlias(prov, mdl)).IsKnown
            ? null
            : $"no context limit (add a window entry to {ContextLine.FileName})";
    }

    /// <summary>
    /// Why <paramref name="runtimeName"/> cannot run a model of <paramref name="provider"/> (Z52), or null when it
    /// can: the claude runtime reaches Anthropic and any provider with an Anthropic-compatible endpoint
    /// (<see cref="Launcher.DefaultRuntime"/>'s rule), and no other runtime cannot. A family-alias model on a
    /// non-claude runtime stays where the launch refuses it today: after the pick (<see cref="LaunchRun.CheckModelRefusals"/>).
    /// </summary>
    private static string? CannotRun(PriceBook prices, string provider, string runtimeName)
    {
        return runtimeName is "claude" && provider is not "anthropic" && prices.Provider(provider).AnthropicBaseUrl is null
            ? $"the claude runtime cannot run {provider} models (no Anthropic-compatible endpoint in the price book)"
            : null;
    }

    private void Use(Candidate c, IReadOnlyList<Skip> passed)
    {
        (Provider, Model, Reason, QuotaBefore) = (c.Provider, c.Model, c.Reason, c.Quota);
        (RuntimeName, Runtime, RuntimeDefaulted) = (c.RuntimeName, c.Runtime, c.RuntimeDefaulted);
        // Z53: the fallback names the model that ran and why — the entries from the chain's head up to this one,
        // with the reason the one before it was passed over. The entry that ended up used by the
        // last-over-threshold rule is not its own skip.
        List<Skip> skipped = [.. passed.Where(p => p.Index != c.Index)];
        Fallback = skipped.Count is 0
            ? string.Empty
            : $"fallback: {string.Join(" -> ", skipped.Select(s => s.Entry).Append(c.Shown))}: {skipped[^1].Why}";
    }

    /// <summary>
    /// The last over-threshold entry, used with its note (Z52's second softening; the first is
    /// <see cref="CheckQuota"/>'s read-failure headroom).
    /// </summary>
    private void UseLastOverQuota(Candidate overQuota, string? why, List<Skip> passed, bool skippedNoLimit, PriceBook prices, List<string> notes)
    {
        notes.Add(skippedNoLimit
            ? $"every model in the chain with a context limit is over its quota threshold; using {FillGauge.Key(overQuota.Provider, prices.ResolveAlias(overQuota.Provider, overQuota.Model))} ({why})"
            : $"every model in the chain is over its quota threshold; using the last ({why})");
        Use(overQuota, passed);
    }

    /// <summary>
    /// The refusal of a chain in which no entry is available (Z51), naming every entry and why. Without
    /// <paramref name="nameAll"/> (the profile chain of today), the C5 wording for the first entry is kept.
    /// </summary>
    private static LaunchException AllUnavailable(IReadOnlyList<ChainEntry> entries, PriceBook prices,
        IReadOnlyList<(string Entry, string Why)> unavailable, bool nameAll)
    {
        if (!nameAll)
        {
            return SingleEntryRefusal(entries[0], prices, unavailable.Count > 0 ? unavailable[0].Why : "no context limit (add a window entry to context-line.json)");
        }

        string named = string.Join("; ", unavailable.Select(u => $"{u.Entry}: {u.Why}"));
        return new LaunchException($"no available model in the chain (Z51): {named}; every entry needs a model this machine knows with a context limit (C5), a key, and a runtime that can run it");
    }

    /// <summary>
    /// The refusal of a chain of one unavailable entry: C5's wording when the reason is the context limit, else the reason.
    /// </summary>
    private static LaunchException SingleEntryRefusal(ChainEntry entry, PriceBook prices, string why)
    {
        (string prov, string mdl) = PriceBook.Split(entry.Model);
        if (why.StartsWith("no context limit", StringComparison.Ordinal))
        {
            return FillGauge.UnknownLimit(FillGauge.Key(prov, prices.ResolveAlias(prov, mdl)));
        }

        return new LaunchException($"no available model in the chain: {entry}: {why}");
    }

    /// <summary>
    /// The quota check of one model (after its limit check): usable when its billing reads no quota, when it has
    /// headroom, or when the read failed (noted; headroom assumed). Not usable when over its threshold, with why.
    /// </summary>
    private static (bool Ok, Candidate Candidate, string? Why) CheckQuota(Candidate c, Provider info, bool hasKey, List<string> notes)
    {
        if (Launcher.Billing(info, c.RuntimeName, hasKey) is not "subscription" || info.Quota is null)
        {
            return (true, c, null);
        }

        try
        {
            QuotaReading reading = Quota.Read(info);
            (bool ok, string? why) = Quota.Headroom(info, reading);
            return (ok, c with { Reason = why ?? string.Empty, Quota = reading }, why);
        }
        catch (Exception ex) when (Quota.IsReadFailure(ex))
        {
            notes.Add($"quota check for {c.Provider} failed ({ex.Message}); assuming headroom");
            return (true, c, null);
        }
    }

    /// <summary>
    /// One entry the pick passed over: its position in the chain, the entry as it was written, and why.
    /// </summary>
    private sealed record Skip(int Index, string Entry, string Why);

    private sealed record Candidate(int Index, string Provider, string Model, string Shown, string Reason,
                                    QuotaReading? Quota, string RuntimeName, IRuntime Runtime, bool RuntimeDefaulted);
}
