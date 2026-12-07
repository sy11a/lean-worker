// #234: the import of the private git dir copy (SandboxPaths.GitCopy) a git-writing profile's worker git wrote
// (FloorV2.SandboxPrefix's GIT_DIR/GIT_WORK_TREE/GIT_OBJECT_DIRECTORY/GIT_ALTERNATE_OBJECT_DIRECTORIES). The plan is
// resolved at launch, before the worker runs (PlanAsync: the copy made, the git dirs git itself resolved for the pin,
// the branch HEAD names and its launch-time sha), and carried out after the run (ImportAsync, called through V2Client
// by LaunchRun between the git-metadata pass and the changed-files pass, and only when the metadata watch found no
// tampering):
//   1. the copy's refs/heads/<branch> (loose, or in its packed-refs) is read; absent, or still the launch-time sha,
//      means the worker committed nothing and nothing is imported;
//   2. the sha must be 40 lowercase hex digits, must resolve to a commit with the copy's objects beside the real ones
//      (pinned git, GIT_OBJECT_DIRECTORY/GIT_ALTERNATE_OBJECT_DIRECTORIES set for the read), and its tree (ls-tree -r)
//      must hold no gitlink (mode 160000): a staged gitlink is the N2 route (git outside the sandbox recurses into a
//      nested repository), so a commit carrying one is refused, noted, and nothing is imported;
//   3. the copy's objects are copied into the real common dir: loose objects under two hex digits (38 more) and
//      pack-<40 hex>.(pack|idx|rev|bitmap|promisor|mtimes) under objects/pack, each a regular file (never a link),
//      each name exact — anything else in the copy refuses the import. A destination that exists is kept
//      (content-addressed);
//   4. the real branch must still be at its launch-time sha (a branch that moved during the run refuses: the worker's
//      commit would drop someone else's), and then `git update-ref refs/heads/<branch> <sha> <launch sha>` lands the
//      commit — pinned (Git.Pin: the git dir, the work tree and the common dir resolved before the worker; the safe
//      options: no hooks, no fsmonitor, no submodule recursion; the global and system config off), so the reflog it
//      writes runs nothing and reads nothing of the worker's.
// The real git dir stays read-only to the sandbox the whole time; the import never touches config, hooks, HEAD, the
// index or any other ref of it. Every check failure is a note (the run is not failed by it), never a throw.
// The index of the copy is deliberately not imported: a crafted index could stage a gitlink (N2), and the launch's
// submodule refusal cannot vouch for what the worker staged; a commit's tree is checked instead, which the import can
// read before it lands anything.

namespace LeanWorker;

internal static partial class GitImport
{
    /// <summary>
    /// The names of a pack's side files the object copy takes.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^pack-[0-9a-f]{40}\\.(?:pack|idx|rev|bitmap|promisor|mtimes)$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex PackFile();

    /// <summary>
    /// A loose object's relative path: two hex digits, then 38 more.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{2}/[0-9a-f]{38}$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex LooseObject();

    /// <summary>
    /// A ref value: 40 lowercase hex digits.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{40}$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex Sha();

    /// <summary>
    /// The import of one run: the pin and the common dir resolved before the worker, the branch HEAD named, the
    /// branch's launch-time sha (empty when the branch was unborn) and the copy's folder.
    /// </summary>
    internal sealed record Plan(Git.Pin Pin, string Common, string Branch, string BaseSha, string CopyDir);

