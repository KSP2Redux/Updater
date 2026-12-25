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
        Action? backUpSaves = null)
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
        backUpSaves?.Invoke();
        if (catalog.Release is not null || catalog.LastResult != InstallTransactionResult.Committed)
        {
            await UninstallLockedAsync(entry, log, ct);
            catalog = ReadPublished(entry);
        }

        var status = FinishStockHandoffLocked(entry, catalog, log, ct);
        // Retiring the catalog enables legacy writes. Keep the launch reservation through patching
        // and any rollback so a second launcher never sees an intermediate game.
        if (installLegacy is not null)
            await installLegacy(Manifest(catalog.Stock));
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
        if (catalog is not { Pending: null, Release: null, LastResult: InstallTransactionResult.Committed, Archive: { } archive } ||
            Exists(archive.Path) || !Exists(ReleasedStockArchivePath(entry, catalog.Stock)))
            return null;
        if (Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")))
            throw new IOException("An active transaction prevents stock handoff recovery. Evidence retained.");

        EnsureMutationAllowed(entry);
        return FinishStockHandoffLocked(entry, catalog, message => _log.Info(message.English), CancellationToken.None);
    }

    private FullSourceInstallationStatus FinishStockHandoffLocked(Ksp2InstallEntry entry, Catalog catalog,
        Action<LogMessage> log, CancellationToken ct)
    {
        StockBaselineFile? archive = RequireCompletedStockRestoration(entry, catalog);
        string root = Root(entry);
        if (Exists(At(root, StockBaselineManifest.MANIFEST_PATH)))
            throw new InvalidDataException("The game folder contains unexpected full-source backup metadata. All files were preserved.");
        VerifyTree(root, Manifest(catalog.Stock), ct);

        string retainedArchive = ReleasedStockArchivePath(entry, catalog.Stock);
        string retiredHead = ReleasedStockHeadPath(entry, catalog.Stock, catalog.BackupOmitted);
        _engine.ValidateControlledPath(retainedArchive);
        _engine.ValidateControlledPath(retiredHead);
        Catalog? previousRelease = ReadReleasedStockHead(entry, catalog.Stock, catalog.BackupOmitted);
        bool archiveInGame = archive is not null && Exists(archive.Path);
        if (archive is not null && archiveInGame == Exists(retainedArchive))
            throw new IOException("Stock handoff found missing or conflicting backup evidence. All files were preserved.");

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
                RequireBackupPin(archive, ct);
                StockArchive.PublishFile(_fs, archive.Path, retainedArchive, overwrite: false);
            });
        }

        // The published head keeps legacy writes blocked until the verified archive is out of the game folder.
        // A retry finds the moved archive at the path for this exact stock contract.
        Boundary("release-stock-catalog", () =>
        {
            if (archive is not null)
                RequireBackupPin(archive with { Path = retainedArchive }, ct);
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

    private StockBaselineFile? TryReuseReleasedStockArchive(Ksp2InstallEntry entry, byte[] stock, CancellationToken ct)
    {
        string retainedPath = ReleasedStockArchivePath(entry, stock);
        if (!Exists(retainedPath))
            return null;

        Catalog previous = ReadReleasedStockHead(entry, stock)
            ?? throw new InvalidDataException("The retained stock archive has no matching release metadata. Evidence retained.");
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
