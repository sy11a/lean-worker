using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The model a launch runs and its runtime: the first model of the chain with a known context limit (spec C5)
/// and quota headroom. Loaded before any side effect of the launch: <see cref="Load"/> reads
/// <c>context-line.json</c> (an invalid file refuses the launch, C3) and the runtime policy, <see cref="Pick"/>
/// picks the model and <see cref="Gauge"/> resolves its limit (an unknown one refuses the launch, C5).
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
    /// Picks the model of <paramref name="chain"/>. In a chain of more than one, a model with no known limit is
    /// skipped like one it cannot use, before its quota is read; when no model has a limit, the launch is refused
    /// (exit 2) for the first. A single model is never skipped: its unknown limit is refused (exit 2, C5) before
    /// its quota is read. A model over its quota threshold is skipped; when every model with a limit is over
    /// it, the last of them is used and the note names it. The skip notes go to <paramref name="notes"/>.
    /// </summary>
    public void Pick(IReadOnlyList<string> chain, PriceBook prices, bool hasKey, List<string> notes)
    {
        Candidate? chosen = null;
        Candidate? overQuota = null;
        string? overQuotaWhy = null;
        string? pendingSkip = null;
        bool skippedNoLimit = false;
        for (int i = 0; i < chain.Count && chosen is null; i++)
        {
            (string prov, string mdl) = PriceBook.Split(chain[i]);
            Provider info = prices.Provider(prov);
            (string runtimeName, IRuntime runtime, bool defaulted) = _policy.For(info);
            string id = prices.ResolveAlias(prov, mdl);
            if (!FillGauge.LimitFor(_line, runtimeName, prov, id).IsKnown)
            {
                // A single model is refused here (C5), before its quota is read.
                _ = chain.Count > 1 ? true : throw FillGauge.UnknownLimit(FillGauge.Key(prov, id));
                notes.Add($"skipped {FillGauge.Key(prov, id)}: no context limit (add a window entry to {ContextLine.FileName})");
                skippedNoLimit = true;
                continue;
            }

            // A quota skip is noted once a later model is tried; the last over-quota model is used instead.
            notes.AddRange(pendingSkip is null ? [] : [pendingSkip]);
            string reason = (chain.Count, i) switch
            {
                (0, _) or (1, _) => string.Empty,
                (_, 0) => "first in chain",
                _ => "next in chain",
            };
            Candidate candidate = new(prov, mdl, reason, Quota: null, runtimeName, runtime, defaulted);
            (bool ok, Candidate checkedOne, string? why) = CheckQuota(candidate, info, hasKey, notes);
            chosen = ok ? checkedOne : null;
            (overQuota, overQuotaWhy) = ok ? (overQuota, overQuotaWhy) : (checkedOne, why);
            pendingSkip = ok ? null : $"skipped {chain[i]}: {why}";
        }

        if (chosen is null && overQuota is not null)
        {
            notes.Add(skippedNoLimit
                ? $"every model in the chain with a context limit is over its quota threshold; using {FillGauge.Key(overQuota.Provider, prices.ResolveAlias(overQuota.Provider, overQuota.Model))} ({overQuotaWhy})"
                : $"every model in the chain is over its quota threshold; using the last ({overQuotaWhy})");
            chosen = overQuota;
        }

        Use(chosen ?? throw FirstUnknown(chain, prices));
    }

    /// <summary>
    /// The picked model's fill gauge (<see cref="FillGauge.ForLaunch(ContextLine, string, string, string)"/>):
    /// an unknown limit refuses the launch with exit 2 (C5).
    /// </summary>
    public FillGauge Gauge(PriceBook prices) => FillGauge.ForLaunch(_line, RuntimeName, Provider, prices.ResolveAlias(Provider, Model));

    private void Use(Candidate c)
    {
        (Provider, Model, Reason, QuotaBefore) = (c.Provider, c.Model, c.Reason, c.Quota);
        (RuntimeName, Runtime, RuntimeDefaulted) = (c.RuntimeName, c.Runtime, c.RuntimeDefaulted);
    }

    /// <summary>
    /// The C5 refusal of a chain in which no model has a known limit: the first model's.
    /// </summary>
    private static LaunchException FirstUnknown(IReadOnlyList<string> chain, PriceBook prices)
    {
        (string prov, string mdl) = PriceBook.Split(chain.Count > 0 ? chain[0] : string.Empty);
        return FillGauge.UnknownLimit(FillGauge.Key(prov, prices.ResolveAlias(prov, mdl)));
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

    private sealed record Candidate(string Provider, string Model, string Reason, QuotaReading? Quota,
                                    string RuntimeName, IRuntime Runtime, bool RuntimeDefaulted);
}
