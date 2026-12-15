using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;
using H = LeanWorker.Tests.RunHardeningOpencode2Tests;

namespace LeanWorker.Tests;

/// <summary>
/// The P3-01 review fixes in a v2 launch (in-process, with the helpers of <see cref="RunHardeningOpencode2Tests"/>,
/// whose coupling is at its limit): M2, the real probe verifies the listener before it sends the password (through the
/// Options.ServerListener seam: a matching listener gets the request and the version is checked, exit 9; another one
/// gets no byte, exit 8); m1, a v2 run refused by its checks reads no quota and writes no quota cache; m3, a password
/// file inside the v2 home is refused with exit 2.
/// </summary>
[Collection("launcher-process-state")]
[UnsupportedOSPlatform("windows")]
public sealed class RunHardeningOpencode2ChecksTests : IDisposable
{
    private const string QuotaKeyEnv = "LW_TEST_OC2_QUOTA_KEY";

    private readonly TempDirs _dirs = new();
    private readonly string _marker;

    public RunHardeningOpencode2ChecksTests() => _marker = Path.Combine(_dirs.Create("lw-oc2c-mark"), "worker-ran");

    public void Dispose() => _dirs.Dispose();

    private string Touching(string stream) => "touch '" + _marker + "'\n" + stream;

    private void AssertNothingWritten(string root, string state) => H.AssertNothingWritten(_marker, root, state);

    private (string Config, string State, string Home) Files(string runtimeJson) => H.Opencode2Files(_dirs, runtimeJson);

    // ---- M2: the listener is verified before the password is sent ----

    /// <summary>
    /// The real probe (no fake handler) against a listener in this process, given as the listener's identity through
    /// the in-process seam: the check passes, the request carries the password, and the unlisted version exits 9
    /// before any side effect.
    /// </summary>
    [Fact]
    public async Task A_v2_launch_whose_verified_listener_runs_an_unlisted_version_exits_9_and_got_the_passwordAsync()
    {
        string root = _dirs.NewRoot();
        string port = H.FreePort();
        (string config, string state, _) = Files(H.RuntimeJson(address: "http://127.0.0.1:" + port));
        Task<string?> served = H.ServeInfoOnceAsync("http://127.0.0.1:" + port + "/", "{\"version\":\"2.4.2\"}");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await H.LaunchAsync(root, Touching(H.OpencodeSuccess), (config, state), o =>
        {
            o.Opencode = "v2";
            o.ServerListener = ListenerIdentity.Process(Environment.ProcessId);
            o.AcceptedVersions = OpencodeVersions.ForTest([]);
        }));
        string? authorization = await served;

