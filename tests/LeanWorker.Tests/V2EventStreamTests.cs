using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// P3-04 (spec L2, L3; minors 2 and 3 of round 1): <c>GET /api/event</c> as <see cref="V2EventStream"/> reads it: the
/// SSE framing, the bounded line reader (a line counted in bytes, failing as soon as <c>maxBody</c> bytes of it arrived
/// without its end), the strict parse of each event, a refused password as exit 8 and any other non-200 carrying its
/// <see cref="LaunchException.HttpStatus"/>.
/// </summary>
public sealed class V2EventStreamTests
{
    private static readonly Uri _url = new("http://127.0.0.1:4296");

    private sealed class Answering(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer());
    }

    /// <summary>
    /// A stream that gives <paramref name="bytes"/> and then nothing, ever (a server that sends a line without its end).
    /// </summary>
    private sealed class StalledStream(byte[] bytes) : Stream
    {
        private int _at;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at < bytes.Length)
            {
                int n = Math.Min(buffer.Length, bytes.Length - _at);
                bytes.AsMemory(_at, n).CopyTo(buffer);
                _at += n;
                return n;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<List<string>> LinesAsync(Stream stream, int maxBody)
    {
        V2EventStream.LineReader reader = new(stream, maxBody);
        List<string> lines = [];
        while (await reader.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
        {
            lines.Add(line);
        }

        return lines;
    }

    private static async Task<List<JsonObject>> EventsAsync(HttpResponseMessage answer)
    {
        using Answering handler = new(() => answer);
        using Opencode2Api api = new(V2Connection.ForTest(_url, "pw", "lean-worker-opencode2.service", "2.4.2", handler));
        List<JsonObject> events = [];
        await foreach (JsonObject evt in api.EventsAsync(TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        return events;
    }

    // ---- framing ----

    [Fact]
    public void Data_lines_are_joined_until_the_blank_line_and_other_fields_carry_nothing()
    {
        StringBuilder data = new();
        string[] lines = ["event: message", ": a comment", "id: 7", "data: {\"type\":", "data:\"x\"}", "retry: 10", string.Empty, string.Empty];
        string?[] framed = [.. lines.Select(l => V2EventStream.Frame(data, l, 1024))];

        Assert.Equal([null, null, null, null, null, null, "{\"type\":\n\"x\"}", null], framed);
    }

    [Fact]
    public void An_event_larger_than_the_cap_fails()
    {
        StringBuilder data = new();
        _ = V2EventStream.Frame(data, "data: 12345", 10);

        _ = Assert.Throws<LaunchException>(() => V2EventStream.Frame(data, "data: 67890", 10));
    }

    // ---- the line reader ----

    [Fact]
    public async Task Lines_end_at_lf_cr_or_cr_lf_and_a_leading_bom_is_droppedAsync()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. "a\r\nb\rc\n\nd"u8];

        Assert.Equal(["a", "b", "c", string.Empty, "d"], await LinesAsync(new MemoryStream(bytes), 64));
    }

    [Fact]
    public async Task A_line_is_counted_in_bytes_not_charactersAsync()
    {
        byte[] fits = Encoding.UTF8.GetBytes(new string('é', 5) + "\n");
        byte[] over = Encoding.UTF8.GetBytes(new string('é', 6) + "\n");

        Assert.Equal([new string('é', 5)], await LinesAsync(new MemoryStream(fits), 10));
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await LinesAsync(new MemoryStream(over), 10));
        Assert.Contains("larger than 10 bytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_line_over_the_cap_without_its_end_fails_as_soon_as_the_cap_arrived_without_waiting_for_moreAsync()
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        V2EventStream.LineReader reader = new(new StalledStream(new byte[40_000]), 32_768);

        _ = await Assert.ThrowsAsync<LaunchException>(async () => await reader.ReadLineAsync(limit.Token));
    }

    // ---- the strict parse ----

    [Theory]
    [InlineData("""{"type":"a","type":"b"}""")]
    [InlineData("""{"type":"a","data":{"k":1,"k":2}}""")]
    [InlineData("""["type"]""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"type":1}""")]
    [InlineData("""{"type":"a",}""")]
    [InlineData("not json")]
    public void An_event_that_is_not_strict_json_with_a_string_type_is_refused(string data)
    {
        LaunchException ex = Assert.Throws<LaunchException>(() => V2EventStream.EventOf(data));

        Assert.Null(ex.HttpStatus);
    }

    [Fact]
    public void A_strict_event_with_a_type_is_read() =>
        Assert.Equal("session.idle", V2EventStream.EventOf("""{"type":"session.idle","data":{"sessionID":"s"}}""")["type"]!.GetValue<string>());

    // ---- the answer's status ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_refused_password_is_exit_8Async(HttpStatusCode status)
    {
        LaunchRefusedException ex = await Assert.ThrowsAsync<LaunchRefusedException>(async () => await EventsAsync(new HttpResponseMessage(status)));

        Assert.Equal(LaunchRefused.ServerDown, ex.ExitCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task Another_status_carries_its_codeAsync(HttpStatusCode status)
    {
        LaunchException ex = await Assert.ThrowsAsync<V2StatusException>(async () => await EventsAsync(new HttpResponseMessage(status)));

        Assert.Equal((int)status, ex.HttpStatus ?? -1);
        Assert.IsNotType<LaunchRefusedException>(ex);
    }

    [Fact]
    public async Task A_200_stream_gives_its_events_in_orderAsync()
    {
        using HttpResponseMessage answer = new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"type\":\"server.connected\"}\n\n: ping\n\ndata: {\"type\":\"session.idle\",\ndata: \"data\":{\"sessionID\":\"s\"}}\n\n", Encoding.UTF8, "text/event-stream"),
        };

        List<JsonObject> events = await EventsAsync(answer);

        Assert.Equal(["server.connected", "session.idle"], events.Select(e => e["type"]!.GetValue<string>()), StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_bad_event_on_a_200_stream_is_a_launch_exception_without_a_statusAsync()
    {
        using HttpResponseMessage answer = new(HttpStatusCode.OK) { Content = new StringContent("data: {\"type\":\"a\",\"type\":\"b\"}\n\n", Encoding.UTF8, "text/event-stream") };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await EventsAsync(answer));

        Assert.Null(ex.HttpStatus);
    }
}
