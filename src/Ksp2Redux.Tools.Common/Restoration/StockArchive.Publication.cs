using System.ComponentModel;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Restoration;

public partial class StockArchive
{
    /// <summary>
    /// Publish verified file bytes with a same-filesystem native rename, without a copy fallback.
    /// </summary>
    /// <remarks>
    /// The caller validates paths and expected destination bytes and excludes concurrent writers.
    /// Virtual filesystem adapters must provide equivalent rename semantics through IFile.Move.
    /// </remarks>
    /// <param name="fileSystem">The filesystem used for validated file operations.</param>
    /// <param name="source">The verified candidate path.</param>
    /// <param name="destination">The validated publication path.</param>
    /// <param name="overwrite">True to replace a verified destination, false to require absence.</param>
    /// <exception cref="IOException">Thrown when the rename fails, including cross-volume publication.</exception>
    public static void PublishFile(IFileSystem fileSystem, string source, string destination, bool overwrite)
    {
        if (fileSystem is not RealFileSystem)
        {
            if (overwrite)
                fileSystem.File.Move(source, destination, true);
            else
                fileSystem.File.Move(source, destination);
            return;
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // File.Move in .NET 10 enables MOVEFILE_COPY_ALLOWED, even with overwrite.
            // The native call deliberately omits that flag and uses validated extended local paths.
            if (!MoveFileEx($@"\\?\{source}", $@"\\?\{destination}", overwrite ? 1u : 0u))
                throw new IOException("Same-volume file publication failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            return;
        }
        if (!IsNativeUnixHost)
            throw new PlatformNotSupportedException("Native archive publication requires Windows, Linux or macOS.");
        PublishLinuxFile(fileSystem, source, destination, overwrite);
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool MoveFileEx(string source, string destination, uint flags);
}
