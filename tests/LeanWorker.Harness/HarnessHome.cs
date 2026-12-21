using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LeanWorker.Harness;

/// <summary>
/// A fresh temp directory that is the whole world of every opencode process a case starts (spec 0.3, H2): HOME and
/// the four XDG directories inside it, autoupdate off, a random server password. The environment of a started process
/// is built from an empty dictionary plus an explicit PATH; nothing of the test process's environment is inherited.
/// Every start goes through <see cref="StartInfo"/>, which runs <see cref="V1ReadOnlyBelt"/> and <see cref="Guard"/>
/// first.
/// </summary>
internal sealed class HarnessHome : IDisposable
{
    /// <summary>
    /// The variables that must point into the temp directory before any start (spec 0.3).
    /// </summary>
    public static readonly string[] IsolatedVariables = ["HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "TMPDIR"];

    /// <summary>
    /// The real home's folders a temp directory must never sit under (spec 0.2, 0.3).
    /// </summary>
    public static readonly string[] ProtectedHomeFolders = [".local", ".config", ".cache", ".opencode"];

    /// <summary>
    /// The PATH of every started process: system folders only (the binary itself is started by its full path).
    /// </summary>
    public const string ExplicitPath = "/usr/local/bin:/usr/bin:/bin";

    /// <summary>
    /// The provider id and model id of the stub model in the written config.
    /// </summary>
    public const string StubProvider = "stub";

    /// <summary>
    /// The model id of the stub model in the written config.
    /// </summary>
    public const string StubModelId = "stub-model";

    private readonly Dictionary<string, string> _environment;

    private readonly ReadOnlyDictionary<string, string> _readOnlyEnvironment;

    private HarnessHome(string root, string realHome)
    {
        Root = root;
        RealHome = realHome;
        Home = Path.Combine(root, "home");
        Work = Path.Combine(root, "work");
        Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = ExplicitPath,
            ["HOME"] = Home,
            ["XDG_DATA_HOME"] = Path.Combine(Home, ".local", "share"),
            ["XDG_STATE_HOME"] = Path.Combine(Home, ".local", "state"),
            ["XDG_CONFIG_HOME"] = Path.Combine(Home, ".config"),
            ["XDG_CACHE_HOME"] = Path.Combine(Home, ".cache"),
            ["TMPDIR"] = Path.Combine(root, "tmp"),
            ["OPENCODE_DISABLE_AUTOUPDATE"] = "true",
            ["OPENCODE_DISABLE_MODELS_FETCH"] = "true",
            ["OPENCODE_PASSWORD"] = Password,
        };
        _readOnlyEnvironment = new ReadOnlyDictionary<string, string>(_environment);
        foreach (string dir in new[] { Work, _environment["TMPDIR"], DataHome, _environment["XDG_STATE_HOME"], _environment["XDG_CONFIG_HOME"], _environment["XDG_CACHE_HOME"] })
        {
            _ = Directory.CreateDirectory(dir);
        }
    }

    /// <summary>
    /// The temp directory; everything of the case lives under it.
    /// </summary>
    public string Root { get; }

    /// <summary>
    /// The test process's own HOME (the home the guard and the sentinel protect).
    /// </summary>
    public string RealHome { get; }

    /// <summary>
    /// HOME of every started process.
    /// </summary>
    public string Home { get; }

    /// <summary>
    /// The working directory of the cases' client runs.
    /// </summary>
    public string Work { get; }

    /// <summary>
    /// The server password (HTTP Basic, user opencode).
    /// </summary>
    public string Password { get; }

    /// <summary>
    /// XDG_DATA_HOME of every started process (opencode's database lives in its opencode folder).
    /// </summary>
    public string DataHome => _environment["XDG_DATA_HOME"];

    /// <summary>
    /// The v2 global config file.
    /// </summary>
    public string ConfigFile => Path.Combine(_environment["XDG_CONFIG_HOME"], "opencode", "opencode.json");

    /// <summary>
    /// A read-only view of the environment every started process gets (a wrapper, not castable back to the
    /// dictionary).
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment => _readOnlyEnvironment;

    /// <summary>
    /// Makes a fresh temp directory and its environment. The real home is the test process's HOME. First requires the
    /// real home's v1 folders to be read-only (<see cref="V1ReadOnlyBelt"/>, issue #181); when one is writable it
    /// throws and nothing is made or started.
    /// </summary>
    public static HarnessHome Create() => CreateUnder(parent: null);

    /// <summary>
    /// Where a null parent stages work: <c>/var/tmp</c>, not the system temp. The #397 floor refuses work under
    /// <c>/tmp</c> (6 GB quota, #208), so the default must live outside it (issue #463).
    /// </summary>
    private const string DefaultParent = "/var/tmp";

