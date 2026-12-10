// Spec Z14, Z16 (#326): the two verbs of the per-repository configuration. `LeanWorker repo add [--name <n>] [<path>]` and
// `LeanWorker repo trust [<path>]` write the operator's registry (repositories.json in the lean-worker config directory);
// `LeanWorker config check [<path>]` prints, per key, the effective value, the tier it came from
// (cli|override|repository|machine|built-in — a check has no command line), the class it was honoured under or why it was
// refused, and the digest; exit 0, or 2 when anything is refused. All three read the repository the way a launch does: from
// the git root of the path, the file under its own .lean-worker, never through a link.

namespace LeanWorker;

internal static class ConfigCommand
{
    /// <summary>
    /// <c>repo add|trust</c>. A refusal is a <see cref="LaunchException"/> (exit 2).
    /// </summary>
    public static async Task<int> RepoAsync(string[] args, TextWriter output)
    {
        string verb = args.FirstOrDefault() ?? throw new LaunchException("repo needs a verb: add [--name <n>] [<path>] | trust [<path>]");
        string? name = null;
        string? path = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--name" && verb is "add")
            {
                name = i + 1 < args.Length ? args[++i] : throw new LaunchException("--name needs a value");
            }
            else if (path is null && !args[i].StartsWith("--", StringComparison.Ordinal))
            {
                path = args[i];
            }
            else
            {
                throw new LaunchException($"unexpected argument '{ContextLine.Escape(args[i])}'");
            }
        }

        string root = await RootOfAsync(path).ConfigureAwait(false);
        RoleTable roles = RoleTable.ForHost();
        VerifyPresets presets = VerifyPresets.ForHost();
        RepoRegistry registry = RepoRegistry.ForHost(roles, presets);
        string identity = await RepoRegistry.IdentityAsync(root).ConfigureAwait(false) ?? throw new LaunchException($"git could not name the common directory of {ContextLine.Escape(root)}: it is not a repository");
        return await (verb switch
        {
            "add" => AddAsync(root, name, identity, registry, output),
            "trust" => TrustAsync(root, identity, registry, roles, presets, output),
            _ => throw new LaunchException($"unknown repo verb '{ContextLine.Escape(verb)}' (add | trust)"),
        }).ConfigureAwait(false);
    }

    private static async Task<int> AddAsync(string root, string? name, string identity, RepoRegistry registry, TextWriter output)
    {
        string repoName = name ?? await Git.RepositoryNameAsync(root).ConfigureAwait(false) ?? throw new LaunchException("the repository has no name; give one with --name");
        registry.Add(repoName, identity);
        await output.WriteLineAsync($"registered {repoName}: {identity} in {registry.File}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> TrustAsync(string root, string identity, RepoRegistry registry, RoleTable roles, VerifyPresets presets, TextWriter output)
    {
        RegistryEntry entry = registry.Find(identity) ?? throw new LaunchException($"{identity} is not registered; run `LeanWorker repo add {root}` first");
        RepoConfig config = await RepoConfig.ReadAsync(root, roles, presets, registry, checkClasses: false).ConfigureAwait(false)
            ?? throw new LaunchException($"{ContextLine.Escape(RepoConfig.PathIn(root))} does not exist: nothing to trust");
        await output.WriteLineAsync($"trusting {config.File} for {entry.Name} ({identity}); this covers, and only this:").ConfigureAwait(false);
        foreach ((string key, System.Text.Json.Nodes.JsonNode value) in config.Repo.CodeValues())
        {
            await output.WriteLineAsync($"  code  {key} = {value.ToJsonString()}").ConfigureAwait(false);
        }

        string? target = config.Repo.Backlog?.Repository;
        if (target is not null)
        {
            await output.WriteLineAsync($"  write target  backlog.repository = {target}").ConfigureAwait(false);
        }

        string? digest = config.CodeDigest;
        registry.Pin(identity, digest, target);
        await output.WriteLineAsync(digest is null ? "no code-class value: no pin written" : $"pinned codeDigest {digest} in {registry.File}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// <c>config check [&lt;path&gt;]</c>: Z16.
    /// </summary>
    public static async Task<int> CheckAsync(string[] args, TextWriter output)
    {
        if (args is not ([] or ["check"] or ["check", _]))
        {
            throw new LaunchException("usage: config check [<path>]");
        }

        string root = await RootOfAsync(args.Length > 1 ? args[1] : null).ConfigureAwait(false);
        RepoConfig? config = await RepoConfig.ReadAsync(root, checkClasses: false).ConfigureAwait(false);
        if (config is null)
        {
            await output.WriteLineAsync($"no {RepoConfig.PathIn(root)}: this repository runs as today").ConfigureAwait(false);
            return 0;
        }

        await output.WriteLineAsync($"config: {config.File}").ConfigureAwait(false);
        await output.WriteLineAsync($"digest: sha256={config.Sha256} code={config.CodeDigest ?? "none"} registry={(config.Entry is null ? "not registered" : config.Entry.Name)}").ConfigureAwait(false);
        List<string> refusals = [];
        foreach (KeyLine line in config.Lines())
        {
            await output.WriteLineAsync($"{line.Key} = {line.Value}  [tier {line.Tier}] [class {line.Class}] {line.Verdict}").ConfigureAwait(false);
            if (line.Verdict.StartsWith("refused", StringComparison.Ordinal))
            {
                refusals.Add($"{line.Key}: {line.Verdict}");
            }
        }

        try
        {
            config.CheckModels(PriceBook.Load(Path.Combine(root, ".lean-worker"), explicitFile: null, adopting: true), ModelChain.Load(runtimeOption: null, profile: null));
        }
        catch (LaunchException ex)
        {
            refusals.Add(ex.Message);
        }

        foreach (string refusal in refusals)
        {
            await output.WriteLineAsync($"refused: {refusal}").ConfigureAwait(false);
        }

        return refusals.Count is 0 ? 0 : LaunchFailedExit;
    }

    private const int LaunchFailedExit = Program.LaunchFailedExitCode;

    private static async Task<string> RootOfAsync(string? path)
    {
        string full = Path.GetFullPath(path ?? Directory.GetCurrentDirectory());
        _ = Directory.Exists(full) ? 0 : throw new LaunchException($"no directory {ContextLine.Escape(full)}");
        return await RepoToken.RootAsync(full).ConfigureAwait(false) ?? full;
    }
}
