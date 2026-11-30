// Spec V3: one file of a pinned plugin folder's source, as `opencode2 install` copies it into the v2 home.

namespace LeanWorker;

/// <summary>
/// One file of a plugin folder's source: its path relative to the folder (<c>/</c> separators) and its bytes.
/// </summary>
internal sealed record PluginFile(string RelativePath, byte[] Content);
