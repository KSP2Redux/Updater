using System.IO.Abstractions;
using System.IO.Compression;
using System.Security.Cryptography;
using Ksp2Redux.Tools.BundleConversion;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

// The legacy uninstall callback can cross awaits while the coordinator owns rollback.
// Keep its deletion authority with that operation, separate from other installs.
internal sealed class LegacyRestoreScope : IDisposable
{
    private static readonly AsyncLocal<LegacyRestoreScope?> Active = new();
    private readonly LegacyRestoreScope? _previous = Active.Value;
    private readonly IFileSystem _fs;
    private readonly string _root;
    private readonly Dictionary<string, StockBaselineFile> _files;
    private readonly HashSet<string> _directories;
    private readonly Dictionary<string, string> _modLocations;

    internal static LegacyRestoreScope? Current => Active.Value;

    internal LegacyRestoreScope(IFileSystem fs, string root, StockBaselineManifest snapshot, Dictionary<string, string> modLocations)
    {
        _fs = fs;
        _root = root;
        _modLocations = modLocations;
        _files = snapshot.Files.ToDictionary(file => file.Path, modLocations.Comparer);
        if (snapshot.DroppedBootConfig is { } boot)
            _files.Add(boot.Path, boot);
        _directories = snapshot.Directories.ToHashSet(modLocations.Comparer);
        Active.Value = this;
    }

    /// <inheritdoc />
    public void Dispose() => Active.Value = _previous;

    internal bool TryConsumeFile(string path)
    {
        // ZIP validation and extraction can both take minutes. A player may have
        // replaced a file in the meantime, even with one of exactly the same size.
        if (!_files.Remove(Relative(path), out var expected) || !_fs.File.Exists(path))
            return false;
        CacheService.RejectLink(_fs.FileInfo.New(path));
        using var input = _fs.File.OpenRead(path);
        return input.Length == expected.Length && Convert.ToHexString(SHA256.HashData(input)) == expected.Sha256;
    }

    internal void Require(string path, bool directory)
    {
        // Deleting an original does not grant permission to delete its replacement.
        if (directory ? _directories.Contains(Relative(path)) : TryConsumeFile(path))
            return;
        string relative = Relative(path);
        var loc = LocalizationService.Default;
        throw loc.Message("Install.Error.UnownedPaths", loc.Message("Install.Error.UnexpectedInInstall"), _root, $"'{relative}'")
            .ToException(message => new InvalidDataException(message));
    }

    internal void RecordStagingDirectory(string path) => RecordParents(Relative(path));

    // Once parked, the original no longer occupies its live name. Only a successful
    // extraction can give cleanup permission to replace anything at that path again.
    internal void RevokeParkedNames(IEnumerable<string> folders, IEnumerable<string> settings)
    {
        foreach (string setting in settings)
            _files.Remove(setting);
        var comparison = _directories.Comparer == StringComparer.OrdinalIgnoreCase
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string folder in folders)
        {
            string name = folder.Replace(_fs.Path.DirectorySeparatorChar, '/');
            if (!_directories.Remove(name))
                continue;
            string prefix = name + "/";
            _directories.RemoveWhere(path => path.StartsWith(prefix, comparison));
            foreach (string file in _files.Keys.Where(path => path.StartsWith(prefix, comparison)).ToArray())
                _files.Remove(file);
        }
    }

    // A failed extraction can leave the player's mods parked and stale ZIP files at the live path.
    internal void RecordModLocation(string directory, string path)
    {
        string name = directory.Replace(_fs.Path.DirectorySeparatorChar, '/');
        if (_modLocations.ContainsKey(name))
            _modLocations[name] = Relative(path);
    }

    // An older ZIP can put previously deleted settings or legacy artifacts back.
    // Only its entries and their parents may be removed when restoring parked data.
    internal void RecordExtraction(IReadOnlyList<StockBaselineFile> entries)
    {
        // The archive stays in place until extraction and settings restore finish.
        // Other snapshot names can now belong to files that arrived during extraction.
        _files.TryGetValue("uninstall.zip", out var archive);
        _files.Clear();
        if (archive is not null)
            _files.Add(archive.Path, archive);
        foreach (var entry in entries)
        {
            string name = entry.Path;
            if (name.EndsWith('/'))
            {
                RecordParents(name.TrimEnd('/'));
                continue;
            }
            int separator = name.LastIndexOf('/');
            if (_files.TryAdd(name, entry) && separator > 0)
                RecordParents(name[..separator]);
        }
    }

    private string Relative(string path) => _fs.Path.GetRelativePath(_root, path).Replace(_fs.Path.DirectorySeparatorChar, '/');

    private void RecordParents(string path)
    {
        while (_directories.Add(path))
        {
            int separator = path.LastIndexOf('/');
            if (separator < 0)
                break;
            path = path[..separator];
        }
    }
}

