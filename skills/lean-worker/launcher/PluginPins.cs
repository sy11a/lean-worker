// Spec V3: the plugins of the v2 home's global config are pinned. Every entry of `plugin` and `plugins` (2.4.2 reads
// both) is a local plugin folder <home>/plugins/<name> whose content hash is listed for the server's version in
// opencode-versions.json; an npm plugin (name@version) is refused (D16: no npm plugin in the v2 home, as opencode
// would install it with bun into unhashed node_modules). The config has "update": "disable" and only the allowed
// top-level keys, its folder holds only opencode.json and service.json, <home>/.opencode is absent or empty, and the
// home root
// holds only the allow-listed entries (HomeEntries, ConfigHomeEntries, BinEntries, CacheHomeEntries, version folders under
// lib, the pinned plugin folders; no CacheRefusedNames in .cache/opencode, no .local/share/opencode/bin) plus the scratch
// a redirected HOME collects: the dotnet scratch defect 1 tolerates (DotnetScratch at the root, CacheDotnetScratch under
// .cache, each a folder only), the tool-scratch folders the tooling with its HOME in the home writes (ToolScratchFolders
// under .config and .cache, the #479 follow-up, each a folder only; CacheToolScratch adds Microsoft and lean-worker under
// .cache) and the #493 root families (RootToolScratchFolders, RootToolScratchFile — the policy: a tool family that writes
// under a redirected HOME gets its names on these lists, a list edit, never an outage), no ancestor
// of the home holds a node_modules, and a plugin folder is self-contained. The folder hash is one
// definition shared by `opencode2 install` and the launch check:
//   walk the folder without following a link; any entry that is not a regular file or a folder (a symlink included)
//   refuses; for each regular file in ordinal order of its relative path ('/' separators) feed
//   "<relative path>\0<lowercase sha256 hex of the file>\n" into one SHA-256; the hash is "sha256-<base64>".

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static class PluginPins
{
    /// <summary>
    /// The longest plugin folder name.
    /// </summary>
    public const int MaxNameLength = 100;

    /// <summary>
    /// The most entries the folder hash examines (one more refuses).
    /// </summary>
    public const int MaxEntries = 10_000;

    /// <summary>
    /// The deepest level below the plugin folder the folder hash examines (a deeper entry refuses).
    /// </summary>
    public const int MaxDepth = 32;

    /// <summary>
    /// The only entries the global config folder (<c>&lt;home&gt;/.config/opencode/</c>) may hold; any other one
    /// refuses an install and a launch. opencode reads more than <c>opencode.json</c> from this folder: other config
    /// files (<c>opencode.jsonc</c>, <c>config.json</c>), any <c>.ts</c>/<c>.js</c> file under <c>plugin/</c> or
    /// <c>plugins/</c> with no config entry (<c>HX-M7-plugin-load</c>, A2), and <c>agent/</c>, <c>command/</c>,
    /// <c>mode/</c> and <c>tool/</c> folders that change an agent's tools and permissions. So the folder is closed to
    /// a fixed list instead of a list of known dangers:
    /// <list type="bullet">
    /// <item><c>opencode.json</c>: the global config, written by <c>opencode2 install</c> and checked here (V3).</item>
    /// <item><c>service.json</c>: the server's port and password, written by <c>opencode2 install</c> (plan section 9).</item>
    /// </list>
    /// <c>package.json</c>, <c>bun.lock</c>, <c>node_modules</c> and <c>.gitignore</c> refuse like any other entry:
    /// opencode runs <c>bun install</c> in a config folder holding a <c>package.json</c> (its lifecycle scripts run, a
    /// lockfile can point anywhere, and nothing hashes <c>node_modules</c>), and no npm plugin is allowed (D16).
    /// </summary>
    public static readonly string[] ConfigFolderEntries = ["opencode.json", "service.json"];

    /// <summary>
    /// The one folder tolerated in <c>.config/opencode/</c> next to <see cref="ConfigFolderEntries"/>: <c>agent</c>,
    /// where the v2 server reads file-form agents (<c>agent/&lt;name&gt;.md</c>). Folder only; its entries are regular files only.
    /// </summary>
    public const string AgentFolder = "agent";

    /// <summary>
    /// The only entries the v2 home root may hold (V3); any other one, of any type (<c>bunfig.toml</c>, <c>.env</c>,
    /// <c>AGENTS.md</c>, <c>CLAUDE.md</c>, <c>.agents</c>, <c>opencode.json</c>, <c>package.json</c>,
    /// <c>node_modules</c>, ...), refuses an install and a launch. The server's working directory is the home, so
    /// opencode reads it as a project and the binary's runtime may read its own files there (<c>bunfig.toml</c> can
    /// preload code, <c>.env</c> can set variables the unit clears); a list of known dangers cannot be complete:
    /// <list type="bullet">
    /// <item><c>bin</c>, <c>lib</c>, <c>plugins</c>: folders, each closed to its own list (<see cref="BinEntries"/>,
    /// version folders, the pinned plugin folders).</item>
    /// <item><c>.config</c>: a folder holding only <see cref="ConfigHomeEntries"/>.</item>
    /// <item><c>.local</c>, <c>.cache</c>: folders of opencode's own data, covered by the 0.3 link walk;
    /// <c>.cache</c> holds only <see cref="CacheHomeEntries"/> and <c>.cache/opencode</c> none of
    /// <see cref="CacheRefusedNames"/>, and <c>.local/share/opencode/bin</c> is absent. The rest of the server's data
    /// folders is protected by the floor and the tool-shell sandbox (spec P1, section 8a: tool shells see the v2 home
    /// as an empty read-only folder, and the file tools are denied edits under it), not by this check.</item>
    /// <item><c>.opencode</c>: absent or an empty folder (a second global config folder).</item>
    /// <item><c>.gitconfig</c>: a regular file holding exactly the <c>[user]</c> name and email install writes
    /// (<see cref="GitIdentity.IsWrittenText"/>).</item>
    /// </list>
    /// Next to them the home root tolerates the scratch a redirected HOME collects: <see cref="DotnetScratch"/>, the
    /// folders a dotnet run with its HOME in the home writes (defect 1, #19-class), and the #493 root tool scratch
    /// (<see cref="RootToolScratchFolders"/> as folders, <see cref="RootToolScratchFile"/> as a regular file), each
    /// only in its tolerated type.
    /// </summary>
    public static readonly string[] HomeEntries = ["bin", "lib", "plugins", ".config", ".local", ".cache", ".opencode", GitConfigName];

    /// <summary>
    /// The dotnet scratch folders tolerated at the v2 home root (defect 1, #19-class), each only as a folder (a
    /// file or a link of that name refuses like any other entry): <c>.dotnet</c> holds the CLI's first-use
    /// sentinels and telemetry (DOTNET_CLI_HOME defaults to HOME), <c>.nuget</c> NuGet's user config and its
    /// default global packages folder. A process the launcher does not start runs dotnet with its HOME in the
    /// home — an orchestrator session's shell, or a launch whose own environment already sits in the home — and
    /// every such run made the next launch refuse (five operator cleanups in the 2026-12-17/18 sessionctl train).
    /// The folders hold no opencode config (nothing the server reads as a project: no <c>bunfig.toml</c>, no
    /// <c>.env</c>), they are not walked for links or hard links (only the six opencode folders are), and the
    /// tool shells cannot write them (the sandbox hides the home and gives them a HOME under the run dir).
    /// </summary>
    public static readonly string[] DotnetScratch = [".dotnet", ".nuget"];

    /// <summary>
    /// The dotnet scratch folder tolerated under <c>&lt;home&gt;/.cache/</c> (defect 1, #19-class), only as a
    /// folder: <c>Microsoft</c>, where a dotnet run with its HOME in the home keeps cache entries of its own. Bun's
    /// caches (<see cref="CacheRefusedNames"/>) are still refused; this folder holds nothing the server loads.
    /// </summary>
    public const string CacheDotnetScratch = "Microsoft";

    /// <summary>
    /// The git identity file of the v2 home (operator ruling G2), the only regular file <see cref="HomeEntries"/> allows.
    /// </summary>
    public const string GitConfigName = ".gitconfig";

    /// <summary>
    /// The tool-scratch entries tolerated in <c>&lt;home&gt;/.config/</c> and <c>&lt;home&gt;/.cache/</c> (#479
    /// follow-up), each only as a folder (a file or a link of one of the names refuses like any other entry):
    /// what tooling with its HOME in the v2 home writes under the XDG roots when it initializes — the server's
    /// language tooling (<c>go</c> (go's app-specific config under XDG_CONFIG_HOME), <c>goimports</c>, <c>go-build</c>
    /// (the build cache), <c>uv</c>, <c>uv-cache</c>, <c>uv-rust</c>) and, #493, the CLI families <c>gh</c> (its
    /// <c>.cache/gh</c> cache; the list is one, so its <c>.config/gh</c> config folder is tolerated too) and
    /// <c>incus</c> (<c>.config/incus</c> client config, <c>.cache/incus</c>). The policy (#493): a tool family that
    /// writes XDG entries under a redirected HOME gets its names on this list — a new family lands as a list edit,
    /// never as an outage (the overnight #493 refusals fail-closed every launch and the server with it). The unit's
    /// environment (GOCACHE, GOMODCACHE, GOPATH, GOENV, UV_CACHE_DIR, DOTNET_CLI_HOME under
    /// <see cref="ToolScratch.Variable"/>) now points the language tooling outside the home; these names tolerate
    /// what a server started from an older unit has already written, and
    /// <c>opencode2 check --home &lt;home&gt; --sweep</c> moves them out. They hold no opencode config (nothing
    /// the server reads as a project), are not walked for links, and the tool shells cannot write them (the
    /// sandbox hides the home).
    /// </summary>
    public static readonly string[] ToolScratchFolders = ["go", "goimports", "go-build", "uv", "uv-cache", "uv-rust", "gh", "incus"];

    /// <summary>
    /// The tool-scratch folders tolerated under <c>&lt;home&gt;/.cache/</c> in addition to
    /// <see cref="CacheHomeEntries"/>: <see cref="ToolScratchFolders"/>, the dotnet scratch
    /// <see cref="CacheDotnetScratch"/> and <c>lean-worker</c> (the folder the launcher's own v2-side tooling
    /// keeps under the cache home).
    /// </summary>
    public static readonly string[] CacheToolScratch = [.. ToolScratchFolders, CacheDotnetScratch, "lean-worker"];

    /// <summary>
    /// The tool-scratch folders tolerated at the v2 home root in addition to <see cref="DotnetScratch"/> (#493),
    /// each only as a folder (a file or a link of one of the names refuses like any other entry): what a tool with
    /// its HOME in the home writes there — <c>.aspnet</c> (ASP.NET DataProtection keys) and <c>.claude</c> (the
    /// claude CLI's folder). The policy is <see cref="ToolScratchFolders"/>'s (#493): a tool family that writes
    /// under a redirected HOME gets its names on the launcher's lists — a new family lands as a list edit, never
    /// as an outage. They hold no opencode config (nothing the server reads as a project), are not walked for
    /// links, and the tool shells cannot write them (the sandbox hides the home);
    /// <c>opencode2 check --home &lt;home&gt; --sweep</c> moves them out with the dotnet scratch.
    /// </summary>
    public static readonly string[] RootToolScratchFolders = [".aspnet", ".claude"];

    /// <summary>
    /// The one tool-scratch FILE tolerated at the v2 home root (#493): <c>.claude.json</c>, the state file the
    /// claude CLI writes next to its folder (<see cref="RootToolScratchFolders"/>) — only as a regular file (a
    /// folder or a link of that name refuses, like any other entry). The sweep moves folders only, so a sweep
    /// names this one kept in place and the check tolerates it where it lies; its FOLDER form is the opposite
    /// pair — the check refuses it and a sweep moves it to the scratch (a listed root FILE name's folder form is
    /// swept, not kept).
    /// </summary>
    public const string RootToolScratchFile = ".claude.json";

    /// <summary>
    /// The only entry <c>&lt;home&gt;/.config/</c> (the server's <c>XDG_CONFIG_HOME</c>) must hold (V3): the global config
    /// folder <c>opencode</c>, itself closed to <see cref="ConfigFolderEntries"/>. Next to it the tool-scratch
    /// folders <see cref="ToolScratchFolders"/> are tolerated (each as a folder only, #479 follow-up); anything
    /// else (<c>.bunfig.toml</c> included) refuses.
    /// </summary>
    public static readonly string[] ConfigHomeEntries = ["opencode"];

    /// <summary>
    /// The only entry <c>&lt;home&gt;/bin/</c> may hold (V3): <c>opencode</c>, the link install writes to
    /// <c>lib/&lt;version&gt;/package/bin/opencode</c>. <c>&lt;home&gt;/lib/</c> holds only version folders (any valid
    /// version name, accepted or not, a folder and no link); <c>&lt;home&gt;/plugins/</c> only folders named in the
    /// version entry's <c>plugins</c> map.
    /// </summary>
    public static readonly string[] BinEntries = ["opencode"];

    /// <summary>
    /// The only entries <c>&lt;home&gt;/.cache/</c> (the server's <c>XDG_CACHE_HOME</c>) may hold (V3): the folder
    /// <c>opencode</c> and, as dotnet scratch (defect 1, #19-class), <see cref="CacheDotnetScratch"/>. Bun's install
    /// cache and transpiler cache (<c>.cache/bun</c>) would hand the server code nothing hashes; the unit sets
    /// <c>BUN_RUNTIME_TRANSPILER_CACHE_PATH=0</c> as well.
    /// </summary>
    public static readonly string[] CacheHomeEntries = ["opencode", CacheDotnetScratch];

    /// <summary>
    /// The entries <c>&lt;home&gt;/.cache/opencode/</c> may not hold, of any type (V3): opencode installs its default
    /// npm plugins and provider SDKs there with bun and imports them at every start (the unit sets
    /// <c>OPENCODE_DISABLE_DEFAULT_PLUGINS=1</c> as well), and bun reads its install config there
    /// (<c>bunfig.toml</c>, <c>.bunfig.toml</c>, <c>.npmrc</c> could redirect the registry). Its other entries are
    /// opencode's data, covered by the 0.3 link walk.
    /// </summary>
    public static readonly string[] CacheRefusedNames =
        ["node_modules", "package.json", "bun.lock", "bun", "bunfig.toml", ".bunfig.toml", ".npmrc"];

    /// <summary>
    /// The entry that must not exist in any ancestor of the v2 home, up to <c>/</c> (V3): a bare import in a pinned
    /// plugin that its own folder does not satisfy climbs every ancestor's <c>node_modules</c>, unhashed code.
    /// </summary>
    public const string AncestorRefusedName = "node_modules";

    /// <summary>
    /// The names a plugin folder may not have: a bare import or a package install would use them in
    /// <c>&lt;home&gt;/plugins/</c>.
    /// </summary>
    private static readonly string[] _reservedNames = ["package.json", "node_modules"];

    /// <summary>
    /// The largest <c>.gitconfig</c> the check reads.
    /// </summary>
    private const int MaxGitConfigBytes = 4096;

    /// <summary>
    /// The only top-level keys <c>opencode.json</c> may hold (V3); any other key refuses, as several run programs or
    /// install unpinned packages (<c>provider.*.npm</c>, <c>mcp</c>, <c>experimental.hook</c>). <c>formatter</c>,
    /// <c>lsp</c>, <c>snapshots</c> and <c>automations</c> must be present and exactly <c>false</c> (<see cref="OffKeys"/>).
    /// <c>opencode2 install</c> writes no other key. #239: a <c>policies</c> key refuses like any other — the
    /// deny-only form was accepted by the 2026-12-07 ruling as a configuration that keeps 2.4.2's worktree tools away
    /// without the guard, and that premise is measured false (vt2: 2.4.2 never evaluates a session ruleset's
    /// <c>tool.use</c> entries, and a config <c>policies</c> deny is inert with them); the floor's own scoped edit
    /// deny (FloorV2.AddFileDenies) refuses the removal route regardless of user config, so no configuration is needed
    /// and none is accepted for it (fail closed).
    /// </summary>
    public static readonly string[] ConfigKeys = ["$schema", "update", "plugin", "plugins", "provider", "formatter", "lsp", "snapshots", "automations", "compaction"];

    /// <summary>
    /// R5 (P3-13): <c>compaction</c>, when present, is exactly <c>{"buffer": "&lt;N&gt;%"}</c> with N from 1 to 99 (the
    /// measured percent form, HX-M7-plugin-api); any other key of it (<c>auto</c>, <c>prune</c>, ...) or form refuses. A
    /// config without it (written before P3-13) passes: the reload plugin still checks, only the backstop is missing.
    /// With <paramref name="recompute"/> given (#297: the launch check passes it), the buffer is recomputed from the
    /// host's context line and compared: any other value — one the line cannot produce — refuses, naming both numbers;
    /// the configured value is never rewritten (raising or lowering a line needs a reinstall). The recompute is
    /// evaluated only when the config carries a buffer.
    /// </summary>
    private static void CheckCompaction(JsonObject doc, string file, Func<CompactionBuffer>? recompute)
    {
        if (!doc.TryGetPropertyValue("compaction", out JsonNode? node))
        {
            return;
        }

        if (node is JsonObject c && c.Count is 1 && c["buffer"] is JsonValue v && v.GetValueKind() is JsonValueKind.String
            && v.TryGetValue(out string? buffer) && CompactionBuffer.Percent(buffer) is not null)
        {
            if (recompute is null)
            {
                return;
            }

            CompactionBuffer expected = recompute();
            if (CompactionBuffer.Percent(buffer) != CompactionBuffer.Percent(expected.Value))
            {
                throw new LaunchException($"{file}: compaction.buffer \"{buffer}\" does not match what the context line computes now (\"{expected.Value}\") (V3, #297): the config was written for another line, so raising or lowering a line needs a reinstall; run LeanWorker opencode2 install");
            }

            return;
        }

        throw new LaunchException($"{file}: compaction must be exactly {{\"buffer\": \"<1-99>%\"}} (V3, spec R5), got {ContextLine.Shown(node)}; run LeanWorker opencode2 install");
    }

    /// <summary>
    /// The keys <c>opencode.json</c> must hold as exactly <c>false</c> (V3, M5): with them unset the server runs its
    /// built-in formatters and LSP servers on the files the model wrote, outside the tool-shell sandbox (a project's
    /// <c>node_modules/.bin/prettier</c>, its <c>tsserver.js</c>), and its snapshot git (review round 3, F2) runs
    /// <c>add</c> over the worktree, which stages a nested <c>.git</c> the model planted as an embedded repository and
    /// then recurses into it (its <c>core.fsmonitor</c>, its hooks) as the server user. 2.4.2 names the snapshot switch
    /// <c>snapshots</c> (Config.InfoEncoded in the pinned openapi.json; 1.x's singular <c>snapshot</c> is not a key of
    /// 2.4.2's config, so it would switch nothing off). <c>automations</c> is the fourth (#466): with it unset (2.4.2's
    /// default is on) the server's at/every/cron and MCP-event automations are creatable through
    /// <c>POST /api/experimental/automation</c> — prompt, code and <c>shell</c> actions on a timer, executed by the
    /// server process unsandboxed and outside the launcher's run, wake and verdict machinery — and a root orchestrator
    /// session is deliberately unguarded (no parentID, role=orchestrator, #277), so the model could create a recurring
    /// shell automation itself. 2.4.2's own openapi names the switch ("Set automations to false in the directory's
    /// config to disable access"; the config schema holds <c>automations</c> as a boolean). Any other value, or the
    /// key absent, refuses.
    /// </summary>
    public static readonly string[] OffKeys = ["formatter", "lsp", "snapshots", "automations"];

    /// <summary>
    /// The two plugin list keys of the global config (2.4.2 reads both).
    /// </summary>
    public static readonly string[] ListKeys = ["plugin", "plugins"];

    private static readonly EnumerationOptions _listing = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Whether <paramref name="name"/> is a plugin folder name: a-z, 0-9 and <c>._-</c>, starting with a letter or a
    /// digit, at most <see cref="MaxNameLength"/> characters, and not <c>package.json</c> or <c>node_modules</c>.
    /// </summary>
    public static bool ValidName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length is > 0 and <= MaxNameLength && (char.IsAsciiLetterLower(name[0]) || char.IsAsciiDigit(name[0]))
            && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-')
            && !_reservedNames.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>
    /// The folder hash of <paramref name="folder"/> (this file's header). Throws <see cref="LaunchException"/> when the
    /// folder is missing, a symlink or not a folder, holds an entry that is neither a regular file nor a folder, is
    /// deeper than <see cref="MaxDepth"/> or larger than <see cref="MaxEntries"/>, or cannot be read. Linux only.
    /// </summary>
    public static string FolderHash(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        RequireLinux(folder);
        if (Entry(folder) is not { } top || top.Type is not EntryType.Directory)
        {
            throw new LaunchException($"the plugin folder {ContextLine.Escape(folder)} is missing, a symlink or not a folder (V3)");
        }

        List<(string Relative, string Full)> files = [];
        int entries = 0;
        Collect(folder, string.Empty, 0, files, ref entries);
        files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));

        using IncrementalHash folderHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach ((string relative, string full) in files)
        {
            string line = relative + "\0" + Convert.ToHexString(FileSha256(full)).ToLowerInvariant() + "\n";
            folderHash.AppendData(Encoding.UTF8.GetBytes(line));
        }

        return OpencodeVersions.PluginHashPrefix + Convert.ToBase64String(folderHash.GetHashAndReset());
    }

    /// <summary>
    /// The V3 check of the v2 home's global config against <paramref name="entry"/> (the accepted entry of the
    /// server's version), each failure a <see cref="LaunchException"/> (exit 2): the config folder holds only
    /// <see cref="ConfigFolderEntries"/> and the home only its allow-listed entries (<see cref="RefuseUnlistedEntries"/>);
    /// <c>opencode.json</c> present as a
    /// regular file and strict JSON (no duplicate key at any level, no comment, no trailing comma) with only the
    /// top-level <see cref="ConfigKeys"/>; <c>update</c> the string <c>"disable"</c>; <c>formatter</c>, <c>lsp</c>,
    /// <c>snapshots</c> and <c>automations</c> exactly <c>false</c>; <c>plugin</c> and
    /// <c>plugins</c> each absent or an array of strings, every one exactly (no npm plugin, D16)
    /// <c>&lt;home&gt;/plugins/&lt;name&gt;</c> with no symlink on its path, holding a regular <c>package.json</c> whose
    /// <c>main</c> names a regular file inside the folder (no symlink on the way), and whose
    /// <see cref="FolderHash"/> equals <c>entry.Plugins[name]</c>. With <paramref name="recompute"/> given (#297: the
    /// launch check passes <see cref="CompactionBuffer.ForHost"/>), the config's <c>compaction.buffer</c> must also be
    /// what the host's context line computes now.
    /// </summary>
    public static void Check(V2Home home, OpencodeVersion entry, Func<CompactionBuffer>? recompute = null)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        string file = home.ConfigFile;
        RequireLinux(file);
        RefuseUnlistedEntries(home, entry, "the launch is refused");
        (JsonObject doc, string text) = ReadConfig(file, entry.Version);
        if (doc.Select(p => p.Key).FirstOrDefault(k => !ConfigKeys.Contains(k, StringComparer.Ordinal)) is { } other)
        {
            throw new LaunchException($"{file}: the key \"{ContextLine.Escape(other)}\" is not allowed (V3: the global config holds only {string.Join(", ", ConfigKeys)}; another key can run a program or install an unpinned package); remove it");
        }

        // {env:...} and {file:...} nowhere in the file (raw text and parsed), but as a provider's allowed apiKey.
        ProviderPins.CheckText(text, doc, file);

        if (doc["update"] is not JsonValue uv || uv.GetValueKind() is not JsonValueKind.String || !uv.TryGetValue(out string? update) || update is not "disable")
        {
            throw new LaunchException($"{file}: update must be the string \"disable\" (V3), got {(doc.ContainsKey("update") ? ContextLine.Shown(doc["update"]) : "nothing")}");
        }

        foreach (string key in OffKeys)
        {
            if (doc[key] is not JsonValue off || off.GetValueKind() is not JsonValueKind.False)
            {
                string why = key is "automations"
                    ? "V3: otherwise the server runs its automations (at/every/cron and MCP-event actions, a shell command among them) on timers, outside the run, wake and verdict machinery, and an unguarded orchestrator session can create one (#466)"
                    : "V3: otherwise the server runs its " + key + " programs on the files a worker wrote, outside the tool-shell sandbox" + (key is "snapshots" ? ", and its snapshot git recurses into a nested .git the worker planted" : string.Empty);
                throw new LaunchException($"{file}: {key} must be exactly false ({why}), got {(doc.ContainsKey(key) ? ContextLine.Shown(doc[key]) : "nothing")}; run LeanWorker opencode2 install");
            }
        }

        foreach (string key in ListKeys.Where(k => doc.ContainsKey(k)))
        {
            CheckList(doc[key], key, home, entry, file);
        }

        CheckCompaction(doc, file, recompute);

        if (!doc.ContainsKey("provider"))
        {
            return;
        }

        // Bundled providers only, each checked strictly (ProviderPins); install writes no provider block.
        ProviderPins.Check(doc["provider"], file);
    }

    /// <summary>
    /// The global config <paramref name="file"/> as strict JSON: present, a regular file, no duplicate key, comment or
    /// trailing comma; with its raw text.
    /// </summary>
    private static (JsonObject Doc, string Text) ReadConfig(string file, string version)
    {
        if (Entry(file) is not { } config)
        {
            throw new LaunchException($"the v2 home's global config {ContextLine.Escape(file)} is missing (V3); run LeanWorker opencode2 install {ContextLine.Escape(version)}");
        }

        if (config.Type is not EntryType.Regular)
        {
            throw new LaunchException($"the v2 home's global config {ContextLine.Escape(file)} is not a regular file (a symlink, a folder or a device; V3)");
        }

        string text = ContextLine.Read(file, optional: true)
            ?? throw new LaunchException($"the v2 home's global config {ContextLine.Escape(file)} is missing (V3)");
        return (ContextLine.Strict(file, () => ContextLine.Document(text, file)), text);
    }

    private static void CheckList(JsonNode? node, string key, V2Home home, OpencodeVersion entry, string file)
    {
        if (node is not JsonArray list)
        {
            throw new LaunchException($"{file}: {key} must be an array of strings (V3), got {ContextLine.Kind(node)}");
        }

        for (int i = 0; i < list.Count; i++)
        {
            string where = $"{key}[{i.ToString(CultureInfo.InvariantCulture)}]";
            if (list[i] is not JsonValue v || v.GetValueKind() is not JsonValueKind.String || !v.TryGetValue(out string? plugin))
            {
                throw new LaunchException($"{file}: {where} must be a string naming a pinned plugin folder (V3; an object-form entry is refused), got {ContextLine.Kind(list[i])}");
            }

            CheckPlugin(plugin, home, entry, file, where);
        }
    }

    /// <summary>
    /// The allow-lists of the v2 home (V3), each failure a <see cref="LaunchException"/> naming the entry; an entry of
    /// any type, a symlink included, counts, and a missing folder passes. <paramref name="consequence"/> says what is
    /// refused. In order: no ancestor of the home (its path as written and its real path, up to <c>/</c>) holds a
    /// <see cref="AncestorRefusedName"/>; the home root holds only <see cref="HomeEntries"/> (and the dotnet scratch
    /// <see cref="DotnetScratch"/>, defect 1, and the #493 root tool scratch <see cref="RootToolScratchFolders"/> plus
    /// <see cref="RootToolScratchFile"/>), each a folder but for <c>.gitconfig</c> and <see cref="RootToolScratchFile"/>,
    /// regular files whose forms are pinned; <c>.config/</c> holds only
    /// <see cref="ConfigHomeEntries"/> and <c>.config/opencode/</c> only <see cref="ConfigFolderEntries"/>;
    /// <c>.opencode</c> is absent or empty; <c>plugins/</c> holds only folders named in
    /// <paramref name="entry"/>'s <c>plugins</c> map; <c>lib/</c> only folders with a valid version name;
    /// <c>bin/</c> only <see cref="BinEntries"/>, a link; <c>.cache/</c> only <see cref="CacheHomeEntries"/>, a
    /// folder, and <c>.cache/opencode/</c> none of <see cref="CacheRefusedNames"/>; <c>.local/share/opencode/bin</c> is
    /// absent. A refused entry with one of install's own temp names says it is a crashed install's leftover
    /// (<see cref="LeftoverNote"/>); install never deletes it itself.
    /// </summary>
    internal static void RefuseUnlistedEntries(V2Home home, OpencodeVersion entry, string consequence)
    {
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(entry);
        RefuseAncestorNodeModules(home, consequence);
        RefuseHomeRoot(home, consequence);
        RefuseConfigFolders(home, consequence);
        RefusePluginFolders(home, entry, consequence);
        RefuseLibAndBin(home, consequence);
        RefuseCacheAndDataCode(home, consequence);
    }

    /// <summary>
    /// <c>.cache/</c> holds only <see cref="CacheHomeEntries"/> (a folder), <c>.cache/opencode/</c> none of
    /// <see cref="CacheRefusedNames"/> (any type), and <c>.local/share/opencode/bin</c> is absent (any type).
    /// </summary>
    private static void RefuseCacheAndDataCode(V2Home home, string consequence)
    {
        if (FirstUnlisted(home.CacheHome, [.. CacheHomeEntries, .. CacheToolScratch], EntryType.Directory, consequence) is { } unlisted)
        {
            throw new LaunchException($"{ContextLine.Escape(unlisted)} exists: {ContextLine.Escape(home.CacheHome)} (the server's XDG_CACHE_HOME) may hold only the folder {string.Join(" and the folder ", CacheHomeEntries)} and the tool-scratch folders {string.Join(", ", CacheToolScratch)} (each only as a folder; V3: bun keeps its install and transpiler caches there, code the server would load unhashed; {CacheDotnetScratch} is the dotnet scratch defect 1 tolerates and the tool scratch is what tooling with its HOME in the home writes under the XDG roots, the #479 follow-up and the #493 CLI families), so {consequence}; remove it, or run LeanWorker opencode2 check --home {ContextLine.Escape(home.Root)} --sweep to move the tool scratch out");
        }

        string cache = Path.Combine(home.CacheHome, "opencode");
        foreach (string path in Listing(cache, consequence))
        {
            if (CacheRefusedNames.Contains(Path.GetFileName(path), StringComparer.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: opencode installs and imports npm packages (default plugins, provider SDKs) from {ContextLine.Escape(cache)}, code nothing hashes (V3, D16), so {consequence}; remove it");
            }
        }

        string bin = Path.Combine(home.DataHome, "opencode", "bin");
        if (Entry(bin) is null)
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(bin)} exists: the server runs the tools opencode downloads there (such as rg), programs nothing pins (V3), so {consequence}; remove it");
    }

    /// <summary>
    /// When <paramref name="name"/> is one of the temp names install and its file operations write (<c>.download-*</c>,
    /// <c>.unpack-*</c>, <c>.&lt;name&gt;.new-*</c>, <c>.&lt;name&gt;.old-*</c>, <c>.&lt;name&gt;.tmp-*</c>), the
    /// sentence a refusal ends with: a crashed install's leftover, to be deleted by hand; otherwise <c>"remove it"</c>.
    /// </summary>
    private static string LeftoverNote(string name)
    {
        bool leftover = name.StartsWith(".download-", StringComparison.Ordinal)
            || name.StartsWith(".unpack-", StringComparison.Ordinal)
            || (name.StartsWith('.') && (name.Contains(".new-", StringComparison.Ordinal) || name.Contains(".old-", StringComparison.Ordinal) || name.Contains(".tmp-", StringComparison.Ordinal)));
        return leftover
            ? "it has the temp name of an install that crashed or was killed (opencode2 install leaves none behind when it ends); delete it by hand, install does not delete it, then run the command again"
            : "remove it";
    }

    /// <summary>
    /// The home root holds only <see cref="HomeEntries"/> (each of its type), the folders of
    /// <see cref="DotnetScratch"/> (defect 1, #19-class, folder only), the #493 root tool scratch
    /// (<see cref="RootToolScratchFolders"/>, folders, and <see cref="RootToolScratchFile"/>, a regular file),
    /// and <c>.gitconfig</c> is what install writes.
    /// </summary>
    private static void RefuseHomeRoot(V2Home home, string consequence)
    {
        foreach (string path in Listing(home.Root, consequence))
        {
            string name = Path.GetFileName(path);
            if (!HomeEntries.Contains(name, StringComparer.Ordinal)
                && !DotnetScratch.Contains(name, StringComparer.Ordinal)
                && !RootToolScratchFolders.Contains(name, StringComparer.Ordinal)
                && name is not RootToolScratchFile)
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: the v2 home may hold only {string.Join(", ", HomeEntries)}, dotnet's scratch folders {string.Join(", ", DotnetScratch)}, the tool-scratch folders {string.Join(", ", RootToolScratchFolders)} and the tool-scratch file {RootToolScratchFile} (V3: the server runs in the home, so opencode reads it as a project and its runtime may read files there, such as bunfig.toml or .env; the scratch is what a dotnet run with HOME in the home writes, defect 1, and what other tooling with its HOME in the home writes, #493 — a tool family that writes under a redirected HOME gets its names on the lists, a new family lands as a list edit, never as an outage), so {consequence}; {LeftoverNote(name)}");
            }

            EntryType expected = name is GitConfigName or RootToolScratchFile ? EntryType.Regular : EntryType.Directory;
            if (Entry(path)?.Type != expected)
            {
                throw new LaunchException($"{ContextLine.Escape(path)} is a symlink or not a {(expected is EntryType.Directory ? "folder" : "regular file")} (V3), so {consequence}; remove it");
            }
        }

        RefuseGitConfig(Path.Combine(home.Root, GitConfigName), consequence);
    }

    /// <summary>
    /// <c>.config/</c> holds only <see cref="ConfigHomeEntries"/>, <c>.config/opencode/</c> only
    /// <see cref="ConfigFolderEntries"/>, and <c>.opencode</c> is absent or empty.
    /// </summary>
    private static void RefuseConfigFolders(V2Home home, string consequence)
    {
        foreach (string path in Listing(home.ConfigHome, consequence))
        {
            string name = Path.GetFileName(path);
            if (!ConfigHomeEntries.Contains(name, StringComparer.Ordinal)
                && !(ToolScratchFolders.Contains(name, StringComparer.Ordinal) && Entry(path)?.Type is EntryType.Directory))
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: {ContextLine.Escape(home.ConfigHome)} (the server's XDG_CONFIG_HOME) may hold only {string.Join(", ", ConfigHomeEntries)} and the tool-scratch folders {string.Join(", ", ToolScratchFolders)} (each only as a folder; V3: the tool scratch is what tooling with its HOME in the home writes under the XDG roots, the #479 follow-up and the #493 CLI families), so {consequence}; remove it, or run LeanWorker opencode2 check --home {ContextLine.Escape(home.Root)} --sweep to move the tool scratch out");
            }
        }

        string folder = Path.GetDirectoryName(home.ConfigFile)!;
        foreach (string path in Listing(folder, consequence))
        {
            string name = Path.GetFileName(path);
            if (string.Equals(name, AgentFolder, StringComparison.Ordinal))
            {
                RefuseAgentFolder(path, consequence);
                continue;
            }

            if (!ConfigFolderEntries.Contains(name, StringComparer.Ordinal))
            {
                string note = LeftoverNote(name);
                string action = note is "remove it" ? "remove it (move what it holds into your own notes, not into the v2 home)" : note;
                throw new LaunchException($"{ContextLine.Escape(path)} exists: opencode would read it as config, plugin, agent, command or tool code next to opencode.json, and the folder may hold only {string.Join(", ", ConfigFolderEntries)} (V3), so {consequence}; {action} (the one tolerance: a folder named {AgentFolder} holding only the regular file {V2AgentFile.Name}.md, the server's file-form agent)");
            }
        }

        string dot = Path.Combine(home.Root, ".opencode");
        if (Listing(dot, consequence).FirstOrDefault() is not { } inside)
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(inside)} exists: opencode reads {ContextLine.Escape(dot)} as a second global config folder (plugins, agents, commands, config), which must be absent or empty (V3), so {consequence}; remove it");
    }

    /// <summary>
    /// <c>.config/opencode/agent</c> must be a folder (a file or link named so refuses) holding only the regular file
    /// <c>lean-worker.md</c> (which install and a launch write) and, as a crash's leftover, the temp name
    /// <c>.lean-worker.md.tmp-*</c> of <see cref="V2HomeFiles.WriteAtomic"/>. Any other name refuses (an agent file can
    /// set permissions, tools and a model); a link or a nested folder refuses like any other entry of the config walk.
    /// </summary>
    private static void RefuseAgentFolder(string folder, string consequence)
    {
        if (Entry(folder)?.Type is not EntryType.Directory)
        {
            throw new LaunchException($"{ContextLine.Escape(folder)} is a symlink or not a folder (V3: only the folder {AgentFolder} is tolerated next to opencode.json), so {consequence}; remove it");
        }

        const string agentFile = V2AgentFile.Name + ".md";
        foreach (string path in Listing(folder, consequence))
        {
            string name = Path.GetFileName(path);
            if (!string.Equals(name, agentFile, StringComparison.Ordinal)
                && !name.StartsWith("." + agentFile + ".tmp-", StringComparison.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: the agent folder may hold only {agentFile} (V3: an agent file can set permissions, tools and a model, so a planted one is not tolerated; the launcher writes {agentFile} itself), so {consequence}; remove it");
            }

            if (Entry(path)?.Type is not EntryType.Regular)
            {
                throw new LaunchException($"{ContextLine.Escape(path)} is a symlink, a folder or not a regular file (V3: the agent folder holds regular files only), so {consequence}; remove it");
            }
        }
    }

    /// <summary>
    /// <c>plugins/</c> holds only folders <paramref name="entry"/> pins (no <c>node_modules</c> or <c>package.json</c>).
    /// </summary>
    private static void RefusePluginFolders(V2Home home, OpencodeVersion entry, string consequence)
    {
        foreach (string path in Listing(home.Plugins, consequence))
        {
            string name = Path.GetFileName(path);
            if (_reservedNames.Contains(name, StringComparer.Ordinal))
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: a bare import of a pinned plugin would resolve to unhashed code there, or a package install would run (V3), so {consequence}; remove it");
            }

            if (!ValidName(name) || !entry.Plugins.ContainsKey(name))
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: {ContextLine.Escape(home.Plugins)} may hold only the plugin folders opencode-versions.json pins for version {ContextLine.Escape(entry.Version)} ({(entry.Plugins.Count is 0 ? "none" : string.Join(", ", entry.Plugins.Keys.Order(StringComparer.Ordinal)))}; V3), so {consequence}; {LeftoverNote(name)}");
            }

            if (Entry(path)?.Type is not EntryType.Directory)
            {
                throw new LaunchException($"{ContextLine.Escape(path)} is a symlink or not a folder (V3: a plugin folder is pinned by its hash), so {consequence}; remove it");
            }
        }
    }

    /// <summary>
    /// <c>lib/</c> holds only version folders and <c>bin/</c> only <see cref="BinEntries"/>, a link.
    /// </summary>
    private static void RefuseLibAndBin(V2Home home, string consequence)
    {
        string lib = Path.Combine(home.Root, "lib");
        foreach (string path in Listing(lib, consequence))
        {
            if (!Opencode2Install.ValidVersion(Path.GetFileName(path)) || Entry(path)?.Type is not EntryType.Directory)
            {
                throw new LaunchException($"{ContextLine.Escape(path)} exists: {ContextLine.Escape(lib)} may hold only version folders (a valid version name, a folder, no symlink; V3), so {consequence}; {LeftoverNote(Path.GetFileName(path))}");
            }
        }

        string bin = Path.Combine(home.Root, "bin");
        if (FirstUnlisted(bin, BinEntries, EntryType.Symlink, consequence) is not { } unlisted)
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(unlisted)} exists: {ContextLine.Escape(bin)} may hold only {string.Join(", ", BinEntries)}, the link install writes (V3), so {consequence}; {LeftoverNote(Path.GetFileName(unlisted))}");
    }

    /// <summary>
    /// The first entry of <paramref name="folder"/> (<see cref="Listing"/> order) whose name is not one of
    /// <paramref name="names"/> or which is not of <paramref name="type"/>; <see langword="null"/> when there is none.
    /// </summary>
    private static string? FirstUnlisted(string folder, string[] names, EntryType type, string consequence) =>
        Listing(folder, consequence).FirstOrDefault(path => !names.Contains(Path.GetFileName(path), StringComparer.Ordinal) || Entry(path)?.Type != type);

    /// <summary>
    /// Refuses a <see cref="AncestorRefusedName"/> entry (any type) in any ancestor of the home root, up to and
    /// including <c>/</c>, along the root as written and along its real path (a missing root resolves as far as it
    /// exists).
    /// </summary>
    private static void RefuseAncestorNodeModules(V2Home home, string consequence)
    {
        string root = Path.TrimEndingDirectorySeparator(home.Root);
        string[] starts = [.. new[] { root, Path.TrimEndingDirectorySeparator(ResolvedPath.Of(root)) }.Distinct(StringComparer.Ordinal)];
        foreach (string start in starts)
        {
            for (string? dir = Path.GetDirectoryName(start); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                string path = Path.Combine(dir, AncestorRefusedName);
                if (Entry(path) is not null)
                {
                    throw new LaunchException($"{ContextLine.Escape(path)} exists above the v2 home {ContextLine.Escape(home.Root)}: a bare import of a pinned plugin would climb to it and run unhashed code (V3), so {consequence}; remove or move it");
                }
            }
        }
    }

    /// <summary>
    /// When <paramref name="path"/> exists, it is a regular file (opened without following a link) of at most
    /// <see cref="MaxGitConfigBytes"/> bytes of UTF-8 whose text is exactly what install writes
    /// (<see cref="GitIdentity.IsWrittenText"/>).
    /// </summary>
    private static void RefuseGitConfig(string path, string consequence)
    {
        if (Entry(path) is null)
        {
            return;
        }

        byte[] buffer = new byte[MaxGitConfigBytes + 1];
        int n;
        try
        {
            int fd = NativeMethods.OpenNonBlocking(path, noFollow: true);
            try
            {
                if (!NativeMethods.StatOf(fd).Regular)
                {
                    throw new LaunchException($"{ContextLine.Escape(path)} is not a regular file (V3), so {consequence}; remove it");
                }

                n = NativeMethods.ReadFully(fd, buffer);
            }
            finally
            {
                NativeMethods.Close(fd);
            }
        }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot read {ContextLine.Escape(path)} (V3), so {consequence}: {ContextLine.Escape(ex.Message)}");
        }

        string? text = null;
        if (n <= MaxGitConfigBytes)
        {
            try { text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(buffer, 0, n); }
            catch (DecoderFallbackException) { text = null; }
        }

        if (text is not null && GitIdentity.IsWrittenText(text))
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)} holds more than the [user] name and email opencode2 install writes (plan G2, V3), so {consequence}; remove it and install again");
    }

    /// <summary>
    /// The entries of <paramref name="folder"/>; empty when it does not exist; refuses when it is a symlink or not a
    /// folder, or cannot be read.
    /// </summary>
    private static string[] Listing(string folder, string consequence)
    {
        switch (Entry(folder)?.Type)
        {
            case null:
                return [];
            case EntryType.Directory:
                break;
            default:
                throw new LaunchException($"{ContextLine.Escape(folder)} is a symlink or not a folder (V3), so {consequence}");
        }

        try { return [.. Directory.EnumerateFileSystemEntries(folder, "*", _listing).Order(StringComparer.Ordinal)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"cannot read {ContextLine.Escape(folder)} (V3), so {consequence}: {ContextLine.Escape(ex.Message)}");
        }
    }

    private static void CheckPlugin(string plugin, V2Home home, OpencodeVersion entry, string file, string where)
    {
        string shown = ContextLine.Escape(plugin);
        string prefix = home.Plugins + "/";
        if (!plugin.StartsWith('/'))
        {
            throw new LaunchException($"{file}: {where} \"{shown}\" is not a plugin folder {ContextLine.Escape(prefix)}<name>: npm plugins are not allowed in the v2 home (V3, D16: opencode would install them with bun into code nothing hashes); only the pinned local plugin folders are");
        }

        string name = plugin.StartsWith(prefix, StringComparison.Ordinal) ? plugin[prefix.Length..] : string.Empty;
        if (!ValidName(name))
        {
            throw new LaunchException($"{file}: {where} \"{shown}\" is not a plugin folder of the v2 home: it must be exactly {ContextLine.Escape(prefix)}<name> (V3)");
        }

        if (!entry.Plugins.TryGetValue(name, out string? pinned))
        {
            throw new LaunchException($"{file}: {where} names the plugin folder {shown}, which opencode-versions.json does not pin for version {ContextLine.Escape(entry.Version)} (V3)");
        }

        NoLinkDown("/", plugin, EntryType.Directory, $"{file}: {where}");
        PackageMain(plugin, $"{file}: {where}");
        string actual = FolderHash(plugin);
        if (string.Equals(actual, pinned, StringComparison.Ordinal))
        {
            return;
        }

        throw new LaunchException($"{file}: {where}: the plugin folder {shown} hashes to {actual}, not the {pinned} opencode-versions.json pins for version {ContextLine.Escape(entry.Version)} (V3); reinstall with LeanWorker opencode2 install {ContextLine.Escape(entry.Version)}");
    }

    /// <summary>
    /// The folder's <c>package.json</c> is a regular file of strict JSON whose <c>main</c> is a non-empty string naming
    /// a regular file inside the folder, with no symlink between the folder and it.
    /// </summary>
    private static void PackageMain(string folder, string where)
    {
        string package = Path.Combine(folder, "package.json");
        if (Entry(package) is not { Type: EntryType.Regular })
        {
            throw new LaunchException($"{where}: {ContextLine.Escape(package)} is missing or not a regular file (V3: a plugin folder holds a package.json naming its main)");
        }

        string text = ContextLine.Read(package, optional: true)
            ?? throw new LaunchException($"{where}: {ContextLine.Escape(package)} is missing (V3)");
        JsonObject doc = ContextLine.Strict(package, () => ContextLine.Document(text, package));
        if (doc["main"] is not JsonValue mv || mv.GetValueKind() is not JsonValueKind.String || !mv.TryGetValue(out string? main) || main.Length is 0)
        {
            throw new LaunchException($"{package}: main must be a non-empty string naming the plugin's entry file (V3), got {(doc.ContainsKey("main") ? ContextLine.Shown(doc["main"]) : "nothing")}");
        }

        ContextLine.RefuseCharacters(main, package, "main");
        string full;
        try { full = Path.GetFullPath(main, folder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LaunchException($"{package}: main \"{ContextLine.Escape(main)}\" is not a valid path: {ContextLine.Escape(ex.Message)}");
        }

        if (!ResolvedPath.IsAtOrUnder(full, folder) || string.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(folder), StringComparison.Ordinal))
        {
            throw new LaunchException($"{package}: main \"{ContextLine.Escape(main)}\" leads outside the plugin folder (V3)");
        }

        NoLinkDown(folder, full, EntryType.Regular, $"{package}: main");
    }

    /// <summary>
    /// Every component from below <paramref name="from"/> down to <paramref name="path"/> exists and is not a symlink
    /// (lstat); the intermediate ones are folders and the last is <paramref name="last"/>.
    /// </summary>
    internal static void NoLinkDown(string from, string path, EntryType last, string where)
    {
        string current = from;
        string[] parts = Path.GetRelativePath(from, path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            EntryType expected = i == parts.Length - 1 ? last : EntryType.Directory;
            if (Entry(current) is not { } e)
            {
                throw new LaunchException($"{where}: {ContextLine.Escape(current)} does not exist (V3)");
            }

            if (e.Type is EntryType.Symlink)
            {
                throw new LaunchException($"{where}: {ContextLine.Escape(current)} is a symlink; no link may sit on this path (V3)");
            }

            if (e.Type != expected)
            {
                throw new LaunchException($"{where}: {ContextLine.Escape(current)} is not a {(expected is EntryType.Directory ? "folder" : "regular file")} (V3)");
            }
        }
    }

    private static void Collect(string dir, string relative, int depth, List<(string Relative, string Full)> files, ref int entries)
    {
        if (depth > MaxDepth)
        {
            throw new LaunchException($"the plugin folder entry {ContextLine.Escape(dir)} is more than {MaxDepth.ToString(CultureInfo.InvariantCulture)} levels deep (V3)");
        }

        IEnumerable<string> names;
        try { names = [.. Directory.EnumerateFileSystemEntries(dir, "*", _listing)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new LaunchException($"cannot read the plugin folder {ContextLine.Escape(dir)}: {ContextLine.Escape(ex.Message)}");
        }

        foreach (string full in names)
        {
            if (++entries > MaxEntries)
            {
                throw new LaunchException($"the plugin folder holds more than {MaxEntries.ToString(CultureInfo.InvariantCulture)} entries (V3)");
            }

            string name = Path.GetFileName(full);
            if (name.Any(c => ContextLine.Refused(c)))
            {
                throw new LaunchException($"the plugin folder entry {ContextLine.Escape(full)} has a control, line-break or bidi character in its name (V3)");
            }

            string rel = relative.Length is 0 ? name : relative + "/" + name;
            switch (Entry(full)?.Type)
            {
                case EntryType.Regular:
                    {
                        files.Add((rel, full));
                        break;
                    }

                case EntryType.Directory:
                    {
                        Collect(full, rel, depth + 1, files, ref entries);
                        break;
                    }

                case EntryType.Symlink:
                    throw new LaunchException($"the plugin folder entry {ContextLine.Escape(full)} is a symlink (V3: a pinned folder holds regular files and folders only)");
                default:
                    throw new LaunchException($"the plugin folder entry {ContextLine.Escape(full)} is not a regular file or a folder (V3)");
            }
        }
    }

    /// <summary>
    /// The sha256 of the regular file at <paramref name="path"/>, read through one handle opened non-blocking (a FIFO
    /// swapped in cannot hang the check) and without following a symlink (one swapped in after the walk's lstat fails
    /// the open), whose type is checked on the handle.
    /// </summary>
    private static byte[] FileSha256(string path)
    {
        try
        {
            int fd = NativeMethods.OpenNonBlocking(path, noFollow: true);
            try
            {
                if (!NativeMethods.StatOf(fd).Regular)
                {
                    throw new LaunchException($"the plugin file {ContextLine.Escape(path)} is not a regular file (V3)");
                }

                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[64 * 1024];
                int n;
                do
                {
                    n = NativeMethods.ReadFully(fd, buffer);
                    hash.AppendData(buffer, 0, n);
                }
                while (n == buffer.Length);

                return hash.GetHashAndReset();
            }
            finally
            {
                NativeMethods.Close(fd);
            }
        }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot read the plugin file {ContextLine.Escape(path)}: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// lstat of <paramref name="path"/> (<see cref="NativeMethods.EntryOf"/>); null when it does not exist; any other
    /// failure refuses.
    /// </summary>
    internal static (EntryType Type, uint Links)? Entry(string path)
    {
        try { return NativeMethods.EntryOf(path); }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot examine {ContextLine.Escape(path)}: {ContextLine.Escape(ex.Message)}");
        }
    }

    private static void RequireLinux(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            return;
        }

        throw new LaunchException($"{ContextLine.Escape(path)}: the plugin pins (V3) can be checked on Linux only");
    }
}
