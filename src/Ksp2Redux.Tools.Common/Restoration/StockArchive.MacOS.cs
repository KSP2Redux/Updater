using System.Buffers;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ksp2Redux.Tools.Common.Restoration;

public partial class StockArchive
{
    // The structure offsets below are the arm64 ones. Intel processes bind lstat and fstat to 32-bit inode layouts.
    private static bool IsMacOS => RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>
    /// Gets whether the host uses the native Unix adapter, on Linux or on macOS.
    /// </summary>
    public static bool IsNativeUnixHost => RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || IsMacOS;

    private static string UnixHostName => IsMacOS ? "macOS" : "Linux";

    // O_RDONLY with O_NOFOLLOW, O_NONBLOCK and O_CLOEXEC, then the same with O_DIRECTORY, in each kernel's numbering.
    private static int OpenWithoutFollowingLinks => IsMacOS ? 0x1000104 : 0xA0800;
    private static int OpenDirectoryWithoutFollowingLinks => IsMacOS ? 0x1100100 : 0xB0000;

    // macOS and Finder attach these to files that were downloaded, tagged, indexed or opened. None of them changes what
    // the game reads, and none of them is restored, so a replaced file simply loses them.
    private static readonly string[] MacIgnoredAttributes =
        ["com.apple.provenance", "com.apple.quarantine", "com.apple.FinderInfo", "com.apple.lastuseddate#PS"];
    private const string MacSpotlightAttributePrefix = "com.apple.metadata:";

    // Darwin's _PC_CASE_SENSITIVE is a volume property. Both APFS variants are in use.
    internal static bool MacVolumeIsCaseSensitive(string directory)
    {
        const int caseSensitive = 11;
        nint value = MacPathConfiguration(directory, caseSensitive);
        if (value < 0)
            throw LinuxFailure("read volume case sensitivity", directory);
        return value != 0;
    }