    /// <summary>
    /// The plan of a git-writing run (FloorV2.GitWritable): the copy made (<see cref="FloorV2.CreateGitCopy"/>; null
    /// when there is nothing to copy — no real git dir or a branchless HEAD, and the sandbox then runs no git-copy
    /// mode), the git dirs git itself resolved for the pin (null: the launch is refused, the copy could not be
    /// imported), the branch and its launch-time sha (empty when unborn). A failure refuses (exit 2).
    /// </summary>
    internal static async Task<Plan?> PlanAsync(SandboxPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FloorV2.GitCopySource? source = FloorV2.CreateGitCopy(paths);
        if (source is not { } made)
        {
            return null;
        }

        GitMetadata.Dirs? dirs = await GitMetadata.ResolveAsync(paths.Worktree).ConfigureAwait(false);
        if (dirs is not { } resolved)
        {
            throw new LaunchException($"the private git dir copy of {ContextLine.Escape(paths.Worktree)} was made, but git cannot resolve its git dirs, so the copy could not be imported after the run (#234)");
        }

        string pinDir = resolved.Own ?? resolved.Common;
        string? sha = await Git.RunAsync(paths.Worktree, "rev-parse", "--verify", $"refs/heads/{made.Branch}^{{commit}}").ConfigureAwait(false);
        return new Plan(new Git.Pin(pinDir, Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Worktree)), resolved.Common),
            resolved.Common, made.Branch, sha?.Trim() ?? string.Empty, Path.GetFullPath(paths.GitCopy));
    }

    /// <summary>
    /// Imports the copy of <paramref name="plan"/> into the real repository after the run (this file's header); the
    /// notes carry what was imported and why nothing was. Never throws.
    /// </summary>
    internal static async Task ImportAsync(Plan plan, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(notes);
        string? sha = await CopyRefAsync(plan).ConfigureAwait(false);
        if (sha is null || string.Equals(sha, plan.BaseSha, StringComparison.Ordinal))
        {
            return;
        }

        if (!await LandsCommitAsync(plan, sha, notes).ConfigureAwait(false))
        {
            return;
        }

        await LandAsync(plan, sha, notes).ConfigureAwait(false);
    }

    /// <summary>
    /// Steps 1-3 of the header: the copy's branch ref read and its commit checked (a real 40-hex sha that resolves with
    /// the copy's objects and carries no gitlink in its tree); the copy's objects copied into the real ones. True when
    /// the commit may be landed; false (with the note) when nothing is. The ref's absence is no note (a worker that
    /// committed nothing); every other refusal is.
    /// </summary>
    private static async Task<bool> LandsCommitAsync(Plan plan, string sha, List<string> notes)
    {
        if (!Sha().IsMatch(sha))
        {
            notes.Add($"git-copy: the copy's refs/heads/{plan.Branch} holds {ContextLine.Escape(sha)}, not a commit sha, so nothing is imported (#234)");
            return false;
        }

        Dictionary<string, string> readObjects = new(StringComparer.Ordinal)
        {
            ["GIT_OBJECT_DIRECTORY"] = Path.Combine(plan.CopyDir, "objects"),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = Path.Combine(plan.Common, "objects"),
        };
        Git.Result? verify = await Git.RunPinnedResultAsync(plan.Pin, readObjects, "rev-parse", "--verify", "--quiet", sha + "^{commit}").ConfigureAwait(false);
        if (verify is null || verify.ExitCode is not 0)
        {
            notes.Add($"git-copy: the copy's commit {sha} does not resolve with the copy's objects beside the real ones, so nothing is imported (#234)");
            return false;
        }

        Git.Result? tree = await Git.RunPinnedResultAsync(plan.Pin, readObjects, "ls-tree", "-r", "-z", sha).ConfigureAwait(false);
        if (tree is null || tree.ExitCode is not 0)
        {
            notes.Add($"git-copy: the tree of the copy's commit {sha} cannot be listed, so nothing is imported (#234)");
            return false;
        }

        if (tree.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(entry => entry.StartsWith("160000 ", StringComparison.Ordinal)))
        {
            notes.Add($"git-copy: the commit {sha} stages a gitlink (a nested repository), so nothing is imported (N2, #234)");
            return false;
        }

        return await CopyObjectsAsync(plan, notes).ConfigureAwait(false);
    }

    /// <summary>
    /// Step 4 of the header: the real branch still at its launch-time sha, then the copy's commit landed on it with a
    /// pinned <c>update-ref</c> (the old sha as the expected one). A refusal is a note.
    /// </summary>
    private static async Task LandAsync(Plan plan, string sha, List<string> notes)
    {
        Git.Result? moved = await Git.RunPinnedResultAsync(plan.Pin, "rev-parse", "--verify", "--quiet", "refs/heads/" + plan.Branch + "^{commit}").ConfigureAwait(false);
        string current = moved is { ExitCode: 0 } ? moved.Stdout.Trim() : string.Empty;
        if (!string.Equals(current, plan.BaseSha, StringComparison.Ordinal))
        {
            notes.Add($"git-copy: refs/heads/{plan.Branch} is at {(current.Length is 0 ? "no commit" : current)}, not the launch-time {plan.BaseSha}, so the copy's commit {sha} is not landed (#234)");
            return;
        }

        Git.Result? update = await Git.RunPinnedResultAsync(plan.Pin, "update-ref", $"refs/heads/{plan.Branch}", sha, plan.BaseSha).ConfigureAwait(false);
        if (update is null || update.ExitCode is not 0)
        {
            notes.Add($"git-copy: the copy's commit {sha} could not be landed on refs/heads/{plan.Branch}: {ContextLine.Escape(update?.Stderr.Trim() ?? "git failed")} (#234)");
            return;
        }

        notes.Add($"git-copy: the worker's commit {sha} is landed on refs/heads/{plan.Branch} (imported from the private git dir copy, #234)");
    }

    /// <summary>
    /// The branch ref of the copy: its loose file, else its line in the copy's packed-refs; null when neither has it.
    /// A loose entry that exists but is not a regular file (a link, a folder) reads as the empty string, which the
    /// caller notes as an unusable ref.
    /// </summary>
    private static async Task<string?> CopyRefAsync(Plan plan)
    {
        string loose = Path.Combine(plan.CopyDir, "refs", "heads", plan.Branch);
        (EntryType Type, uint Links)? entry = EntryOf(loose);
        if (entry is { Type: EntryType.Regular })
        {
            return (await File.ReadAllTextAsync(loose, CancellationToken.None).ConfigureAwait(false)).Trim();
        }

        if (entry is not null)
        {
            return string.Empty;
        }

        string packed = Path.Combine(plan.CopyDir, "packed-refs");
        if (EntryOf(packed) is not { Type: EntryType.Regular })
        {
            return null;
        }

        foreach (string line in await File.ReadAllLinesAsync(packed, CancellationToken.None).ConfigureAwait(false))
        {
            int space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && string.Equals(line[(space + 1)..].Trim(), "refs/heads/" + plan.Branch, StringComparison.Ordinal))
            {
                return line[..space].Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Copies the copy's objects into the real ones (this file's header, step 3); true when every object is in, false
    /// (with the note) when the import refuses: an entry of the copy's objects that is neither a loose object nor a
    /// pack file, or one that is not a regular file.
    /// </summary>
    private static async Task<bool> CopyObjectsAsync(Plan plan, List<string> notes)
    {
        string from = Path.Combine(plan.CopyDir, "objects");
        string to = Path.Combine(plan.Common, "objects");
        List<string> files = [];
        foreach (string dir in (string[])[from, Path.Combine(from, "pack")])
        {
            string? problem = ListObjects(dir, files);
            if (problem is not null)
            {
                notes.Add($"git-copy: {problem} Nothing is imported (#234)");
                return false;
            }
        }

        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(from, file).Replace('\\', '/');
            bool loose = LooseObject().IsMatch(relative);
            bool pack = relative.StartsWith("pack/", StringComparison.Ordinal) && PackFile().IsMatch(Path.GetFileName(relative));
            if ((!loose && !pack) || EntryOf(file)?.Type is not EntryType.Regular)
            {
                notes.Add($"git-copy: {ContextLine.Escape(relative)} in the copy's objects is not a loose object or pack file the import takes, or is not a regular file; nothing is imported (#234)");
                return false;
            }

            await CopyObjectAsync(Path.Combine(to, relative), file).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// The regular files of <paramref name="dir"/> appended to <paramref name="files"/>; null when listed, else why
    /// not (the folder missing is no entries at all).
    /// </summary>
    private static string? ListObjects(string dir, List<string> files)
    {
        switch (EntryOf(dir)?.Type)
        {
            case null:
                return null;
            case EntryType.Directory:
                break;
            default:
                return $"{ContextLine.Escape(dir)} is not a folder";
        }

        try
        {
            files.AddRange(Directory.EnumerateFiles(dir, "*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.None,
                IgnoreInaccessible = false,
            }).Order(StringComparer.Ordinal));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{ContextLine.Escape(dir)} cannot be listed: {ContextLine.Escape(ex.Message)}";
        }
    }

    /// <summary>
    /// Copies one object file to <paramref name="target"/> when it is not there yet (objects are content-addressed).
    /// The target is created exclusively, never through a link.
    /// </summary>
    private static async Task CopyObjectAsync(string target, string file)
    {
        if (EntryOf(target) is not null)
        {
            return;
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        FileStream source = File.Open(file, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan });
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sourceDisposal = source.ConfigureAwait(false);
        FileStream destination = File.Open(target, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write });
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable destinationDisposal = destination.ConfigureAwait(false);
        await source.CopyToAsync(destination, CancellationToken.None).ConfigureAwait(false);
    }

    private static (EntryType Type, uint Links)? EntryOf(string path)
    {
        try { return NativeMethods.EntryOf(path); }
        catch (Exception ex) when (ex is IOException or NativeCallException) { return (EntryType.Other, 0); }
    }
}
