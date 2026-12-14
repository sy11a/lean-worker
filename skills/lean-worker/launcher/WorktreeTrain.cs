// Spec Z30-Z35 (D32, #321; slice 7): the worktree policy's train — a worktree named by a key, which admits
// one run at a time and is never reset by the launcher. One mechanism for an epic's own worktree and a
// train's shared one: the key (--worktree-key <k>, else the scope the task declares, Z30) names the worktree
// and its branch (both after the key's path-safe form, Launcher.SafeName — the same mapping a run's worktree
// folder carries), matches I1's character rule (OwnerKeys.ValidTrack), and the worktree is created from the
// base on first use (WorktreeRun.CreateAsync, the shape --worktree uses) and reused after.
//
// Z31: the claim. A keyed worktree admits one run at a time: the launch takes a claim — an exclusive flock
// through HeldFile, as I3's track lock takes its — at <parent>/.worktrees/<repo>/.claims/<token>.lock, and a
// second launch on the same key refuses as busy (exit 2) before any worktree mutation. Parallel is between
// keys, never inside one. The claim is released when the run ends (the stream is disposed; the flock dies
// with it).
//
// Z32: a train is declared by its key. Nothing here reads a dependency graph — there is none in the
// launcher; the key is the only thing that groups runs into a train.
//
// Z33: a run in a shared worktree is judged on its own delta. The claim is what makes the shared tree safe
// for that judgement (two workers in one tree would have the gate judge a tree another worker is changing);
// the judgement itself stays the launch's ordinary one: the write scope's before-and-after snapshots
// (WriteScope) tell the run's changes from the dirty tree it started in, and a git-writing run lands its
// commit by compare-and-swap on its launch sha (GitImport).
//
// Z34: a failed task holds the train. The claim file carries the train's state (the key, the worktree, the
// branch, the last run and its status), written while the claim is still held. After a run that did not end
// `success` the next launch on the key refuses until it names that run (--after <run>), which the new run
// records. The launcher never resets a worktree: nothing here deletes, checks out or cleans the tree — a
// reset would throw away the predecessor's work, the train's point.
//
// Z35: one pull request per key unless the repository says `task` (worktree.pullRequest; recorded in the
// claim's state and in the run). The sweep removes a keyed worktree when its branch is merged and no run
// holds its claim — never by age while the train is open; the claim file is the mark the sweep reads, and it
// goes with the worktree it named.

using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace LeanWorker;

internal static partial class WorktreeTrain
{
    /// <summary>
    /// The folder, in the worktree layout of the repository, that holds the keys' claims:
    /// <c>&lt;parent&gt;/.worktrees/&lt;repo&gt;/.claims</c>.
    /// </summary>
    internal const string ClaimsFolder = ".claims";

    /// <summary>
    /// The suffix of a claim file: <c>&lt;token&gt;.lock</c>.
    /// </summary>
    private const string ClaimSuffix = ".lock";

    /// <summary>
    /// Whether <paramref name="key"/> passes the worktree key's character rule: I1's —
    /// <c>&lt;repo&gt;</c> or <c>&lt;repo&gt;/&lt;name&gt;</c>, each part 1 to 64 characters of
    /// <c>[A-Za-z0-9._-]</c> (<see cref="OwnerKeys.ValidTrack"/> is that rule's one reading).
    /// </summary>
    internal static bool ValidKey(string? key) => OwnerKeys.ValidTrack(key);

    /// <summary>
    /// The path-safe form of a key: the one mapping of the key to its worktree folder, its branch and its
    /// claim file (<see cref="Launcher.SafeName"/>; a <c>/</c> in a key becomes a dash, so a key and its
    /// folder-holding twin share one train or refuse — the second launch on the taken branch refuses, exit 2).
    /// </summary>
    internal static string Token(string key) => Launcher.SafeName(key);

    /// <summary>
    /// The claims folder of <paramref name="repoRoot"/>'s worktree layout.
    /// </summary>
    internal static string ClaimsPath(string repoRoot)
    {
        (string parent, string repo) = WorktreeRun.RepoPlace(repoRoot);
        return Path.Combine(parent, WorktreeRun.WorktreesFolder, repo, ClaimsFolder);
    }

    /// <summary>
    /// The claim file of <paramref name="token"/>.
    /// </summary>
    internal static string ClaimPath(string repoRoot, string token) => Path.Combine(ClaimsPath(repoRoot), token + ClaimSuffix);

