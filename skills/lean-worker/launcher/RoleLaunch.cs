using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// The launch's role (Z50-Z53, Z56): the name the run record carries (never the session's metadata — I4's shape
/// is unchanged), the role as the tiers leave it — its chain (Z51: none is built in), its family, its declared
/// test paths — and the run <c>--review-of</c> names with the coder family it implies. Everything the role decides
/// for one launch, resolved once before any side effect; every refusal here is exit 2. Z54's seam: a mid-run
/// hand-over (#127) would read <see cref="Chain"/> and the same availability rule; nothing here builds it.
/// </summary>
internal sealed class RoleLaunch
{
    private RoleLaunch(string name, EffectiveRole? role, string? file, List<ChainEntry> chain, string? coderFamily, string? reviewOf, IReadOnlyList<string>? testsPaths)
    {
        Name = name;
        Role = role;
        File = file;
        Chain = chain;
        CoderFamily = coderFamily;
        ReviewOf = reviewOf;
        _testsPaths = testsPaths ?? [];
    }

    /// <summary>
    /// The role of a launch outside the roles model (the repository has no config.json): the record's
    /// <c>role</c> is the default, no chain rule applies, the profile chain stands.
    /// </summary>
    public static readonly RoleLaunch Inactive = new(name: "code", role: null, file: null, chain: [], coderFamily: null, reviewOf: null, testsPaths: null);

    private readonly IReadOnlyList<string> _testsPaths;

    /// <summary>
    /// The role of the whole launch (Z50): <c>--role</c>, else <c>code</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The role as the tiers leave it; null when the repository has no config.json.
    /// </summary>
    public EffectiveRole? Role { get; }

    /// <summary>
    /// The repository's config.json the role was read from (null outside the roles model).
    /// </summary>
    public string? File { get; }

    /// <summary>
    /// The launch's chain of entries (Z50): the role's once <see cref="ResolveChain"/> ran.
    /// </summary>
    public List<ChainEntry> Chain { get; private set; } = [];

    /// <summary>
    /// The role's whole chain, whatever the pick sees (<see cref="Chain"/> collapses to the pinned entry on a gate
    /// round after round 1 and on a continuation): the escalate line's <see cref="Next"/> reads this one (D34).
    /// </summary>
    public List<ChainEntry> FullChain { get; private set; } = [];

    /// <summary>
    /// Z56: the provider of the run <see cref="ReviewOf"/> names (the coder's family), or null.
    /// </summary>
    public string? CoderFamily { get; }

    /// <summary>
    /// Z56: the run this launch reviews (its resolved path), or null.
    /// </summary>
    public string? ReviewOf { get; }

    /// <summary>
    /// The run this launch reviews by its run id (the summary's <c>review_of</c>), or null.
    /// </summary>
    public string? ReviewOfRun => ReviewOf is null ? null : ContinueFrom.RunOf(ReviewOf);

    /// <summary>
    /// Z52: picks the launch's model — the first available entry of the chain that is available
    /// (<see cref="ModelChain.Pick"/>), the tests family applied when this launch runs the tests role (Z56), and
    /// every role launch naming all unavailable entries at its refusal (Z51). Returns the pick's fallback line (Z53).
    /// </summary>
    public string Pick(ModelChain models, PriceBook prices, bool hasKey, List<string> notes)
    {
        models.Pick(Chain, prices, hasKey, notes, TestsFamily, nameAll: Active);
        return models.Fallback;
    }

    /// <summary>
    /// The chain entry after the one that ran, for the escalate line — the entries of the capped provider skipped
    /// on a cap-classified end (issue #401); null when none is left. The mid-run hand-over that reads this same
    /// chain is #127's (Z54); nothing here builds it.
    /// </summary>
    public string? Next(bool capped, string provider, string model)
    {
        return capped
            ? Launcher.NextEntryInChainSkippingProvider(FullChain, provider, model, provider)
            : Launcher.NextEntryInChain(FullChain, provider, model);
    }

    /// <summary>
    /// Whether the launch runs the roles model (the repository has a config.json).
    /// </summary>
    public bool Active => Role is not null;

    /// <summary>
    /// Z56: the family a tests launch's picked model must be (roles.tests.family), or null.
    /// </summary>
    public string? TestsFamily => Name is "tests" ? Role?.Family : null;

    /// <summary>
    /// Z56: the declared test paths this role keeps none of (a run over one ends out-of-scope).
    /// </summary>
    public IReadOnlyList<string> ForbiddenPaths { get; private set; } = [];

    /// <summary>
    /// The declared test paths the run wrote (Z56: the run ends out-of-scope, each file named).
    /// </summary>
    public List<string> OutOfScope { get; } = [];

