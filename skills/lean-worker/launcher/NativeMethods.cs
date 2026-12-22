// The few libc calls the opencode 2 checks need and .NET does not offer (Linux only; callers check
// OperatingSystem.IsLinux first): the effective uid, the passwd entry's home, an open that cannot block on a FIFO,
// an open-or-create that never follows a final link (the state directory's held files), a folder opened once without
// following a final link and a file opened relative to it (openat, #245: a continued run's run dir),
// statx on an open descriptor (owner and type on the handle), statx on a path without following a symlink (type and
// link count) and following one (the type of what a link leads to, #376), the birth time of either on request (#374
// n2: the run dir pin), read, close and rename (the install's swaps), and sysconf(_SC_CLK_TCK) (the units of /proc's start times). statx is used instead of fstat because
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
    private const int ORdWr = 0x2;
    private const int OCreat = 0x40;
    private const int ONoCtty = 0x100;
    private const int ONonBlock = 0x800;

    // O_NOFOLLOW is the one flag here that differs: 0400000 on x86_64 (the generic value), 0100000 on arm and aarch64.
    private const int ONoFollowGeneric = 0x20000;
    private const int ONoFollowArm = 0x8000;

    // O_DIRECTORY differs the same way: 0200000 on x86_64 (the generic value), 040000 on arm and aarch64.
    private const int ODirectoryGeneric = 0x10000;
    private const int ODirectoryArm = 0x4000;
    private const int OCloExec = 0x80000;

    // <sys/stat.h>, <linux/stat.h>.
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxNlink = 0x4;
    private const uint StatxUid = 0x8;
    private const uint StatxIno = 0x100;
    private const uint StatxBtime = 0x800;
    private const int StatxBufferSize = 256;
    private const int StatxMaskOffset = 0;
    private const int StatxNlinkOffset = 16;
    private const int StatxUidOffset = 20;
    private const int StatxModeOffset = 28;
    private const int StatxInoOffset = 32;
    // struct statx_timestamp { __s64 tv_sec; __u32 tv_nsec; __s32 __reserved; }: stx_btime sits at 0x50.
    private const int StatxBtimeSecOffset = 80;
    private const int StatxBtimeNsecOffset = 88;
    private const int StatxDevMajorOffset = 136;
    private const int StatxDevMinorOffset = 140;
    private const int FileTypeMask = 0xF000;
    private const int RegularFile = 0x8000;
    private const int DirectoryFile = 0x4000;
    private const int SymlinkFile = 0xA000;
    private const int Enoent = 2;
    private const int Enotdir = 20;
    private const int Eloop = 40;

    // <unistd.h>: _SC_CLK_TCK (glibc, every Linux architecture).
    private const int ScClkTck = 2;
    private const int Eintr = 4;

    // <errno.h>: EEXIST (link(2)'s refusal when the new name is taken).
    private const int Eexist = 17;

    // <sys/prctl.h>: PR_SET_CHILD_SUBREAPER (#116: the launcher collects the worker's orphaned descendants).
    private const int PrSetChildSubreaper = 36;

    // <sys/wait.h>: WNOHANG (waitpid reaps only a child that has exited already).
    private const int WNoHang = 1;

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

    /// <summary>
    /// m4 (#257): opens <paramref name="path"/> readable and writable, made with <paramref name="mode"/> when missing
    /// (<c>O_CREAT</c>), never through a symlink as the last component (<c>O_NOFOLLOW</c>: <c>ELOOP</c>), with
    /// <c>O_NONBLOCK</c> (a FIFO swapped in does not block), <c>O_NOCTTY</c> and <c>O_CLOEXEC</c>; no lock is taken.
    /// Returns the descriptor, which the caller closes. Throws <see cref="IOException"/> naming the errno when the open
    /// fails.
    /// </summary>
    public static int OpenOrCreateNoFollow(string path, int mode)
    {
        ArgumentNullException.ThrowIfNull(path);
        int fd = openMode(path, ORdWr | OCreat | ONonBlock | ONoCtty | OCloExec | NoFollowFlag(), (uint)mode);
        return fd >= 0 ? fd : throw Failed("open");
    }

    /// <summary>
    /// #245: opens the folder <paramref name="path"/> read-only with <c>O_DIRECTORY</c> (anything but a folder fails the
    /// open with <c>ENOTDIR</c>) and <c>O_NOFOLLOW</c> (a symlink as the last component fails it with <c>ELOOP</c>), and
    /// <c>O_NONBLOCK</c>, <c>O_NOCTTY</c>, <c>O_CLOEXEC</c>; returns the descriptor, which the caller closes
    /// (<see cref="Close"/>), for <see cref="OpenAtNoFollow"/>. Throws <see cref="NativeCallException"/> naming the
    /// errno when the open fails.
    /// </summary>
    public static int OpenDirectoryNoFollow(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int fd = open(path, ORdOnly | ONonBlock | ONoCtty | OCloExec | NoFollowFlag() | DirectoryFlag());
        return fd >= 0 ? fd : throw Failed("open");
    }

    /// <summary>
    /// #245: opens <paramref name="name"/> relative to the folder open on <paramref name="dirFd"/> (<c>openat</c>, so a
    /// folder above it renamed since cannot redirect the open) read-only with <c>O_NOFOLLOW</c>, <c>O_NONBLOCK</c>,
    /// <c>O_NOCTTY</c> and <c>O_CLOEXEC</c>; returns the descriptor, which the caller closes. Throws
    /// <see cref="NativeCallException"/> naming the errno when the open fails.
    /// </summary>
    public static int OpenAtNoFollow(int dirFd, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int fd = openat(dirFd, name, ORdOnly | ONonBlock | ONoCtty | OCloExec | NoFollowFlag());
        return fd >= 0 ? fd : throw Failed("openat");
    }

    private static int NoFollowFlag() => ArchitectureFlag(ONoFollowGeneric, ONoFollowArm, "O_NOFOLLOW");

    private static int DirectoryFlag() => ArchitectureFlag(ODirectoryGeneric, ODirectoryArm, "O_DIRECTORY");

    /// <summary>
    /// The value of the open flag <paramref name="flagName"/> on this process's architecture: <paramref name="generic"/>
    /// on x86/x64, <paramref name="arm"/> on Arm/Arm64; throws <see cref="IOException"/> on any other.
    /// </summary>
    private static int ArchitectureFlag(int generic, int arm, string flagName)
    {
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 or Architecture.X86 => generic,
            Architecture.Arm64 or Architecture.Arm => arm,
            Architecture other => throw new IOException($"{flagName} is not known for the {other} architecture"),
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
        return Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxType | StatxNlink, "the entry's type and link count") is { } buffer
            ? (KindOf(buffer), BitConverter.ToUInt32(buffer, StatxNlinkOffset))
            : null;
    }

    /// <summary>
    /// #376 fix round 3: the type of what <paramref name="path"/> leads to, symbolic links followed (statx without
    /// <c>AT_SYMLINK_NOFOLLOW</c>); null when it leads nowhere (<c>ENOENT</c>, <c>ENOTDIR</c>: a path through a non-folder,
    /// <c>ELOOP</c>: a loop). Throws <see cref="IOException"/> naming the errno when statx fails otherwise or does not
    /// return the type.
    /// </summary>
    public static EntryType? TargetOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] buffer = new byte[StatxBufferSize];
        if (statx(AtFdCwd, path, 0, StatxType, buffer) is not 0)
        {
            return Marshal.GetLastPInvokeError() is Enoent or Enotdir or Eloop ? null : throw Failed("statx");
        }

        return (BitConverter.ToUInt32(buffer, StatxMaskOffset) & StatxType) == StatxType
            ? KindOf(buffer)
            : throw new IOException("statx did not report the target's type");
    }

    /// <summary>
    /// One statx into a fresh buffer: null on <c>ENOENT</c>; an <see cref="IOException"/> naming the errno on any other
    /// failure, or naming <paramref name="what"/> when the answer lacks a field of <paramref name="want"/>.
    /// </summary>
    private static byte[]? Statx(int dirfd, string path, int flags, uint want, string what)
    {
        byte[] buffer = new byte[StatxBufferSize];
        if (statx(dirfd, path, flags, want, buffer) is not 0)
        {
            return Marshal.GetLastPInvokeError() is Enoent ? null : throw Failed("statx");
        }

        return (BitConverter.ToUInt32(buffer, StatxMaskOffset) & want) == want
            ? buffer
            : throw new IOException($"statx did not report {what}");
    }

    private static EntryType KindOf(byte[] buffer)
    {
        return (BitConverter.ToUInt16(buffer, StatxModeOffset) & FileTypeMask) switch
        {
            RegularFile => EntryType.Regular,
            DirectoryFile => EntryType.Directory,
            SymlinkFile => EntryType.Symlink,
            _ => EntryType.Other,
        };
    }

    /// <summary>
    /// What tells one file from another: its device (major, minor), inode, type and link count, and — when the caller
    /// asked for it (<see cref="IdentityOf(int, bool)"/>, <see cref="IdentityOf(string, bool)"/>) — the birth time the
    /// filesystem reported, else null (#374 n2: a run dir pin needs it, a filesystem that does not report one cannot
    /// be pinned and is refused by the caller).
    /// </summary>
    internal readonly record struct FileIdentity(uint DevMajor, uint DevMinor, ulong Inode, EntryType Type, uint Links, (long Sec, uint Nsec)? Birth);

    /// <summary>
    /// The identity of the file open on <paramref name="fd"/> (statx with <c>AT_EMPTY_PATH</c>). Throws
    /// <see cref="IOException"/> when statx fails or does not return the type, inode and link count.
    /// </summary>
    public static FileIdentity IdentityOf(int fd) => IdentityOf(fd, birth: false);

    /// <summary>
    /// <see cref="IdentityOf(int)"/> with the file's birth time when the filesystem reports one (<c>STATX_BTIME</c>;
    /// null in <see cref="FileIdentity.Birth"/> when it does not — the caller refuses, never guesses).
    /// </summary>
    public static FileIdentity IdentityOf(int fd, bool birth) =>
        IdentityAt(fd, string.Empty, AtEmptyPath, birth) ?? throw new IOException("statx found no file on the descriptor");

    /// <summary>
    /// The identity of <paramref name="path"/> itself (statx with <c>AT_SYMLINK_NOFOLLOW</c>: a symlink is reported as
    /// one); null when it does not exist (<c>ENOENT</c>). Throws <see cref="IOException"/> as <see cref="IdentityOf(int)"/>.
    /// </summary>
    public static FileIdentity? IdentityOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return IdentityAt(AtFdCwd, path, AtSymlinkNoFollow, birth: false);
    }

    /// <summary>
    /// <see cref="IdentityOf(string)"/> with the entry's birth time when the filesystem reports one
    /// (<see cref="FileIdentity.Birth"/> null when it does not).
    /// </summary>
    public static FileIdentity? IdentityOf(string path, bool birth)
    {
        ArgumentNullException.ThrowIfNull(path);
        return IdentityAt(AtFdCwd, path, AtSymlinkNoFollow, birth);
    }

    private static FileIdentity? IdentityAt(int dirfd, string path, int flags, bool birth)
    {
        return Statx(dirfd, path, flags, StatxType | StatxNlink | StatxIno, "the entry's type, inode and link count") is { } buffer
            ? new FileIdentity(BitConverter.ToUInt32(buffer, StatxDevMajorOffset), BitConverter.ToUInt32(buffer, StatxDevMinorOffset),
                BitConverter.ToUInt64(buffer, StatxInoOffset), KindOf(buffer), BitConverter.ToUInt32(buffer, StatxNlinkOffset),
                Birth: birth ? BirthOf(buffer) : null)
            : null;
    }

    /// <summary>
    /// The birth time one statx buffer carries, when the filesystem reported it (the <c>STATX_BTIME</c> mask bit); null
    /// when it did not — never a guess (#374 n2: the pin compares it, so an absent one must refuse, not pass).
    /// </summary>
    private static (long Sec, uint Nsec)? BirthOf(byte[] buffer)
    {
        return (BitConverter.ToUInt32(buffer, StatxMaskOffset) & StatxBtime) == StatxBtime
            ? (BitConverter.ToInt64(buffer, StatxBtimeSecOffset), BitConverter.ToUInt32(buffer, StatxBtimeNsecOffset))
            : null;
    }

    /// <summary>
    /// <c>fsync(2)</c> of the folder <paramref name="path"/> (opened read-only, not through a final link), so an entry
    /// just made in it is on disk; false when it could not be opened or synced (best effort, never throws).
    /// </summary>
    public static bool SyncFolder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int fd;
        try
        {
            fd = OpenNonBlocking(path, noFollow: true);
        }
        catch (IOException)
        {
            return false;
        }

        try
        {
            return fsync(fd) is 0;
        }
        finally
        {
            Close(fd);
        }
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
    /// <c>link(2)</c>: gives the file at <paramref name="from"/> one more name, <paramref name="to"/>, in one atomic
    /// step (the exclusive create of the sessionctl stamps, U2). True when the link was made; false when an entry is
    /// at <paramref name="to"/> already (EEXIST — the caller loses the race for the name); an <see cref="IOException"/>
    /// naming the errno on any other failure. A symlink at <paramref name="to"/> is never followed.
    /// </summary>
    public static bool LinkExclusive(string from, string to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (link(from, to) is 0)
        {
            return true;
        }

        return Marshal.GetLastPInvokeError() is Eexist ? false : throw Failed("link");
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

    /// <summary>
    /// Makes this process the subreaper of its descendants (<c>prctl(PR_SET_CHILD_SUBREAPER, 1)</c>, #116): when a
    /// descendant dies, its orphaned children are reparented to this process instead of init, so they can be found
    /// (their parent pid is this process's) and signalled. False off Linux or when the call fails (an old kernel):
    /// the caller then keeps the current kill path alone.
    /// </summary>
    public static bool BecomeSubreaper()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        return prctl(PrSetChildSubreaper, 1) is 0;
    }

    /// <summary>
    /// One non-blocking reap of the one child <paramref name="pid"/> (<c>waitpid(pid, …, WNOHANG)</c>): the pid
    /// itself when it has exited (> 0), 0 while it is this process's child but has not exited, -1 when there is no
    /// such child (it is gone, or was never waitable here). Only a pid the caller signalled itself is ever passed —
    /// the sweep's killed orphans (#116): a blanket <c>waitpid(-1)</c> would also collect one of the launcher's
    /// other children that a .NET Process object is tracking (the v2 server, a concurrent git call), and the
    /// runtime can FailFast when that wait of its own then finds no child.
    /// </summary>
    public static int ReapChild(int pid) => waitpid(pid, out _, WNoHang);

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
    private static partial int openat(int dirfd, string pathname, int flags);

    [LibraryImport(LibC, EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int openMode(string pathname, int flags, uint mode);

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

    [LibraryImport(LibC, SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int link(string oldpath, string newpath);

    [LibraryImport(LibC, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int fsync(int fd);

    [LibraryImport(LibC, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int kill(int pid, int sig);

    [LibraryImport(LibC)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint sysconf(int name);

    [LibraryImport(LibC, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int prctl(int option, nint arg2);

    [LibraryImport(LibC, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int waitpid(int pid, out int status, int options);
}
