using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Issue #392: the v1 first-launch tax, measured through the real launcher (<see cref="V1LaunchRig"/>) WITHOUT the
/// rig's offline <c>.npmrc</c> — the as-built posture the #347 record could only infer from a logging registry:
/// 1.19.6 installs <c>@opencode-ai/plugin</c> from the registry into the launcher's fresh per-run config home, and
/// the launcher makes that folder new for EVERY run, so the #392 question is what a production launch pays and how
/// often. Two fresh homes: launch A with no <c>~/.npmrc</c> at all (as built), then launch B in the SAME home (the
/// once-per-home question); a second fresh home launches C with <c>loglevel=verbose</c> in <c>~/.npmrc</c> (the task's
/// named-waiter attempt; no npm CLI runs, so no <c>~/.npm/_logs</c> appears — the waiter was named by a separate
/// launcher-driven probe with strace on the pinned binary, MEASURED.md). The cases pin only BEHAVIOUR
/// (the runs end ok, the stub is called); every timing is recorded, not asserted — the registry's advisory set and
/// npm's compute change daily, so a timing pin would be a flaky gate. The numbers live in the
/// <c>measure/HX_392_*.txt</c> files and MEASURED.md.
/// </summary>
[Collection(LauncherInProcessDefinition.Name)]
[UnsupportedOSPlatform("windows")]
public sealed class FirstLaunchCases
{
    /// <summary>
    /// The needles of <see cref="NpmEvidence"/>: the debug log's timing, audit, fetch and reify lines.
    /// </summary>
    private static readonly string[] _npmNeedles =
    [
        "timing",
        "audit",
        "idealTree",
        "reify",
        "http fetch",
        "advisory",
        "vulnerab",
    ];

    /// <summary>
    /// HX-392-v1-first-launch: launch A, a fresh home with the rig's offline <c>.npmrc</c> removed (as built), then
    /// launch B in the same home, a new per-run config folder and a warm <c>~/.npm</c>. Both runs end ok.
    /// </summary>
    [Fact]
    public async Task HX_392_first_launch_fresh_homeAsync()
    {
        await using V1LaunchRig rig = new();
        string npmrc = Path.Combine(rig.Home.Home, ".npmrc");
        Assert.True(await File.ReadAllTextAsync(npmrc, TestContext.Current.CancellationToken) is "offline=true\n", "the rig's .npmrc is not the offline one");
        File.Delete(npmrc);

        (_, int code, string runDir, string numbers) = await TimedLaunchAsync(rig, rig.Stub.Calls);
        rig.Finish();
        string note = "launch A (fresh home, no ~/.npmrc, as built)\n" + numbers;
        string seen = rig.Describe(code, runDir);
        Assert.True(code is 0, "launch A did not end ok\n" + seen);
        Assert.True(rig.Stub.AgentBodies.Count >= 1, "launch A made no model call\n" + seen);

        // The once-per-home question (#392): the same HOME again, a new per-run config folder, npm's cache warm.
        (_, int code2, string runDir2, string numbers2) = await TimedLaunchAsync(rig, rig.Stub.Calls);
        rig.Finish();
        note += "\n\nlaunch B (the SAME home, second launch, new config folder)\n" + numbers2;
        note += "\n\nhome state after launch B:\n" + HomeState(rig.Home.Home);
        string seen2 = rig.Describe(code2, runDir2);
        Assert.True(code2 is 0, "launch B did not end ok\n" + seen2);
        Assert.True(rig.Stub.AgentBodies.Count >= 2, "launch B made no model call\n" + seen2);
        GuardRun.Note(nameof(HX_392_first_launch_fresh_homeAsync), note);
    }

    /// <summary>
    /// HX-392-v1-first-launch: launch C, a second fresh home whose <c>~/.npmrc</c> is <c>loglevel=verbose</c> (not
    /// offline), so npm's own debug log (<c>~/.npm/_logs</c>) names what the launch waits on. The stability repeat of
    /// launch A.
    /// </summary>
    [Fact]
    public async Task HX_392_first_launch_verbose_npmAsync()
    {
        await using V1LaunchRig rig = new();
        await File.WriteAllTextAsync(Path.Combine(rig.Home.Home, ".npmrc"), "loglevel=verbose\n", TestContext.Current.CancellationToken);

        (_, int code, string runDir, string numbers) = await TimedLaunchAsync(rig, rig.Stub.Calls);
        rig.Finish();
        string note = "launch C (fresh home, ~/.npmrc = loglevel=verbose, not offline)\n" + numbers
            + "\n\nnpm's own evidence:\n" + NpmEvidence(rig.Home.Home)
            + "\n\nhome state after the launch:\n" + HomeState(rig.Home.Home);
        string seen = rig.Describe(code, runDir);
        Assert.True(code is 0, "launch C did not end ok\n" + seen);
        Assert.True(rig.Stub.AgentBodies.Count >= 1, "launch C made no model call\n" + seen);
        GuardRun.Note(nameof(HX_392_first_launch_verbose_npmAsync), note);
    }