public partial class FullSourceInstallationService
{
    // Keep an independent copy until the new transaction has published its ownership.
    private async Task<(string Path, StockBaselineManifest Manifest, Dictionary<string, string> ModLocations, LegacyUpgradeRecord Record)?>
        SaveLegacySnapshotAsync(
        Ksp2InstallEntry entry, Func<long, Task>? preflight, Action<LogMessage> log, CancellationToken ct)
    {
        string root = Root(entry);
        if (!_fs.File.Exists(At(root, "uninstall.zip")))
        {
            if (preflight is not null)
                await preflight(0);
            return null;
        }

        var snapshotId = Guid.NewGuid();
        string snapshot = LegacySnapshotPath(entry, snapshotId);
        _engine.ValidateControlledPath(snapshot);
        if (Exists(snapshot) || _engine.PathsOverlap(root, _configuration.GetLocalStorageDirectory()))
            throw new InvalidDataException("The rollback directory cannot be isolated from launcher data.");
        var directories = new List<string>();
        var files = new Dictionary<string, (long Length, DateTime LastWrite)>(StringComparer.Ordinal);
        var mods = new List<string>();
        long bytes = 0;
        await Task.Run(() =>
        {
            Collect(root, new InstallTransactionEngine.StablePathListings());
            CheckLegacyLoader(root, files.Keys, mods);
        }, ct);
        if (preflight is not null)
            await preflight(bytes);
        DiskSpaceService.Check(_diskSpace, root, bytes, "Install.Disk.Install");
        if (InstallProgressClock.Current is null)
            log(Loc.Message("Install.LegacySnapshot"));
        var manifest = await Task.Run(() =>
        {
            // Reuse parent listings within each pass only. Preflight and copying can change the tree.
            var readings = new InstallTransactionEngine.StablePathListings();
            long fileBytes = files.Values.Sum(file => file.Length);
            using var checking = new FileWorkProgress(
                new InstallProgressMessage("Checking files for rollback", "Install.Progress.CheckingRollbackFiles"), files.Count, fileBytes);
            var observed = files.Keys.Select(path =>
            {
                ct.ThrowIfCancellationRequested();
                using var item = checking.BeginFile();
                var file = ObserveFile(At(root, path), path, ct, listings: readings);
                item.Complete(file.Length);
                return file;
            }).ToArray();
            var contract = new StockBaselineManifest("legacy-rollback", "Local installation before legacy upgrade",
                observed, directories);
            try
            {
                StockArchive.CreateDirectory(_fs, snapshot);
                _log.Info($"Saving a rollback copy of '{root}' in '{snapshot}'.");
                foreach (string directory in contract.Directories)
                {
                    ct.ThrowIfCancellationRequested();
                    string target = At(snapshot, directory);
                    _engine.ValidateControlledPath(target);
                    StockArchive.CreateDirectory(_fs, target);
                }
                var copying = new InstallTransactionEngine.StablePathListings();
                using var saving = new FileWorkProgress(
                    new InstallProgressMessage("Copying files for rollback", "Install.Progress.CopyingRollbackFiles"), observed.Length, fileBytes);
                foreach (var file in observed)
                {
                    ct.ThrowIfCancellationRequested();
                    using var item = saving.BeginFile();
                    string source = At(root, file.Path);
                    string target = At(snapshot, file.Path);
                    _engine.ValidateStableControlledPath(source, copying);
                    _engine.ValidateNewManifestFilePath(target, copying);
                    _fs.File.Copy(source, target, false);
                    item.Complete(file.Length);
                }
                VerifyLegacySnapshot(snapshot, contract, ct);
                if (!StillCoversInstall())
                {
                    var failure = Loc.Message("Install.LegacyCatalogChanged").ToException(text => new InvalidDataException(text));
                    failure.Data[RECOVERY_GUIDANCE] = true;
                    throw failure;
                }
                log(Loc.Message("Install.LegacySnapshotVerified", snapshot));
                return contract;
            }
            catch
            {
                if (_fs.Directory.Exists(snapshot) && !TryRetireLegacyFiles(snapshot, contract))
                    _log.Warn($"Incomplete rollback files retained at {snapshot}.");
                throw;
            }
        }, ct);
        var record = new LegacyUpgradeRecord(entry.Id, root, snapshotId, LegacyFiles(manifest), manifest.Directories.ToArray(),
            mods.ToArray(), entry.LastInstalledVersion, entry.ReleaseChannel);
        string recordPath = LegacyUpgradePath(entry);
        try
        {
            ct.ThrowIfCancellationRequested();
            Write(recordPath, record, "legacy-upgrade");
        }
        catch
        {
            // Publication itself may have succeeded before the error was reported.
            if (!Exists(recordPath) && !TryRetireLegacyFiles(snapshot, manifest))
                _log.Warn($"Unpublished rollback files retained at {snapshot}.");
            throw;
        }
        return (snapshot, manifest, mods.ToDictionary(name => name, CacheService.PathComparer(_fs, root)), record);

        void Collect(string directory, InstallTransactionEngine.StablePathListings listings)
        {
            _engine.ValidateStableControlledPath(directory, listings);
            foreach (var item in _fs.DirectoryInfo.New(directory).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                string path = item.FullName;
                string relative = _fs.Path.GetRelativePath(root, path).Replace(_fs.Path.DirectorySeparatorChar, '/');
                if (item is IFileInfo file)
                {
                    _engine.ValidateStableControlledPath(path, listings);
                    files.Add(relative, (file.Length, file.LastWriteTimeUtc));
                    bytes = checked(bytes + file.Length + 4096);
                    continue;
                }
                // Legacy restore preserves these directories. On Linux both mods and Mods can exist.
                if (CacheService.IsModFolder(_fs, root, relative) || CacheService.IsWinePrefix(_fs, path, relative))
                {
                    mods.Add(relative);
                    continue;
                }
                directories.Add(relative);
                Collect(path, listings);
            }
        }

        // Release checks and the rollback copy can take minutes. A file added meanwhile would
        // be cleared by the old installer without a backup. Compare directory listings before uninstall.
        bool StillCoversInstall()
        {
            var folders = directories.Concat(mods).ToHashSet(StringComparer.Ordinal);
            foreach (string relative in directories.Prepend(""))
            {
                string path = relative.Length == 0 ? root : At(root, relative);
                _engine.ValidateControlledPath(path);
                foreach (var item in _fs.DirectoryInfo.New(path).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    string name = relative.Length == 0 ? item.Name : $"{relative}/{item.Name}";
                    if (item is IDirectoryInfo && folders.Remove(name))
                        continue;
                    if (item is IFileInfo file && files.Remove(name, out var saved) &&
                        saved == (file.Length, file.LastWriteTimeUtc))
                        continue;
                    return false;
                }
            }
            return files.Count == 0 && folders.Count == 0;
        }
    }

