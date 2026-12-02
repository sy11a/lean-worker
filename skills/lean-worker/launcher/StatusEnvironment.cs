namespace LeanWorker;

/// <summary>
/// What `status` reads from its surroundings besides /proc and the clock (those are the reader's):
/// the environment variables that tell who the caller is (a lookup function) and the folder of the
/// per-user index. A test passes its own; <see cref="None"/> has no variables and no index.
/// </summary>
internal sealed record StatusEnvironment(Func<string, string?> Variable, string? IndexFolder)
{
    /// <summary>
    /// Why the operator's <c>context-line.json</c> cannot be used (spec C3), or null when it can or when the
    /// environment does not check it (<see cref="None"/> and a test's own environment).
    /// </summary>
    public Func<string?> ContextLineError { get; init; } = static () => null;

    /// <summary>
    /// The sources of the one table besides the index (spec T1: the opencode 2 server, the undelivered wakes, the
    /// Claude records); <see cref="StatusSources.None"/> (the v1 table) unless the environment gives them.
    /// </summary>
    public StatusSources Sources { get; init; } = StatusSources.None;

    /// <summary>
    /// No environment at all: no caller identity, no index.
    /// </summary>
    public static StatusEnvironment None { get; } = new(_ => null, IndexFolder: null);

    /// <summary>
    /// This process's environment and the index folder it names; it checks the operator's
    /// <c>context-line.json</c> and the shipped one.
    /// </summary>
    public static StatusEnvironment Host()
    {
        return new StatusEnvironment(name => HostVariable(name), StatusIndex.Folder(name => HostVariable(name)))
        {
            ContextLineError = static () => CheckContextLine(() => ConfigDir.FromEnvironment(), ContextLine.ShippedPath()),
            Sources = StatusSources.Host(name => HostVariable(name)),
        };
    }

    /// <summary>
    /// The reason <c>context-line.json</c> cannot be loaded (the shipped file, the user's file in the
    /// config directory, or the config directory itself), or null when it loads.
    /// </summary>
    internal static string? CheckContextLine(Func<ConfigDir> configDir, string shippedFile)
    {
        try
        {
            _ = ContextLine.Load(configDir(), shippedFile);
            return null;
        }
        catch (LaunchException ex)
        {
            return ex.Message;
        }
    }

    private static string? HostVariable(string name) => Environment.GetEnvironmentVariable(name);
}
