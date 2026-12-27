using System.Buffers;
using System.ComponentModel;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Restoration;

public partial class StockArchive
{
    /// <summary>
    /// Create controlled directories and flush each newly created Linux parent entry.
    /// </summary>
    /// <remarks>
    /// The caller validates the canonical path, ownership and ancestor containment before this operation.
    /// Other filesystems retain their existing directory-creation behavior.
    /// </remarks>
    /// <param name="fileSystem">The canonical filesystem.</param>
    /// <param name="path">The controlled canonical directory path.</param>
    public static void CreateDirectory(IFileSystem fileSystem, string path)
    {
        if (fileSystem is not RealFileSystem || !IsNativeUnixHost)
        {
            fileSystem.Directory.CreateDirectory(path);
            return;
        }
        var missing = new Stack<string>();
        string current = path;
        while (!fileSystem.Directory.Exists(current))
        {
            missing.Push(current);
            current = fileSystem.Path.GetDirectoryName(current) ?? throw new InvalidDataException("Controlled directory has no existing ancestor.");
        }
        _ = LinuxIdentity(current);
        while (missing.TryPop(out string? next))
        {
            fileSystem.Directory.CreateDirectory(next);
            _ = LinuxIdentity(next);
            FlushLinuxDirectory(fileSystem, current);
            current = next;
        }
    }

    /// <summary>
    /// Check whether two admitted Unix paths share a mount and, for owned APFS stages, a group.
    /// </summary>
    public static bool CanRenameOnLinux(string source, string destinationParent, bool requireSameGroup = false)
    {
        var first = LinuxIdentity(source);
        var second = LinuxIdentity(destinationParent);
        return first.Mount == second.Mount && first.DeviceMajor == second.DeviceMajor && first.DeviceMinor == second.DeviceMinor &&
            (!requireSameGroup || !IsMacOS || first.Group == second.Group);
    }

    /// <summary>
    /// Relocate an admitted private Linux directory without copying, then flush both parents.
    /// </summary>
    public static void PublishLinuxDirectory(IFileSystem fileSystem, string source, string destination)
    {
        if (fileSystem is not RealFileSystem || !IsNativeUnixHost)
            throw new PlatformNotSupportedException("Native Linux directory publication requires a Linux filesystem.");
        PublishLinuxFile(fileSystem, source, destination, false);
    }

