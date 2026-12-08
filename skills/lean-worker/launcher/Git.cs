using System.Diagnostics;

namespace LeanWorker;

internal static class Git
{
    /// <summary>
    /// How a git call ended: its exit code, its standard output and its standard error. Null when git could
    /// not be run at all (not installed) or did not finish in time.
    /// </summary>
    internal sealed record Result(int ExitCode, string Stdout, string Stderr);

    /// <summary>
    /// A git call bound to one repository: the git dir it reads, the work tree it compares it
    /// with and the common git dir it takes the shared files from. All are named, so a worker
    /// that rewrote a ".git" file (the "gitdir:" pointer of a linked worktree), a "commondir"
    /// file or a config cannot move the call to a repository of its own.
    /// </summary>
    internal sealed record Pin(string GitDir, string WorkTree, string Common);

    /// <summary>
    /// The options every git call of the launcher carries, before the subcommand (where git reads
    /// them): the fsmonitor hook and the hooks path are switched off. A worker that changed the
    /// repository's own config (core.fsmonitor, core.hooksPath) or wrote a hook of its own would
    /// otherwise have the launcher's own git calls — and the operator's next session — run it.
    /// These options stop the fsmonitor and the hooks only: a clean filter the worker planted
    /// (filter.&lt;x&gt;.clean) still runs under `git status`, which is why a run whose git
    /// metadata changed skips the git-status pass altogether (LaunchRun.SnapshotChangedAsync).
    /// Submodule recursion is off as well (N2): a nested repository the worker wrote (a <c>sub/.git</c> of its own,
    /// or an existing submodule repointed) carries a config of its own, whose filters no option here overrides, so
    /// no call of the launcher may run git inside one (see <see cref="NoRecursion"/>).
    /// </summary>
    private static readonly string[] _safe = ["-c", "core.fsmonitor=", "-c", "core.hooksPath=/dev/null", "-c", "submodule.recurse=false"];

    /// <summary>
    /// The subcommands that look into submodules' work trees unless told not to; each launcher call of one gets
    /// <c>--ignore-submodules=all</c> right after the subcommand (<see cref="NoRecursion"/>).
    /// </summary>
    private static readonly string[] _recursing = ["status", "diff"];

    /// <summary>
    /// The option every <c>status</c> and <c>diff</c> of the launcher carries (N2).
    /// </summary>
    internal const string IgnoreSubmodules = "--ignore-submodules=all";

    /// <summary>
    /// <paramref name="args"/> with <see cref="IgnoreSubmodules"/> after a <c>status</c> or <c>diff</c> subcommand
    /// (the first argument that is not a global option; <c>-c</c> and <c>-C</c> take a value). A call that names an
    /// <c>--ignore-submodules=</c> of its own keeps it (a diff of two commits that must see gitlink changes reads no
    /// work tree, so it cannot recurse).
    /// </summary>
    internal static string[] NoRecursion(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int at = 0;
        while (at < args.Length && args[at].StartsWith('-'))
        {
            at += args[at] is "-c" or "-C" ? 2 : 1;
        }

        if (at >= args.Length || !_recursing.Contains(args[at], StringComparer.Ordinal)
            || args.Any(a => a.StartsWith("--ignore-submodules", StringComparison.Ordinal)))
        {
            return args;
        }

        return [.. args[..(at + 1)], IgnoreSubmodules, .. args[(at + 1)..]];
    }

    /// <summary>
    /// The global config of the operator, read as an empty file: a pinned call must not pick up a
    /// filter, a hooks path or an fsmonitor hook from outside the repository it is pinned to. The
    /// system config is switched off the same way (GIT_CONFIG_NOSYSTEM).
    /// </summary>
    private static readonly string _globalConfig = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    internal static async Task<string?> RunAsync(string dir, params string[] args) =>
        Out(await RunResultAsync(dir, args).ConfigureAwait(false));