    /// <summary>
    /// The claim file of the worktree at <paramref name="worktreePath"/> when it is a keyed one (a claim file
    /// stands beside its worktree in the layout, named after the worktree's own folder), else null.
    /// </summary>
    internal static string? ClaimPathIfKeyed(string repoRoot, string worktreePath)
    {
        string token = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath)));
        string claim = ClaimPath(repoRoot, token);
        return File.Exists(claim) ? claim : null;
    }

    /// <summary>
    /// The train's state, carried in its claim file: the key the train is declared by, the worktree and the
    /// branch it named, and the last run on the key with the status it ended in (Z34's hold).
    /// </summary>
    internal sealed record State(string Key, string Worktree, string Branch, string? LastRun, string? LastStatus);

    /// <summary>
    /// Takes the claim of <paramref name="key"/> (Z31): the claims folder is made (a symlinked layout or
    /// claims folder refuses), and the claim file is opened exclusively through <see cref="HeldFile"/> — one
    /// try, no wait: another run's claim is a refusal, not a queue. The caller holds the returned stream for
    /// the whole run and disposes it when the run ends (the claim is released then). A busy key, an
    /// unopenable claim file or a linked folder refuses (exit 2) before any worktree is touched.
    /// </summary>
    internal static async Task<FileStream> TakeAsync(string repoRoot, string key, TimeProvider clock, CancellationToken cancellationToken)
    {
        string token = Token(key);
        _ = token is "." or ".." ? throw new LaunchException($"--worktree-key \"{ContextLine.Escape(key)}\" cannot name a worktree folder") : 0;
        string claims = ClaimsPath(repoRoot);
        foreach (string folder in (string[])[Path.GetDirectoryName(claims)!, claims])
        {
            if (StatusFile.IsLink(folder))
            {
                throw new LaunchException($"{ContextLine.Escape(folder)} is a symbolic link; a worktree claim is not written through one (Z31)");
            }
        }

        _ = Directory.CreateDirectory(claims);
        string claim = ClaimPath(repoRoot, token);
        if (HeldFile.IsOther(claim))
        {
            throw new LaunchException($"{ContextLine.Escape(claim)} is not a regular file with one link; the worktree claim of the key {ContextLine.Escape(key)} is not written to it (Z31)");
        }

        try
        {
            return await HeldFile.OpenAsync(claim, clock, TimeSpan.Zero, "the worktree claim of the key " + ContextLine.Escape(key),
                " (the worktree policy: a keyed worktree admits one run at a time, Z31)", cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            throw new LaunchException($"the worktree key {ContextLine.Escape(key)} is busy: another run holds its claim ({ContextLine.Escape(claim)}); "
                + "a keyed worktree admits one run at a time (Z31; parallel is between keys, never inside one)");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new LaunchException($"the worktree key {ContextLine.Escape(key)} cannot take its claim ({ContextLine.Escape(claim)}): {ContextLine.Escape(ex.Message)} (Z31)");
        }
    }

    /// <summary>
    /// The launch's claim (Z31, the door a launch walks through): the claim is taken and held on
    /// <paramref name="o"/> for the whole run (the gate chain's rounds included), and the failed predecessor's
    /// hold is checked while the claim is fresh (Z34). Both refusals land before any worktree is touched.
    /// </summary>
    internal static async Task ClaimAsync(Options o, string repoRoot, string key, string? after)
    {
        o.TrainClaim = await TakeAsync(repoRoot, key, TimeProvider.System, CancellationToken.None).ConfigureAwait(false);
        RefuseHeldFailure(ReadState(o.TrainClaim, key), key, after);
    }

    /// <summary>
    /// Reads the train's state out of the held claim file: null when the file is empty (a fresh claim). A
    /// claim that does not read as this key's state refuses (exit 2), never guesses.
    /// </summary>
    internal static State? ReadState(FileStream claim, string key)
    {
        ArgumentNullException.ThrowIfNull(claim);
        _ = claim.Seek(0, SeekOrigin.Begin);
        using StreamReader reader = new(claim, Json.Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        string text = reader.ReadToEnd().Trim();
        if (text.Length is 0)
        {
            return null;
        }

        JsonObject? doc = Json.ParseLenient(text) as JsonObject
            ?? throw new LaunchException($"the claim of worktree key {ContextLine.Escape(key)} holds no state object");
        string? held = Json.Str(doc, "key");
        string? worktree = Json.Str(doc, "worktree");
        string? branch = Json.Str(doc, "branch");
        if (held is null || worktree is null || branch is null)
        {
            throw new LaunchException($"the claim of worktree key {ContextLine.Escape(key)} holds no key, worktree or branch");
        }

        _ = held.Equals(key, StringComparison.Ordinal) ? 0 : throw new LaunchException(
            $"the claim names worktree key {ContextLine.Escape(held)}, not {ContextLine.Escape(key)}");
        return new State(held, worktree, branch, Json.Str(doc, "last_run"), Json.Str(doc, "last_status"));
    }

    /// <summary>
    /// Writes the train's state into the held claim file (from its beginning; anything there goes): the last
    /// run on the key and the status it ended in (Z34). The caller holds the claim, so no other launch reads
    /// or writes while this runs.
    /// </summary>
    internal static async Task WriteStateAsync(FileStream claim, State state)
    {
        ArgumentNullException.ThrowIfNull(claim);
        JsonObject doc = new()
        {
            ["key"] = state.Key,
            ["worktree"] = state.Worktree,
            ["branch"] = state.Branch,
            ["last_run"] = state.LastRun,
            ["last_status"] = state.LastStatus,
        };
        _ = claim.Seek(0, SeekOrigin.Begin);
        claim.SetLength(0);
        await claim.WriteAsync(Json.Utf8.GetBytes(doc.ToJsonString() + "\n"), CancellationToken.None).ConfigureAwait(false);
        await claim.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Z34: a failed task holds the train. When <paramref name="state"/>'s last run did not end
    /// <c>success</c>, the launch refuses until <paramref name="after"/> names that run (its run dir, or the
    /// run dir's own name); <paramref name="after"/> naming another run refuses naming both. A claim with no
    /// state, or whose last run ended success, holds nothing.
    /// </summary>
    internal static void RefuseHeldFailure(State? state, string key, string? after)
    {
        if (state?.LastRun is not { Length: > 0 } run || state.LastStatus is "success" or null)
        {
            return;
        }

        string leaf = Path.GetFileName(run);
        if (after is not null && (after.Equals(run, StringComparison.Ordinal) || after.Equals(leaf, StringComparison.Ordinal)))
        {
            return;
        }

        throw after is null
            ? new LaunchException($"the worktree key {ContextLine.Escape(key)} holds the run {ContextLine.Escape(run)} that ended {ContextLine.Escape(state.LastStatus)}; "
                + $"a launch on this key must name it first: --after {leaf} (Z34: a failed task holds the train; the launcher never resets a worktree)")
            : new LaunchException($"--after {ContextLine.Escape(after)} is not the run the worktree key {ContextLine.Escape(key)} holds ({ContextLine.Escape(run)}, "
                + $"ended {ContextLine.Escape(state.LastStatus)}); a launch on this key must name that run: --after {leaf} (Z34)");
    }

    /// <summary>
    /// The scope a task declares (Z30's "the scope the adapter read"): a <c>scope:</c> line's token, or null.
    /// The one parse of the declaration — the forge adapter's read (<see cref="GithubForge"/>) and the
    /// launch's own read of a task's text share it; the worktree policy then holds the token to the key's
    /// character rule (<see cref="ValidKey"/>), and a token that fails it refuses (exit 2).
    /// </summary>
    internal static string? DeclaredScope(string? taskText)
    {
        if (taskText is null)
        {
            return null;
        }

        foreach (string raw in taskText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("scope:", StringComparison.Ordinal) && line["scope:".Length..].Trim() is { Length: > 0 } token && ScopeToken().IsMatch(token))
            {
                return token;
            }
        }

        return null;
    }

    /// <summary>
    /// The token a <c>scope:</c> line may declare (a backlog scope keeps its own shapes): letters, digits,
    /// <c>._-:/</c>, 1 to 64 of them. Whether the token names a worktree key is the key rule's own reading
    /// (<see cref="ValidKey"/>): a colon is a scope's, never a key's.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z0-9._:/-]{1,64}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScopeToken();

    /// <summary>
    /// The keyed worktree of <paramref name="key"/> (Z30): the branch and the folder named after the key's
    /// token, created from the base on first use (<see cref="WorktreeRun.CreateAsync"/>: the name is checked,
    /// the base resolved, nothing created when the branch or the path is taken) and reused after
    /// (<see cref="WorktreeRun.ReuseAsync"/>). What decides is the worktree layout, not the caller: a tree at
    /// <see cref="WorktreeRun.PathFor"/> is reused — after a refusal of one that does not hold the train's own
    /// branch, a keyed worktree is never taken over — and a missing one is created by a first launch, while a
    /// gate round refuses it as gone (the round has nothing to work in). The base is <paramref name="baseRef"/>
    /// when given (--worktree-base), else the repository's <c>worktree.base</c>, else the default branch
    /// (<see cref="WorktreeRun.BaseRefAsync"/>).
    /// </summary>
    internal static async Task<WorktreeRun> WorktreeAsync(string repoRoot, string key, string? baseRef, string setup, bool reuse)
    {
        string token = Token(key);
        string branch = token;
        string resolved = await WorktreeRun.BaseRefAsync(repoRoot, baseRef).ConfigureAwait(false);
        string path = WorktreeRun.PathFor(repoRoot, token);
        if (Directory.Exists(path))
        {
            await RefuseForeignBranchAsync(path, branch).ConfigureAwait(false);
            return await WorktreeRun.ReuseAsync(repoRoot, branch, resolved, token, setup).ConfigureAwait(false);
        }

        if (reuse)
        {
            return await WorktreeRun.ReuseAsync(repoRoot, branch, resolved, token, setup).ConfigureAwait(false);
        }

        return await WorktreeRun.CreateAsync(repoRoot, branch, resolved, token, setup).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a worktree that holds another branch than the train's: the tree the key names is the train's,
    /// and a launch never continues someone else's branch in it. A detached or unreadable HEAD refuses too.
    /// </summary>
    private static async Task RefuseForeignBranchAsync(string path, string branch)
    {
        Git.Result? head = await Git.RunResultAsync(path, "symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false);
        string? current = head is { ExitCode: 0 } ? head.Stdout.Trim() : null;
        _ = current?.Equals(branch, StringComparison.Ordinal) is true ? 0 : throw new LaunchException(
            $"the worktree {ContextLine.Escape(path)} holds {(current is null ? "no branch (a detached HEAD)" : $"branch {ContextLine.Escape(current)}")}, "
            + $"not the train's branch {ContextLine.Escape(branch)}; a keyed worktree is never taken over (Z30, Z31)");
    }

    /// <summary>
    /// Whether a run holds the claim at <paramref name="claimPath"/> right now: an exclusive open of the file
    /// is refused while a holder keeps it, and an entry that cannot be opened at all (a link, a folder,
    /// unreadable) counts as held — the sweep never removes a train it cannot vouch for. A missing file is a
    /// free claim.
    /// </summary>
    internal static bool ClaimHeld(string claimPath)
    {
        if (!File.Exists(claimPath))
        {
            return false;
        }

        try
        {
            using FileStream probe = new(claimPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether the claim at <paramref name="claimPath"/> holds a run that did not end <c>success</c> (Z34's
    /// hold, the sweep's reading of the state the launch wrote): a <c>last_run</c> with a
    /// <c>last_status</c> that is neither <c>success</c> nor absent. The claim's key is not checked — the
    /// sweep knows the worktree, not the key it was declared by. A claim that does not read as state holds
    /// (refuse-closed: the sweep never removes a train it cannot vouch for); one that cannot be opened right
    /// now (another run's flock) holds nothing here — the claim-held check decides that tree.
    /// </summary>
    internal static bool HoldsFailedRun(string claimPath)
    {
        string text;
        try
        {
            using FileStream probe = new(claimPath, FileMode.Open, FileAccess.Read, FileShare.None);
            using StreamReader reader = new(probe, Json.Utf8, detectEncodingFromByteOrderMarks: false);
            text = reader.ReadToEnd().Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (text.Length is 0)
        {
            return false;
        }

        try
        {
            return Json.ParseLenient(text) is not JsonObject doc
                || (Json.Str(doc, "last_run") is { Length: > 0 } && Json.Str(doc, "last_status") is not ("success" or null));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// Removes the claim file of the worktree at <paramref name="worktreePath"/> — the train's bookkeeping
    /// goes with the worktree the sweep removed (Z35). Best effort: a file that cannot be deleted stays, and
    /// the next use of the key starts from what it holds.
    /// </summary>
    internal static void RemoveClaim(string repoRoot, string worktreePath)
    {
        string? claim = ClaimPathIfKeyed(repoRoot, worktreePath);
        if (claim is null)
        {
            return;
        }

        try
        {
            File.Delete(claim);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The claim stays; the sweep reports the worktree as removed either way.
        }
    }
}
