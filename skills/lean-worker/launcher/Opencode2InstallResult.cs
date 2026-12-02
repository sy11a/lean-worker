// What `opencode2 install` did, for the command's report (never the password).

namespace LeanWorker;

/// <summary>
/// What an install did: the version, the home, the package folder, the binary link and its target, the plugin folders
/// with their hashes, the files written, the server's port, whether the password was kept, and the unit's name.
/// </summary>
internal sealed record Opencode2InstallResult(
    string Version, string Home, string Lib, string Binary, string BinaryTarget,
    IReadOnlyList<(string Name, string Folder, string Hash)> Plugins,
    string ConfigFile, string ServiceFile, int Port, bool PasswordKept, string PasswordFile, string GitConfig, string Unit)
{
    /// <summary>
    /// R5: the <c>compaction.buffer</c> written and what it was computed from; null on a result made without it.
    /// </summary>
    public CompactionBuffer? Compaction { get; init; }
}
