using System.Text.Json.Nodes;

namespace LeanWorker;

/// <summary>
/// What one launch does with the repository's <c>.lean-worker/config.json</c> (Z1-Z4, D24, D28): reads it once from the placed
/// workspace root (a later gate round keeps round 1's frozen read), checks the command line against it, hands the role's
/// ceilings to the launch as a profile (the closed model: the file's roles replace <c>--profile</c>), and hashes the launcher's
/// own configuration files before and after the worker so a change ends the run out-of-scope.
/// </summary>
internal sealed class LaunchConfig
{
    private RepoConfig? _repo;
    private Dictionary<string, string> _before = [];

    /// <summary>
    /// Whether the repository has a config.json (the launch is then not run by a profile).
    /// </summary>
    public bool Active => _repo is not null;

    /// <summary>
    /// The file's path, null when the repository has none.
    /// </summary>
    public string? File => _repo?.File;

    /// <summary>
    /// The SHA-256 of the file's bytes, null when the repository has none.
    /// </summary>
    public string? Sha256 => _repo?.Sha256;

    /// <summary>
    /// The digest of the file's code-class values, null when it has none.
    /// </summary>
    public string? CodeDigest => _repo?.CodeDigest;

    /// <summary>
    /// The configuration files the worker changed (empty before <see cref="CompareAsync"/> and when none changed).
    /// </summary>
    public IReadOnlyList<string> Changed { get; private set; } = [];

    /// <summary>
    /// Z2, Z3: reads the file from <paramref name="workspaceRoot"/> once for the chain (kept on <paramref name="options"/>),
    /// before the profile, the price book or any side effect; with the file a <c>--profile</c> launch refuses and the command
    /// line is checked as a lookup tier, not an authority (Z12).
    /// </summary>
    public async Task ReadAsync(Options options, string workspaceRoot, List<string> notes)
    {
        if (workspaceRoot.Length is 0)
        {
            return;
        }

        if (!options.RepoConfigRead)
        {
            options.RepoConfig = await RepoConfig.ReadAsync(workspaceRoot).ConfigureAwait(false);
            options.RepoConfigRead = true;
        }

        _repo = options.RepoConfig;
        string role = options.Role ?? "code";
        if (_repo is null)
        {
            _ = options.Role is null ? 0 : throw new LaunchException("--role names a role of the repository's .lean-worker/config.json, and this repository has none");
            return;
        }

        _ = options.Profile is null ? 0 : throw new LaunchException("--profile refused: this repository configures roles (.lean-worker/config.json); launch with --role");
        _ = _repo.KnowsRole(role) ? 0 : throw new LaunchException($"--role {ContextLine.Escape(role)}: unknown role (the roles: {string.Join(", ", _repo.RoleNamesAll())}); the operator adds one in {RoleTable.FileName} of the config directory, a repository adds one in its config.json's roles section (Z50)");
        _repo.CheckCli(options, role);
        notes.Add($"config: {_repo.File} (sha256 {_repo.Sha256[..12]}, role {role})");
    }

    /// <summary>
    /// Z50: the role as the tiers leave it (its tools, command patterns, permission mode, budget — and its chain,
    /// <see cref="EffectiveRole.Chain"/>, which no tier builds in: Z51's launch refusal names the way to set one).
    /// Null when the repository has no config.json.
    /// </summary>
    public EffectiveRole? Role(string? name) => _repo?.Role(name ?? "code");

    /// <summary>
    /// Z56: the paths the repository's effective <c>tests</c> role declares, or null when it declares none.
    /// </summary>
    public IReadOnlyList<string>? TestsPaths() => Role("tests")?.Paths;

    /// <summary>
    /// The effective worktree policy (Z30, Z35; lookup, Z10 per key), or null when the repository has no file.
    /// </summary>
    internal (string? Default, string? Base, string? PullRequest)? WorktreePolicy() => _repo?.WorktreePolicy();

    /// <summary>
    /// The effective <c>review.crossFamily</c> (lookup, Z10: the first tier that sets it), or null.
    /// </summary>
    public bool? CrossFamily() => _repo?.CrossFamily();

