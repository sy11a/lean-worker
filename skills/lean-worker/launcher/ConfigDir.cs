// The per-user configuration directory: LEAN_WORKER_CONFIG_DIR (for tests), else $XDG_CONFIG_HOME/lean-worker/,
// else ~/.config/lean-worker/ (spec section 13). The directory never depends on the current directory.

namespace LeanWorker;

/// <summary>
/// The directory the operator's lean-worker files live in (<c>runtime.json</c>, <c>context-line.json</c>).
/// </summary>
internal sealed record ConfigDir(string Root)
{
    public const string OverrideVariable = "LEAN_WORKER_CONFIG_DIR";

    /// <summary>
    /// Resolves the directory from an environment lookup and the home directory, so a test passes both.
    /// An empty variable counts as unset. A relative XDG_CONFIG_HOME is ignored, as if unset (XDG spec); a relative
    /// LEAN_WORKER_CONFIG_DIR, or a relative or empty home when it is needed, throws <see cref="LaunchException"/>.
    /// No <c>~</c> is expanded.
    /// </summary>
    public static ConfigDir Resolve(Func<string, string?> env, string home)
    {
        string? explicitDir = env(OverrideVariable);
        if (!string.IsNullOrEmpty(explicitDir))
        {
            return Path.IsPathFullyQualified(explicitDir)
                ? new ConfigDir(explicitDir)
                : throw new LaunchException($"{OverrideVariable} must be an absolute path, got \"{ContextLine.Escape(explicitDir)}\" (no ~ is expanded)");
        }

        string? xdg = env("XDG_CONFIG_HOME");
        if (!string.IsNullOrEmpty(xdg) && Path.IsPathFullyQualified(xdg))
        {
            return new ConfigDir(Path.Combine(xdg, "lean-worker"));
        }

        if (string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home))
        {
            throw new LaunchException($"the home directory is {(string.IsNullOrEmpty(home) ? "not set" : $"not an absolute path (\"{ContextLine.Escape(home)}\")")}, so the config directory cannot be found; set {OverrideVariable} or XDG_CONFIG_HOME to an absolute path");
        }

        return new ConfigDir(Path.Combine(home, ".config", "lean-worker"));
    }

    /// <summary>
    /// The directory for this process's environment.
    /// </summary>
    public static ConfigDir FromEnvironment() =>
        Resolve(name => Environment.GetEnvironmentVariable(name), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// The path of a file in the directory.
    /// </summary>
    public string File(string name) => Path.Combine(Root, name);
}
