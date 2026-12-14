// Spec Z1-Z3, Z10-Z14 (#326, D24-D29): a repository's configuration as a launch sees it. ReadAsync reads
// <workspace root>/.lean-worker/config.json once, before any side effect, from the placed root only — never the runs root as
// such, never the cwd's own .lean-worker, never through a link — strictly (TierConfig.Parse), finds the repository's registry
// entry by its git common directory's real path, and lays the tiers over each other: command line > the operator's override
// for this repository > the repository's file > the operator's machine-wide default > the built-in default (lookup, Z10);
// no tier loosens the tier above it (authority, Z11: a number is the minimum, a list a subset, a chain a sub-chain, an enum
// the stricter value). The built-in tier is roles.json and the launcher's own ceilings. A key of the registered or the pinned
// class needs the registry's word (Z13). The command line is a lookup tier, not an authority (Z12, CheckCli).
// Slice 2 parses and classifies all five sections and enforces the refusals; what a chain, a pipeline or a review class DOES is
// the later slices' (Effective* are their seam).

using System.Globalization;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal sealed class RepoConfig
{
    public const string FileName = "config.json";

    /// <summary>
    /// The budget a launch without a stated one gets when the role's ceiling allows it (today's default).
    /// </summary>
    internal const decimal DefaultBudgetUsd = 2m;

    private static readonly string[] _modeOrder = ["plan", "manual", "dontAsk", "acceptEdits", "auto", "bypassPermissions"];

    private RepoConfig(string root, string file, string sha256, TierConfig repo, TierConfig? over, TierConfig? machine, RegistryEntry? entry, string? identity,
        RoleTable roles, VerifyPresets presets, RepoRegistry registry)
    {
        Root = root;
        File = file;
        Sha256 = sha256;
        Repo = repo;
        Override = over;
        Machine = machine;
        Entry = entry;
        Identity = identity;
        Roles = roles;
        Presets = presets;
        Registry = registry;
    }

    public string Root { get; }

    public string File { get; }

    /// <summary>
    /// The SHA-256 of the file's bytes (lower-case hex): what <c>status.json</c> records as <c>config_sha256</c>.
    /// </summary>
    public string Sha256 { get; }

    public TierConfig Repo { get; }

    public TierConfig? Override { get; }

    public TierConfig? Machine { get; }

    public RegistryEntry? Entry { get; }

    /// <summary>
    /// The repository's identity (its git common directory's real path), null when git could not say.
    /// </summary>
    public string? Identity { get; }

    public RoleTable Roles { get; }

    public VerifyPresets Presets { get; }

    /// <summary>
    /// The operator's registry the entry was found in (never null after a read): the forge coordinates' source
    /// (Z24) — <see cref="Backlog.For"/> counts this identity's entries, so an ambiguous registry refuses closed
    /// instead of an arbitrary pick.
    /// </summary>
    internal RepoRegistry Registry { get; }

    /// <summary>
    /// The digest of the code-class values (null when the file has none): what <c>repo trust</c> pins.
    /// </summary>
    public string? CodeDigest => Repo.CodeDigest();

    /// <summary>
    /// Z50: whether a launch may name the role — a built-in one, or one a tier adds.
    /// </summary>
    internal bool KnowsRole(string name) => Roles.Has(name) || Authority().Any(t => t.Roles.ContainsKey(name));

    /// <summary>
    /// Every role a launch may name: the table's, then the tiers' additions, in name order.
    /// </summary>
    internal IReadOnlyList<string> RoleNamesAll() => [.. Roles.Names.Union(RoleNames(), StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Z50: the shape checks a role a tier ADDS must satisfy at the tier that defines it — the keys of one tier,
    /// as a roles.json role's are: tools, commands and maxBudgetUsd (the pull-request ceiling caps the number);
    /// permissionMode stays the operator's key, and a chain is never built in (Z51: the launch refuses without one,
    /// with the way to set it). The message keeps the "unknown role" wording of a role no tier defines completely.
    /// </summary>
    internal static RoleLimits AddedLimits(string role, RoleSetting s, string at)
    {
        List<string> missing = [];
        if (s.Tools is null) { missing.Add("tools"); }
        if (s.Commands is null) { missing.Add("commands"); }
        if (s.MaxBudgetUsd is null) { missing.Add("maxBudgetUsd"); }
        return missing.Count is 0
            ? new RoleLimits([.. s.Tools!], s.MaxBudgetUsd!.Value, s.PermissionMode ?? Launcher.PermissionModes[0], chain: s.Chain)
            : throw new LaunchException($"{at}: unknown role (Z50: a tier may add one, and the tier that names it must give it the shape of a roles.json role); {at} lacks {string.Join(", ", missing)} — set tools, commands and maxBudgetUsd there (a chain comes from a tier's roles.{role}.chain; no chain is built in)");
    }

    /// <summary>
    /// The path of the repository's file under <paramref name="root"/>: the placed workspace root's own
    /// <c>.lean-worker</c>, whatever the runs root is.
    /// </summary>
    public static string PathIn(string root) => Path.Combine(root, ".lean-worker", FileName);

    /// <summary>
    /// Reads the repository's file at the placed <paramref name="root"/>: null when there is none (the repository runs as
    /// today). A file that is there is read strictly and every refusal that needs no model or price is raised here (exit 2).
    /// </summary>
    public static async Task<RepoConfig?> ReadAsync(string root, RoleTable? roles = null, VerifyPresets? presets = null, RepoRegistry? registry = null, bool checkClasses = true)
    {
        string folder = Path.Combine(root, ".lean-worker");
        string file = PathIn(root);
        if (PluginPins.Entry(folder) is not { } dir)
        {
            return null;
        }

        if (dir.Type is not EntryType.Directory)
        {
            // Never through a link: a .lean-worker that is a link is looked through only to find out whether it would hand over a file.
            return PluginPins.Entry(file) is null && !System.IO.File.Exists(file)
                ? null
                : throw new LaunchException($"{ContextLine.Escape(folder)} is not a plain folder (a symbolic link or a file); the repository's {FileName} is never read through a link (Z2)");
        }

        byte[]? bytes = ConfigShape.ReadBytes(file, optional: true, FileName);
        if (bytes is null)
        {
            return null;
        }

        roles ??= RoleTable.ForHost();
        presets ??= VerifyPresets.ForHost();
        TierConfig repo = TierConfig.Parse(ConfigShape.Document(bytes, file, "backlog", "worktree", "roles", "verify", "review"), file, TierConfig.RepositoryTier, roles, presets);
        registry ??= RepoRegistry.ForHost(roles, presets);
        string? identity = await RepoRegistry.IdentityAsync(root).ConfigureAwait(false);
        RegistryEntry? entry = identity is null ? null : registry.Find(identity);
        RepoConfig config = new(root, file, ConfigShape.Sha256(bytes), repo, entry?.Override, registry.Machine, entry, identity, roles, presets, registry);
        config.Validate(checkClasses);
        return config;
    }

    /// <summary>
    /// Z11, Z13: the authority rule over every tier, then the trust class of every key; the first failure refuses (exit 2).
    /// </summary>
    private void Validate(bool checkClasses)
    {
        foreach (string role in RoleNames())
        {
            ValidateRole(role);
        }

        ValidateReview();
        foreach ((string key, string cls, string? refusal) in checkClasses ? Classes() : [])
        {
            _ = refusal is null ? 0 : throw new LaunchException($"{ContextLine.Escape(File)}: {key} is of the {cls} class and is refused: {refusal}");
        }
    }

    /// <summary>
    /// Z11 for one role: each tier, most authority first, may only narrow what the tiers above it left. A role a
    /// tier adds (Z50) gets its limits from the first tier that names it — which must define it completely
    /// (<see cref="AddedLimits"/>) — and the tiers below narrow it; no built-in role is shadowed: the four built-ins
    /// keep the table as their ceiling.
    /// </summary>
    private void ValidateRole(string role)
    {
        bool builtin = Roles.Has(role);
        RoleLimits? limits = null;
        foreach (TierConfig tier in Authority())
        {
            if (!tier.Roles.TryGetValue(role, out RoleSetting? setting))
            {
                continue;
            }

            string at = $"{ContextLine.Escape(tier.File)}: roles.{role}";
            if (!builtin)
            {
                limits ??= AddedLimits(role, setting, at);
            }
            else
            {
                limits ??= new RoleLimits([.. Roles.Get(role).Tools], Roles.Get(role).MaxBudgetUsd, Roles.Get(role).PermissionMode, chain: null);
            }

            Narrow(limits, setting, at);
        }
    }

    private static void Narrow(RoleLimits limits, RoleSetting s, string where)
    {
        if (s.Tools is not null)
        {
            string wider = s.Tools.Find(tool => !limits.Tools.Contains(tool, StringComparer.OrdinalIgnoreCase)) ?? string.Empty;
            _ = wider.Length is 0 ? 0 : throw new LaunchException($"{where}.tools names \"{ContextLine.Escape(wider)}\", which the tiers above (the role's {string.Join(", ", limits.Tools)}) do not allow: no tier loosens the tier above it (Z11)");
            limits.Tools = [.. s.Tools];
        }

        if (s.MaxBudgetUsd is { } budget)
        {
            _ = budget <= limits.Budget ? 0 : throw new LaunchException($"{where}.maxBudgetUsd is {budget.ToString(CultureInfo.InvariantCulture)}, over the {limits.Budget.ToString(CultureInfo.InvariantCulture)} the tiers above allow (Z11)");
            limits.Budget = budget;
        }

        if (s.PermissionMode is { } mode)
        {
            _ = Rank(mode) <= Rank(limits.Mode) ? 0 : throw new LaunchException($"{where}.permissionMode {mode} is looser than {limits.Mode}, which the tiers above set (Z11)");
            limits.Mode = mode;
        }

        NarrowChain(limits, s.Chain, where);
    }

    private static void NarrowChain(RoleLimits limits, List<ChainEntry>? chain, string where)
    {
        if (chain is null)
        {
            return;
        }

        if (limits.Chain is { } allowed)
        {
            string extra = chain.Find(entry => !allowed.Exists(known => known.Model == entry.Model))?.Model ?? string.Empty;
            _ = extra.Length is 0 ? 0 : throw new LaunchException($"{where}.chain names \"{ContextLine.Escape(extra)}\", a model the tiers above do not allow: a chain holds only models they allow (Z11)");
        }

        limits.Chain = chain;
    }

    private void ValidateReview()
    {
        TierConfig[] operators = [.. Authority().Where(tier => tier != Repo)];
        if (RoundsMajor(operators) is { } above && Repo.Review?.RoundsMajor is { } rounds && rounds > above)
        {
            throw new LaunchException($"{ContextLine.Escape(File)}: review.rounds.major is {rounds.ToString(CultureInfo.InvariantCulture)}, over the {above.ToString(CultureInfo.InvariantCulture)} the operator allows (Z11)");
        }

        if (Repo.Review?.CrossFamily is false && Array.Exists(operators, tier => tier.Review?.CrossFamily is true))
        {
            throw new LaunchException($"{ContextLine.Escape(File)}: review.crossFamily is false, but the operator requires it (Z11: the stricter value)");
        }

        // Z70 (D36): the operator's machine-wide minimum classes cannot be answered with none — a repository that
        // names one of them with an empty glob list refuses (Z11: no tier loosens the tier above it). The operator's
        // override fixing a repository's globs needs no check here: lookup puts the override first.
        foreach (string cls in MinimumClasses())
        {
            if (Repo.Review?.Classes?.TryGetValue(cls, out List<string>? globs) is true && globs.Count is 0)
            {
                throw new LaunchException($"{ContextLine.Escape(File)}: review.classes.{ContextLine.Escape(cls)} is none, but the operator's machine-wide minimum requires it (Z11: the operator's minimum classes cannot be set to none)");
            }
        }
    }

    private static int? RoundsMajor(IEnumerable<TierConfig> tiers) => tiers.Min(tier => tier.Review?.RoundsMajor);

    private static int Rank(string mode) => Array.IndexOf(_modeOrder, mode);

    /// <summary>
    /// The tiers in authority order, the one with the most authority first: the operator's machine-wide default, the operator's
    /// override for this repository, the repository's file (the built-in tier, the roles table, is above them all).
    /// </summary>
    private IEnumerable<TierConfig> Authority() => new[] { Machine, Override, Repo }.OfType<TierConfig>();

    /// <summary>
    /// The tiers in lookup order, the first that sets a value first: override, repository, machine.
    /// </summary>
    private IEnumerable<TierConfig> Lookup() => new[] { Override, Repo, Machine }.OfType<TierConfig>();

    private IEnumerable<string> RoleNames() => Authority().SelectMany(t => t.Roles.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>
    /// Z13: the repository's keys of the registered and the pinned classes, each with the reason the registry does not
    /// cover it (null: honoured).
    /// </summary>
    internal IEnumerable<(string Key, string Class, string? Refusal)> Classes()
    {
        if (Repo.Backlog?.Repository is { } target)
        {
            yield return ("backlog.repository", "registered", TargetRefusal(target));
        }

        foreach ((string key, _) in Repo.CodeValues())
        {
            yield return (key, "pinned", PinRefusal());
        }
    }

    private string? TargetRefusal(string target)
    {
        if (Entry is null)
        {
            return NoEntry("registered");
        }

        if (Entry.Backlog is null)
        {
            return $"the registry entry \"{Entry.Name}\" records no write target; run `LeanWorker repo trust {Root}`";
        }

        return string.Equals(Entry.Backlog, target, StringComparison.Ordinal) ? null : $"the registry entry \"{Entry.Name}\" approves {Entry.Backlog}, not {target}";
    }

    /// <summary>
    /// Z16, Z20-Z24: the backlog source's verdict, resolved as a filing would resolve it (the adapter of the
    /// section). A <c>github</c> source resolves through the registry (the forge half of slice 6) or refuses
    /// closed with its own word; an unknown provider refuses naming what is supported (the parse refuses it
    /// first; this fails closed).
    /// </summary>
    private string SourceVerdict()
    {
        try
        {
            IBacklog adapter = Backlog.For(this);
            return adapter is FilesBacklog files ? $"honoured (files under {ContextLine.Escape(files.Root)})" : "honoured";
        }
        catch (LaunchException ex)
        {
            return "refused: " + ex.Message;
        }
    }

    private string? PinRefusal()
    {
        if (Entry is null)
        {
            return NoEntry("pinned");
        }

        if (Entry.CodeDigest is null)
        {
            return $"the registry entry \"{Entry.Name}\" holds no pin; run `LeanWorker repo trust {Root}`";
        }

        return string.Equals(Entry.CodeDigest, CodeDigest, StringComparison.Ordinal)
            ? null
            : $"the code-class values changed since the pin of the registry entry \"{Entry.Name}\"; review them and run `LeanWorker repo trust {Root}`";
    }

    private string NoEntry(string cls)
    {
        string pin = cls is "pinned" ? $" and `LeanWorker repo trust {Root}`" : string.Empty;
        string unnamed = Identity is null ? " (git could not name this repository's common directory)" : string.Empty;
        return $"a key of the {cls} class needs this repository in the operator's registry ({RepoRegistry.FileName} of the config directory); run `LeanWorker repo add {Root}`{pin}{unnamed}";
    }

    /// <summary>
    /// Z3: each model a chain names resolves (an alias included) to a model with a known context limit (C5), and each
    /// <c>family</c> is a provider of the price book; anything else refuses (exit 2), before any side effect.
    /// </summary>
    public void CheckModels(PriceBook prices, ModelChain models)
    {
        foreach (TierConfig tier in Authority())
        {
            foreach ((string role, RoleSetting s) in tier.Roles)
            {
                foreach (ChainEntry entry in s.Chain ?? [])
                {
                    if (!models.KnowsModel(entry.Model, entry.Runtime, prices))
                    {
                        throw new LaunchException($"{ContextLine.Escape(tier.File)}: roles.{role}.chain names \"{ContextLine.Escape(entry.Model)}\", which this machine does not know with a context limit (C5; add a window entry to {ContextLine.FileName}, or a price)");
                    }
                }

                if (s.Family is { } family && !prices.HasProvider(family))
                {
                    throw new LaunchException($"{ContextLine.Escape(tier.File)}: roles.{role}.family \"{ContextLine.Escape(family)}\" is not a provider of the price book");
                }
            }
        }
    }

    /// <summary>
    /// The role as the tiers leave it (Z11: the lowest tier that sets a narrowing key is the effective one, since none may
    /// loosen the tier above; the other keys go by lookup, Z10). A role a tier added (Z50) has no table entry: its
    /// shape is what the tiers define (Validate holds them to it), its ceiling the pull-request limit, and its mode
    /// the launcher's default until the operator narrows it.
    /// </summary>
    public EffectiveRole Role(string name)
    {
        Role? builtin = Roles.Has(name) ? Roles.Get(name) : null;
        List<RoleSetting> settings = [.. Lookup().Select(t => t.Roles.GetValueOrDefault(name)).OfType<RoleSetting>()];
        RoleSetting[] narrowing = [.. Authority().Select(t => t.Roles.GetValueOrDefault(name)).OfType<RoleSetting>()];
        IReadOnlyList<string> tools = narrowing.LastOrDefault(s => s.Tools is not null)?.Tools ?? builtin?.Tools ?? [];
        decimal? budget = narrowing.Min(s => s.MaxBudgetUsd);
        string mode = narrowing.Select(s => s.PermissionMode).OfType<string>().Append(builtin?.PermissionMode ?? Launcher.PermissionModes[0]).MinBy(m => Rank(m))!;
        IReadOnlyList<string> own = builtin?.Commands ?? [];
        List<string> commands = [.. own, .. settings.SelectMany(s => s.Commands ?? []).Distinct(StringComparer.Ordinal).Except(own, StringComparer.Ordinal)];
        return new EffectiveRole(name, tools, commands, mode, builtin?.MaxBudgetUsd ?? RoleTable.BudgetLimit, budget, settings.Select(s => s.Effort).FirstOrDefault(e => e is not null),
            narrowing.LastOrDefault(s => s.Chain is not null)?.Chain, settings.Select(s => s.Family).FirstOrDefault(f => f is not null),
            settings.Select(s => s.Paths).FirstOrDefault(p => p is not null));
    }

    /// <summary>
    /// The role as the profile keys a launch reads (<c>effort</c>, <c>tools</c>, <c>allowedTools</c>, <c>maxBudgetUsd</c>,
    /// <c>permissionMode</c>): the repository's roles stand in for <c>--profile</c> (Z1). A budget the tiers did not state is
    /// today's default when the role's ceiling allows it. The role's chain is NOT here (no chain is built in, Z51):
    /// the launch resolves it from the effective role (<c>RepoConfig.Role(name).Chain</c>). Z62: the worker's command
    /// patterns are the role's own plus the effective pipeline's implied patterns (<see cref="ImpliedPatterns"/> —
    /// the presets' own, derived by the launcher, never written by the repository), so the floor admits exactly what
    /// a verify step runs.
    /// </summary>
    public JsonObject RoleProfile(string name)
    {
        EffectiveRole role = Role(name);
        List<string> patterns = [.. role.Commands, .. ImpliedPatterns()];
        JsonObject profile = new()
        {
            ["tools"] = new JsonArray([.. role.Tools.Select(tool => (JsonNode)tool)]),
            ["allowedTools"] = new JsonArray([.. patterns.Distinct(StringComparer.Ordinal).Select(pattern => (JsonNode)pattern)]),
            ["maxBudgetUsd"] = role.Budget ?? Math.Min(DefaultBudgetUsd, role.Ceiling),
            ["permissionMode"] = role.PermissionMode,
        };
        if (role.Effort is not null)
        {
            profile["effort"] = role.Effort;
        }

        return profile;
    }

    /// <summary>
    /// The effective stacks (lookup: override, repository, machine), or none.
    /// </summary>
    public IReadOnlyList<string> Stacks() => Lookup().Select(t => t.Stacks).FirstOrDefault(s => s is not null) ?? [];

    /// <summary>
    /// The effective <c>review.crossFamily</c> (lookup, Z10: the first tier that sets it), or null.
    /// </summary>
    public bool? CrossFamily() => Lookup().Select(t => t.Review?.CrossFamily).FirstOrDefault(v => v is not null);

    /// <summary>
    /// The effective worktree policy (Z30, Z35; lookup per key, Z10): what a launch without a key gets
    /// (<c>default</c>), the ref a keyed worktree is created from on first use (<c>base</c>), and the
    /// pull-request unit of a train (<c>pullRequest</c>, train by default). Null where no tier set the key.
    /// </summary>
    internal (string? Default, string? Base, string? PullRequest) WorktreePolicy()
    {
        return (Lookup().Select(t => t.Worktree?.Default).FirstOrDefault(v => v is not null),
                Lookup().Select(t => t.Worktree?.Base).FirstOrDefault(v => v is not null),
                Lookup().Select(t => t.Worktree?.PullRequest).FirstOrDefault(v => v is not null));
    }

    /// <summary>
    /// Z70: the effective class globs (lookup per class, Z10: the operator's override fixes the repository's globs,
    /// the machine tier holds the minimum classes' defaults), keyed in name order. A class any tier names is here,
    /// even with an empty glob list (none by paths; the task sources may still name it).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReviewClasses()
    {
        SortedDictionary<string, IReadOnlyList<string>> classes = new(StringComparer.Ordinal);
        foreach (TierConfig tier in Lookup())
        {
            foreach ((string cls, List<string> globs) in tier.Review?.Classes ?? [])
            {
                if (!classes.ContainsKey(cls))
                {
                    classes.Add(cls, globs);
                }
            }
        }

        return classes;
    }

    /// <summary>
    /// Z70: the operator's machine-wide minimum classes — the classes the machine tier names. They are required
    /// whatever the change carries, and a repository cannot answer one with none (<see cref="ValidateReview"/>).
    /// </summary>
    internal IReadOnlyList<string> MinimumClasses()
    {
        List<string> minimum = [];
        foreach (TierConfig tier in Authority())
        {
            if (tier != Repo && tier.Review?.Classes is { } classes)
            {
                minimum.AddRange(classes.Keys);
            }
        }

        return [.. minimum.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Z71: the effective <c>review.rounds.major</c> — the repository's under the operator's (the read refused an
    /// over-ceiling one), else the operator's, else the built-in ceiling. The ceiling is the most any tier may set.
    /// </summary>
    internal int RoundsMajor()
    {
        return Repo.Review?.RoundsMajor
            ?? Authority().Where(t => t != Repo).Select(t => t.Review?.RoundsMajor).FirstOrDefault(v => v is not null)
            ?? TierConfig.MajorRoundsCeiling;
    }

    /// <summary>
    /// Z72: the effective <c>review.minors</c> (lookup, Z10) — where minors go: <c>backlog</c> (filed) or
    /// <c>report</c> (kept in the report, the verdict says <c>minors: not filed</c>). Null where no tier set it:
    /// the report keeps them, exactly as for <c>report</c>.
    /// </summary>
    internal string? MinorsTarget() => Lookup().Select(t => t.Review?.Minors).FirstOrDefault(v => v is not null);

    /// <summary>
    /// The ids of the effective pipeline's steps (Z61): the stacks' required presets, the operator's additions and the
    /// repository's steps, less what the operator waived (a repository adds, only the operator waives).
    /// </summary>
    public IReadOnlyList<string> PipelineSteps()
    {
        List<string> steps = [.. Stacks().SelectMany(s => Presets.GetFamily(s).Required)];
        steps.AddRange(Authority().SelectMany(t => t.Steps ?? []).Select(s => s.Id));
        string[] waived = [.. Authority().SelectMany(t => t.Waive ?? []).Select(w => w.Step)];
        return [.. steps.Distinct(StringComparer.Ordinal).Where(s => !waived.Contains(s, StringComparer.Ordinal))];
    }

    /// <summary>
    /// The command patterns the effective pipeline's presets imply (Z62: the worker's patterns are these plus the
    /// role's own — <see cref="RoleProfile"/> carries the join; a repository never writes one).
    /// </summary>
    public IReadOnlyList<string> ImpliedPatterns() => [.. PipelineSteps().Select(id => Presets.Find(id)).OfType<Preset>().SelectMany(p => p.Commands).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The repository's path-to-unit maps (Z64): the repository's file only, null when it gave none. The operator's
    /// tiers cannot (the parse refuses the key there).
    /// </summary>
    public IReadOnlyList<UnitMap>? Units() => Repo.Units;

    /// <summary>
    /// A pipeline step's effective settings (lookup, Z10: the first tier that names it): the <c>affected</c> and
    /// <c>tiers</c> a repository's or the operator's <c>verify.steps</c> entry gives the preset, or the defaults for a
    /// step the stacks' required set contributes without an entry.
    /// </summary>
    public StepSetting Step(string id)
    {
        return Lookup().Select(t => t.Steps).OfType<List<StepSetting>>().SelectMany(s => s).FirstOrDefault(s => s.Id == id)
            ?? new StepSetting(Preset: id, Affected: false, Name: null, Command: null, Tiers: null, Failure: null, Network: null, Host: null);
    }

    /// <summary>
    /// Z12: the command line is a lookup tier, not an authority. In a repository with the file an option that would loosen
    /// what the tiers allow refuses (exit 2): <c>--max-budget-usd</c> over the ceiling, an <c>--allow</c> the effective
    /// allowlist lacks, <c>--tools</c> wider than the role's, <c>--permission-mode</c> bypassPermissions (or looser than the
    /// role's), and <c>--no-gate</c> where steps are required.
    /// </summary>
    public void CheckCli(Options o, string roleName)
    {
        EffectiveRole role = Role(roleName);
        decimal ceiling = role.Budget ?? role.Ceiling;
        if (o.MaxBudgetUsd is { } budget && budget > ceiling)
        {
            throw new LaunchException($"--max-budget-usd {budget.ToString(CultureInfo.InvariantCulture)} is over the ceiling {ceiling.ToString(CultureInfo.InvariantCulture)} of role {roleName} in this repository (the command line is a lookup tier, not an authority; Z12)");
        }

        // Z55's join point: the effective allowlist is the role's patterns plus the pipeline's (Z62's derivation,
        // the same join RoleProfile carries into the worker's floor).
        string[] allowed = [.. role.Commands, .. ImpliedPatterns()];
        if (o.AllowedTools.Find(p => !allowed.Contains(p, StringComparer.Ordinal)) is { } pattern)
        {
            throw new LaunchException($"--allow \"{ContextLine.Escape(pattern)}\" is not in the effective allowlist of role {roleName} in this repository (Z12; a repository's explicit patterns are pinned, the operator's roles.json holds the role's)");
        }

        if (o.Tools?.Find(t => !role.Tools.Contains(t, StringComparer.OrdinalIgnoreCase)) is { } tool)
        {
            throw new LaunchException($"--tools names {ContextLine.Escape(tool)}, wider than the tools of role {roleName} in this repository ({string.Join(", ", role.Tools)}; Z12)");
        }

        if (o.PermissionMode is "bypassPermissions")
        {
            throw new LaunchException("--permission-mode bypassPermissions is refused in a repository that configures roles (Z12)");
        }

        if (o.PermissionMode is { } mode && Rank(mode) > Rank(role.PermissionMode))
        {
            throw new LaunchException($"--permission-mode {ContextLine.Escape(mode)} is looser than {role.PermissionMode}, the mode of role {roleName} in this repository (Z12)");
        }

        _ = o.NoGate && PipelineSteps().Count > 0
            ? throw new LaunchException($"--no-gate is refused: this repository requires verify steps ({string.Join(", ", PipelineSteps())}); only the operator waives one (Z12)")
            : 0;
    }

    /// <summary>
    /// Z16: every key of every tier with its effective value, the tier it came from, its trust class and the verdict.
    /// </summary>
    public IReadOnlyList<KeyLine> Lines()
    {
        List<KeyLine> lines = [];
        Dictionary<string, string> classes = Classes().ToDictionary(c => c.Key, c => c.Refusal is null ? "honoured" : "refused: " + c.Refusal, StringComparer.Ordinal);
        if (Repo.Backlog is not null)
        {
            classes["backlog.source"] = SourceVerdict();
        }

        foreach (string role in RoleNames())
        {
            // Z50: a role a tier added has no table entry; the tiers defined it (Validate holds them to it).
            Role b = Roles.Has(role) ? Roles.Get(role) : new Role(role, [], [], Launcher.PermissionModes[0], RoleTable.BudgetLimit);
            EffectiveRole e = Role(role);
            lines.Add(Line($"roles.{role}.tools", string.Join(',', e.Tools), TierOf(role, s => s.Tools is not null, last: true), classes));
            lines.Add(Line($"roles.{role}.maxBudgetUsd", (e.Budget ?? b.MaxBudgetUsd).ToString(CultureInfo.InvariantCulture), TierOf(role, s => s.MaxBudgetUsd is not null, last: true), classes));
            lines.Add(Line($"roles.{role}.permissionMode", e.PermissionMode, TierOf(role, s => s.PermissionMode is not null, last: true), classes));
            lines.Add(Line($"roles.{role}.commands", string.Join(' ', e.Commands), TierOf(role, s => s.Commands is not null, last: false), classes));
            foreach ((string key, string? value, Func<RoleSetting, bool> set) in new (string, string?, Func<RoleSetting, bool>)[]
            {
                ("chain", e.Chain is null ? null : string.Join(" -> ", e.Chain), s => s.Chain is not null),
                ("effort", e.Effort, s => s.Effort is not null),
                ("family", e.Family, s => s.Family is not null),
                ("paths", e.Paths is null ? null : string.Join(',', e.Paths), s => s.Paths is not null),
            })
            {
                lines.Add(value is null ? new KeyLine($"roles.{role}.{key}", "unset", "-", "free", key is "chain" ? "unset (no chain is built in; a launch that needs one refuses, naming this key)" : "unset") : Line($"roles.{role}.{key}", value, TierOf(role, set, last: key is "chain"), classes));
            }
        }

        AddSection(lines, classes);
        return lines;
    }

    private void AddSection(List<KeyLine> lines, Dictionary<string, string> classes)
    {
        foreach (TierConfig t in Lookup())
        {
            // Every key a tier sets is listed under that tier; the effective one is the first of these lines in lookup order.
            string name = t.Tier;
            if (t.Backlog is { } backlog)
            {
                AddBacklog(lines, backlog, name, classes);
            }

            if (t.Worktree is { } worktree)
            {
                foreach ((string key, string? value) in new[] { ("default", worktree.Default), ("base", worktree.Base), ("pullRequest", worktree.PullRequest) })
                {
                    AddIfSet(lines, $"worktree.{key}", value, name, classes);
                }
            }

            AddIfSet(lines, "verify.stacks", t.Stacks is null ? null : string.Join(',', t.Stacks), name, classes);
            foreach (StepSetting step in t.Steps ?? [])
            {
                string value = step.Preset is not null ? $"preset{(step.Affected ? " (affected)" : string.Empty)}" : string.Join(' ', step.Command!);
                lines.Add(Line($"verify.steps[{step.Id}]", value, name, classes, step.Command is null ? null : $"verify.steps[{step.Name}].command"));
            }

            foreach (Waiver waiver in t.Waive ?? [])
            {
                lines.Add(Line($"verify.waive[{waiver.Step}]", waiver.Reason, name, classes));
            }

            if (t.Review is { } review)
            {
                AddReview(lines, review, name, classes);
            }
        }
    }

    private static void AddBacklog(List<KeyLine> lines, BacklogSetting backlog, string name, Dictionary<string, string> classes)
    {
        lines.Add(Line("backlog.source", backlog.Provider, name, classes));
        lines.Add(Line("backlog.provider", backlog.Provider, name, classes));
        AddIfSet(lines, "backlog.repository", backlog.Repository, name, classes);
        AddIfSet(lines, "backlog.root", backlog.Root, name, classes);
        foreach ((string label, string value) in backlog.Labels ?? [])
        {
            lines.Add(Line($"backlog.labels.{label}", value, name, classes));
        }
    }

    private static void AddReview(List<KeyLine> lines, ReviewSetting review, string name, Dictionary<string, string> classes)
    {
        foreach ((string cls, List<string> globs) in review.Classes ?? [])
        {
            lines.Add(Line($"review.classes.{cls}", string.Join(',', globs), name, classes));
        }

        AddIfSet(lines, "review.rounds.major", review.RoundsMajor?.ToString(CultureInfo.InvariantCulture), name, classes);
        AddIfSet(lines, "review.minors", review.Minors, name, classes);
        AddIfSet(lines, "review.crossFamily", review.CrossFamily?.ToString(CultureInfo.InvariantCulture).ToLowerInvariant(), name, classes);
    }

    private static void AddIfSet(List<KeyLine> lines, string key, string? value, string tier, Dictionary<string, string> classes)
    {
        if (value is null)
        {
            return;
        }

        lines.Add(Line(key, value, tier, classes));
    }

    private string TierOf(string role, Func<RoleSetting, bool> set, bool last)
    {
        IEnumerable<TierConfig> order = last ? Authority().Reverse() : Lookup();
        return order.FirstOrDefault(t => t.Roles.TryGetValue(role, out RoleSetting? s) && set(s))?.Tier ?? "built-in";
    }

    /// <summary>
    /// One line of <see cref="Lines"/>; <paramref name="classKey"/> is the key's name in <see cref="Classes"/> when it differs.
    /// </summary>
    private static KeyLine Line(string key, string value, string tier, Dictionary<string, string> classes, string? classKey = null)
    {
        string k = classKey ?? key;
        return new KeyLine(key, value, tier, ClassOf(k), Verdict(k, tier, classes));
    }

    private static string ClassOf(string key)
    {
        if (key is "backlog.repository")
        {
            return "registered";
        }

        bool pinned = key.EndsWith(".commands", StringComparison.Ordinal)
            || (key.StartsWith("verify.steps[", StringComparison.Ordinal) && (key.EndsWith(".command", StringComparison.Ordinal) || key.EndsWith(".network", StringComparison.Ordinal) || key.EndsWith(".host", StringComparison.Ordinal)));
        return pinned ? "pinned" : "free";
    }

    private static string Verdict(string key, string tier, Dictionary<string, string> classes)
    {
        if (tier is TierConfig.RepositoryTier)
        {
            return classes.GetValueOrDefault(key, "honoured");
        }

        return tier is "built-in" ? "honoured (the launcher's own)" : "honoured (the operator's own)";
    }
}
