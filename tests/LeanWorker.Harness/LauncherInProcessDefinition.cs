using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// The cases that run the launcher in this process and change its environment: never in parallel with another case.
/// Every class that uses <see cref="V2LaunchRig"/> (its launch environment changes HOME, the XDG folders, PATH and the
/// working directory of the whole process) is in this collection: <see cref="LaunchCheckCases"/>,
/// <see cref="IdentityCases"/>, <see cref="ClientDriveCases"/>. The rig refuses a case of a collection that may run in
/// parallel, and a case made while an earlier case's launch environment is still in place.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LauncherInProcessDefinition
{
    /// <summary>
    /// The collection's name.
    /// </summary>
    public const string Name = "launcher-in-process";
}
