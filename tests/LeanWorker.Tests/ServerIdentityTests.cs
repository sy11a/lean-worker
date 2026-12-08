using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec S6; round 3 minor 6, round 4 F): <see cref="ServerIdentity"/> is the server process, its pid and its
/// start time; an unreadable start time is never the same process. On a verified connection the pid is the process
/// the listener check saw holding the server side of a connection opened for <c>GET /api/info</c> alone: a pid in the
/// answer that is not that holder is refused (exit 8), and each read checks a connection of its own. The server is an
/// <see cref="HttpListener"/> of this process, so this process is the holder.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class ServerIdentityTests
{
    [Theory]
    [InlineData(100L, 5000L, 100L, 5000L, true)]
    [InlineData(100L, 5000L, 101L, 5000L, false)]
    [InlineData(100L, 5000L, 100L, 5001L, false)]
    [InlineData(100L, 5000L, 100L, null, false)]
    [InlineData(100L, null, 100L, 5000L, false)]
    [InlineData(100L, null, 100L, null, false)]
    public void The_same_process_is_the_same_pid_and_the_same_readable_start_time(long pid, long? start, long nowPid, long? nowStart, bool same) =>
        Assert.Equal(same, new ServerIdentity(pid, start).IsSameProcess(new ServerIdentity(nowPid, nowStart)));

    [Fact]
    public void The_identity_as_logged_names_an_unreadable_start_time()
    {
        Assert.Equal("pid 100, start 5000", new ServerIdentity(100, 5000).ToString());
        Assert.Equal("pid 100, start time unreadable", new ServerIdentity(100, StartTicks: null).ToString());
    }

    /// <summary>
    /// A loopback server of this process answering every request with <c>{version, pid}</c>.
    /// </summary>
    private sealed class InfoServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly object _serving = new();
        private bool _closed;

        public InfoServer(long pid)
        {
            Port = RunHardeningOpencode2Tests.FreePort();
            _listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
            _listener.Start();
            byte[] body = Encoding.UTF8.GetBytes("{\"version\":\"2.4.2\",\"pid\":" + pid.ToString(CultureInfo.InvariantCulture) + "}");
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync();
                    }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                    {
                        return;
                    }

                    Answer(context, body);
                }
            }, CancellationToken.None);
        }

        public string Port { get; }

        public Uri Url => new("http://127.0.0.1:" + Port);

        /// <summary>
        /// Closing the listener ends the serving loop.
        /// </summary>
        public void Dispose()
        {
            lock (_serving)
            {
                _closed = true;
                _listener.Close();
            }
        }

        // Never while the listener closes: Close() also closes responses, and doing that while one is written can end
        // the test process (issue #360).
        private void Answer(HttpListenerContext context, byte[] body)
        {
            lock (_serving)
            {
                if (_closed)
                {
                    return;
                }

                // No idle keep-alive connection is left reading when the listener closes (#360).
                context.Response.KeepAlive = false;
                context.Response.ContentType = "application/json";
                context.Response.OutputStream.Write(body);
                context.Response.Close();
            }
        }
    }

    private static async Task<Opencode2Api> VerifiedAsync(InfoServer server)
    {
        V2Connection connection = await new ServerProbe(listener: ListenerIdentity.Process(Environment.ProcessId))
            .ConnectAsync(server.Url, "pw", "lean-worker-opencode2.service", TestContext.Current.CancellationToken);
        Assert.True(connection.IsVerified);
        return new Opencode2Api(connection);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task The_pid_comes_from_the_holder_of_a_connection_of_its_own_for_every_readAsync()
    {
        using InfoServer server = new(Environment.ProcessId);
        using Opencode2Api api = await VerifiedAsync(server);

        ServerIdentity first = await api.ServerIdentityAsync(TestContext.Current.CancellationToken);
        ServerIdentity second = await api.ServerIdentityAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Environment.ProcessId, first.Pid);
        _ = Assert.NotNull(first.StartTicks);
        Assert.True(first.IsSameProcess(second));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_pid_in_the_answer_that_is_not_the_holder_is_refused_exit_8Async()
    {
        using InfoServer server = new(1);
        using Opencode2Api api = await VerifiedAsync(server);

        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await api.ServerIdentityAsync(TestContext.Current.CancellationToken));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Contains("the server gives pid 1", ex.Detail, StringComparison.Ordinal);
        Assert.Contains(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), ex.Detail, StringComparison.Ordinal);
    }
}
