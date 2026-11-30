namespace LeanWorker.Tests;

/// <summary>
/// A temp HOME for an in-process launch (review m7): HOME, XDG_CACHE_HOME and LEAN_WORKER_CONFIG_DIR point into a temp
/// folder of this scope, and XDG_DATA_HOME, XDG_STATE_HOME and XDG_CONFIG_HOME are removed (so they fall back into the
/// temp HOME), so the launch reads neither the real <c>~/.config/lean-worker/runtime.json</c> nor the real v1 folders
/// through these variables, and writes no quota cache into the real home. A variable that already points into the
/// temp folder (a test's own isolation, as RuntimeByProviderTests' XDG_CONFIG_HOME) is kept. Dispose puts the old
/// values back and deletes the folder. Process-global: use only in the "launcher-process-state" collection.
/// (The passwd entry's home, which <see cref="V2Home.ThisUsersV1Folders"/> also guards, is only resolved, never
/// written.)
/// </summary>
internal sealed class IsolatedHome : IDisposable
{
    private static readonly string[] _fallBack = ["XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME"];

    private readonly EnvScope _scope;

    public IsolatedHome()
    {
        Root = Directory.CreateTempSubdirectory("lw-home").FullName;
        Home = Directory.CreateDirectory(Path.Combine(Root, "home")).FullName;
        Cache = Directory.CreateDirectory(Path.Combine(Root, "cache")).FullName;
        Config = Directory.CreateDirectory(Path.Combine(Root, "config")).FullName;
        List<(string Name, string? Value)> vars = [];
        Add(vars, "HOME", Home);
        Add(vars, "XDG_CACHE_HOME", Cache);
        Add(vars, ConfigDir.OverrideVariable, Config);
        foreach (string name in _fallBack)
        {
            Add(vars, name, value: null);
        }

        _scope = new([.. vars]);
    }

    public string Root { get; }

    public string Home { get; }

    public string Cache { get; }

    public string Config { get; }

    public void Dispose()
    {
        _scope.Dispose();
        RunAsyncGolden.DeleteTempDir(Root);
    }

    /// <summary>
    /// Whether <paramref name="path"/> is inside the temp folder (where every test's own folder lives).
    /// </summary>
    internal static bool IsTemp(string? path)
    {
        string temp = Path.GetTempPath();
        return path is { Length: > 0 } && Path.IsPathFullyQualified(path)
               && Path.GetFullPath(path).StartsWith(temp.EndsWith('/') ? temp : temp + "/", StringComparison.Ordinal);
    }

    private static void Add(List<(string Name, string? Value)> vars, string name, string? value)
    {
        if (IsTemp(Environment.GetEnvironmentVariable(name)))
        {
            return;
        }

        vars.Add((name, value));
    }
}
