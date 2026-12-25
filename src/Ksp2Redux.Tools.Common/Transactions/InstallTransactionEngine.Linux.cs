using System.Runtime.InteropServices;
using Ksp2Redux.Tools.Common.Restoration;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    // Linux and macOS share the native Unix adapter, which branches only at the system calls.
    private bool IsNativeLinux => _fileSystem is RealFileSystem && StockArchive.IsNativeUnixHost;

    // Another library may be reached through a link. Resolve it only for protection.
    // The selected installation, sources and writable paths still require canonical paths.
    internal string ProtectedProfileDirectory(string directory)
    {
        if (!IsNativeLinux)
            return directory;

        DiskPath(directory);
        // Steam may already have moved the game. Preserve the absent suffix under its linked library.
        for (var current = _fileSystem.DirectoryInfo.New(directory); current.Parent is not null; current = current.Parent)
        {
            if (current.LinkTarget is null) continue;
            var target = current.ResolveLinkTarget(returnFinalTarget: true)
                ?? throw new InvalidDataException("An installation link changed while checking profile paths.");
            string physical = target.FullName + directory[current.FullName.Length..];
            ValidateReferencedPath(physical);
            return physical;
        }
        return directory;
    }

    internal bool OverlapsProfileDirectory(string path, string directory)
    {
        string physical = ProtectedProfileDirectory(directory);
        if (physical != directory)
        {
            bool mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            var comparison = mac ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string first = mac ? path.Normalize() : path;
            string second = mac ? directory.Normalize() : directory;
            if (first.Equals(second, comparison) || first.StartsWith(second + "/", comparison) || second.StartsWith(first + "/", comparison))
                return true;
        }
        return PathsOverlap(path, physical);
    }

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
