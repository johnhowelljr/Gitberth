using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// What stat(2) says of a path: its type and mode bits, owner, size and change time (to the nanosecond, as find's %T@ gives
/// it). Read from the C library's own struct stat, laid out as Linux lays it out on x86-64 and on arm64.
/// </summary>
internal readonly record struct FileStat(uint Mode, uint Uid, uint Gid, long Size, long MtimeSeconds, long MtimeNanos, ulong Device, ulong Inode, ulong Links)
{
    public const uint S_IFMT = 0xF000, S_IFSOCK = 0xC000, S_IFLNK = 0xA000, S_IFREG = 0x8000, S_IFBLK = 0x6000, S_IFDIR = 0x4000,
        S_IFCHR = 0x2000, S_IFIFO = 0x1000;

    public uint Type => Mode & S_IFMT;
    public bool IsDirectory => Type == S_IFDIR;
    public bool IsRegularFile => Type == S_IFREG;
    public bool IsLink => Type == S_IFLNK;

    /// <summary>The permission bits with set-ID and sticky (07777).</summary>
    public uint Permissions => Mode & 0xFFF;

    /// <summary>The path's own (links followed); null when there's nothing there.</summary>
    public static FileStat? Of(string path) => Read(path, follow: true, out _);

    /// <summary>The path itself (a link's own, not its target's); null when there's nothing there.</summary>
    public static FileStat? LinkOf(string path) => Read(path, follow: false, out _);

    public static unsafe FileStat? Read(string path, bool follow, out int errno)
    {
        var buffer = stackalloc byte[512];
        new Span<byte>(buffer, 512).Clear();
        return Done(follow ? Libc.Stat(path, buffer) : Libc.LStat(path, buffer), buffer, out errno);
    }

    /// <summary>A name in a folder held by its descriptor: itself (a link's own) unless <paramref name="follow"/>; null when nothing's there.</summary>
    public static unsafe FileStat? At(int dirFd, string name, bool follow, out int errno)
    {
        var buffer = stackalloc byte[512];
        new Span<byte>(buffer, 512).Clear();
        return Done(Libc.FStatAt(dirFd, name, buffer, follow ? 0 : Libc.AT_SYMLINK_NOFOLLOW), buffer, out errno);
    }

    /// <summary>What a descriptor is open on; null when that can't be told.</summary>
    public static unsafe FileStat? OfDescriptor(int fd)
    {
        var buffer = stackalloc byte[512];
        new Span<byte>(buffer, 512).Clear();
        return Done(Libc.FStat(fd, buffer), buffer, out _);
    }

    private static unsafe FileStat? Done(int rc, byte* buffer, out int errno)
    {
        if (rc != 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }
        errno = 0;
        return Parse(new ReadOnlySpan<byte>(buffer, 512), RuntimeInformation.ProcessArchitecture);
    }

    /// <summary>struct stat as Linux lays it out: x86-64's own, or the generic one arm64 uses. Size and times sit alike in both.</summary>
    internal static FileStat Parse(ReadOnlySpan<byte> s, Architecture architecture)
    {
        var x64 = architecture != Architecture.Arm64;
        var mode = BinaryPrimitives.ReadUInt32LittleEndian(s[(x64 ? 24 : 16)..]);
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(s[(x64 ? 28 : 24)..]);
        var gid = BinaryPrimitives.ReadUInt32LittleEndian(s[(x64 ? 32 : 28)..]);
        var links = x64 ? BinaryPrimitives.ReadUInt64LittleEndian(s[16..]) : BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
        return new FileStat(mode, uid, gid,
            Size: BinaryPrimitives.ReadInt64LittleEndian(s[48..]),
            MtimeSeconds: BinaryPrimitives.ReadInt64LittleEndian(s[88..]),
            MtimeNanos: BinaryPrimitives.ReadInt64LittleEndian(s[96..]),
            Device: BinaryPrimitives.ReadUInt64LittleEndian(s),
            Inode: BinaryPrimitives.ReadUInt64LittleEndian(s[8..]),
            Links: links);
    }
}
