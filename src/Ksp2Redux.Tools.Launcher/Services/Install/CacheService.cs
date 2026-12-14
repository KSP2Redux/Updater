using System.IO.Abstractions;
using System.IO.Compression;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Wrappers;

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
    public List<string> IgnoredDirectories
        => [fileSystem.Path.Combine("KSP2_x64_Data","StreamingAssets"), "UninstallTemp", "mods"];

    // Redux/BundleConversion holds the bundle conversion journal and the converted copies. The edits it
    // records live in StreamingAssets, which a restore leaves alone, so the journal has to survive a
    // repatch for the edits to stay revertible.
    public List<string> SavedDirectories = ["Redux/Config", "Redux/BundleConversion"];

    // Paths (relative to the install dir) that are always deleted during a restore, even if they
    // fall under an IgnoredDirectories subtree. Used for Redux-produced artifacts that live inside
    // otherwise-ignored stock folders (e.g. baked subscenes under StreamingAssets).
    public List<string> PurgeOnRestore =>
    [
        fileSystem.Path.Combine("KSP2_x64_Data", "StreamingAssets", "EntityScenes"),
        // The player build's linked addressables: its copy of the game catalog and its build manifest.
        fileSystem.Path.Combine("KSP2_x64_Data", "StreamingAssets", "ReduxSDK")
    ];


    public void RecursivelyCreateCache(string directory)
    {
        installationStateService.EnsureLegacyMutationAllowed(directory);
        if (fileSystem.File.Exists(fileSystem.Path.Combine(directory, "uninstall.zip")))
        {
            fileSystem.File.Delete(fileSystem.Path.Combine(directory, "uninstall.zip"));
        }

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

            fileSystem.File.Move(tempFile, fileSystem.Path.Combine(directory, "uninstall.zip"));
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
        if (IgnoredDirectories.Contains(prefix))
        {
            return;
        }
        var dir = fileSystem.DirectoryInfo.New(directory);
        foreach (var file in dir.GetFiles())
        {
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

        string[] keep = isForRepatch ? [.. SavedDirectories] : keepConfig ? ["Redux/Config"] : [];
        using (var zipFile = zipFileService.OpenRead(fileSystem.Path.Combine(directory, "uninstall.zip")))
        {
            // The game folder is emptied before the snapshot is extracted, so a damaged entry found mid-extract would
            // leave it half restored. Reading every entry through first checks each one's CRC while nothing is touched.
            foreach (var entry in zipFile.Entries)
            {
                using var stream = entry.Open();
                stream.CopyTo(Stream.Null);
            }

            // A repatch retry keeps directories already back in use. During migration the live
            // config may have just been extracted from the old snapshot, so prefer the parked copy.
            var leftoverTemp = fileSystem.Path.Combine(directory, "UninstallTemp");
            if (fileSystem.Directory.Exists(leftoverTemp))
            {
                foreach (var dir in SavedDirectories)
                {
                    var leftover = fileSystem.Path.Combine(leftoverTemp, dir);
                    var live = fileSystem.Path.Combine(directory, dir);
                    if (fileSystem.Directory.Exists(leftover) && (!fileSystem.Directory.Exists(live) || (keepConfig && dir == "Redux/Config")))
                    {
                        RestoreSavedDirectory(leftover, live);
                    }
                }
                fileSystem.Directory.Delete(leftoverTemp, true);
            }

            if (keep.Length != 0)
            {
                fileSystem.Directory.CreateDirectory(fileSystem.Path.Combine(directory, "UninstallTemp"));
                foreach (var dir in keep)
                {
                    if (fileSystem.Directory.Exists(fileSystem.Path.Combine(directory, dir)))
                    {
                        var parentDirectory = fileSystem.DirectoryInfo.New(fileSystem.Path.Combine(directory, "UninstallTemp", dir)).Parent!;
                        if (!parentDirectory.Exists)
                        {
                            parentDirectory.Create();
                        }
                        fileSystem.Directory.Move(fileSystem.Path.Combine(directory, dir), fileSystem.Path.Combine(directory, "UninstallTemp", dir));
                    }
                }
            }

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
        
        if (keep.Length != 0)
        {
            foreach (string dir in keep)
            {
                string saved = fileSystem.Path.Combine(directory, "UninstallTemp", dir);
                if (fileSystem.Directory.Exists(saved))
                    RestoreSavedDirectory(saved, fileSystem.Path.Combine(directory, dir));
            }
            fileSystem.Directory.Delete(fileSystem.Path.Combine(directory, "UninstallTemp"), true);
        }
        if (!isForRepatch)
            fileSystem.File.Delete(fileSystem.Path.Combine(directory, "uninstall.zip"));
    }

    // Restore the whole settings directory so files the player deleted stay deleted.
    private void RestoreSavedDirectory(string saved, string live)
    {
        fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(live)!);
        if (fileSystem.Directory.Exists(live))
            fileSystem.Directory.Delete(live, true);
        fileSystem.Directory.Move(saved, live);
    }

    private bool ClearOutFolder(string dir, string prefix="")
    {
        if (IgnoredDirectories.Contains(prefix))
        {
            return false;
        }

        var info = fileSystem.DirectoryInfo.New(dir);
        foreach (var file in info.GetFiles())
        {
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