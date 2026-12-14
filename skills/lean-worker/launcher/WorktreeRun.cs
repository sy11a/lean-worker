// The worktree a run owns (--worktree): the launcher creates it before the worker starts, the worker
// works in it, and the launcher removes it again when the run left nothing behind. The run's own
// bookkeeping stays in the repository the launcher was called in: the run directory, the ledger and
// the profiles are read from there, so the ledger holds one row per run and not one per worktree.
//
// The launcher never destroys work. It removes the worktree only when the branch and the worktree
// still point at the commit the branch was created from, when the working tree holds no change of
// the worker and when the only files in it are the ones the launcher itself copied in — and it
// deletes those itself, file by file. Every doubt (a commit, a change, a git error) keeps the
// worktree and says why.

using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The worktree one run owns: the branch it checks out, the path it lives at and the ref it was
/// branched from. The launcher creates it before the worker starts, the worker and the gate run in
/// it, and after the worker the launcher decides whether it stays (it holds changes or commits) or
/// goes (it holds nothing).
/// </summary>
internal sealed class WorktreeRun
{
    /// <summary>
    /// The path of the worktree.
    /// </summary>
    public string WorktreePath { get; }

    /// <summary>
    /// The branch the worktree checks out.
    /// </summary>
    public string Branch { get; }

    /// <summary>
    /// The ref the branch was created from.
    /// </summary>
    public string Base { get; }

    /// <summary>
    /// The commit the base ref resolved to: the branch starts there, and the worktree is only
    /// removed while the branch and its HEAD still point at it.
    /// </summary>
    public string BaseSha { get; }

    /// <summary>
    /// What became of the worktree: removed or kept. Empty until the decision is made.
    /// </summary>
    public string Action { get; private set; } = string.Empty;

    /// <summary>
    /// Why the worktree was removed or kept: empty, changes, commits, or the git error that stopped
    /// the decision.
    /// </summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>
    /// What the decision left behind, when it left anything (a branch that could not be deleted).
    /// </summary>
    public string? Note { get; private set; }

    /// <summary>
    /// The repository the worktree belongs to: the git calls that remove it and its branch run there.
    /// </summary>
    private readonly string _repo;

    /// <summary>
    /// The git calls of the decision, pinned to the repository they read: the worktree's own git
    /// dir (with the worktree as its work tree) and the repository's own git dir (with the
    /// repository as its work tree). Both are resolved before the worker runs, so a worker that
    /// rewrote a ".git" file, a "commondir" file or a config cannot move the decision to a
    /// repository of its own — one whose config would run its clean filter under the decision
    /// (issue #114).
    /// </summary>
    private readonly Git.Pin? _worktreePin;

    /// <summary>
    /// The pin of the calls that run in the repository the launcher was called in.
    /// </summary>
    private readonly Git.Pin? _repoPin;

    /// <summary>
    /// The files the launcher copied into the worktree: it deletes exactly these files again when
    /// it removes the worktree, and nothing else.
    /// </summary>
    private readonly List<SetupFile> _copied;

    /// <summary>
    /// Why the worktree cannot be judged empty at all (a base that cannot be resolved any more).
    /// Empty when it can.
    /// </summary>
    private readonly string _unverifiable;

    /// <summary>
    /// One file of the setup the launcher put into a worktree: where it sits there (relative to the
    /// root of the worktree) and the file it was copied from. Internal so the staged set
    /// (<see cref="SetupFiles"/>) can be shared with an existing worktree's runs root (issue #362);
    /// never constructed outside the class.
    /// </summary>
    internal sealed record SetupFile(string Relative, string Source);

    private WorktreeRun(string repo, string path, string branch, string baseRef, string baseSha, List<SetupFile> copied,
        string unverifiable, Git.Pin? worktreePin, Git.Pin? repoPin)
    {
        _repo = repo;
        WorktreePath = path;
        Branch = branch;
        Base = baseRef;
        BaseSha = baseSha;
        _copied = copied;
        _unverifiable = unverifiable;
        _worktreePin = worktreePin;
        _repoPin = repoPin;
    }

    /// <summary>
    /// What a later round tells about the worktree it continued, when that is worth a note: a
    /// worktree of the old layout continued in place. Null otherwise.
    /// </summary>
    public string? ContinueNote { get; private set; }

    /// <summary>
    /// The folder, in the parent folder of the repository, that holds the worktrees of the runs:
    /// one folder per repository below it, named after the repository, and one worktree per run
    /// below that. The worktrees do not sit next to the projects.
    /// </summary>
    internal const string WorktreesFolder = ".worktrees";

    /// <summary>
    /// The path the worktree of a run gets: <c>&lt;parent&gt;/.worktrees/&lt;repo&gt;/&lt;name&gt;</c> in the
    /// parent folder of the repository, where <c>&lt;repo&gt;</c> is the repository's own folder name
    /// and <c>&lt;name&gt;</c> the run's safe name. A name that is no folder name of its own (empty,
    /// "." or "..") would put the worktree somewhere else than below the repository's folder, and is
    /// refused.
    /// </summary>
    public static string PathFor(string repoRoot, string name)
    {
        (string parent, string repo) = RepoPlace(repoRoot);
        string safe = Launcher.SafeName(name);
        if (safe.Length is 0 || safe is "." or "..")
        {
            throw new LaunchException($"--name '{name}' cannot name a worktree folder");
        }

        return Path.Combine(parent, WorktreesFolder, repo, safe);
    }

    /// <summary>
    /// The path the worktree of a run got from a launcher before the <c>.worktrees</c> layout: the
    /// repository's own folder name and the run's name joined by a dash, next to the repository. A
    /// later round still continues a worktree an earlier launcher created there.
    /// </summary>
    private static string OldLayoutPathFor(string repoRoot, string name)
    {
        (string parent, string repo) = RepoPlace(repoRoot);
        return Path.Combine(parent, repo + "-" + Launcher.SafeName(name));
    }

    /// <summary>
    /// The parent folder of the repository and the repository's own folder name. Internal so the
    /// lane view (<see cref="StatusLanes"/>) derives the same layout folder for a repository
    /// without a copy of the derivation.
    /// </summary>
    internal static (string Parent, string Repo) RepoPlace(string repoRoot)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        string repo = Path.GetFileName(full);
        string? parent = Path.GetDirectoryName(full);
        if (repo.Length is 0 || parent is null)
        {
            throw new LaunchException($"the repository {repoRoot} has no folder name to put its worktrees under");
        }

