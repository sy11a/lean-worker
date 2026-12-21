// The tool-scratch root outside the v2 home (#479 follow-up): where the generated unit points the language
// tooling environment (GOCACHE, GOMODCACHE, GOPATH, GOENV, GOPLSCACHE, UV_CACHE_DIR, UV_PYTHON_INSTALL_DIR,
// UV_TOOL_DIR, DOTNET_CLI_HOME) and where `opencode2 check --home <home> --sweep` (run by hand) moves the scratch
// the running server has already written into the home (the server's XDG_* sit inside it, so its language tooling
// re-creates the entries on every client contact).
// The root is pinned into the unit as LEAN_WORKER_TOOL_SCRATCH: under the unit's environment HOME and
// XDG_STATE_HOME point into the v2 home, so the state directory cannot be re-derived there. Without the
// variable the dedicated folder <state directory>/tool-scratch gives it. Nothing here deletes: the unit's pre-start
// only mkdir -p, and the sweep moves (never removes).

namespace LeanWorker;

internal static class ToolScratch
{
    /// <summary>
    /// The variable that pins the scratch root into the unit. Only a hand-run <c>check --sweep</c> reads it (the
    /// unit's own <c>ExecStartPre=</c> runs the check without <c>--sweep</c>; under the unit's environment HOME and
    /// XDG_STATE_HOME are the v2 home's, so the pin is what keeps the root outside it).
    /// </summary>
    public const string Variable = "LEAN_WORKER_TOOL_SCRATCH";

    /// <summary>
    /// The folder under the state directory that is the default scratch root (never the state directory itself, which
    /// holds the ledger and status files).
    /// </summary>
    public const string DefaultFolder = "tool-scratch";

    /// <summary>
    /// The folder of the scratch root the sweep moves entries into (<c>swept/&lt;.config|.cache|home&gt;/&lt;name&gt;</c>):
    /// apart from the folders the unit creates, so a sweep never meets them.
    /// </summary>
    public const string SweptFolder = "swept";

    /// <summary>
    /// The scratch folder names the unit creates and points the tooling variables at; <c>go-env</c> holds the
    /// <c>go.env</c> file <c>GOENV</c> names, which go creates itself.
    /// </summary>
    private static readonly string[] _folders = ["go-build", "go-mod", "go-path", "go-env", "gopls-cache", "uv-cache", "uv-python", "uv-tools", "dotnet-cli"];

    /// <summary>
    /// The scratch root for an environment: the variable when it holds an absolute path, else
    /// <see cref="DefaultFolder"/> under the state directory (<see cref="StatusIndex.StateRoot"/>); <see langword="null"/>
    /// when neither gives one.
    /// </summary>
    public static string? Root(Func<string, string?> env) =>
        Absolute(env(Variable)) ?? (StatusIndex.StateRoot(env) is { } state ? Path.Combine(state, DefaultFolder) : null);

    /// <summary>
    /// The scratch root of this host; a <see cref="LaunchException"/> when neither the variable nor the state
    /// directory gives an absolute path.
    /// </summary>
    public static string RootForHost()
    {
        return Root(env => Environment.GetEnvironmentVariable(env))
            ?? throw new LaunchException($"no tool-scratch root is known ({Variable} and the state directory (LEAN_WORKER_STATE_DIR, XDG_STATE_HOME, HOME) give no absolute path)");
    }

    /// <summary>
    /// Refuses (<see cref="LaunchException"/>) a scratch root that is, or sits inside, the v2 home or one of the v1
    /// folders the home is guarded against: the home check would refuse the scratch the next start, and a v1 folder
    /// is not the launcher's to fill. The under-test is <see cref="ResolvedPath.IsAtOrUnder"/> (one helper, both
    /// sides real paths): the hand-rolled prefix compare it replaces diverged on the file system root — a guard of
    /// <c>/</c> trimmed to a <c>//</c> prefix that no absolute path starts with, so a root <i>inside</i> such a
    /// guard passed while a root <i>at</i> it refused.
    /// </summary>
    public static void RefuseInside(string root, V2Home home)
    {
        ArgumentNullException.ThrowIfNull(home);
        string real = ResolvedPath.Of(Path.GetFullPath(root));
        foreach ((string folder, string what) in new[] { (home.Root, "the v2 home") }.Concat(home.GuardedV1Folders.Select(f => (f, "a v1 folder"))))
        {
            string other = ResolvedPath.Of(Path.GetFullPath(folder));
            if (ResolvedPath.IsAtOrUnder(real, other))
            {
                throw new LaunchException($"the tool-scratch root {ContextLine.Escape(root)} is inside {what} {ContextLine.Escape(folder)}; choose a root outside the v2 home and the v1 folders ({Variable})");
            }
        }
    }

    /// <summary>
    /// The unit's <c>Environment=</c> pairs for the scratch root: the pin itself, then one per tooling variable,
    /// each pointed at a folder under <paramref name="root"/> (the GOENV one at the file go keeps its env in).
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> UnitVariables(string root)
    {
        return
        [
            (Variable, root),
            ("GOCACHE", Path.Combine(root, "go-build")),
            ("GOMODCACHE", Path.Combine(root, "go-mod")),
            ("GOPATH", Path.Combine(root, "go-path")),
            ("GOENV", Path.Combine(root, "go-env", "go.env")),
            ("GOPLSCACHE", Path.Combine(root, "gopls-cache")),
            ("UV_CACHE_DIR", Path.Combine(root, "uv-cache")),
            ("UV_PYTHON_INSTALL_DIR", Path.Combine(root, "uv-python")),
            ("UV_TOOL_DIR", Path.Combine(root, "uv-tools")),
            ("DOTNET_CLI_HOME", Path.Combine(root, "dotnet-cli")),
        ];
    }

    /// <summary>
    /// The directories the unit's <c>ExecStartPre=</c> <c>mkdir -p</c> creates under the root, in the order the
    /// unit lists them.
    /// </summary>
    public static string[] UnitDirectories(string root) =>
        [.. _folders.Select(f => Path.Combine(root, f))];

    private static string? Absolute(string? path) => path is { Length: > 0 } && Path.IsPathFullyQualified(path) ? path : null;
}
