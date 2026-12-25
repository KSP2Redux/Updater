using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourceInstallationService
{
    // Keep an independent copy until the new transaction has published its ownership.
    private async Task<(string Path, StockBaselineManifest Manifest, List<string> Mods)?> SaveLegacySnapshotAsync(
        Ksp2InstallEntry entry, Func<long, Task>? preflight, Action<LogMessage> log, CancellationToken ct)
    {
        string root = Root(entry);
        if (!_fs.File.Exists(At(root, "uninstall.zip")))
        {
            if (preflight is not null)
                await preflight(0);
            return null;
        }

        string snapshot = At(_fs.Path.GetDirectoryName(root)!, $".redux-rollback-{Guid.NewGuid():N}");
        _engine.ValidateControlledPath(snapshot);
        if (Exists(snapshot) || _engine.PathsOverlap(root, _configuration.GetLocalStorageDirectory()))
            throw new InvalidDataException("The rollback directory cannot be isolated from launcher data.");
        var directories = new List<string>();
        var files = new List<string>();
        var mods = new List<string>();
        long bytes = 0;
        await Task.Run(() => Collect(root), ct);
        if (preflight is not null)
            await preflight(bytes);
        DiskSpaceService.Check(_diskSpace, root, bytes, "Install.Disk.Install");
        log(Loc.Message("Install.LegacySnapshot"));
        var manifest = await Task.Run(() =>
        {
            var observed = files.Select(path => ObserveFile(At(root, path), path, ct)).ToArray();
            var contract = new StockBaselineManifest("legacy-rollback", "Local installation before legacy upgrade",
                observed, directories);
            try
            {
                StockArchive.CreateDirectory(_fs, snapshot);
                foreach (string directory in contract.Directories)
                {
                    ct.ThrowIfCancellationRequested();
                    string target = At(snapshot, directory);
                    _engine.ValidateControlledPath(target);
                    StockArchive.CreateDirectory(_fs, target);
                }
                foreach (var file in observed)
                {
                    ct.ThrowIfCancellationRequested();
                    string source = At(root, file.Path);
                    string target = At(snapshot, file.Path);
                    _engine.ValidateControlledPath(source);
                    _engine.ValidateControlledPath(target);
                    _fs.File.Copy(source, target, false);
                }
                VerifyLegacySnapshot(snapshot, contract, ct);
                return contract;
            }
            catch
            {
                DiscardLegacySnapshot(snapshot, contract);
                throw;
            }
        }, ct);
        return (snapshot, manifest, mods);

        void Collect(string directory)
        {
            _engine.ValidateControlledPath(directory);
            foreach (string path in _fs.Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                string relative = _fs.Path.GetRelativePath(root, path).Replace(_fs.Path.DirectorySeparatorChar, '/');
                // Legacy restore preserves these directories. On Linux both mods and Mods can exist.
                if (CacheService.IsModFolder(_fs, root, relative) && _fs.Directory.Exists(path))
                {
                    mods.Add(relative);
                    continue;
                }
                _engine.ValidateControlledPath(path);
                if (_fs.Directory.Exists(path))
                {
                    directories.Add(relative);
                    Collect(path);
                }
                else
                {
                    files.Add(relative);
                    bytes = checked(bytes + _fs.FileInfo.New(path).Length + 4096);
                }
            }
        }
    }

    private void VerifyLegacySnapshot(string path, StockBaselineManifest manifest, CancellationToken ct)
    {
        VerifyTree(path, manifest, ct, portableSource: true);
        // The managed stock contract deliberately excludes the player's boot settings.
        if (manifest.DroppedBootConfig is { } boot && ObserveFile(At(path, boot.Path), boot.Path, ct) != boot)
            throw new InvalidDataException("The saved boot settings changed during the upgrade.");
    }

    private void DiscardLegacySnapshot(string path, StockBaselineManifest manifest)
    {
        try
        {
            if (manifest.DroppedBootConfig is { } boot && _fs.File.Exists(At(path, boot.Path)) &&
                ObserveFile(At(path, boot.Path), boot.Path, CancellationToken.None) == boot)
                _fs.File.Delete(At(path, boot.Path));
            _engine.DiscardVerifiedSourceTree(path, manifest, CancellationToken.None);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Rollback files retained at {path}: {failure.Message}");
        }
    }

    private bool RestoreLegacySnapshot(Ksp2InstallEntry entry, string snapshot, StockBaselineManifest manifest,
        IReadOnlyList<string> mods, Action<LogMessage> log)
    {
        try
        {
            // Let the transaction engine resolve any pending writes before considering a rollback.
            if (ReadCatalog(entry)?.Pending is not null)
                ReconcileLocked(entry);
            var catalog = ReadCatalog(entry);
            if (catalog is not null && (catalog.Pending is not null || catalog.Release is not null ||
                catalog.LastResult == InstallTransactionResult.Committed))
            {
                log(Loc.Message("Install.LegacyRetained", snapshot));
                return false;
            }
            string root = Root(entry);
            string failed = snapshot + "-failed";
            _engine.ValidateControlledPath(failed);
            VerifyLegacySnapshot(snapshot, manifest, CancellationToken.None);
            EnsureMutationAllowed(entry);
            if (Exists(At(root, ".redux-transaction.active")))
                throw new IOException("An installation transaction is still active.");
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
                var moved = new Stack<string>();
                _fs.Directory.Move(root, failed);
                try
                {
                    foreach (string relative in mods)
                    {
                        string source = At(failed, relative);
                        string destination = At(snapshot, relative);
                        _engine.ValidateControlledPath(_fs.Path.GetDirectoryName(source)!);
                        _engine.ValidateControlledPath(_fs.Path.GetDirectoryName(destination)!);
                        _fs.Directory.Move(source, destination);
                        moved.Push(relative);
                    }
                    _fs.Directory.Move(snapshot, root);
                }
                catch
                {
                    while (moved.TryPop(out string? relative))
                        _fs.Directory.Move(At(snapshot, relative), At(failed, relative));
                    _fs.Directory.Move(failed, root);
                    throw;
                }
            }
            catch
            {
                if (catalog is not null)
                    _fs.File.Move(retired, head);
                throw;
            }
            log(Loc.Message("Install.LegacyRestored"));
            RetireRollbackDuplicates(failed, manifest, log);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Error($"Unable to restore the previous installation from {snapshot}.", failure);
            log(Loc.Message("Install.LegacyRetained", snapshot));
            return false;
        }
    }

    // Keep new and changed files. Only reclaim bytes that were just restored at the live path.
    private void RetireRollbackDuplicates(string failed, StockBaselineManifest manifest, Action<LogMessage> log)
    {
        try
        {
            foreach (var file in manifest.Files)
            {
                string path = At(failed, file.Path);
                if (_fs.File.Exists(path) && ObserveFile(path, file.Path, CancellationToken.None) == file)
                    _fs.File.Delete(path);
            }
            foreach (string relative in manifest.Directories.Reverse())
            {
                string path = At(failed, relative);
                _engine.ValidateControlledPath(path);
                if (_fs.Directory.Exists(path) && !_fs.Directory.EnumerateFileSystemEntries(path).Any())
                    _fs.Directory.Delete(path);
            }
            if (!_fs.Directory.EnumerateFileSystemEntries(failed).Any())
            {
                _fs.Directory.Delete(failed);
                return;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"Rollback cleanup stopped at {failed}: {failure.Message}");
        }
        log(Loc.Message("Install.LegacyRemainder", failed));
    }
}
