// Spec Z20-Z24 (D31; Q8's ruling of 2026-12-09): the adapter a repository's backlog section asks for. For is
// the seam's front: "files" (the provider pulled forward to slice 5) is FilesBacklog — a folder of task files
// in the inbox's format under the configured root, a plain relative path inside the repository (Z24: a forge's
// write-target rules do not apply to it); "github" (the forge half of slice 6) is GithubForge, resolved here —
// the coordinates come from the operator's registry entry (D27's registered class), refuse-closed when the
// entry is missing or ambiguous and when the config's target is not the entry's (Z24: free to read, registered
// to write); gh resolves exactly as the wake resolves msg-relay (Z22). The config read itself accepts a file
// without a backlog section (Z21's refusal belongs to the verbs); For refuses when asked for one, saying what
// to add. `config check` resolves the source through For, so a file's backlog verdict is the adapter's.
// VerbAsync is the verbs' door (Z20): `LeanWorker backlog next|show|file|link` is the only door of a backlog
// source, wired for the forge the way it is wired for files — over the seam, with no path of its own; the
// task's text travels on stdin, never on a command line (Z25).

namespace LeanWorker;

internal static class Backlog
{
    internal const string FilesProvider = "files";
    internal const string GithubProvider = "github";

    /// <summary>
    /// The adapter of the repository's <c>backlog</c> section (Z20, Z22). A section of no known provider refuses
    /// naming what is supported; a <c>github</c> section resolves through the registry (Z24) or refuses closed.
    /// </summary>
    internal static IBacklog For(RepoConfig config)
    {
        BacklogSetting setting = config.Repo.Backlog ?? throw new LaunchException(
            $"{ContextLine.Escape(config.File)} has no backlog section: add one, for a files backlog "
            + "\"backlog\": {\"provider\": \"files\", \"root\": \"docs/backlog\"} (a forge needs this repository "
            + "registered and trusted: `LeanWorker repo add`, `LeanWorker repo trust`)");
        return setting.Provider switch
        {
            FilesProvider => Files(config, setting),
            GithubProvider => Forge(config, setting),
            var provider => throw new LaunchException(
                $"backlog.provider \"{ContextLine.Escape(provider)}\" is not supported (supported: files, github)"),
        };
    }

    /// <summary>
    /// The <c>files</c> adapter over the configured root: the parse already holds it to a relative, plain path (Z3);
    /// this refuses the one remaining escape — a resolution that leaves the repository (Z24).
    /// </summary>
    private static IBacklog Files(RepoConfig config, BacklogSetting setting)
    {
        string baseRoot = Path.GetFullPath(config.Root);
        string root = Path.GetFullPath(Path.Combine(baseRoot, setting.Root ?? throw new LaunchException(
            $"{ContextLine.Escape(config.File)}: backlog.root is required for the files provider")));
        string real = ResolvedPath.Of(root);
        _ = ResolvedPath.IsAtOrUnder(real, ResolvedPath.Of(baseRoot))
            ? 0
            : throw new LaunchException(
                $"{ContextLine.Escape(config.File)}: backlog.root resolves to {ContextLine.Escape(real)}, outside "
                + "the repository (Z24: a files root is a plain relative path inside it)");
        return new FilesBacklog(root);
    }