    // The legacy prepatch removed the root loader after backing it up. An ordinary uninstall
    // restores it, but a direct upgrade must not activate it or discard a replacement.
    private void CheckLegacyLoader(string root, IEnumerable<string> files, List<string> mods)
    {
        const string loader = "winhttp.dll";
        using var input = _fs.File.OpenRead(At(root, "uninstall.zip"));
        using var archive = _zip.NewArchive(input, ZipArchiveMode.Read, false);
        var entries = archive.Entries;
        string? archived = entries.FirstOrDefault(entry => entry.FullName.Equals(loader, StringComparison.OrdinalIgnoreCase))?.FullName;
        string? live = files.FirstOrDefault(path => path.Equals(loader, StringComparison.OrdinalIgnoreCase));
        if (archived is null && live is null)
            return;
        if (!mods.Contains(CacheService.BEPINEX, StringComparer.OrdinalIgnoreCase) &&
            !entries.Any(entry => entry.FullName.StartsWith(CacheService.BEPINEX + "/", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.StartsWith(CacheService.BEPINEX + "\\", StringComparison.OrdinalIgnoreCase)))
            return;

        LogMessage message = archived is not null
            ? Loc.Message("Install.LegacyArchivedLoader", root, archived)
            : Loc.Message("Install.Error.UnownedPaths", Loc.Message("Install.Error.UnexpectedInInstall"), root, $"'{live}'");
        var failure = message.ToException(text => new InvalidDataException(text));
        failure.Data[RECOVERY_GUIDANCE] = true;
        throw failure;
    }

    private void VerifyLegacySnapshot(string path, StockBaselineManifest manifest, CancellationToken ct)
    {
        VerifyTree(path, manifest, ct, portableSource: true);
        // The managed stock contract deliberately excludes the player's boot settings.
        if (manifest.DroppedBootConfig is { } boot && ObserveFile(At(path, boot.Path), boot.Path, ct) != boot)
            throw new InvalidDataException("The saved boot settings changed during the upgrade.");
    }

    private void RetireLegacySnapshot(string root, string snapshot, StockBaselineManifest manifest,
        StockBaselineManifest stock, StockBaselineManifest target, Action<LogMessage> log)
    {
        // A legacy ZIP describes the original folder, not the files later added by a patch or a player.
        // Keep unknown bytes out of the new game. Prune the verified rollback copy in place.
        var game = stock.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        game.Add("uninstall.zip");
        game.Add(Ksp2Install.PrepatchMarker);
        game.Add("pm_summary.log");
        game.Add($"{BundleConversionLayout.CONVERSION_ROOT}/{BundleConversionLayout.JOURNAL_FILE}");
        foreach (var file in stock.Files)
        {
            const string prefix = BundleConversionLayout.BUNDLE_ROOT + "/";
            if (!file.Path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            string bundle = file.Path[prefix.Length..];
            game.Add(BundleConversionLayout.RelativeOutput(bundle));
            game.Add(BundleConversionLayout.RelativeOverlay(bundle));
        }

        var published = target.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        if (TryRetireLegacyFiles(snapshot, manifest, CanDiscard))
            return;

        string preserved = snapshot;
        try
        {
            string destination = At(_fs.Path.GetDirectoryName(root)!, $"Redux-preserved-{Guid.NewGuid():N}");
            _engine.ValidateControlledPath(snapshot);
            _engine.ValidateControlledPath(destination);
            _fs.Directory.Move(snapshot, destination);
            preserved = destination;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Could not rename the remaining rollback files at {snapshot}: {failure.Message}");
        }
        log(Loc.Message("Install.LegacyFilesPreserved", preserved));

        bool CanDiscard(StockBaselineFile file)
        {
            if (game.Contains(file.Path))
                return true;
            // A new release can claim a name previously used by the player. A name match alone
            // only proves ownership for stock paths and the launcher's own generated files.
            if (published.TryGetValue(file.Path, out var installed))
                return installed.Length == file.Length && installed.Sha256 == file.Sha256;
            string live = At(root, file.Path);
            return _fs.File.Exists(live) && ObserveFile(live, file.Path, CancellationToken.None) == file;
        }
    }

    private void TryRestoreLegacySnapshot(Ksp2InstallEntry entry, string snapshot, StockBaselineManifest manifest,
        IReadOnlyDictionary<string, string> modLocations, LegacyUpgradeRecord record, Action<LogMessage> log)
    {
        try
        {
            if (LegacyUpgradeCommitted(entry))
            {
                if (TryFinishLegacyUpgrade(entry, record, snapshot, log))
                    log(Loc.Message("Install.LegacyRetained", snapshot));
                return;
            }
            RestoreLegacySnapshot(entry, snapshot, manifest, modLocations, record, log, restarting: false);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException or FilesInUseException)
        {
            _log.Error($"Unable to restore the previous installation from {snapshot}.", failure);
            log(Loc.Message("Install.LegacyRetained", snapshot));
        }
    }

    private void RestoreLegacySnapshot(Ksp2InstallEntry entry, string snapshot, StockBaselineManifest manifest,
        IReadOnlyDictionary<string, string> modLocations, LegacyUpgradeRecord record, Action<LogMessage> log, bool restarting,
        bool finishOnly = false)
    {
        string root = Root(entry);
        string failed = snapshot + "-failed";
        string recordPath = LegacyUpgradePath(entry);
        _engine.ValidateControlledPath(recordPath);
        RequirePublishedBytes(recordPath, record);
        if (LegacySnapshotPath(entry, record.SnapshotId) != snapshot)
            throw new InvalidDataException("The recovery copy no longer belongs to this installation.");
        bool parked = record.ParkedMods is not null && _fs.Directory.Exists(failed);
        bool installed = parked && !Exists(snapshot) && _fs.Directory.Exists(root);
        if ((finishOnly && !installed) || (!parked && (Exists(failed) || !_fs.Directory.Exists(root))) ||
            (parked && !installed && Exists(root)))
            throw new InvalidDataException("The game and rollback folders no longer match the saved upgrade.");

        string previous = installed ? root : snapshot;
        VerifyLegacySnapshot(previous, manifest, CancellationToken.None);
        if (!HasExactSourceLayout(_fs, previous, manifest, CancellationToken.None, includeBootConfig: true,
            preservedFolders: parked ? record.ModFolders.ToHashSet(StringComparer.Ordinal) : null))
            throw new InvalidDataException($"Unexpected files were found in the previous installation at '{previous}'.");
        EnsureMutationAllowed(entry, parked && !installed ? failed : null);
        string current = parked ? failed : root;
        if (Exists(At(current, ".redux-transaction.active")))
            throw new IOException("An installation transaction is still active.");
        var catalog = ReadCatalog(entry);
        if (catalog is not null && (parked || catalog.Pending is not null || catalog.Release is not null ||
            catalog.LastResult == InstallTransactionResult.Committed))
            throw new IOException("The installed release changed. The previous installation was retained.");

        if (record.ParkedMods is null)
        {
            var restoring = record with
            {
                ParkedMods = modLocations.Where(pair => pair.Key != pair.Value).Select(pair => pair.Key).ToArray()
            };
            Write(recordPath, restoring, "legacy-restore", record);
            record = restoring;
        }
        else
            RequirePublishedBytes(recordPath, record);
        if (!installed)
            MoveLegacySnapshot(entry, snapshot, failed, parked, catalog, modLocations);

        var configured = _configuration.Config.Ksp2Installs.Single(profile => profile.Id == entry.Id);
        ValidateExpectedRoot(Root(configured), root);
        configured.LastInstalledVersion = record.PreviousVersion;
        configured.ReleaseChannel = record.PreviousChannel;
        if (!_configuration.TrySave())
            throw new IOException("The previous game was restored, but its profile could not be saved.");
        FinishLegacyUpgrade(entry, record);
        log(Loc.Message("Install.LegacyRestored"));
        // After a restart the player may have edited the interrupted game. Leave the entire
        // folder accessible, including any new files that arrived while the launcher was closed.
        if (restarting || !TryRetireLegacyFiles(failed, manifest))
            log(Loc.Message("Install.LegacyRemainder", failed));
    }

    private void MoveLegacySnapshot(Ksp2InstallEntry entry, string snapshot, string failed, bool parked,
        Catalog? catalog, IReadOnlyDictionary<string, string> modLocations)
    {
        string root = Root(entry);
        string head = HeadPath(entry);
        string retired = head + $".rollback-{Guid.NewGuid():N}";
        if (catalog is not null)
        {
            _engine.ValidateControlledPath(retired);
            RequirePublishedBytes(head, catalog);
            _fs.File.Move(head, retired);
        }
        try
        {
            if (!parked)
                Boundary("legacy-restore-park", () => _fs.Directory.Move(root, failed));
            var moved = new Stack<string>();
            try
            {
                foreach ((string relative, string location) in modLocations)
                {
                    string source = At(failed, location);
                    string destination = At(snapshot, relative);
                    _engine.ValidateControlledPath(_fs.Path.GetDirectoryName(source)!);
                    _engine.ValidateControlledPath(_fs.Path.GetDirectoryName(destination)!);
                    if (parked && _fs.Directory.Exists(destination) && !Exists(source))
                        continue;
                    _fs.Directory.Move(source, destination);
                    moved.Push(relative);
                }
                _fs.Directory.Move(snapshot, root);
            }
            catch
            {
                while (moved.TryPop(out string? relative))
                    _fs.Directory.Move(At(snapshot, relative), At(failed, modLocations[relative]));
                if (!parked)
                    _fs.Directory.Move(failed, root);
                throw;
            }
        }
        catch
        {
            if (catalog is not null && _fs.Directory.Exists(root))
                _fs.File.Move(retired, head);
            throw;
        }
        StockArchive.FlushLinuxDirectory(_fs, _fs.Path.GetDirectoryName(root)!);
    }

    // Before uninstall and after rollback the original is live. After commit only known game files
    // and identical live copies are disposable. Never delete a new or changed snapshot entry.
    private bool TryRetireLegacyFiles(string directory, StockBaselineManifest manifest,
        Func<StockBaselineFile, bool>? canDiscard = null)
    {
        var listings = new InstallTransactionEngine.StablePathListings();
        try
        {
            _engine.ValidateControlledPath(directory);
            using var progress = new FileWorkProgress(InstallProgressMessages.VerifyingTemporaryFilesForCleanup,
                manifest.Files.Count, manifest.TotalBytes);
            foreach (var file in manifest.Files)
            {
                using var item = progress.BeginFile();
                RemoveIfUnchanged(file);
                item.Complete(file.Length);
            }
            if (manifest.DroppedBootConfig is { } boot)
                RemoveIfUnchanged(boot);
            foreach (string relative in manifest.Directories.Reverse())
            {
                string path = At(directory, relative);
                _engine.ValidateControlledPath(path);
                if (_fs.Directory.Exists(path) && !_fs.Directory.EnumerateFileSystemEntries(path).Any())
                    _fs.Directory.Delete(path);
            }
            if (_fs.Directory.EnumerateFileSystemEntries(directory).Any())
                return false;
            _fs.Directory.Delete(directory);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Rollback cleanup stopped at {directory}: {failure.Message}");
            return false;
        }

        void RemoveIfUnchanged(StockBaselineFile file)
        {
            string path = At(directory, file.Path);
            try
            {
                var info = _fs.FileInfo.New(path);
                if (!info.Exists || canDiscard?.Invoke(file) == false ||
                    ObserveFile(path, file.Path, CancellationToken.None, listings: listings) != file)
                    return;
                if (_os.IsWindows() && info.IsReadOnly)
                    info.IsReadOnly = false;
                _fs.File.Delete(path);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A locked file need not strand the rest of the game or the old ZIP.
                _log.Warn($"Rollback file retained at {path}: {failure.Message}");
            }
        }
    }
}
