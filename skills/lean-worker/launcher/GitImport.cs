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
//      nested repository), so a commit carrying one is refused;
//   3. the copy's objects are accepted through a staging folder (SandboxPaths.GitImportStage, made by the launcher
//      and deleted after the import; nothing reaches the real store before it is accepted): every entry under
//      objects/ is listed and copied there first, then verified, then moved into the real common dir —
//      a loose object <2 hex>/<38 hex> is inflated (zlib) and accepted only when the SHA-1 of
//      `<type> <size>\0<content>` is its name (git's own rule for loose objects, objects are content-addressed);
//      a pack pack-<40 hex>.pack is accepted only by git — `git index-pack --strict --fsck-objects` over the staged
//      copy (pinned env per Git.Pin, GIT_CONFIG_NOSYSTEM, a launcher-made temp git dir with the real objects as
//      alternates), only when the pack's name is the checksum git just verified, with the .idx git wrote beside it
//      taken instead of the worker's own; a .rev is accepted only beside its own accepted pack and only when its
//      trailing checksum is the SHA-1 of its content and the pack checksum it carries is that pack's; .mtimes,
//      .promisor and .bitmap and any other entry — a subfolder included — refuse the import; every rejected or
//      superseded staged file is deleted with the staging folder, so nothing unverified reaches the real store;
//   4. the real branch must still be at its launch-time sha (a branch that moved during the run refuses: the worker's
//      commit would drop someone else's), and then `git update-ref refs/heads/<branch> <sha> <launch sha>` lands the
//      commit — pinned (Git.Pin: the git dir, the work tree and the common dir resolved before the worker; the safe
//      options: no hooks, no fsmonitor, no submodule recursion; the global and system config off), so the reflog it
//      writes runs nothing and reads nothing of the worker's.
// The real git dir stays read-only to the sandbox the whole time; the import never touches config, hooks, HEAD, the
// index or any other ref of it. Every refusal is a note AND fails the run (round 2: the worker's report may name a
// commit that did not land, so the run must not stay a success — LaunchRun turns a non-null verdict into the error
// the session's end would have given it); ImportAsync itself never throws, it returns the why.
// The index of the copy is deliberately not imported: a crafted index could stage a gitlink (N2), and the launch's
// submodule refusal cannot vouch for what the worker staged; a commit's tree is checked instead, which the import can
// read before it lands anything.

namespace LeanWorker;

internal static partial class GitImport
{
    /// <summary>
    /// The names of a pack's side files the object copy takes. A <c>.mtimes</c> (cruft-pack metadata), a
    /// <c>.promisor</c> (a partial clone's pack, its objects may be missing until fetched) or a <c>.bitmap</c> (a
    /// reachability index a worker could craft) is not here: any of them refuses the import. The <c>.idx</c> the
    /// worker's git wrote is listed only so it can be refused when its pack is not in the copy; it is never
    /// imported — the import takes the index git itself writes over the staged pack.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^pack-[0-9a-f]{40}\\.(?:pack|idx|rev)$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex PackFile();

    /// <summary>
    /// A loose object's folder under the copy's objects: two hex digits.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{2}$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex LooseFolder();

    /// <summary>
    /// A loose object's file name: 38 more hex digits (its folder holds the first two).
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{38}$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex LooseFile();

    /// <summary>
    /// A ref value: 40 lowercase hex digits.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{40}$", System.Text.RegularExpressions.RegexOptions.None, 200)]
    private static partial System.Text.RegularExpressions.Regex Sha();

    /// <summary>
    /// The bytes git writes at the end of a pack file, an .idx, a .rev or a .mtimes: the SHA-1 of the content before
    /// them (an .idx carries, just before its own checksum, the checksum of the pack it belongs to).
    /// </summary>
    private const int TrailerBytes = 20;