        return (parent, repo);
    }

    /// <summary>
    /// The folders a worktree path of the <c>.worktrees</c> layout sits in, the outermost first:
    /// <c>.worktrees</c> and <c>.worktrees/&lt;repository&gt;</c>.
    /// </summary>
    private static string[] LayoutFolders(string repoRoot)
    {
        (string parent, string repo) = RepoPlace(repoRoot);
        string worktrees = Path.Combine(parent, WorktreesFolder);
        return [worktrees, Path.Combine(worktrees, repo)];
    }

    /// <summary>
    /// Creates the folders the new worktree sits in when they are missing. A folder that is a
    /// symlink (or a reparse point, or cannot be examined) or that is a file refuses the run before
    /// anything is created: git would put the worktree through it, outside the expected place.
    /// </summary>
    private static void MakeLayoutFolders(string repoRoot)
    {
        foreach (string folder in LayoutFolders(repoRoot))
        {
            if (IsLinked(folder))
            {
                throw new LaunchException($"the worktree folder {folder} is a symlink; no worktree is created through it");
            }

            if (File.Exists(folder))
            {
                throw new LaunchException($"the worktree folder {folder} is a file");
            }

            _ = Directory.CreateDirectory(folder);
        }
    }

    /// <summary>
    /// Removes the folders of the <c>.worktrees</c> layout the worktree sat in when they are empty:
    /// <c>.worktrees/&lt;repository&gt;</c> first, then <c>.worktrees</c>. A folder that holds anything
    /// stays, and so does every folder above it; a symlink is never followed nor removed. A worktree
    /// that did not sit in the layout (one of the old layout) leaves every folder alone. Nothing here
    /// is a reason: a folder that cannot be removed simply stays. The layout is derived from the
    /// repository, never from the worktree's path alone: the run and the sweep
    /// (<see cref="WorktreeSweep"/>) share this, so a worktree elsewhere that merely sits in some
    /// <c>.worktrees/&lt;x&gt;</c> folder removes nothing. When either layout folder is a symlink
    /// (or cannot be examined) both stay: nothing is removed through one.
    /// </summary>
    internal static void RemoveEmptyLayoutFolders(string repoRoot, string worktreePath)
    {
        string[] folders;
        try
        {
            folders = LayoutFolders(repoRoot);
        }
        catch (LaunchException)
        {
            // A repository with no folder name (the file system root) has no layout folders.
            return;
        }

        string? holder = Path.GetDirectoryName(Path.GetFullPath(worktreePath));
        if (holder?.Equals(folders[1], StringComparison.Ordinal) is not true || Array.Exists(folders, folder => IsLinked(folder)))
        {
            return;
        }

        for (int i = folders.Length - 1; i >= 0; i--)
        {
            if (!RemoveIfEmpty(folders[i]))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Removes one folder when it is a plain, empty folder. The removal is not recursive, so a
    /// folder that filled up since the check is refused by the file system and stays.
    /// </summary>
    private static bool RemoveIfEmpty(string folder)
    {
        try
        {
            if (IsLinked(folder) || !Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any())
            {
                return false;
            }

            Directory.Delete(folder, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether nothing at all is at the path: no folder, no file and no symlink (a dangling one
    /// included). A path that cannot be examined is not absent.
    /// </summary>
    private static bool Absent(string path)
    {
        try
        {
            return !Directory.Exists(path) && !File.Exists(path) && new FileInfo(path).LinkTarget is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The worktree of the old layout a later round continues in place, or null: only when it is a
    /// plain folder (no symlink on the way to it, its canonical path the expected one) and the
    /// repository's own worktree list names it with the run's branch checked out. It is never moved.
    /// </summary>
    private static async Task<string?> OldLayoutWorktreeAsync(string repoRoot, string branch, string name)
    {
        string old = Path.GetFullPath(OldLayoutPathFor(repoRoot, name));
        if (!Directory.Exists(old)
            || IsLinked(old)
            || GateTrust.Canonical(old) is not { Resolved: true } canonical
            || !canonical.Path.Equals(old, StringComparison.Ordinal))
        {
            return null;
        }

        Git.Result? list = await Git.RunResultAsync(repoRoot, "worktree", "list", "--porcelain", "-z").ConfigureAwait(false);
        return list is { ExitCode: 0 } && ListsWorktree(list.Stdout, old, "refs/heads/" + branch) ? old : null;
    }

    /// <summary>
    /// Whether <c>git worktree list --porcelain -z</c> names the worktree at <paramref name="path"/>
    /// (compared canonically) with <paramref name="branchRef"/> checked out.
    /// </summary>
    private static bool ListsWorktree(string porcelain, string path, string branchRef)
    {
        return ListedWorktrees(porcelain).Exists(w =>
            w.Branch.Equals(branchRef, StringComparison.Ordinal)
            && GateTrust.Canonical(w.Path) is { Resolved: true } listed
            && listed.Path.Equals(path, StringComparison.Ordinal));
    }

    /// <summary>
    /// One worktree of <c>git worktree list --porcelain -z</c>: its path, the branch ref it has
    /// checked out (empty when none: detached, bare, or a worktree git is still creating) and
    /// whether it is locked.
    /// </summary>
    private sealed record ListedWorktree(string Path, string Branch, bool Locked);

    /// <summary>
    /// The worktrees <c>git worktree list --porcelain -z</c> prints: one block per worktree, every
    /// entry ends with a NUL and an empty entry closes a block.
    /// </summary>
    private static List<ListedWorktree> ListedWorktrees(string porcelain)
    {
        List<ListedWorktree> listed = [];
        ListedWorktree? current = null;
        foreach (string entry in porcelain.Split('\0'))
        {
            if (entry.Length is 0 || entry.StartsWith("worktree ", StringComparison.Ordinal))
            {
                if (current is not null)
                {
                    listed.Add(current);
                }

                current = entry.Length is 0 ? null : new ListedWorktree(entry["worktree ".Length..], string.Empty, Locked: false);
            }
            else if (current is not null && entry.StartsWith("branch ", StringComparison.Ordinal))
            {
                current = current with { Branch = entry["branch ".Length..] };
            }
            else if (current is not null && (entry is "locked" || entry.StartsWith("locked ", StringComparison.Ordinal)))
            {
                current = current with { Locked = true };
            }
        }

        if (current is not null)
        {
            listed.Add(current);
        }

        return listed;
    }

    /// <summary>
    /// The ref a worktree is branched from: the one the operator named, or the default branch of the
    /// repository — the same one the sweep compares the worktrees against.
    /// </summary>
    public static async Task<string> BaseRefAsync(string repoRoot, string? baseRef)
    {
        if (baseRef is { Length: > 0 })
        {
            return baseRef;
        }

        string? defaultBranch = await WorktreeSweep.DefaultBranchAsync(repoRoot).ConfigureAwait(false);
        return defaultBranch ?? throw new LaunchException($"no default branch in {repoRoot}; name the base with --worktree-base <ref>");
    }

    /// <summary>
    /// The ref the worktree of a launch without a key (the policy's <c>task</c> default, Z30) is branched
    /// from: the named base (the policy's <c>worktree.base</c>, else <c>--worktree-base</c>), else the
    /// default branch of origin — and, in a repository with no origin to name one, the commit the workspace
    /// is at: the workspace as it is, in commit terms. An unborn HEAD (no commit at all) still refuses, as
    /// every base that does not resolve does.
    /// </summary>
    public static async Task<string> PolicyBaseRefAsync(string repoRoot, string? baseRef)
    {
        if (baseRef is { Length: > 0 })
        {
            return baseRef;
        }

        string? defaultBranch = await WorktreeSweep.DefaultBranchAsync(repoRoot).ConfigureAwait(false);
        if (defaultBranch is not null)
        {
            return defaultBranch;
        }

        string? head = await Git.RunAsync(repoRoot, "rev-parse", "HEAD").ConfigureAwait(false);
        return head is { Length: > 0 } ? head.Trim()
            : throw new LaunchException($"no default branch and no commit in {repoRoot}; name the base with worktree.base or --worktree-base <ref> (Z30)");
    }

    /// <summary>
    /// Refuses a <c>--worktree</c> name that is not a plain branch name, before git takes the name
    /// anywhere (issue #166). <c>git worktree add -b &lt;branch&gt;</c> hands the name as it is to
    /// <c>git branch</c>: a name like <c>--force</c> is read there as an option (git then makes a
    /// branch named after the base commit), and <c>git branch</c> expands <c>@{-N}</c> to an older
    /// branch. A name that starts with <c>-</c> is refused here, without asking git. Every other name
    /// goes to <c>git check-ref-format --branch &lt;name&gt;</c>, in the repository (where git
    /// resolves <c>@{-N}</c>): that command takes its argument only by position (exactly
    /// <c>--branch &lt;name&gt;</c>, no option parsing behind it), and the name no longer starts
    /// with a dash, so it cannot be read as an option. The name passes only when git accepts it and
    /// prints it back unchanged: a name git refuses, or one it rewrites (<c>@{-1}</c> to the branch
    /// checked out before), is refused, and so is any name when git cannot be asked.
    /// </summary>
    internal static async Task CheckBranchNameAsync(string repoRoot, string branch)
    {
        // The name as the messages show it: on one line, so a name with a line break (git refuses
        // it) cannot add lines of its own to the launch error (issue #170).
        string shown = EvidenceBlock.OneLine(branch);
        if (branch.StartsWith('-'))
        {
            throw new LaunchException($"--worktree '{shown}' cannot name a branch: a branch name cannot start with '-'");
        }

        Git.Result check = await Git.RunResultAsync(repoRoot, "check-ref-format", "--branch", branch).ConfigureAwait(false)
            ?? throw new LaunchException($"--worktree '{shown}' cannot be checked: git check-ref-format --branch could not be run");
        if (check.ExitCode is not 0)
        {
            throw new LaunchException($"--worktree '{shown}' cannot name a branch: git check-ref-format --branch refuses it ({GitError(check)})");
        }

        string printed = check.Stdout.TrimEnd('\n', '\r');
        if (printed.Equals(branch, StringComparison.Ordinal))
        {
            return;
        }

        throw new LaunchException($"--worktree '{shown}' cannot name a branch: git reads it as '{EvidenceBlock.OneLine(printed)}'; the name must be the branch itself");
    }

    /// <summary>
    /// Refuses a branch that is taken: a ref at <c>refs/heads/&lt;branch&gt;</c>, or a symbolic ref
    /// there, dangling or not. Returns whether the branch is known to be absent right now: true only
    /// when git said so itself; anything else (git not run, timed out, a broken repository) proves
    /// nothing, and a branch found after a failed add is then never deleted. Every argument that
    /// carries the branch starts with <c>refs/heads/</c>, so no branch name reaches git as an option.
    /// </summary>
    private static async Task<bool> RefuseTakenBranchAsync(string repoRoot, string branch)
    {
        string branchRef = "refs/heads/" + branch;

        // The name passed CheckBranchNameAsync, so git refused every ASCII control character in it,
        // but git takes any byte above 0x7F: U+0085 (NEL) and U+2028/U+2029 can still be in it, and
        // they can end a line in a reader of the report. OneLine leaves an ASCII name as it is.
        string shown = EvidenceBlock.OneLine(branch);
        Git.Result? branchProbe = await Git.RunResultAsync(repoRoot, "rev-parse", "--verify", "--quiet", branchRef).ConfigureAwait(false);
        if (branchProbe?.ExitCode is 0)
        {
            throw new LaunchException($"the branch is taken: {shown}");
        }

        // A symbolic ref in the place of the branch is taken as well, dangling or not: the probe
        // above follows it and finds nothing when its target is missing, and git worktree add would
        // then write through it and make the target branch (issue #166). symbolic-ref -q reads the
        // ref itself: exit 0 is a symbolic ref, exit 1 none (absent or a plain ref); anything else
        // cannot tell, and the launch is refused rather than risk a branch made through a link.
        Git.Result? linkProbe = await Git.RunResultAsync(repoRoot, "symbolic-ref", "-q", branchRef).ConfigureAwait(false);
        if (linkProbe?.ExitCode is 0)
        {
            throw new LaunchException($"the branch is taken: {shown} (it is a symbolic ref to {EvidenceBlock.OneLine(linkProbe.Stdout.Trim())})");
        }

        if (linkProbe?.ExitCode is not 1)
        {
            throw new LaunchException($"the branch {shown} cannot be checked: git could not tell whether it is a symbolic ref ({GitError(linkProbe)})");
        }

        // Exit 1 of rev-parse is git's own "no such ref": the branch is known to be absent.
        return branchProbe?.ExitCode is 1;
    }

    /// <summary>
    /// Creates the worktree: the branch <paramref name="branch"/> at the path of
    /// <see cref="PathFor"/>, branched from the commit <paramref name="baseRef"/> names. Nothing is
    /// created when the name is no plain branch name (<see cref="CheckBranchNameAsync"/>), when the
    /// path or the branch is taken already (a symbolic ref at the branch's place included), or when
    /// the base does not resolve: the run refuses to start instead of taking over what is there.
    /// The setup of the repository the
    /// launcher was called in (<paramref name="setup"/>) is copied into the new worktree, so the
    /// worker finds the same profiles, project notes and system notes there.
    /// </summary>
    public static async Task<WorktreeRun> CreateAsync(string repoRoot, string branch, string baseRef, string name, string setup)
    {
        // The name is checked before git sees it anywhere and before anything is made (issue #166).
        await CheckBranchNameAsync(repoRoot, branch).ConfigureAwait(false);
        string path = PathFor(repoRoot, name);
        if (Directory.Exists(path) || File.Exists(path))
        {
            throw new LaunchException($"the worktree path is taken: {path}");
        }

        // Whether the repository already has the branch (or a symbolic ref in its place).
        bool absentBefore = await RefuseTakenBranchAsync(repoRoot, branch).ConfigureAwait(false);

        // The base is resolved once, in the repository the launcher was called in: the commit it
        // names is what the branch is created from and what the worktree must still point at when
        // it is removed. A base that does not resolve stops the run before anything is created.
        (string? sha, string error) = await ResolveBaseAsync(repoRoot, baseRef).ConfigureAwait(false);
        if (sha is null)
        {
            throw new LaunchException($"the worktree base '{baseRef}' does not resolve to a commit: {EvidenceBlock.OneLine(error)}");
        }

        // The folders the worktree sits in (.worktrees/<repository>) are made here, and refused when
        // one of them is a symlink: git would create the worktree through it.
        MakeLayoutFolders(repoRoot);
        // The name goes to -b as it is: git has no form that keeps the value of -b from being an
        // option or from being expanded (worktree add passes it on to git branch as it is, and
        // --end-of-options would cover only the path and the commit, which are an absolute path and
        // a hex name). CheckBranchNameAsync above is what keeps such a name away from here.
        Git.Result? added = await Git.RunResultAsync(repoRoot, "worktree", "add", "-b", branch, path, sha).ConfigureAwait(false);
        if (added is not { ExitCode: 0 })
        {
            // No worktree came of it: the folders made for it go again while they are empty. A
            // folder git left at the path keeps them; it is not touched. git makes the branch
            // before the worktree, so a branch it made may be left: it goes only when it is
            // provably the one this call made and nothing uses it (issue #156).
            RemoveEmptyLayoutFolders(repoRoot, path);
            string branchTail = await DropFailedBranchAsync(repoRoot, branch, sha, absentBefore).ConfigureAwait(false);
            throw new LaunchException(added is null
                ? "git could not create the worktree: git could not be run" + branchTail
                : $"git could not create the worktree: {EvidenceBlock.OneLine(added.Stderr.Trim())}{branchTail}");
        }

        try
        {
            HashSet<string> tracked = await TrackedAtAsync(repoRoot, sha).ConfigureAwait(false);
            List<SetupFile> copied = CopySetup(setup, path, tracked);
            (Git.Pin? worktreePin, Git.Pin? repoPin, string unverifiable) = await DecisionPinsAsync(repoRoot, path).ConfigureAwait(false);
            return new WorktreeRun(repoRoot, path, branch, baseRef, sha, copied, unverifiable, worktreePin, repoPin);
        }
        catch (Exception ex)
        {
            // The worktree exists and the branch is checked out in it: the run cannot go on, and the
            // worktree stays where it is — named in the error, never removed by force.
            throw new LaunchException($"the worktree {path} (branch {branch}) was left behind: {EvidenceBlock.OneLine(ex.Message)}");
        }
    }

    /// <summary>
    /// The worktree of a later gate round: the same path and the same branch as the first round's —
    /// the run keeps the worktree it started with. A worktree that is gone is a launch error: the
    /// round has nothing to work in. A chain an earlier launcher started may have its worktree in
    /// the old layout (<c>&lt;repository&gt;-&lt;name&gt;</c> next to the repository): when nothing is at
    /// the path of <see cref="PathFor"/> and the old path is a worktree of this repository with the
    /// run's branch checked out, the round continues there, in place, and says so in a note.
    /// </summary>
    public static async Task<WorktreeRun> ReuseAsync(string repoRoot, string branch, string baseRef, string name, string setup)
    {
        // The same check as the first round's: a later round with a name the first round would have
        // refused has no worktree of its own to continue, and its cleanup must not name that ref.
        await CheckBranchNameAsync(repoRoot, branch).ConfigureAwait(false);
        string path = PathFor(repoRoot, name);
        string? continueNote = null;
        if (Absent(path) && await OldLayoutWorktreeAsync(repoRoot, branch, name).ConfigureAwait(false) is { } old)
        {
            continueNote = $"worktree of the old layout continued in place: {old} (not moved; a new run puts its worktree at {path})";
            path = old;
        }

        if (!Directory.Exists(path))
        {
            throw new LaunchException($"the worktree of the previous round is gone: {path}");
        }

        WorktreeRun run = await ReuseAtAsync(repoRoot, path, branch, baseRef, setup).ConfigureAwait(false);
        run.ContinueNote = continueNote;
        return run;
    }

    /// <summary>
    /// The worktree of a later gate round at the path it was found at.
    /// </summary>
    private static async Task<WorktreeRun> ReuseAtAsync(string repoRoot, string path, string branch, string baseRef, string setup)
    {
        // The base is resolved again: the commit it names is what the branch must still point at
        // when the worktree is removed. A base that cannot be resolved any more leaves the worktree
        // where it is — it cannot be judged empty.
        (string? sha, string error) = await ResolveBaseAsync(repoRoot, baseRef).ConfigureAwait(false);
        if (sha is null)
        {
            return new WorktreeRun(repoRoot, path, branch, baseRef, string.Empty, [],
                $"the base '{baseRef}' cannot be resolved: {EvidenceBlock.OneLine(error)}", worktreePin: null, repoPin: null);
        }

        // The files of the setup the first round copied in: they are the launcher's own and go with
        // the worktree, everything else in it is the worker's work.
        HashSet<string> tracked = await TrackedAtAsync(repoRoot, sha).ConfigureAwait(false);
        List<SetupFile> copied =
        [
            .. SetupFiles(setup).Where(f => !tracked.Contains(f.Relative) && File.Exists(Path.Combine(path, f.Relative))),
        ];

        // The pins of the decision, resolved now — before this round's worker runs.
        (Git.Pin? worktreePin, Git.Pin? repoPin, string unverifiable) = await DecisionPinsAsync(repoRoot, path).ConfigureAwait(false);
        return new WorktreeRun(repoRoot, path, branch, baseRef, sha, copied, unverifiable, worktreePin, repoPin);
    }

    /// <summary>
    /// The worktree stays for the next round of the gate chain.
    /// </summary>
    public void KeepForChain()
    {
        Action = "kept";
        Reason = "chain";
    }

    /// <summary>
    /// The worktree stays because it is a train's (the worktree policy, Z35): a keyed worktree is never
    /// decided over by the run that used it — the sweep removes it when its branch is merged and no run
    /// holds its claim, and the launcher never resets a worktree (Z34).
    /// </summary>
    public void KeepForTrain()
    {
        Action = "kept";
        Reason = "train";
    }

    /// <summary>
    /// The worktree stays because the repository's own git metadata cannot be trusted: the run
    /// changed it, or the launcher never got to look. The decision would run git over that
    /// repository, and a worker that planted a clean filter there would have it run (issue #114).
    /// </summary>
    public void KeepForTamper(string reason)
    {
        Action = "kept";
        Reason = reason;
    }

    /// <summary>
    /// The decision after the worker: the worktree goes when it holds no change and its branch no
    /// commit beyond the base, and it stays otherwise. A git error never removes anything: the
    /// worktree stays and the error is the reason. Every git call of the decision is pinned to the
    /// repository it read before the worker ran — the pins of the before-worker snapshots the
    /// caller passes, or, when it passes none, the ones resolved when the worktree was created.
    /// </summary>
    public async Task FinishAsync(WriteScope.Snapshot? worktreeBefore = null, WriteScope.Snapshot? repoBefore = null)
    {
        if (_unverifiable.Length > 0)
        {
            Kept(_unverifiable);
            return;
        }

        Git.Pin? worktree = worktreeBefore?.Pin() ?? _worktreePin;
        Git.Pin? repo = repoBefore?.Pin() ?? _repoPin;
        if (worktree is null || repo is null)
        {
            // The pins of the decision could not be resolved: no git call runs unpinned.
            Kept("the git dir of the worktree cannot be resolved");
            return;
        }

        // The branch and the worktree must still point at the commit the branch was created from:
        // a commit the worker made is work that stays.
        if (!await AtBaseAsync(worktree, repo).ConfigureAwait(false))
        {
            return;
        }

        // A copied path that is not a plain path inside the worktree (a symlink or reparse point on
        // the way, or one that leaves the worktree) stops the decision before anything is read or
        // any status is taken: the emptiness check below runs git status in the worktree and must
        // not do so through a link, and SameContent and the removal must neither read through nor
        // delete along one.
        if (UnsafeCopiedPath() is { } unsafePath)
        {
            KeptForUnsafeCopiedPath(unsafePath);
            return;
        }

        // The link check above passed, so every copied path is plain: the working tree must hold
        // nothing but the files the launcher itself copied in.
        if (!await EmptyAsync(worktree, repo, Exempt()).ConfigureAwait(false))
        {
            return;
        }

        // A file the launcher copied in that the worker changed is work, not setup.
        if (_copied.Exists(f => !SameContent(f)))
        {
            Action = "kept";
            Reason = "changes";
            return;
        }

        await RemoveAsync(worktree, repo).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the branch and the worktree still point at the commit the branch was created from.
    /// A commit the worker made is work that stays: the worktree is kept and the reason says why.
    /// </summary>
    private async Task<bool> AtBaseAsync(Git.Pin worktree, Git.Pin repo)
    {
        if (!await OwnsGitDirAsync(worktree, repo).ConfigureAwait(false))
        {
            return false;
        }

        Git.Result? head = await Git.RunPinnedResultAsync(worktree, "rev-parse", "--verify", "HEAD").ConfigureAwait(false);
        Git.Result? branch = await Git.RunPinnedResultAsync(repo, "rev-parse", "--verify", "--end-of-options", "refs/heads/" + Branch).ConfigureAwait(false);
        if (head is null || branch is null)
        {
            Kept("git failed");
            return false;
        }

        if (head.ExitCode is not 0)
        {
            Kept(head.Stderr.Trim());
            return false;
        }

        if (branch.ExitCode is not 0)
        {
            Kept(branch.Stderr.Trim());
            return false;
        }

        if (head.Stdout.Trim().Equals(BaseSha, StringComparison.Ordinal) && branch.Stdout.Trim().Equals(BaseSha, StringComparison.Ordinal))
        {
            return true;
        }

        Action = "kept";
        Reason = "commits";
        return false;
    }

    /// <summary>
    /// Whether the worktree holds nothing but the exempt paths: the emptiness check. A git error
    /// keeps the worktree, and the error is the reason.
    /// </summary>
    private async Task<bool> EmptyAsync(Git.Pin worktree, Git.Pin repo, IReadOnlySet<string> exempt)
    {
        if (!await OwnsGitDirAsync(worktree, repo).ConfigureAwait(false))
        {
            return false;
        }

        Git.Result? status = await Git.RunPinnedResultAsync(worktree, _statusArgs).ConfigureAwait(false);
        if (status is null)
        {
            Kept("git failed");
            return false;
        }

        if (status.ExitCode is not 0)
        {
            Kept(status.Stderr.Trim());
            return false;
        }

        if (!HasChanges(status.Stdout, exempt))
        {
            return true;
        }

        Action = "kept";
        Reason = "changes";
        return false;
    }

    /// <summary>
    /// The removal: the launcher's own files first, then the worktree (the branch is checked out in
    /// it and cannot be deleted while it is), then the branch. Nothing is removed by force: a
    /// worktree that git refuses to remove stays, and the error is the reason; a branch that stays
    /// behind after its worktree is gone is a note, not a reason.
    /// </summary>
    // The processes the worker left behind cannot race the decision here: the worker's own process
    // group is signalled when the worker exits, and its escaped descendants (a child that left the
    // group) are killed by the subreaper sweep right after, both before this decision (issue #116).
    // A process that survives both is out of the launcher's reach either way.
    private async Task RemoveAsync(Git.Pin worktree, Git.Pin repo)
    {
        // The same refusal once more, at the moment of deletion: a path turned dirty after the
        // first check still deletes nothing.
        if (UnsafeCopiedPath() is { } unsafePath)
        {
            KeptForUnsafeCopiedPath(unsafePath);
            return;
        }

        try
        {
            DeleteCopied();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Kept(ex.Message);
            return;
        }

        // The emptiness check again: what is left after the launcher's own files are gone must be
        // nothing at all.
        if (!await EmptyAsync(worktree, repo, new HashSet<string>(StringComparer.Ordinal)).ConfigureAwait(false))
        {
            return;
        }

        // The ignored files (the build output of the run) go with the worktree: they are not work.
        int ignored = await CountIgnoredAsync(worktree).ConfigureAwait(false);

        Git.Result? removed = await Git.RunPinnedResultAsync(repo, "worktree", "remove", WorktreePath).ConfigureAwait(false);
        if (removed is null)
        {
            Kept("git failed");
            return;
        }

        if (removed.ExitCode is not 0)
        {
            // No --force: a worktree that still holds something stays where it is, and git says why.
            Kept(removed.Stderr.Trim());
            return;
        }

        // The branch goes only while it still points at the commit it was created from: a branch
        // that moved holds work of its own and stays.
        Git.Result? deleted = await Git.RunPinnedResultAsync(repo, "update-ref", "-d", "refs/heads/" + Branch, BaseSha).ConfigureAwait(false);
        if (deleted?.ExitCode is not 0)
        {
            Note = $"branch kept: {EvidenceBlock.OneLine(deleted?.Stderr.Trim() ?? "git failed")}";
        }

        // The worktree is gone: .worktrees/<repository> and .worktrees go with it while they are empty.
        RemoveEmptyLayoutFolders(_repo, WorktreePath);

        Action = "removed";
        Reason = ignored > 0
            ? $"empty (ignored files discarded: {ignored.ToString(CultureInfo.InvariantCulture)})"
            : "empty";
    }

    /// <summary>
    /// A worktree that stays: the action, the reason and the git error that stopped the decision.
    /// </summary>
    private void Kept(string why)
    {
        Action = "kept";
        Reason = "kept: " + EvidenceBlock.OneLine(why);
    }

    /// <summary>
    /// The worktree stays because a copied path is not a plain path inside it: the ordinary
    /// "changes" reason, and the note names the worktree-path check that failed — nothing was read
    /// through the offending path and nothing was deleted along it.
    /// </summary>
    private void KeptForUnsafeCopiedPath(string path)
    {
        Action = "kept";
        Reason = "changes";
        Note = $"worktree path check failed: '{path}' is not a plain path inside the worktree; nothing read through it, nothing deleted";
    }

    /// <summary>
    /// The git directory this worktree must belong to: the invoking repository's common git dir,
    /// then <c>worktrees/</c>, then the worktree's own name — the registration
    /// <c>git worktree add</c> created for this run. Both the common dir and the name are resolved
    /// the way git resolves them (canonical, symlinks expanded), so a repository behind a symlinked
    /// home still compares equal. Empty when the common git dir cannot be read: the check then
    /// fails.
    /// </summary>
    private async Task<string> ExpectedGitDirAsync(Git.Pin repo)
    {
        string? common = await Git.RunPinnedAsync(repo, "rev-parse", "--git-common-dir").ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(common))
        {
            return string.Empty;
        }

        GateTrust.CanonicalPath canonical = GateTrust.Canonical(Path.GetFullPath(Path.Combine(_repo, common.Trim())));
        return canonical.Resolved
            ? Path.Combine(canonical.Path, "worktrees", Path.GetFileName(WorktreePath))
            : string.Empty;
    }

    /// <summary>
    /// Whether the git dir the decision is pinned to is the one the repository registered for this
    /// run: <c>git rev-parse --absolute-git-dir</c> — a path with symlinks resolved — must name
    /// the invoking repository's own <c>worktrees/&lt;name&gt;</c> directory. The call is pinned
    /// to the git dir and the work tree the launcher resolved before the worker ran, so it reads
    /// the repository the run owns and not one a worker pointed it at (issue #114). A worktree
    /// whose own ".git" was rewritten is caught by the git metadata watch, which keeps the
    /// decision from running at all.
    /// Runs before every git call of <see cref="AtBaseAsync"/> and <see cref="EmptyAsync"/>.
    /// </summary>
    private async Task<bool> OwnsGitDirAsync(Git.Pin worktree, Git.Pin repo)
    {
        string expected = await ExpectedGitDirAsync(repo).ConfigureAwait(false);
        Git.Result? actual = await Git.RunPinnedResultAsync(worktree, "rev-parse", "--absolute-git-dir").ConfigureAwait(false);
        string actualDir = actual is { ExitCode: 0 } ? actual.Stdout.Trim() : string.Empty;
        if (expected.Length > 0
            && actualDir.Length > 0
            && GateTrust.Canonical(actualDir) is { Resolved: true } resolved
            && resolved.Path.Equals(expected, StringComparison.Ordinal))
        {
            return true;
        }

        string why;
        if (expected.Length is 0)
        {
            why = "the common git dir cannot be read";
        }
        else if (actualDir.Length is 0)
        {
            why = "git failed in the worktree";
        }
        else
        {
            why = $"expected '{expected}', got '{actualDir}'";
        }

        KeptForGitDirCheck(why);
        return false;
    }

    /// <summary>
    /// The worktree stays because its git directory is not the run's own: the ordinary "changes"
    /// reason, and the note names the git-dir check that failed. Nothing was deleted and no further
    /// git call ran on the unverified tree.
    /// </summary>
    private void KeptForGitDirCheck(string why)
    {
        Action = "kept";
        Reason = "changes";
        Note = $"git dir check failed ({why}): nothing deleted, no further git run";
    }

    /// <summary>
    /// The first copied path whose way from the worktree down to the file is not clean, or null
    /// when every copied path is plain and stays inside the worktree. The folders
    /// <see cref="DeleteCopied"/> removes are components of these file paths, so the file walk
    /// covers them too.
    /// </summary>
    private string? UnsafeCopiedPath()
    {
        foreach (string relative in _copied.Select(f => f.Relative))
        {
            if (FirstLinkedComponent(WorktreePath, relative) is { } offender)
            {
                return offender;
            }
        }

        return null;
    }

    /// <summary>
    /// The first component of the way from <paramref name="root"/> down through
    /// <paramref name="relative"/> (the file included) that is a symlink or reparse point — or the
    /// full path itself when it lands outside <paramref name="root"/>. Null when the way is clean.
    /// A component that cannot be examined counts as linked: nothing is read through, or deleted
    /// along, a path the launcher cannot prove plain.
    /// </summary>
    private static string? FirstLinkedComponent(string root, string relative)
    {
        string fullRoot = Path.GetFullPath(root);

        // The root itself is the first component of every way down: a root that is a symlink, or
        // whose canonical path is not the recorded one (a link on the way to it, or a path that
        // resolves elsewhere), makes the whole way untrustworthy, so the root is the offender.
        if (IsLinked(root)
            || GateTrust.Canonical(root) is not { Resolved: true } rootCanonical
            || !rootCanonical.Path.Equals(fullRoot, StringComparison.Ordinal))
        {
            return root;
        }

        string full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!GateTrust.IsAtOrUnder(full, fullRoot))
        {
            return full;
        }

        string current = fullRoot;
        foreach (string segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsLinked(current))
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the path is a symlink or reparse point: the link target is read without following
    /// the link (it answers even when the target is missing), and the reparse-point attribute is
    /// the second opinion. An unexaminable path counts as a link.
    /// </summary>
    private static bool IsLinked(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null
                || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// The pins of the decision and the reason the worktree cannot be judged when they do not
    /// resolve: no git call of the decision may run unpinned.
    /// </summary>
    private static async Task<(Git.Pin? Worktree, Git.Pin? Repo, string Unverifiable)> DecisionPinsAsync(string repoRoot, string worktreePath)
    {
        (Git.Pin? worktree, Git.Pin? repo) = await PinsAsync(repoRoot, worktreePath).ConfigureAwait(false);
        string unverifiable = worktree is null || repo is null
            ? "the git dir of the worktree cannot be resolved"
            : string.Empty;
        return (worktree, repo, unverifiable);
    }

    /// <summary>
    /// The pins of the git calls of the decision: the worktree's own git dir with the worktree as
    /// its work tree, and the repository's own git dir with the repository as its work tree. They
    /// are resolved here — before the worker runs — so the calls of the decision read the
    /// repository the launcher started in, whatever the worker writes since (issue #114). Null for
    /// a directory git does not resolve a git dir for.
    /// </summary>
    private static async Task<(Git.Pin? Worktree, Git.Pin? Repo)> PinsAsync(string repoRoot, string worktreePath)
    {
        Git.Pin? worktree = await PinAsync(worktreePath).ConfigureAwait(false);
        Git.Pin? repo = await PinAsync(repoRoot).ConfigureAwait(false);
        return (worktree, repo);
    }

    /// <summary>
    /// The pin of one directory: the git dir git resolves for it, the directory itself as the
    /// work tree and the common git dir git resolves for it. The common dir is part of the pin
    /// because git reads "$GIT_DIR/commondir" in every git dir, a main ".git" included: a worker
    /// that wrote one there would move the call to a copy of the git dir of its own, whose config
    /// carries a clean filter (issue #114). Null when git does not resolve a git dir for it — and
    /// null when it does not resolve a common dir either: a pin without a common dir would run
    /// the call with the common dir git resolves for itself, so there is no pin at all and the
    /// caller keeps the worktree.
    /// </summary>
    private static async Task<Git.Pin?> PinAsync(string dir)
    {
        Git.Result? result = await Git.RunResultAsync(dir, "rev-parse", "--absolute-git-dir").ConfigureAwait(false);
        string gitDir = result is { ExitCode: 0 } ? result.Stdout.Trim() : string.Empty;
        if (gitDir.Length is 0)
        {
            return null;
        }

        GitMetadata.Dirs? dirs = await GitMetadata.ResolveAsync(dir).ConfigureAwait(false);
        if (dirs is null || dirs.Common.Length is 0)
        {
            // No common dir: no pin. The call would run with the common dir git resolves for
            // itself, which is the one a worker may have pointed at a copy of its own.
            return null;
        }

        return new Git.Pin(gitDir, Path.GetFullPath(dir), dirs.Common);
    }

    /// <summary>
    /// After a failed <c>git worktree add -b</c>: the branch git made before it failed is deleted
    /// when all of these hold — it did not exist before the call (<paramref name="absentBefore"/>),
    /// it is a plain ref (no symbolic ref) at exactly the base commit <paramref name="sha"/>, no
    /// worktree git lists has it checked out (a half-made one at the path included) and no locked
    /// worktree without a branch is listed (one git may still be creating, which checks the branch
    /// out last). The delete names the commit, so git refuses it when the branch moved in between.
    /// Every argument that carries the branch starts with <c>refs/heads/</c>. Returns the tail of
    /// the error: what became of the branch, or empty when git left none.
    /// </summary>
    private static async Task<string> DropFailedBranchAsync(string repoRoot, string branch, string sha, bool absentBefore)
    {
        string branchRef = "refs/heads/" + branch;
        string stays = $"; the branch {branch} stays: ";
        Git.Result? refs = await Git.RunResultAsync(repoRoot, "for-each-ref", "--format=%(refname)%00%(objectname)%00%(symref)", branchRef).ConfigureAwait(false);
        if (refs is not { ExitCode: 0 })
        {
            return $"; the branch {branch} is left as it is: git could not list it ({GitError(refs)})";
        }

        // for-each-ref matches by prefix (refs/heads/x also lists refs/heads/x/y): only the exact
        // ref counts.
        string[]? found = refs.Stdout.Split('\n')
            .Select(line => line.Split('\0'))
            .FirstOrDefault(fields => fields.Length is 3 && fields[0].Equals(branchRef, StringComparison.Ordinal));
        if (found is null)
        {
            return string.Empty;
        }

        string? why;
        if (!absentBefore)
        {
            why = "git could not tell whether it existed before the launch";
        }
        else if (found[2].Length > 0)
        {
            why = $"it is a symbolic ref to {found[2]}";
        }
        else if (!found[1].Equals(sha, StringComparison.Ordinal))
        {
            why = $"it points at {found[1]}, not at the base {sha}";
        }
        else
        {
            why = await WorktreeHoldsBranchAsync(repoRoot, branchRef).ConfigureAwait(false);
        }

        if (why is not null)
        {
            return stays + why;
        }

        // --no-deref: the ref itself is deleted, never one it would point to; the commit makes git
        // refuse when the branch is no longer at the base.
        Git.Result? deleted = await Git.RunResultAsync(repoRoot, "update-ref", "--no-deref", "-d", branchRef, sha).ConfigureAwait(false);
        return deleted is { ExitCode: 0 }
            ? $"; the branch {branch} git made for it was deleted again"
            : stays + $"git did not delete it ({GitError(deleted)})";
    }

    /// <summary>
    /// Why a branch git just made must stay because of the worktrees git lists: one has it checked
    /// out, or one is locked without a branch (git may still be creating it), or the list cannot be
    /// read. Null when none of these holds.
    /// </summary>
    private static async Task<string?> WorktreeHoldsBranchAsync(string repoRoot, string branchRef)
    {
        Git.Result? list = await Git.RunResultAsync(repoRoot, "worktree", "list", "--porcelain", "-z").ConfigureAwait(false);
        if (list is not { ExitCode: 0 })
        {
            return $"git could not list the worktrees ({GitError(list)})";
        }

        List<ListedWorktree> listed = ListedWorktrees(list.Stdout);
        if (listed.Find(w => w.Branch.Equals(branchRef, StringComparison.Ordinal)) is { } holder)
        {
            return $"the worktree {holder.Path} has it checked out";
        }

        return listed.Find(w => w.Locked && w.Branch.Length is 0) is { } locked
            ? $"the locked worktree {locked.Path} has no branch yet (git may still be creating it)"
            : null;
    }

    /// <summary>
    /// The one-line error of a git call that did not succeed.
    /// </summary>
    private static string GitError(Git.Result? result) =>
        result is null ? "git could not be run" : EvidenceBlock.OneLine(result.Stderr.Trim());

    /// <summary>
    /// The commit the base ref names, resolved in the repository the launcher was called in. The
    /// error is empty when it resolved.
    /// </summary>
    private static async Task<(string? Sha, string Error)> ResolveBaseAsync(string repo, string baseRef)
    {
        // --end-of-options: a base that starts with a dash is a ref name like any other, never an
        // option of git.
        Git.Result? result = await Git.RunResultAsync(repo, "rev-parse", "--verify", "--end-of-options", baseRef + "^{commit}").ConfigureAwait(false);
        if (result?.ExitCode is not 0)
        {
            return (null, result?.Stderr.Trim() ?? "git could not be run");
        }

        string sha = result.Stdout.Trim();
        return sha.Length > 0 ? (sha, string.Empty) : (null, "git said nothing");
    }

    /// <summary>
    /// The paths the base commit tracks: the files of the worktree the launcher must not overwrite.
    /// </summary>
    private static async Task<HashSet<string>> TrackedAtAsync(string repo, string sha)
    {
        Git.Result? result = await Git.RunResultAsync(repo, "ls-tree", "-r", "-z", "--name-only", sha).ConfigureAwait(false);
        if (result?.ExitCode is not 0)
        {
            throw new LaunchException($"git could not read the base commit: {EvidenceBlock.OneLine(result?.Stderr.Trim() ?? "git could not be run")}");
        }

        HashSet<string> tracked = new(StringComparer.Ordinal);
        foreach (string path in result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            _ = tracked.Add(path);
        }

        return tracked;
    }

    /// <summary>
    /// The git arguments of the status of the worktree: every changed, deleted and untracked path, one per line. The
    /// paths are printed raw (no quoting), so they can be compared with the paths the launcher
    /// recorded.
    /// </summary>
    private static readonly string[] _statusArgs = ["-c", "core.quotePath=false", "status", "--porcelain", "--untracked-files=all"];

    /// <summary>
    /// The ignored files of the worktree (the build output of the run): they are counted, not kept.
    /// </summary>
    private static async Task<int> CountIgnoredAsync(Git.Pin worktree)
    {
        Git.Result? result = await Git.RunPinnedResultAsync(worktree, "-c", "core.quotePath=false", "status", "--porcelain", "--ignored", "--untracked-files=all").ConfigureAwait(false);
        if (result?.ExitCode is not 0)
        {
            return 0;
        }

        int n = 0;
        foreach (string line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("!!", StringComparison.Ordinal))
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>
    /// The paths the launcher copied in itself: the only ones the emptiness check lets past.
    /// </summary>
    private HashSet<string> Exempt() =>
        new(_copied.Select(f => f.Relative), StringComparer.Ordinal);

    /// <summary>
    /// Whether the status holds a change: every line names a path, and only the paths the launcher
    /// copied in itself are exempt — and only while they are untracked.
    /// </summary>
    private static bool HasChanges(string porcelain, IReadOnlySet<string> exempt)
    {
        foreach (string line in porcelain.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 4)
            {
                return true;
            }

            // The status code and a space, then the path.
            string code = line[..2];
            string path = line[3..];
            if (code is "??" && exempt.Contains(path))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a file the launcher copied in still holds the content it was copied with: a file the
    /// worker changed is work, not setup.
    /// </summary>
    private bool SameContent(SetupFile file)
    {
        string destination = Path.Combine(WorktreePath, file.Relative);
        if (!File.Exists(destination) || !File.Exists(file.Source))
        {
            return false;
        }

        return File.ReadAllBytes(destination).AsSpan().SequenceEqual(File.ReadAllBytes(file.Source));
    }

    /// <summary>
    /// Deletes the files the launcher copied into the worktree and the folders they leave empty:
    /// the files first, then the folders from the deepest one up, and only when they are empty.
    /// </summary>
    private void DeleteCopied()
    {
        foreach (SetupFile file in _copied)
        {
            string path = Path.Combine(WorktreePath, file.Relative);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        // A folder that holds more than the copied files stays: only the empty ones go.
        IEnumerable<string> folders = _copied
            .Select(f => Path.GetDirectoryName(f.Relative) ?? string.Empty)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(f => f.Length);
        foreach (string folder in folders)
        {
            string path = Path.Combine(WorktreePath, folder);
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
    }

    /// <summary>
    /// The files of the setup the launcher copies into a worktree: the profiles, the project notes,
    /// the system notes and the per-provider code notes, each of them only when it exists. The one
    /// set the launcher stages into a worktree (<see cref="CopySetup"/>) and into an existing
    /// worktree's own runs root (<see cref="StageSetup"/>, issue #362), so both treat the same files
    /// the same way.
    /// </summary>
    internal static List<SetupFile> SetupFiles(string setup)
    {
        List<SetupFile> files = [];
        if (!Directory.Exists(setup))
        {
            return files;
        }

        // Z2: the repository's config.json is part of the setup (it is read from the workspace root the worktree becomes).
        foreach (string name in new[] { "profiles.json", RepoConfig.FileName, "project.md" })
        {
            string from = Path.Combine(setup, name);
            if (File.Exists(from))
            {
                files.Add(new SetupFile(".lean-worker/" + name, from));
            }
        }

        foreach (string file in FileTree.FilesUnder(setup, "system"))
        {
            files.Add(new SetupFile(Relative(setup, file), file));
        }

        foreach (string file in Directory.EnumerateFiles(setup, "code-*.md").Order(StringComparer.Ordinal))
        {
            files.Add(new SetupFile(".lean-worker/" + Path.GetFileName(file), file));
        }

        return files;
    }

    /// <summary>
    /// The path of a file of the setup inside the worktree: the path of the setup, rooted at the
    /// worktree, with the separators git prints.
    /// </summary>
    private static string Relative(string setup, string file) =>
        ".lean-worker/" + Path.GetRelativePath(setup, file).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>
    /// <see cref="SetupFile"/>'s relative path prefix: every setup file sits in the worktree's (or
    /// the runs root's) <c>.lean-worker</c>.
    /// </summary>
    private const string SetupFolder = ".lean-worker/";

    /// <summary>
    /// Copies the setup into the worktree and records every file it created: the launcher deletes
    /// exactly those files again when it removes the worktree. A file the base tracks is never
    /// overwritten — it is skipped, and nothing is recorded for it. A symlink on the way to a
    /// destination (the base may track one at the .lean-worker folder, the system folder or the
    /// file itself) refuses the copy before anything is written: copying through it would write
    /// outside the worktree.
    /// </summary>
    private static List<SetupFile> CopySetup(string setup, string worktree, IReadOnlySet<string> tracked)
    {
        List<SetupFile> copied = [];
        foreach (SetupFile file in SetupFiles(setup))
        {
            if (tracked.Contains(file.Relative))
            {
                continue;
            }

            if (FirstLinkedComponent(worktree, file.Relative) is { } linked)
            {
                throw new LaunchException($"the base tracks a symlink at '{linked}'");
            }

            string destination = Path.Combine(worktree, file.Relative);
            if (File.Exists(destination))
            {
                continue;
            }

            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file.Source, destination, overwrite: false);
            copied.Add(file);
        }

        return copied;
    }

    /// <summary>
    /// The main worktree of the linked worktree <paramref name="dir"/> sits in, or null when
    /// <paramref name="dir"/> is not inside a linked worktree: it is the main tree itself, outside
    /// git, or git could not be asked. The main worktree is the first one
    /// <c>git worktree list --porcelain -z</c> names; it is the main tree again when git's root of
    /// <paramref name="dir"/> is that first entry, so the launch from the main tree (or anywhere in
    /// it) stages nothing (issue #362).
    /// </summary>
    public static async Task<string?> MainWorktreeAsync(string dir)
    {
        Git.Result? list = await Git.RunResultAsync(dir, "worktree", "list", "--porcelain", "-z").ConfigureAwait(false);
        if (list is not { ExitCode: 0 } || ListedWorktrees(list.Stdout) is not { Count: > 0 } listed)
        {
            return null;
        }

        string main = listed[0].Path;
        string? root = await RootAsync(dir).ConfigureAwait(false);
        return main.Length > 0 && !main.Equals(root, StringComparison.Ordinal) ? main : null;
    }

    /// <summary>
    /// The root git resolves for <paramref name="dir"/> (<c>rev-parse --show-toplevel</c>,
    /// trimmed), or null when git does not resolve one. The tree an existing worktree's runs root
    /// is anchored on (issue #362).
    /// </summary>
    internal static async Task<string?> RootAsync(string dir) =>
        (await Git.RunAsync(dir, "rev-parse", "--show-toplevel").ConfigureAwait(false))?.Trim();

    /// <summary>
    /// #362: stages the setup files of <paramref name="setup"/> that the runs root
    /// <paramref name="runsRoot"/> lacks into it — the same set as the --worktree path's copy
    /// (<see cref="SetupFiles"/>), with the same never-overwrite rule and the same refusal on a
    /// symlink on the way to a destination (<see cref="FirstLinkedComponent"/>, checked before the
    /// never-overwrite skip like <see cref="CopySetup"/> checks it: a destination that is a link
    /// refuses the staging instead of being skipped as present, and nothing is written through a
    /// link, a runs root that is itself a link included). Returns the staged files' paths inside
    /// the runs root (<c>.lean-worker/...</c>), in the order they were copied; empty when the runs
    /// root already holds the whole setup. A file that disappears between the listing and the copy
    /// fails the copy as File.Copy does.
    /// </summary>
    internal static List<string> StageSetup(string setup, string runsRoot)
    {
        List<string> staged = [];
        foreach (SetupFile file in SetupFiles(setup))
        {
            string relative = file.Relative[SetupFolder.Length..];
            string destination = Path.Combine(runsRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (FirstLinkedComponent(runsRoot, relative) is { } linked)
            {
                throw new LaunchException($"the runs root holds a symlink at '{linked}'; the setup is not staged through it");
            }

            if (File.Exists(destination))
            {
                continue;
            }

            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file.Source, destination, overwrite: false);
            staged.Add(file.Relative);
        }

        return staged;
    }
}