    /// <summary>
    /// <see cref="Create"/> with the directory made in <paramref name="parent"/> (null: <c>/var/tmp</c>). A case whose
    /// sandboxed shell reads the worktree or the private git copy needs a parent outside <c>/tmp</c>: the sandbox binds
    /// the run's own folder over <c>/tmp</c> after those binds, so under <c>/tmp</c> neither is visible to the shell.
    /// </summary>
    public static HarnessHome CreateUnder(string? parent)
    {
        string realHome = RealHomeOf();
        V1ReadOnlyBelt.Require(realHome);
        string root = Directory.CreateDirectory(Path.Combine(parent ?? DefaultParent, "lw-harness-" + Path.GetRandomFileName())).FullName;
        HarnessHome home = new(root, realHome);
        Guard(home._environment, root, realHome);
        return home;
    }

    /// <summary>
    /// The test process's HOME, absolute; throws when it is missing.
    /// </summary>
    public static string RealHomeOf()
    {
        string? home = System.Environment.GetEnvironmentVariable("HOME");
        if (home is not { Length: > 0 } || !Path.IsPathFullyQualified(home))
        {
            throw new InvalidOperationException("harness guard: HOME of the test process is not an absolute path; nothing is started");
        }

        return Path.GetFullPath(home);
    }

