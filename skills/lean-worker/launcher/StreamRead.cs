// The read-fully loop shared by the bounded file readers (StatusFile, ContextLine): each caller
// sizes the buffer to its cap and decides what a short or a full read means.

namespace LeanWorker;

internal static class StreamRead
{
    /// <summary>
    /// Reads <paramref name="stream"/> into <paramref name="buffer"/> until the buffer is full or
    /// the stream ends, and returns the number of bytes read.
    /// </summary>
    public static int ReadFully(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer, total, buffer.Length - total);
            if (n is 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
