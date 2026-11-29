// The per-user configuration directory: LEAN_WORKER_CONFIG_DIR (for tests), else $XDG_CONFIG_HOME/lean-worker/,
// else ~/.config/lean-worker/ (spec section 13).

namespace LeanWorker;

/// <summary>
/// The directory the operator's lean-worker files live in (<c>runtime.json</c>, <c>context-line.json</c>).
/// </summary>
internal sealed record ConfigDir(string Root)
{
    public const string OverrideVariable = "LEAN_WORKER_CONFIG_DIR";

    /// <summary>
    /// Resolves the directory from an environment lookup and the home directory, so a test passes both.
    /// An empty variable counts as unset.
    /// </summary>
    public static ConfigDir Resolve(Func<string, string?> env, string home)
    {
        string? explicitDir = env(OverrideVariable);
        if (!string.IsNullOrEmpty(explicitDir))
        {
            return new ConfigDir(explicitDir);
        }

        string? xdg = env("XDG_CONFIG_HOME");
        string root = string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg;
        return new ConfigDir(Path.Combine(root, "lean-worker"));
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
