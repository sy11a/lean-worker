// The few libc calls the opencode 2 checks need and .NET does not offer (Linux only; callers check
// OperatingSystem.IsLinux first): the effective uid, the passwd entry's home, an open that cannot block on a FIFO,
// statx on an open descriptor (owner and type on the handle), read and close. statx is used instead of fstat because
// its buffer layout is the same on every Linux architecture. A descriptor is a plain int: the caller closes it.

using System.Globalization;
using System.Runtime.InteropServices;

namespace LeanWorker;

internal static partial class NativeMethods
{
    // glibc's runtime name ("libc.so" is a linker script on a glibc system and cannot be loaded).
    private const string LibC = "libc.so.6";

    // <fcntl.h> on Linux (the same values on x86_64 and aarch64).
    private const int ORdOnly = 0;
    private const int ONoCtty = 0x100;
    private const int ONonBlock = 0x800;
    private const int OCloExec = 0x80000;

    // <sys/stat.h>, <linux/stat.h>.
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxUid = 0x8;
    private const int StatxBufferSize = 256;
    private const int StatxMaskOffset = 0;
    private const int StatxUidOffset = 20;
    private const int StatxModeOffset = 28;
    private const int FileTypeMask = 0xF000;
    private const int RegularFile = 0x8000;
    private const int Eintr = 4;

    /// <summary>
    /// The process's effective uid.
    /// </summary>
    public static uint EffectiveUid() => geteuid();

    /// <summary>
    /// The home directory of the effective uid's passwd entry (<c>getpwuid(geteuid())</c>); null when there is no
    /// entry or it has no home.
    /// </summary>
    public static string? PasswdHome()
    {
        IntPtr entry = getpwuid(geteuid());
        if (entry == IntPtr.Zero)
        {
            return null;
        }

        // struct passwd { char *pw_name; char *pw_passwd; uid_t pw_uid; gid_t pw_gid; char *pw_gecos; char *pw_dir; ... }
        int dirOffset = (3 * IntPtr.Size) + (2 * sizeof(uint));
        IntPtr dir = Marshal.ReadIntPtr(entry, dirOffset);
        return dir == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(dir);
    }

    /// <summary>
    /// Opens <paramref name="path"/> read-only with <c>O_NONBLOCK</c> (a FIFO or a device does not block the open),
    /// <c>O_NOCTTY</c> and <c>O_CLOEXEC</c>; returns the descriptor, which the caller closes (<see cref="Close"/>).
    /// Throws <see cref="IOException"/> naming the errno when the open fails.
    /// </summary>
    public static int OpenNonBlocking(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int fd = open(path, ORdOnly | ONonBlock | ONoCtty | OCloExec);
        return fd >= 0 ? fd : throw Failed("open");
    }

    /// <summary>
    /// The owner uid, the permission bits and whether it is a regular file, of the file open on <paramref name="fd"/>
    /// (statx with <c>AT_EMPTY_PATH</c>). Throws <see cref="IOException"/> when statx fails or does not return those
    /// fields.
    /// </summary>
    public static (uint Uid, int Mode, bool Regular) StatOf(int fd)
    {
        byte[] buffer = new byte[StatxBufferSize];
        if (statx(fd, string.Empty, AtEmptyPath, StatxType | StatxMode | StatxUid, buffer) is not 0)
        {
            throw Failed("statx");
        }

        uint mask = BitConverter.ToUInt32(buffer, StatxMaskOffset);
        if ((mask & (StatxType | StatxMode | StatxUid)) != (StatxType | StatxMode | StatxUid))
        {
            throw new IOException("statx did not report the file's type, mode and owner");
        }

        int mode = BitConverter.ToUInt16(buffer, StatxModeOffset);
        return (BitConverter.ToUInt32(buffer, StatxUidOffset), mode & 0xFFF, (mode & FileTypeMask) == RegularFile);
    }

    /// <summary>
    /// Reads from <paramref name="fd"/> until <paramref name="buffer"/> is full or the end of the file; returns the
    /// number of bytes read. Throws <see cref="IOException"/> on a read error.
    /// </summary>
    public static int ReadFully(int fd, byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        byte[] chunk = new byte[buffer.Length];
        int total = 0;
        while (total < buffer.Length)
        {
            nint n = read(fd, chunk, (nuint)(buffer.Length - total));
            if (n < 0)
            {
                if (Marshal.GetLastPInvokeError() is Eintr)
                {
                    continue;
                }

                throw Failed("read");
            }

            if (n is 0)
            {
                break;
            }

            Array.Copy(chunk, 0, buffer, total, (int)n);
            total += (int)n;
        }

        Array.Clear(chunk);
        return total;
    }

    /// <summary>
    /// Closes <paramref name="fd"/> (an error is ignored: the descriptor is gone either way).
    /// </summary>
    public static void Close(int fd) => _ = close(fd);

    private static IOException Failed(string call) =>
        new($"{call} failed (errno {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)})");

    [LibraryImport(LibC)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial uint geteuid();

    [LibraryImport(LibC)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial IntPtr getpwuid(uint uid);

    [LibraryImport(LibC, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int open(string pathname, int flags);

    [LibraryImport(LibC, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int statx(int dirfd, string pathname, int flags, uint mask, [Out] byte[] statxbuf);

    [LibraryImport(LibC, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint read(int fd, [Out] byte[] buf, nuint count);

    [LibraryImport(LibC)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int close(int fd);
}
