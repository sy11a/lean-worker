using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace LeanWorker.Harness;

/// <summary>
/// P3-05: what a v2 home of the battery needs for a passing launch with the guard: the shipped
/// <c>lean-worker-guard</c> folder copied into <c>&lt;home&gt;/plugins/</c>, the accepted entry that pins it (the way
/// HX-V3-pins pins a local plugin: 2.4.2 with its pinned integrity and the folder's hash), the variables the unit gives
/// the server (SHELL, the git pins) and the launch's sandbox check.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static class V2GuardSetup
{
    /// <summary>
    /// The uid a file owned by an unmapped user shows inside a user namespace (the kernel's overflow uid), as
    /// <see cref="V2WorkerChecks.SandboxProblem"/> words it.
    /// </summary>
    private const string OverflowOwner = "(owner 65534,";

    /// <summary>
    /// The guard folder of the v2 home <paramref name="home"/>.
    /// </summary>
    public static string Folder(string home, string name = V2WorkerChecks.GuardName) => Path.Combine(home, "plugins", name);

    /// <summary>
    /// The shipped guard's files (<see cref="Opencode2Install.EmbeddedPluginFiles"/>).
    /// </summary>
    public static IReadOnlyList<PluginFile> GuardFiles() => Opencode2Install.EmbeddedPluginFiles(V2WorkerChecks.GuardName);

    /// <summary>
    /// Writes <paramref name="files"/> into the plugin folder <paramref name="name"/> of <paramref name="home"/>; returns
    /// its folder hash (<see cref="PluginPins.FolderHash"/>).
    /// </summary>
    public static string Install(string home, string name, IReadOnlyList<PluginFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        string folder = Folder(home, name);
        foreach (PluginFile file in files)
        {
            string path = Path.Combine(folder, file.RelativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Content);
        }

        return PluginPins.FolderHash(folder);
    }

    /// <summary>
    /// The accepted list: 2.4.2 with the integrity tests/harness/opencode-binaries.json pins and
    /// <c>plugins</c> = <paramref name="pins"/> (name to folder hash; the guard among them).
    /// </summary>
    public static OpencodeVersions Accepted(IEnumerable<(string Name, string Hash)> pins)
    {
        Dictionary<string, string> plugins = pins.ToDictionary(p => p.Name, p => p.Hash, StringComparer.Ordinal);
        return OpencodeVersions.ForTestEntries([new OpencodeVersion(OpencodeBinary.Version, PackageTgz.PinnedIntegrity(OpencodeBinary.Version), "harness", "2026-12-01", plugins)]);
    }

    /// <summary>
    /// The unit's environment for the server of the v2 home <paramref name="home"/>, as UnitText writes it, but for the
    /// isolated variables the harness home sets to the same paths: <see cref="V2Home.Environment"/> (the project-config
    /// and code-load switches, <c>BUN_RUNTIME_TRANSPILER_CACHE_PATH=0</c> among them), SHELL pinned to bash (the guard
    /// refuses every shell call otherwise) and the server's git pinned (<see cref="V2Home.ServerGitPins"/> as
    /// GIT_CONFIG_COUNT/KEY/VALUE pairs).
    /// </summary>
    public static Dictionary<string, string?> UnitVariables(string home)
    {
        Dictionary<string, string?> env = new(StringComparer.Ordinal);
        foreach ((string name, string value) in V2Home.Create(home, []).Environment().Where(kv => !HarnessHome.IsolatedVariables.Contains(kv.Key, StringComparer.Ordinal)))
        {
            env[name] = value;
        }

        env["SHELL"] = "/bin/bash";
        env[UnitText.GitConfigCountVariable] = V2Home.ServerGitPins.Count.ToString(CultureInfo.InvariantCulture);
        for (int n = 0; n < V2Home.ServerGitPins.Count; n++)
        {
            string index = n.ToString(CultureInfo.InvariantCulture);
            env["GIT_CONFIG_KEY_" + index] = V2Home.ServerGitPins[n].Key;
            env["GIT_CONFIG_VALUE_" + index] = V2Home.ServerGitPins[n].Value;
        }

        return env;
    }

    /// <summary>
    /// The sandbox check of a launch: <see cref="V2WorkerChecks.SandboxProblem"/>, the real one. Only when it fails
    /// because a root-owned file shows the overflow uid (tests/harness/run.sh runs the battery in a bwrap user namespace
    /// that maps no root; the ownership chain is the unit tests' to check) is the rest checked here: <c>/usr/bin/bwrap</c>
    /// runs the same test sandbox. Every other problem refuses as in production.
    /// </summary>
    public static string? SandboxProbe()
    {
        string? problem = V2WorkerChecks.SandboxProblem();
        if (problem?.Contains(OverflowOwner, StringComparison.Ordinal) is not true)
        {
            return problem;
        }

        ProcessStartInfo psi = new(FloorV2.BwrapPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        // #343: the production probe's arguments (V2WorkerChecks.RunsSandbox): pid 1 through setpriv, no --die-with-parent.
        foreach (string arg in (string[])["--new-session", "--unshare-pid", "--as-pid-1", "--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--", .. FloorV2.PidOneDeathSignal, "/bin/true"])
        {
            psi.ArgumentList.Add(arg);
        }

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("bwrap did not start");
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode is 0 ? null : "the test sandbox did not run (exit " + p.ExitCode.ToString(CultureInfo.InvariantCulture) + "): " + error;
    }
}
