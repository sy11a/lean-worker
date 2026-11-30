// One entry of opencode-versions.json (spec V1, V3, section 13): the accepted version, the npm integrity of its
// platform package (checked by `opencode2 install` before unpacking, 0.5), the battery run that admitted it (V2), the
// day it was added, and the content hash of every local plugin folder the v2 home may load with it (V3).

namespace LeanWorker;

/// <param name="Version">The exact version string (compared ordinally).</param>
/// <param name="Integrity"><c>sha512-&lt;base64&gt;</c> of the <c>@opencode/cli-linux-x64</c> tarball.</param>
/// <param name="Battery">The battery run's log link (V2).</param>
/// <param name="Added">The day the entry was added.</param>
/// <param name="Plugins">Plugin folder name to <c>sha256-&lt;base64&gt;</c> folder hash (<see cref="PluginPins.FolderHash"/>).</param>
internal sealed record OpencodeVersion(string Version, string Integrity, string Battery, string Added, IReadOnlyDictionary<string, string> Plugins);
