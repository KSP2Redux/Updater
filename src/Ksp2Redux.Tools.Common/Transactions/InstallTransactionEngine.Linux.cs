using System.Runtime.InteropServices;
using Ksp2Redux.Tools.Common.Restoration;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    // Linux and macOS share the native Unix adapter, which branches only at the system calls.
    private bool IsNativeLinux => _fileSystem is RealFileSystem && StockArchive.IsNativeUnixHost;

    private void ValidateNativePathIdentity(string path, bool readOnlyReference = false)
    {
        if (IsNativeLinux)
            _ = StockArchive.LinuxIdentity(path, readOnlyReference);
        else
            ValidateWindowsPathIdentity(path);
    }

    private static void ValidateNativeFileStreams(string path)
    {
        if (StockArchive.IsNativeUnixHost)
            _ = StockArchive.LinuxIdentity(path);
        else
            ValidateWindowsFileStreams(path);
    }

    private List<(string Inode, string Relative)> LinuxAnchors(string path)
    {
        var anchors = new List<(string Inode, string Relative)>();
        string relative = "";
        for (string? current = path; current is not null; current = _fileSystem.Path.GetDirectoryName(current))
        {
            if (_fileSystem.Path.Exists(current))
            {
                var identity = StockArchive.LinuxIdentity(current, readOnlyReference: true);
                // Missing descendants have no inode to compare. APFS can resolve different
                // normalization forms to the same name even on case-sensitive volumes.
                string suffix = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? relative.Normalize() : relative;
                anchors.Add(($"{identity.DeviceMajor}:{identity.DeviceMinor}:{identity.Inode}", suffix));
            }
            relative = _fileSystem.Path.GetFileName(current) + (relative.Length == 0 ? "" : "/" + relative);
        }
        return anchors;
    }

    private bool LinuxOverlaps(string first, string second)
    {
        StringComparison comparison = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rightAnchors = LinuxAnchors(second);
        foreach (var left in LinuxAnchors(first))
        {
            foreach (var right in rightAnchors)
            {
                if (left.Inode == right.Inode && (left.Relative.Length == 0 || right.Relative.Length == 0 ||
                    left.Relative.Equals(right.Relative, comparison) || left.Relative.StartsWith(right.Relative + "/", comparison) ||
                    right.Relative.StartsWith(left.Relative + "/", comparison)))
                    return true;
            }
        }
        return false;
    }

    private void ValidateLinuxRoots(InstallTransactionPlan plan)
    {
        if (!IsNativeLinux)
            return;
        if (!plan.Current.HasUnixMetadata || !plan.Target.HasUnixMetadata || !plan.Stock.HasUnixMetadata)
            throw new InvalidDataException("Native Unix transactions require explicit version-two Unix metadata.");
        string parent = _fileSystem.Path.GetDirectoryName(plan.TransactionRoot)!;
        var installation = StockArchive.LinuxIdentity(plan.InstallRoot);
        var transaction = StockArchive.LinuxIdentity(parent);
        if (installation.Mount != transaction.Mount || installation.DeviceMajor != transaction.DeviceMajor ||
            installation.DeviceMinor != transaction.DeviceMinor)
            throw new InvalidDataException("Transaction storage must use the exact installation mount.");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && installation.Group != transaction.Group)
            throw new InvalidDataException("macOS transaction storage must inherit the installation's group.");
        foreach (string directory in plan.Current.Directories.Intersect(plan.Target.Directories))
        {
            if (plan.Current.UnixDirectoryModes[directory] != plan.Target.UnixDirectoryModes[directory])
                throw new NotSupportedException("Changing existing Unix directory permissions requires a directory metadata transaction.");
        }
    }

    private void SetLinuxMode(string path, int? mode)
    {
        if (IsNativeLinux && mode is not null)
            StockArchive.LinuxSetMode(path, mode.Value);
    }

    private void RequireLinuxDirectoryMode(string path, StockBaselineManifest manifest, string relative)
    {
        if (IsNativeLinux)
            StockArchive.LinuxRequireMode(path, manifest.UnixDirectoryModes[relative]);
    }

    private void FlushParent(string path) =>
        StockArchive.FlushLinuxDirectory(_fileSystem, _fileSystem.Path.GetDirectoryName(path)!);

    private void CreateDirectory(string path)
    {
        StockArchive.CreateDirectory(_fileSystem, path);
    }
}