    /// <summary>
    /// Spec 0.3 / H2: every isolated variable is an absolute path under <paramref name="root"/>; <paramref name="root"/>
    /// is absolute, does not contain the real home and is not under the real home's .local, .config, .cache or
    /// .opencode. Every path is compared by its real path (<see cref="RealPath"/>, issue #203: a symlink in any
    /// component resolved), so a root reached through a symlink into a protected folder is refused. Throws
    /// <see cref="InvalidOperationException"/> otherwise, and when a path cannot be resolved (a symlink loop, an
    /// unreadable component). Also refused: a protected folder whose real path is under <paramref name="root"/>, and an
    /// isolated variable whose real path is under a protected folder.
    /// The check is made at one moment (TOCTOU): a path swapped after it, or a symlink created later inside the root
    /// (e.g. <c>root/data/opencode</c> pointing to the real home's v1 folder), is caught only by the read-only bwrap
    /// mounts of tests/harness/run.sh (layer 2).
    /// </summary>
    public static void Guard(IReadOnlyDictionary<string, string> environment, string root, string realHome)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(realHome))
        {
            throw new InvalidOperationException("harness guard: the temp directory and the real home must be absolute paths; nothing is started");
        }

        string fullRoot = RealPath.Resolve(root);
        string fullRealHome = RealPath.Resolve(realHome);
        if (IsUnder(fullRealHome, fullRoot))
        {
            throw new InvalidOperationException("harness guard: the temp directory " + fullRoot + " contains the real home; nothing is started");
        }

        List<string> protectedDirs = [];
        foreach (string folder in ProtectedHomeFolders)
        {
            string protectedDir = RealPath.Resolve(Path.Combine(fullRealHome, folder));
            if (IsUnder(fullRoot, protectedDir))
            {
                throw new InvalidOperationException("harness guard: the temp directory " + fullRoot + " is under " + protectedDir + "; nothing is started");
            }

            if (IsUnder(protectedDir, fullRoot))
            {
                throw new InvalidOperationException("harness guard: the temp directory " + fullRoot + " contains " + protectedDir + "; nothing is started");
            }

            protectedDirs.Add(protectedDir);
        }

        foreach (string name in IsolatedVariables)
        {
            if (!environment.TryGetValue(name, out string? value) || !Path.IsPathFullyQualified(value))
            {
                throw new InvalidOperationException("harness guard: " + name + " is not an absolute path; nothing is started");
            }

            string resolved = RealPath.Resolve(value);
            if (!IsUnder(resolved, fullRoot))
            {
                throw new InvalidOperationException("harness guard: " + name + "=" + value + " is not under the temp directory " + fullRoot + "; nothing is started");
            }

            string? hit = protectedDirs.Find(protectedDir => IsUnder(resolved, protectedDir));
            if (hit is not null)
            {
                throw new InvalidOperationException("harness guard: " + name + "=" + value + " is under " + hit + "; nothing is started");
            }
        }
    }

    /// <summary>
    /// Writes a v2 global config for v1/stub measurement homes — NOT a V3-checked shape: only <c>update</c> is
    /// written, none of the off keys (formatter/lsp/snapshots/automations, #466). A home that must PASS V3 is the
    /// rig's <c>WriteV3Config</c> or a real <c>opencode2 install</c>, never this.
    /// </summary>
    public void WriteConfig(Uri stubBaseUrl) => WriteConfig("update", "disable", stubBaseUrl, permissionKey: null, permission: null);

    /// <summary>
    /// Writes the v2 global config of <see cref="WriteConfig(Uri)"/> with the ordered v2 <c>permissions</c> array
    /// <paramref name="permissions"/> (spec P1).
    /// </summary>
    public void WriteConfig(Uri stubBaseUrl, JsonArray permissions) => WriteConfig("update", "disable", stubBaseUrl, "permissions", permissions);

    /// <summary>
    /// Writes the v1 global config (opencode 1.x, read by <c>run --format json</c> alone): autoupdate off, the stub
    /// model as the only provider and the default model, and the v1 <c>permission</c> object
    /// <paramref name="permission"/>.
    /// </summary>
    public void WriteV1Config(Uri stubBaseUrl, JsonObject permission) => WriteConfig("autoupdate", updateValue: false, stubBaseUrl, "permission", permission);

    /// <summary>
    /// Writes <paramref name="config"/> as the v2 global config, with <c>update: "disable"</c> set (issue #186: a case
    /// that measures other provider blocks than the stub's).
    /// </summary>
    public void WriteConfig(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        JsonObject written = (JsonObject)config.DeepClone();
        written["update"] = "disable";
        _ = Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
        File.WriteAllText(ConfigFile, written.ToJsonString());
    }

    private void WriteConfig(string updateKey, JsonNode updateValue, Uri stubBaseUrl, string? permissionKey, JsonNode? permission)
    {
        ArgumentNullException.ThrowIfNull(stubBaseUrl);
        JsonObject config = new()
        {
            [updateKey] = updateValue,
            ["model"] = StubProvider + "/" + StubModelId,
            ["provider"] = new JsonObject
            {
                [StubProvider] = new JsonObject
                {
                    ["npm"] = "@ai-sdk/openai-compatible",
                    ["name"] = "Harness stub",
                    ["options"] = new JsonObject
                    {
                        ["baseURL"] = stubBaseUrl.ToString().TrimEnd('/'),
                        ["apiKey"] = "harness-stub",
                    },
                    ["models"] = new JsonObject
                    {
                        [StubModelId] = new JsonObject
                        {
                            ["name"] = StubModelId,
                            ["limit"] = new JsonObject { ["context"] = 200000, ["output"] = 8192 },
                        },
                    },
                },
            },
        };
        if (permissionKey is not null && permission is not null)
        {
            config[permissionKey] = permission.DeepClone();
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
        File.WriteAllText(ConfigFile, config.ToJsonString());
    }

    /// <summary>
    /// A start info for <paramref name="fileName"/> with exactly this home's environment. Runs
    /// <see cref="V1ReadOnlyBelt.Require(string)"/> on the real home and then <see cref="Guard"/> first: when either
    /// throws, nothing is started. <paramref name="workingDirectory"/> must be an absolute path whose real path is under
    /// <see cref="Root"/> (opencode reads and writes the project <c>.opencode</c> there); otherwise it throws
    /// <see cref="InvalidOperationException"/> and nothing is started.
    /// The checks are made here, once (TOCTOU): the child gets the original spelling, and the returned start info can
    /// still be changed. A path swapped after the check, or a symlink created later inside the root, is caught only by
    /// the read-only bwrap mounts of tests/harness/run.sh (layer 2).
    /// </summary>
    public ProcessStartInfo StartInfo(string fileName, IEnumerable<string> args, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        V1ReadOnlyBelt.Require(RealHome);
        Guard(_environment, Root, RealHome);
        string fullRoot = RealPath.Resolve(Root);
        if (!Path.IsPathFullyQualified(workingDirectory) || !IsUnder(RealPath.Resolve(workingDirectory), fullRoot))
        {
            throw new InvalidOperationException("harness guard: the working directory " + workingDirectory + " is not under the temp directory " + fullRoot + "; nothing is started");
        }

        ProcessStartInfo psi = new(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment.Clear();
        foreach ((string name, string value) in _environment)
        {
            psi.Environment[name] = value;
        }

        return psi;
    }

    /// <summary>
    /// Deletes the temp directory, best effort.
    /// </summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail the case that already finished.
        }
    }

    private static bool IsUnder(string path, string dir)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(dir);
        if (Path.EndsInDirectorySeparator(trimmed))
        {
            // The file system root ("/") keeps its separator: every absolute path is under it.
            return path.StartsWith(trimmed, StringComparison.Ordinal);
        }

        return string.Equals(path, trimmed, StringComparison.Ordinal)
            || path.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
