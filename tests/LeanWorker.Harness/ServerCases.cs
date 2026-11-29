using System.Globalization;
using Xunit;

namespace LeanWorker.Harness;

/// <summary>
/// Phase-1 cases of spec section 11 against the real opencode binary in a temp home: HX-S3-info, HX-S5-fresh-db,
/// HX-H2-v1-untouched. Each case records the v1 sentinel before anything starts and reports it at its end (the hard
/// protection is the read-only check of <see cref="HarnessHome.Create"/>, issue #181); the class
/// stops (or, after a failure, kills) the server on dispose.
/// </summary>
public sealed class ServerCases : IAsyncDisposable
{
    private readonly V1Sentinel _sentinel = new();
    private readonly RealHomeListing _realHome = new();
    private readonly HarnessHome _home;
    private readonly StubModel _stub;
    private OpencodeServer? _server;

    /// <summary>
    /// A fresh temp home whose config points at a fresh stub model.
    /// </summary>
    public ServerCases()
    {
        _home = HarnessHome.Create();
        _stub = StubModel.Start();
        _home.WriteConfig(_stub.BaseUrl);
    }

    /// <summary>
    /// Spec S3: /api/info answers with the binary's version given the password, and 401 without it.
    /// </summary>
    [Fact]
    public async Task HX_S3_infoAsync()
    {
        OpencodeServer server = await StartServerAsync();

        (int status, string? version) = await server.InfoAsync(withPassword: true, TestContext.Current.CancellationToken);
        Assert.Equal(200, status);
        Assert.Equal(OpencodeBinary.Version, version);

        (int anonymous, _) = await server.InfoAsync(withPassword: false, TestContext.Current.CancellationToken);
        Assert.Equal(401, anonymous);

        await FinishAsync();
    }

    /// <summary>
    /// Spec S5: the server starts on a fresh database under the temp home's XDG_DATA_HOME/opencode, and nothing is
    /// created under the real home.
    /// </summary>
    [Fact]
    public async Task HX_S5_fresh_dbAsync()
    {
        string dataDir = Path.Combine(_home.DataHome, "opencode");
        Assert.False(Directory.Exists(dataDir), "the temp home already has " + dataDir + " before the start");

        _ = await StartServerAsync();

        string[] databases = await WaitForDatabasesAsync(dataDir, TimeSpan.FromSeconds(15));
        Assert.True(databases.Length > 0, "no database file (*.db) under " + dataDir + " after the server started:\n" + _server!.Output);

        await FinishAsync();
        _ = _realHome.Report();
    }

    /// <summary>
    /// Spec 0.2 / H2: one run through the server against the stub reaches the stub once and leaves the v1 files of
    /// the real home as they were.
    /// </summary>
    [Fact]
    public async Task HX_H2_v1_untouchedAsync()
    {
        OpencodeServer server = await StartServerAsync();

        OpencodeClient.Result run = await OpencodeClient.RunAsync(
            _home,
            OpencodeBinary.Require(OpencodeBinary.Version),
            ["run", "--server", server.Url.ToString().TrimEnd('/'), "--format", "json", "PROMPT_TOKENS=1000 hi"],
            TimeSpan.FromSeconds(120),
            TestContext.Current.CancellationToken);

        string seen = "exit " + run.ExitCode.ToString(CultureInfo.InvariantCulture) + "\nstdout:\n" + run.Stdout + "\nstderr:\n" + run.Stderr + "\nserver:\n" + server.Output;
        Assert.True(run.ExitCode is 0, "opencode run failed: " + seen);
        IReadOnlyList<string> agentCalls = _stub.AgentBodies;
        Assert.True(
            agentCalls.Count is 1,
            "the stub saw " + agentCalls.Count.ToString(CultureInfo.InvariantCulture) + " agent calls ("
                + _stub.Calls.ToString(CultureInfo.InvariantCulture) + " calls in all), expected 1: " + seen);
        Assert.Contains("PROMPT_TOKENS=1000", agentCalls[0], StringComparison.Ordinal);

        await FinishAsync();
        _ = _realHome.Report();
    }

    /// <summary>
    /// Stops what the case started: the server is killed with its tree when the case failed, else stopped.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _stub.DisposeAsync();
        _home.Dispose();
    }

    private static async Task<string[]> WaitForDatabasesAsync(string dataDir, TimeSpan limit)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            string[] found = Directory.Exists(dataDir) ? Directory.GetFiles(dataDir, "*.db", SearchOption.AllDirectories) : [];
            if (found.Length > 0 || TimeProvider.System.GetElapsedTime(start) >= limit)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, TestContext.Current.CancellationToken);
        }
    }

    private async Task<OpencodeServer> StartServerAsync()
    {
        string binary = OpencodeBinary.Require(OpencodeBinary.Version);
        _server = OpencodeServer.Start(_home, binary);
        await _server.WaitUntilAnsweringAsync(TestContext.Current.CancellationToken);
        return _server;
    }

    private async Task FinishAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync(TestContext.Current.CancellationToken);
        }

        _ = _sentinel.Report();
    }
}
