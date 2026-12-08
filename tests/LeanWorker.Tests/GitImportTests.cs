using System.Diagnostics;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// #234: the import of the private git dir copy (<see cref="GitImport"/>) after a real commit made the way the
/// sandbox's worker git makes it (<c>GIT_DIR</c> = the copy, its objects in the copy, the real ones as alternates).
/// </summary>
public sealed class GitImportTests : IDisposable
{
    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static async Task<string> GitAsync(string dir, Dictionary<string, string>? environment, params string[] args)
    {
        ProcessStartInfo psi = new("git")
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in (string[])["-c", "user.name=T", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", .. args])
        {
            psi.ArgumentList.Add(arg);
        }

        foreach ((string name, string value) in environment ?? [])
        {
            psi.Environment[name] = value;
        }

        using Process process = Process.Start(psi)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode is 0, "git " + string.Join(' ', args) + ": " + await stderr);
        return (await stdout).Trim();
    }

    /// <summary>
    /// A repository with one commit, its import plan, and the copy's branch pointed at a second commit whose objects
    /// are already in the real store, so the import reaches the copy's pack files with no loose object of its own.
    /// </summary>
    private async Task<(string Worktree, SandboxPaths Paths, GitImport.Plan Plan)> MovedCopyRefAsync()
    {
        string worktree = ResolvedPath.Of(_dirs.Create("lw-gi-wt"));
        _ = await GitAsync(worktree, environment: null, "init", "-q", "-b", "main");
        _ = await GitAsync(worktree, environment: null, "commit", "-q", "--allow-empty", "-m", "base");
        string runDir = ResolvedPath.Of(_dirs.Create("lw-gi-run"));
        SandboxPaths paths = new(worktree, _dirs.Create("lw-gi-home"), Path.Combine(_dirs.Create("lw-gi-state"), "server.password"), runDir, NativeMethods.EffectiveUid());
        GitImport.Plan plan = Assert.IsType<GitImport.Plan>(await GitImport.PlanAsync(paths));
        string next = await GitAsync(worktree, environment: null, "commit-tree", "HEAD^{tree}", "-p", "HEAD", "-m", "next");
        await File.WriteAllTextAsync(Path.Combine(paths.GitCopy, "refs", "heads", "main"), next + "\n", TestContext.Current.CancellationToken);
        _ = Directory.CreateDirectory(Path.Combine(paths.GitCopy, "objects", "pack"));
        return (worktree, paths, plan);
    }

