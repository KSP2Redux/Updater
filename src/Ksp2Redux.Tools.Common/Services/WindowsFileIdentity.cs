using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ksp2Redux.Tools.Common.Services;

// FILE_ID_INFO includes the volume and the 128-bit identifier needed on ReFS.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct WindowsFileIdentity(ulong Volume, Guid FileId)
{
    // FILE_STANDARD_INFO includes the native link count even for files with names outside the install.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct StandardInfo(long AllocationSize, long EndOfFile, uint Links, byte DeletePending, byte Directory);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out StandardInfo info, int size);

    internal static bool HasSingleLink(SafeFileHandle handle) =>
        GetFileInformationByHandleEx(handle, 1, out StandardInfo info, Marshal.SizeOf<StandardInfo>()) &&
        info is { Links: 1, DeletePending: 0, Directory: 0 };

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out WindowsFileIdentity identity, int size);

    internal static bool TryGet(SafeFileHandle handle, out WindowsFileIdentity identity)
    {
        const int FILE_ID_INFO_CLASS = 18;
        return GetFileInformationByHandleEx(handle, FILE_ID_INFO_CLASS, out identity, Marshal.SizeOf<WindowsFileIdentity>()) &&
            identity.Volume != 0 && identity.FileId != Guid.Empty;
    }
}
