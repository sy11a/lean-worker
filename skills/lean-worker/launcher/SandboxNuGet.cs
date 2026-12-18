// Defect 1 (#19-class), the NuGet half: the sandbox's NuGet config. A dotnet restore inside a tool shell reads the
// worktree's nuget.config and the user config at <HOME>/.nuget/NuGet/NuGet.Config; the sandbox HOME starts empty, so
// only nuget.org is known there and a private feed (Sy11a.Analyzers) fails with NU1301 401 — which is why every gate
// command today carries the load-bearing `-p:RestorePackagesPath=<host packages>` workaround. At sandbox setup
// (<see cref="FloorV2.CreateSandboxFolders"/>, before the worker session exists) the launcher copies the host's
// working user NuGet config into the per-run sandbox home, byte for byte, mode 0600 — the same discipline as the
// host's own file, which the read-only root bind already shows a same-uid tool shell (the copy adds no exposure; it
// only puts the config where dotnet's HOME points). The v2 home itself is never touched (G2 keeps credentials out of
// it); the copy lives in the per-run sandbox folder (0700) and is the user's alone (0600). Nothing here refuses: a
// missing, unreadable or over-limit source leaves the sandbox as it was (restores keep today's workaround) and a
// failed write never fails a launch — provisioning is an improvement, not a precondition.

namespace LeanWorker;

internal static class SandboxNuGet
{
    /// <summary>
    /// The most bytes copied (the host's config is a few hundred bytes; a bigger file is not a NuGet config the
    /// launch should carry into a sandbox).
    /// </summary>
    public const int CopyLimit = 1024 * 1024;

    /// <summary>
    /// The sandbox-relative folder of the user NuGet config dotnet reads: <c>&lt;HOME&gt;/.nuget/NuGet</c>.
    /// </summary>
    public static readonly string[] ConfigFolderParts = [".nuget", "NuGet"];

    /// <summary>
    /// The user NuGet config's file name, as dotnet names it on Linux.
    /// </summary>
    public const string ConfigName = "NuGet.Config";

    /// <summary>
    /// <see cref="Provision(SandboxPaths, Func{string?}, Func{string, string?})"/> for this process's environment.
    /// </summary>
    public static void Provision(SandboxPaths paths)
    {
        Provision(paths,
            passwdHome: () => OperatingSystem.IsLinux() ? NativeMethods.PasswdHome() : null,
            env: name => Environment.GetEnvironmentVariable(name));
    }

    /// <summary>
    /// Copies the host's working user NuGet config into the sandbox home (mode 0600, over an existing copy), so a
    /// dotnet run whose HOME is the sandbox home resolves the private feeds with their credentials. The source is
    /// the operator's config under the passwd entry's home, else under <c>$HOME</c> when they differ; without a
    /// usable source nothing is written. Best effort: a failure anywhere in here is swallowed (the launch keeps
    /// today's behaviour), and the whole call is skipped off Linux (the modes are Unix ones).
    /// </summary>
    public static void Provision(SandboxPaths paths, Func<string?> passwdHome, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(passwdHome);
        ArgumentNullException.ThrowIfNull(env);
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            Copy(Source(passwdHome, env), Destination(paths));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LaunchException)
        {
            // Left as it was: a sandbox without the config restores as before (NU1301 on a private feed), which the
            // gate commands' -p:RestorePackagesPath workaround covers.
        }
    }

    /// <summary>
    /// The path of the copy: <c>&lt;sandbox home&gt;/.nuget/NuGet/NuGet.Config</c> — where dotnet reads the user
    /// config when its HOME is the sandbox home.
    /// </summary>
    public static string Destination(SandboxPaths paths) => Path.Combine([paths.Home, .. ConfigFolderParts, ConfigName]);

    /// <summary>
    /// The host's working user NuGet config: the passwd entry's home's, else <c>$HOME</c>'s (when that is another
    /// home whose config exists); null when neither holds one. A symlink at a source path is not followed (it would
    /// copy whatever a link points at); the file must be regular.
    /// </summary>
    internal static string? Source(Func<string?> passwdHome, Func<string, string?> env)
    {
        List<string> homes = [];
        if (passwdHome() is { Length: > 0 } passwd && Path.IsPathFullyQualified(passwd))
        {
            homes.Add(Path.TrimEndingDirectorySeparator(passwd));
        }

        if (env("HOME") is { Length: > 0 } home && Path.IsPathFullyQualified(home)
            && !homes.Contains(Path.TrimEndingDirectorySeparator(home), StringComparer.Ordinal))
        {
            homes.Add(Path.TrimEndingDirectorySeparator(home));
        }

        return homes.Select(home => Path.Combine([home, .. ConfigFolderParts, ConfigName]))
            .FirstOrDefault(path => PluginPins.Entry(path) is { Type: EntryType.Regular });
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destination"/> atomically, mode 0600 (the folder 0700),
    /// never through a link at the destination; over an existing copy. A source of more than
    /// <see cref="CopyLimit"/> bytes is not copied. Linux only (the modes are Unix ones).
    /// </summary>
    private static void Copy(string? source, string destination)
    {
        if (source is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        long length = new FileInfo(source).Length;
        if (length is 0 or > CopyLimit)
        {
            return;
        }

        byte[] bytes = File.ReadAllBytes(source);
        string folder = Path.GetDirectoryName(destination)!;
        _ = Directory.CreateDirectory(folder, V2HomeFiles.Mode700);
        V2HomeFiles.WriteAtomic(destination, bytes, V2HomeFiles.Mode600);
    }
}
