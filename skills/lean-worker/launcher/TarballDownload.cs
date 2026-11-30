// Spec 0.5: how `opencode2 install` fetches the platform package's tarball, as the shipped launcher does it: over
// https only, following a bounded number of redirects only to https, with a size and a time cap. The seam
// (ITarballDownload) lets a test or the harness hand in a local file instead. The caller checks the integrity of what
// was fetched before anything is unpacked, so this code only bounds the transfer.

using System.Globalization;

namespace LeanWorker;

/// <summary>
/// The shipped download: https only (a redirect to anything else refuses), at most <see cref="MaxRedirects"/>
/// redirects, the whole transfer within <see cref="Timeout"/>, and no more than the cap.
/// </summary>
internal sealed class TarballDownload : ITarballDownload
{
    public const int MaxRedirects = 5;

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    public async Task FetchAsync(Uri url, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(destination);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        using HttpClientHandler handler = new() { AllowAutoRedirect = false, UseCookies = false, CheckCertificateRevocationList = true };
        using HttpClient client = new(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        Uri current = url;
        try
        {
            for (int hop = 0; ; hop++)
            {
                if (current.Scheme != Uri.UriSchemeHttps)
                {
                    throw new LaunchException($"the package download {Shown(url)} led to {Shown(current)}, which is not https (0.5)");
                }

                using HttpRequestMessage request = new(HttpMethod.Get, current);
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    Uri location = response.Headers.Location
                        ?? throw new LaunchException($"the package download {Shown(current)} answered {status.ToString(CultureInfo.InvariantCulture)} without a Location");
                    if (hop >= MaxRedirects)
                    {
                        throw new LaunchException($"the package download {Shown(url)} redirected more than {MaxRedirects.ToString(CultureInfo.InvariantCulture)} times");
                    }

                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                if (status is not 200)
                {
                    throw new LaunchException($"the package download {Shown(current)} answered HTTP {status.ToString(CultureInfo.InvariantCulture)}");
                }

                if (response.Content.Headers.ContentLength is long declared && declared > maxBytes)
                {
                    throw new LaunchException($"the package {Shown(current)} is {declared.ToString(CultureInfo.InvariantCulture)} bytes, above the cap of {maxBytes.ToString(CultureInfo.InvariantCulture)}");
                }

                Stream body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using (body.ConfigureAwait(false))
                {
                    await CopyCappedAsync(body, destination, maxBytes, Shown(current), deadline.Token).ConfigureAwait(false);
                }

                return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LaunchException($"the package download {Shown(url)} did not finish within {Timeout.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes");
        }
        catch (HttpRequestException ex)
        {
            throw new LaunchException($"the package download {Shown(current)} failed: {ContextLine.Escape(ex.Message)}");
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destination"/>, refusing more than <paramref name="maxBytes"/>.
    /// </summary>
    internal static async Task CopyCappedAsync(Stream source, Stream destination, long maxBytes, string what, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        byte[] buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > maxBytes)
            {
                throw new LaunchException($"the package {what} is larger than the cap of {maxBytes.ToString(CultureInfo.InvariantCulture)} bytes");
            }

            await destination.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Shown(Uri url) => ContextLine.Escape(url.GetLeftPart(UriPartial.Path));
}