    /// <summary>
    /// Read the supported current-user Unix permission contract on a native host.
    /// </summary>
    /// <param name="fileSystem">The canonical filesystem.</param>
    /// <param name="path">The controlled existing path.</param>
    /// <returns>The validated permission bits, or null on Windows and virtual filesystems.</returns>
    public static int? ReadUnixPermissions(IFileSystem fileSystem, string path)
    {
        if (fileSystem is not RealFileSystem || RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;
        if (!IsNativeUnixHost)
            throw new PlatformNotSupportedException("Unix permission metadata requires a verified host adapter.");
        int mode = LinuxIdentity(path).Mode & 0xfff;
        if (mode > 511)
            throw new InvalidDataException("Special Unix permission bits require a separate metadata contract.");
        LinuxRequireMode(path, mode);
        return mode;
    }
    /// <summary>
    /// Compare the supported native Unix metadata when the host exposes that contract.
    /// </summary>
    /// <param name="fileSystem">The canonical filesystem.</param>
    /// <param name="path">The exclusively controlled path with checked ancestors.</param>
    /// <param name="mode">The expected ordinary permission bits.</param>
    /// <param name="externalStock">Accept the ordinary permissions of a read-only stock donor.</param>
    /// <returns>True if native metadata matches or the filesystem has no native Unix contract, false otherwise.</returns>
    public static bool UnixPermissionsMatch(IFileSystem fileSystem, string path, int mode, bool externalStock = false)
    {
        if (fileSystem is not RealFileSystem || RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return true;
        if (!IsNativeUnixHost)
            throw new PlatformNotSupportedException("Unix permission metadata requires a verified host adapter.");
        if (externalStock)
        {
            // A donor supplies bytes. Validate its native metadata but restore the catalog's ordinary permission bits.
            ReadUnixPermissions(fileSystem, path);
            return true;
        }
        return LinuxModeMatches(path, mode);
    }

    /// <summary>
    /// Apply and flush ordinary permission metadata on the verified native Unix host.
    /// </summary>
    /// <param name="fileSystem">The canonical filesystem.</param>
    /// <param name="path">The exclusively owned path with checked ancestors.</param>
    /// <param name="mode">The authenticated ordinary permission bits.</param>
    public static void ApplyUnixPermissions(IFileSystem fileSystem, string path, int mode)
    {
        if (mode < 0 || mode > 511 || (mode & 256) == 0)
            throw new InvalidDataException("Unix permissions require ordinary bits and owner read access.");
        if (fileSystem is not RealFileSystem || RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;
        if (!IsNativeUnixHost)
            throw new PlatformNotSupportedException("Unix permission metadata requires a verified host adapter.");
        LinuxSetMode(path, mode);
    }

    // Linux UAPI statx offsets and size are pinned from the fixture's linux/stat.h.
    /// <summary>
    /// The stable Linux statx ABI fields consumed by path and metadata guards.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct LinuxStatus
    {
        /// <summary>
        /// The fields actually supplied by the kernel.
        /// </summary>
        [FieldOffset(0)] internal safe uint Mask;
        /// <summary>
        /// The additional inode attributes supplied by the kernel.
        /// </summary>
        [FieldOffset(8)] internal safe ulong Attributes;
        /// <summary>
        /// The inode hard-link count.
        /// </summary>
        [FieldOffset(16)] internal safe uint Links;
        /// <summary>
        /// The owner user identity.
        /// </summary>
        [FieldOffset(20)] internal safe uint User;
        /// <summary>
        /// The owner group identity.
        /// </summary>
        [FieldOffset(24)] internal safe uint Group;
        /// <summary>
        /// The file type and permission bits.
        /// </summary>
        [FieldOffset(28)] internal safe ushort Mode;
        /// <summary>
        /// The inode identity.
        /// </summary>
        [FieldOffset(32)] internal safe ulong Inode;
        /// <summary>Linux inode change time, rounded down to whole Unix seconds.</summary>
        [FieldOffset(96)] private safe long _changeSeconds;

        // A missing or ambiguous timestamp requires another read. This hint never authorizes mutation.
        internal readonly bool PredatesScan(long started) => (Mask & 0x80) != 0 && _changeSeconds < started;

        /// <summary>
        /// The containing device major identity.
        /// </summary>
        [FieldOffset(136)] internal safe uint DeviceMajor;
        /// <summary>
        /// The containing device minor identity.
        /// </summary>
        [FieldOffset(140)] internal safe uint DeviceMinor;
        /// <summary>
        /// The containing mount identity.
        /// </summary>
        [FieldOffset(144)] internal safe ulong Mount;
    }

    /// <summary>
    /// Read a canonical Linux path without following its final component and reject unsafe aliases.
    /// </summary>
    /// <param name="path">The existing canonical path with independently checked ancestors.</param>
    /// <param name="readOnlyReference">Allow comparison with a Mac volume that cannot publish a transaction.</param>
    /// <returns>The inode, mount and permission metadata returned by statx.</returns>
    internal static LinuxStatus LinuxIdentity(string path, bool readOnlyReference = false)
    {
        if (IsMacOS)
            return MacIdentity(path, readOnlyReference);
        if (LinuxStatx(-100, path, 0x900, 0x17ff, out LinuxStatus before) != 0)
            throw LinuxFailure("inspect without following links", path);
        ValidateLinuxStatus(before, path);
        int descriptor = LinuxOpen(path, OpenWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open without following links", path);
        try
        {
            LinuxStatus status = RequireLinuxIdentity(descriptor, path, before);
            const int pathCapacity = 32768;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(pathCapacity);
            try
            {
                nint length = LinuxReadLink($"/proc/self/fd/{descriptor}", buffer, pathCapacity);
                if (length <= 0 || length >= pathCapacity || Encoding.UTF8.GetString(buffer, 0, (int)length) != path)
                    throw new InvalidDataException($"Linux path does not resolve to its canonical declared identity: '{path}'.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return status;
        }
        finally { _ = LinuxClose(descriptor); }
    }

    /// <summary>Check the current path against the open output before removing an interrupted copy.</summary>
    internal static void RequireLinuxFileIdentity(SafeFileHandle handle, string path)
    {
        if (IsMacOS)
            RequireMacFileIdentity(handle, path);
        else
            RequireLinuxIdentity(handle.DangerousGetHandle().ToInt32(), path, LinuxIdentity(path));
    }

    private static LinuxStatus RequireLinuxIdentity(int descriptor, string path, LinuxStatus expected)
    {
        if (LinuxStatx(descriptor, "", 0x1100, 0x17ff, out LinuxStatus status) != 0)
            throw LinuxFailure("statx", path);
        ValidateLinuxStatus(status, path);
        if (status.Inode != expected.Inode || status.Mount != expected.Mount ||
            status.DeviceMajor != expected.DeviceMajor || status.DeviceMinor != expected.DeviceMinor)
            throw new InvalidDataException($"Linux path no longer refers to the open file: '{path}'.");
        return status;
    }

    /// <summary>
    /// Validate the supported owner, group, ordinary permissions and absence of extended metadata.
    /// </summary>
    /// <param name="path">The controlled native path.</param>
    /// <param name="mode">The authenticated Unix permission bits.</param>
    internal static void LinuxRequireMode(string path, int mode)
    {
        if (!LinuxModeMatches(path, mode))
            throw new InvalidDataException($"{UnixHostName} ownership or permissions differ from the contract: '{path}'.");
    }

    /// <summary>
    /// Compare ordinary permissions and the current user's supported ownership contract.
    /// </summary>
    /// <param name="path">The controlled native path.</param>
    /// <param name="mode">The authenticated permission bits.</param>
    /// <returns>True if ownership and permissions match, false otherwise.</returns>
    internal static bool LinuxModeMatches(string path, int mode)
    {
        LinuxStatus status = LinuxIdentity(path);
        if (status.Attributes != 0)
            throw new InvalidDataException($"{UnixHostName} inode attributes require a separate metadata contract: '{path}'.");
        int descriptor = LinuxOpen(path, OpenWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open metadata", path);
        try
        {
            if (IsMacOS)
            {
                MacRequireOnlyIgnoredAttributes(descriptor, path);
            }
            else
            {
                nint length = LinuxListAttributes(descriptor, IntPtr.Zero, 0);
                if (length < 0)
                    throw LinuxFailure("list extended metadata", path);
                if (length != 0)
                    throw new InvalidDataException($"Linux extended attributes and ACLs require a separate metadata contract: '{path}'.");
            }
        }
        finally { _ = LinuxClose(descriptor); }
        if (status.User != LinuxUser())
            return false;
        if (status.Group == LinuxGroup())
            return (status.Mode & 0xfff) == mode;
        if (!IsMacOS)
            return false;
        if (!MacInheritsUserGroup(path, status))
            throw new InvalidDataException(
                $"macOS installs require your own group or a group you inherit from a folder you own: '{path}'.");
        return (status.Mode & 0xfff) == mode;
    }

    /// <summary>
    /// Apply and flush explicit ordinary Linux permissions on an owned path.
    /// </summary>
    /// <param name="path">The exclusively owned existing path.</param>
    /// <param name="mode">The authenticated permission bits.</param>
    internal static void LinuxSetMode(string path, int mode)
    {
        LinuxStatus current = LinuxIdentity(path);
        if ((current.Mode & 0xe00) != 0)
            throw new InvalidDataException("Existing special Unix permission bits require a separate metadata contract.");
        if (mode < 0 || mode > 511 || (mode & 256) == 0 ||
            ((current.Mode & 0xf000) == 0x4000 && (mode & 448) != 448))
            throw new InvalidDataException("Unsupported Unix permissions cannot be applied to a controlled path.");
        LinuxRequireMode(path, current.Mode & 0xfff);
        int descriptor = LinuxOpen(path, OpenWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open for permissions", path);
        try
        {
            if (LinuxChmod(descriptor, (uint)mode) != 0 || UnixSync(descriptor) != 0)
                throw LinuxFailure("set and flush permissions", path);
        }
        finally { _ = LinuxClose(descriptor); }
        LinuxRequireMode(path, mode);
    }

    private static volatile bool _missingGetDents;

    // A managed directory walk can stat unrelated symlink targets, including remote filesystems.
    // Read fresh names only. The caller still validates the selected path's metadata and identity.
    internal static bool? LinuxHasExactEntry(string directory, string segment, string path)
    {
        if (_missingGetDents)
            return null;
        int descriptor = LinuxOpen(directory, OpenDirectoryWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open directory for name check", directory);
        byte[]? buffer = null;
        try
        {
            buffer = ArrayPool<byte>.Shared.Rent(32768);
            Span<char> characters = stackalloc char[256];
            bool found = false;
            while (true)
            {
                nint size = LinuxReadEntries(descriptor, buffer, (nuint)buffer.Length);
                if (size == 0)
                    return found;
                if (size < 0)
                {
                    const int interrupted = 4, notImplemented = 38;
                    int error = Marshal.GetLastWin32Error();
                    if (error == interrupted)
                        continue;
                    if (error == notImplemented)
                    {
                        _missingGetDents = true;
                        return null;
                    }
                    throw LinuxFailure("read directory names", directory);
                }
                ReadOnlySpan<byte> batch = buffer.AsSpan(0, checked((int)size));
                while (!batch.IsEmpty)
                {
                    // linux_dirent64 places d_reclen at offset 16 and the terminated name at 19.
                    int length = batch.Length >= 20 ? BitConverter.ToUInt16(batch[16..]) : 0;
                    if (length < 20 || length > batch.Length)
                        throw new InvalidDataException($"Invalid Linux directory entry in '{directory}'.");
                    var bytes = batch[19..length];
                    int end = bytes.IndexOf((byte)0);
                    if (end <= 0)
                        throw new InvalidDataException($"Invalid Linux directory name in '{directory}'.");
                    batch = batch[length..];
                    if (end < segment.Length)
                        continue;
                    if (end > characters.Length)
                        return null;
                    ReadOnlySpan<char> name = characters[..Encoding.UTF8.GetChars(bytes[..end], characters)];
                    if (!name.Equals(segment.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (found || !name.SequenceEqual(segment.AsSpan()))
                        throw new InvalidDataException($"Case alias or collision at '{path}'.");
                    found = true;
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Older libc versions can still use the managed spelling check.
            _missingGetDents = true;
            return null;
        }
        finally
        {
            _ = LinuxClose(descriptor);
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Flush directory metadata after a Linux namespace mutation.
    /// </summary>
    /// <param name="fileSystem">The canonical filesystem.</param>
    /// <param name="path">The affected directory.</param>
    public static void FlushLinuxDirectory(IFileSystem fileSystem, string path)
    {
        if (fileSystem is not RealFileSystem || !IsNativeUnixHost)
            return;
        _ = LinuxIdentity(path);
        int descriptor = LinuxOpen(path, OpenDirectoryWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open directory for flush", path);
        try
        {
            if (UnixSync(descriptor) != 0)
                throw LinuxFailure("flush directory", path);
        }
        finally { _ = LinuxClose(descriptor); }
    }

    /// <summary>Flush the filesystem once before a private prepared tree can enter a transaction.</summary>
    public static void FlushPreparedLinuxTree(IFileSystem fileSystem, string path)
    {
        if (fileSystem is not RealFileSystem || !IsNativeUnixHost)
            return;
        _ = LinuxIdentity(path);
        int descriptor = LinuxOpen(path, OpenDirectoryWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open prepared tree for flush", path);
        try
        {
            if (IsMacOS)
                MacFlushTree(fileSystem, path, descriptor);
            else if (LinuxSyncFileSystem(descriptor) != 0)
                throw LinuxFailure("flush prepared tree", path);
        }
        finally { _ = LinuxClose(descriptor); }
    }

    /// <summary>Decline an old private stage directory while a Linux advisory lock is held.</summary>
    /// <param name="path">The validated directory path.</param>
    internal static void RequireLinuxStageDirectoryUnlocked(string path)
    {
        const int openDirectoryWithoutFollowingLinks = 0xB0800;
        int descriptor = LinuxOpen(path, openDirectoryWithoutFollowingLinks);
        if (descriptor < 0)
            throw LinuxFailure("open directory for stage cleanup", path);
        try { RequireLinuxStageLock(descriptor, path); }
        finally { _ = LinuxClose(descriptor); }
    }

    /// <summary>Require the Linux advisory lock on an already admitted file until its handle closes.</summary>
    /// <param name="handle">The exclusive read handle owned by the caller.</param>
    /// <param name="path">The validated path for diagnostics.</param>
    internal static void RequireLinuxStageFileUnlocked(SafeFileHandle handle, string path)
    {
        int descriptor = handle.DangerousGetHandle().ToInt32();
        RequireLinuxStageLock(descriptor, path);
        // Linux flock and fcntl record locks are independent. Query for a conflict anywhere in the file.
        // An open-file-description query also detects traditional record locks held by the current process.
        const int getOpenFileDescriptionLock = 36;
        const short writeLock = 1;
        const short unlocked = 2;
        var region = new LinuxLockRegion { Type = writeLock };
        if (LinuxFcntl(descriptor, getOpenFileDescriptionLock, ref region) != 0)
            throw LinuxFailure("inspect old stage record locks", path);
        if (region.Type != unlocked)
            throw new IOException($"An old stage file is locked: '{path}'.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxLockRegion
    {
        internal short Type;
        internal short Whence;
        internal long Start;
        internal long Length;
        internal int ProcessId;
    }

    private static void RequireLinuxStageLock(int descriptor, string path)
    {
        const int lockExclusiveWithoutWaiting = 2 | 4;
        if (LinuxFlock(descriptor, lockExclusiveWithoutWaiting) != 0)
            throw LinuxFailure("acquire old stage lock", path);
    }

    private static IOException LinuxFailure(string operation, string path) =>
        new($"{UnixHostName} {operation} failed at '{path}'.", new Win32Exception(Marshal.GetLastWin32Error()));

    private static void ValidateLinuxStatus(LinuxStatus status, string path)
    {
        if ((status.Mask & 0x111f) != 0x111f || (status.Mode & 0xf000) is not (0x4000 or 0x8000) ||
            ((status.Mode & 0xf000) == 0x8000 && status.Links != 1))
            throw new InvalidDataException($"{UnixHostName} path type, hard links or required identity fields are unsupported: '{path}'.");
    }

    internal static void PublishLinuxFile(IFileSystem fileSystem, string source, string destination, bool overwrite,
        bool deferDirectoryFlush = false)
    {
        LinuxStatus candidate = LinuxIdentity(source);
        string sourceParent = fileSystem.Path.GetDirectoryName(source)!;
        string destinationParent = fileSystem.Path.GetDirectoryName(destination)!;
        if (IsMacOS)
            ValidateMacPublication(candidate, destination, destinationParent, overwrite, sourceParent == destinationParent);
        const uint renameExclusive = 4;
        if ((IsMacOS ? MacRename(source, destination, overwrite ? 0u : renameExclusive)
                : LinuxRename(-100, source, -100, destination, overwrite ? 0u : 1u)) != 0)
            throw LinuxFailure("atomic publication", destination);
        if (deferDirectoryFlush && !IsMacOS && !overwrite)
            return;
        FlushLinuxDirectory(fileSystem, sourceParent);
        if (sourceParent != destinationParent)
            FlushLinuxDirectory(fileSystem, destinationParent);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static safe extern int LinuxOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static safe extern int LinuxClose(int descriptor);
    [DllImport("libc", EntryPoint = "getdents64", SetLastError = true)]
    private static safe extern nint LinuxReadEntries(int descriptor, [Out] byte[] buffer, nuint length);
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static safe extern int LinuxFlock(int descriptor, int operation);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static safe extern int LinuxFcntl(int descriptor, int command, ref LinuxLockRegion region);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static safe extern int LinuxStatx(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStatus result);
    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static safe extern nint LinuxReadLink([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer, nuint length);
    [DllImport("libc", EntryPoint = "flistxattr", SetLastError = true)]
    private static safe extern nint LinuxListAttributes(int descriptor, IntPtr buffer, nuint length);
    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static safe extern int LinuxChmod(int descriptor, uint mode);
    private static int UnixSync(int descriptor) => IsMacOS ? MacFullSync(descriptor) : LinuxSync(descriptor);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static safe extern int LinuxSync(int descriptor);
    [DllImport("libc", EntryPoint = "syncfs", SetLastError = true)]
    private static safe extern int LinuxSyncFileSystem(int descriptor);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static safe extern uint LinuxUser();
    [DllImport("libc", EntryPoint = "getegid")]
    private static safe extern uint LinuxGroup();
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static safe extern int LinuxRename(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int targetDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, uint flags);
}
