// Spec S1: what `opencode2 unit` builds the unit text from on this host (a test gives its own).

namespace LeanWorker;

/// <summary>
/// runtime.json, the v1 folders the home is guarded against, the real lean-worker config directory, the launcher's
/// own executable, the package cache (plan G18, ruling G2) and the tool-scratch root (#479 follow-up,
/// <see cref="ToolScratch.Variable"/>, else the state directory).
/// </summary>
internal sealed record UnitInputs(RuntimeConfig Config, IReadOnlyList<string> V1Folders, string ConfigDir, string Launcher, string NugetPackages, string ToolScratchRoot);