    /// <summary>
    /// The launch's role: <c>--role</c> resolved (default <c>code</c>) against the repository's effective roles;
    /// the run it reviews (<c>--review-of</c>, Z56) resolved with it — a run of the roles model only, its summary
    /// read once for the coder's family. A continuation across roles refuses here (Z56: a run keeps its role).
    /// </summary>
    public static async Task<RoleLaunch> ForAsync(Options o, LaunchConfig config, JsonObject? prevSummary, List<string> notes)
    {
        string name = o.Role ?? "code";
        EffectiveRole? role = config.Role(name);
        if (role is null)
        {
            // LaunchConfig.ReadAsync refused an explicit --role without the file; the record still carries a role.
            _ = o.ReviewOf is null ? 0 : throw new LaunchException("--review-of reviews a run of the roles model (Z56), and this repository has no .lean-worker/config.json");
            return Inactive;
        }

        RefuseRoleChange(o, prevSummary, name);
        (string? coder, string? reviewOf) = await ReviewOfAsync(o, notes).ConfigureAwait(false);
        return new RoleLaunch(name, role, config.File, [], coder, reviewOf, config.TestsPaths())
        {
            Continued = ContinuedPick(o, prevSummary),
        };
    }

    /// <summary>
    /// Z54: the model a continuation runs — the previous run's, as its summary names it. A continuation of a run that
    /// names none refuses unless <c>--model</c> is given (exit 2): the orchestrator's explicit act.
    /// </summary>
    private static ChainEntry? ContinuedPick(Options o, JsonObject? prevSummary)
    {
        if (o.ContinueFrom is null || prevSummary is null || o.Model is not null)
        {
            return null;
        }

        return Json.Str(prevSummary, "provider") is { Length: > 0 } provider && Json.Str(prevSummary, "model") is { Length: > 0 } model
            ? new ChainEntry(Runtime: Json.Str(prevSummary, "runtime") is { Length: > 0 } runtime ? runtime : null, Model: $"{provider}/{model}")
            : throw new LaunchException($"--continue-from: the run at {o.ContinueFrom} names no model in its summary.json; a continuation runs the previous run's model (Z54), so name one with --model");
    }

    /// <summary>
    /// Z54: the chain entry the pick ran — a gate chain's next round runs it again, never a fresh pick.
    /// </summary>
    public ChainEntry? Picked { get; private set; }

    /// <summary>
    /// The next gate round's context carrying round 1's pick (Z54): the one the chain already carries, else this launch's.
    /// </summary>
    public GateContext Carry(GateContext next, GateContext? current, string fallback) =>
        next with { Picked = current?.Picked ?? Picked, Fallback = Fallback(current, fallback) };

    /// <summary>
    /// N3: the fallback text a round reports. Round 1's survives only where the pin is in effect (a roles-model
    /// launch whose context carries round 1's pick, so this round did not pick afresh); a profile chain re-picks
    /// each round and reports its own (possibly empty) text, exactly as before the roles model.
    /// </summary>
    public string Fallback(GateContext? current, string own) =>
        own.Length is 0 && Active && current?.Picked is not null ? current.Fallback ?? string.Empty : own;

    /// <summary>
    /// Records the pick: the chain's own entry that names the model, else a plain one.
    /// </summary>
    public void RecordPick(string provider, string model, string runtimeName) =>
        Picked = Pinned(Chain, provider, model, runtimeName);

    /// <summary>
    /// The entry that ran: the one naming the model on the runtime that ran it (an entry of another runtime is a
    /// different entry), else one of the model leaving the runtime to the policy, else a plain one.
    /// </summary>
    internal static ChainEntry Pinned(List<ChainEntry> chain, string provider, string model, string runtimeName)
    {
        ChainEntry? entry = chain.Find(e => PriceBook.Split(e.Model) == (provider, model) && string.Equals(e.Runtime, runtimeName, StringComparison.Ordinal))
            ?? chain.Find(e => PriceBook.Split(e.Model) == (provider, model) && e.Runtime is null);
        return entry ?? new ChainEntry(Runtime: runtimeName, Model: $"{provider}/{model}");
    }

    /// <summary>
    /// Z54: the previous run's model a continuation runs, or null.
    /// </summary>
    public ChainEntry? Continued { get; private init; }

    /// <summary>
    /// Z56: a run keeps its role — a continuation across roles refuses, before any side effect.
    /// </summary>
    private static void RefuseRoleChange(Options o, JsonObject? prevSummary, string name)
    {
        if (o.ContinueFrom is null || prevSummary is null)
        {
            return;
        }

        string prevRole = Json.Str(prevSummary, "role") ?? "code";
        _ = string.Equals(prevRole, name, StringComparison.Ordinal) ? 0
            : throw new LaunchException($"--continue-from: the run at {o.ContinueFrom} has role {prevRole}; a run keeps its role (Z56) — continue it with --role {prevRole}");
    }

