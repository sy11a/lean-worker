using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The server and version checks (spec S3, S4, V1) over a fake HTTP handler: <c>GET /api/info</c> with HTTP Basic
/// <c>opencode:&lt;password&gt;</c>; no answer, a refused connection, 401, 403, another status or an answer without a
/// string version exit 8 with S4's texts; a version not listed exits 9 with V1's text; the answer is read up to 64 KiB.
/// </summary>
public sealed class ServerProbeTests
{
    private const string Unit = "lean-worker-opencode2.service";
    private const string Password = "pw-7d1e";
    private const string Down = "opencode 2 server at http://127.0.0.1:4296 does not answer; start lean-worker-opencode2.service";
    private const string NoVersion = "opencode 2 server at http://127.0.0.1:4296 gave no version on /api/info; check that lean-worker-opencode2.service runs opencode 2";

    private static readonly Uri _url = new("http://127.0.0.1:4296");

    /// <summary>
    /// A handler that answers every request with <paramref name="answer"/> and keeps the requests it saw.
    /// </summary>
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return await answer(request, cancellationToken);
        }
    }

    private static FakeHandler Answer(HttpStatusCode status, string body = "") =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

    private static FakeHandler Answer(byte[] body) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));

    private static FakeHandler Hanging()
    {
        return new(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
    }

    private static async Task<string> VersionAsync(HttpMessageHandler handler)
    {
        string version = await new ServerProbe(handler).VersionAsync(_url, Password, Unit, TestContext.Current.CancellationToken);
        Assert.NotEmpty(version);
        return version;
    }

    private static async Task<LaunchRefusedException> RefusedAsync(HttpMessageHandler handler, string message, TimeSpan? timeout = null)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await new ServerProbe(handler, timeout).VersionAsync(_url, Password, Unit, TestContext.Current.CancellationToken));
        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal(message, ex.Message);
        Assert.DoesNotContain(Password, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, ex.Detail ?? string.Empty, StringComparison.Ordinal);
        return ex;
    }

    // ---- the request ----

    [Fact]
    public async Task The_probe_sends_GET_api_info_with_basic_auth_of_the_user_opencodeAsync()
    {
        using FakeHandler handler = Answer(HttpStatusCode.OK, "{\"version\":\"2.4.2\"}");

        Assert.Equal("2.4.2", await VersionAsync(handler));

        HttpRequestMessage request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("http://127.0.0.1:4296/api/info"), request.RequestUri);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("opencode:" + Password, Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
    }

    [Fact]
    public void The_default_timeout_is_5_seconds_and_the_body_limit_64_KiB()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), ServerProbe.DefaultTimeout);
        Assert.Equal(65536, ServerProbe.MaxBody);
    }

    [Theory]
    [InlineData("http://127.0.0.1:4296", "http://127.0.0.1:4296")]
    [InlineData("http://127.0.0.1:4296/", "http://127.0.0.1:4296")]
    [InlineData("http://[::1]:5000/", "http://[::1]:5000")]
    public void The_address_is_shown_as_scheme_host_and_port(string address, string shown) =>
        Assert.Equal(shown, ServerProbe.Shown(new Uri(address)));

    [Fact]
    public void The_down_message_is_S4s_text() =>
        Assert.Equal(Down, ServerProbe.DownMessage(new Uri("http://127.0.0.1:4296/"), Unit));

    // ---- exit 8: no answer ----

    [Fact]
    public async Task No_answer_within_the_timeout_is_server_downAsync()
    {
        using FakeHandler handler = Hanging();

        LaunchRefusedException ex = await RefusedAsync(handler, Down, TimeSpan.FromMilliseconds(200));

        Assert.Contains("no answer within 0.2 s", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_that_never_ends_within_the_timeout_is_server_downAsync()
    {
        using FakeHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEndingStream()) }));

        LaunchRefusedException ex = await RefusedAsync(handler, Down, TimeSpan.FromMilliseconds(200));

        Assert.Contains("no answer within", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_connection_is_server_downAsync()
    {
        using FakeHandler handler = new((_, _) => throw new HttpRequestException("Connection refused (127.0.0.1:4296)", new SocketException((int)SocketError.ConnectionRefused)));

        LaunchRefusedException ex = await RefusedAsync(handler, Down);

        Assert.Contains("Connection refused", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_real_loopback_port_nothing_listens_on_is_server_downAsync()
    {
        string port;
        using (TcpListener probe = new(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        }

        Uri address = new("http://127.0.0.1:" + port);
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () =>
            await new ServerProbe().VersionAsync(address, Password, Unit, TestContext.Current.CancellationToken));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
        Assert.Equal("opencode 2 server at http://127.0.0.1:" + port + " does not answer; start " + Unit, ex.Message);
    }

    [Fact]
    public async Task An_io_error_is_server_downAsync()
    {
        using FakeHandler handler = new((_, _) => throw new IOException("reset by peer"));

        Assert.Contains("reset by peer", (await RefusedAsync(handler, Down)).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancellation_by_the_caller_is_not_a_refusalAsync()
    {
        using CancellationTokenSource cts = new();
        using FakeHandler handler = new(async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new ServerProbe(handler).VersionAsync(_url, Password, Unit, cts.Token));
    }

    // ---- exit 8: an HTTP error ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    public async Task A_refused_password_is_server_downAsync(HttpStatusCode status, string code)
    {
        using FakeHandler handler = Answer(status, "{\"version\":\"2.4.2\"}");

        LaunchRefusedException ex = await RefusedAsync(handler, Down);

        Assert.Equal($"the server refused the password (HTTP {code}); check the password file", ex.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    [InlineData(HttpStatusCode.NotFound, "404")]
    [InlineData(HttpStatusCode.Found, "302")]
    [InlineData(HttpStatusCode.NoContent, "204")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "503")]
    public async Task Another_http_status_is_server_downAsync(HttpStatusCode status, string code)
    {
        using FakeHandler handler = Answer(status, "{\"version\":\"2.4.2\"}");

        LaunchRefusedException ex = await RefusedAsync(handler, Down);

        Assert.Equal($"GET /api/info answered HTTP {code}", ex.Detail);
    }

    // ---- exit 8: no version ----

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":\"opencode\"}")]
    [InlineData("{\"version\":\"\"}")]
    [InlineData("{\"version\":2}")]
    [InlineData("{\"version\":null}")]
    [InlineData("{\"version\":[\"2.4.2\"]}")]
    [InlineData("[{\"version\":\"2.4.2\"}]")]
    [InlineData("\"2.4.2\"")]
    [InlineData("2")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("<html>ok</html>")]
    [InlineData("{\"version\":\"2.4.2\",\"version\":\"2.4.2\"}")]
    [InlineData("{\"version\":\"2.4.2\",\"version\":\"9.9.9\"}")]
    [InlineData("{\"version\":\"2.4.2\",\"\\u0076ersion\":\"2.4.2\"}")]
    [InlineData("{\"version\":\"2.4.2\",\"build\":{\"commit\":\"a\",\"commit\":\"b\"}}")]
    public async Task An_answer_without_a_string_version_is_server_down_with_the_no_version_textAsync(string body)
    {
        using FakeHandler handler = Answer(HttpStatusCode.OK, body);

        LaunchRefusedException ex = await RefusedAsync(handler, NoVersion);

        Assert.Equal("the answer is not a JSON object with a non-empty string \"version\"", ex.Detail);
    }

    // ---- the 64 KiB limit ----

    private static byte[] PaddedTo(int size)
    {
        const string Head = "{\"version\":\"2.4.2\",\"pad\":\"";
        const string Tail = "\"}";
        return Encoding.UTF8.GetBytes(Head + new string('x', size - Head.Length - Tail.Length) + Tail);
    }

    [Fact]
    public async Task An_answer_of_exactly_64_KiB_is_readAsync()
    {
        byte[] body = PaddedTo(ServerProbe.MaxBody);
        Assert.Equal(65536, body.Length);
        using FakeHandler handler = Answer(body);

        Assert.Equal("2.4.2", await VersionAsync(handler));
    }

    [Theory]
    [InlineData(65537)]
    [InlineData(1048576)]
    public async Task An_answer_over_64_KiB_is_server_downAsync(int size)
    {
        using FakeHandler handler = Answer(PaddedTo(size));

        LaunchRefusedException ex = await RefusedAsync(handler, Down);

        Assert.Equal("the /api/info answer is larger than 65536 bytes", ex.Detail);
    }

    // ---- exit 9: the version ----

    [Fact]
    public async Task A_listed_version_passes_the_checkAsync()
    {
        using FakeHandler handler = Answer(HttpStatusCode.OK, "{\"version\":\"2.4.2\",\"name\":\"opencode\"}");
        string version = await VersionAsync(handler);

        ServerProbe.CheckVersion(version, OpencodeVersions.ForTest(["2.4.2"]), _url);
    }

    [Fact]
    public async Task A_version_the_shipped_list_lacks_is_refused_with_exit_9_and_V1s_textAsync()
    {
        using FakeHandler handler = Answer(HttpStatusCode.OK, "{\"version\":\"2.4.2\"}");
        string version = await VersionAsync(handler);

        LaunchRefusedException ex = Assert.Throws<LaunchRefusedException>(() => ServerProbe.CheckVersion(version, OpencodeVersions.Shipped(), _url));

        Assert.Equal(LaunchRefused.VersionRefused, ex.ExitCode);
        Assert.Equal("opencode 2 server at http://127.0.0.1:4296 runs version 2.4.2, which is not accepted (opencode-versions.json accepts: none yet)", ex.Message);
    }

    [Fact]
    public void A_version_a_non_empty_list_lacks_names_the_list()
    {
        LaunchRefusedException ex = Assert.Throws<LaunchRefusedException>(() => ServerProbe.CheckVersion("2.4.2", OpencodeVersions.ForTest(["2.4.1", "2.4.3"]), _url));

        Assert.Equal(LaunchRefused.VersionRefused, ex.ExitCode);
        Assert.Equal("opencode 2 server at http://127.0.0.1:4296 runs version 2.4.2, which is not accepted (opencode-versions.json accepts: 2.4.1, 2.4.3)", ex.Message);
    }

    [Fact]
    public void A_long_version_is_cut_to_64_characters_in_the_message()
    {
        string version = new('9', 100);

        LaunchRefusedException ex = Assert.Throws<LaunchRefusedException>(() => ServerProbe.CheckVersion(version, OpencodeVersions.Shipped(), _url));

        Assert.Contains("runs version " + new string('9', 64) + "..., which", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('9', 65), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_version_with_control_characters_is_escaped_in_the_message()
    {
        string version = "2.4.2" + (char)0x0a + (char)0x1b + "[31mok";

        LaunchRefusedException ex = Assert.Throws<LaunchRefusedException>(() => ServerProbe.CheckVersion(version, OpencodeVersions.Shipped(), _url));

        Assert.DoesNotContain((char)0x0a, ex.Message);
        Assert.DoesNotContain((char)0x1b, ex.Message);
        Assert.Contains("2.4.2\\u000A\\u001B[31mok", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_version_close_to_a_listed_one_is_refused() =>
        Assert.Equal(LaunchRefused.VersionRefused, Assert.Throws<LaunchRefusedException>(() => ServerProbe.CheckVersion("2.4.2 ", OpencodeVersions.ForTest(["2.4.2"]), _url)).ExitCode);

    [Fact]
    public void A_refusal_carries_only_exit_8_or_9()
    {
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => new LaunchRefusedException(2, "x"));
        Assert.Equal(8, LaunchRefused.ServerDown);
        Assert.Equal(9, LaunchRefused.VersionRefused);
    }

    /// <summary>
    /// A body stream that waits on every read until it is cancelled.
    /// </summary>
    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