    /// <summary>
    /// The name of the repository <paramref name="dir"/> is in (spec I2): the directory name of the
    /// main worktree, the same from a linked worktree (both share the common git dir
    /// <c>&lt;main&gt;/.git</c>); for a bare repository its directory name without a <c>.git</c>
    /// suffix. Null outside a repository, or when git cannot be run.
    /// </summary>
    internal static async Task<string?> RepositoryNameAsync(string dir)
    {
        string? common = (await RunAsync(dir, "rev-parse", "--git-common-dir").ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(common))
        {
            return null;
        }

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(dir, common)));
        string name = Path.GetFileName(full);
        if (name is ".git")
        {
            name = Path.GetFileName(Path.GetDirectoryName(full) ?? string.Empty);
        }
        else if (name.EndsWith(".git", StringComparison.Ordinal))
        {
            name = name[..^".git".Length];
        }

        return name.Length > 0 ? name : null;
    }

    /// <summary>
    /// The standard output of a call that succeeded: null when the call did not run at all or when
    /// it failed.
    /// </summary>
    private static string? Out(Result? result)
    {
        if (result is null)
        {
            return null;
        }

        return result.ExitCode is 0 ? result.Stdout : null;
    }

    /// <summary>
    /// Runs git and reports how it ended, for the calls whose exit code carries the answer
    /// (<c>merge-base --is-ancestor</c>, <c>diff --quiet</c>). Every call times out after 60 seconds.
    /// </summary>
    internal static async Task<Result?> RunResultAsync(string dir, params string[] args)
    {
        using Process? p = Start(Unpinned(dir, args));
        return p is null ? null : await FinishAsync(p).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="RunResultAsync"/> with git's messages untranslated (<c>LC_ALL=C</c>, <c>LANGUAGE</c> cleared), for a
    /// caller that reads the standard error (<see cref="GitPlaces"/>: "not a git repository"). Nothing else changes: the
    /// same safe options, the same config.
    /// </summary>
    internal static async Task<Result?> RunUntranslatedResultAsync(string dir, params string[] args)
    {
        ProcessStartInfo psi = Unpinned(dir, args);
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["LANGUAGE"] = string.Empty;
        using Process? p = Start(psi);
        return p is null ? null : await FinishAsync(p).ConfigureAwait(false);
    }

    /// <summary>
    /// The start info of a call in <paramref name="dir"/>, with the safe options before the arguments.
    /// </summary>
    private static ProcessStartInfo Unpinned(string dir, string[] args)
    {
        ProcessStartInfo psi = new("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (string safe in _safe)
        {
            psi.ArgumentList.Add(safe);
        }
        foreach (string a in NoRecursion(args))
        {
            psi.ArgumentList.Add(a);
        }

        return psi;
    }

    /// <summary>
    /// A git call pinned to the git dir, the work tree and the common git dir that were resolved
    /// before the worker ran, for the calls the launcher makes after the worker exited.
    ///
    /// Why the pin: the worker is untrusted, and every file it could write may point git somewhere
    /// else. A worker that rewrites the ".git" of the working tree (the "gitdir:" file of a linked
    /// worktree) moves the working tree to a git dir of its own — one whose config carries a clean
    /// filter, which then runs under the launcher's own `git status`, with the worker's code, after
    /// the worker is gone. Naming the git dir and the work tree (--git-dir, --work-tree) keeps the
    /// call on the repository the launcher started in, whatever the worker wrote since; the global
    /// and the system config are switched off as well, so no config outside that repository can add
    /// a filter either. The common git dir is pinned in the environment (GIT_COMMON_DIR) for the
    /// same reason: git reads "$GIT_DIR/commondir" in every git dir, a main ".git" included, so a
    /// worker that wrote one there pointed the call at a copy of the git dir of its own — and the
    /// common dir in the environment wins over that file for the files git takes from it (the
    /// config, the hooks, the attributes).
    ///
    /// The refs are not covered by the environment: git's ref store ignores GIT_COMMON_DIR and
    /// still follows a planted "commondir" for them. The refs are covered by the metadata hash
    /// instead (both commondir files are watched, so a planted one is a finding) and by the tamper
    /// gate: a run whose git metadata changed is out of scope and no decision over the repository
    /// is made for it (issue #114). The calls made before the worker ran stay as they are: there
    /// the repository is still the one the operator handed over.
    /// </summary>
    internal static async Task<string?> RunPinnedAsync(Pin pin, params string[] args) =>
        Out(await RunPinnedResultAsync(pin, args).ConfigureAwait(false));

    /// <summary>
    /// The same pinned call, reporting how it ended: its exit code, its standard output and its
    /// standard error.
    /// </summary>
    internal static async Task<Result?> RunPinnedResultAsync(Pin pin, params string[] args)
    {
        using Process? p = Start(Pinned(pin, args));
        return p is null ? null : await FinishAsync(p).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="RunPinnedResultAsync(Pin, string[])"/> with extra environment variables set for the call (they override the
    /// inherited ones; used by the git-copy import to read the private copy's objects beside the real ones,
    /// <c>GIT_OBJECT_DIRECTORY</c>/<c>GIT_ALTERNATE_OBJECT_DIRECTORIES</c>). The same pin, the same safe options, the
    /// same config.
    /// </summary>
    internal static async Task<Result?> RunPinnedResultAsync(Pin pin, IReadOnlyDictionary<string, string> environment, params string[] args)
    {
        ProcessStartInfo psi = Pinned(pin, args);
        foreach ((string name, string value) in environment)
        {
            psi.Environment[name] = value;
        }

        using Process? p = Start(psi);
        return p is null ? null : await FinishAsync(p).ConfigureAwait(false);
    }

    /// <summary>
    /// The start info of a call pinned to <paramref name="pin"/>: the git dir and the work tree named,
    /// the safe options before the arguments, the global and the system config off and the common git
    /// dir in the environment.
    /// </summary>
    private static ProcessStartInfo Pinned(Pin pin, string[] args)
    {
        ProcessStartInfo psi = new("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("--git-dir=" + pin.GitDir);
        psi.ArgumentList.Add("--work-tree=" + pin.WorkTree);
        foreach (string safe in _safe)
        {
            psi.ArgumentList.Add(safe);
        }
        foreach (string a in NoRecursion(args))
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["GIT_CONFIG_GLOBAL"] = _globalConfig;
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        // The common git dir of the pin: it is the directory git takes the shared files (the
        // config, the hooks, the attributes) from, and git reads "$GIT_DIR/commondir" in every git
        // dir — a main ".git" included. A worker that wrote one there moved the call to a copy of
        // the git dir of its own, whose config carries the clean filter the call then runs. The
        // common dir named in the environment wins over that file for those files (issue #114).
        // The refs are not covered by it: git's ref store ignores GIT_COMMON_DIR and still follows
        // a planted "commondir" for them. The refs are covered by the metadata hash instead (both
        // commondir files are watched, so a planted one is a finding) and by the tamper gate: a
        // run whose git metadata changed is out of scope and no decision over the repository is
        // made for it. A pin always names a common dir (there is no pin without one), so the
        // variable is never left out: a call without it would read the common dir git resolves
        // for itself, which is the one the worker may have redirected.
        psi.Environment["GIT_COMMON_DIR"] = pin.Common;
        return psi;
    }

    /// <summary>
    /// Starts git. Null when git could not be run at all (not installed).
    /// </summary>
    private static Process? Start(ProcessStartInfo psi)
    {
        try
        {
            return Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception) { return null; } // git is not installed
    }

    /// <summary>
    /// How a started git call ended: its exit code, its standard output and its standard error. Null
    /// when it did not finish in time (it is then killed with its process tree).
    /// </summary>
    private static async Task<Result?> FinishAsync(Process p)
    {
        Task<string> output = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = p.StandardError.ReadToEndAsync(CancellationToken.None);
        if (!p.WaitForExit(60_000))
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone, or it could not be killed: either way the call did not finish in time.
            }

            return null;
        }

        return new Result(p.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }
}