    /// <summary>
    /// One timed v1 launch: the whole wall around <see cref="V1LaunchRig.RunAsync"/>, the stub's first-arrival offset
    /// (the first model call, what the install blocks; arrival <paramref name="stubCallsBefore"/>, since the rig's
    /// stub arrivals accumulate across launches), and the stream's first step offsets. Returns the wall seconds, the
    /// launcher's exit code, the run dir and the note block.
    /// </summary>
    private static async Task<(double Wall, int Code, string RunDir, string Numbers)> TimedLaunchAsync(
        V1LaunchRig rig, int stubCallsBefore)
    {
        long start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Stopwatch clock = Stopwatch.StartNew();
        (int code, string runDir) = await rig.RunAsync("Say OK.", "--timeout-minutes", "5");
        clock.Stop();
        double wall = clock.Elapsed.TotalSeconds;

        List<JsonObject> stream = V1LaunchRig.Stream(runDir);
        long? firstStepStart = FirstStep(stream, "step_start");
        long? firstStepFinish = FirstStep(stream, "step_finish");
        long firstCall = rig.Stub.Arrivals.Count <= stubCallsBefore
            ? -1
            : rig.Stub.Arrivals[stubCallsBefore].ToUnixTimeMilliseconds() - start;
        string summary = V2LaunchRig.Summary(runDir).ToJsonString();

        string numbers = "whole run (wall around Launcher.RunAsync): " + wall.ToString("0.0", CultureInfo.InvariantCulture) + " s\n"
            + "first stub arrival (first model call): " + S(firstCall) + " after the launch call\n"
            + "first stream step_start: " + (firstStepStart is long t1 ? S(t1 - start) + " after the launch call" : "(none kept)") + "\n"
            + "first stream step_finish: " + (firstStepFinish is long t2 ? S(t2 - start) + " after the launch call" : "(none kept)") + "\n"
            + "kept stream lines: " + stream.Count.ToString(CultureInfo.InvariantCulture)
            + ", stub calls: " + rig.Stub.Calls.ToString(CultureInfo.InvariantCulture)
            + ", agent calls: " + rig.Stub.AgentBodies.Count.ToString(CultureInfo.InvariantCulture) + "\n"
            + "summary.json: " + summary + "\n";
        return (wall, code, runDir, numbers);
    }

    /// <summary>
    /// The earliest kept stream line of <paramref name="type"/>, as its <c>timestamp</c> (v1 lines carry epoch ms),
    /// or null.
    /// </summary>
    private static long? FirstStep(List<JsonObject> stream, string type)
    {
        foreach (JsonObject line in stream)
        {
            if (MeasureRig.Text(line["type"]) is string t && t == type && line["timestamp"]?.GetValue<long>() is long stamp)
            {
                return stamp;
            }
        }

        return null;
    }

    /// <summary>
    /// The seconds form of an offset in ms (a negative one is reported as such, not hidden).
    /// </summary>
    private static string S(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    /// <summary>
    /// What npm left in the home: whether its cache index holds the audit's advisory results (the #347 reason a
    /// second launch in the same home is fast).
    /// </summary>
    private static string HomeState(string home)
    {
        string cache = Path.Combine(home, ".npm", "_cacache", "index-v5");
        if (!Directory.Exists(cache))
        {
            return "(no ~/.npm/_cacache index)\n";
        }

        int entries = 0;
        int advisory = 0;
        foreach (string file in Directory.GetFiles(cache, "*", SearchOption.AllDirectories))
        {
            foreach (string line in File.ReadLines(file))
            {
                if (!line.Contains("key:", StringComparison.Ordinal))
                {
                    continue;
                }

                entries++;
                if (line.Contains("security-advisory", StringComparison.Ordinal))
                {
                    advisory++;
                }
            }
        }

        return "cacache index entries: " + entries.ToString(CultureInfo.InvariantCulture)
            + ", of them security-advisory keys: " + advisory.ToString(CultureInfo.InvariantCulture) + "\n";
    }

    /// <summary>
    /// npm's own account of the launch: the newest debug log under <c>~/.npm/_logs</c> (its first line names the
    /// command), then every timing, audit, fetch and reify line of it — the named waiter's evidence.
    /// </summary>
    private static string NpmEvidence(string home)
    {
        string logs = Path.Combine(home, ".npm", "_logs");
        if (!Directory.Exists(logs))
        {
            return "(no ~/.npm/_logs: npm wrote no debug log)\n";
        }

        string file = Directory.GetFiles(logs, "*.log").OrderBy(f => File.GetLastWriteTimeUtc(f)).Last();
        List<string> lines = [.. File.ReadLines(file)];
        List<string> interesting = [.. lines.Where(l => _npmNeedles.Any(n => l.Contains(n, StringComparison.Ordinal)))];
        return "debug log: " + file + " (" + lines.Count.ToString(CultureInfo.InvariantCulture) + " lines)\n"
            + "first lines:\n  " + string.Join("\n  ", lines.Take(3)) + "\n"
            + "timing/audit/fetch lines (" + interesting.Count.ToString(CultureInfo.InvariantCulture) + "):\n  "
            + string.Join("\n  ", interesting);
    }
}
