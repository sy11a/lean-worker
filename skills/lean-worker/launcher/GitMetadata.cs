// The git metadata a run shares with the repository it works in: the config and the hooks of the
// common git dir, and the worktree's own config. A worker can change them (core.fsmonitor,
// core.hooksPath, a hook of its own) and every git call after that — the launcher's own and the
// operator's next session's — runs what it wrote. The write-scope snapshot is git-status based and
// never sees them, so they are watched here: hashed before the worker and after it.
//
// The shared config of the common git dir is watched by its entries, not as a whole file (issue
// #200): it is the one watched file the worktrees of a repository share, so the ordinary git calls
// of a sibling worktree (a push -u, a worktree add or remove, a branch delete) change it while this
// run's worker did not. The entries are read by git's own parser, never by a parser of the
// launcher's: before the worker and after it, the launcher snapshots the file with `git config
// --file <path> --list --show-origin --no-includes -z` and hashes the entries the watch covers
// (WatchedConfigEntry); a config git refuses fails the watch closed. What is watched is every
// entry outside the per-branch sections of branches other than the run's own: those are the ones
// the worktree's later git calls run or read, and the only ones another worktree's ordinary calls
// write are the per-branch sections of branches that are not this run's.
//
// The two passes watch the same paths on purpose. The git dirs are resolved once, before the
// worker runs (git itself resolves them), and the after pass reads exactly those paths: a worker
// that redirected the worktree to a copy of the git dir it made (the commondir, the gitdir file)
// cannot make the after pass read the copy — the redirect is a watched file itself, and the copy
// is never looked at. The shared config's snapshot is the one read of the after pass that runs
// git, and it runs pinned to the dirs resolved before the worker (Git.Pin) with `--file` naming
// the resolved path, so the call reads the file the launcher chose and nothing the worker wrote
// since can move it. The redirect files of the common git dir are watched as well: git reads
// "$GIT_DIR/commondir" in every git dir, a main ".git" included, so a worker that wrote one there
// pointed the calls that read the repository at a copy of it.
//
// The ".git" of the working tree itself is watched as well: the file that points a linked worktree
// at the git dir it belongs to, or the directory of the main worktree. A worker that rewrote it
// (a "gitdir:" pointer to a git dir of its own) is caught by the file's own content, and the git
// dir it named is never looked at.

using System.Globalization;
using System.Text;

namespace LeanWorker;

/// <summary>
/// The hashes of the git metadata of a working tree: the common git dir's config (by its entries,
/// issue #200), the global git config files (by their entries, issue #121c), every file under its hooks (by
/// name, so an added or a removed hook counts), the
/// attributes file, the per-worktree config and the files that redirect a worktree (or a whole
/// repository) to the git dir it belongs to. The directories are the ones git itself resolved before
/// the worker ran, never a string-built ".git".
/// </summary>
internal static class GitMetadata
{
    /// <summary>
    /// The git dirs of a working tree and the branch its HEAD names, as git resolved them: the
    /// common git dir (the repository's own ".git"), the working tree's own git dir (the same one,
    /// or the per-worktree one under "worktrees/"), and the branch HEAD is on. The branch is null
    /// when HEAD is detached or git could not say: the shared config's watch then exempts no
    /// per-branch entry at all — every <c>branch.*</c> entry is watched, because there is no
    /// branch whose section a sibling's ordinary calls could be told apart from what this run's
    /// worker wrote (issue #200). The own git dir is null when git did not resolve one.
    /// </summary>
    internal sealed record Dirs(string Common, string? Own, string? Branch = null);

