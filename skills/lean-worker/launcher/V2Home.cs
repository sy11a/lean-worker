// The v2 home (spec 0.3, section 13): the HOME of the opencode 2 server and of every v2 client, with the four XDG
// directories inside it, laid out as the harness's HarnessHome lays out its temp home. A v2 binary is never started
// without these five variables pointing into it. The home must never be, contain or sit inside one of the user's v1
// folders (0.2), compared by real path, and no folder from the home down to its opencode folders may be a symlink
// (one could lead into a v1 folder after the home itself was checked). Inside the opencode folders and the plugins
// folder a symlink must lead inside the home and away from the v1 folders, and a hard-linked file is refused outside
// the package caches (review F1), and a v2 process's environment is handed out
// only after that check has passed again (review f4).

using System.Globalization;

namespace LeanWorker;

internal sealed class V2Home
{
    /// <summary>
    /// The deepest level below one of the walked folders that <see cref="Check"/> examines (a deeper entry refuses).
    /// </summary>
    public const int MaxWalkDepth = 32;

    /// <summary>
    /// The most entries <see cref="Check"/> examines inside the walked folders in all (one more refuses), so a huge
    /// folder cannot hang a launch.
    /// </summary>
    public const int MaxWalkEntries = 100_000;

    /// <summary>
    /// The variables that point into the home (spec 0.3).
    /// </summary>
    public static readonly string[] IsolatedVariables = ["HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"];