    /// <summary>
    /// The <c>github</c> adapter (Z24): the coordinates come from the registry entry for this repository's
    /// identity — refuse-closed when there is none or more than one, when the entry records no write target,
    /// and when the config's target is not the entry's (a forge's coordinates are free to read and registered
    /// to write, exit 2 before any write). The registry's absence is the forge half's not-yet-built answer for
    /// this repository (the forge serves a repository that registered; until then a repository files through
    /// "files"). The gh executable resolves as the wake resolves msg-relay (Z22).
    /// </summary>
    private static IBacklog Forge(RepoConfig config, BacklogSetting setting)
    {
        string target = setting.Repository is { Length: > 0 } repository ? repository : throw new LaunchException(
            $"{ContextLine.Escape(config.File)}: backlog.repository is required for the github provider");
        IReadOnlyList<RegistryEntry> entries = config.Registry?.All(config.Identity) ?? [];
        if (entries.Count is 0)
        {
            string unnamed = config.Identity is null ? " (git could not name this repository's common directory)" : string.Empty;
            throw new LaunchException(
                "backlog.provider github is not built yet for this repository: the forge door needs its coordinates from "
                + "the operator's registry (the forge half of slice 6, Z22/Z24" + unnamed + ") — run `LeanWorker repo add "
                + ContextLine.Escape(config.Root) + "`, then `LeanWorker repo trust " + ContextLine.Escape(config.Root)
                + "`; until then a repository files through \"files\"");
        }

        if (entries.Count > 1)
        {
            throw new LaunchException(
                $"{ContextLine.Escape(config.File)}: the registry holds {entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} "
                + $"entries for this repository's identity ({string.Join(", ", entries.Select(e => $"\"{ContextLine.Escape(e.Name)}\""))}): "
                + "the forge coordinates are ambiguous (Z24: refuse-closed)");
        }

        RegistryEntry entry = entries[0];
        if (entry.Backlog is not { Length: > 0 })
        {
            throw new LaunchException(
                $"{ContextLine.Escape(config.File)}: the registry entry \"{ContextLine.Escape(entry.Name)}\" records no write "
                + $"target; run `LeanWorker repo trust {ContextLine.Escape(config.Root)}`");
        }

        _ = string.Equals(entry.Backlog, target, StringComparison.Ordinal) ? 0 : throw new LaunchException(
            $"{ContextLine.Escape(config.File)}: the registry entry \"{ContextLine.Escape(entry.Name)}\" approves "
            + $"{ContextLine.Escape(entry.Backlog)}, not {ContextLine.Escape(target)} (Z24: a forge's coordinates are free "
            + "to read and registered to write)");
        string gh = WakeRelayPath.FindCommand(Environment.GetEnvironmentVariable("PATH"), GithubForge.Command, [config.Root])
            ?? throw new LaunchException(
                $"no gh on PATH's absolute entries outside {ContextLine.Escape(config.Root)}: the forge adapter runs the gh "
                + "the operator installed, resolved as the wake resolves msg-relay (Z22)");
        return new GithubForge(gh, target, setting.Labels, config.Root);
    }

    /// <summary>
    /// Z20: the verbs' door — <c>LeanWorker backlog next|show|file|link</c> is the only door of a backlog source,
    /// wired for the forge through <see cref="For"/> exactly as for files, with no path of its own (the seam's
    /// law: no method outside it takes an adapter). A `--task &lt;file&gt;` launch does not pass this door and is not
    /// refused. The task's text travels on stdin, never on a command line (Z25). A refusal is a
    /// <see cref="LaunchException"/> (exit 2 through <see cref="Commands.SourceDoorAsync"/>); a missing backlog
    /// section refuses with <see cref="For"/>'s word (Z21).
    /// </summary>
    internal static async Task<int> VerbAsync(string verb, string[] args, TextWriter output)
    {
        switch (verb)
        {
            case "next":
                {
                    _ = args.Length is 0 ? 0 : throw new LaunchException("backlog next takes no arguments");
                    return await NextVerbAsync(output).ConfigureAwait(false);
                }

            case "show":
                return await ShowVerbAsync(args, output).ConfigureAwait(false);
            case "file":
                return await FileVerbAsync(args, output).ConfigureAwait(false);
            case "link":
                return await LinkVerbAsync(args, output).ConfigureAwait(false);
            default:
                throw new LaunchException($"unknown backlog verb \"{ContextLine.Escape(verb)}\" (next | show | file | link)");
        }
    }

    /// <summary>
    /// The repository's config and the adapter of its backlog section, resolved the way a launch reads them
    /// (from the git root of the caller's directory). No file at all refuses with the same word For gives a
    /// file without a backlog section (Z21: there is no default source).
    /// </summary>
    private static async Task<(RepoConfig Config, IBacklog Adapter)> DoorAsync()
    {
        string root = await RepoToken.RootAsync(Directory.GetCurrentDirectory()).ConfigureAwait(false) ?? Directory.GetCurrentDirectory();
        RepoConfig config = await RepoConfig.ReadAsync(root).ConfigureAwait(false)
            ?? throw new LaunchException($"no {ContextLine.Escape(RepoConfig.PathIn(root))}: add one with a backlog section, for a files "
                + "backlog \"backlog\": {\"provider\": \"files\", \"root\": \"docs/backlog\"} (a forge needs this repository "
                + "registered and trusted: `LeanWorker repo add`, `LeanWorker repo trust`)");
        return (config, For(config));
    }

    private static async Task<int> NextVerbAsync(TextWriter output)
    {
        (_, IBacklog adapter) = await DoorAsync().ConfigureAwait(false);
        string next = adapter switch
        {
            GithubForge forge => await forge.NextAsync().ConfigureAwait(false) is { } n ? $"{n.Id} {n.Title}" : "none",
            FilesBacklog files => files.TaskIds() is { Length: > 0 } ids ? ids[0] : "none",
            _ => throw new LaunchException("backlog next: the source does not list tasks"),
        };
        await output.WriteLineAsync($"backlog next: {next}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ShowVerbAsync(string[] args, TextWriter output)
    {
        _ = args.Length is 1 ? 0 : throw new LaunchException("backlog show takes one task id");
        (_, IBacklog adapter) = await DoorAsync().ConfigureAwait(false);
        BacklogTask task = await adapter.ReadAsync(args[0]).ConfigureAwait(false);
        await output.WriteLineAsync($"backlog show: {ContextLine.Escape(task.Id)}").ConfigureAwait(false);
        await output.WriteLineAsync(task.Text).ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// <c>backlog file &lt;class&gt;</c>: the finding's title is stdin's first line, its text the rest (Z25: no
    /// task text on a command line; the triage class is the universal word, not text).
    /// </summary>
    private static async Task<int> FileVerbAsync(string[] args, TextWriter output)
    {
        _ = args.Length is 1 ? 0 : throw new LaunchException("backlog file takes one triage class; the title and the text come on stdin (Z25: no task text on a command line)");
        string cls = args[0];
        _ = cls.Length is not (0 or > 64) && cls.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':')
            ? 0
            : throw new LaunchException($"backlog file: \"{ContextLine.Escape(cls)}\" is not a triage class of [A-Za-z0-9._:-]{{1,64}}");
        string stdin = await Console.In.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        string[] lines = stdin.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string title = lines[0].Trim();
        _ = title.Length > 0 ? 0 : throw new LaunchException("backlog file: the finding's title is stdin's first line; stdin gave none");
        (_, IBacklog adapter) = await DoorAsync().ConfigureAwait(false);
        string id = await adapter.FileAsync(new BacklogFinding(cls, title, string.Join('\n', lines.Skip(1)).TrimStart('\n'))).ConfigureAwait(false);
        await output.WriteLineAsync($"backlog file: filed {ContextLine.Escape(id)}").ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// <c>backlog link &lt;task&gt; [--close-on-merge]</c>: the comment is stdin (Z25), the closing on merge is the
    /// forge's act (its own merge state, read through the same discipline — the launcher never guesses it).
    /// </summary>
    private static async Task<int> LinkVerbAsync(string[] args, TextWriter output)
    {
        _ = args.Length is not 0 ? 0 : throw new LaunchException("backlog link takes a task id");
        bool closeOnMerge = false;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--close-on-merge")
            {
                closeOnMerge = true;
            }
            else
            {
                throw new LaunchException($"unexpected argument '{args[i]}' (backlog link takes a task id and --close-on-merge)");
            }
        }

        string stdin = (await Console.In.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false)).Trim();
        BacklogLink link = new(stdin.Length > 0 ? stdin : null, closeOnMerge);
        (_, IBacklog adapter) = await DoorAsync().ConfigureAwait(false);
        if (adapter is GithubForge forge)
        {
            string done = await forge.MergeLinkAsync(args[0], link).ConfigureAwait(false);
            await output.WriteLineAsync($"backlog link: {(done.Length > 0 ? done : "nothing to do")}").ConfigureAwait(false);
            return 0;
        }

        await adapter.LinkAsync(args[0], link).ConfigureAwait(false);
        await output.WriteLineAsync($"backlog link: linked {ContextLine.Escape(args[0])}").ConfigureAwait(false);
        return 0;
    }
}