    /// <summary>
    /// The git dirs of a working tree, resolved by git itself: the common git dir and the working
    /// tree's own git dir, both absolute. Null when git cannot be run or the directory is not a git
    /// working tree. Resolved once, before the worker runs: after the worker, git would resolve the
    /// dirs the worker rewrote, and the after pass would hash the copy the worker made.
    /// </summary>
    public static async Task<Dirs?> ResolveAsync(string dir)
    {
        Git.Result? common = await Git.RunResultAsync(dir, "rev-parse", "--git-common-dir").ConfigureAwait(false);
        if (common is null || common.ExitCode is not 0)
        {
            return null;
        }

        Git.Result? own = await Git.RunResultAsync(dir, "rev-parse", "--git-dir").ConfigureAwait(false);
        string? ownDir = own is { ExitCode: 0 } ? Resolve(dir, own.Stdout) : null;
        // The branch HEAD names: the run's own branch for the shared config's watch (issue #200).
        // It is resolved here, before the worker, and the after pass reads it off the same record,
        // so a worker that moved HEAD (a checkout, a detach) does not move the exemption line
        // mid-run. The full ref is asked for and "refs/heads/" is stripped from it, instead of
        // git's "--short": when a ref of another kind (a tag) already bears the branch's name, the
        // short form comes back as "heads/<branch>", which would compare as foreign and exempt the
        // own branch's section.
        Git.Result? branch = await Git.RunResultAsync(dir, "symbolic-ref", "HEAD").ConfigureAwait(false);
        string? branchName = branch is { ExitCode: 0 } ? ShortBranch(branch.Stdout) : null;
        return new Dirs(Resolve(dir, common.Stdout), ownDir, branchName is { Length: > 0 } name ? name : null);
    }

    /// <summary>
    /// The branch a full symbolic ref names: the "refs/heads/" prefix of "refs/heads/&lt;branch&gt;"
    /// is stripped; anything else git printed is kept as it is, so the comparison with a branch
    /// section's subsection stays exact. A detached HEAD never reaches here (symbolic-ref fails).
    /// </summary>
    private static string ShortBranch(string printed)
    {
        string full = printed.Trim();
        return full.StartsWith("refs/heads/", StringComparison.Ordinal) ? full["refs/heads/".Length..] : full;
    }

