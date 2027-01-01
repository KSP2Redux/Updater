using System.IO.Abstractions;
using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourceInstallationService
{
    private const string RELEASED_STOCK_HEAD_SUFFIX = "-released-stock.json";
    private const string REINSTALLED_HEAD_SUFFIX = "-reinstalled.json";

    /// <inheritdoc />
    public (long SnapshotDelta, long InstallGrowth) EstimateStockHandoff(Guid installationId, string root,
        IReadOnlyList<string> ignoredDirectories)
    {
        var entry = Entry(installationId, root);
        using var lease = Lock(entry);
        Catalog catalog = ReadPublished(entry);
        var stock = Manifest(catalog.Stock);
        var current = Manifest(catalog.Ownership);
        var excluded = ignoredDirectories.Select(path => path.Replace('\\', '/') + "/").ToArray();
        var retained = catalog.RetainedFiles.ToHashSet(StringComparer.Ordinal);
        long IncludedBytes(IEnumerable<StockBaselineFile> files) =>
            files.Where(file => !excluded.Any(prefix => file.Path.StartsWith(prefix, StringComparison.Ordinal)))
                .Sum(file => file.Length);
        var stockOwned = stock.Files.Where(file => !retained.Contains(file.Path)).ToArray();
        return (IncludedBytes(stockOwned) - IncludedBytes(current.Files),
            Math.Max(0, stockOwned.Sum(file => file.Length) - current.TotalBytes));
    }

    /// <inheritdoc />
    public Task<FullSourceInstallationStatus> UninstallToStockAsync(Guid installationId, Action<string> log,
        CancellationToken ct, string expectedInstallRoot) =>
        UninstallToStockWithMessagesAsync(installationId, message => log(message.English), ct, expectedInstallRoot);

    internal async Task<FullSourceInstallationStatus> UninstallToStockWithMessagesAsync(Guid installationId, Action<LogMessage> log,
        CancellationToken ct, string expectedInstallRoot, Func<StockBaselineManifest, Task>? installLegacy = null,
        Func<Task>? beforeRestore = null)
    {
        EnsureSupported();
        using var qos = InstallQualityOfService.Acquire(_log);
        if (_cleanup is not null)
            await _cleanup.ForInstallation(installationId).WaitAsync(ct).ConfigureAwait(false);
        Ksp2InstallEntry entry = Entry(installationId, expectedInstallRoot);
        using FileSystemStream lease = Lock(entry);
        EnsureMutationAllowed(entry);
        // A retried external restore can supply the original game even when the pinned ZIP is missing.
        Catalog catalog = EnsureReadyLocked(entry, allowMissingBackup: true)
            ?? throw new InvalidDataException("The installation has no full-source catalog.");
        if (catalog.Release is not null || catalog.LastResult != InstallTransactionResult.Committed)
        {
            await UninstallLockedAsync(entry, log, ct, beforeRestore);
            catalog = ReadPublished(entry);
        }
        else if (beforeRestore is not null)
        {
            // Only an interrupted handoff skips UninstallLockedAsync. The restored files or the
            // recovery ZIP can have changed since the interruption, or again during the download.
            if (installLegacy is not null)
            {
                var (archive, retainedArchive, archiveInGame) = VerifyStockHandoffInputs(entry, catalog, ct);
                if (archive is not null)
                    VerifyHandoffBackup(archiveInGame ? archive : archive with { Path = retainedArchive }, ct);
            }
            await beforeRestore();
        }

        var status = FinishStockHandoffLocked(entry, catalog, log, ct);
        // Retiring the catalog enables legacy writes. Keep the launch reservation through patching
        // and any rollback so a second launcher never sees an intermediate game.
        if (installLegacy is not null)
            await RunLegacyUnderLeaseAsync(expectedInstallRoot, lease, () => installLegacy(Manifest(catalog.Stock)));
        return status;
    }

    private StockBaselineManifest? TryVerifyRestoredStock(Catalog catalog, StockBaselineManifest owned,
        StockBaselineManifest stock, CancellationToken ct)
    {
        string root = catalog.InstallRoot;
        // Rule out an ordinary Redux install cheaply before prompting for a missing stock source.
        // A matching file only warrants a full check. It cannot prove the game is stock.
        var originals = stock.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var probe = owned.Files.Where(file => originals.TryGetValue(file.Path, out var original) && file != original)
            .MinBy(file => file.Length);
        if (probe is not null)
        {
            string path = At(root, probe.Path);
            var original = originals[probe.Path];
            if (!Exists(path) || ObserveFile(path, probe.Path, ct, original.UnixMode) != original)
                return null;
        }
        try
        {
            VerifyTree(root, stock, ct, managedInstall: true);
        }
        catch (Exception failure) when (IsManagedFileMismatch(failure))
        {
            return null;
        }

        // Keep the repair observation within the previous ownership boundary. Shared files are now
        // stock. Only unchanged Redux additions can enter the transaction for removal.
        var files = new List<StockBaselineFile>();
        foreach (StockBaselineFile file in owned.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (originals.TryGetValue(file.Path, out var original))
            {
                files.Add(original);
                continue;
            }
            string path = At(root, file.Path);
            _engine.ValidateControlledPath(path);
            if (!Exists(path))
                continue;
            if (ObserveFile(path, file.Path, ct, file.UnixMode) != file)
                throw ModifiedReduxFile(path);
            files.Add(file);
        }

        string[] directories = owned.Directories.Where(path => _fs.Directory.Exists(At(root, path))).ToArray();
        return new StockBaselineManifest(stock.BaselineIdentity, stock.Provenance, files, directories,
            stock.HasUnixMetadata ? directories.ToDictionary(path => path, path =>
                stock.UnixDirectoryModes.GetValueOrDefault(path, owned.UnixDirectoryModes[path]), StringComparer.Ordinal) : null);
    }

    // Repair can restore the managed Redux files while leaving original game files alongside them.
    // Keep those files in place only when they match the original manifest.
    private string[] VerifyExistingStockPaths(string root, StockBaselineManifest stock, List<string> conflicts, CancellationToken ct)
    {
        var files = stock.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var listings = _fs is RealFileSystem ? new InstallTransactionEngine.StablePathListings() : null;
        var verified = new HashSet<string>(StringComparer.Ordinal);
        using var progress = new FileWorkProgress(new InstallProgressMessage("Verifying files on disk", "Install.Progress.VerifyDiskFiles"),
            conflicts.Count, conflicts.Sum(path => files.GetValueOrDefault(path)?.Length ?? 0));
        foreach (string relative in conflicts)
        {
            ct.ThrowIfCancellationRequested();
            using var item = progress.BeginFile();
            string path = At(root, relative);
            if (files.TryGetValue(relative, out var file))
            {
                if (_fs.File.Exists(path) && ObserveFile(path, relative, ct, file.UnixMode, listings) == file)
                    verified.Add(relative);
            }
            else if (_fs.Directory.Exists(path) && (!stock.HasUnixMetadata ||
                StockArchive.UnixPermissionsMatch(_fs, path, stock.UnixDirectoryModes[relative])))
            {
                verified.Add(relative);
            }
            item.Complete(file?.Length ?? 0);
        }
        conflicts.RemoveAll(verified.Contains);
        return verified.ToArray();
    }

    private static InvalidDataException ModifiedReduxFile(string path) =>
        Loc.Message("Install.Restore.ModifiedFile", path).ToException(message => new InvalidDataException(message));

    private FullSourceInstallationStatus? ResumeStockHandoffLocked(Ksp2InstallEntry entry)
    {
        Catalog? catalog = ReadCatalog(entry);
        if (catalog is not null && TryReleaseReinstalledStockLocked(entry, catalog, CancellationToken.None))
            return null;
        if (catalog is not { Pending: null, Release: null, LastResult: InstallTransactionResult.Committed, Archive: { } archive } ||
            Exists(archive.Path) || !Exists(ReleasedStockArchivePath(entry, catalog.Stock)))
            return null;
        if (Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")))
            throw new IOException("An active transaction prevents stock handoff recovery. Evidence retained.");

        EnsureMutationAllowed(entry);
        return FinishStockHandoffLocked(entry, catalog, message => _log.Info(message.English), CancellationToken.None);
    }

    // Steam can refill an empty game folder without granting legacy patch or restore access.
    // Keep the old head until the downloaded files satisfy the entire original contract.
    internal async Task<bool> TryRedownloadClearedGameAsync(string root, Func<StockBaselineManifest?, Task> download, CancellationToken ct)
    {
        if (EntryAt(root) is not { } entry)
            return false;
        RequireNoLegacyRecovery(entry.Id);
        if (!HasCatalog(root))
        {
            // A profile can point to a new location after stock handoff. Only the
            // original folder needs protection from an ordinary Steam resume.
            if (Occupied())
            {
                string directory = CatalogRoot(entry);
                if (!_fs.Directory.Exists(directory) ||
                    !_fs.Directory.EnumerateFileSystemEntries(directory, "*" + REINSTALLED_HEAD_SUFFIX)
                        .Concat(_fs.Directory.EnumerateFileSystemEntries(directory, "*" + RELEASED_STOCK_HEAD_SUFFIX))
                        .Any(path => string.Equals(Read<Catalog>(path).InstallRoot, root, RootComparison)))
                    return false;
                throw Loc.Message("Install.StockSource.Empty").ToException(message => new IOException(message));
            }
            // Carry the empty-folder requirement through the network lookup. There is
            // no active stock contract, so the downloader also keeps its legacy checks.
            ct.ThrowIfCancellationRequested();
            await download(null).ConfigureAwait(false);
            return true;
        }
        if (_cleanup is not null)
            await _cleanup.ForInstallation(entry.Id).WaitAsync(ct).ConfigureAwait(false);
        using var lease = Lock(entry);
        if (Occupied())
            throw Loc.Message("Install.StockSource.Empty").ToException(message => new IOException(message));
        if (!_os.IsWindows() || ReadCatalog(entry) is not { } catalog || !_fs.Directory.Exists(catalog.StorageRoot) ||
            !CanReleaseReinstalledStock(entry, catalog, out _, clearedBySteam: true))
            throw Loc.Message("Install.Profile.RestoreStockFirst").ToException(message => new IOException(message));
        if (_gameProcesses.IsRunning(root))
            throw Loc.Message("Install.Error.GameRunningOrUnknown").ToException(message => new IOException(message));

        ct.ThrowIfCancellationRequested();
        await download(Manifest(catalog.Stock)).ConfigureAwait(false);
        if (!TryReleaseReinstalledStockLocked(entry, catalog, ct, clearedBySteam: true))
            throw FullSourcePreparationService.StockRecoveryMessage(root, null)
                .ToException(message => new IOException(message) { Data = { [RECOVERY_GUIDANCE] = true } });
        return true;

        bool Occupied() => Exists(root) && (!_fs.Directory.Exists(root) || _fs.Directory.EnumerateFileSystemEntries(root).Any());
    }

    private bool HasInstallationEvidence(string root) =>
        Exists(At(root, ".redux-transaction.lock")) || Exists(At(root, ".redux-transaction.active")) ||
        Exists(At(root, "uninstall.zip")) || Exists(At(root, StockBaselineManifest.MANIFEST_PATH));

    private bool HasMissingRetainedPaths(InstallTransactionPlan plan) =>
        HasMissingRetainedPaths(plan.InstallRoot, plan.ExistingUnownedDirectories, plan.RetainedUnownedFiles);

    private bool HasMissingRetainedPaths(string root, IEnumerable<string> directories, IEnumerable<string> files) =>
        directories.Any(path => !_fs.Directory.Exists(At(root, path))) ||
        files.Any(path => !_fs.File.Exists(At(root, path)));

    // Stock repair only observes the Redux additions still on disk. A missing
    // file can return later without appearing in either transaction manifest.
    private void RequireNoReappearedAdditions(Catalog catalog, StockBaselineManifest stock, InstallTransactionPlan? plan = null)
    {
        var stockPaths = stock.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        foreach (StockBaselineFile file in Manifest(catalog.Ownership).Files)
        {
            if (!stockPaths.Contains(file.Path) && plan?.CurrentFile(file.Path) is null && Exists(At(catalog.InstallRoot, file.Path)))
                throw ModifiedReduxFile(At(catalog.InstallRoot, file.Path));
        }
    }

    private bool RequiresUnmarkedRecoveryCheck(InstallTransactionPlan plan, Catalog catalog, Operation operation)
    {
        string root = plan.InstallRoot;
        if (HasInstallationEvidence(root))
            return false;

        // Recovery creates a persistent lock before it checks the files. A partial download
        // must stay unmarked so the next startup can recognize the completed stock tree.
        if (HasMissingRetainedPaths(plan))
            throw new IOException("The installation is incomplete. Recovery evidence was preserved.");
        if (operation.IsStockRepair)
            RequireNoReappearedAdditions(catalog, plan.Target, plan);
        return true;
    }

    private static bool IsCommittedStockHandoff(Catalog catalog) =>
        catalog is { Pending: null, Release: null, LastResult: InstallTransactionResult.Committed } &&
        (catalog.Archive is not null || catalog.BackupOmitted);

    // A released ZIP can belong to an earlier generation that used the same stock contract.
    private bool HasReinstallBlocker(Ksp2InstallEntry entry, Catalog catalog) =>
        HasInstallationEvidence(catalog.InstallRoot) ||
        (IsCommittedStockHandoff(catalog) && catalog.Archive is not null && Exists(ReleasedStockArchivePath(entry, catalog.Stock)));

    private bool CanReleaseReinstalledStock(Ksp2InstallEntry entry, Catalog catalog, out Operation? pending, bool clearedBySteam)
    {
        pending = null;
        if (HasReinstallBlocker(entry, catalog) || catalog.LegacyStored is not null)
            return false;
        // Waiting here could deadlock the queue on our coordinator lease. Falling through
        // to rollback could mark a clean replacement before the old job finishes.
        if (_cleanup?.ForInstallation(entry.Id).IsCompleted == false)
            throw Loc.Message("Install.Cleanup.RecoveryBusy")
                .ToException(message => new IOException(message) { Data = { [RECOVERY_GUIDANCE] = true } });

        // A cleared folder may have lost its ZIP before handoff or never had one.
        // A moved ZIP still belongs to normal handoff recovery, including its pin check.
        if (IsCommittedStockHandoff(catalog))
        {
            RequireCompletedStockRestoration(entry, catalog);
            return true;
        }

        pending = catalog.Pending is null ? null : ReadOperationContracts(entry, catalog);
        if (catalog.Release is not null || (catalog.LastResult == InstallTransactionResult.RolledBack && catalog.Archive is not null))
            return true;
        // A previous first-install rollback may still remember the player's shared directories.
        // Keep an ordinary retry on its original catalog while those paths are present.
        bool missingAfterRollback = catalog is { Pending: null, LastResult: InstallTransactionResult.RolledBack, BackupOmitted: true } &&
            HasMissingRetainedPaths(catalog.InstallRoot, catalog.UnownedDirectories, catalog.RetainedFiles);
        if ((clearedBySteam || missingAfterRollback) && catalog is { ExistingBackup: null, BackupToRemove: null } &&
            catalog.Ownership.AsSpan().SequenceEqual(OwnedManifest(Manifest(catalog.Stock), catalog.RetainedFiles.ToHashSet(StringComparer.Ordinal))))
            return true;
        // Before the engine starts, an archive-free install still looks like stock. Prefer
        // ordinary rollback unless the old plan requires shared paths that disappeared.
        return pending is not null && (pending.Archive is not null || Exists(pending.WorkRoot) ||
            !ProtectedRootsStillConfigured(entry, pending) ||
            (pending is { Phase: "ready", BackupOmitted: true, Release: not null } &&
             HasMissingRetainedPaths(BuildPlan(entry, catalog, pending))));
    }

    private static byte[] OwnedManifest(StockBaselineManifest target, HashSet<string> retained) =>
        new StockBaselineManifest(target.BaselineIdentity, target.Provenance,
            target.Files.Where(file => !retained.Contains(file.Path)), target.Directories,
            target.HasUnixMetadata ? target.UnixDirectoryModes : null).ToJson();

    private bool TryReleaseReinstalledStockLocked(Ksp2InstallEntry entry, Catalog catalog, CancellationToken ct, bool clearedBySteam = false)
    {
        // A missing lock is only a reason to look for a fresh game. Verify it before detaching.
        if (!_fs.File.Exists(entry.ExePath) || !CanReleaseReinstalledStock(entry, catalog, out var pending, clearedBySteam))
            return false;

        string root = catalog.InstallRoot;
        var stock = Manifest(catalog.Stock);
        var originals = stock.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        // A pending target includes the player's retained files. They were never Redux additions.
        originals.UnionWith(catalog.RetainedFiles);
        var additions = Manifest(catalog.Ownership).Files.Concat(pending is null ? [] : Manifest(pending.Target).Files)
            .Select(file => file.Path).Where(path => !originals.Contains(path)).Distinct(StringComparer.Ordinal).ToArray();
        bool HasAdditions() => additions.Any(path => Exists(At(root, path)));
        if (HasAdditions())
            return false;
        try
        {
            VerifyTree(root, stock, ct, managedInstall: true);
        }
        catch (Exception failure) when (IsManagedFileMismatch(failure))
        {
            // No Redux additions remain. If neither side of the pending transaction can
            // match, preserve the original stock error instead of probing both trees again.
            bool CannotMatch(byte[] contract) => contract.AsSpan().SequenceEqual(catalog.Stock) ||
                Manifest(contract).Files.Any(file => !originals.Contains(file.Path));
            if (pending is not null && CannotMatch(pending.Current) && CannotMatch(pending.Target))
                throw FullSourcePreparationService.StockRecoveryMessage(root, failure.Data[MISMATCH_PATH] as string)
                    .ToException(message => new IOException(message, failure) { Data = { [RECOVERY_GUIDANCE] = true } });
            return false;
        }

        // The old journal cannot restore files into a new storefront installation.
        EnsureMutationAllowed(entry);
        string head = HeadPath(entry);
        string retired = At(CatalogRoot(entry), $"{Guid.NewGuid():N}{REINSTALLED_HEAD_SUFFIX}");
        _engine.ValidateControlledPath(retired);
        RequirePublishedBytes(head, catalog);
        ct.ThrowIfCancellationRequested();
        if (HasReinstallBlocker(entry, catalog) || HasAdditions())
            return false;
        // Save first. A failed save must leave the old head available for another attempt
        // instead of applying stale boot settings to a newly downloaded game on restart.
        var profile = _configuration.Config.Ksp2Installs.Single(candidate => candidate.Id == entry.Id);
        var previous = (profile.LastInstalledVersion, profile.BootConfigOriginals, profile.BootConfigReleaseSettings);
        profile.LastInstalledVersion = null;
        profile.BootConfigOriginals = [];
        profile.BootConfigReleaseSettings = null;
        bool saved = false;
        try
        {
            saved = _configuration.TrySave();
            if (!saved)
                throw Loc.Message("Install.Restore.SaveStockSettingsFailed").ToException(message => new IOException(message));
            // Saving can invoke callbacks. Check the live catalog and folder one last time.
            RequirePublishedBytes(head, catalog);
            if (HasReinstallBlocker(entry, catalog) || HasAdditions())
                throw Loc.Message("Install.Update.GenerationChanged").ToException(message => new IOException(message));
            ct.ThrowIfCancellationRequested();
            StockArchive.PublishFile(_fs, head, retired, overwrite: false);
        }
        catch
        {
            if (Exists(head))
            {
                (profile.LastInstalledVersion, profile.BootConfigOriginals, profile.BootConfigReleaseSettings) = previous;
                if (saved && !_configuration.TrySave())
                    _log.Warn(Loc.Message("Install.Restore.SaveStockSettingsFailed").English);
            }
            throw;
        }
        _log.Info($"Verified a clean reinstall of the original game at '{root}'. The previous install record is at '{retired}'.");
        // Only the caller that detached this head can reclaim its abandoned first install.
        // An archived head must never authorize deletion of files recreated later.
        if (catalog is { Release: null, LastTransaction: null, Archive: null } &&
            pending is { Phase: "ready", DirectPublication: true, BackupOmitted: true, Release: not null, IsRepair: false } &&
            pending.Current.AsSpan().SequenceEqual(catalog.Stock))
        {
            try
            {
                // The head is already archived. Cancellation can only stop cleanup now.
                ct.ThrowIfCancellationRequested();
                if (!ProtectedRootsStillConfigured(entry, pending))
                {
                    _log.Warn($"Retained files for interrupted install {pending.TransactionId:N} because another installation changed.");
                    return true;
                }
                _engine.DiscardInterruptedInstallPayloads(BuildPlan(entry, catalog, pending), SourceContract(catalog, pending), ct);
                _log.Info($"Removed temporary files from interrupted first install {pending.TransactionId:N}.");
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException ||
                (failure is OperationCanceledException && ct.IsCancellationRequested))
            {
                _log.Warn($"Could not finish cleanup of '{pending.SourceRoot}' and '{pending.WorkRoot}'. {failure.Message}");
            }
        }
        return true;
    }

    private (StockBaselineFile? Archive, string RetainedArchive, bool ArchiveInGame) VerifyStockHandoffInputs(
        Ksp2InstallEntry entry, Catalog catalog, CancellationToken ct)
    {
        StockBaselineFile? archive = RequireCompletedStockRestoration(entry, catalog);
        string root = Root(entry);
        if (Exists(At(root, StockBaselineManifest.MANIFEST_PATH)))
            throw new InvalidDataException("The game folder contains unexpected full-source backup metadata. All files were preserved.");
        try
        {
            VerifyTree(root, Manifest(catalog.Stock), ct);
        }
        catch (Exception failure) when (failure is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw FullSourcePreparationService.StockMismatch(root, failure.Data[MISMATCH_PATH] as string);
        }

        string retainedArchive = ReleasedStockArchivePath(entry, catalog.Stock);
        _engine.ValidateControlledPath(retainedArchive);
        bool archiveInGame = archive is not null && Exists(archive.Path);
        if (archive is not null && archiveInGame == Exists(retainedArchive))
            throw Loc.Message("Install.Restore.HandoffBackup").ToException(message =>
                new IOException(message) { Data = { [RECOVERY_GUIDANCE] = true } });
        return (archive, retainedArchive, archiveInGame);
    }

    private void VerifyHandoffBackup(StockBaselineFile archive, CancellationToken ct)
    {
        try
        {
            RequireBackupPin(archive, ct);
        }
        catch (InvalidDataException failure)
        {
            throw Loc.Message("Install.Restore.HandoffBackup").ToException(message =>
                new InvalidDataException(message, failure) { Data = { [RECOVERY_GUIDANCE] = true } });
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw Loc.Message("Install.Restore.HandoffBackup").ToException(message =>
                new IOException(message, failure) { Data = { [RECOVERY_GUIDANCE] = true } });
        }
    }

    private FullSourceInstallationStatus FinishStockHandoffLocked(Ksp2InstallEntry entry, Catalog catalog,
        Action<LogMessage> log, CancellationToken ct)
    {
        var (archive, retainedArchive, archiveInGame) = VerifyStockHandoffInputs(entry, catalog, ct);
        string root = Root(entry);
        string retiredHead = ReleasedStockHeadPath(entry, catalog.Stock, catalog.BackupOmitted);
        _engine.ValidateControlledPath(retiredHead);
        Catalog? previousRelease = ReadReleasedStockHead(entry, catalog.Stock, catalog.BackupOmitted);

        var configured = _configuration.Config.Ksp2Installs.Single(candidate => candidate.Id == entry.Id);
        var settings = catalog.StockBootConfigRestore;
        if (settings is { Count: > 0 } || (_bootConfig is not null && settings is not null) ||
            configured.BootConfigOriginals.Count != 0 || configured.BootConfigReleaseSettings is not null)
        {
            if (!TryRestoreStockBootConfigLocked(entry, catalog, settings ?? new Dictionary<string, string>()))
                throw Loc.Message("Install.Restore.BootSettingsFailed").ToException(message => new IOException(message));
            catalog = catalog with { StockBootConfigRestore = null };
        }
        if (!_configuration.TrySave())
            throw Loc.Message("Install.Restore.SaveStockSettingsFailed").ToException(message => new IOException(message));

        if ((archive is null || archiveInGame) && CanRetirePayloads && RetireCompletedPayloadsLocked(entry, ct))
            catalog = catalog with { RetentionPolicy = RETENTION };

        EnsureMutationAllowed(entry);
        ct.ThrowIfCancellationRequested();
        string head = HeadPath(entry);
        if (archive is not null && archiveInGame)
        {
            StockArchive.CreateDirectory(_fs, StorageRoot(entry));
            Boundary("release-stock-backup", () =>
            {
                RequirePublishedBytes(head, catalog);
                VerifyHandoffBackup(archive, ct);
                StockArchive.PublishFile(_fs, archive.Path, retainedArchive, overwrite: false);
            });
        }

        // The published head keeps legacy writes blocked until the verified archive is out of the game folder.
        // A retry finds the moved archive at the path for this exact stock contract.
        Boundary("release-stock-catalog", () =>
        {
            if (archive is not null)
                VerifyHandoffBackup(archive with { Path = retainedArchive }, ct);
            _engine.ValidateControlledPath(head);
            RequirePublishedBytes(head, catalog);
            ct.ThrowIfCancellationRequested();
            if (Exists(_fs.Path.Combine(root, "uninstall.zip")))
                throw new IOException("The live backup path was recreated during stock handoff. All files were preserved.");
            if (previousRelease is not null)
                RequirePublishedBytes(retiredHead, previousRelease);
            StockArchive.PublishFile(_fs, head, retiredHead, overwrite: previousRelease is not null);
        });
        log(Loc.Message("Install.Restore.ReadyForLegacy"));
        return Status(catalog, null);
    }

    private StockBaselineFile? RequireCompletedStockRestoration(Ksp2InstallEntry entry, Catalog catalog)
    {
        if (catalog.Pending is not null || catalog.Release is not null || catalog.LastResult != InstallTransactionResult.Committed ||
            catalog.LastTransaction is not { } id || id == Guid.Empty || (catalog.Archive is null) != catalog.BackupOmitted)
            throw new InvalidDataException("The stock restoration did not finish. Recovery evidence was preserved.");

        Operation restoration = Read<Operation>(OperationPath(entry, id));
        if (restoration.FormatVersion != FORMAT_VERSION || restoration.TransactionId != id ||
            restoration.InstallationId != entry.Id || restoration.InstallRoot != catalog.InstallRoot ||
            restoration.Phase != "terminal" || restoration.Result != InstallTransactionResult.Committed ||
            restoration.Release is not null || restoration.Archive != catalog.Archive || restoration.BackupOmitted != catalog.BackupOmitted || restoration.Target is null ||
            !NormalizeContract(restoration.Target).SequenceEqual(catalog.Stock))
            throw new InvalidDataException("The published stock generation does not match its completed restoration.");
        return catalog.Archive;
    }

    private string ReleasedStockArchivePath(Ksp2InstallEntry entry, byte[] stock) =>
        _fs.Path.Combine(StorageRoot(entry), ReleasedStockArchiveName(Root(entry), stock, _os.IsWindows()));

    internal static string ReleasedStockArchiveName(string root, byte[] stock, bool windows) =>
        $"{ReleasedStockKey(root, stock, windows)}-released-stock.zip";

    private string ReleasedStockHeadPath(Ksp2InstallEntry entry, byte[] stock, bool backupOmitted = false) =>
        _fs.Path.Combine(CatalogRoot(entry), $"{ReleasedStockKey(entry, stock)}{(backupOmitted ? "-external" : "")}{RELEASED_STOCK_HEAD_SUFFIX}");

    private string ReleasedStockKey(Ksp2InstallEntry entry, byte[] stock) =>
        ReleasedStockKey(Root(entry), stock, _os.IsWindows());

    private static string ReleasedStockKey(string root, byte[] stock, bool windows)
    {
        string keyRoot = windows ? root.ToUpperInvariant() : root;
        return Digest(Encoding.UTF8.GetBytes($"{keyRoot}\0{Digest(stock)}"));
    }

    private Catalog? ReadReleasedStockHead(Ksp2InstallEntry entry, byte[] stock, bool backupOmitted = false)
    {
        string path = ReleasedStockHeadPath(entry, stock, backupOmitted);
        if (!Exists(path))
            return null;

        Catalog previous = Read<Catalog>(path);
        if (previous.BackupOmitted != backupOmitted)
            throw new InvalidDataException("Released stock metadata conflicts with its archive record.");
        ValidateReleasedStockHead(entry, stock, previous);
        return previous;
    }

    private void ValidateReleasedStockHead(Ksp2InstallEntry entry, byte[] stock, Catalog previous)
    {
        string root = Root(entry);
        StringComparison pathComparison = _os.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (previous.FormatVersion != FORMAT_VERSION || previous.InstallationId != entry.Id ||
            !string.Equals(previous.InstallRoot, root, pathComparison) ||
            !string.Equals(previous.StorageRoot, StorageRoot(entry), pathComparison) ||
            previous.Stock is null || !previous.Stock.AsSpan().SequenceEqual(stock) ||
            previous.UnownedDirectories is null || previous.StockBootConfigRestore is { Count: > 0 })
            throw new InvalidDataException("Released stock metadata does not match this installation. Evidence retained.");
        ValidatePaths(previous.UnownedDirectories, true);
        StockBaselineFile? archive = RequireCompletedStockRestoration(entry, previous);
        if (archive is null)
            return;
        // Check the historical pin against its recorded root without opening a stale spelling.
        if (archive.Path != _fs.Path.Combine(previous.InstallRoot, "uninstall.zip"))
            throw new InvalidDataException("Released stock archive reference does not match its recorded root. Evidence retained.");
        ValidateArchiveReference(entry, archive with { Path = _fs.Path.Combine(root, "uninstall.zip") });
    }

    private bool HasRetainedReduxDirectory(Ksp2InstallEntry entry)
    {
        static bool IsReduxDirectory(string path) => path.Equals("Redux", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("Redux/", StringComparison.OrdinalIgnoreCase);

        string root = Root(entry);
        Ksp2InstallEntry configured = _configuration.Config.Ksp2Installs.Single(candidate => candidate.Id == entry.Id);
        ValidateExpectedRoot(Root(configured), root);
        if (configured.FullSourceUnownedDirectories.Any(IsReduxDirectory))
            return true;

        // Legacy can snapshot settings left by a previous stock handoff. Do not treat those bytes as debris.
        StringComparison pathComparison = _os.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string path in _fs.Directory.EnumerateFileSystemEntries(CatalogRoot(entry), $"*{RELEASED_STOCK_HEAD_SUFFIX}"))
        {
            Catalog previous = Read<Catalog>(path);
            if (!string.Equals(previous.InstallRoot, root, pathComparison))
                continue;
            if (previous.Stock is not { } stock || !string.Equals(path, ReleasedStockHeadPath(entry, stock, previous.BackupOmitted), pathComparison))
                throw new InvalidDataException("Released stock metadata conflicts with its recorded path. Evidence retained.");
            ValidateReleasedStockHead(entry, stock, previous);
            if (previous.UnownedDirectories.Any(IsReduxDirectory))
                return true;
        }
        return false;
    }

    private string[] GetReleasedStockUnownedDirectories(Ksp2InstallEntry entry, FullSourceStockPreparation stock)
    {
        string[] configured = stock.UnownedDirectories.ToArray();
        byte[] contract = stock.Stock.ToJson();
        var previousDirectories = (ReadReleasedStockHead(entry, contract)?.UnownedDirectories ?? [])
            .Concat(ReadReleasedStockHead(entry, contract, backupOmitted: true)?.UnownedDirectories ?? []);
        string root = Root(entry);
        if (_fs.Directory.Exists(At(root, "Redux/Config")))
        {
            _engine.ValidateControlledPath(At(root, "Redux/Config"));
            previousDirectories = previousDirectories.Concat(["Redux", "Redux/Config"]);
        }
        else if (stock.InstallationId == entry.Id && stock.SourceRoot == root && _fs.File.Exists(At(root, CacheService.CORE_CONFIG)))
        {
            // A restored game can retain only its core settings. Share the parent, never the file.
            _engine.ValidateControlledPath(At(root, CacheService.CORE_CONFIG));
            previousDirectories = previousDirectories.Append("Redux");
        }
        string[] directories = previousDirectories.Where(path => _fs.Directory.Exists(At(root, path)))
            .Concat(configured).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        ValidatePaths(directories, true);
        return directories;
    }

    private Catalog RequireReleasedStockHead(Ksp2InstallEntry entry, byte[] stock) =>
        ReadReleasedStockHead(entry, stock)
        ?? throw new InvalidDataException("The retained stock archive has no matching release metadata. Evidence retained.");

    private StockBaselineFile? TryReuseReleasedStockArchive(Ksp2InstallEntry entry, byte[] stock, CancellationToken ct)
    {
        string retainedPath = ReleasedStockArchivePath(entry, stock);
        if (!Exists(retainedPath))
            return null;

        Catalog previous = RequireReleasedStockHead(entry, stock);
        StockBaselineFile archive = previous.Archive! with { Path = _fs.Path.Combine(Root(entry), "uninstall.zip") };
        Boundary("reuse-released-stock-backup", () =>
        {
            RequireBackupPin(archive with { Path = retainedPath }, ct);
            RequirePublishedBytes(ReleasedStockHeadPath(entry, stock), previous);
            _engine.ValidateControlledPath(archive.Path);
            ct.ThrowIfCancellationRequested();
            // The pending catalog can verify and adopt the live archive if interrupted after the move.
            StockArchive.PublishFile(_fs, retainedPath, archive.Path, overwrite: false);
        });
        return archive;
    }
}
