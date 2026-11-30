// Spec 0.5: the seam through which `opencode2 install` fetches the platform package's tarball. The shipped launcher
// uses TarballDownload (https); a test or the harness gives a local file in-process.

namespace LeanWorker;

/// <summary>
/// Fetches a tarball into a stream.
/// </summary>
internal interface ITarballDownload
{
    /// <summary>
    /// Writes the body at <paramref name="url"/> to <paramref name="destination"/>; more than
    /// <paramref name="maxBytes"/> bytes, or any failure, throws <see cref="LaunchException"/>.
    /// </summary>
    Task FetchAsync(Uri url, Stream destination, long maxBytes, CancellationToken cancellationToken);
}
