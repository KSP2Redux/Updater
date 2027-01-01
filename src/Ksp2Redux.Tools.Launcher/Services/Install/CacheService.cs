using System.Buffers;
using System.IO.Abstractions;
using System.IO.Compression;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public interface ICacheService
{
    List<string> IgnoredDirectories { get; }
    void RecursivelyCreateCache(string directory, bool omitPrepatchMarker = false);
    void AddFolder(IZipArchive archive, string directory, string prefix);
    ICacheRestore OpenRestore(string directory, CancellationToken ct, Action<LogMessage>? log = null, bool interrupted = false,
        IReadOnlyDictionary<string, byte[]>? patchOutputs = null);
}

/// <summary>Keeps the verified ZIP open across bundle reversion until extraction or cancellation.</summary>
public interface ICacheRestore : IDisposable
{
    void Restore(bool isForRepatch = false, bool keepConfig = false);
}

public partial class CacheService(IFileSystem fileSystem, IZipFileService zipFileService,
    IInstallationStateService installationStateService) : ICacheService
{
    private const string UNINSTALL_TEMP = "UninstallTemp";
    private const string CONFIG = "Redux/Config";
    private const string BUNDLE_CONVERSION = "Redux/BundleConversion";
    internal const string CORE_CONFIG = "Redux/config.json";
    private static readonly string[] PlayerSettings = [CORE_CONFIG, "disabled_plugins.cfg", "feature_defaults.cfg"];
    private const string SCRIPTS = "scripts";
    internal const string BEPINEX = "BepInEx";
    // SpaceWarp uses mods and scripts. KSP1 imports can also live under any of the three Mods paths.
    private static readonly string[] ModFolders = ["mods", "Mods", "GameData/Mods", "KSP2_x64_Data/Mods", SCRIPTS, BEPINEX];
    private static readonly string[] StreamingPurge = ["EntityScenes", "ReduxSDK"];

    public List<string> IgnoredDirectories
        => [fileSystem.Path.Combine("KSP2_x64_Data", "StreamingAssets"), UNINSTALL_TEMP,
            .. ModFolders.Select(path => path.Replace('/', fileSystem.Path.DirectorySeparatorChar))];

    internal static StringComparer PathComparer(IFileSystem fs, string root) =>
        fs.Path.DirectorySeparatorChar == '\\' ||
        (fs is RealFileSystem && new OperatingSystemService().IsMacOS() && !StockArchive.MacVolumeIsCaseSensitive(root))
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    internal static bool IsIgnored(IFileSystem fs, string directory, string prefix, IReadOnlyList<string> ignored) =>
        ignored.Contains(prefix, StringComparer.Ordinal) ||
        (ignored.Contains(prefix, StringComparer.OrdinalIgnoreCase) &&
         PathComparer(fs, fs.Path.GetDirectoryName(directory) ?? directory) == StringComparer.OrdinalIgnoreCase) ||
        IsWinePrefix(fs, directory, prefix);

    // Some Linux launchers keep the Wine prefix in the game folder. It holds the player's data and links to
    // the whole disk, so leave it in place and never walk it. Recognize it by layout because its name varies.
    internal static bool IsWinePrefix(IFileSystem fs, string directory, string relative) =>
        relative.Length != 0 && relative.IndexOfAny(['/', '\\']) < 0 && relative != UNINSTALL_TEMP &&
        !Ksp2GameUninstallService.IsKnownGameEntry(relative) &&
        fs.Directory.Exists(fs.Path.Combine(directory, "dosdevices")) &&
        fs.Directory.Exists(fs.Path.Combine(directory, "drive_c"));

    internal static bool IsModFolder(IFileSystem fs, string root, string relative) =>
        ModFolders.Contains(relative, PathComparer(fs, root));

    internal static bool IsPlayerSetting(IFileSystem fs, string directory, string relative)
    {
        string path = relative.Replace(fs.Path.DirectorySeparatorChar, '/');
        return PlayerSettings.Contains(path, StringComparer.Ordinal) ||
            (PlayerSettings.Contains(path, StringComparer.OrdinalIgnoreCase) &&
             PathComparer(fs, directory) == StringComparer.OrdinalIgnoreCase);
    }

    // Most restores leave mods in place. Park only folders an older ZIP would overwrite.
    // Keep distinct folders on case-sensitive volumes and preserve the player's spelling on other volumes.
    private static string[] ModFoldersToPreserve(IFileSystem fs, string root, IReadOnlyList<IZipArchiveEntry> entries)
    {
        string temp = fs.Path.Combine(root, UNINSTALL_TEMP);
        string missing = fs.Path.Combine(temp, "Missing");
        var comparer = PathComparer(fs, root);
        var comparison = comparer == StringComparer.OrdinalIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var names = entries.Select(entry => entry.FullName.Replace('\\', '/')).ToArray();
        List<string> keep = [];
        foreach (string folder in ModFolders.Distinct(comparer))
        {
            string prefix = folder + "/";
            bool archived = names.Any(name => name.StartsWith(prefix, comparison));
            bool parked = fs.Directory.Exists(fs.Path.Combine(temp, folder));
            bool deleted = fs.Directory.Exists(fs.Path.Combine(missing, folder));
            if ((parked || deleted) && (!archived || !fs.Directory.Exists(missing) || (parked && deleted)))
                throw UnsafeInterruptedRestore();
            if (!archived) continue;

            string live = fs.Path.Combine(root, folder);
            if (fs.Directory.Exists(live))
                ValidateRestoreTree(fs, live, folder);
            string source = parked ? temp : root;
            string parent = fs.Path.GetDirectoryName(fs.Path.Combine(source, folder))!;
            var actual = fs.Directory.Exists(parent) ? fs.DirectoryInfo.New(parent).EnumerateDirectories()
                .SingleOrDefault(item => comparer.Equals(item.Name, fs.Path.GetFileName(folder))) : null;
            keep.Add(actual is null ? folder : fs.Path.GetRelativePath(source, actual.FullName));
        }
        return [.. keep];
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
            if (!fs.File.Exists(snapshot) || !fs.Directory.Exists(streaming))
                return null;

            // After a failed rollback, the settings may already be back in place.
            string retry = fs.Path.Combine(root, UNINSTALL_TEMP, "Missing", Ksp2Install.KSP2_EXE_NAME);
            paths.ValidateControlledPath(retry);
            if (fs.Path.Exists(retry))
                return IsStandaloneRetryMarker(fs, retry) ? root : null;
            return fs.Directory.Exists(parked) != fs.Directory.Exists(deleted) ? root : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsStandaloneRetryMarker(IFileSystem fs, string retry)
    {
        string missing = fs.Path.GetDirectoryName(retry)!;
        string temp = fs.Path.GetDirectoryName(missing)!;
        var comparer = PathComparer(fs, temp);
        return fs.Directory.Exists(retry) && !fs.Directory.EnumerateFileSystemEntries(retry).Any() &&
            fs.Directory.EnumerateFileSystemEntries(missing).SequenceEqual([retry], comparer) &&
            fs.Directory.EnumerateFileSystemEntries(temp).SequenceEqual([missing], comparer);
    }

    internal static InvalidDataException UnsafeInterruptedRestore() =>
        LocalizationService.Default.Message("Install.LegacyRestore.Unsafe")
            .ToException(message => new InvalidDataException(message));

    internal static void PrepareInterruptedRestore(IFileSystem fs, IZipFileService zip, string root)
    {
        ValidateRestoreTree(fs, root);
        string path = fs.Path.Combine(root, "uninstall.zip");
        using var archive = zip.OpenRead(path);
        var entries = archive.Entries;
        RequireGameFiles(fs, root, path, entries);
        PrepareInterruptedRestore(fs, root, entries);
    }

    // A valid ZIP can still be empty or incomplete. Require the core game
    // files and refuse to remove a Unity runtime the backup cannot replace.
    private static void RequireGameFiles(IFileSystem fs, string root, string archivePath, IReadOnlyList<IZipArchiveEntry> entries)
    {
        const string code = "KSP2_x64_Data/Managed/Assembly-CSharp.dll";
        var comparer = PathComparer(fs, root);
        var required = new HashSet<string>(comparer) { Ksp2Install.KSP2_EXE_NAME, code };
        foreach (string runtime in new[] { "UnityPlayer.dll", "KSP2_x64_Data/globalgamemanagers" })
        {
            if (fs.File.Exists(fs.Path.Combine(root, runtime)))
                required.Add(runtime);
        }
        foreach (var entry in entries)
        {
            if (entry.Length <= 0 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
                continue;
            required.Remove(entry.FullName.Replace('\\', '/'));
            if (required.Count == 0)
                return;
        }

        var detail = LocalizationService.Default.Message("Cache.MissingGameFile", required.First());
        throw LocalizationService.Default.Message("Cache.ReadFailed", archivePath, detail)
            .ToException(message => new InvalidDataException(message)
                { Data = { [FullSourceInstallationService.RECOVERY_GUIDANCE] = true } });
    }

    private static void PrepareInterruptedRestore(IFileSystem fs, string root, IReadOnlyList<IZipArchiveEntry> entries)
    {
        var comparer = PathComparer(fs, root);
        string temp = fs.Path.Combine(root, UNINSTALL_TEMP);
        string missing = fs.Path.Combine(temp, "Missing");
        // Modern repatches always record missing folders before clearing the game.
        // The validated tree can still contain ordinary player files at that point.
        // For older layouts, keep the stricter check on the selected game root.
        bool recorded = fs.Directory.Exists(missing);
        foreach (string path in fs.Directory.EnumerateFileSystemEntries(root))
        {
            string name = fs.Path.GetFileName(path);
            if (Ksp2GameUninstallService.IsKnownGameEntry(name)) continue;
            if (comparer.Equals(name, SCRIPTS) && fs.Directory.Exists(path)) continue;
            if (IsWinePrefix(fs, path, name)) continue;
            if (IsPlayerSetting(fs, root, name) && fs.File.Exists(path))
            {
                RejectLink(fs.FileInfo.New(path));
                continue;
            }
            if (recorded) continue;
            if (!comparer.Equals(name, "GameData") || !fs.Directory.Exists(path))
                throw UnsafeInterruptedRestore();
            RejectLink(fs.DirectoryInfo.New(path));
            CheckStaging(path, "Mods");
        }

        // RestoreSavedDirectories consumes the whole staging directory, including deletion markers.
        CheckStaging(temp, "Redux", "Missing", "mods", "Mods", "KSP2_x64_Data", "GameData", SCRIPTS, BEPINEX);
        CheckStaging(fs.Path.Combine(temp, "Redux"), "Config", "BundleConversion");
        CheckStaging(missing, "Redux", "mods", "Mods", "KSP2_x64_Data", "GameData", SCRIPTS, BEPINEX, Ksp2Install.KSP2_EXE_NAME);
        CheckStaging(fs.Path.Combine(missing, Ksp2Install.KSP2_EXE_NAME));
        foreach (string stage in new[] { temp, missing })
        {
            CheckStaging(fs.Path.Combine(stage, "KSP2_x64_Data"), "Mods");
            CheckStaging(fs.Path.Combine(stage, "GameData"), "Mods");
        }
        CheckStaging(fs.Path.Combine(missing, "Redux"), "Config", "BundleConversion");
        CheckStaging(fs.Path.Combine(missing, CONFIG));
        CheckStaging(fs.Path.Combine(missing, BUNDLE_CONVERSION));
        foreach (string folder in ModFolders)
            CheckStaging(fs.Path.Combine(missing, folder));

        // InstallationStateService already checked the directory budget and excluded managed archives.
        foreach (var entry in entries)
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
        }
        _ = ModFoldersToPreserve(fs, root, entries);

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
                string relative = fs.Path.GetRelativePath(temp, item.FullName);
                if (item is IFileInfo && IsPlayerSetting(fs, root, relative) &&
                    fs.Directory.Exists(missing) && !fs.Directory.Exists(fs.Path.Combine(missing, relative)))
                    continue;
                if (item is IDirectoryInfo marker && IsPlayerSetting(fs, root, fs.Path.GetRelativePath(missing, item.FullName)) &&
                    !marker.EnumerateFileSystemInfos().Any())
                    continue;
                if (item is not IDirectoryInfo || !allowed.Contains(item.Name, comparer))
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
    internal static void ValidateRestoreTree(IFileSystem fs, string directory, string initialPrefix = "", List<string>? files = null)
    {
        string streaming = fs.Path.Combine("KSP2_x64_Data", "StreamingAssets");
        var root = fs.DirectoryInfo.New(directory);
        RejectLink(root);
        var comparer = PathComparer(fs, directory);
        Visit(root, initialPrefix);

        void Visit(IDirectoryInfo folder, string prefix)
        {
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                if (comparer.Equals(prefix, streaming) && !StreamingPurge.Contains(item.Name, comparer))
                    continue;
                if (item is IDirectoryInfo child)
                {
                    string path = fs.Path.Combine(prefix, child.Name);
                    if (IsWinePrefix(fs, child.FullName, path))
                        continue;
                    if (IsPlayerSetting(fs, directory, path))
                        throw UnsafeInterruptedRestore();
                    if (!ModFolders.Contains(path.Replace('\\', '/'), comparer))
                    {
                        RejectLink(child);
                        Visit(child, path);
                    }
                }
                else
                {
                    RejectLink(item);
                    files?.Add(fs.Path.Combine(prefix, item.Name));
                }
            }
        }
    }

    public void RecursivelyCreateCache(string directory, bool omitPrepatchMarker = false)
    {
        installationStateService.EnsureLegacyMutationAllowed(directory);
        var tempFile = fileSystem.Path.Combine(fileSystem.Path.GetTempPath(), $"uninstall-{Guid.CreateVersion7()}.zip");
        try
        {
            using (var saveStream = fileSystem.File.Open(tempFile, FileMode.Create, FileAccess.Write))
            {
                using (var zipArchive = zipFileService.NewArchive(saveStream, ZipArchiveMode.Create, false))
                {
                    AddFolder(zipArchive, directory, "", omitPrepatchMarker);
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

    public void AddFolder(IZipArchive archive, string directory, string prefix) =>
        AddFolder(archive, directory, prefix, omitPrepatchMarker: false);

    private void AddFolder(IZipArchive archive, string directory, string prefix, bool omitPrepatchMarker)
    {
        if (IsIgnored(fileSystem, directory, prefix, IgnoredDirectories))
        {
            return;
        }
        var dir = fileSystem.DirectoryInfo.New(directory);
        RejectLink(dir);
        foreach (var file in dir.GetFiles())
        {
            RejectLink(file);
            if (file.Name == "uninstall.zip" && prefix == "") continue;
            if (prefix == "" && omitPrepatchMarker && PathComparer(fileSystem, directory).Equals(file.Name, Ksp2Install.PrepatchMarker))
                continue;
            archive.CreateEntryFromFile(file.FullName, fileSystem.Path.Combine(prefix, file.Name).Replace(fileSystem.Path.DirectorySeparatorChar, '/'));
        }

        foreach (var subDir in dir.GetDirectories())
        {
            AddFolder(archive, fileSystem.Path.Combine(directory, subDir.Name), fileSystem.Path.Combine(prefix, subDir.Name));
        }
    }
    
    public void RecursivelyRestoreCache(string directory, bool isForRepatch=false, bool keepConfig=false)
    {
        using var restore = OpenRestore(directory, CancellationToken.None);
        restore.Restore(isForRepatch, keepConfig);
    }

    public ICacheRestore OpenRestore(string directory, CancellationToken ct, Action<LogMessage>? log = null, bool interrupted = false,
        IReadOnlyDictionary<string, byte[]>? patchOutputs = null)
    {
        ct.ThrowIfCancellationRequested();
        installationStateService.EnsureLegacyMutationAllowed(directory);
        string archivePath = fileSystem.Path.Combine(directory, "uninstall.zip");
        if (!fileSystem.File.Exists(archivePath))
        {
            throw new CacheRestoreException(directory, "uninstall.zip");
        }

        // A managed upgrade already took a complete, independently verified rollback copy.
        List<string>? files = LegacyRestoreScope.Current is null ? [] : null;
        ValidateRestoreTree(fileSystem, directory, files: files);
        var archive = zipFileService.OpenRead(archivePath);
        LegacyFileRecovery? recovery = null;
        try
        {
            var entries = archive.Entries;
            List<StockBaselineFile>? extracted = LegacyRestoreScope.Current is null ? null : new(entries.Count);
            if (files is not null)
                recovery = new LegacyFileRecovery(fileSystem, directory, entries.Select(entry => entry.FullName), log, patchOutputs);
            VerifyEntries(directory, archivePath, entries, extracted, recovery, ct);
            RequireGameFiles(fileSystem, directory, archivePath, entries);
            string[] mods = ModFoldersToPreserve(fileSystem, directory, entries);
            ct.ThrowIfCancellationRequested();
            recovery?.ReserveIfNeeded(files!);
            if (interrupted)
                PrepareInterruptedRestore(fileSystem, directory, entries);
            return new CheckedRestore(archive, recovery, (zip, repatch, keepConfig) =>
                RestoreChecked(directory, archivePath, zip, mods, extracted, repatch, keepConfig, recovery));
        }
        catch
        {
            archive.Dispose();
            recovery?.Dispose();
            throw;
        }
    }

    // Complete the CRC pass before moving even the conversion journal. A scoped
    // upgrade also uses these reads to identify files it may remove on rollback.
    private void VerifyEntries(string directory, string archivePath, IReadOnlyList<IZipArchiveEntry> entries,
        List<StockBaselineFile>? extracted, LegacyFileRecovery? recovery, CancellationToken ct)
    {
        var phase = new InstallProgressMessage("Verifying the original game backup", "Install.Progress.VerifyingStockBackup");
        using var verification = new FileWorkProgress(phase, entries.Count, entries.Sum(entry => entry.Length), showByteProgress: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                ValidateArchiveDestination(directory, entry.FullName);
                string name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/') && entry.Length != 0)
                    throw UnsafeInterruptedRestore();
                bool fingerprint = extracted is not null || !LegacyFileRecovery.IsStockPayload(name) ||
                    name is "KSP2_x64_Data/boot.config" or "KSP2_x64_Data/Plugins/Steamworks.NET.txt";
                using var item = verification.BeginFile();
                long read = 0;
                try
                {
                    using var stream = entry.Open();
                    int count;
                    while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (fingerprint)
                            hash.AppendData(buffer, 0, count);
                        read += count;
                        item.ReportBytes(read);
                    }
                    if (read != entry.Length)
                        throw new InvalidDataException("The backup entry length does not match its directory record.");
                }
                catch (Exception error) when (error is InvalidDataException or IOException)
                {
                    var detail = LocalizationService.Default.Message("Cache.EntryReadFailed", entry.FullName, error.ToLogMessage());
                    throw LocalizationService.Default.Message("Cache.ReadFailed", archivePath, detail)
                        .ToException(message => new InvalidDataException(message, error)
                            { Data = { [FullSourceInstallationService.RECOVERY_GUIDANCE] = true } });
                }
                if (extracted is not null)
                    extracted.Add(new StockBaselineFile(name, read, Convert.ToHexString(hash.GetHashAndReset())));
                else if (fingerprint)
                    recovery!.RecordOriginal(name, hash.GetHashAndReset());
                item.Complete(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class CheckedRestore(IZipArchive archive, LegacyFileRecovery? recovery, Action<IZipArchive, bool, bool> restore) : ICacheRestore
    {
        private IZipArchive? _archive = archive;

        public void Restore(bool isForRepatch, bool keepConfig)
        {
            var zip = _archive ?? throw new ObjectDisposedException(nameof(CheckedRestore));
            _archive = null;
            restore(zip, isForRepatch, keepConfig);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            _archive = null;
            recovery?.Dispose();
        }
    }

    private void RestoreChecked(string directory, string archivePath, IZipArchive zipFile, string[] mods,
        List<StockBaselineFile>? extracted, bool isForRepatch, bool keepConfig, LegacyFileRecovery? recovery)
    {
        var upgrade = LegacyRestoreScope.Current;
        string[] keep = isForRepatch ? [.. SavedDirectories, .. mods] : keepConfig ? [CONFIG, .. mods] : mods;
        bool keepSettings = isForRepatch || keepConfig;
        string temp = fileSystem.Path.Combine(directory, UNINSTALL_TEMP);
        string missing = fileSystem.Path.Combine(temp, "Missing");
        using (zipFile)
        {
            // Recheck the mutation boundary after a potentially lengthy bundle revert.
            installationStateService.EnsureLegacyMutationAllowed(directory);
            ValidateRestoreTree(fileSystem, directory);

            bool parkingStarted = false;
            bool restored = false;
            try
            {
                if (fileSystem.Directory.Exists(temp))
                    RestoreSavedDirectories();

                // Older ZIPs require parking whole mod folders. Retire verified
                // patch output while it is still visible at its installed path.
                if (recovery != null)
                {
                    foreach (string dir in keep)
                        recovery.RetirePatchOutputs(fileSystem.Path.Combine(directory, dir), dir.Replace('/', fileSystem.Path.DirectorySeparatorChar));
                    if (keepSettings)
                    {
                        foreach (string setting in PlayerSettings)
                            recovery.RetireSetting(setting);
                    }
                    recovery.ProtectArchivedStreamingFiles();
                }

                if (keep.Length != 0)
                {
                    parkingStarted = true;
                    ParkSavedDirectories();
                }

                foreach (var relative in PurgeOnRestore)
                {
                    var full = fileSystem.Path.Combine(directory, relative);
                    if (fileSystem.Directory.Exists(full))
                    {
                        if (recovery is null)
                            DeleteRestoreDirectory(fileSystem, full);
                        else
                        {
                            ClearOutFolder(fileSystem, full, null, relative, recovery);
                            fileSystem.Directory.Delete(full);
                        }
                    }
                    else if (fileSystem.File.Exists(full))
                    {
                        if (recovery?.HandleFile(fileSystem.FileInfo.New(full), relative) == FileAction.Preserve)
                            continue;
                        upgrade?.Require(full, directory: false);
                        fileSystem.File.Delete(full);
                    }
                }

                ClearOutFolder(fileSystem, directory, IgnoredDirectories, recovery: recovery);
                // Older ZIPs can replace a bundle under the otherwise untouched StreamingAssets.
                // Clear just those backed-up files so extraction can refuse all later arrivals.
                if (extracted is not null)
                {
                    foreach (var file in extracted)
                    {
                        if (!file.Path.StartsWith("KSP2_x64_Data/StreamingAssets/", StringComparison.OrdinalIgnoreCase) || file.Path.EndsWith('/'))
                            continue;
                        string path = fileSystem.Path.Combine(directory, file.Path);
                        if (!fileSystem.File.Exists(path))
                            continue;
                        upgrade!.Require(path, directory: false);
                        fileSystem.File.Delete(path);
                    }
                }
                zipFileService.ExtractToDirectory(zipFile, directory, overwriteFiles: upgrade is null);
                upgrade?.RecordExtraction(extracted!);
                restored = true;
            }
            finally
            {
                try
                {
                    // Recover before the install plan retries, even when ZIP extraction itself failed.
                    if (parkingStarted && fileSystem.Directory.Exists(temp))
                        RestoreSavedDirectories();
                }
                finally
                {
                    // A locked staging root can remain empty after we return the settings.
                    // Keep recovery available even if the lock outlasts both attempts.
                    if (!restored && recovery != null &&
                        !fileSystem.Path.Exists(fileSystem.Path.Combine(directory, Ksp2Install.KSP2_EXE_NAME)) &&
                        (!fileSystem.Path.Exists(temp) || !fileSystem.Directory.EnumerateFileSystemEntries(temp).Any()))
                        CreateStagingDirectory(fileSystem.Path.Combine(missing, Ksp2Install.KSP2_EXE_NAME));
                }
            }
        }

        if (!isForRepatch)
        {
            upgrade?.Require(archivePath, directory: false);
            fileSystem.File.Delete(archivePath);
        }

        void CreateStagingDirectory(string path)
        {
            fileSystem.Directory.CreateDirectory(path);
            upgrade?.RecordStagingDirectory(path);
        }

        void ParkSavedDirectories()
        {
            upgrade?.RevokeParkedNames(keep, keepSettings ? PlayerSettings : Array.Empty<string>());
            // Even an empty Missing directory identifies this restore on rollback or restart.
            // A player who deleted a whole folder must not get the copy from the ZIP back.
            CreateStagingDirectory(missing);
            foreach (string dir in keep)
            {
                string live = fileSystem.Path.Combine(directory, dir);
                if (!fileSystem.Directory.Exists(live))
                {
                    CreateStagingDirectory(fileSystem.Path.Combine(missing, dir));
                    continue;
                }
                string saved = fileSystem.Path.Combine(temp, dir);
                CreateStagingDirectory(fileSystem.Path.GetDirectoryName(saved)!);
                fileSystem.Directory.Move(live, saved);
                upgrade?.RecordModLocation(dir, saved);
            }
            if (!keepSettings) return;
            foreach (string setting in PlayerSettings)
            {
                string live = fileSystem.Path.Combine(directory, setting);
                if (!fileSystem.File.Exists(live))
                {
                    CreateStagingDirectory(fileSystem.Path.Combine(missing, setting));
                    continue;
                }
                string saved = fileSystem.Path.Combine(temp, setting);
                CreateStagingDirectory(fileSystem.Path.GetDirectoryName(saved)!);
                fileSystem.File.Move(live, saved);
            }
        }

        void RestoreSavedDirectories()
        {
            // Automatic rollback can also see a retry marker. Never recursively
            // remove files that arrived in the staging tree between attempts.
            string retry = fileSystem.Path.Combine(missing, Ksp2Install.KSP2_EXE_NAME);
            if (fileSystem.Path.Exists(retry))
            {
                if (recovery is null || !IsStandaloneRetryMarker(fileSystem, retry))
                    throw UnsafeInterruptedRestore();
                fileSystem.Directory.Delete(retry);
                try
                {
                    fileSystem.Directory.Delete(missing);
                    fileSystem.Directory.Delete(temp);
                }
                catch
                {
                    // A new sibling can prevent either delete. Keep rollback on this same guarded path.
                    CreateStagingDirectory(retry);
                    throw;
                }
                return;
            }
            bool recorded = fileSystem.Directory.Exists(missing);
            // Restore individual settings before consuming the Config marker used for crash recovery.
            foreach (string setting in PlayerSettings)
            {
                string saved = fileSystem.Path.Combine(temp, setting);
                string absent = fileSystem.Path.Combine(missing, setting);
                string live = fileSystem.Path.Combine(directory, setting);
                if (fileSystem.File.Exists(saved))
                {
                    if (!recorded || fileSystem.Directory.Exists(absent)) throw UnsafeInterruptedRestore();
                    fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(live)!);
                    recovery?.ClearRestoreConflict(live);
                    fileSystem.File.Move(saved, live, overwrite: upgrade?.TryConsumeFile(live, out _) == true);
                }
                else if (fileSystem.Directory.Exists(absent))
                {
                    if (fileSystem.Directory.EnumerateFileSystemEntries(absent).Any()) throw UnsafeInterruptedRestore();
                    if (fileSystem.File.Exists(live))
                    {
                        if (recovery != null)
                            recovery.ClearRestoreConflict(live);
                        else
                        {
                            upgrade?.Require(live, directory: false);
                            fileSystem.File.Delete(live);
                        }
                    }
                }
            }
            foreach (string dir in mods.Concat(SavedDirectories))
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
                    if (recovery != null)
                        recovery.ClearRestoreConflict(live);
                    else
                        DeleteRestoreDirectory(fileSystem, live);
                }
                if (parked)
                {
                    fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(live)!);
                    fileSystem.Directory.Move(saved, live);
                    upgrade?.RecordModLocation(dir, live);
                }
            }
            // Files can arrive beside the parked settings during bundle reversion.
            // Preserve unexpected leftovers just like conflicts at the live paths.
            if (recovery != null)
                recovery.ClearRestoreConflict(temp);
            else
                DeleteRestoreDirectory(fileSystem, temp);
        }
    }

    private void ValidateArchiveDestination(string directory, string name)
    {
        // A snapshot must not address the parked settings, even after path normalization.
        string[] parts = name.Split('/', '\\');
        string root = parts[0].TrimEnd(' ', '.');
        if (fileSystem.Path.IsPathRooted(name) || parts.Any(part => part is "." or "..") ||
            (parts.Length > 1 && IsPlayerSetting(fileSystem, directory, root)) ||
            (parts.Length > 2 && IsPlayerSetting(fileSystem, directory, $"{root}/{parts[1]}")) ||
            (fileSystem.Path.DirectorySeparatorChar == '\\' && parts.Any(part => part.EndsWith('.') || part.EndsWith(' '))) ||
            root.Equals(UNINSTALL_TEMP, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The uninstall snapshot contains an ambiguous or reserved path.");

        // An older ZIP may write into a subtree the normal restore walk leaves alone.
        if (!root.Equals("mods", StringComparison.OrdinalIgnoreCase) &&
            !root.Equals(SCRIPTS, StringComparison.OrdinalIgnoreCase) &&
            !root.Equals(BEPINEX, StringComparison.OrdinalIgnoreCase) &&
            !IsWinePrefix(fileSystem, fileSystem.Path.Combine(directory, root), root) &&
            !(parts.Length > 1 && parts[1].Equals("Mods", StringComparison.OrdinalIgnoreCase)) &&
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

    internal static void DeleteRestoreDirectory(IFileSystem fs, string directory, CleanupAudit? audit = null)
    {
        if (LegacyRestoreScope.Current is null)
        {
            fs.Directory.Delete(directory, recursive: true);
            return;
        }

        ClearOutFolder(fs, directory, null, fs.Path.GetFileName(directory), audit: audit);
        fs.Directory.Delete(directory);
    }

    private static bool ClearOutFolder(IFileSystem fs, string dir, IReadOnlyList<string>? ignored, string prefix = "",
        LegacyFileRecovery? recovery = null, CleanupAudit? audit = null)
    {
        if (ignored is not null && IsIgnored(fs, dir, prefix, ignored))
        {
            if (recovery != null && (IsModFolder(fs, dir, prefix.Replace(fs.Path.DirectorySeparatorChar, '/')) ||
                PathComparer(fs, dir).Equals(prefix, fs.Path.Combine("KSP2_x64_Data", "StreamingAssets"))))
                recovery.RetirePatchOutputs(dir, prefix);
            return false;
        }

        var info = fs.DirectoryInfo.New(dir);
        RejectLink(info);
        var upgrade = LegacyRestoreScope.Current;
        if (prefix.Length != 0)
            upgrade?.Require(dir, directory: true);
        bool removeFolder = true;
        foreach (var file in info.GetFiles())
        {
            RejectLink(file);
            if (file.Name == "uninstall.zip" && prefix == "") continue;
            switch (recovery?.HandleFile(file, fs.Path.Combine(prefix, file.Name)))
            {
                case FileAction.Leave:
                    removeFolder = false;
                    continue;
                case FileAction.Preserve:
                    continue;
            }
            // Keep the log write outside the final check of the saved file.
            audit?.Start();
            long? length = upgrade?.Require(file.FullName, directory: false);
            // Windows refuses to delete a read-only file.
            file.IsReadOnly = false;
            file.Delete();
            audit?.Removed(length);
        }

        foreach (var directory in info.GetDirectories())
        {
            string child = fs.Path.Combine(prefix, directory.Name);
            if (ClearOutFolder(fs, directory.FullName, ignored, child, recovery, audit))
            {
                // A file can arrive after GetFiles. Never sweep it up with its parent.
                directory.Delete();
            }
            else
            {
                removeFolder = false;
            }
        }
        return removeFolder;
    }
}
