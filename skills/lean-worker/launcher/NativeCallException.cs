namespace LeanWorker;

/// <summary>
/// A failed native call (<see cref="NativeMethods"/>): an <see cref="IOException"/> that also carries the call's errno,
/// so a caller can tell one errno apart (for example <c>EACCES</c>) without parsing the message.
/// </summary>
internal sealed class NativeCallException : IOException
{
    /// <summary>
    /// <c>EACCES</c> on Linux.
    /// </summary>
    public const int Eacces = 13;

    public NativeCallException()
    {
    }

    public NativeCallException(string message)
        : base(message)
    {
    }

    public NativeCallException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public NativeCallException(string message, int errno)
        : base(message) => Errno = errno;

    /// <summary>
    /// The errno the call failed with (0 when not known).
    /// </summary>
    public int Errno { get; }
}
