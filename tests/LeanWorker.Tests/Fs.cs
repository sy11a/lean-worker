namespace LeanWorker.Tests;

/// <summary>
/// The small synchronous file operations the session-verb tests set a scene with and read results back by; kept here
/// so the async test bodies do not call the blocking file APIs themselves, and so the Unix mode calls sit behind one
/// platform guard (the verbs run on Linux only, the suite skips them elsewhere).
/// </summary>
internal static class Fs
{
    private const UnixFileMode Execute = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                         | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                         | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode ReadOnlyForAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    public static void Write(string path, string text) => File.WriteAllText(path, text);

    public static string Read(string path) => File.ReadAllText(path);

    public static byte[] Bytes(string path) => File.ReadAllBytes(path);

    public static UnixFileMode Mode(string path) =>
        OperatingSystem.IsWindows() ? throw new PlatformNotSupportedException() : File.GetUnixFileMode(path);

    /// <summary>
    /// Makes the file an executable (mode 0755) or, with <paramref name="executable"/> false, a plain one (0644).
    /// </summary>
    public static void SetExecutable(string path, bool executable)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        File.SetUnixFileMode(path, executable ? Execute : ReadOnlyForAll);
    }

    public static void MakeDir(string path) => _ = Directory.CreateDirectory(path);

    public static void FileLink(string link, string target) => _ = File.CreateSymbolicLink(link, target);

    public static void DirLink(string link, string target) => _ = Directory.CreateSymbolicLink(link, target);
}
