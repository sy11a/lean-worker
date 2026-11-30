// The v2 home (spec 0.3, section 13): the HOME of the opencode 2 server and of every v2 client, with the four XDG
// directories inside it, laid out as the harness's HarnessHome lays out its temp home. A v2 binary is never started
// without these five variables pointing into it. The home must never be, contain or sit inside one of the real
// home's v1 folders (0.2), compared by real path.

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

    private V2Home(string root) => Root = root;

    /// <summary>
    /// The home (<c>HOME</c>), as written in <c>runtime.json</c>.
    /// </summary>
    public string Root { get; }

    public string DataHome => Path.Combine(Root, ".local", "share");

    public string StateHome => Path.Combine(Root, ".local", "state");

    public string ConfigHome => Path.Combine(Root, ".config");

    public string CacheHome => Path.Combine(Root, ".cache");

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
    /// The home at <paramref name="root"/>, refused (<see cref="LaunchException"/>) unless it is an absolute path that
    /// is not, does not contain and is not inside one of <paramref name="realHome"/>'s <see cref="V1Folders"/>, every
    /// path compared by its real path (<see cref="ResolvedPath"/>). A path that cannot be resolved also refuses. The
    /// check is made once, here (a path swapped later is not seen).
    /// </summary>
    public static V2Home Create(string root, string realHome)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(realHome);
        if (!Path.IsPathFullyQualified(root))
        {
            throw new LaunchException($"the v2 home must be an absolute path, got \"{ContextLine.Escape(root)}\"");
        }

        if (!Path.IsPathFullyQualified(realHome))
        {
            throw new LaunchException("the home directory is not an absolute path, so the v2 home cannot be checked against the v1 folders");
        }

        string realRoot = ResolvedPath.Of(root);
        string resolvedHome = ResolvedPath.Of(realHome);
        foreach (string folder in V1Folders)
        {
            string v1 = ResolvedPath.Of(Path.Combine(resolvedHome, folder));
            if (ResolvedPath.IsAtOrUnder(realRoot, v1))
            {
                throw new LaunchException($"the v2 home {ContextLine.Escape(root)} (real path {ContextLine.Escape(realRoot)}) is or is inside the v1 folder {ContextLine.Escape(v1)} (spec 0.2, 0.3)");
            }

            if (ResolvedPath.IsAtOrUnder(v1, realRoot))
            {
                throw new LaunchException($"the v2 home {ContextLine.Escape(root)} (real path {ContextLine.Escape(realRoot)}) contains the v1 folder {ContextLine.Escape(v1)} (spec 0.2, 0.3)");
            }
        }

        return new V2Home(root);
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
}
