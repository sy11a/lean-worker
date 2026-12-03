using System.Runtime.Versioning;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// Review m4 (#257): a held file of the state directory (<see cref="HeldFile"/>) is never opened through a symbolic link
/// (the check refuses it, and the open itself fails with <c>ELOOP</c>, never creating the link's target) and a FIFO at
/// its path is refused without blocking; the T5 track lock, which shares it, still holds one writer at a time. Linux only.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class HeldFileTests : IDisposable
{
    private const string What = "a test line";
    private const string Rule = " (test)";

    // ELOOP on Linux.
    private const int Eloop = 40;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_m4_a_symlink_at_the_held_files_path_is_refused_and_the_open_itself_fails_with_ELOOPAsync(bool dangling)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "O_NOFOLLOW's open is Linux only");
        string dir = _dirs.Create("lw-held");
        string target = Path.Combine(dir, "target");
        if (!dangling)
        {
            await File.WriteAllTextAsync(target, "kept", Token);
        }

        string path = Path.Combine(dir, "held.lock");
        _ = File.CreateSymbolicLink(path, target);

        IOException refused = await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            await using FileStream opened = await HeldFile.OpenAsync(path, TimeProvider.System, TimeSpan.Zero, What, Rule, Token);
        });
        NativeCallException loop = Assert.Throws<NativeCallException>(() => NativeMethods.OpenOrCreateNoFollow(path, (int)V2HomeFiles.Mode600));

        Assert.Contains("symbolic link", refused.Message, StringComparison.Ordinal);
        Assert.Equal(Eloop, loop.Errno);
        // A dangling link's target is never made; an existing one is left as it was.
        Assert.Equal(dangling ? null : "kept", File.Exists(target) ? await File.ReadAllTextAsync(target, Token) : null);
    }

    [Fact]
    public async Task Review_m4_a_fifo_at_the_held_files_path_is_refused_without_blockingAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the file type check is Linux only");
        string path = Path.Combine(_dirs.Create("lw-held"), "held.lock");
        await Fifo.MakeAsync(path);

        Task<IOException> refused = Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            await using FileStream opened = await HeldFile.OpenAsync(path, TimeProvider.System, TimeSpan.Zero, What, Rule, Token);
        });
        // The open itself (O_NONBLOCK) returns at once on a FIFO nobody else has open.
        Task<int> raw = Task.Run(() => NativeMethods.OpenOrCreateNoFollow(path, (int)V2HomeFiles.Mode600), Token);

        IOException ex = await refused.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Token);
        int fd = await raw.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Token);
        NativeMethods.Close(fd);

        Assert.Contains("not a regular file", ex.Message, StringComparison.Ordinal);
        Assert.True(fd >= 0);
    }

    /// <summary>
    /// T5 through the shared <see cref="HeldFile"/>: the track lock is made (a regular 0600 file) and held; a second
    /// holder tries again every <see cref="HeldFile.Poll"/> for <see cref="OrchestratorFiles.LockWait"/>, then fails; once
    /// the first lets go, it is taken at once.
    /// </summary>
    [Fact]
    public async Task Review_m4_the_track_lock_is_made_held_and_a_second_holder_waits_its_lock_wait_then_failsAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the held open is checked on Linux");
        string folder = _dirs.Create("lw-held-tracks");
        string path = OrchestratorFiles.LockPath(folder, "repo/oc2");
        TimerClock clock = new();
        IOException? second = null;

        await using (FileStream first = await HeldFile.OpenAsync(path, TimeProvider.System, OrchestratorFiles.LockWait, What, Rule, Token))
        {
            Assert.Equal(EntryType.Regular, NativeMethods.EntryOf(path)?.Type);
            Assert.Equal(V2HomeFiles.Mode600, File.GetUnixFileMode(path));

            await clock.RunAsync(async () => second = await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                await using FileStream again = await HeldFile.OpenAsync(path, clock, OrchestratorFiles.LockWait, What, Rule, Token);
            }));
        }

        Assert.NotNull(second);
        Assert.InRange(clock.Now, OrchestratorFiles.LockWait, OrchestratorFiles.LockWait + HeldFile.Poll);
        await using FileStream third = await HeldFile.OpenAsync(path, TimeProvider.System, TimeSpan.Zero, What, Rule, Token);
        Assert.True(third.CanWrite);
    }
}