        Assert.Equal(LaunchRefused.VersionRefused, ex.ExitCode);
        Assert.Equal("opencode 2 server at http://127.0.0.1:" + port + " runs version 2.4.2, which is not accepted (opencode-versions.json accepts: none yet)", ex.Message);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + H.PasswordText)), authorization);
        AssertNothingWritten(root, state);
    }

    /// <summary>
    /// The default identity (a process inside the unit) with a unit that is not loaded: systemctl gives no cgroup, so
    /// the launch is refused with S4's "does not answer; start &lt;unit&gt;" text before any connection (under heavy
    /// load, systemctl may run out of the probe's time instead: "cannot verify ...", exit 8 too). The listener sees no
    /// connection, so no byte.
    /// </summary>
    [Fact]
    public async Task A_v2_launch_whose_unit_is_not_loaded_exits_8_with_S4s_text_and_connects_nowhereAsync()
    {
        string root = _dirs.NewRoot();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        string port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        string unit = "lw-test-no-such-" + Guid.NewGuid().ToString("N") + ".service";
        (string config, string state, _) = Files(H.RuntimeJson(address: "http://127.0.0.1:" + port, unit: unit));

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await H.LaunchAsync(root, Touching(H.OpencodeSuccess), (config, state), o =>
        {
            o.Opencode = "v2";
            o.ServerListener = null;
        }));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        if (ex.Message == "opencode 2 server at http://127.0.0.1:" + port + " does not answer; start " + unit)
        {
            Assert.EndsWith(" gave no cgroup: " + unit + " is not loaded (or not running)", ex.Detail, StringComparison.Ordinal);
        }
        else
        {
            string why = "systemctl --user show -p ControlGroup --value " + unit + " did not finish within the probe's time";
            Assert.Equal("cannot verify the process listening on http://127.0.0.1:" + port + ": " + why, ex.Message);
            Assert.Equal(why, ex.Detail);
            Assert.False(ex.Transient);
        }

        Assert.Equal(0, await ReceivedBytesAsync(listener, TimeSpan.FromSeconds(2), connectionExpected: false));
        AssertNothingWritten(root, state);
    }

    /// <summary>
    /// A listener that accepts the connection but is not in the identity's cgroup: exit 8 "cannot verify the process
    /// listening on &lt;url&gt;" ("is not an open socket of a process in cgroup ..."; under heavy load the probe's
    /// "no answer within 5 s"), and the accepted connection reads no byte, so the password was never sent.
    /// </summary>
    [Fact]
    public async Task A_v2_launch_whose_listener_is_in_another_cgroup_exits_8_and_sends_no_byteAsync()
    {
        string root = _dirs.NewRoot();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        string port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        string unit = "lw-test-no-such-" + Guid.NewGuid().ToString("N") + ".service";
        string other = "/lw-test-other-" + Guid.NewGuid().ToString("N") + ".scope";
        (string config, string state, _) = Files(H.RuntimeJson(address: "http://127.0.0.1:" + port, unit: unit));
        (LaunchRefusedException ex, int received) = await RefusedWhileAcceptingAsync(listener, async () => await H.LaunchAsync(root, Touching(H.OpencodeSuccess), (config, state), o =>
        {
            o.Opencode = "v2";
            o.ServerListener = ListenerIdentity.Cgroup(other);
        }));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        if (ex.Message == "opencode 2 server at http://127.0.0.1:" + port + " does not answer; start " + unit)
        {
            // The timeout may name the check's pending finding after it ("; the listener check had not passed: ...").
            Assert.StartsWith("no answer within 5 s", ex.Detail, StringComparison.Ordinal);
        }
        else
        {
            // Not held is transient (#332): the refusal names the first connection's finding, then the new connection's.
            Assert.Equal("cannot verify the process listening on http://127.0.0.1:" + port + ": " + ex.Detail, ex.Message);
            Assert.Matches(@"^the server side of this connection \(inode [0-9]+\) is not an open socket of a process in cgroup "
                           + Regex.Escape(other + "; checked again on a new connection: ") + ".+$", ex.Detail);
        }

        Assert.Equal(0, received);
        AssertNothingWritten(root, state);
    }

    /// <summary>
    /// Runs <paramref name="launch"/>, which must be refused, while <paramref name="listener"/> accepts the probe's
    /// connection: the refusal and the bytes the accepted connection read.
    /// </summary>
    private static async Task<(LaunchRefusedException Refused, int Received)> RefusedWhileAcceptingAsync(TcpListener listener, Func<Task> launch)
    {
        Task<int> received = ReceivedBytesAsync(listener, TimeSpan.FromSeconds(10), connectionExpected: true);
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(launch);
        return (ex, await received);
    }

    /// <summary>
    /// Accepts one connection on <paramref name="listener"/> and reads it to its end: the number of bytes the client
    /// wrote. When none comes within <paramref name="wait"/>: 0 if <paramref name="connectionExpected"/> is false,
    /// else the test fails (the check that reached the holder ran on an accepted connection, so one must have come).
    /// </summary>
    private static async Task<int> ReceivedBytesAsync(TcpListener listener, TimeSpan wait, bool connectionExpected)
    {
        Socket? pending;
        using (CancellationTokenSource accept = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
        {
            accept.CancelAfter(wait);
            try
            {
                pending = await listener.AcceptSocketAsync(accept.Token);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                pending = null;
            }
        }

        Assert.True(pending is not null || !connectionExpected, "no connection came within " + wait.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s");
        if (pending is null)
        {
            return 0;
        }

        using Socket accepted = pending;
        byte[] buffer = new byte[4096];
        int total = 0;
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            int n;
            while ((n = await accepted.ReceiveAsync(buffer, SocketFlags.None, cts.Token)) > 0)
            {
                total += n;
            }
        }
        catch (SocketException)
        {
            // A reset ends the connection too; what was read before it counts.
        }

        return total;
    }

    // ---- m1: no quota read before the v2 checks ----

    /// <summary>
    /// A price book (the user's, under a temp XDG_CONFIG_HOME: quota routing is honoured only there) whose provider mmx is
    /// a subscription with a MiniMax quota adapter at <paramref name="quotaUrl"/>; and the environment of the launch:
    /// that XDG_CONFIG_HOME, a temp XDG_CACHE_HOME (returned) and the provider's key. The launch's config directory
    /// <paramref name="config"/> gets the test context windows (mmx/m1's among them), as RunAsyncGolden's own has.
    /// </summary>
    private async Task<(string Cache, (string Name, string? Value)[] Environment)> QuotaSetupAsync(string quotaUrl, string config)
    {
        await File.WriteAllTextAsync(Path.Combine(config, ContextLine.FileName), RunAsyncGolden.TestWindows, TestContext.Current.CancellationToken);
        string xdg = _dirs.Create("lw-oc2c-xdg");
        _ = Directory.CreateDirectory(Path.Combine(xdg, "lean-worker"));
        await File.WriteAllTextAsync(Path.Combine(xdg, "lean-worker", "prices.json"), """
            {"rates":{"USD":1},
             "providers":{"mmx":{"billing":"subscription","keyEnv":"@KEY@","quota":{"adapter":"minimax","url":"@URL@"}}},
             "models":{"mmx/m1":{"input":1,"output":1}}}
            """.Replace("@KEY@", QuotaKeyEnv, StringComparison.Ordinal).Replace("@URL@", quotaUrl, StringComparison.Ordinal), TestContext.Current.CancellationToken);
        string cache = _dirs.Create("lw-oc2c-quota-cache");
        return (cache, [("XDG_CONFIG_HOME", xdg), ("XDG_CACHE_HOME", cache), (QuotaKeyEnv, "k")]);
    }

    [Fact]
    public async Task A_v2_run_on_a_quota_model_refused_with_8_reads_no_quota_and_leaves_the_quota_cache_emptyAsync()
    {
        string root = _dirs.NewRoot();
        await using QuotaServer quota = new(QuotaServer.Minimax(80));
        (string config, string state, _) = Files(H.RuntimeJson());
        (string cache, (string Name, string? Value)[] environment) = await QuotaSetupAsync(quota.Url, config);
        using H.InfoHandler server = new(HttpStatusCode.Unauthorized, "{}");

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await H.LaunchAsync(root, Touching(H.OpencodeSuccess), (config, state), o =>
        {
            o.Model = "mmx/m1";
            o.Opencode = "v2";
            o.ServerHandler = server;
        }, environment: environment));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(1, server.Calls);
        Assert.Equal(0, quota.Requests);
        Assert.Empty(Directory.EnumerateFileSystemEntries(cache));
        AssertNothingWritten(root, state);
    }

    /// <summary>
    /// The control of the case above: the same model and quota on v1 does read the quota and writes the cache, so the
    /// empty cache there is the order of the checks, not a setup that never reaches the quota.
    /// </summary>
    [Fact]
    public async Task The_same_quota_model_on_v1_reads_its_quota_and_writes_the_cacheAsync()
    {
        string root = _dirs.NewRoot();
        await using QuotaServer quota = new(QuotaServer.Minimax(80));
        (string config, string state, _) = Files(H.RuntimeJson());
        (string cache, (string Name, string? Value)[] environment) = await QuotaSetupAsync(quota.Url, config);

        (int code, string stdout) = await H.LaunchAsync(root, H.OpencodeSuccess, (config, state), o =>
        {
            o.Model = "mmx/m1";
            o.Opencode = "v1";
        }, environment: environment);

        Assert.Equal(0, code);
        Assert.Equal("success", RunAsyncGolden.Summary(RunAsyncGolden.RunDirFrom(stdout))["status"]!.GetValue<string>());
        Assert.True(quota.Requests > 0, "the quota was not read");
        Assert.True(File.Exists(Path.Combine(cache, "lean-worker", "quota-mmx.json")), "no quota cache in " + cache);
    }

    // ---- m3: the password file outside the v2 home ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_password_file_inside_the_v2_home_exits_2_and_never_calls_the_serverAsync(bool throughSymlink)
    {
        string root = _dirs.NewRoot();
        (string config, string state, string home) = Files(H.RuntimeJson(passwordFile: "<PW>"));
        string inside = Path.Combine(home, "secret", "server.password");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        await File.WriteAllTextAsync(inside, H.PasswordText + "\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(inside, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string named = inside;
        if (throughSymlink)
        {
            named = Path.Combine(_dirs.Create("lw-oc2c-pwlink"), "server.password");
            _ = File.CreateSymbolicLink(named, inside);
        }

        string file = Path.Combine(config, RuntimeConfig.FileName);
        string json = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(file, json.Replace("<PW>", named, StringComparison.Ordinal), TestContext.Current.CancellationToken);
        using H.InfoHandler server = H.Version("2.4.2");

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await H.LaunchAsync(root, Touching(H.OpencodeSuccess), (config, state), o =>
        {
            o.Opencode = "v2";
            o.ServerHandler = server;
        }));

        Assert.IsNotType<LaunchRefusedException>(ex);
        Assert.StartsWith("the opencode 2 password file " + named + " (real path ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(") is inside the v2 home " + home, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(H.PasswordText, ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, server.Calls);
        AssertNothingWritten(root, state);
    }
}
