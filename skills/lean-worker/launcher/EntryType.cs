namespace LeanWorker;

/// <summary>
/// The kind of a file system entry itself (a symlink not followed), as <see cref="NativeMethods.EntryOf"/> reports it.
/// </summary>
internal enum EntryType
{
    Regular,
    Directory,
    Symlink,
    Other,
}
