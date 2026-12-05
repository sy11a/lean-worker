using System.Text.Json.Nodes;
using Xunit;
using Xunit.v3;

namespace LeanWorker.Harness;

/// <summary>
/// What every rig that runs the launcher in this process shares (<see cref="V2LaunchRig"/>, <see cref="V1LaunchRig"/>):
/// a launch environment changes the process's HOME, XDG folders, PATH and working directory, so a rig refuses a case
/// outside a collection that never runs in parallel (<see cref="LauncherInProcessDefinition"/>) and refuses to be made
/// while another rig's launch environment is still in place; there is one launch environment at a time in the process,
/// and a rig's dispose waits (<see cref="DrainAsync"/>) for a launch of its own still running.
/// </summary>
internal static class InProcessLaunch
{
    /// <summary>
    /// How long a rig's dispose waits for a background launch to end once its server is stopped (the follower's
    /// reconnect window, the stop's waits and the client's grace fit in it).
    /// </summary>
    public static readonly TimeSpan Drain = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The variables that give a launch an owner track (the track variable, a calling session whose repository name
    /// would be used, and the run id a launcher inside a worker records as its parent); every launch environment
    /// clears them.
    /// </summary>
    public static readonly string[] TrackVariables =
    [
        OwnerKeys.TrackVariable, OwnerKeys.OwnerVariable, OwnerKeys.RunIdVariable, OwnerKeys.ClaudeSessionVariable, OwnerKeys.ClaudePidVariable,
        OwnerKeys.OpencodeSessionVariable, OwnerKeys.OpencodePidVariable,
    ];

    /// <summary>
    /// The rig (its root) whose launch environment is in place, or null.
    /// </summary>
    private static string? _owner;

    /// <summary>
    /// The case of a <paramref name="rig"/> runs alone: its collection never runs in parallel with another, and no
    /// earlier rig's launch environment is still in place (a harness home made now would see that HOME).
    /// </summary>
    public static void RequireAlone(string rig)
    {
        if (TestContext.Current.TestCollection is not IXunitTestCollection { DisableParallelization: true })
        {
            throw new InvalidOperationException("harness guard: a " + rig + " case changes the process environment; put its class in the "
                + LauncherInProcessDefinition.Name + " collection (DisableParallelization); nothing is started");
        }

        string? owner = Volatile.Read(ref _owner);
        _ = owner is null
            ? owner
            : throw new InvalidOperationException("harness guard: the launch environment of the rig in " + owner
                + " is still in place (a launch of an earlier case still runs); nothing is started");
    }

    /// <summary>
    /// Puts <paramref name="variables"/> (a null value removes one) and the working directory <paramref name="cwd"/> in
    /// place for <paramref name="owner"/> until the scope is disposed, which puts everything back. A second launch
    /// environment, of this rig or another, is refused while the first is in place.
    /// </summary>
    public static IDisposable Enter(string owner, string cwd, IEnumerable<(string Name, string? Value)> variables)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(variables);
        if (Interlocked.CompareExchange(ref _owner, owner, comparand: null) is { } other)
        {
            throw new InvalidOperationException("harness guard: the launch environment of the rig in " + other + " is already in place; one launch at a time");
        }

        Dictionary<string, string?> old = new(StringComparer.Ordinal);
        Restore restore = new(Directory.GetCurrentDirectory(), old);
        try
        {
            foreach ((string name, string? value) in variables)
            {
                _ = old.TryAdd(name, Environment.GetEnvironmentVariable(name));
                Environment.SetEnvironmentVariable(name, value);
            }

            Directory.SetCurrentDirectory(cwd);
            return restore;
        }
        catch
        {
            restore.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A launch's prices file (<c>--prices</c>, the project's slot of <see cref="PriceBook.Load"/>): <paramref name="provider"/>
    /// metered and priced as itself, <paramref name="model"/> (<c>provider/model</c>) at <paramref name="input"/> and
    /// <paramref name="output"/> USD per million tokens, and <c>unknownModel: "error"</c>, so a model without a price
    /// fails the launch instead of being priced as another.
    /// </summary>
    public static void WriteMeteredPrices(string file, string provider, string model, decimal input, decimal output)
    {
        File.WriteAllText(file, new JsonObject
        {
            ["unknownModel"] = "error",
            ["providers"] = new JsonObject { [provider] = new JsonObject { ["billing"] = "metered", ["priceAs"] = provider } },
            ["models"] = new JsonObject { [model] = new JsonObject { ["input"] = input, ["output"] = output } },
        }.ToJsonString());
    }

    /// <summary>
    /// The user's context-line.json in the launch's config directory <paramref name="configDir"/>: the window of
    /// <paramref name="model"/>, so the launch's fill gauge has that limit for it (the shipped file lists real models only).
    /// </summary>
    public static void WriteWindow(string configDir, string model, int window)
    {
        File.WriteAllText(Path.Combine(configDir, ContextLine.FileName), new JsonObject
        {
            ["schema"] = 1,
            ["models"] = new JsonObject { [model] = new JsonObject { ["window"] = window } },
        }.ToJsonString());
    }

    /// <summary>
    /// Waits (up to <see cref="Drain"/>) until the launch environment of <paramref name="owner"/> is gone; true when it
    /// is.
    /// </summary>
    public static async Task<bool> DrainAsync(string owner)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (Volatile.Read(ref _owner) == owner && TimeProvider.System.GetElapsedTime(start) < Drain)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, CancellationToken.None);
        }

        return Volatile.Read(ref _owner) != owner;
    }

    /// <summary>
    /// Puts the working directory and the variables a launch environment changed back, then lets the next launch
    /// environment in.
    /// </summary>
    private sealed class Restore(string cwd, Dictionary<string, string?> variables) : IDisposable
    {
        public void Dispose()
        {
            Directory.SetCurrentDirectory(cwd);
            foreach ((string name, string? value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            Volatile.Write(ref _owner, null);
        }
    }
}