    /// <summary>
    /// The symlinks under the git allow-list folders a v2 tool-shell sandbox may write (<see cref="FloorV2.GitWritableFolders"/>:
    /// the own git dir's <c>logs</c>, the common git dir's <c>logs</c> and <c>objects</c>), the folders themselves
    /// included, labelled like the watched files. Git outside the sandbox follows such a link when it writes a reflog line
    /// or a loose object, so it would write outside the repository. No git call; links are never followed. An entry that
    /// cannot be examined is reported too (the launcher cannot tell). Linux only (empty elsewhere).
    /// </summary>
    public static List<string> SymlinksUnder(Dirs dirs, string labelBase)
    {
        ArgumentNullException.ThrowIfNull(dirs);
        ArgumentNullException.ThrowIfNull(labelBase);
        List<string> found = [];
        if (!OperatingSystem.IsLinux())
        {
            return found;
        }

        List<string> roots = [];
        foreach (string dir in new[] { dirs.Own, dirs.Common }.OfType<string>().Distinct(StringComparer.Ordinal))
        {
            roots.AddRange(FloorV2.GitWritableFolders.Select(f => Path.Combine(dir, f)));
        }

        Stack<string> pending = new(roots.Distinct(StringComparer.Ordinal));
        while (pending.Count > 0)
        {
            string path = pending.Pop();
            EntryType? type;
            try
            {
                type = NativeMethods.EntryOf(path)?.Type;
            }
            catch (IOException)
            {
                found.Add(Label(path, labelBase) + " (cannot be examined)");
                continue;
            }

            if (type is EntryType.Symlink)
            {
                found.Add(Label(path, labelBase));
            }
            else if (type is EntryType.Directory)
            {
                try
                {
                    foreach (string child in Directory.EnumerateFileSystemEntries(path))
                    {
                        pending.Push(child);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    found.Add(Label(path, labelBase) + " (cannot be listed)");
                }
            }
        }

        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>
    /// The hashes of the watched files: the label of every file → its state. Every read names a
    /// path git resolved before the worker ran; the one git call of the pass — the shared config's
    /// snapshot (<see cref="SnapshotCommonConfigAsync"/>, issue #200) — is pinned to those dirs.
    /// Null when the pass could not be made at all (an I/O error reading the tree, or any other
    /// error while hashing it).
    /// </summary>
    public static async Task<Dictionary<string, string>?> HashAsync(Dirs dirs, string labelBase, string topLevel)
    {
        try
        {
            return await HashFilesAsync(dirs, labelBase, topLevel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            // Every error of the hash is a finding, not a crash: the launcher cannot tell whether
            // the run changed the metadata, and that is what it has to report (issue #114).
            return null;
        }
    }

    /// <summary>
    /// The watched files of the two git dirs: the config, the attributes file and the per-worktree
    /// config of the common git dir; the global git config files (#121c,
    /// <see cref="GlobalConfigs"/>); the per-worktree config and the two files that redirect a
    /// worktree to the git dir it belongs to in the working tree's own git dir; every file under
    /// the hooks of the common git dir. The ".git" of the working tree itself is watched too: the
    /// file (or the directory) that says which git dir the working tree belongs to. The common git
    /// dir's config is watched by its entries, not as a whole file (<see
    /// cref="SnapshotCommonConfigAsync"/>: it is the one watched file the worktrees of a repository
    /// share, issue #200).
    /// </summary>
    private static async Task<Dictionary<string, string>> HashFilesAsync(Dirs dirs, string labelBase, string topLevel)
    {
        // The pin of the shared config's snapshot: the git dirs and the work tree as they were
        // resolved before the worker ran. The own git dir is named when git resolved one; the
        // common dir stands in when it did not, because `git config --file` reads the file its
        // option names and needs no repository — the pinned git dir and work tree are hints that
        // keep the call from discovering one of the worker's making.
        Git.Pin pin = new(dirs.Own ?? dirs.Common, topLevel, dirs.Common);
        Dictionary<string, string> files = new(StringComparer.Ordinal);
        string common = dirs.Common;
        await SnapshotCommonConfigAsync(files, Path.Combine(common, "config"), labelBase, dirs.Branch, pin).ConfigureAwait(false);
        // The global git config the working tree's git calls read as well (issue #121c): ~/.gitconfig and
        // $XDG_CONFIG_HOME/git/config (the default ~/.config/git/config when the variable is unset), each watched
        // by its entries with the same snapshot the shared config gets — the same call, the same entry filter,
        // the same refusal markers — so the labels and the unverified path are the ones the rest of the watch
        // uses. A file that is not there is not watched: one that appears during the run is a change the two
        // passes see. GIT_CONFIG_GLOBAL (an explicit override naming one file instead of these) is not watched.
        foreach (string global in GlobalConfigs())
        {
            await SnapshotCommonConfigAsync(files, global, labelBase, dirs.Branch, pin).ConfigureAwait(false);
        }

        // The attributes file of the common git dir: it names the filters a checkout runs.
        await AddFileAsync(files, Path.Combine(common, "info", "attributes"), labelBase).ConfigureAwait(false);
        // The per-worktree config of the common git dir (the main worktree's own config).
        await AddFileAsync(files, Path.Combine(common, "config.worktree"), labelBase).ConfigureAwait(false);
        // The two files that redirect a call to the common git dir: git reads "$GIT_DIR/commondir"
        // in every git dir, a main ".git" included, so a worker that wrote one there pointed the
        // calls that read the repository at a copy of it. The redirect itself is the finding — the
        // copy is never hashed.
        await AddFileAsync(files, Path.Combine(common, "commondir"), labelBase).ConfigureAwait(false);
        await AddFileAsync(files, Path.Combine(common, "gitdir"), labelBase).ConfigureAwait(false);
        // The ".git" of the working tree: the file that redirects a linked worktree to the git dir
        // it belongs to (its content is watched), or the directory of the main worktree.
        await AddDotGitAsync(files, Path.Combine(topLevel, ".git"), labelBase).ConfigureAwait(false);
        if (dirs.Own is { } own)
        {
            // The per-worktree config of the working tree's own git dir.
            await AddFileAsync(files, Path.Combine(own, "config.worktree"), labelBase).ConfigureAwait(false);
            // The two files that redirect a worktree to the git dir it belongs to: a worker that
            // rewrote them pointed the worktree at a copy of its own, and that rewrite is the
            // finding — the copy is never hashed.
            await AddFileAsync(files, Path.Combine(own, "commondir"), labelBase).ConfigureAwait(false);
            await AddFileAsync(files, Path.Combine(own, "gitdir"), labelBase).ConfigureAwait(false);
        }

        await AddHooksAsync(files, Path.Combine(common, "hooks"), labelBase).ConfigureAwait(false);
        return files;
    }

    /// <summary>
    /// One git config watched by its entries instead of as a whole file (issue #200): the common
    /// git dir's config — the one watched file that every worktree of the repository shares, whose
    /// ordinary sibling calls change it while this run's worker did not (#200) — and the global
    /// config files the working tree's git calls read as well (issue #121c,
    /// <see cref="GlobalConfigs"/>). The state recorded here is the hash of
    /// the entries git reads from the file that this run's watch covers
    /// (<see cref="WatchedSnapshotAsync"/> with <see cref="WatchedConfigEntry"/>): a change that
    /// only touches the per-branch entries of branches other than the run's own
    /// (<paramref name="ownBranch"/>, the branch HEAD of the worktree as git resolved it before the
    /// worker) leaves it unchanged, and every other change of the file moves it. The file's mode is
    /// not part of the watch, because git never executes its config. A link is hashed as the link
    /// it is (following it would read a file the worker controls, as with the hooks); a file that
    /// cannot be read, and a config git refuses to parse, is recorded by a marker that differs from
    /// every hash and from a file that is not there at all — so a file unreadable in both passes
    /// over the same state is unverified, never silently clean (#121c).
    /// </summary>
    private static async Task SnapshotCommonConfigAsync(Dictionary<string, string> files, string path, string labelBase, string? ownBranch, Git.Pin pin)
    {
        if (!File.Exists(path) && LinkTarget(path) is null)
        {
            return;
        }

        if (LinkHash(path) is { } link)
        {
            files[Label(path, labelBase)] = link;
            return;
        }

        files[Label(path, labelBase)] = await WatchedSnapshotAsync(path, ownBranch, pin).ConfigureAwait(false);
    }

    /// <summary>
    /// The global git config files (issue #121c): <c>~/.gitconfig</c> and the git config of
    /// <c>$XDG_CONFIG_HOME</c> (its default <c>~/.config</c> when the variable is unset or empty).
    /// Empty when HOME is not told: nothing is watched then, as before this watch. Windows keeps
    /// the same rule over <c>HOME</c>, which git does not use there — the global watch is unset
    /// rather than guessed.
    /// </summary>
    private static IEnumerable<string> GlobalConfigs()
    {
        string? home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home))
        {
            yield break;
        }

        yield return Path.Combine(home, ".gitconfig");
        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        yield return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "git", "config");
    }

