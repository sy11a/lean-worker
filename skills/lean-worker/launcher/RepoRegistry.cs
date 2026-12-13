// Spec Z14 (#326, D27): the registry is repositories.json in the lean-worker config directory — the operator's, strict,
// schema 1, written by `LeanWorker repo add <path>` and `LeanWorker repo trust <path>`. A repository is its git common
// directory's real path, resolved by the launcher's git after the workspace root is placed, so every linked worktree
// resolves to the same entry and a nested or planted repository to another. An entry holds the identity (gitCommonDir),
// the one write target a forge may use (backlog: owner/name), the digest that pins the repository's code-class values
// (codeDigest) and the operator's override for the repository. The top-level "defaults" is the operator's machine-wide
// tier. On v2 no tool shell can write the directory (FloorV2.ProtectedFolders covers it); on v1 the pin is a check
// against accident (the same-user boundary, #244).

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LeanWorker;

internal sealed partial class RepoRegistry
{
    public const string FileName = "repositories.json";

    [GeneratedRegex(@"^[a-f0-9]{64}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Digest();

    private readonly JsonObject _doc;

    private RepoRegistry(string file, JsonObject doc, Dictionary<string, RegistryEntry> entries, TierConfig? machine)
    {
        File = file;
        _doc = doc;
        Entries = entries;
        Machine = machine;
    }

    /// <summary>
    /// The registry file's path (it may not exist yet).
    /// </summary>
    public string File { get; }

    public IReadOnlyDictionary<string, RegistryEntry> Entries { get; }

    /// <summary>
    /// The operator's machine-wide tier ("defaults"), or null.
    /// </summary>
    public TierConfig? Machine { get; }

    public static RepoRegistry ForHost(RoleTable roles, VerifyPresets presets) => Load(ConfigDir.FromEnvironment().File(FileName), roles, presets);

    /// <summary>
    /// The registry of <paramref name="file"/>; an absent file is an empty registry, any other fault refuses (exit 2).
    /// </summary>
    public static RepoRegistry Load(string file, RoleTable roles, VerifyPresets presets)
    {
        byte[]? bytes = ConfigShape.ReadBytes(file, optional: true, FileName);
        JsonObject doc = bytes is null ? new JsonObject { ["schema"] = 1, ["repositories"] = new JsonObject() } : ConfigShape.Document(bytes, file, "defaults", "repositories");
        TierConfig? machine = ConfigShape.Object(doc, "defaults", file, string.Empty) is { } defaults ? TierConfig.Parse(defaults, file, TierConfig.MachineTier, roles, presets) : null;
        // Z50: a role an operator tier adds must be defined completely at that tier (there is no tier above it to
        // complete it): the same shape checks a roles.json role satisfies (RepoConfig.AddedLimits).
        if (machine is not null)
        {
            CheckAddedRoles(machine, roles, file);
        }

        Dictionary<string, RegistryEntry> entries = new(StringComparer.Ordinal);
        foreach ((string name, JsonNode? value) in ConfigShape.Object(doc, "repositories", file, string.Empty) ?? [])
        {
            string path = $"repositories.{name}";
            ConfigShape.Name(name, $"{ContextLine.Escape(file)}: the repository");
            JsonObject e = value as JsonObject ?? throw ConfigShape.Wrong(file, path, "an object", value);
            ConfigShape.Keys(e, file, path, "gitCommonDir", "backlog", "codeDigest", "override");
            string dir = ConfigShape.Str(e, "gitCommonDir", file, path) ?? throw new LaunchException($"{ContextLine.Escape(file)}: {path}.gitCommonDir is required");
            _ = Path.IsPathFullyQualified(dir) ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: {path}.gitCommonDir must be an absolute path");
            string? backlog = ConfigShape.Str(e, "backlog", file, path);
            string? digest = ConfigShape.Str(e, "codeDigest", file, path);
            _ = digest is null || Digest().IsMatch(digest) ? 0 : throw new LaunchException($"{ContextLine.Escape(file)}: {path}.codeDigest must be 64 lower-case hex characters");
            TierConfig? over = ConfigShape.Object(e, "override", file, path) is { } o ? TierConfig.Parse(o, file, TierConfig.OverrideTier, roles, presets) : null;
            if (over is not null)
            {
                CheckAddedRoles(over, roles, file);
            }

            entries[name] = new RegistryEntry(name, dir, backlog, digest, over);
        }

        return new RepoRegistry(file, doc, entries, machine);
    }

    /// <summary>
    /// Z50: every role this operator tier adds must be a complete definition (<see cref="RepoConfig.AddedLimits"/>).
    /// </summary>
    private static void CheckAddedRoles(TierConfig tier, RoleTable roles, string file)
    {
        foreach ((string name, RoleSetting setting) in tier.Roles)
        {
            if (!roles.Has(name))
            {
                _ = RepoConfig.AddedLimits(name, setting, $"{ContextLine.Escape(file)}: roles.{name}");
            }
        }
    }

    /// <summary>
    /// The entry whose identity is <paramref name="gitCommonDir"/> (a real path), or null.
    /// </summary>
    public RegistryEntry? Find(string gitCommonDir) => Entries.Values.FirstOrDefault(e => string.Equals(Path.TrimEndingDirectorySeparator(e.GitCommonDir), gitCommonDir, StringComparison.Ordinal));

    /// <summary>
    /// Every entry whose identity is <paramref name="gitCommonDir"/>: one is this repository's, more make the
    /// forge's coordinates ambiguous (Z24 refuses closed instead of an arbitrary pick).
    /// </summary>
    public IReadOnlyList<RegistryEntry> All(string? gitCommonDir)
    {
        return gitCommonDir is null
            ? []
            : [.. Entries.Values.Where(e => string.Equals(Path.TrimEndingDirectorySeparator(e.GitCommonDir), gitCommonDir, StringComparison.Ordinal))];
    }

    /// <summary>
    /// The repository's identity: the real path of its git common directory, asked of git from <paramref name="root"/>.
    /// Null when git cannot say (outside a repository, or git failing). Every linked worktree gives the same one.
    /// </summary>
    public static async Task<string?> IdentityAsync(string root)
    {
        string? common = (await Git.RunAsync(root, "rev-parse", "--git-common-dir").ConfigureAwait(false))?.Trim();
        return string.IsNullOrEmpty(common) ? null : RootRule.Real(Path.GetFullPath(Path.Combine(root, common)));
    }

    /// <summary>
    /// <c>repo add</c>: registers the repository at <paramref name="identity"/> under <paramref name="name"/>. An entry for the
    /// same identity refuses (already registered); the name of another repository refuses.
    /// </summary>
    public void Add(string name, string identity)
    {
        ConfigShape.Name(name, "the repository name");
        if (Find(identity) is { } existing)
        {
            throw new LaunchException($"already registered as \"{ContextLine.Escape(existing.Name)}\" ({ContextLine.Escape(identity)})");
        }

        JsonObject all = _doc["repositories"] as JsonObject ?? [];
        if (all.ContainsKey(name))
        {
            throw new LaunchException($"the name \"{ContextLine.Escape(name)}\" in {ContextLine.Escape(File)} is another repository's ({ContextLine.Escape(Entries[name].GitCommonDir)}); give this one a name with --name");
        }

        all[name] = new JsonObject { ["gitCommonDir"] = identity };
        _doc["repositories"] = all;
        Write();
    }

    /// <summary>
    /// <c>repo trust</c>: pins <paramref name="digest"/> (the SHA-256 of the repository's code-class values; null clears the
    /// pin) in the entry of <paramref name="identity"/>, and records the forge write target the file names (null: none).
    /// </summary>
    public void Pin(string identity, string? digest, string? backlog)
    {
        RegistryEntry entry = Find(identity) ?? throw new LaunchException($"{ContextLine.Escape(identity)} is not registered; run `LeanWorker repo add <path>` first");
        JsonObject e = (JsonObject)_doc["repositories"]![entry.Name]!;
        _ = e.Remove("codeDigest");
        if (digest is not null)
        {
            e["codeDigest"] = digest;
        }

        if (backlog is not null)
        {
            e["backlog"] = backlog;
        }

        Write();
    }

    private void Write()
    {
        string dir = Path.GetDirectoryName(File)!;
        _ = Directory.CreateDirectory(dir);
        string temp = File + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
        System.IO.File.WriteAllText(temp, _doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, Json.Utf8);
        if (!OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        System.IO.File.Move(temp, File, overwrite: true);
    }
}
