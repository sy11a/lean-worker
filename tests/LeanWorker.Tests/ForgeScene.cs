using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The scene of the forge door rows (epic #326, slice 6, Z20/Z22/Z24/Z25): a <see cref="RepoRig"/> repository, a PATH whose
/// only gh (or none) is a logging script outside the repository — it records every argv (one word per line) and the stdin of
/// the filing and commenting calls, and answers from files a row scripts — and the verbs' door run with the console
/// redirected. Process-global (the environment, the current directory, the console): "launcher-process-state" collection only.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class ForgeScene : IDisposable
{
    public const string Target = "octo/widgets";

    private const string CallEnd = "--END--\n";

    private const string StdinEnd = "\n--STDIN-END--\n";

    private static readonly Dictionary<string, string> _mirrors = new(StringComparer.Ordinal);

    private static readonly Lazy<string> _mirrorRoot = new(() =>
    {
        string root = Directory.CreateTempSubdirectory("lw-path-mirror").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RunAsyncGolden.DeleteTempDir(root);
        return root;
    });

    private readonly string _cwd = Directory.GetCurrentDirectory();

    private readonly EnvScope _path;

    private ForgeScene(RepoRig rig, RepoRig? owned, string fake, string bin, EnvScope path)
    {
        Rig = rig;
        Owned = owned;
        Fake = fake;
        Bin = bin;
        _path = path;
    }

    public RepoRig Rig { get; }

    private RepoRig? Owned { get; }

    /// <summary>
    /// The folder the script logs and answers in.
    /// </summary>
    public string Fake { get; }

    /// <summary>
    /// The PATH folder holding the script (outside the repository).
    /// </summary>
    public string Bin { get; }

    public string Log => Path.Combine(Fake, "log");

    public string GhPath => Path.Combine(Bin, "gh");

    /// <summary>
    /// The <c>backlog</c> section of a github source.
    /// </summary>
    public static string Section(string target = Target, string labels = """{"needs-decision": "needs-human"}""") =>
        $"\"backlog\": {{\"provider\": \"github\", \"repository\": \"{target}\", \"labels\": {labels}}}";

    public static async Task<ForgeScene> CreateAsync(bool withGh = true) => Over(await RepoRig.CreateAsync(), withGh, owns: true);

    /// <summary>
    /// The scene over a rig somebody else made (the caller disposes the rig unless <paramref name="owns"/>).
    /// </summary>
    public static ForgeScene Over(RepoRig rig, bool withGh = true, bool owns = false) => Build(rig, withGh, extraPathEntry: null, owns);

    /// <summary>
    /// The scene whose only gh is the script inside <paramref name="rig"/>'s repository (Z22: refused, as msg-relay's would be).
    /// </summary>
    public static ForgeScene WithGhInTheRepository(RepoRig rig, bool owns = false) => Build(rig, withGh: false, extraPathEntry: Path.Combine(rig.Repo, "tools-bin"), owns);

    private static ForgeScene Build(RepoRig rig, bool withGh, string? extraPathEntry, bool owns)
    {
        string fake = rig.Dirs.Create("lw-fake-gh");
        string bin = rig.Dirs.Create("lw-fake-bin");
        // The machine's own PATH without any gh it may hold: the rows are the same on a machine that has the real one.
        string original = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string kept = string.Join(Path.PathSeparator, original.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(entry => WithoutGh(entry)));
        string script = Script(fake);
        List<string> entries = [];
        if (extraPathEntry is not null)
        {
            _ = Directory.CreateDirectory(extraPathEntry);
            Install(Path.Combine(extraPathEntry, "gh"), script);
            entries.Add(extraPathEntry);
        }

        if (withGh)
        {
            Install(Path.Combine(bin, "gh"), script);
            entries.Add(bin);
        }

        entries.Add(kept);
        return new ForgeScene(rig, owns ? rig : null, fake, bin, new EnvScope(("PATH", string.Join(Path.PathSeparator, entries))));
    }

    /// <summary>
    /// The PATH entry <paramref name="entry"/> as it is, or — when it holds a gh (the machine's own, say /usr/bin) — a mirror
    /// of it: a folder of links to everything the entry holds except gh, so git, sh and the rest still resolve.
    /// </summary>
    private static string WithoutGh(string entry)
    {
        if (!Path.IsPathFullyQualified(entry) || !File.Exists(Path.Combine(entry, "gh")))
        {
            return entry;
        }

        lock (_mirrors)
        {
            if (_mirrors.TryGetValue(entry, out string? known))
            {
                return known;
            }

            string mirror = Directory.CreateDirectory(Path.Combine(_mirrorRoot.Value, _mirrors.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
            foreach (string file in Directory.EnumerateFiles(entry).Where(f => Path.GetFileName(f) is not "gh"))
            {
                _ = File.CreateSymbolicLink(Path.Combine(mirror, Path.GetFileName(file)), file);
            }

            _mirrors[entry] = mirror;
            return mirror;
        }
    }

    private static string Script(string fake)
    {
        return "#!/bin/sh\n"
        + $"d='{fake}'\n"
        + "k=\"$1-$2\"\n"
        + "{ printf '%s\\n' \"$@\"; echo '--END--'; } >> \"$d/log\"\n"
        + "case \"$k\" in issue-create|issue-comment) cat >> \"$d/$k.in\"; printf '\\n--STDIN-END--\\n' >> \"$d/$k.in\";; esac\n"
        + "[ -f \"$d/$k.err\" ] && cat \"$d/$k.err\" >&2\n"
        + "[ -f \"$d/$k.out\" ] && cat \"$d/$k.out\"\n"
        + "[ -f \"$d/$k.exit\" ] && exit \"$(cat \"$d/$k.exit\")\"\n"
        + "exit 0\n";
    }

    private static void Install(string path, string script)
    {
        File.WriteAllText(path, script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Scripts the answer of <c>gh &lt;key&gt;</c> (<c>issue view</c>, <c>pr view</c>, ...).
    /// </summary>
    public void Answer(string key, string stdout = "", int exit = 0, string stderr = "")
    {
        string name = key.Replace(' ', '-');
        File.WriteAllText(Path.Combine(Fake, name + ".out"), stdout);
        File.WriteAllText(Path.Combine(Fake, name + ".err"), stderr);
        File.WriteAllText(Path.Combine(Fake, name + ".exit"), exit.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Every call gh got, each as its argv words (without the executable).
    /// </summary>
    public string[][] Calls
    {
        get
        {
            return File.Exists(Log)
                ? [.. File.ReadAllText(Log).Split(CallEnd, StringSplitOptions.RemoveEmptyEntries).Select(c => c.Split('\n', StringSplitOptions.RemoveEmptyEntries))]
                : [];
        }
    }

    public string[] Keys => [.. Calls.Select(c => c[0] + " " + c[1])];

    /// <summary>
    /// The stdins the filing (<c>issue create</c>) or commenting (<c>issue comment</c>) calls got, in order.
    /// </summary>
    public string[] Stdins(string key)
    {
        string file = Path.Combine(Fake, key.Replace(' ', '-') + ".in");
        return File.Exists(file) ? [.. File.ReadAllText(file).Split(StdinEnd, StringSplitOptions.RemoveEmptyEntries)] : [];
    }

    /// <summary>
    /// Writes repositories.json with these entries (name, write target or null) all of this repository's identity.
    /// </summary>
    public async Task RegisterAsync(params (string Name, string? Backlog)[] entries)
    {
        string identity = await Rig.IdentityAsync();
        JsonObject all = [];
        foreach ((string name, string? backlog) in entries)
        {
            JsonObject entry = new() { ["gitCommonDir"] = identity };
            if (backlog is not null)
            {
                entry["backlog"] = backlog;
            }

            all[name] = entry;
        }

        await File.WriteAllTextAsync(Rig.RegistryFile, new JsonObject { ["schema"] = 1, ["repositories"] = all }.ToJsonString(), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// <c>LeanWorker backlog &lt;verb&gt; &lt;args&gt;</c> from the repository with <paramref name="stdin"/> on the console —
    /// the same door Program dispatches to (exit code, what it wrote, what it said on the error stream).
    /// </summary>
    public async Task<(int Code, string Out, string Err)> DoorAsync(string verb, string[] args, string stdin = "")
    {
        Directory.SetCurrentDirectory(Rig.Repo);
        TextReader oldIn = Console.In;
        TextWriter oldOut = Console.Out;
        TextWriter oldErr = Console.Error;
        await using StringWriter output = new();
        await using StringWriter error = new();
        try
        {
            Console.SetIn(new StringReader(stdin));
            Console.SetOut(output);
            Console.SetError(error);
            int code = await Commands.SourceDoorAsync(verb, args);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetIn(oldIn);
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwd);
        _path.Dispose();
        Owned?.Dispose();
    }
}