    [DllImport("libc", EntryPoint = "pathconf", SetLastError = true)]
    private static safe extern nint MacPathConfiguration([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int name);

    // The system temp path may use /var or /tmp aliases. Follow them only for
    // this read-only estimate. The installation still needs a canonical identity.
    internal static bool MacTempSharesVolume(string temp, string install)
    {
        if (MacPathFileSystemStatus(temp, out var volume) != 0)
            throw LinuxFailure("read temporary storage volume", temp);
        return volume.FileSystemIdentity == MacIdentity(install).Mount;
    }

    [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
    private static safe extern int MacPathFileSystemStatus([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out MacFileSystemStatus result);

    // Offsets are pinned from the arm64 macOS SDK headers sys/stat.h and sys/mount.h.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStatus
    {
        [FieldOffset(0)] internal safe int Device;
        [FieldOffset(4)] internal safe ushort Mode;
        [FieldOffset(6)] internal safe ushort Links;
        [FieldOffset(8)] internal safe ulong Inode;
        [FieldOffset(16)] internal safe uint User;
        [FieldOffset(20)] internal safe uint Group;
        [FieldOffset(116)] internal safe uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 2168)]
    private struct MacFileSystemStatus
    {
        [FieldOffset(48)] internal safe ulong FileSystemIdentity;
        [FieldOffset(72)] internal safe ulong FileSystemTypeStart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttributeList
    {
        internal ushort BitmapCount;
        internal ushort Reserved;
        internal uint Common;
        internal uint Volume;
        internal uint Directory;
        internal uint File;
        internal uint Fork;
    }

    /// <summary>
    /// Read a canonical macOS path without following its final component and reject unsafe aliases.
    /// </summary>
    /// <remarks>
    /// The descriptor's full path must equal the declared path byte for byte, which rejects symlinked ancestors and
    /// case aliases on case-insensitive volumes. Exclusive publication requires APFS. Other
    /// volumes may be inspected to identify a protected path or a legacy Wine profile.
    /// </remarks>
    /// <param name="path">The existing canonical path.</param>
    /// <param name="readOnlyReference">Allow comparison with a volume that cannot publish a transaction.</param>
    /// <returns>The identity in the shape the Linux adapter produces.</returns>
    private static LinuxStatus MacIdentity(string path, bool readOnlyReference = false)
    {
        if (MacLinkStatus(path, out MacStatus before) != 0)
            throw LinuxFailure("inspect without following links", path);
        ValidateLinuxStatus(MacToLinux(before, 0), path);
        int descriptor = LinuxOpen(path, OpenWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open without following links", path);
        try
        {
            if (MacDescriptorStatus(descriptor, out MacStatus status) != 0 ||
                MacDescriptorFileSystemStatus(descriptor, out MacFileSystemStatus volume) != 0)
                throw LinuxFailure("fstat", path);
            // The first eight bytes of the NUL-padded type name, "apfs" in little-endian order.
            if (!readOnlyReference && volume.FileSystemTypeStart != 0x73667061)
                throw new InvalidDataException($"macOS installs require an APFS volume: '{path}'.");
            var identity = MacToLinux(status, volume.FileSystemIdentity);
            ValidateLinuxStatus(identity, path);
            if (status.Inode != before.Inode || status.Device != before.Device)
                throw new InvalidDataException($"macOS path identity changed while opening '{path}'.");
            if (MacDescriptorPath(descriptor, path) != path)
                throw new InvalidDataException($"macOS path does not resolve to its canonical declared identity: '{path}'.");
            return identity;
        }
        finally { _ = LinuxClose(descriptor); }
    }

    // APFS gives new children their parent's group. A user-owned home directory can itself
    // belong to a supplementary group. Do not accept a separately reassigned file or a
    // group the user does not belong to, even if ordinary permission bits look right.
    private static bool MacInheritsUserGroup(string path, LinuxStatus status)
    {
        int separator = path.LastIndexOf('/');
        if (separator <= 0 || MacLinkStatus(path[..separator], out MacStatus parent) != 0 ||
            (parent.Mode & 0xf000) != 0x4000 || parent.User != status.User || parent.Group != status.Group)
            return false;

        int count = MacGetGroups(0, null);
        if (count < 0)
            throw LinuxFailure("count user groups", path);
        if (count == 0)
            return false;
        var groups = new uint[count];
        int actual = MacGetGroups(count, groups);
        if (actual < 0)
            throw LinuxFailure("read user groups", path);
        return groups.AsSpan(0, actual).Contains(status.Group);
    }

    private static void ValidateMacPublication(LinuxStatus candidate, string destination, string destinationParent,
        bool overwrite, bool sameParent)
    {
        // A rename preserves the candidate's ownership. Check aliases and the receiving group
        // before changing either name. Flushing the destination parent would discover them too late.
        if (candidate.User != LinuxUser())
            throw new InvalidDataException($"macOS cannot publish another user's file to '{destination}'.");
        if (!overwrite && sameParent)
            return;
        LinuxStatus target = MacIdentity(overwrite ? destination : destinationParent);
        if (target.Group != candidate.Group || (overwrite && target.User != candidate.User))
            throw new InvalidDataException($"macOS publication would change the owner or group at '{destination}'.");
    }

    /// <summary>Require a canonical APFS file to still name the caller's open descriptor before deletion.</summary>
    private static void RequireMacFileIdentity(SafeFileHandle handle, string path)
    {
        if (!IsMacOS || handle.IsInvalid || handle.IsClosed)
            throw new InvalidDataException("A live macOS file handle is required to verify cleanup ownership.");
        if (MacDescriptorStatus(handle, out MacStatus status) != 0)
            throw LinuxFailure("inspect open file for cleanup", path);
        LinuxStatus held = MacToLinux(status, 0);
        LinuxStatus current = MacIdentity(path);
        if ((held.Mode & 0xf000) != 0x8000 || held.Links != 1 || held.User != LinuxUser() ||
            held.DeviceMajor != current.DeviceMajor || held.DeviceMinor != current.DeviceMinor ||
            held.Inode != current.Inode || held.User != current.User || held.Group != current.Group)
            throw new InvalidDataException($"The macOS file changed before cleanup: '{path}'.");
    }

    /// <summary>
    /// Flush a descriptor and then the drive's own write cache.
    /// </summary>
    /// <remarks>
    /// fsync on macOS stops at the drive, which may still reorder or lose cached writes on power loss. F_FULLFSYNC
    /// waits for the drive cache too, the same flush .NET uses for FileStream.Flush(true).
    /// </remarks>
    private static int MacFullSync(int descriptor)
    {
        const int fullSync = 51;
        return MacControl(descriptor, fullSync);
    }

    // Each fsync only reaches the drive. The final F_FULLFSYNC empties the drive cache once for all of them.
    private static void MacFlushTree(IFileSystem fileSystem, string path, int rootDescriptor)
    {
        foreach (string entry in fileSystem.Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
        {
            bool directory = fileSystem.Directory.Exists(entry);
            int descriptor = LinuxOpen(entry, directory ? OpenDirectoryWithoutFollowingLinks : OpenWithoutFollowingLinks);
            if (descriptor < 0)
                throw LinuxFailure("open prepared entry for flush", entry);
            try
            {
                if (LinuxSync(descriptor) != 0)
                    throw LinuxFailure("flush prepared entry", entry);
            }
            finally { _ = LinuxClose(descriptor); }
        }
        if (MacFullSync(rootDescriptor) != 0)
            throw LinuxFailure("flush prepared tree", path);
    }

    private static LinuxStatus MacToLinux(MacStatus status, ulong mount) => new()
    {
        Mask = 0x17ff,
        Attributes = status.Flags,
        Links = status.Links,
        User = status.User,
        Group = status.Group,
        Mode = status.Mode,
        Inode = status.Inode,
        DeviceMajor = (uint)status.Device >> 24,
        DeviceMinor = (uint)status.Device & 0xffffff,
        Mount = mount
    };

    private static string MacDescriptorPath(int descriptor, string path)
    {
        const uint fullPath = 0x8000000;
        const int capacity = 4 + 8 + 1024;
        var request = new MacAttributeList { BitmapCount = 5, Common = fullPath };
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            if (MacDescriptorAttributes(descriptor, ref request, buffer, capacity, 0) != 0)
                throw LinuxFailure("read descriptor path", path);
            int returned = BitConverter.ToInt32(buffer, 0);
            int offset = 4 + BitConverter.ToInt32(buffer, 4);
            int length = BitConverter.ToInt32(buffer, 8);
            if (returned < 12 || returned > capacity || offset < 12 || length < 1 ||
                offset > returned - length || buffer[offset + length - 1] != 0)
                throw new InvalidDataException($"macOS returned an invalid descriptor path for '{path}'.");
            return Encoding.UTF8.GetString(buffer, offset, length - 1);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void MacRequireOnlyIgnoredAttributes(int descriptor, string path)
    {
        // macOS keeps access control lists outside the extended attribute namespace, so they need their own query.
        const int extendedAccessControl = 0x100;
        const int noAccessControl = 2;
        IntPtr accessControl = MacDescriptorAccessControl(descriptor, extendedAccessControl);
        if (accessControl == IntPtr.Zero && Marshal.GetLastPInvokeError() != noAccessControl)
            throw LinuxFailure("read access control list", path);
        if (accessControl != IntPtr.Zero)
        {
            _ = MacFreeAccessControl(accessControl);
            throw new InvalidDataException($"macOS access control lists require a separate metadata contract: '{path}'.");
        }
        nint length = MacListAttributes(descriptor, null, 0, 0);
        if (length < 0)
            throw LinuxFailure("list extended metadata", path);
        if (length == 0)
            return;
        byte[] names = new byte[length];
        if (MacListAttributes(descriptor, names, (nuint)length, 0) != length)
            throw LinuxFailure("list extended metadata", path);
        foreach (string name in Encoding.UTF8.GetString(names).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!MacIgnoredAttributes.Contains(name) && !name.StartsWith(MacSpotlightAttributePrefix, StringComparison.Ordinal))
                throw new InvalidDataException($"macOS extended attribute '{name}' requires a separate metadata contract: '{path}'.");
        }
    }

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static safe extern int MacLinkStatus([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStatus result);
    [DllImport("libc", EntryPoint = "getgroups", SetLastError = true)]
    private static safe extern int MacGetGroups(int count, [Out] uint[]? groups);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static safe extern int MacDescriptorStatus(int descriptor, out MacStatus result);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static safe extern int MacDescriptorStatus(SafeFileHandle descriptor, out MacStatus result);
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static safe extern int MacDescriptorFileSystemStatus(int descriptor, out MacFileSystemStatus result);
    [DllImport("libc", EntryPoint = "fgetattrlist", SetLastError = true)]
    private static safe extern int MacDescriptorAttributes(int descriptor, ref MacAttributeList request, [Out] byte[] buffer,
        nuint length, uint options);
    [DllImport("libc", EntryPoint = "flistxattr", SetLastError = true)]
    private static safe extern nint MacListAttributes(int descriptor, [Out] byte[]? buffer, nuint length, int options);
    [DllImport("libc", EntryPoint = "acl_get_fd_np", SetLastError = true)]
    private static safe extern IntPtr MacDescriptorAccessControl(int descriptor, int type);
    [DllImport("libc", EntryPoint = "acl_free")]
    private static safe extern int MacFreeAccessControl(IntPtr accessControl);
    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static safe extern int MacRename([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string target, uint flags);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static safe extern int MacControl(int descriptor, int command);
}