    [Theory]
    [InlineData("promisor")]
    [InlineData("bitmap")]
    public async Task A_promisor_or_bitmap_file_refuses_the_importAsync(string kind)
    {
        (string worktree, SandboxPaths paths, GitImport.Plan plan) = await MovedCopyRefAsync();
        string name = "pack-" + new string('a', 40) + "." + kind;
        await File.WriteAllTextAsync(Path.Combine(paths.GitCopy, "objects", "pack", name), "x", TestContext.Current.CancellationToken);

        string? refused = await GitImport.ImportAsync(plan, []);

        Assert.Contains(name + " in the copy's objects/pack is not a pack file the import takes", refused, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(worktree, ".git", "objects", "pack", name)));
        Assert.Equal(plan.BaseSha, await GitAsync(worktree, environment: null, "rev-parse", "refs/heads/main"));
    }

    [Fact]
    public async Task A_forged_idx_is_refused_and_never_reaches_the_real_storeAsync()
    {
        (string worktree, SandboxPaths paths, GitImport.Plan plan) = await MovedCopyRefAsync();
        string name = "pack-" + new string('a', 40) + ".idx";
        // The import refuses an .idx with no pack beside it whatever it holds, so its bytes need no checksum.
        await File.WriteAllBytesAsync(Path.Combine(paths.GitCopy, "objects", "pack", name), new byte[84], TestContext.Current.CancellationToken);

        string? refused = await GitImport.ImportAsync(plan, []);

        Assert.Contains(name + " names no pack in the copy", refused, StringComparison.Ordinal);
        Assert.Equal(plan.BaseSha, await GitAsync(worktree, environment: null, "rev-parse", "refs/heads/main"));
        Assert.False(File.Exists(Path.Combine(worktree, ".git", "objects", "pack", name)), "the refused .idx was left in the real objects/pack");
    }

    /// <summary>
    /// A well-formed zlib loose object under a name that is not its hash.
    /// </summary>
    [Fact]
    public async Task A_loose_object_under_another_name_is_refused_and_never_reaches_the_real_storeAsync()
    {
        (string worktree, SandboxPaths paths, GitImport.Plan plan) = await MovedCopyRefAsync();
        string folder = Directory.CreateDirectory(Path.Combine(paths.GitCopy, "objects", "ab")).FullName;
        string name = new('c', 38);
        await using (FileStream file = File.Create(Path.Combine(folder, name)))
        await using (System.IO.Compression.ZLibStream zlib = new(file, System.IO.Compression.CompressionMode.Compress))
        {
            await zlib.WriteAsync("blob 2\0x\n"u8.ToArray(), TestContext.Current.CancellationToken);
        }

        string? refused = await GitImport.ImportAsync(plan, []);

        Assert.Contains("ab/" + name + " is not the object its name hashes to", refused, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(worktree, ".git", "objects", "ab", name)));
        Assert.Equal(plan.BaseSha, await GitAsync(worktree, environment: null, "rev-parse", "refs/heads/main"));
        Assert.False(Directory.Exists(plan.Stage), "the staging folder was left behind");
    }

    [Fact]
    public async Task A_pack_git_does_not_accept_is_refused_and_never_reaches_the_real_storeAsync()
    {
        (string worktree, SandboxPaths paths, GitImport.Plan plan) = await MovedCopyRefAsync();
        string name = "pack-" + new string('a', 40) + ".pack";
        await File.WriteAllTextAsync(Path.Combine(paths.GitCopy, "objects", "pack", name), "PACK, but not one", TestContext.Current.CancellationToken);

        string? refused = await GitImport.ImportAsync(plan, []);

        Assert.NotNull(refused);
        Assert.Contains(name, refused, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(worktree, ".git", "objects", "pack", name)));
        Assert.Equal(plan.BaseSha, await GitAsync(worktree, environment: null, "rev-parse", "refs/heads/main"));
        Assert.False(Directory.Exists(plan.Stage), "the staging folder was left behind");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_normal_commit_in_the_copy_lands_its_objects_and_moves_the_branchAsync(bool packed)
    {
        string worktree = ResolvedPath.Of(_dirs.Create("lw-gi-wt"));
        _ = await GitAsync(worktree, environment: null, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(worktree, "a.txt"), "one\n", TestContext.Current.CancellationToken);
        _ = await GitAsync(worktree, environment: null, "add", "a.txt");
        _ = await GitAsync(worktree, environment: null, "commit", "-q", "-m", "base");
        string runDir = ResolvedPath.Of(_dirs.Create("lw-gi-run"));
        SandboxPaths paths = new(worktree, _dirs.Create("lw-gi-home"), Path.Combine(_dirs.Create("lw-gi-state"), "server.password"), runDir, NativeMethods.EffectiveUid());
        GitImport.Plan plan = Assert.IsType<GitImport.Plan>(await GitImport.PlanAsync(paths));

        Dictionary<string, string> sandboxed = new(StringComparer.Ordinal)
        {
            ["GIT_DIR"] = paths.GitCopy,
            ["GIT_WORK_TREE"] = worktree,
            ["GIT_OBJECT_DIRECTORY"] = Path.Combine(paths.GitCopy, "objects"),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = Path.Combine(worktree, ".git", "objects"),
        };
        await File.WriteAllTextAsync(Path.Combine(worktree, "a.txt"), "two\n", TestContext.Current.CancellationToken);
        _ = await GitAsync(worktree, sandboxed, "add", "a.txt");
        _ = await GitAsync(worktree, sandboxed, "commit", "-q", "-m", "worker");
        string made = await GitAsync(worktree, sandboxed, "rev-parse", "HEAD");
        if (packed)
        {
            // The copy's own loose objects only (-l), without objects/info/packs (-n), which the import does not take.
            _ = await GitAsync(worktree, sandboxed, "repack", "-q", "-d", "-l", "-n");
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(paths.GitCopy, "objects", "pack"), "*.pack"));
        }

        List<string> notes = [];

        string? refused = await GitImport.ImportAsync(plan, notes);

        Assert.True(refused is null, refused + "\n" + string.Join('\n', notes));
        Assert.Equal(made, await GitAsync(worktree, environment: null, "rev-parse", "refs/heads/main"));
        // Read from the real store alone: no GIT_ALTERNATE_OBJECT_DIRECTORIES, and fsck of everything reachable.
        Assert.Equal("two", await GitAsync(worktree, environment: null, "show", "refs/heads/main:a.txt"));
        _ = await GitAsync(worktree, environment: null, "fsck", "--connectivity-only", "--no-dangling");
        Assert.False(Directory.Exists(plan.Stage), "the staging folder was left behind");
    }
}
