// The v2 home (spec 0.3, section 13): the HOME of the opencode 2 server and of every v2 client, with the four XDG
// directories inside it, laid out as the harness's HarnessHome lays out its temp home. A v2 binary is never started
// without these five variables pointing into it. The home must never be, contain or sit inside one of the user's v1
// folders (0.2), compared by real path, and no folder from the home down to its opencode folders may be a symlink
// (one could lead into a v1 folder after the home itself was checked).

namespace LeanWorker;

internal sealed class V2Home
{
    /// <summary>
    /// The variables that point into the home (spec 0.3).
    /// </summary>
    public static readonly string[] IsolatedVariables = ["HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"];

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

    private readonly IReadOnlyList<string> _v1Folders;

    private V2Home(string root, IReadOnlyList<string> v1Folders)
    {
        Root = root;
        _v1Folders = v1Folders;
    }

    /// <summary>
    /// The home (<c>HOME</c>), as written in <c>runtime.json</c>.
    /// </summary>
    public string Root { get; }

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
    /// above a v1 folder. A path that cannot be resolved or examined also refuses.
    /// <para>
    /// <see cref="Create(string, IReadOnlyList{string})"/> runs it once. The home can change after that (a tool shell
    /// runs with <c>HOME</c> set to it), so whoever starts a v2 process (P3-02's install and server start, P3-04's
    /// client) calls <c>home.Check()</c> again on the same <see cref="V2Home"/> immediately before
    /// <c>Process.Start</c>, and does not start the process when it throws. What changes between that call and the
    /// process's own first access is not seen.
    /// </para>
    /// </summary>
    public void Check()
    {
        string realRoot = ResolvedPath.Of(Root);
        string[] v1 = [.. _v1Folders.Select(f => ResolvedPath.Of(f)).Distinct(StringComparer.Ordinal)];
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
    }

    /// <summary>
    /// The environment of a v2 process: the five <see cref="IsolatedVariables"/> inside the home and
    /// <c>OPENCODE_DISABLE_AUTOUPDATE=true</c> (V3). No password variable (operator ruling G2: the server reads its
    /// password from <see cref="ServiceFile"/>, a client from the password file). The caller adds PATH and the rest.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = Root,
            ["XDG_DATA_HOME"] = DataHome,
            ["XDG_STATE_HOME"] = StateHome,
            ["XDG_CONFIG_HOME"] = ConfigHome,
            ["XDG_CACHE_HOME"] = CacheHome,
            ["OPENCODE_DISABLE_AUTOUPDATE"] = "true",
        };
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
