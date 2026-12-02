// The few libc calls the opencode 2 checks need and .NET does not offer (Linux only; callers check
// OperatingSystem.IsLinux first): the effective uid, the passwd entry's home, an open that cannot block on a FIFO,
// statx on an open descriptor (owner and type on the handle), statx on a path without following a symlink (type and
// link count), read, close and rename (the install's swaps), and sysconf(_SC_CLK_TCK) (the units of /proc's start times). statx is used instead of fstat because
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

    // O_NOFOLLOW is the one flag here that differs: 0400000 on x86_64 (the generic value), 0100000 on arm and aarch64.
    private const int ONoFollowGeneric = 0x20000;
    private const int ONoFollowArm = 0x8000;
    private const int OCloExec = 0x80000;

    // <sys/stat.h>, <linux/stat.h>.
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxNlink = 0x4;
    private const uint StatxUid = 0x8;
    private const int StatxBufferSize = 256;
    private const int StatxMaskOffset = 0;
    private const int StatxNlinkOffset = 16;
    private const int StatxUidOffset = 20;
    private const int StatxModeOffset = 28;
    private const int FileTypeMask = 0xF000;
    private const int RegularFile = 0x8000;
    private const int DirectoryFile = 0x4000;
    private const int SymlinkFile = 0xA000;
    private const int Enoent = 2;

    // <unistd.h>: _SC_CLK_TCK (glibc, every Linux architecture).
    private const int ScClkTck = 2;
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
    /// The clock ticks per second of /proc's times (<c>sysconf(_SC_CLK_TCK)</c>); null when it cannot be told.
    /// </summary>
    public static long? ClockTicks()
    {
        long ticks = sysconf(ScClkTck);
        return ticks > 0 ? ticks : null;
    }

    /// <summary>
    /// Opens <paramref name="path"/> read-only with <c>O_NONBLOCK</c> (a FIFO or a device does not block the open),
    /// <c>O_NOCTTY</c> and <c>O_CLOEXEC</c>, and with <c>O_NOFOLLOW</c> when <paramref name="noFollow"/> (a symlink
    /// as the last component fails the open with <c>ELOOP</c>); returns the descriptor, which the caller closes
    /// (<see cref="Close"/>). Throws <see cref="IOException"/> naming the errno when the open fails.
    /// </summary>
    public static int OpenNonBlocking(string path, bool noFollow = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        int fd = open(path, ORdOnly | ONonBlock | ONoCtty | OCloExec | (noFollow ? NoFollowFlag() : 0));
        return fd >= 0 ? fd : throw Failed("open");
    }

    private static int NoFollowFlag()
    {
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 or Architecture.X86 => ONoFollowGeneric,
            Architecture.Arm64 or Architecture.Arm => ONoFollowArm,
            Architecture other => throw new IOException($"O_NOFOLLOW is not known for the {other} architecture"),
        };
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
    /// The type and link count of <paramref name="path"/> itself (statx with <c>AT_SYMLINK_NOFOLLOW</c>: a symlink is
    /// reported as one, never followed); null when it does not exist (<c>ENOENT</c>). Throws <see cref="IOException"/>
    /// naming the errno when statx fails otherwise or does not return the type and link count.
    /// </summary>
    public static (EntryType Type, uint Links)? EntryOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] buffer = new byte[StatxBufferSize];
        if (statx(AtFdCwd, path, AtSymlinkNoFollow, StatxType | StatxNlink, buffer) is not 0)
        {
            if (Marshal.GetLastPInvokeError() is Enoent)
            {
                return null;
            }

            throw Failed("statx");
        }

        uint mask = BitConverter.ToUInt32(buffer, StatxMaskOffset);
        if ((mask & (StatxType | StatxNlink)) != (StatxType | StatxNlink))
        {
            throw new IOException("statx did not report the entry's type and link count");
        }

        int type = BitConverter.ToUInt16(buffer, StatxModeOffset) & FileTypeMask;
        EntryType kind = type switch
        {
            RegularFile => EntryType.Regular,
            DirectoryFile => EntryType.Directory,
            SymlinkFile => EntryType.Symlink,
            _ => EntryType.Other,
        };
        return (kind, BitConverter.ToUInt32(buffer, StatxNlinkOffset));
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

    /// <summary>
    /// <c>rename(2)</c>: moves <paramref name="from"/> to <paramref name="to"/> in one step, replacing a file or symlink
    /// (or an empty folder, for a folder) at <paramref name="to"/>; the entry itself moves, a symlink is not followed.
    /// Throws <see cref="IOException"/> naming the errno when it fails.
    /// </summary>
    public static void Rename(string from, string to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (rename(from, to) is 0)
        {
            return;
        }

        throw Failed("rename");
    }

    /// <summary>
    /// <c>kill(2)</c> of the one process <paramref name="pid"/> (never a group: a pid of 0 or below is refused) with
    /// <paramref name="signal"/>; false when it failed (the process is gone, or not this user's).
    /// </summary>
    public static bool Signal(int pid, int signal) => pid > 0 && kill(pid, signal) is 0;

    /// <summary>
    /// SIGTERM and SIGKILL on Linux.
    /// </summary>
    public const int SigTerm = 15;

    public const int SigKill = 9;

    private static NativeCallException Failed(string call)
    {
        int errno = Marshal.GetLastPInvokeError();
        return new($"{call} failed (errno {errno.ToString(CultureInfo.InvariantCulture)})", errno);
    }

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

    [LibraryImport(LibC, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int rename(string oldpath, string newpath);

    [LibraryImport(LibC, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int kill(int pid, int sig);

    [LibraryImport(LibC)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint sysconf(int name);
}