    /// <summary>
    /// Z1 (D24): the role's ceilings as the profile the launch reads, so no <c>allowedTools</c> widens the floor and no gate argv
    /// runs as the user; null when the repository has no file.
    /// </summary>
    public JsonObject? RoleProfile(string? role) => _repo?.RoleProfile(role ?? "code");

    /// <summary>
    /// Z65: the verify pipeline's gate spec — this launcher calling <c>verify --tier fast</c> after a worker, its report
    /// under the runs root's <c>inbox/</c> (the runs root absolutized here, so the caller passes what it holds). Null
    /// when the repository has no file or its effective pipeline is empty: no gate, as today. The gate's chain and trust
    /// checks are unchanged.
    /// </summary>
    public GateSpec? VerifyGate(string workspaceRoot, string runsRoot)
    {
        if (_repo is null)
        {
            return null;
        }

        string runsRootAbsolute = Path.GetFullPath(Path.IsPathFullyQualified(runsRoot) ? runsRoot : Path.Combine(workspaceRoot, runsRoot));
        return GateSpec.FromPipeline(_repo, runsRootAbsolute);
    }

    /// <summary>
    /// Z3: an unknown model or family refuses before any side effect.
    /// </summary>
    public void CheckModels(PriceBook prices, ModelChain models) => _repo?.CheckModels(prices, models);

    /// <summary>
    /// Z2: the summary names the file's SHA-256 (<c>config_sha256</c>) and the digest of its code-class values.
    /// </summary>
    public void AddTo(JsonObject summary)
    {
        if (_repo is null)
        {
            return;
        }

        summary["config_sha256"] = _repo.Sha256;
        summary["config_digest"] = _repo.CodeDigest;
        AddChanged(summary);
    }

    private void AddChanged(JsonObject summary)
    {
        if (Changed.Count is 0)
        {
            return;
        }

        summary["config_changed"] = new JsonArray([.. Changed.Select(path => (JsonNode)path)]);
    }

    /// <summary>
    /// Z4: the files as they are before the worker starts.
    /// </summary>
    public async Task SnapshotAsync(string runsRoot, string workspaceRoot, string invokingRoot) =>
        _before = await HashFilesAsync(runsRoot, workspaceRoot, invokingRoot).ConfigureAwait(false);

    /// <summary>
    /// Z4: after the worker, the same files hashed again; a file that differs (changed, created, deleted or unreadable) is
    /// named and the run ends out-of-scope.
    /// </summary>
    public async Task CompareAsync(string runsRoot, string workspaceRoot, string invokingRoot, List<string> notes)
    {
        Dictionary<string, string> after = await HashFilesAsync(runsRoot, workspaceRoot, invokingRoot).ConfigureAwait(false);
        Changed = [.. _before.Where(file => !after.TryGetValue(file.Key, out string? now) || !string.Equals(now, file.Value, StringComparison.Ordinal)).Select(file => file.Key).Order(StringComparer.Ordinal)];
        foreach (string path in Changed)
        {
            notes.Add($"config-changed: {EvidenceBlock.OneLine(path)}");
        }
    }

    /// <summary>
    /// The files whose change ends a run out-of-scope whether or not a gate runs: config.json, profiles.json and prices.json,
    /// in the runs root and in the workspace's own .lean-worker (a worktree's copies are the worker's) and the invoking
    /// repository's.
    /// </summary>
    private static async Task<Dictionary<string, string>> HashFilesAsync(string runsRoot, string workspaceRoot, string invokingRoot)
    {
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        string invoking = invokingRoot.Length > 0 ? Path.Combine(invokingRoot, ".lean-worker") : string.Empty;
        foreach (string folder in new[] { runsRoot, Path.Combine(workspaceRoot, ".lean-worker"), invoking }.Where(name => name.Length > 0))
        {
            foreach (string name in new[] { RepoConfig.FileName, "profiles.json", "prices.json" })
            {
                string path = Path.GetFullPath(Path.Combine(folder, name));
                if (!hashes.ContainsKey(path))
                {
                    hashes[path] = PluginPins.Entry(path) is null ? "-" : await FileHash.OfAsync(path).ConfigureAwait(false);
                }
            }
        }

        return hashes;
    }
}
