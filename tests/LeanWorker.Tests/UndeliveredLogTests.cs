using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-09 (spec K4, section 13): <c>&lt;state&gt;/wakes/undelivered.jsonl</c>. The folder is made 0700 and the file 0600
/// (a looser existing one is tightened); a symbolic link at the folder or the file is refused and nothing is written
/// through it; the lines hold their keys in order (an undelivered and a delivered line); a torn last line is closed
/// before the next line; two writers (two instances on one path, many appends each, at once) leave whole lines only.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class UndeliveredLogTests : IDisposable
{
    private const UnixFileMode Mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Mode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly TempDirs _dirs = new();

    public void Dispose() => _dirs.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Wake Sample(string run = "20261202-101936-p3-09t") => Wake.For("repo/oc2", "/work/repo/.lean-worker/runs/" + run, "success", 0, []);

    private string NewState() => _dirs.Create("lw-wake-state");

    private static string[] Lines(string path) => File.ReadAllText(path).Split('\n');

    [Fact]
    public async Task K4_the_folder_is_made_0700_and_the_file_0600Async()
    {
        string state = NewState();
        UndeliveredLog log = new(UndeliveredLog.PathIn(state));

        _ = await log.FailedAsync(Sample(), WakeSender.NoRoute, target: null, "no owner", Token);

        Assert.Equal(Path.Combine(state, "wakes", "undelivered.jsonl"), log.LogPath);
        Assert.Equal(Mode700, File.GetUnixFileMode(Path.Combine(state, "wakes")));
        Assert.Equal(Mode600, File.GetUnixFileMode(log.LogPath));
    }

    [Fact]
    public async Task K4_a_looser_existing_folder_and_file_are_tightened_and_the_file_is_appended_toAsync()
    {
        string state = NewState();
        string folder = Path.Combine(state, "wakes");
        _ = Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, Mode700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        string file = Path.Combine(folder, UndeliveredLog.FileName);
        await File.WriteAllTextAsync(file, "{\"id\":\"old\"}\n", Token);
        File.SetUnixFileMode(file, Mode600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        _ = await new UndeliveredLog(file).FailedAsync(Sample(), WakeSender.NoRoute, target: null, "no owner", Token);

        Assert.Equal(Mode700, File.GetUnixFileMode(folder));
        Assert.Equal(Mode600, File.GetUnixFileMode(file));
        string[] lines = Lines(file);
        Assert.Equal(3, lines.Length);
        Assert.Equal("{\"id\":\"old\"}", lines[0]);
        Assert.Equal(string.Empty, lines[2]);
    }

    [Fact]
    public async Task K4_the_undelivered_line_holds_its_keys_in_order_and_the_delivered_line_its_ownAsync()
    {
        string state = NewState();
        UndeliveredLog log = new(UndeliveredLog.PathIn(state), new FakeClock(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero)));
        Wake wake = Sample();

        string failed = await log.FailedAsync(wake, WakeSender.Opencode, "ses_o", new string('e', 1000), Token);
        string delivered = await log.DeliveredAsync(wake, WakeSender.Opencode, "ses_o", 2, Token);

        Assert.Equal([failed, delivered, string.Empty], Lines(log.LogPath));
        JsonObject first = JsonNode.Parse(failed)!.AsObject();
        Assert.Equal(["id", "state", "track", "run", "status", "exit", "report", "route", "target", "error", "at"], first.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(wake.Id, first["id"]!.GetValue<string>());
        Assert.Equal(UndeliveredLog.Undelivered, first["state"]!.GetValue<string>());
        Assert.Equal("success", first["status"]!.GetValue<string>());
        Assert.Equal(0, first["exit"]!.GetValue<int>());
        Assert.Equal(wake.ReportPath, first["report"]!.GetValue<string>());
        Assert.Equal(new string('e', UndeliveredLog.MaxError) + "...", first["error"]!.GetValue<string>());
        JsonObject second = JsonNode.Parse(delivered)!.AsObject();
        Assert.Equal(["id", "state", "track", "run", "route", "target", "attempt", "at"], second.Select(kv => kv.Key), StringComparer.Ordinal);
        Assert.Equal(wake.Id, second["id"]!.GetValue<string>());
        Assert.Equal(UndeliveredLog.Delivered, second["state"]!.GetValue<string>());
        Assert.Equal(2, second["attempt"]!.GetValue<int>());
        Assert.Equal(RunStatus.Stamp(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero)), second["at"]!.GetValue<string>());
    }

    [Fact]
    public async Task K4_a_link_at_the_folder_is_refused_and_nothing_is_written_through_itAsync()
    {
        string state = NewState();
        string elsewhere = _dirs.Create("lw-wake-elsewhere");
        _ = Directory.CreateSymbolicLink(Path.Combine(state, UndeliveredLog.FolderName), elsewhere);
        UndeliveredLog log = new(UndeliveredLog.PathIn(state));

        IOException ex = await Assert.ThrowsAsync<IOException>(async () => await log.FailedAsync(Sample(), WakeSender.NoRoute, target: null, "x", Token));

        Assert.Contains("symbolic link", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task K4_a_link_at_the_file_is_refused_and_its_target_is_untouchedAsync(bool targetExists)
    {
        string state = NewState();
        string folder = Directory.CreateDirectory(Path.Combine(state, UndeliveredLog.FolderName)).FullName;
        File.SetUnixFileMode(folder, Mode700);
        string target = Path.Combine(_dirs.Create("lw-wake-target"), "other.jsonl");
        if (targetExists)
        {
            await File.WriteAllTextAsync(target, "keep\n", Token);
        }

        _ = File.CreateSymbolicLink(Path.Combine(folder, UndeliveredLog.FileName), target);
        UndeliveredLog log = new(UndeliveredLog.PathIn(state));

        _ = await Assert.ThrowsAsync<IOException>(async () => await log.FailedAsync(Sample(), WakeSender.NoRoute, target: null, "x", Token));

        Assert.Equal(targetExists, File.Exists(target));
        string? kept = targetExists ? await File.ReadAllTextAsync(target, Token) : null;
        Assert.Equal(targetExists ? "keep\n" : null, kept);
    }

    /// <summary>
    /// A hard link <paramref name="created"/> to <paramref name="existing"/> (ln, no shell); its exit code.
    /// </summary>
    private static async Task<int> HardLinkAsync(string existing, string created)
    {
        System.Diagnostics.ProcessStartInfo info = new("ln") { UseShellExecute = false };
        info.ArgumentList.Add("--");
        info.ArgumentList.Add(existing);
        info.ArgumentList.Add(created);
        using System.Diagnostics.Process ln = System.Diagnostics.Process.Start(info)!;
        await ln.WaitForExitAsync(Token);
        return ln.ExitCode;
    }

    /// <summary>
    /// #257: a log file with a second (hard) link is refused (links &gt; 1) and the other name's content is untouched. A
    /// path swapped between the open and the write has no seam (the check runs inside the append); see the report.
    /// </summary>
    [Fact]
    public async Task Issue_257_a_log_file_with_a_hard_link_is_refused_and_nothing_is_appendedAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the link count is checked on Linux");
        string state = NewState();
        UndeliveredLog log = new(UndeliveredLog.PathIn(state));
        _ = await log.FailedAsync(Sample(), WakeSender.NoRoute, target: null, "first", Token);
        string before = await File.ReadAllTextAsync(log.LogPath, Token);
        string other = Path.Combine(state, "other.jsonl");
        Assert.Equal(0, await HardLinkAsync(log.LogPath, other));

        IOException refused = await Assert.ThrowsAsync<IOException>(async () => await log.FailedAsync(Sample(), WakeSender.NoRoute, target: null, "second", Token));

        Assert.Contains("link", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(other, Token));
    }

    [Fact]
    public async Task K4_a_torn_last_line_is_closed_before_the_next_lineAsync()
    {
        string state = NewState();
        string file = UndeliveredLog.PathIn(state);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "{\"id\":\"msg_lwtorn\",\"sta", Token);

        string line = await new UndeliveredLog(file).FailedAsync(Sample(), WakeSender.NoRoute, target: null, "x", Token);

        Assert.Equal("{\"id\":\"msg_lwtorn\",\"sta\n" + line + "\n", await File.ReadAllTextAsync(file, Token));
        Assert.NotNull(JsonNode.Parse(Lines(file)[1]));
    }

    [Fact]
    public async Task K4_two_writers_appending_at_once_leave_whole_lines_onlyAsync()
    {
        const int Each = 60;
        string path = UndeliveredLog.PathIn(NewState());
        UndeliveredLog first = new(path);
        UndeliveredLog second = new(path);

        static async Task WriteAsync(UndeliveredLog log, string who)
        {
            for (int i = 0; i < Each; i++)
            {
                Wake wake = Sample("20261202-101936-" + who + i.ToString(CultureInfo.InvariantCulture));
                _ = i % 2 is 0
                    ? await log.FailedAsync(wake, WakeSender.Relay, "track-1a", new string('z', 250), CancellationToken.None)
                    : await log.DeliveredAsync(wake, WakeSender.Relay, "track-1a", 2, CancellationToken.None);
            }
        }

        await Task.WhenAll(Task.Run(async () => await WriteAsync(first, "a"), Token), Task.Run(async () => await WriteAsync(second, "b"), Token));

        string[] lines = Lines(path);
        Assert.Equal(string.Empty, lines[^1]);
        string[] whole = lines[..^1];
        Assert.Equal(2 * Each, whole.Length);
        string[] runs = [.. whole.Select(l => JsonNode.Parse(l)!["run"]!.GetValue<string>())];
        Assert.Equal(2 * Each, runs.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Each, runs.Count(r => r.Contains("-a", StringComparison.Ordinal)));
    }
}