    /// <summary>
    /// The switches that keep a v2 process from loading project config (V3, MAJOR-A), with the values v1 uses
    /// (<c>OpencodeRuntime</c>): the server runs in the home, and every client passes a worker's directory, whose
    /// <c>opencode.json</c>, <c>.opencode/</c>, <c>CLAUDE.md</c> and skills it would otherwise read. Whether 2.4.2 honours
    /// them is measured by <c>HX-V3-pins</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ProjectConfigSwitches = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1",
        ["OPENCODE_DISABLE_CLAUDE_CODE"] = "1",
        ["OPENCODE_DISABLE_EXTERNAL_SKILLS"] = "1",
    };

    /// <summary>
    /// The fixed switches that close the server's known code-load points outside the pinned plugins (V3, review 4
    /// M1), set next to <see cref="ProjectConfigSwitches"/>: no default npm plugins installed into and imported from
    /// <c>.cache/opencode/node_modules</c>, no bun transpiler cache, no system git config and no git config pairs from
    /// the environment. <c>GIT_CONFIG_GLOBAL</c> (the home's checked <c>.gitconfig</c>) is set by
    /// <see cref="Variables"/>, as it depends on the home.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> CodeLoadSwitches = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["OPENCODE_DISABLE_DEFAULT_PLUGINS"] = "1",
        ["BUN_RUNTIME_TRANSPILER_CACHE_PATH"] = "0",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_CONFIG_COUNT"] = "0",
    };

    /// <summary>
    /// The git settings the server's unit pins through <c>GIT_CONFIG_COUNT</c>/<c>GIT_CONFIG_KEY_n</c>/
    /// <c>GIT_CONFIG_VALUE_n</c> (auto-review 5; <see cref="UnitText"/> writes them in place of
    /// <see cref="CodeLoadSwitches"/>' <c>GIT_CONFIG_COUNT=0</c>). Environment pairs outrank every config file, a
    /// repository's own <c>.git/config</c> included, so any git the server runs (or a tool shell under it, which keeps
    /// them: worker git behaves the same) does not recurse into a submodule or a nested repository, runs no fsmonitor
    /// command and no hook, fetches over no <c>file://</c> transport and keeps no untracked cache. An empty value is
    /// git's false (<c>core.fsmonitor=</c> turns the monitor off).
    /// </summary>
    public static readonly IReadOnlyList<(string Key, string Value)> ServerGitPins =
    [
        ("submodule.recurse", "false"),
        ("diff.ignoreSubmodules", "all"),
        ("status.submoduleSummary", "false"),
        ("core.fsmonitor", string.Empty),
        ("core.hooksPath", "/dev/null"),
        ("protocol.file.allow", "never"),
        ("core.untrackedCache", "false"),
    ];

    /// <summary>
    /// The variable that points git at the home's checked <c>.gitconfig</c> (V3).
    /// </summary>
    public const string GitConfigGlobalVariable = "GIT_CONFIG_GLOBAL";

    /// <summary>
    /// The variables no v2 process may inherit (S1's <c>UnsetEnvironment=</c>, which covers the unit's
    /// <c>ExecStartPre=</c> check as well; V3), none of which the unit sets itself:
    /// <list type="bullet">
    /// <item>the config overrides, which would point opencode at config the V3 check never reads, and the
    /// opencode variables that change permissions or the server's login (<c>OPENCODE_PERMISSION</c>,
    /// <c>OPENCODE_SERVER_USERNAME</c>);</item>
    /// <item>the password variables (G2);</item>
    /// <item>the runtime's module and install settings, which would resolve a bare import to or preload unhashed code
    /// (<c>NODE_PATH</c>, <c>NODE_OPTIONS</c>, <c>BUN_OPTIONS</c>, <c>BUN_INSTALL</c>, <c>BUN_CONFIG_REGISTRY</c>,
    /// <c>BUN_CONFIG_NO_VERIFY</c>, <c>NPM_CONFIG_REGISTRY</c>, <c>npm_config_registry</c>, <c>BUN_INSTALL_CACHE_DIR</c>,
    /// <c>BUN_INSTALL_GLOBAL_DIR</c>, <c>BUN_CONFIG_TOKEN</c>, <c>NPM_CONFIG_TOKEN</c>);</item>
    /// <item>the git variables that override the checked <c>.gitconfig</c>, run a program for git the server runs or
    /// point it at other data (<c>GIT_CONFIG_PARAMETERS</c>, <c>GIT_EXEC_PATH</c>, <c>GIT_SSH_COMMAND</c>,
    /// <c>GIT_SSH</c>, <c>GIT_ASKPASS</c>, <c>SSH_ASKPASS</c>, <c>GIT_PROXY_COMMAND</c>, <c>GIT_EXTERNAL_DIFF</c>,
    /// <c>GIT_TEMPLATE_DIR</c>, <c>GIT_DIR</c>, <c>GIT_WORK_TREE</c>, <c>GIT_OBJECT_DIRECTORY</c>,
    /// <c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c>, <c>GIT_INDEX_FILE</c>; <c>GIT_CONFIG_GLOBAL</c> and <c>GIT_CONFIG_COUNT</c> are set instead, see
    /// <see cref="CodeLoadSwitches"/>, which also makes any inherited <c>GIT_CONFIG_KEY_*</c>/<c>GIT_CONFIG_VALUE_*</c>
    /// unread);</item>
    /// <item>the loader and .NET hooks that inject code into the server or into the check itself (<c>LD_PRELOAD</c>,
    /// <c>LD_LIBRARY_PATH</c>, <c>DOTNET_STARTUP_HOOKS</c>, <c>DOTNET_ADDITIONAL_DEPS</c>; not <c>DOTNET_ROOT</c>, which
    /// the launcher may need).</item>
    /// </list>
    /// </summary>
    public static readonly string[] ClearedVariables =
    [
        "OPENCODE_CONFIG", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG_CONTENT", "OPENCODE_PERMISSION", "OPENCODE_SERVER_USERNAME",
        "OPENCODE_PASSWORD", "OPENCODE_SERVER_PASSWORD",
        "NODE_PATH", "NODE_OPTIONS", "BUN_OPTIONS", "BUN_INSTALL", "BUN_CONFIG_REGISTRY", "BUN_CONFIG_NO_VERIFY", "NPM_CONFIG_REGISTRY",
        "npm_config_registry", "BUN_INSTALL_CACHE_DIR", "BUN_INSTALL_GLOBAL_DIR", "BUN_CONFIG_TOKEN", "NPM_CONFIG_TOKEN",
        "GIT_CONFIG_PARAMETERS", "GIT_EXEC_PATH", "GIT_SSH_COMMAND", "GIT_SSH", "GIT_ASKPASS", "SSH_ASKPASS",
        "GIT_PROXY_COMMAND", "GIT_EXTERNAL_DIFF", "GIT_TEMPLATE_DIR", "GIT_DIR", "GIT_WORK_TREE", "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_INDEX_FILE",
        "LD_PRELOAD", "LD_LIBRARY_PATH", "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS",
    ];

    /// <summary>
    /// The real home's v1 folders (spec 0.2, H2), relative to the real home.
    /// </summary>
    public static readonly string[] V1Folders =
    [
        Path.Combine(".local", "share", "opencode"),
        Path.Combine(".local", "state", "opencode"),
        Path.Combine(".config", "opencode"),
        Path.Combine(".cache", "opencode"),
        ".opencode",
    ];

    /// <summary>
    /// The XDG variables whose <c>opencode</c> folder v1 uses when they are set (m4).
    /// </summary>
    private static readonly string[] _xdgVariables = ["XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"];

    private V2Home(string root, IReadOnlyList<string> v1Folders)
    {
        Root = root;
        GuardedV1Folders = v1Folders;
    }

    /// <summary>
    /// The home (<c>HOME</c>), as written in <c>runtime.json</c>.
    /// </summary>
    public string Root { get; }

    /// <summary>
    /// The v1 folders (absolute paths) the home was checked against.
    /// </summary>
    public IReadOnlyList<string> GuardedV1Folders { get; }

    public string DataHome => Path.Combine(Root, ".local", "share");

    public string StateHome => Path.Combine(Root, ".local", "state");

    public string ConfigHome => Path.Combine(Root, ".config");

    public string CacheHome => Path.Combine(Root, ".cache");

    /// <summary>
    /// The five folders opencode reads and writes inside the home: the data, state, config and cache folders'
    /// <c>opencode</c> and <c>Root/.opencode</c>, the v2 counterparts of <see cref="V1Folders"/>.
    /// </summary>
    public IReadOnlyList<string> OpencodeFolders
    {
        get
        {
            return
            [
                Path.Combine(DataHome, "opencode"),
                Path.Combine(StateHome, "opencode"),
                Path.Combine(ConfigHome, "opencode"),
                Path.Combine(CacheHome, "opencode"),
                Path.Combine(Root, ".opencode"),
            ];
        }
    }

    /// <summary>
    /// The global config (V3: <c>"update": "disable"</c> lives here).
    /// </summary>
    public string ConfigFile => Path.Combine(ConfigHome, "opencode", "opencode.json");

    /// <summary>
    /// The server's settings for <c>serve --service</c> (<c>{port, password}</c>, mode 600; plan section 9).
    /// </summary>
    public string ServiceFile => Path.Combine(ConfigHome, "opencode", "service.json");

    /// <summary>
    /// The folder of the v2 database (S5).
    /// </summary>
    public string DatabaseFolder => Path.Combine(DataHome, "opencode");

    /// <summary>
    /// The link to the accepted binary (0.5).
    /// </summary>
    public string Binary => Path.Combine(Root, "bin", "opencode");

    public string Plugins => Path.Combine(Root, "plugins");

    /// <summary>
    /// Where a version's platform package is installed (0.5).
    /// </summary>
    public string Lib(string version) => Path.Combine(Root, "lib", version);

    /// <summary>
    /// The home at <paramref name="root"/>, guarded against the v1 folders of <paramref name="realHome"/> only (see
    /// <see cref="Create(string, IReadOnlyList{string})"/>). A launch uses <see cref="ThisUsersV1Folders"/>.
    /// </summary>
    public static V2Home Create(string root, string realHome)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(realHome);
        if (!Path.IsPathFullyQualified(realHome))
        {
            throw new LaunchException("the home directory is not an absolute path, so the v2 home cannot be checked against the v1 folders");
        }

        return Create(root, [.. V1Folders.Select(f => Path.Combine(realHome, f))]);
    }

    /// <summary>
    /// The home at <paramref name="root"/>, refused (<see cref="LaunchException"/>, exit 2) unless <see cref="Check"/>
    /// passes against <paramref name="v1Folders"/> (absolute paths, resolved here).
    /// </summary>
    public static V2Home Create(string root, IReadOnlyList<string> v1Folders)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(v1Folders);
        if (!Path.IsPathFullyQualified(root))
        {
            throw new LaunchException($"the v2 home must be an absolute path, got \"{ContextLine.Escape(root)}\"");
        }

        if (v1Folders.Any(f => !Path.IsPathFullyQualified(f)))
        {
            throw new LaunchException("a v1 folder is not an absolute path, so the v2 home cannot be checked against the v1 folders");
        }

        V2Home home = new(root, v1Folders);
        home.Check();
        return home;
    }

    /// <summary>
    /// This user's v1 folders (spec 0.2, m4): the <see cref="V1Folders"/> under the passwd entry's home
    /// (<c>getpwuid(geteuid())</c>) and under <c>$HOME</c> when that differs, plus <c>$XDG_DATA_HOME/opencode</c>,
    /// <c>$XDG_STATE_HOME/opencode</c>, <c>$XDG_CONFIG_HOME/opencode</c> and <c>$XDG_CACHE_HOME/opencode</c> for each
    /// one set to an absolute path. Throws <see cref="LaunchException"/> when neither home is known.
    /// </summary>
    public static IReadOnlyList<string> ThisUsersV1Folders()
    {
        List<string> homes = [];
        if (OperatingSystem.IsLinux() && NativeMethods.PasswdHome() is { } passwd && Path.IsPathFullyQualified(passwd))
        {
            homes.Add(passwd);
        }

        if (System.Environment.GetEnvironmentVariable("HOME") is { } envHome && Path.IsPathFullyQualified(envHome) && !homes.Contains(envHome, StringComparer.Ordinal))
        {
            homes.Add(envHome);
        }

        if (homes.Count is 0)
        {
            throw new LaunchException("the home directory is not known (no passwd entry home and no absolute HOME), so the v2 home cannot be checked against the v1 folders");
        }

        List<string> folders = [.. homes.SelectMany(h => V1Folders.Select(f => Path.Combine(h, f)))];
        foreach (string name in _xdgVariables)
        {
            if (System.Environment.GetEnvironmentVariable(name) is { } dir && Path.IsPathFullyQualified(dir))
            {
                folders.Add(Path.Combine(dir, "opencode"));
            }
        }

        return [.. folders.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The isolation check (spec 0.2, 0.3), every path compared by its real path (<see cref="ResolvedPath"/>), each
    /// failure a <see cref="LaunchException"/>: the home is not, does not contain and is not inside a v1 folder; no
    /// component from <see cref="Root"/> down to the five <see cref="OpencodeFolders"/> (the root included) is a
    /// symlink (lstat; a component that does not exist yet is fine); and each of the five, resolved, is not at, under or
    /// above a v1 folder; and inside the five and <see cref="Plugins"/> (review F1), walked without following a link,
    /// every symlink leads (by real path) to something that exists inside those six walked folders and is not at, under
    /// or above a v1 folder (it is not descended: its target is walked in its own folder), and no regular file in <see cref="HardLinkFreeFolders"/> has more than one hard
    /// link (in the package caches, <see cref="HardLinkFolders"/>, they are allowed below a <c>node_modules</c> folder
    /// of a real package layout only, <see cref="IsPackageZone"/>), and every symlink a link's resolution passes through sits inside those six walked folders. A path that
    /// cannot be resolved or examined, or a folder that cannot be read, also refuses. The walk is bounded: more than
    /// <see cref="MaxWalkDepth"/> levels below a walked folder, or more than <see cref="MaxWalkEntries"/> entries in all,
    /// refuses instead of walking on.
    /// <para>
    /// <see cref="Create(string, IReadOnlyList{string})"/> runs it once. The home can change after that (a tool shell
    /// runs with <c>HOME</c> set to it), so <see cref="Environment"/>, the only way to get a v2 process's environment,
    /// runs it again.
    /// </para>
    /// </summary>
    public void Check()
    {
        string realRoot = ResolvedPath.Of(Root);
        string[] v1 = [.. GuardedV1Folders.Select(f => ResolvedPath.Of(f)).Distinct(StringComparer.Ordinal)];
        foreach (string folder in v1)
        {
            if (ResolvedPath.IsAtOrUnder(realRoot, folder))
            {
                throw new LaunchException($"the v2 home {ContextLine.Escape(Root)} (real path {ContextLine.Escape(realRoot)}) is or is inside the v1 folder {ContextLine.Escape(folder)} (spec 0.2, 0.3)");
            }

            if (ResolvedPath.IsAtOrUnder(folder, realRoot))
            {
                throw new LaunchException($"the v2 home {ContextLine.Escape(Root)} (real path {ContextLine.Escape(realRoot)}) contains the v1 folder {ContextLine.Escape(folder)} (spec 0.2, 0.3)");
            }
        }

        foreach (string component in ComponentsDownToOpencodeFolders())
        {
            if (ResolvedPath.IsLink(component))
            {
                throw new LaunchException($"the v2 home {ContextLine.Escape(Root)} has a symlink at {ContextLine.Escape(component)}: no folder from the home down to its opencode folders may be one, as it could lead into a v1 folder (spec 0.2, 0.3)");
            }
        }

        foreach (string path in OpencodeFolders)
        {
            string real = ResolvedPath.Of(path);
            foreach (string folder in v1)
            {
                if (ResolvedPath.IsAtOrUnder(real, folder) || ResolvedPath.IsAtOrUnder(folder, real))
                {
                    throw new LaunchException($"the v2 home's {ContextLine.Escape(path)} (real path {ContextLine.Escape(real)}) is, is inside or contains the v1 folder {ContextLine.Escape(folder)} (spec 0.2, 0.3)");
                }
            }
        }

        string[] walked = [.. HardLinkFreeFolders.Concat(HardLinkFolders).Select(f => WalkedLocation(f))];
        string[] packageCaches = [.. HardLinkFolders.Select(f => WalkedLocation(f))];
        WalkRules rules = new(walked, packageCaches, v1);
        int entries = 0;
        foreach (string folder in HardLinkFreeFolders)
        {
            Walk(folder, rules, packageCache: false, ref entries);
        }

        foreach (string folder in HardLinkFolders)
        {
            Walk(folder, rules, packageCache: true, ref entries);
        }
    }

    /// <summary>
    /// The walked folders where a hard-linked file refuses: <c>DataHome/opencode</c>, <c>StateHome/opencode</c>,
    /// <c>ConfigHome/opencode</c> and <c>Root/.opencode</c>, where v1 keeps its credentials, its database and its
    /// config, so a second name for one of their files could be the v1 file itself.
    /// </summary>
    private string[] HardLinkFreeFolders
    {
        get
        {
            return
            [
                Path.Combine(DataHome, "opencode"),
                Path.Combine(StateHome, "opencode"),
                Path.Combine(ConfigHome, "opencode"),
                Path.Combine(Root, ".opencode"),
            ];
        }
    }

    /// <summary>
    /// The walked folders where a hard-linked file is allowed, but only below a <c>node_modules</c>
    /// component of a real package layout (<see cref="IsPackageZone"/>, a package.json beside the
    /// <c>node_modules</c> folder; issue #225): <c>CacheHome/opencode</c> and <see cref="Plugins"/>.
    /// Both are package caches (opencode 2 installs provider packages into its cache folder; package
    /// managers hard-link package contents from their own store into <c>node_modules</c>), so
    /// refusing hard links there would refuse every launch after the server's first use.
    /// Everywhere else in them (their top levels, <c>models.json</c>, <c>package.json</c>, lockfiles, any folder not below
    /// a <c>node_modules</c>) a hard-linked file refuses as in <see cref="HardLinkFreeFolders"/> (review F1-a): opencode
    /// and installers rewrite those files, and an in-place rewrite of one would change the v1 file it is a second name
    /// of. A hard link cannot point at a folder, and plugins are pinned by hash (V3, P3-02).
    /// </summary>
    private string[] HardLinkFolders => [Path.Combine(CacheHome, "opencode"), Plugins];

    /// <summary>
    /// Where the walk of <paramref name="folder"/> starts, as a real location: its parent's real path plus its own name,
    /// its last component not followed. A walked folder that is itself a symlink is checked by the walk like any other
    /// link, so it cannot vouch for its own target; resolving it here would let <c>plugins</c> linked to an unwalked
    /// folder allow itself.
    /// </summary>
    private static string WalkedLocation(string folder)
    {
        string parent = Path.GetDirectoryName(folder) ?? folder;
        return Path.Combine(ResolvedPath.Of(parent), Path.GetFileName(folder));
    }

    /// <summary>
    /// What a symlink inside the walk may lead to: the walked folders' real locations (<paramref name="Walked"/>,
    /// <see cref="WalkedLocation"/>: the five <see cref="OpencodeFolders"/> and <see cref="Plugins"/>), the real
    /// locations of the <see cref="HardLinkFolders"/> among them (<paramref name="PackageCaches"/>), whose
    /// <c>node_modules</c> zones only a link inside such a zone may lead into and which a link in a hard-link-free
    /// folder (data, state, config, <c>.opencode</c>) may not reach at all, nor a folder above them (a link to a folder
    /// above a zone would give a hard-link-free name to a hard-linked file: review 5), and the real v1 folders
    /// (<paramref name="V1"/>).
    /// </summary>
    private sealed record WalkRules(string[] Walked, string[] PackageCaches, string[] V1);

    /// <summary>
    /// Walks <paramref name="top"/> (when it exists) without following a link, refusing a symlink that leads out of
    /// the walked folders or to a v1 folder, or passes through a link outside them (<see cref="CheckLink"/>), a regular
    /// file with more than one hard link (unless <paramref name="packageCache"/> and the file is below a folder named
    /// exactly <c>node_modules</c> below <paramref name="top"/> that is part of a real package layout
    /// (<see cref="IsPackageZone"/>, issue #225), <see cref="HardLinkFolders"/>), an entry that cannot be
    /// examined, a folder that cannot be read, and a walk past the bounds. A symlink outside that exemption also refuses
    /// when it leads into a package cache's <c>node_modules</c> zone or to a hard-linked file (<see cref="CheckLink"/>,
    /// review M1). An allowed symlink is not descended (its target is inside a walked folder, so it is walked there). An entry that disappears during the walk is skipped
    /// (it can lead nowhere). On a system other than Linux, a top that exists or is a link (even a dangling one, not
    /// followed: review F1-c) refuses, since it cannot be walked there.
    /// </summary>
    private static void Walk(string top, WalkRules rules, bool packageCache, ref int entries)
    {
        if (!OperatingSystem.IsLinux())
        {
            bool present;
            try
            {
                present = new FileInfo(top).LinkTarget is not null || Directory.Exists(top) || File.Exists(top);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new LaunchException($"cannot examine {ContextLine.Escape(top)} in the v2 home: {ContextLine.Escape(ex.Message)}");
            }

            if (present)
            {
                throw new LaunchException($"the v2 home's {ContextLine.Escape(top)} can be checked for links on Linux only (spec 0.2, 0.3)");
            }

            return;
        }

        Visit(top, top, 0, rules, packageCache, belowNodeModules: false, ref entries);
    }

    /// <summary>
    /// One entry of <see cref="Walk"/> at <paramref name="depth"/> below <paramref name="top"/>, then (a folder) its
    /// entries one level deeper. <paramref name="belowNodeModules"/>: <paramref name="path"/> is below a folder named
    /// exactly <c>node_modules</c> that is itself below <paramref name="top"/> and part of a real package layout
    /// (<see cref="IsPackageZone"/>, issue #225). The recursion is at most
    /// <see cref="MaxWalkDepth"/> deep.
    /// </summary>
    private static void Visit(string path, string top, int depth, WalkRules rules, bool packageCache, bool belowNodeModules, ref int entries)
    {
        if (Examine(path) is not { } entry)
        {
            return;
        }

        if (entry.Type is EntryType.Symlink)
        {
            CheckLink(path, rules, packageCache, belowNodeModules);
            return;
        }

        if (!(packageCache && belowNodeModules) && entry is { Type: EntryType.Regular, Links: > 1 })
        {
            throw new LaunchException(packageCache
                ? $"the v2 home has a file with {entry.Links.ToString(CultureInfo.InvariantCulture)} hard links at {ContextLine.Escape(path)}: inside its opencode cache folder and plugins only a file below a node_modules folder may have more than one, and only below one of a real package layout (a package.json beside it), as another could be a v1 file that a rewrite in place would change (spec 0.2, 0.3)"
                : $"the v2 home has a file with {entry.Links.ToString(CultureInfo.InvariantCulture)} hard links at {ContextLine.Escape(path)}: nothing inside its data, state or config opencode folders or .opencode may have more than one, as another could be v1 data (spec 0.2, 0.3)");
        }

        if (entry.Type is not EntryType.Directory)
        {
            return;
        }

        bool childrenBelowNodeModules = belowNodeModules
            || (depth > 0 && IsPackageZone(path));

        foreach (string child in List(path, MaxWalkEntries - entries + 1))
        {
            if (++entries > MaxWalkEntries)
            {
                throw new LaunchException($"the v2 home's opencode folders and plugins have more than {MaxWalkEntries.ToString(CultureInfo.InvariantCulture)} entries, so they cannot be checked for links within the bound (at {ContextLine.Escape(child)})");
            }

            if (depth + 1 > MaxWalkDepth)
            {
                throw new LaunchException($"the v2 home has an entry more than {MaxWalkDepth.ToString(CultureInfo.InvariantCulture)} levels below {ContextLine.Escape(top)}, so it cannot be checked for links within the bound (at {ContextLine.Escape(child)})");
            }

            Visit(child, top, depth + 1, rules, packageCache, childrenBelowNodeModules, ref entries);
        }
    }

    /// <summary>
    /// Whether the folder at <paramref name="path"/> opens the hard-link exemption (issue #225): a
    /// folder named exactly <c>node_modules</c> whose parent folder holds a <c>package.json</c>
    /// entry — a package root, the layout a package manager fills its <c>node_modules</c> from (a
    /// project root for the walked folder's own zone, a package inside it for a nested
    /// <c>node_modules</c>, whose parent package has its own package.json). A folder merely named
    /// that — an empty one, or one planted beside no package.json — is no exempt zone: anything that
    /// can create a folder there could otherwise create the exempt zone by name alone and place a
    /// second name of a v1 file in it. The caller only asks below a walked folder, and only while no
    /// outer zone is already open (a nested <c>node_modules</c> inside one keeps the zone open by
    /// the outer one); the parent of the walked folder itself is never asked.
    /// </summary>
    private static bool IsPackageZone(string path)
    {
        if (!string.Equals(Path.GetFileName(path), "node_modules", StringComparison.Ordinal))
        {
            return false;
        }

        string parent = Path.GetDirectoryName(path) ?? path;
        return File.Exists(Path.Combine(parent, "package.json"));
    }

    /// <summary>
    /// Refuses the symlink at <paramref name="path"/> unless its real path (<see cref="ResolvedPath.Of"/>, which fails
    /// closed) exists, is at or under the real location of one of the six walked folders (<see cref="WalkRules.Walked"/>:
    /// the five <see cref="OpencodeFolders"/> and <see cref="Plugins"/>), and is not at, under or above any real v1
    /// folder. Anywhere else in the home is refused: a folder there is never walked, so it could hold a link into a v1
    /// folder; a target inside a walked folder is walked in its own place, which is why the link is not descended. A
    /// dangling link refuses (its target could be created later, anywhere). Every symlink the resolution passes through
    /// (<see cref="ResolvedPath.OfWithLinks"/>), not only its end, must sit at or under one of the walked folders' real
    /// locations (review F1-b): a hop elsewhere (in <c>/tmp</c>, in a v1 folder) is controlled by someone else, who
    /// could repoint it after the check. The link's folder is resolved first and the link from there (review m2), so a
    /// symlinked ancestor of the home (<c>/home -> /var/home</c>) is not a hop.
    /// Unless the link itself is below a <c>node_modules</c> folder of a package cache (<paramref name="packageCache"/>
    /// and <paramref name="belowNodeModules"/>, the <see cref="HardLinkFolders"/> exemption), it also refuses when its
    /// real target is at or under a folder named exactly <c>node_modules</c> below one of the
    /// <see cref="WalkRules.PackageCaches"/> (a file or a folder), or is a regular file with more than one hard link
    /// (review M1): otherwise a name outside that zone (<c>models.json</c>, <c>opencode.json</c>) could lead to a
    /// hard-linked file, a second name of a v1 file, which a rewrite in place through the link would change.
    /// A link in one of the four hard-link-free folders (not <paramref name="packageCache"/>: data, state, config,
    /// <c>.opencode</c>) also refuses when its real target (a file or a folder) is at, under or above any of the
    /// <see cref="WalkRules.PackageCaches"/> (review 5, MAJOR): a link to a folder above a <c>node_modules</c> zone
    /// (<c>config/opencode/foo -> cache/opencode</c>) would give a name in a hard-link-free folder
    /// (<c>foo/node_modules/...</c>, which opencode itself writes in config and <c>.opencode</c>) to a file in the
    /// exempt zone, which the walk never sees as that folder's. Refusing every route into the cache and plugins closes
    /// the class rather than only the folders above a zone. Links inside the cache and plugins keep the rules above: a
    /// name <c>foo/node_modules/...</c> there is in a zone anyway.
    /// </summary>
    private static void CheckLink(string path, WalkRules rules, bool packageCache, bool belowNodeModules)
    {
        string located = Path.Combine(ResolvedPath.Of(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        string real = ResolvedPath.OfWithLinks(located, out IReadOnlyList<string> hops);
        foreach (string hop in hops)
        {
            if (!rules.Walked.Any(folder => ResolvedPath.IsAtOrUnder(hop, folder)))
            {
                throw new LaunchException($"the v2 home has a symlink at {ContextLine.Escape(path)} whose resolution passes through the symlink {ContextLine.Escape(hop)}, outside its opencode folders and plugins: every link a link inside them leads through must be inside them too (spec 0.2, 0.3)");
            }
        }

        if (Examine(real) is not { } target)
        {
            if (Examine(path) is null)
            {
                return; // the link itself vanished during the walk: it leads nowhere
            }

            throw new LaunchException($"the v2 home has a dangling symlink at {ContextLine.Escape(path)} (it leads to {ContextLine.Escape(real)}, which does not exist): a link inside its opencode folders or plugins must lead to something inside the home (spec 0.2, 0.3)");
        }

        if (!rules.Walked.Any(folder => ResolvedPath.IsAtOrUnder(real, folder)))
        {
            throw new LaunchException($"the v2 home has a symlink at {ContextLine.Escape(path)} that leads to {ContextLine.Escape(real)}, outside its opencode folders and plugins: a link inside them must lead to something inside them, where it is checked too (spec 0.2, 0.3)");
        }

        RefuseRelatedFolders(path, real, rules, packageCache);

        bool exempt = packageCache && belowNodeModules;
        if (!exempt && rules.PackageCaches.Any(cache => IsInNodeModulesBelow(real, cache)))
        {
            throw new LaunchException($"the v2 home has a symlink at {ContextLine.Escape(path)} that leads to {ContextLine.Escape(real)}, inside a node_modules folder of its opencode cache folder or plugins: only a link inside such a folder may lead into one, as files there may be hard links of v1 files (spec 0.2, 0.3)");
        }

        if (exempt || target is not { Type: EntryType.Regular, Links: > 1 })
        {
            return;
        }

        throw new LaunchException($"the v2 home has a symlink at {ContextLine.Escape(path)} that leads to {ContextLine.Escape(real)}, a file with {target.Links.ToString(CultureInfo.InvariantCulture)} hard links: only a link below a node_modules folder of its opencode cache folder or plugins may lead to one, as another could be a v1 file that a rewrite in place would change (spec 0.2, 0.3)");
    }

    /// <summary>
    /// The <see cref="CheckLink"/> rules on folders the link's <paramref name="real"/> target may not be at, under or
    /// above: any real v1 folder, and (a link in a hard-link-free folder, not <paramref name="packageCache"/>) any of
    /// the <see cref="WalkRules.PackageCaches"/>, so data, state, config and <c>.opencode</c> never reach the cache or
    /// plugins through a link (review 5).
    /// </summary>
    private static void RefuseRelatedFolders(string path, string real, WalkRules rules, bool packageCache)
    {
        foreach (string folder in rules.V1)
        {
            if (ResolvedPath.IsAtOrUnder(real, folder) || ResolvedPath.IsAtOrUnder(folder, real))
            {
                throw new LaunchException($"the v2 home has a symlink at {ContextLine.Escape(path)} that leads to {ContextLine.Escape(real)}, which is, is inside or contains the v1 folder {ContextLine.Escape(folder)} (spec 0.2, 0.3)");
            }
        }

        if (packageCache)
        {
            return;
        }

        foreach (string cache in rules.PackageCaches)
        {
            if (ResolvedPath.IsAtOrUnder(real, cache) || ResolvedPath.IsAtOrUnder(cache, real))
            {
                throw new LaunchException($"the v2 home has a symlink at {ContextLine.Escape(path)} in its data, state or config opencode folders or .opencode that leads to {ContextLine.Escape(real)}, which is, is inside or contains {ContextLine.Escape(cache)}: a link there may not reach its opencode cache folder or plugins, where files below a node_modules folder may be hard links of v1 files (spec 0.2, 0.3)");
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="real"/> is at or under a folder named exactly <c>node_modules</c> (ordinal) strictly below
    /// <paramref name="cache"/>, the zone where <see cref="Visit"/> allows hard-linked files (the cache folder itself is
    /// never the zone, as in <see cref="Visit"/>'s <c>depth &gt; 0</c>).
    /// </summary>
    private static bool IsInNodeModulesBelow(string real, string cache)
    {
        if (!ResolvedPath.IsAtOrUnder(real, cache))
        {
            return false;
        }

        string relative = Path.GetRelativePath(cache, real);
        return relative is not "." && relative
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Any(component => string.Equals(component, "node_modules", StringComparison.Ordinal));
    }

    private static (EntryType Type, uint Links)? Examine(string path)
    {
        try
        {
            return NativeMethods.EntryOf(path);
        }
        catch (IOException ex)
        {
            throw new LaunchException($"cannot examine {ContextLine.Escape(path)} in the v2 home: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// The entries of the folder <paramref name="path"/> (hidden ones included, none skipped), at most
    /// <paramref name="limit"/> of them (the caller refuses when it gets more than it has left); empty when the folder
    /// disappeared. Throws <see cref="LaunchException"/> when it cannot be read.
    /// </summary>
    private static List<string> List(string path, int limit)
    {
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
            MatchType = MatchType.Simple,
        };
        try
        {
            return [.. Directory.EnumerateFileSystemEntries(path, "*", options).Take(limit)];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LaunchException($"cannot read {ContextLine.Escape(path)} in the v2 home: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// The environment of a v2 process, the only way to get it: runs <see cref="Check"/> first (its
    /// <see cref="LaunchException"/> passes through, so a caller that gets no environment starts no process), then
    /// returns the five <see cref="IsolatedVariables"/> inside the home, <c>OPENCODE_DISABLE_AUTOUPDATE=true</c> and the
    /// <see cref="ProjectConfigSwitches"/>, the <see cref="CodeLoadSwitches"/> and <c>GIT_CONFIG_GLOBAL</c> = the
    /// home's <c>.gitconfig</c> (V3). None of the <see cref="ClearedVariables"/> (no password variable,
    /// operator ruling G2: the server reads its password from <see cref="ServiceFile"/>; the launcher reads it from the
    /// password file and passes it only to the v2 run client, as <c>OPENCODE_PASSWORD</c>
    /// (<c>Opencode2Runtime.ClientEnvironment</c>, decision #232); no config override). The caller adds PATH and the rest, never passes a <see cref="ClearedVariables"/> one
    /// through from its own environment, and calls this immediately before <c>Process.Start</c> (P3-02's install and
    /// server start, P3-04's client): what changes between this call and the process's own first access is not seen.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment()
    {
        Check();
        Dictionary<string, string> variables = Variables();
        return variables.Keys.Any(k => ClearedVariables.Contains(k, StringComparer.Ordinal))
            ? throw new LaunchException("the v2 environment would carry a config override or password variable (V3, S1)")
            : variables;
    }

    /// <summary>
    /// The unchecked variables behind <see cref="Environment"/>; nothing else may hand them out.
    /// </summary>
    private Dictionary<string, string> Variables()
    {
        Dictionary<string, string> variables = new(StringComparer.Ordinal)
        {
            ["HOME"] = Root,
            ["XDG_DATA_HOME"] = DataHome,
            ["XDG_STATE_HOME"] = StateHome,
            ["XDG_CONFIG_HOME"] = ConfigHome,
            ["XDG_CACHE_HOME"] = CacheHome,
            ["OPENCODE_DISABLE_AUTOUPDATE"] = "true",
        };
        foreach ((string name, string value) in ProjectConfigSwitches.Concat(CodeLoadSwitches))
        {
            variables[name] = value;
        }

        variables[GitConfigGlobalVariable] = Path.Combine(Root, PluginPins.GitConfigName);
        return variables;
    }

    /// <summary>
    /// <see cref="Root"/> and every folder between it and each of the five <see cref="OpencodeFolders"/>, in order,
    /// each once.
    /// </summary>
    private List<string> ComponentsDownToOpencodeFolders()
    {
        List<string> components = [Root];
        foreach (string folder in OpencodeFolders)
        {
            string current = Root;
            foreach (string part in Path.GetRelativePath(Root, folder).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if (!components.Contains(current, StringComparer.Ordinal))
                {
                    components.Add(current);
                }
            }
        }

        return components;
    }
}
