// Spec Z20, Z22, Z23, Z24 (D31; Q8's ruling of 2026-12-09): the adapter a repository's backlog section asks for.
// For is the seam's front: "files" (the provider pulled forward to slice 5) is FilesBacklog — a folder of task
// files in the inbox's format under the configured root, a plain relative path inside the repository (Z24: a
// forge's write-target rules do not apply to it); "github" is slice 6 and refuses by name until then, never
// silently ignored; any other value refuses naming what is supported. The config read itself accepts a file
// without a backlog section (Z21's refusal belongs to the verbs); For refuses when asked for one, saying what to
// add. `config check` resolves the source through For, so a file's backlog verdict is the adapter's.

namespace LeanWorker;

internal static class Backlog
{
    internal const string FilesProvider = "files";
    internal const string GithubProvider = "github";

    /// <summary>
    /// The adapter of the repository's <c>backlog</c> section (Z20, Z22). A section of no known provider refuses
    /// naming what is supported; <c>github</c> refuses as not-yet-supported (slice 6).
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
            GithubProvider => throw new LaunchException(
                "backlog.provider github is not built yet: the forge adapter and the backlog verbs land in slice 6 "
                + "(Z22); until then a repository files through \"files\""),
            var provider => throw new LaunchException(
                $"backlog.provider \"{ContextLine.Escape(provider)}\" is not supported (supported: files; github "
                + "lands in slice 6)"),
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
}