    /// <summary>
    /// The state of the watched entries of a git config file: the hash of the entries git reads
    /// from it that this run's watch covers (<see cref="WatchedConfigEntry"/>), or a marker when
    /// they could not be told. The entries are read by git's own parser, never by a parser of the
    /// launcher's (<c>git config --file &lt;path&gt; --list --show-origin --no-includes -z</c>;
    /// issue #200: git's config grammar out-parsed every hand reader twice, and git refusing a
    /// malformed file is the fail-closed answer). The call runs pinned to the git dirs resolved
    /// before the worker and under the no-worker environment of every launcher git call
    /// (<see cref="Git.Pin"/>: the global and the system config are switched off in the
    /// environment, and no worker environment can reach the call), and <c>--file</c> names the
    /// path that was resolved before the worker, so a worker that rewrote the redirect files cannot
    /// move the read: the pinned git dir and work tree are hints only, since <c>--file</c> needs no
    /// repository at all. <c>--no-includes</c> keeps the parse file-local: an
    /// <c>[include] path = ...</c> entry is itself a watched entry, and the file it names is never
    /// read here.
    ///
    /// A config git refuses (a malformed file makes the call exit non-zero) fails the watch
    /// closed: the state is a marker that names the parse error and a state the file itself
    /// carries, which differs from every hash and from the state of any other file — so a file
    /// that was readable in one pass and refused in the other is a finding, a file whose refusal
    /// replaced a different one moves the marker, and a file that stays refused over an unchanged
    /// read is reported as unverified, never silently clean. The same holds when git could not run
    /// at all or did not finish in time.
    /// </summary>
    private static async Task<string> WatchedSnapshotAsync(string path, string? ownBranch, Git.Pin pin)
    {
        Git.Result? result = await Git.RunPinnedResultAsync(pin,
            "config", "--file", path, "--list", "--show-origin", "--no-includes", "-z").ConfigureAwait(false);
        if (result is null)
        {
            return await RefusedAsync(path, "git config did not run").ConfigureAwait(false);
        }

        if (result.ExitCode is not 0)
        {
            string error = result.Stderr.Trim();
            return await RefusedAsync(path, error.Length > 0
                ? error
                : "git config exited " + result.ExitCode.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        List<(string Origin, string Key, string? Value)> entries;
        try
        {
            entries = ParseEntries(result.Stdout);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return await RefusedAsync(path, "unreadable -z output: " + ex.Message).ConfigureAwait(false);
        }

        StringBuilder watched = new();
        foreach ((string origin, string key, string? value) in entries)
        {
            if (!WatchedConfigEntry(origin, key, ownBranch, path))
            {
                continue;
            }

            // The watched text mirrors git's records: a valueless key (git's "true") carries no
            // line feed, an empty value (key =) one with nothing after it — the two must not
            // collapse into one state.
            _ = watched.Append(origin).Append('\n').Append(key);
            if (value is { } text)
            {
                _ = watched.Append('\n').Append(text);
            }

            _ = watched.Append('\0');
        }

        return FileHash.OfText(watched.ToString());
    }

    /// <summary>
    /// The records of a <c>git config --list --show-origin -z</c> output, in the order git printed
    /// them — the file's own order, and with <c>--no-includes</c> every record came from the file.
    /// Each record is <c>origin NUL key [LF value] NUL</c>: the origin ends with a NUL, the line
    /// feed separates the key from the value, and a key without a value carries no line feed at
    /// all — that is a null <c>Value</c> here, distinct from an empty one (a bare <c>key =</c>
    /// prints a line feed with nothing after it, and git reads the two differently, "true" against
    /// "") — captured as the fixture of run 20261207-215454-ls5, <c>z-fixture.txt</c>. The output
    /// therefore splits on NUL into alternating origin and key/value segments, and the NUL of the
    /// last record leaves one empty segment at the end of the split. The value may hold line feeds
    /// of its own (git reads a quoted value across a continuation), so a key/value segment splits
    /// at its first line feed only. An empty origin or key, or a split that does not end on its
    /// last NUL, is output the launcher cannot parse: the caller refuses the snapshot over it,
    /// which is a finding, never a clean watch.
    /// </summary>
    private static List<(string Origin, string Key, string? Value)> ParseEntries(string z)
    {
        string[] segments = z.Split('\0');
        if (segments.Length % 2 is not 1 || segments[^1].Length is not 0)
        {
            throw new FormatException("an output that does not end with its last record's NUL");
        }

        List<(string Origin, string Key, string? Value)> entries = [];
        for (int i = 0; i + 1 < segments.Length; i += 2)
        {
            string origin = segments[i];
            string pair = segments[i + 1];
            if (origin.Length is 0)
            {
                throw new FormatException("a record without its origin field");
            }

            int value = pair.IndexOf('\n', StringComparison.Ordinal);
            if (pair.Length is 0 || value is 0)
            {
                throw new FormatException("a record without its key field");
            }

            entries.Add(value < 0
                ? (origin, pair, null) // a key without a value: no line feed after it
                : (origin, pair[..value], pair[(value + 1)..]));
        }

        return entries;
    }

    /// <summary>
    /// Whether an entry of the config snapshot is one this run's watch covers (issue #200).
    /// Everything is, except a <c>branch.&lt;x&gt;.*</c> entry that the watched file itself carries
    /// for a branch that is not the run's own (<paramref name="ownBranch"/>): those are the only
    /// entries another worktree's ordinary git calls write, and none of them runs a program or
    /// redirects a git call that does not name that one branch — branch.&lt;x&gt;.remote and
    /// .merge only name the upstream of that one branch, its rebase and description only how pull
    /// reconciles it — which is why exempting them closes the false alarm without opening one.
    /// The subsection is everything between the <c>branch.</c> prefix and the last dot of the key
    /// (a branch name may hold dots; the variable name is the last dot-separated part), and git
    /// prints it as written — case-sensitive, unlike the section and variable names it lowercases.
    /// An entry with no subsection (a bare <c>[branch]</c> section's, e.g. branch.autoSetupMerge)
    /// is watched: its keys set behaviour, and no ordinary call of another worktree writes them.
    /// When the run has no own branch (a detached HEAD, or git could not say one) no entry is
    /// exempt: every per-branch entry is watched, because there is no branch whose section could be
    /// told apart from what this run's worker wrote. The run's own branch's entries stay watched:
    /// its <c>remote</c> and <c>pushRemote</c> are the ones a worker could point at its own
    /// receiver to redirect the push the orchestrator makes when the run ends. An entry whose
    /// origin is not the watched file (<paramref name="path"/>, as <c>--show-origin</c> prints it,
    /// the path the call was given) is watched: it did not come from the file the pass was pointed
    /// at, so the launcher cannot vouch for it.
    /// </summary>
    internal static bool WatchedConfigEntry(string origin, string key, string? ownBranch, string path)
    {
        if (!origin.Equals("file:" + path, StringComparison.Ordinal))
        {
            return true;
        }

        if (!key.StartsWith("branch.", StringComparison.Ordinal))
        {
            return true;
        }

        int variable = key.LastIndexOf('.');
        if (variable < "branch.".Length)
        {
            return true; // no subsection: a bare [branch] section's entry
        }

        string sub = key["branch.".Length..variable];
        return ownBranch is null || sub.Equals(ownBranch, StringComparison.Ordinal);
    }

    /// <summary>
    /// The state of a config whose entries could not be told: the marker of an unreadable file (it
    /// differs from every hash and from a file that is not there), then the reason — the parse
    /// error git printed, or why the call produced no output — and a state the file itself
    /// carries, so two passes over a file that did not change agree on the marker and a pass over
    /// a file that changed does not. When the file's own bytes can be read, that state is their
    /// hash with the reason's: a readable-but-refused config is hashed by its content, not by its
    /// size, mtime and mode, which a rewrite of it can keep. When even the bytes cannot be read,
    /// it is the metadata <see cref="FileHash.Unreadable"/> keeps — or the bare marker, when even
    /// that cannot be told.
    /// A run whose entries are refused in either pass is never silently clean: a differing state
    /// is a git-tamper finding, and an agreeing state is reported as unverified.
    /// </summary>
    private static async Task<string> RefusedAsync(string path, string reason)
    {
        string refused = "git-config refused: " + EvidenceBlock.OneLine(reason);
        try
        {
            byte[] content = await File.ReadAllBytesAsync(path, CancellationToken.None).ConfigureAwait(false);
            byte[] why = Encoding.UTF8.GetBytes(refused);
            byte[] both = new byte[why.Length + 1 + content.Length];
            Buffer.BlockCopy(why, 0, both, 0, why.Length);
            both[why.Length] = 0;
            Buffer.BlockCopy(content, 0, both, why.Length + 1, content.Length);
            return $"{FileHash.Marker}|{FileHash.OfBytes(both)}|{refused}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            string unreadable = FileHash.Unreadable(path);
            return unreadable.Length is 1 ? unreadable : $"{unreadable}|{refused}";
        }
    }

    /// <summary>
    /// The state of the ".git" of the working tree, added to the map under its label: the content
    /// of the file when it is a file (the "gitdir:" pointer of a linked worktree), the marker of a
    /// directory when it is one (the main worktree), the marker of a link when it is one. A ".git"
    /// that is not there at all is not watched: it was not there before the worker either, and a
    /// file that appears where there was none is a change the two passes see.
    /// </summary>
    private static async Task AddDotGitAsync(Dictionary<string, string> files, string path, string labelBase)
    {
        string? link = LinkTarget(path);
        if (link is not null)
        {
            files[Label(path, labelBase)] = FileHash.OfLink(link);
            return;
        }

        if (Directory.Exists(path))
        {
            files[Label(path, labelBase)] = DirectoryMarker;
            return;
        }

        if (!File.Exists(path))
        {
            return;
        }

        files[Label(path, labelBase)] = await FileHash.OfAsync(path, withMode: true).ConfigureAwait(false);
    }

    /// <summary>
    /// The marker of a ".git" that is a directory: it differs from every hash, so a ".git" that
    /// became a file (or the other way round) counts as a change.
    /// </summary>
    private const string DirectoryMarker = "dir";

    /// <summary>
    /// The hash of a watched file, added to the map under its label. A file that is not there is
    /// not watched at all (it was not there before the worker either).
    /// </summary>
    private static async Task AddFileAsync(Dictionary<string, string> files, string path, string labelBase)
    {
        if (!File.Exists(path) && LinkTarget(path) is null)
        {
            return;
        }

        files[Label(path, labelBase)] = LinkHash(path) ?? await FileHash.OfAsync(path, withMode: true).ConfigureAwait(false);
    }

    /// <summary>
    /// The hashes of the hooks: every file under the hooks directory, by name, so an added or a
    /// removed hook counts. A hooks directory that is a link is hashed as the link it is: following
    /// it would hash the files of a directory the worker made, and the link itself is the finding.
    /// </summary>
    private static async Task AddHooksAsync(Dictionary<string, string> files, string hooksDir, string labelBase)
    {
        string? link = LinkTarget(hooksDir);
        if (link is not null)
        {
            files[Label(hooksDir, labelBase)] = FileHash.OfLink(link);
            return;
        }

        foreach (string file in FilesUnder(hooksDir))
        {
            files[Label(file, labelBase)] = LinkHash(file) ?? await FileHash.OfAsync(file, withMode: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The hash of a watched file that is a link: the target of the link it is (a hook that is a
    /// link runs what it points at). Null for a file that is not a link: its callers hash its
    /// content with its mode instead (an exec bit added to a hook counts); a file that cannot be
    /// read is recorded by the marker of <see cref="FileHash"/>, so it differs from every hash and
    /// from a file that is not there at all.
    /// </summary>
    private static string? LinkHash(string path)
    {
        string? link = LinkTarget(path);
        return link is null ? null : FileHash.OfLink(link);
    }

    /// <summary>
    /// The files under a directory: every file of it and of every folder below it, in ordinal
    /// order. A link is never followed: it is listed as the link it is, and the launcher hashes the
    /// link, not the files behind it. A directory the launcher cannot read is listed as itself, so
    /// its hash says that it could not be read.
    /// </summary>
    private static List<string> FilesUnder(string dir)
    {
        List<string> files = [];
        Collect(dir, files, 0);
        return files;
    }

    /// <summary>
    /// The files of a directory and of the folders below it. The depth is bounded: a directory
    /// that holds itself is not walked forever.
    /// </summary>
    private static void Collect(string dir, List<string> files, int depth)
    {
        if (depth > 16)
        {
            return;
        }

        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(dir);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            // The folder cannot be listed: it is listed as itself, so its hash says that it could
            // not be read. Any error counts, not only the I/O ones.
            files.Add(dir);
            return;
        }

        foreach (string entry in entries.Order(StringComparer.Ordinal))
        {
            if (LinkTarget(entry) is not null)
            {
                files.Add(entry);
                continue;
            }

            if (Directory.Exists(entry))
            {
                Collect(entry, files, depth + 1);
                continue;
            }

            files.Add(entry);
        }
    }

    /// <summary>
    /// The target of a link, or null when the path is not a link. A path that cannot be examined
    /// is not a link: it is hashed as the file it is, and the hash says that it could not be read.
    /// </summary>
    private static string? LinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// The directory git printed, resolved against the directory the call ran in: git prints it
    /// relative to that directory (".git" for the tree itself) or absolute.
    /// </summary>
    private static string Resolve(string dir, string printed)
    {
        string path = printed.Trim();
        try
        {
            return Path.GetFullPath(Path.Combine(dir, path));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return path;
        }
    }

    /// <summary>
    /// The label of a watched file: its path relative to the repository that owns the git dir
    /// (".git/config"), so the report says which file it is and not where the repository lives. A
    /// file outside that repository keeps its own path.
    /// </summary>
    private static string Label(string path, string labelBase)
    {
        if (labelBase.Length is 0)
        {
            return path;
        }

        try
        {
            string relative = Path.GetRelativePath(Path.GetFullPath(labelBase), Path.GetFullPath(path)).Replace('\\', '/');
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative) ? path : relative;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not StackOverflowException)
        {
            return path;
        }
    }
}
