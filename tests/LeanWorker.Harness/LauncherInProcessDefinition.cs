using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The cases that run the launcher in this process and change its environment: never in parallel with another case.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LauncherInProcessDefinition
{
    /// <summary>
    /// The collection's name.
    /// </summary>
    public const string Name = "launcher-in-process";
}
