using System.Globalization;
using System.Net;
using Xunit;

namespace LeanWorker.Tests;

/// <summary>
/// The shipped tarball download (spec 0.5) over a fake HTTP handler: https only, redirects followed only to https and
/// at most <see cref="TarballDownload.MaxRedirects"/> of them, a 200 required, the size cap held with or without a
/// declared length, and the time cap reported as a <see cref="LaunchException"/>. No network.
/// </summary>
public sealed class TarballDownloadTests
{
    private static readonly Uri _url = new("https://registry.example/pkg/-/pkg-1.0.0.tgz");
    private static readonly byte[] _body = [1, 2, 3, 4, 5, 6, 7, 8];

    /// <summary>
    /// A handler that answers each request with <paramref name="answer"/> and keeps the URLs it was asked for. The
    /// download disposes it after the fetch; the test's own dispose is a second, harmless one.
    /// </summary>
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            return await answer(request, cancellationToken);
        }
    }

    /// <summary>
    /// Content that does not declare its length (no Content-Length), like a chunked answer.
    /// </summary>
    private sealed class UnsizedContent(byte[] bytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await stream.WriteAsync(bytes, TestContext.Current.CancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static HttpResponseMessage Unsized(byte[] body) => new(HttpStatusCode.OK) { Content = new UnsizedContent(body) };

    private static HttpResponseMessage Redirect(string? location, HttpStatusCode status = HttpStatusCode.Found)
    {
        HttpResponseMessage response = new(status);
        if (location is not null)
        {
            // On Unix "/x" with RelativeOrAbsolute is an absolute file URI, so the kind is chosen explicitly.
            response.Headers.Location = new Uri(location, location.Contains("://", StringComparison.Ordinal) ? UriKind.Absolute : UriKind.Relative);
        }

        return response;
    }

    /// <summary>
    /// A handler that answers the requests in order with <paramref name="answers"/>.
    /// </summary>
    private static FakeHandler Sequence(params Func<HttpResponseMessage>[] answers)
    {
        int next = 0;
        return new((_, _) => Task.FromResult(answers[next++]()));
    }

    private static FakeHandler Hanging()
    {
        return new(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            return Ok(_body);
        });
    }

    private static async Task<byte[]> FetchAsync(FakeHandler handler, Uri? url = null, long maxBytes = 1024)
    {
        await using MemoryStream destination = new();
        await new TarballDownload(() => handler).FetchAsync(url ?? _url, destination, maxBytes, TestContext.Current.CancellationToken);
        return destination.ToArray();
    }

    private static async Task<string> RefusedAsync(FakeHandler handler, Uri? url = null, long maxBytes = 1024)
    {
        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () => await FetchAsync(handler, url, maxBytes));
        return ex.Message;
    }

    [Fact]
    public async Task A_200_body_is_copied_to_the_destinationAsync()
    {
        using FakeHandler handler = Sequence(() => Ok(_body));

        Assert.Equal(_body, await FetchAsync(handler));
        Assert.Equal([_url], handler.Requested);
    }

    [Fact]
    public async Task A_body_exactly_at_the_cap_is_copiedAsync()
    {
        using FakeHandler handler = Sequence(() => Ok(_body));

        Assert.Equal(_body, await FetchAsync(handler, maxBytes: _body.Length));
    }

    [Fact]
    public async Task A_redirect_chain_to_https_is_followedAsync()
    {
        using FakeHandler handler = Sequence(
            () => Redirect("https://cdn.example/a", HttpStatusCode.MovedPermanently),
            () => Redirect("https://cdn2.example/b", HttpStatusCode.TemporaryRedirect),
            () => Ok(_body));

        Assert.Equal(_body, await FetchAsync(handler));
        Assert.Equal([_url, new Uri("https://cdn.example/a"), new Uri("https://cdn2.example/b")], handler.Requested);
    }

    [Fact]
    public async Task A_relative_Location_is_resolved_against_the_current_urlAsync()
    {
        using FakeHandler handler = Sequence(
            () => Redirect("https://cdn.example/dir/first"),
            () => Redirect("second.tgz"),
            () => Redirect("/root/third.tgz"),
            () => Ok(_body));

        Assert.Equal(_body, await FetchAsync(handler));
        Assert.Equal(
            [_url, new Uri("https://cdn.example/dir/first"), new Uri("https://cdn.example/dir/second.tgz"), new Uri("https://cdn.example/root/third.tgz")],
            handler.Requested);
    }

    [Fact]
    public async Task A_redirect_to_http_is_refused_without_requesting_itAsync()
    {
        using FakeHandler handler = Sequence(() => Redirect("http://cdn.example/pkg.tgz"));

        string message = await RefusedAsync(handler);

        Assert.Contains("led to http://cdn.example/pkg.tgz, which is not https", message, StringComparison.Ordinal);
        Assert.Equal([_url], handler.Requested);
    }

    [Fact]
    public async Task An_http_url_is_refused_before_any_requestAsync()
    {
        using FakeHandler handler = Sequence();

        string message = await RefusedAsync(handler, new Uri("http://registry.example/pkg.tgz"));

        Assert.Contains("which is not https", message, StringComparison.Ordinal);
        Assert.Empty(handler.Requested);
    }

    [Fact]
    public async Task Exactly_MaxRedirects_redirects_are_followedAsync()
    {
        Func<HttpResponseMessage>[] answers =
        [
            .. Enumerable.Repeat<Func<HttpResponseMessage>>(() => Redirect("https://cdn.example/hop"), TarballDownload.MaxRedirects),
            () => Ok(_body),
        ];
        using FakeHandler handler = Sequence(answers);

        Assert.Equal(_body, await FetchAsync(handler));
        Assert.Equal(TarballDownload.MaxRedirects + 1, handler.Requested.Count);
    }

    [Fact]
    public async Task More_than_MaxRedirects_redirects_are_refusedAsync()
    {
        using FakeHandler handler = new((_, _) => Task.FromResult(Redirect("https://cdn.example/loop")));

        string message = await RefusedAsync(handler);

        Assert.Contains("redirected more than 5 times", message, StringComparison.Ordinal);
        Assert.Equal(TarballDownload.MaxRedirects + 1, handler.Requested.Count);
    }

    [Fact]
    public async Task A_3xx_without_a_Location_is_refusedAsync()
    {
        using FakeHandler handler = Sequence(() => Redirect(location: null, HttpStatusCode.Redirect));

        string message = await RefusedAsync(handler);

        Assert.Contains("answered 302 without a Location", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_status_other_than_200_is_refusedAsync(HttpStatusCode status)
    {
        using FakeHandler handler = Sequence(() => new HttpResponseMessage(status) { Content = new ByteArrayContent(_body) });

        string message = await RefusedAsync(handler);

        Assert.Contains("answered HTTP " + ((int)status).ToString(CultureInfo.InvariantCulture), message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_declared_length_over_the_cap_is_refused_before_the_bodyAsync()
    {
        using FakeHandler handler = Sequence(() => Ok(_body));
        await using MemoryStream destination = new();

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await new TarballDownload(() => handler).FetchAsync(_url, destination, _body.Length - 1, TestContext.Current.CancellationToken));

        Assert.Contains("is 8 bytes, above the cap of 7", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task A_body_over_the_cap_without_a_declared_length_is_refusedAsync()
    {
        using FakeHandler handler = Sequence(() => Unsized(_body));

        string message = await RefusedAsync(handler, maxBytes: _body.Length - 1);

        Assert.Contains("is larger than the cap of 7 bytes", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_within_the_cap_without_a_declared_length_is_copiedAsync()
    {
        using FakeHandler handler = Sequence(() => Unsized(_body));

        Assert.Equal(_body, await FetchAsync(handler));
    }

    [Fact]
    public async Task The_time_cap_ends_a_hanging_transfer_with_a_LaunchExceptionAsync()
    {
        using FakeHandler handler = Hanging();
        await using MemoryStream destination = new();
        TarballDownload download = new(() => handler) { Timeout = TimeSpan.FromMilliseconds(50) };

        LaunchException ex = await Assert.ThrowsAsync<LaunchException>(async () =>
            await download.FetchAsync(_url, destination, 1024, TestContext.Current.CancellationToken));

        Assert.Contains("did not finish within", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_reported_as_the_time_capAsync()
    {
        using FakeHandler handler = Hanging();
        await using MemoryStream destination = new();
        using CancellationTokenSource cancel = new();
        await cancel.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new TarballDownload(() => handler).FetchAsync(_url, destination, 1024, cancel.Token));
    }

    [Fact]
    public async Task A_transport_failure_is_a_LaunchExceptionAsync()
    {
        using FakeHandler handler = new((_, _) => throw new HttpRequestException("connection refused"));

        string message = await RefusedAsync(handler);

        Assert.Contains("failed: connection refused", message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_caps_are_5_redirects_and_10_minutes()
    {
        Assert.Equal(5, TarballDownload.MaxRedirects);
        Assert.Equal(TimeSpan.FromMinutes(10), TarballDownload.DefaultTimeout);
        Assert.Equal(TarballDownload.DefaultTimeout, new TarballDownload().Timeout);
    }
}
