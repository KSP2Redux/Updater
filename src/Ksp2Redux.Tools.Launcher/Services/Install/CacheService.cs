using System.IO.Abstractions;
using System.IO.Compression;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public interface ICacheService
{
    List<string> IgnoredDirectories { get; }
    void RecursivelyCreateCache(string directory);
    void AddFolder(IZipArchive archive, string directory, string prefix);
    void RecursivelyRestoreCache(string directory, bool isForRepatch=false, bool keepConfig=false);
}

public class CacheService(IFileSystem fileSystem, IZipFileService zipFileService,
    IInstallationStateService installationStateService) : ICacheService
{
    private const string UNINSTALL_TEMP = "UninstallTemp";
    private const string CONFIG = "Redux/Config";
    private const string BUNDLE_CONVERSION = "Redux/BundleConversion";
    private const string MODS = "mods";
    private static readonly string[] StreamingPurge = ["EntityScenes", "ReduxSDK"];

    public List<string> IgnoredDirectories
        => [fileSystem.Path.Combine("KSP2_x64_Data", "StreamingAssets"), UNINSTALL_TEMP, MODS];

    private static StringComparer PathComparer(IFileSystem fs) =>
        fs.Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool IsIgnored(IFileSystem fileSystem, string prefix, IReadOnlyList<string> ignored) =>
        ignored.Contains(prefix, PathComparer(fileSystem));

    private static bool IsModEntry(IFileSystem fs, string name)
    {
        int split = name.AsSpan().IndexOfAny('/', '\\');
        return split > 0 && PathComparer(fs).Equals(name[..split].TrimEnd(' ', '.'), MODS);
    }

    // Older Windows snapshots included Mods when the folder name had different casing.
    // Only those restores need to park mods. Keep the spelling chosen by the player.
    private static string? ModFolderToPreserve(IFileSystem fs, string root, bool archiveHasMods)
    {
        string temp = fs.Path.Combine(root, UNINSTALL_TEMP);
        string missing = fs.Path.Combine(temp, "Missing");
        bool parked = fs.Directory.Exists(fs.Path.Combine(temp, MODS));
        bool deleted = fs.Directory.Exists(fs.Path.Combine(missing, MODS));
        if ((parked || deleted) && (!archiveHasMods || !fs.Directory.Exists(missing) || (parked && deleted)))
            throw UnsafeInterruptedRestore();
        if (!archiveHasMods) return null;
        string mods = fs.DirectoryInfo.New(parked ? temp : root).EnumerateDirectories()
            .SingleOrDefault(item => PathComparer(fs).Equals(item.Name, MODS))?.Name ?? MODS;
        string live = fs.Path.Combine(root, mods);
        if (fs.Directory.Exists(live))
            ValidateRestoreTree(fs, live, mods);
        return mods;
    }

    // Redux/BundleConversion holds the bundle conversion journal and the converted copies. The edits it
    // records live in StreamingAssets, which a restore leaves alone, so the journal has to survive a
    // repatch for the edits to stay revertible.
    public List<string> SavedDirectories = [CONFIG, BUNDLE_CONVERSION];

    // ClearOutFolder removes the executable but leaves the streaming assets and parked settings.
    // Older launchers parked Config without writing the separate Missing directory.
    internal static string? InterruptedRestoreRoot(IFileSystem fs, string exe)
    {
        try
        {
            if (fs.Path.GetFileName(exe) != Ksp2Install.KSP2_EXE_NAME || !fs.Path.IsPathFullyQualified(exe) ||
                fs.Path.GetDirectoryName(exe) is not { } root)
                return null;
            var paths = new InstallTransactionEngine(fs, validateFileStreams: fs is RealFileSystem ? null : _ => { });
            paths.ValidateControlledPath(root);
            paths.ValidateControlledPath(exe);
            if (fs.Path.Exists(exe)) return null;

            string snapshot = fs.Path.Combine(root, "uninstall.zip");
            string streaming = fs.Path.Combine(root, "KSP2_x64_Data", "StreamingAssets");
            string parked = fs.Path.Combine(root, UNINSTALL_TEMP, "Redux", "Config");
            string deleted = fs.Path.Combine(root, UNINSTALL_TEMP, "Missing", "Redux", "Config");
            paths.ValidateControlledPath(snapshot);
            paths.ValidateControlledPath(streaming);
            paths.ValidateControlledPath(parked);
            paths.ValidateControlledPath(deleted);
            return fs.File.Exists(snapshot) && fs.Directory.Exists(streaming) &&
                fs.Directory.Exists(parked) != fs.Directory.Exists(deleted) ? root : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static InvalidDataException UnsafeInterruptedRestore() =>
        LocalizationService.Default.Message("Install.LegacyRestore.Unsafe")
            .ToException(message => new InvalidDataException(message));

    internal static void PrepareInterruptedRestore(IFileSystem fs, IZipFileService zip, string root)
    {
        if (fs.Directory.EnumerateFileSystemEntries(root).Any(path =>
            !Ksp2GameUninstallService.IsKnownGameEntry(fs.Path.GetFileName(path))))
            throw UnsafeInterruptedRestore();

        // RestoreSavedDirectories consumes the whole staging directory, including deletion markers.
        string temp = fs.Path.Combine(root, UNINSTALL_TEMP);
        CheckStaging(temp, "Redux", "Missing", MODS);
        CheckStaging(fs.Path.Combine(temp, "Redux"), "Config", "BundleConversion");
        string missing = fs.Path.Combine(temp, "Missing");
        CheckStaging(missing, "Redux", MODS);
        CheckStaging(fs.Path.Combine(missing, "Redux"), "Config", "BundleConversion");
        CheckStaging(fs.Path.Combine(missing, CONFIG));
        CheckStaging(fs.Path.Combine(missing, BUNDLE_CONVERSION));
        CheckStaging(fs.Path.Combine(missing, MODS));

        // InstallationStateService already checked the directory budget and excluded managed archives.
        using var archive = zip.OpenRead(fs.Path.Combine(root, "uninstall.zip"));
        bool game = false, assembly = false, archiveHasMods = false;
        foreach (var entry in archive.Entries)
        {
            string relative = entry.FullName.Replace('\\', '/');
            string name = StockBaselineManifest.NormalizePath(relative.TrimEnd('/'));
            int type = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (type != 0 && type != (relative.EndsWith('/') ? 0x4000 : 0x8000)) ||
                name.Equals(UNINSTALL_TEMP, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(UNINSTALL_TEMP + "/", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("uninstall.zip", StringComparison.OrdinalIgnoreCase))
                throw UnsafeInterruptedRestore();
            archiveHasMods |= IsModEntry(fs, relative);
            if (entry.Length == 0 || relative.EndsWith('/') || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
                continue;
            game |= name == Ksp2Install.KSP2_EXE_NAME;
            assembly |= name == "KSP2_x64_Data/Managed/Assembly-CSharp.dll";
        }
        if (!game || !assembly) throw UnsafeInterruptedRestore();
        _ = ModFolderToPreserve(fs, root, archiveHasMods);

        // A repatch may also have parked the journal. The normal bundle revert needs it in place.
        string journal = fs.Path.Combine(root, UNINSTALL_TEMP, BUNDLE_CONVERSION);
        if (fs.Directory.Exists(journal))
        {
            fs.Directory.CreateDirectory(fs.Path.Combine(root, "Redux"));
            fs.Directory.Move(journal, fs.Path.Combine(root, BUNDLE_CONVERSION));
        }

        void CheckStaging(string path, params string[] allowed)
        {
            if (!fs.Directory.Exists(path)) return;
            foreach (var item in fs.DirectoryInfo.New(path).EnumerateFileSystemInfos())
            {
                RejectLink(item);
                bool mods = allowed.Contains(MODS) && PathComparer(fs).Equals(item.Name, MODS);
                if (item is not IDirectoryInfo || (!mods && !allowed.Contains(item.Name, StringComparer.Ordinal)))
                    throw UnsafeInterruptedRestore();
            }
        }
    }

    // Paths (relative to the install dir) that are always deleted during a restore, even if they
    // fall under an IgnoredDirectories subtree. Used for Redux-produced artifacts that live inside
    // otherwise-ignored stock folders (e.g. baked subscenes under StreamingAssets).
    public List<string> PurgeOnRestore =>
        [.. StreamingPurge.Select(name => fileSystem.Path.Combine("KSP2_x64_Data", "StreamingAssets", name))];

    internal static void RejectLink(IFileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"The launcher cannot back up or restore a linked file or directory: '{item.FullName}'.");
    }

    // Check before moving settings or deleting any files. The staging folder participates in recovery.
    // Only the two Redux-owned subtrees in StreamingAssets participate in a normal legacy restore.
    internal static void ValidateRestoreTree(IFileSystem fs, string directory, string initialPrefix = "")
    {
        string streaming = fs.Path.Combine("KSP2_x64_Data", "StreamingAssets");
        var comparer = PathComparer(fs);
        Visit(fs.DirectoryInfo.New(directory), initialPrefix);

        void Visit(IDirectoryInfo folder, string prefix)
        {
            RejectLink(folder);
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                if (comparer.Equals(prefix, streaming) && !StreamingPurge.Contains(item.Name, comparer))
                    continue;
                if (item is IDirectoryInfo child)
                {
                    if (prefix.Length != 0 || !comparer.Equals(child.Name, MODS))
                        Visit(child, fs.Path.Combine(prefix, child.Name));
                }
                else
                    RejectLink(item);
            }
        }
    }

    public void RecursivelyCreateCache(string directory)
    {
        installationStateService.EnsureLegacyMutationAllowed(directory);
        var tempFile = fileSystem.Path.Combine(fileSystem.Path.GetTempPath(), $"uninstall-{Guid.CreateVersion7()}.zip");
        try
        {
            using (var saveStream = fileSystem.File.Open(tempFile, FileMode.Create, FileAccess.Write))
            {
                using (var zipArchive = zipFileService.NewArchive(saveStream, ZipArchiveMode.Create, false))
                {
                    AddFolder(zipArchive, directory, "");
                }
            }

            // Preserve the last good backup if a link or read error stops the new snapshot.
            fileSystem.File.Move(tempFile, fileSystem.Path.Combine(directory, "uninstall.zip"), overwrite: true);
        }
        catch
        {
            // A partial snapshot (locked file, full disk) would otherwise sit in the temp folder
            // forever, silently eating disk space across repeated failed attempts.
            try { if (fileSystem.File.Exists(tempFile)) fileSystem.File.Delete(tempFile); } catch { }
            throw;
        }
    }

    public void AddFolder(IZipArchive archive, string directory, string prefix)
    {
        if (IsIgnored(fileSystem, prefix, IgnoredDirectories))
        {
            return;
        }
        var dir = fileSystem.DirectoryInfo.New(directory);
        RejectLink(dir);
        foreach (var file in dir.GetFiles())
        {
            RejectLink(file);
            if (file.Name == "uninstall.zip" && prefix == "") continue;
            archive.CreateEntryFromFile(file.FullName, fileSystem.Path.Combine(prefix, file.Name));
        }

        foreach (var subDir in dir.GetDirectories())
        {
            AddFolder(archive, fileSystem.Path.Combine(directory, subDir.Name), fileSystem.Path.Combine(prefix, subDir.Name));
        }
    }
    
    public void RecursivelyRestoreCache(string directory, bool isForRepatch=false, bool keepConfig=false)
    {
        installationStateService.EnsureLegacyMutationAllowed(directory);
        if (!fileSystem.File.Exists(fileSystem.Path.Combine(directory, "uninstall.zip")))
        {
            throw new CacheRestoreException(directory, "uninstall.zip");
        }

        ValidateRestoreTree(fileSystem, directory);
        string[] keep = isForRepatch ? [.. SavedDirectories] : keepConfig ? [CONFIG] : [];
        string? mods = null;
        string temp = fileSystem.Path.Combine(directory, UNINSTALL_TEMP);
        string missing = fileSystem.Path.Combine(temp, "Missing");
        using (var zipFile = zipFileService.OpenRead(fileSystem.Path.Combine(directory, "uninstall.zip")))
        {
            // The game folder is emptied before the snapshot is extracted, so a damaged entry found mid-extract would
            // leave it half restored. Reading every entry through first checks each one's CRC while nothing is touched.
            bool archiveHasMods = false;
            foreach (var entry in zipFile.Entries)
            {
                ValidateArchiveDestination(directory, entry.FullName);
                archiveHasMods |= IsModEntry(fileSystem, entry.FullName);
                using var stream = entry.Open();
                stream.CopyTo(Stream.Null);
            }

            mods = ModFolderToPreserve(fileSystem, directory, archiveHasMods);
            if (mods is not null)
                keep = [.. keep, mods];

            if (fileSystem.Directory.Exists(temp))
                RestoreSavedDirectories();

            try
            {
                if (keep.Length != 0)
                    ParkSavedDirectories();

                foreach (var relative in PurgeOnRestore)
                {
                    var full = fileSystem.Path.Combine(directory, relative);
                    if (fileSystem.Directory.Exists(full))
                    {
                        fileSystem.Directory.Delete(full, true);
                    }
                    else if (fileSystem.File.Exists(full))
                    {
                        fileSystem.File.Delete(full);
                    }
                }

                ClearOutFolder(directory);
                zipFileService.ExtractToDirectory(zipFile, directory, true);
            }
            finally
            {
                // Recover before the install plan retries, even when ZIP extraction itself failed.
                if (keep.Length != 0 && fileSystem.Directory.Exists(temp))
                    RestoreSavedDirectories();
            }
        }

        if (!isForRepatch)
            fileSystem.File.Delete(fileSystem.Path.Combine(directory, "uninstall.zip"));

        void ParkSavedDirectories()
        {
            // Even an empty Missing directory identifies this restore on rollback or restart.
            // A player who deleted a whole folder must not get the copy from the ZIP back.
            fileSystem.Directory.CreateDirectory(missing);
            foreach (string dir in keep)
            {
                string live = fileSystem.Path.Combine(directory, dir);
                if (!fileSystem.Directory.Exists(live))
                {
                    fileSystem.Directory.CreateDirectory(fileSystem.Path.Combine(missing, dir));
                    continue;
                }
                string saved = fileSystem.Path.Combine(temp, dir);
                fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(saved)!);
                fileSystem.Directory.Move(live, saved);
            }
        }

        void RestoreSavedDirectories()
        {
            bool recorded = fileSystem.Directory.Exists(missing);
            // Keep the Config marker discoverable if a locked mod prevents recovery.
            foreach (string dir in mods is null ? SavedDirectories : SavedDirectories.Prepend(mods))
            {
                string saved = fileSystem.Path.Combine(temp, dir);
                string live = fileSystem.Path.Combine(directory, dir);
                bool parked = fileSystem.Directory.Exists(saved);
                if (!parked && !fileSystem.Directory.Exists(fileSystem.Path.Combine(missing, dir)))
                    continue;

                // The live directory may contain stale data extracted before a crash. Only
                // unmarked leftovers from older repatches defer to a directory already in use.
                if (fileSystem.Directory.Exists(live))
                {
                    if (!recorded && !(keepConfig && dir == CONFIG))
                        continue;
                    fileSystem.Directory.Delete(live, true);
                }
                if (parked)
                {
                    fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(live)!);
                    fileSystem.Directory.Move(saved, live);
                }
            }
            fileSystem.Directory.Delete(temp, true);
        }
    }

    private void ValidateArchiveDestination(string directory, string name)
    {
        // A snapshot must not address the parked settings, even after path normalization.
        string[] parts = name.Split('/', '\\');
        string root = parts[0].TrimEnd(' ', '.');
        if (fileSystem.Path.IsPathRooted(name) || parts.Any(part => part is "." or "..") ||
            root.Equals(UNINSTALL_TEMP, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The uninstall snapshot contains an ambiguous or reserved path.");

        // An older ZIP may write into a subtree the normal restore walk leaves alone.
        if (!root.Equals(MODS, StringComparison.OrdinalIgnoreCase) &&
            !(parts.Length > 1 && root.Equals("KSP2_x64_Data", StringComparison.OrdinalIgnoreCase) &&
              parts[1].TrimEnd(' ', '.').Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase)))
            return;
        foreach (string part in parts)
        {
            directory = fileSystem.Path.Combine(directory, part);
            if (fileSystem.Directory.Exists(directory))
                RejectLink(fileSystem.DirectoryInfo.New(directory));
            else
            {
                if (fileSystem.File.Exists(directory))
                    RejectLink(fileSystem.FileInfo.New(directory));
                break;
            }
        }
    }

    private bool ClearOutFolder(string dir, string prefix="")
    {
        if (IsIgnored(fileSystem, prefix, IgnoredDirectories))
        {
            return false;
        }

        var info = fileSystem.DirectoryInfo.New(dir);
        RejectLink(info);
        foreach (var file in info.GetFiles())
        {
            RejectLink(file);
            if (file.Name == "uninstall.zip" && prefix == "") continue;
            // Windows refuses to delete a read-only file.
            file.IsReadOnly = false;
            file.Delete();
        }

        bool removeFolder = true;
        foreach (var directory in info.GetDirectories())
        {
            var prefix2 = fileSystem.Path.Combine(prefix, directory.Name);
            var dir2 = fileSystem.Path.Combine(dir, directory.Name);
            if (ClearOutFolder(dir2, prefix2))
            {
                directory.Delete(true);
            }
            else
            {
                removeFolder = false;
            }
        }
        return removeFolder;
    }
}