    /// <summary>
    /// Z56: the run <c>--review-of</c> names, resolved like a continuation (a run id through the run index), its
    /// summary read once for the coder's family (the provider the record names).
    /// </summary>
    private static async Task<(string? Coder, string? ReviewOf)> ReviewOfAsync(Options o, List<string> notes)
    {
        await o.ResolveReviewOfAsync().ConfigureAwait(false);
        if (o.ReviewOf is null)
        {
            return (null, null);
        }

        string? text = ContinueFrom.RunFileText(o.ReviewOf, o.ReviewOfRun, ContinueFrom.SummaryFile)
            ?? throw new LaunchException($"--review-of needs a finished run dir (summary.json): {o.ReviewOf}");
        string coder = Json.Str(Json.ParseLenient(text).AsObject(), "provider")
            ?? throw new LaunchException($"--review-of: the run at {o.ReviewOf} names no provider in its summary.json; the coder's family cannot be read");
        notes.Add($"review-of {ContinueFrom.RunOf(o.ReviewOf)} (coder family {coder})");
        return (coder, o.ReviewOf);
    }

    /// <summary>
    /// Z50, Z51: the launch's chain, resolved once the price book's model check ran. <c>--model</c> is the first
    /// lookup tier and a chain of one; else the role's chain — no chain is built in, so a role whose tiers set
    /// none refuses (exit 2) naming the key to set; else today's profile chain (a chain, one model, or "sonnet").
    /// </summary>
    public void ResolveChain(string? modelOption, JsonObject? profile, GateContext? round = null)
    {
        if (modelOption is not null)
        {
            Chain = [new ChainEntry(Runtime: null, Model: modelOption)];
            FullChain = Chain;
            return;
        }

        // Z54, D34: a gate round after round 1 runs round 1's pick, and a continuation the previous run's model; a
        // change of model after a failure is the orchestrator's explicit act (--model), never a fresh pick here.
        FullChain = Active ? RoleChain() : ProfileChain(profile);
        Chain = Active && (round?.Picked ?? Continued) is { } pinned ? [pinned] : FullChain;
    }

    /// <summary>
    /// The role's chain (Z51): the launch refuses when the tiers set none, with the way to set it.
    /// </summary>
    private List<ChainEntry> RoleChain()
    {
        if (Role?.Chain is { Count: > 0 } chain)
        {
            return [.. chain];
        }

        throw new LaunchException($"role {Name} has no chain: no chain is built in (Z51); set roles.{Name}.chain in {File} (or the operator's tiers), e.g. \"chain\": [\"provider/model\"]");
    }

    /// <summary>
    /// Today's profile chain: the profile's chain of models, its one model, or "sonnet".
    /// </summary>
    private static List<ChainEntry> ProfileChain(JsonObject? profile)
    {
        if (profile?["model"] is JsonArray arr)
        {
            return [.. arr.Select(x => new ChainEntry(Runtime: null, Model: x!.GetValue<string>()))];
        }

        return [new ChainEntry(Runtime: null, Model: Json.Str(profile, "model") ?? "sonnet")];
    }

    /// <summary>
    /// Z56: the write scope of the launch with the declared test paths applied — a <c>tests</c> run writes only
    /// those (the command line may narrow it, never widen: the command line is a lookup tier, not an authority),
    /// and any other role keeps none of them. <paramref name="current"/> is what the options and the profile gave.
    /// </summary>
    public List<string>? Scope(List<string> cli, List<string>? current)
    {
        if (!Active || _testsPaths is not { Count: > 0 } declared)
        {
            return current;
        }

        if (Name is "tests")
        {
            return TestsScope(cli, declared);
        }

        if (cli.Find(p => WriteScope.InScope(p, declared)) is { } claimed)
        {
            throw new LaunchException($"--write-scope \"{ContextLine.Escape(claimed)}\" names a declared test path, which role {Name} does not write in this repository ({string.Join(", ", declared)}; Z56)");
        }

        ForbiddenPaths = declared;
        return current;
    }

    /// <summary>
    /// A tests run's write scope: the declared paths, or a command line that narrows them (never widens).
    /// </summary>
    private static List<string> TestsScope(List<string> cli, IReadOnlyList<string> declared)
    {
        if (cli.Count is 0)
        {
            return [.. declared];
        }

        return cli.Find(p => !WriteScope.InScope(p, declared)) is not { } outside
            ? cli
            : throw new LaunchException($"--write-scope \"{ContextLine.Escape(outside)}\" is outside the test paths role tests declares in this repository ({string.Join(", ", declared)}); a tests run writes only those (Z56)");
    }

    /// <summary>
    /// Z56: with <c>review.crossFamily</c> set, a <c>--review-of</c> reviewer of the coder's family refuses (the
    /// review rounds themselves are slice 5's, Z70-Z74 — this is the launcher's own refusal at its own door).
    /// </summary>
    public void RefuseCrossFamily(string provider, string model, bool? crossFamily)
    {
        _ = CoderFamily is null || crossFamily is not true || provider != CoderFamily ? 0
            : throw new LaunchException($"--review-of: the coder ran on {CoderFamily} and review.crossFamily requires a reviewer of another family (Z56); this launch picked {provider}/{model}");
    }

    /// <summary>
    /// Z53: the model line the wake of a chain-end carries — the model that ran and why; null when the chain's
    /// first entry ran.
    /// </summary>
    public static string? ModelLine(string provider, string model, string fallback) =>
        fallback.Length > 0 ? $"{provider}/{model} ({fallback})" : null;
}