    /// <summary>
    /// The import of one run: the pin and the common dir resolved before the worker, the branch HEAD named, the
    /// branch's launch-time sha (empty when the branch was unborn), the copy's folder and the import's staging
    /// folder (under the run dir, <see cref="SandboxPaths.GitImportStage"/>).
    /// </summary>
    internal sealed record Plan(Git.Pin Pin, string Common, string Branch, string BaseSha, string CopyDir, string Stage);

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
            resolved.Common, made.Branch, sha?.Trim() ?? string.Empty, Path.GetFullPath(paths.GitCopy), Path.GetFullPath(paths.GitImportStage));
    }

    /// <summary>
    /// Imports the copy of <paramref name="plan"/> into the real repository after the run (this file's header); the
    /// notes carry what was imported and why nothing was. Returns null when nothing is wrong (nothing to import, or
    /// the commit landed) and the refusal why otherwise — the caller fails the run with it. Never throws.
    /// </summary>
    internal static async Task<string?> ImportAsync(Plan plan, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(notes);
        string? sha = await CopyRefAsync(plan).ConfigureAwait(false);
        if (sha is null || string.Equals(sha, plan.BaseSha, StringComparison.Ordinal))
        {
            return null;
        }

        return await LandsCommitAsync(plan, sha, notes).ConfigureAwait(false)
            ?? await LandAsync(plan, sha, notes).ConfigureAwait(false);
    }

    /// <summary>
    /// Steps 1-3 of the header: the copy's branch ref read and its commit checked (a real 40-hex sha that resolves with
    /// the copy's objects and carries no gitlink in its tree); the copy's objects accepted into the real ones
    /// (<see cref="CopyObjectsAsync"/>: staged, verified, moved). Null when
    /// the commit may be landed; the refusal why (with the note) when nothing is. The ref's absence is no refusal (a
    /// worker that committed nothing) — <see cref="ImportAsync"/> returns before this.
    /// </summary>
    private static async Task<string?> LandsCommitAsync(Plan plan, string sha, List<string> notes)
    {
        if (!Sha().IsMatch(sha))
        {
            string why = $"the copy's refs/heads/{plan.Branch} holds {ContextLine.Escape(sha)}, not a commit sha";
            notes.Add($"git-copy: {why}; nothing is imported (#234)");
            return why;
        }

        Dictionary<string, string> readObjects = new(StringComparer.Ordinal)
        {
            ["GIT_OBJECT_DIRECTORY"] = Path.Combine(plan.CopyDir, "objects"),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = Path.Combine(plan.Common, "objects"),
        };
        Git.Result? verify = await Git.RunPinnedResultAsync(plan.Pin, readObjects, "rev-parse", "--verify", "--quiet", sha + "^{commit}").ConfigureAwait(false);
        if (verify is null || verify.ExitCode is not 0)
        {
            string why = $"the copy's commit {sha} does not resolve with the copy's objects beside the real ones";
            notes.Add($"git-copy: {why}, so nothing is imported (#234)");
            return why;
        }

        Git.Result? tree = await Git.RunPinnedResultAsync(plan.Pin, readObjects, "ls-tree", "-r", "-z", sha).ConfigureAwait(false);
        if (tree is null || tree.ExitCode is not 0)
        {
            string why = $"the tree of the copy's commit {sha} cannot be listed";
            notes.Add($"git-copy: {why}, so nothing is imported (#234)");
            return why;
        }

        if (tree.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(entry => entry.StartsWith("160000 ", StringComparison.Ordinal)))
        {
            string why = $"the commit {sha} stages a gitlink (a nested repository)";
            notes.Add($"git-copy: {why}, so nothing is imported (N2, #234)");
            return why;
        }

        return await CopyObjectsAsync(plan, notes).ConfigureAwait(false);
    }

    /// <summary>
    /// Step 4 of the header: the real branch still at its launch-time sha, then the copy's commit landed on it with a
    /// pinned <c>update-ref</c> (the old sha as the expected one). Null when landed; the refusal why (with the note)
    /// otherwise.
    /// </summary>
    private static async Task<string?> LandAsync(Plan plan, string sha, List<string> notes)
    {
        Git.Result? moved = await Git.RunPinnedResultAsync(plan.Pin, "rev-parse", "--verify", "--quiet", "refs/heads/" + plan.Branch + "^{commit}").ConfigureAwait(false);
        string current = moved is { ExitCode: 0 } ? moved.Stdout.Trim() : string.Empty;
        if (!string.Equals(current, plan.BaseSha, StringComparison.Ordinal))
        {
            string why = $"refs/heads/{plan.Branch} is at {(current.Length is 0 ? "no commit" : current)}, not the launch-time {plan.BaseSha}";
            notes.Add($"git-copy: {why}, so the copy's commit {sha} is not landed (#234)");
            return why;
        }

        Git.Result? update = await Git.RunPinnedResultAsync(plan.Pin, "update-ref", $"refs/heads/{plan.Branch}", sha, plan.BaseSha).ConfigureAwait(false);
        if (update is null || update.ExitCode is not 0)
        {
            string why = $"the copy's commit {sha} could not be landed on refs/heads/{plan.Branch}: {ContextLine.Escape(update?.Stderr.Trim() ?? "git failed")}";
            notes.Add($"git-copy: {why} (#234)");
            return why;
        }

        notes.Add($"git-copy: the worker's commit {sha} is landed on refs/heads/{plan.Branch} (imported from the private git dir copy, #234)");
        return null;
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
    /// Accepts the copy's objects into the real ones (this file's header, step 3) through the staging folder: the
    /// copy's objects are listed (<see cref="ListObjects"/>), staged there (<see cref="StageAllAsync"/>), verified
    /// there, and only then moved into the real common dir — loose objects by content (<see cref="AcceptLooseAsync"/>),
    /// the packs by git itself (<see cref="AcceptPacksAsync"/>), a .rev only beside its own accepted pack
    /// (<see cref="AcceptSidesAsync"/>). Null when every accepted object is in; the refusal why (with the note) when
    /// the import refuses: an entry of the copy's objects that is not a loose object or a pack file the import takes
    /// (a subfolder included, round 2), one that is not a regular file, a loose object whose inflated content does
    /// not hash to its name, a pack git does not accept or whose name is not the checksum git verified, an .idx
    /// whose pack is not in the copy, or a .rev that fails its checks. The staging folder is deleted afterwards,
    /// every rejected or superseded staged file with it: nothing unverified reaches the real store.
    /// </summary>
    private static async Task<string?> CopyObjectsAsync(Plan plan, List<string> notes)
    {
        string from = Path.Combine(plan.CopyDir, "objects");
        string to = Path.Combine(plan.Common, "objects");
        string stage = Path.Combine(plan.Stage, "objects");
        List<string> loose = [];
        List<string> packs = [];
        List<string> packSides = [];
        string? listed = ListObjects(from, loose, packs, packSides);
        if (listed is not null)
        {
            notes.Add($"git-copy: {listed} Nothing is imported (#234)");
            return listed;
        }

        try
        {
            string? why = await StageAllAsync(from, stage, loose, packs, packSides, notes).ConfigureAwait(false);
            if (why is not null)
            {
                return why;
            }

            // The rest of the import verifies and moves the staged bytes, never the copy's originals.
            loose = StagedOf(from, stage, loose);
            packs = StagedOf(from, stage, packs);
            packSides = StagedOf(from, stage, packSides);
            why = await AcceptLooseAsync(stage, to, loose, notes).ConfigureAwait(false);
            if (why is not null)
            {
                return why;
            }

            (why, Dictionary<string, byte[]> trailers) = await AcceptPacksAsync(plan, stage, to, packs, notes).ConfigureAwait(false);
            return why ?? await AcceptSidesAsync(to, packs, packSides, trailers, notes).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                Directory.Delete(plan.Stage, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"git-copy: the staging folder {ContextLine.Escape(plan.Stage)} could not be deleted: {ContextLine.Escape(ex.Message)} (#234)");
            }
        }
    }

    /// <summary>
    /// <paramref name="files"/> (paths in the copy) mapped to their staged copies (same relative path under
    /// <paramref name="stage"/>): the import verifies and moves the staged bytes, so what is verified is what was
    /// copied, and nothing reaches the real store before it is.
    /// </summary>
    private static List<string> StagedOf(string from, string stage, List<string> files) =>
        [.. files.Select(f => Path.Combine(stage, Path.GetRelativePath(from, f)))];

    /// <summary>
    /// Notes the refusal and returns it: the caller's verdict that nothing is imported (and, round 2, that the run
    /// fails with it).
    /// </summary>
    private static string Refused(string why, List<string> notes)
    {
        notes.Add($"git-copy: {why} Nothing is imported (#234)");
        return why;
    }

    /// <summary>
    /// Stages every listed file (its relative path preserved: <c>&lt;2 hex&gt;/&lt;38 hex&gt;</c>, <c>pack/&lt;name&gt;</c>)
    /// inside <paramref name="stage"/>, plain copies made by the launcher — the verification reads the staged bytes,
    /// so what is verified is what was copied, and nothing reaches the real store before it is. Null when staged;
    /// the refusal why otherwise.
    /// </summary>
    private static async Task<string?> StageAllAsync(string from, string stage, List<string> loose, List<string> packs, List<string> packSides, List<string> notes)
    {
        try
        {
            foreach (string file in loose.Concat(packs).Concat(packSides))
            {
                string target = Path.Combine(stage, Path.GetRelativePath(from, file));
                _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                FileStream source = File.Open(file, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan });
                await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sourceDisposal = source.ConfigureAwait(false);
                FileStream destination = File.Open(target, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write });
                await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable destinationDisposal = destination.ConfigureAwait(false);
                await source.CopyToAsync(destination, CancellationToken.None).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refused($"the copy's objects cannot be staged for the import: {ContextLine.Escape(ex.Message)}", notes);
        }
    }

    /// <summary>
    /// The staged loose objects, verified by content: each is inflated (git's zlib wrap) and accepted only when the
    /// SHA-1 of its <c>&lt;type&gt; &lt;size&gt;\0&lt;content&gt;</c> is its name (its folder's two digits before its
    /// file's 38) — git's own rule for a loose object, so a renamed or edited one refuses. Accepted objects are moved
    /// into the real store (<see cref="MoveIntoStore"/>), nothing written there before the check passes. Null when
    /// all are in; the refusal why otherwise.
    /// </summary>
    private static async Task<string?> AcceptLooseAsync(string stage, string to, List<string> loose, List<string> notes)
    {
        foreach (string file in loose)
        {
            string relative = RelativeOf(stage, file);
            (byte[]? sha1, string? problem) = await LooseObjectSha1Async(file).ConfigureAwait(false);
            if (problem is not null)
            {
                return Refused(problem, notes);
            }

            string name = relative.Remove(relative.IndexOf('/', StringComparison.Ordinal), 1);
            if (!ToHex(sha1!).Equals(name, StringComparison.Ordinal))
            {
                return Refused($"{relative} is not the object its name hashes to, so the copy's loose objects are not what git wrote", notes);
            }

            if (MoveIntoStore(Path.Combine(to, relative), file) is { } moveProblem)
            {
                return Refused(moveProblem, notes);
            }
        }

        return null;
    }

    /// <summary>
    /// The SHA-1 of a loose object's content: the file is inflated (zlib, as git wraps loose objects), its header
    /// parsed (<c>&lt;type&gt; &lt;size&gt;\0</c>, the type one of blob, tree, commit, tag) and the header and the
    /// declared content bytes hashed; the stream must hold exactly that content (git's zlib checksum is checked by
    /// the reader itself). The SHA-1, or why the file is not a loose object (corrupt zlib, a header that does not
    /// parse, a size that does not hold).
    /// </summary>
    private static async Task<(byte[]? Sha1, string? Problem)> LooseObjectSha1Async(string file)
    {
        try
        {
            using System.Security.Cryptography.IncrementalHash sha1 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
            FileStream source = File.Open(file, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan });
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable sourceDisposal = source.ConfigureAwait(false);
            System.IO.Compression.ZLibStream zlib = new(source, System.IO.Compression.CompressionMode.Decompress);
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable zlibDisposal = zlib.ConfigureAwait(false);
            byte[] head = new byte[64];
            int header;
            for (header = 0; header < head.Length; header++)
            {
                int one = await zlib.ReadAsync(head.AsMemory(header, 1), CancellationToken.None).ConfigureAwait(false);
                if (one is 0)
                {
                    return (null, $"{ContextLine.Escape(file)} holds no git object header (the stream ended before a NUL byte)");
                }

                if (head[header] is 0)
                {
                    break;
                }
            }

            if (header is 0 || header >= head.Length)
            {
                return (null, $"{ContextLine.Escape(file)} holds no git object header (no type and size before a NUL byte)");
            }

            string headerText = System.Text.Encoding.ASCII.GetString(head, 0, header);
            int space = headerText.IndexOf(' ', StringComparison.Ordinal);
            if (space <= 0 || !ulong.TryParse(headerText[(space + 1)..], System.Globalization.CultureInfo.InvariantCulture, out ulong size)
                || headerText[..space] is not ("blob" or "tree" or "commit" or "tag"))
            {
                return (null, $"{ContextLine.Escape(file)} holds {ContextLine.Escape(headerText)}, which is no git object header");
            }

            sha1.AppendData(head, 0, header + 1);
            byte[] buffer = new byte[64 * 1024];
            ulong content = 0;
            int read;
            while ((read = await zlib.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            {
                if (content + (ulong)read > size)
                {
                    return (null, $"{ContextLine.Escape(file)} holds more than its declared {size.ToString(System.Globalization.CultureInfo.InvariantCulture)} bytes of content");
                }

                sha1.AppendData(buffer, 0, read);
                content += (ulong)read;
            }

            return content == size
                ? (sha1.GetHashAndReset(), null)
                : (null, $"{ContextLine.Escape(file)} holds {content.ToString(System.Globalization.CultureInfo.InvariantCulture)} content bytes, not its declared {size.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return (null, $"{ContextLine.Escape(file)} is not a loose object git could inflate: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// The staged packs, accepted only by git: each runs <c>git index-pack --strict --fsck-objects</c> over its
    /// staged copy (pinned env per <see cref="Git.Pin"/>: the safe options, the global and system config off,
    /// <c>GIT_CONFIG_NOSYSTEM</c>), in a launcher-made temp git dir under the staging folder that carries the real
    /// objects dir as its alternate — so fsck resolves cross-pack links, and nothing of the real store is written.
    /// A pack git refuses (corrupt, a broken link, a thin pack's unresolved deltas, fsck anomalies) refuses the
    /// import. On success the pack's name must be the pack checksum git just verified (its trailing 20 bytes), and
    /// the .idx git wrote beside the staged pack must be there; the worker's own .idx is never taken — git's own is.
    /// The accepted pack and git's .idx are moved into the real store (<see cref="MoveIntoStore"/>), the pack's
    /// checksum kept in the returned trailers (by the 40 hex digits of its name) for the .rev check. Null when
    /// all are in; the refusal why otherwise.
    /// </summary>
    private static async Task<(string? Why, Dictionary<string, byte[]> Trailers)> AcceptPacksAsync(Plan plan, string stage, string to, List<string> packs, List<string> notes)
    {
        Dictionary<string, byte[]> trailers = new(StringComparer.Ordinal);
        if (packs.Count is 0)
        {
            return (null, trailers);
        }

        (string? made, Git.Pin pin, Dictionary<string, string> environment) = await TempGitDirAsync(plan).ConfigureAwait(false);
        if (made is not null)
        {
            return (Refused(made, notes), trailers);
        }

        foreach (string pack in packs)
        {
            (string? why, byte[]? trailer) = await AcceptOnePackAsync(pin, environment, stage, to, pack).ConfigureAwait(false);
            if (why is not null)
            {
                return (Refused(why, notes), trailers);
            }

            trailers[Path.GetFileName(pack)[5..45]] = trailer!;
        }

        return (null, trailers);
    }

    /// <summary>
    /// The import's temp git dir (under the staging folder): a folder git takes for a repository (a HEAD, a config,
    /// objects, refs) whose objects dir is a scratch one and the real objects dir its alternate — <c>index-pack</c>
    /// resolves cross-pack links against the real store and writes nothing into it. The call runs pinned
    /// (<see cref="Git.Pin"/> renamed to the temp dir; the common dir in the environment the temp one, so no shared
    /// file of the real git dir is read). Null why when it is made; the why otherwise.
    /// </summary>
    private static async Task<(string? Why, Git.Pin Pin, Dictionary<string, string> Environment)> TempGitDirAsync(Plan plan)
    {
        string gitDir = Path.Combine(plan.Stage, "index");
        try
        {
            _ = Directory.CreateDirectory(Path.Combine(gitDir, "objects"));
            _ = Directory.CreateDirectory(Path.Combine(gitDir, "refs", "heads"));
            await File.WriteAllTextAsync(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/main\n", CancellationToken.None).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(gitDir, "config"), "[core]\n\trepositoryformatversion = 0\n", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"the import's temp git dir {ContextLine.Escape(gitDir)} cannot be made: {ContextLine.Escape(ex.Message)}", plan.Pin, []);
        }

        return (null, plan.Pin with { GitDir = gitDir }, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_OBJECT_DIRECTORY"] = Path.Combine(gitDir, "objects"),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = Path.Combine(plan.Common, "objects"),
            ["GIT_COMMON_DIR"] = gitDir,
        });
    }

    /// <summary>
    /// One staged pack: <c>git index-pack --strict --fsck-objects</c> over the staged copy (pinned env:
    /// <paramref name="environment"/>), then the pack's name must be the checksum git just verified (its trailing 20
    /// bytes), git's .idx must stand beside the staged pack, and the pack and that .idx move into the real store
    /// (<see cref="MoveIntoStore"/>; the worker's own .idx is never taken — git's own is). Null why with the pack's
    /// checksum (for the .rev check) when accepted; the why otherwise.
    /// </summary>
    private static async Task<(string? Why, byte[]? Trailer)> AcceptOnePackAsync(Git.Pin pin, Dictionary<string, string> environment, string stage, string to, string pack)
    {
        string name = Path.GetFileName(pack);
        string staged = Path.Combine(stage, "pack", name);
        Git.Result? result = await Git.RunPinnedResultAsync(pin, environment, "index-pack", "--strict", "--fsck-objects", staged).ConfigureAwait(false);
        if (result is null || result.ExitCode is not 0)
        {
            string stderr = result?.Stderr.Trim() ?? string.Empty;
            return result is null
                ? ($"{name} is not accepted by git: git did not run, so the pack cannot be verified", null)
                : ($"{name} is not accepted by git (index-pack --strict --fsck-objects): {ContextLine.Escape(stderr.Length > 0 ? stderr : "git failed")}", null);
        }

        (byte[]? trailer, string? problem) = await PackTrailerAsync(staged).ConfigureAwait(false);
        if (problem is not null)
        {
            return (problem, null);
        }

        if (!ToHex(trailer!).Equals(name[5..45], StringComparison.Ordinal))
        {
            return ($"{name} does not carry the checksum git verified ({ToHex(trailer!)}), so its name is not its content", null);
        }

        string idx = Path.Combine(stage, "pack", name[..^".pack".Length] + ".idx");
        if (EntryOf(idx)?.Type is not EntryType.Regular)
        {
            return ($"{name} was accepted by git, but git wrote no {Path.GetFileName(idx)} beside it, so the pack cannot be imported", null);
        }

        string? moveProblem = MoveIntoStore(Path.Combine(to, "pack", name), staged)
            ?? MoveIntoStore(Path.Combine(to, "pack", Path.GetFileName(idx)), idx);
        return moveProblem is null ? (null, trailer) : (moveProblem, null);
    }

    /// <summary>
    /// The staged pack-side files: an .idx the worker's git wrote is never imported (git's own, written over the
    /// staged pack, lands instead), but one whose pack is not in the copy refuses — an .idx alone can map any object
    /// name to any content. A .rev is accepted only beside its own accepted pack and only when its trailing checksum
    /// is the SHA-1 of its content and the pack checksum it carries is that pack's
    /// (<see cref="RevMatchesAsync"/>), then moved into the real store. Null when all are in; the refusal why
    /// otherwise.
    /// </summary>
    private static async Task<string?> AcceptSidesAsync(string to, List<string> packs, List<string> packSides, Dictionary<string, byte[]> trailers, List<string> notes)
    {
        HashSet<string> packNames = [.. packs.Select(p => Path.GetFileName(p) ?? string.Empty)];
        foreach (string file in packSides)
        {
            string name = Path.GetFileName(file);
            if (!packNames.Contains(name[..^4] + ".pack"))
            {
                return Refused($"{name} names no pack in the copy, so it cannot be checked against its pack", notes);
            }

            if (name.EndsWith(".idx", StringComparison.Ordinal))
            {
                continue;
            }

            if (!trailers.TryGetValue(name[5..45], out byte[]? packTrailer))
            {
                return Refused($"{name} names a pack that was not accepted, so it cannot be checked against it", notes);
            }

            (bool ok, string? problem) = await RevMatchesAsync(file, packTrailer).ConfigureAwait(false);
            if (problem is not null)
            {
                return Refused(problem, notes);
            }

            if (!ok)
            {
                return Refused($"{name} does not match its pack (its trailer is not the SHA-1 of its content, or the pack checksum it carries is not the pack's), so it is not taken", notes);
            }

            if (MoveIntoStore(Path.Combine(to, "pack", name), file) is { } moveProblem)
            {
                return Refused(moveProblem, notes);
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a staged .rev belongs to its accepted pack: its trailing 20 bytes are the SHA-1 of the content before
    /// them, and the 20 bytes before those are the pack's own checksum (the trailer layout an .idx has). True when
    /// it matches; the why otherwise.
    /// </summary>
    private static async Task<(bool Ok, string? Problem)> RevMatchesAsync(string file, byte[] packTrailer)
    {
        try
        {
            FileStream stream = File.Open(file, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan });
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable streamDisposal = stream.ConfigureAwait(false);
            long length = stream.Length;
            if (length < TrailerBytes * 2)
            {
                return (false, $"{ContextLine.Escape(file)} is shorter than git's two checksum trailers");
            }

            using System.Security.Cryptography.IncrementalHash sha1 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
            long hashed = 0;
            byte[] buffer = new byte[64 * 1024];
            while (hashed + buffer.Length <= length - (TrailerBytes * 2))
            {
                int read = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (read is 0)
                {
                    return (false, $"{ContextLine.Escape(file)} ended before its checksum trailers");
                }

                sha1.AppendData(buffer, 0, read);
                hashed += read;
            }

            byte[] rest = new byte[length - hashed];
            for (int at = 0; at < rest.Length;)
            {
                int read = await stream.ReadAsync(rest.AsMemory(at), CancellationToken.None).ConfigureAwait(false);
                if (read is 0)
                {
                    return (false, $"{ContextLine.Escape(file)} ended before its checksum trailers");
                }

                at += read;
            }

            sha1.AppendData(rest, 0, rest.Length - TrailerBytes);
            byte[] before = rest[^(TrailerBytes * 2)..^TrailerBytes];
            bool ok = sha1.GetHashAndReset().AsSpan().SequenceEqual(rest.AsSpan(^TrailerBytes))
                && before.AsSpan().SequenceEqual(packTrailer);
            return ok ? (true, null) : (false, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"{ContextLine.Escape(file)} cannot be read: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// The trailing 20 bytes of <paramref name="file"/> — git's checksum trailer of a pack, which
    /// <c>index-pack</c> has just verified hashes the pack's content. The bytes, or why they cannot be read.
    /// </summary>
    private static async Task<(byte[]? Trailer, string? Problem)> PackTrailerAsync(string file)
    {
        try
        {
            FileStream stream = File.Open(file, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Options = FileOptions.SequentialScan });
            await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable streamDisposal = stream.ConfigureAwait(false);
            if (stream.Length < TrailerBytes)
            {
                return (null, $"{ContextLine.Escape(file)} is shorter than git's {TrailerBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)}-byte checksum trailer");
            }

            _ = stream.Seek(-TrailerBytes, SeekOrigin.End);
            byte[] trailer = new byte[TrailerBytes];
            for (int at = 0; at < TrailerBytes;)
            {
                int read = await stream.ReadAsync(trailer.AsMemory(at), CancellationToken.None).ConfigureAwait(false);
                if (read is 0)
                {
                    return (null, $"{ContextLine.Escape(file)} ends before its checksum trailer");
                }

                at += read;
            }

            return (trailer, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"{ContextLine.Escape(file)} cannot be read: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// Moves a verified staged file into the real store (content-addressed: a destination that is already there is
    /// kept, and the staged copy dies with the staging folder). The parent is created here when missing, as git does
    /// for loose objects; it is a folder the launcher or git made, never a link followed. Null when moved (or kept);
    /// the why otherwise.
    /// </summary>
    private static string? MoveIntoStore(string target, string staged)
    {
        try
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (EntryOf(target)?.Type is not null)
            {
                return null;
            }

            File.Move(staged, target);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{ContextLine.Escape(staged)} cannot be moved into the real store: {ContextLine.Escape(ex.Message)}";
        }
    }

    /// <summary>
    /// <paramref name="bytes"/> as lowercase hex (a SHA-1 as the 40 digits of an object's name).
    /// </summary>
    private static string ToHex(byte[] bytes)
    {
        System.Text.StringBuilder sb = new(bytes.Length * 2, bytes.Length * 2);
        foreach (byte b in bytes)
        {
            _ = sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>
    /// The copy's object files by kind — loose (<c>&lt;2 hex&gt;/&lt;38 hex&gt;</c>), packs
    /// (<c>pack/&lt;name&gt;.pack</c>) and the pack's other side files (<c>pack/&lt;name&gt;.(idx|rev)</c>) —
    /// every entry under <c>objects/</c> examined (the loose folders <c>&lt;2 hex&gt;</c> included, round 2; previously
    /// only <c>objects/</c> and <c>objects/pack</c> themselves were listed, so a normal commit's loose objects were
    /// never imported at all). Null when listed; the refusal why otherwise: an entry of another name or type, a
    /// subfolder where only files belong, or a folder that cannot be listed. The root's absence is no entries at all.
    /// </summary>
    private static string? ListObjects(string from, List<string> loose, List<string> packs, List<string> packSides)
    {
        switch (EntryOf(from)?.Type)
        {
            case null:
                return null;
            case EntryType.Directory:
                break;
            default:
                return $"{ContextLine.Escape(from)} is not a folder";
        }

        try
        {
            foreach (string entry in OrderedEntries(from))
            {
                string relative = RelativeOf(from, entry);
                if (EntryOf(entry)?.Type is not EntryType.Directory)
                {
                    return $"{relative} is a file directly under the copy's objects, which the import does not take";
                }

                string? inner;
                if (relative is "pack")
                {
                    inner = WalkFlat(entry, pack: true, packs, packSides, loose);
                }
                else if (LooseFolder().IsMatch(relative))
                {
                    inner = WalkFlat(entry, pack: false, packs, packSides, loose);
                }
                else
                {
                    inner = $"{relative} under the copy's objects is neither a loose-object folder (two hex digits) nor pack/, which the import does not take";
                }

                if (inner is not null)
                {
                    return inner;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{ContextLine.Escape(from)} cannot be listed: {ContextLine.Escape(ex.Message)}";
        }
    }

    /// <summary>
    /// The files of <paramref name="dir"/> — <c>objects/pack</c> when <paramref name="pack"/> (the .pack into
    /// <paramref name="packs"/>, the other side files into <paramref name="packSides"/>), or a loose folder (into
    /// <paramref name="loose"/>): files only, exactly the names the import takes. Null when listed; the refusal why
    /// otherwise (a subfolder, a name of another shape).
    /// </summary>
    private static string? WalkFlat(string dir, bool pack, List<string> packs, List<string> packSides, List<string> loose)
    {
        try
        {
            foreach (string entry in OrderedEntries(dir))
            {
                string name = Path.GetFileName(entry);
                if (EntryOf(entry)?.Type is not EntryType.Regular)
                {
                    // A folder where only files belong, a link, a FIFO: never copied (the open would follow it).
                    return $"{(pack ? "pack/" : string.Empty)}{name} under the copy's objects is not a regular file, which the import does not take";
                }

                if (pack)
                {
                    if (!PackFile().IsMatch(name))
                    {
                        return $"{name} in the copy's objects/pack is not a pack file the import takes";
                    }

                    (name.EndsWith(".pack", StringComparison.Ordinal) ? packs : packSides).Add(entry);
                }
                else
                {
                    if (!LooseFile().IsMatch(name))
                    {
                        return $"{name} in the copy's objects is not a loose object the import takes";
                    }

                    loose.Add(entry);
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{ContextLine.Escape(dir)} cannot be listed: {ContextLine.Escape(ex.Message)}";
        }
    }

    /// <summary>
    /// The file system entries of <paramref name="dir"/> in name order (hidden ones included, no recursion, links
    /// not followed by the enumeration itself).
    /// </summary>
    private static IEnumerable<string> OrderedEntries(string dir)
    {
        return Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
            MatchType = MatchType.Simple,
        }).Order(StringComparer.Ordinal);
    }

    /// <summary>
    /// <paramref name="entry"/>'s path under <paramref name="root"/>, with slashes (the paths the regexes and the
    /// notes read).
    /// </summary>
    private static string RelativeOf(string root, string entry) =>
        Path.GetRelativePath(root, entry).Replace('\\', '/');

    /// <summary>
    /// A statx of <paramref name="path"/> that reads a link, an unreadable path or an error as an entry of no type the
    /// import takes, never as an exception.
    /// </summary>
    private static (EntryType Type, uint Links)? EntryOf(string path)
    {
        try { return NativeMethods.EntryOf(path); }
        catch (Exception ex) when (ex is IOException or NativeCallException) { return (EntryType.Other, 0); }
    }
}
