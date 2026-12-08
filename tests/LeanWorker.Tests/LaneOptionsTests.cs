using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The options of `status --lanes` (#344): what parses, and every refused combination with its fixed text and exit 2.
/// </summary>
public sealed class LaneOptionsTests
{
    private const string NoScope = "--lanes takes no scope: the lane view reads the whole run index";
    private const string NoOption = "--lanes takes no option but --json and --decisions";
    private const string NeedsLanes = "--decisions goes with --lanes";

    private static string[] Words(string args) => args.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [Theory]
    [InlineData("--lanes", false, false)]
    [InlineData("--lanes --json", false, true)]
    [InlineData("--lanes --decisions", true, false)]
    [InlineData("--decisions --lanes", true, false)]
    [InlineData("--lanes --decisions --json", true, true)]
    [InlineData("--json --decisions --lanes", true, true)]
    public void The_lane_view_parses_with_json_and_decisions_in_any_order(string args, bool decisions, bool json)
    {
        StatusCommand.StatusArgs a = StatusOptions.Parse(Words(args));

        Assert.True(a.Lanes);
        Assert.Equal(decisions, a.Decisions);
        Assert.Equal(json, a.Json);
    }

    [Theory]
    [InlineData("--decisions", NeedsLanes)]
    [InlineData("--decisions --json", NeedsLanes)]
    [InlineData("--all --decisions", NeedsLanes)]
    [InlineData("--lanes --owner k:1", NoScope)]
    [InlineData("--lanes --all", NoScope)]
    [InlineData("--lanes --here", NoScope)]
    [InlineData("--lanes --run some-dir", NoScope)]
    [InlineData("--all --lanes", NoScope)]
    [InlineData("--lanes --decisions --here", NoScope)]
    [InlineData("--lanes --runs-root some-dir", NoOption)]
    [InlineData("--lanes --since 2h", NoOption)]
    [InlineData("--lanes --started-after 2026-11-22T13:02:31Z", NoOption)]
    [InlineData("--lanes --whoami", NoOption)]
    [InlineData("--lanes --key", NoOption)]
    [InlineData("--lanes --wait", NoOption)]
    [InlineData("--lanes --watch", NoOption)]
    [InlineData("--lanes --waits", NoOption)]
    [InlineData("--lanes --interval 5", NoOption)]
    [InlineData("--lanes --timeout 90m", NoOption)]
    [InlineData("--lanes --grace 30s", NoOption)]
    [InlineData("--lanes --expect 3", NoOption)]
    [InlineData("--lanes --any", NoOption)]
    [InlineData("--lanes --bell", NoOption)]
    public async Task A_refused_combination_exits_2_with_its_fixed_textAsync(string args, string message)
    {
        using FakeProcRoot proc = new();
        await using StringWriter output = new();
        StatusReader reader = new(proc.Fs, new FakeClock(StatusDocs.Now), FakeProcRoot.DefaultBoot);

        int code = await StatusCommand.RunAsync(Words(args), output, reader, Path.GetTempPath());

        Assert.Equal(message, Assert.Throws<LaunchException>(() => StatusOptions.Parse(Words(args))).Message);
        Assert.Equal(2, code);
        Assert.StartsWith("lean-worker status: " + message + "; usage: ", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--json")]
    [InlineData("--all --json")]
    [InlineData("--here --since 2h")]
    [InlineData("--owner k:1 --wait --timeout 90m")]
    [InlineData("--all --watch --bell")]
    [InlineData("--whoami")]
    [InlineData("--waits")]
    public void An_invocation_without_the_lane_flags_still_parses_without_them(string args)
    {
        StatusCommand.StatusArgs a = StatusOptions.Parse(Words(args));

        Assert.False(a.Lanes);
        Assert.False(a.Decisions);
    }
}
