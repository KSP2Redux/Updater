using Ksp2Redux.Tools.BundleConversion.Bundles;
using System.Buffers;
using System.IO.Abstractions;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

/// <summary>
/// Launcher-owned installation authority, durable operation coordination and ownership publication.
/// </summary>
/// <remarks>
/// Catalog integrity is local evidence, not release authentication.
/// Published transactions retire verified duplicate payloads and retain catalogs, journals and the full stock archive.
/// Mutation checks the configured game's process and installation file use under the coordinator lease.
/// External writers and launches after a file-use check still require exclusion by the user.
/// </remarks>
public partial class FullSourceInstallationService : IFullSourceInstallationService
{
    private const int OBSERVATION_BUFFER_BYTES = 1024 * 1024;
    private static LocalizationService Loc => LocalizationService.Default;
    private readonly IFileSystem _fs;
    private readonly ILauncherConfigService _configuration;
    private readonly IFullSourcePreparationService _preparation;
    private readonly IOperatingSystemService _os;
    private readonly ILogService _log;
    private readonly IGameProcessService _gameProcesses;
    private readonly IInstallFileLockService _fileLocks;
    private readonly IBootConfigSettingsService? _bootConfig;
    private readonly IDiskSpaceService _diskSpace;
    private readonly IZipFileService _zip;
    private readonly StockArchive _archive;
    private readonly InstallTransactionEngine _engine;
    private readonly Action<string, bool>? _boundary;
    private readonly InstallCleanupQueue? _cleanup;
    private readonly AsyncLocal<(string Root, FileSystemStream Lease)?> _legacyWrite = new();

    /// <summary>
    /// Construct the shared coordinator using normal launcher filesystem, configuration and logging services.
    /// </summary>
    /// <param name="fileSystem">The filesystem abstraction.</param>
    /// <param name="configuration">The configured installation identities and controlled local storage.</param>
    /// <param name="zipFileService">The canonical stock archive ZIP service.</param>
    /// <param name="diskSpace">The host free-space query.</param>
    /// <param name="preparation">The independent release and stock authentication boundary.</param>
    /// <param name="operatingSystem">The host platform service.</param>
    /// <param name="log">The launcher log.</param>
    /// <param name="gameProcesses">The existing game process lifecycle service.</param>
    /// <param name="fileLocks">The existing installation file-use safeguard.</param>
    /// <param name="operationBoundary">The optional interruption observer for standalone verification.</param>
    /// <param name="engine">The optional transaction engine for filesystem fault verification.</param>
    /// <param name="bootConfig">The launcher service that applies stock boot configuration after publication.</param>
    /// <param name="cleanup">The window's committed cleanup queue. CLI callers complete cleanup inline.</param>
    public FullSourceInstallationService(IFileSystem fileSystem, ILauncherConfigService configuration,
        IZipFileService zipFileService, IDiskSpaceService diskSpace, IFullSourcePreparationService preparation,
        IOperatingSystemService operatingSystem, ILogService log, IGameProcessService gameProcesses,
        IInstallFileLockService fileLocks, Action<string, bool>? operationBoundary = null,
        InstallTransactionEngine? engine = null, IBootConfigSettingsService? bootConfig = null, InstallCleanupQueue? cleanup = null)
    {
        _fs = fileSystem;
        _configuration = configuration;
        _preparation = preparation;
        _os = operatingSystem;
        _log = log;
        _gameProcesses = gameProcesses;
        _fileLocks = fileLocks;
        _bootConfig = bootConfig;
        _diskSpace = diskSpace;
        _zip = zipFileService;
        _boundary = operationBoundary;
        _cleanup = cleanup;
        _archive = new StockArchive(fileSystem, zipFileService, availableSpace: diskSpace.GetAvailableFreeSpace,
            compressEntries: operatingSystem.IsWindows());
        _engine = engine ?? new InstallTransactionEngine(fileSystem, diskSpace.GetAvailableFreeSpace);
    }

    /// <inheritdoc />
    public IDisposable? AcquireProfileChangeLease(Guid installationId, bool removing = false)
    {
        if (_cleanup?.ForInstallation(installationId).IsCompleted == false)
            throw Loc.Message("Install.Cleanup.ProfileBusy").ToException(message => new IOException(message));
        string directory = ProfileCatalogDirectory(installationId);
        if (!Exists(directory))
            return null;
        if (_configuration.Config.Ksp2Installs.Any(profile => OverlapsProfile(directory, profile)))
            throw new InvalidDataException("Launcher catalog storage overlaps a configured installation.");
        var lease = OpenCoordinatorLock(directory);
        try
        {
            RequireNoLegacyRecovery(installationId);
            if (Exists(_fs.Path.Combine(directory, "installation.json")) &&
                !(removing && CanForgetDeletedGame(installationId)))
                throw Loc.Message("Install.Profile.RestoreStockFirst").ToException(message => new IOException(message));
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private bool CanForgetDeletedGame(Guid installationId)
    {
        Ksp2InstallEntry entry = Entry(installationId);
        string root = Root(entry);
        // A missing executable can also mean a damaged install. Any remaining entry, including
        // an archive or transaction marker, keeps the profile under launcher control.
        if (Exists(root) && (!_fs.Directory.Exists(root) || _fs.Directory.EnumerateFileSystemEntries(root).Any()))
            return false;

        // The profile's sibling storage distinguishes a deleted game from an offline drive.
        // Leave the catalog and all recovery files intact. A new profile gets a new identity.
        return ReadCatalog(entry, persistMigration: false) is { Pending: null, BackupToRemove: null } catalog &&
            _fs.Directory.Exists(catalog.StorageRoot) && !_gameProcesses.IsRunning(root);
    }

    /// <inheritdoc />
    public bool HasCatalog(string root)
    {
        // A legacy installation can still run on a host without a full-source adapter.
        if (!_configuration.Config.Ksp2Installs.Any(entry =>
                _fs.Path.GetDirectoryName(entry.ExePath)?.Equals(root, RootComparison) == true &&
                Exists(_fs.Path.Combine(ProfileCatalogDirectory(entry.Id), "installation.json"))))
            return false;
        EnsureSupported();
        Ksp2InstallEntry? entry = EntryAt(root);
        return entry is not null && Exists(HeadPath(entry));
    }

    /// <inheritdoc />
    public FullSourceReleaseIdentity? GetPublishedIdentity(Guid installationId) => ReadPublished(installationId).Release;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string>? GetPublishedBootConfigSettings(Guid installationId) =>
        ReadPublished(installationId).ReleaseBootConfig;

    /// <inheritdoc />
    public bool TryApplyPublishedBootConfig(Guid installationId, string expectedInstallRoot)
    {
        if (_bootConfig is null || !HasCatalog(expectedInstallRoot))
            return false;
        Ksp2InstallEntry entry = Entry(installationId, expectedInstallRoot);
        using FileSystemStream lease = Lock(entry);
        if (EnsureReadyLocked(entry) is not { } catalog)
            return false;
        // The old head can outlive the game folder while a store is downloading its replacement.
        if (!HasInstallationEvidence(catalog.InstallRoot))
        {
            VerifyTree(catalog.InstallRoot, Manifest(catalog.Ownership), CancellationToken.None, managedInstall: true);
        }
        return ApplyPublishedBootConfigLocked(entry, catalog);
    }

    private bool ApplyPublishedBootConfigLocked(Ksp2InstallEntry entry, Catalog catalog)
    {
        if (_bootConfig is null)
            return false;
        Ksp2InstallEntry configured = _configuration.Config.Ksp2Installs.Single(candidate => candidate.Id == entry.Id);
        ValidateExpectedRoot(Root(configured), Root(entry));
        if (catalog.Release is not null)
        {
            _bootConfig.SetReleaseSettings(configured, catalog.ReleaseBootConfig);
            _bootConfig.Apply(configured);
            return true;
        }
        if (!catalog.Ownership.AsSpan().SequenceEqual(catalog.Stock))
            return false;
        if (catalog.StockBootConfigRestore is { } settings)
            TryRestoreStockBootConfigLocked(entry, catalog, settings);
        else if (configured.BootConfigOriginals.Count != 0 || configured.BootConfigReleaseSettings is not null)
            _bootConfig.Revert(configured);
        return true;
    }

    private bool TryRestoreStockBootConfigLocked(Ksp2InstallEntry entry, Catalog catalog, IReadOnlyDictionary<string, string> settings)
    {
        Ksp2InstallEntry configured = _configuration.Config.Ksp2Installs.Single(candidate => candidate.Id == entry.Id);
        ValidateExpectedRoot(Root(configured), Root(entry));
        if (_bootConfig?.TryRestoreStockSettings(configured, settings) != true)
            return false;
        if (catalog.StockBootConfigRestore is not null)
            Write(HeadPath(entry), catalog with { StockBootConfigRestore = null }, "catalog-stock-boot-restored", catalog);
        return true;
    }

    private Catalog ReadPublished(Guid installationId)
    {
        Ksp2InstallEntry entry = Entry(installationId);
        // A diagnostic reader can use the atomically published head without creating a
        // coordinator lock or publishing a migrated catalog under another launcher.
        if (_configuration.IsReadOnly)
        {
            EnsureSupported();
            return ReadPublished(entry, persistMigration: false);
        }
        using FileSystemStream lease = Lock(entry);
        return ReadPublished(entry);
    }

    private Catalog ReadPublished(Ksp2InstallEntry entry, bool persistMigration = true)
    {
        Catalog catalog = ReadCatalog(entry, persistMigration) ?? throw new InvalidDataException("The full-source catalog is absent.");
        if (catalog.Pending is not null || Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")))
            throw new IOException("Installation recovery must finish before reading its published identity.");
        return catalog;
    }

    /// <inheritdoc />
    public FullSourceInstallationStatus? Reconcile(Guid installationId, string? expectedInstallRoot = null)
    {
        Ksp2InstallEntry? configured = _configuration.Config.Ksp2Installs.SingleOrDefault(entry => entry.Id == installationId);
        if (configured is null)
            throw new InvalidDataException("The installation identity is not configured.");
        string root = _fs.Path.GetDirectoryName(configured.ExePath)!;
        ValidateExpectedRoot(root, expectedInstallRoot);
        if (!HasCatalog(root))
            return null;
        Ksp2InstallEntry entry = Entry(installationId, root);
        if (!Exists(HeadPath(entry)))
            return null;
        using FileSystemStream lease = Lock(entry);
        return ResumeStockHandoffLocked(entry) ?? ReconcileLocked(entry);
    }

    // An upgrade uninstalls the old patches and a downgrade applies them. Each callback
    // runs under the coordinator's existing lock, even after an await or a folder rename.
    private async Task RunLegacyUnderLeaseAsync(string root, FileSystemStream lease, Func<Task> action)
    {
        var previous = _legacyWrite.Value;
        _legacyWrite.Value = (root, lease);
        try
        {
            await action();
        }
        finally
        {
            _legacyWrite.Value = previous;
        }
    }

    private bool OwnsLegacyLease(string root) => _legacyWrite.Value is { Lease.CanRead: true } held &&
        string.Equals(held.Root, root, RootComparison);

    /// <inheritdoc />
    public void EnsureReady(string root)
    {
        if (LegacyUpgradeBlockReason(root) is { } reason)
            throw new IOException(reason);
        if (!HasCatalog(root))
        {
            // A launch can still hold this profile's lock after process detection times out.
            if (OwnsLegacyLease(root)) return;
            foreach (var profile in _configuration.Config.Ksp2Installs)
            {
                if (string.Equals(_fs.Path.GetDirectoryName(profile.ExePath), root, RootComparison) &&
                    Exists(At(ProfileCatalogDirectory(profile.Id), "coordinator.lock")))
                    OpenCoordinatorLock(CatalogRoot(profile)).Dispose();
            }
            return;
        }
        Ksp2InstallEntry? entry = EntryAt(root);
        if (entry is null || !Exists(HeadPath(entry)))
            return;
        using FileSystemStream lease = Lock(entry);
        EnsureReadyLocked(entry);
    }

    /// <inheritdoc />
    public IDisposable? AcquireLaunchLease(string root, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_os.IsWindows() && !_os.IsNativeUnix())
        {
            EnsureReady(root);
            ct.ThrowIfCancellationRequested();
            return null;
        }
        // A legacy upgrade holds this lock before uninstalling, while there is no catalog yet.
        Ksp2InstallEntry? entry = EntryAt(root);
        if (entry is null)
        {
            if (_os.IsNativeUnix() && _configuration.Config.Ksp2Installs.Any(profile => OverlapsProfile(root, profile)))
                throw new InvalidDataException("Select the configured installation folder before launching KSP2.");
            return null;
        }
        FileSystemStream lease = Lock(entry);
        try
        {
            EnsureGameStopped(root);
            if (EnsureReadyLocked(entry, ct: ct) is { } catalog)
            {
                VerifyTree(Root(entry), Manifest(catalog.Ownership), ct, managedInstall: true);
                ct.ThrowIfCancellationRequested();
                ApplyPublishedBootConfigLocked(entry, catalog);
            }
            ct.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private Catalog? EnsureReadyLocked(Ksp2InstallEntry entry, bool allowMissingBackup = false, CancellationToken ct = default)
    {
        string root = Root(entry);
        if (!Exists(HeadPath(entry)))
            return null;
        Catalog catalog = ReadCatalog(entry)!;
        if (!allowMissingBackup && TryReleaseReinstalledStockLocked(entry, catalog, ct))
            return null;
        if (catalog.Pending is null)
        {
            if (Exists(_fs.Path.Combine(root, ".redux-transaction.active")))
                throw new IOException("An active transaction has no pending catalog authority. Evidence retained.");
            catalog = FinishBackupRemoval(entry, catalog);
            ProjectIdentity(entry, catalog);
            return catalog;
        }
        FullSourceInstallationStatus? status = ReconcileLocked(entry, ct);
        if (status?.ArchiveFailure is { } failure && (!allowMissingBackup || Exists(At(root, "uninstall.zip"))))
            throw Loc.Message("Install.Backup.RecoveryNeedsAttention").ToException(message => new IOException(message, failure));
        return ReadCatalog(entry) ?? throw new InvalidDataException("The full-source catalog is absent.");
    }

    /// <inheritdoc />
    public Task<FullSourceInstallationStatus> ApplyAsync(Guid installationId, FullSourcePreparedTarget target,
        FullSourceStockPreparation? stock, bool repair, Action<string> log, CancellationToken ct,
        string? expectedInstallRoot = null) =>
        ApplyWithMessagesAsync(installationId, target, stock, repair, message => log(message.English), ct, expectedInstallRoot);

    internal async Task<FullSourceInstallationStatus> ApplyWithMessagesAsync(Guid installationId, FullSourcePreparedTarget target,
        FullSourceStockPreparation? stock, bool repair, Action<LogMessage> log, CancellationToken ct,
        string? expectedInstallRoot = null, Action? backUpSaves = null, Func<long, Task<bool?>>? confirmExistingBackup = null)
    {
        EnsureSupported();
        if (_cleanup is not null)
            await _cleanup.ForInstallation(installationId).WaitAsync(ct).ConfigureAwait(false);
        Ksp2InstallEntry entry = Entry(installationId, expectedInstallRoot);
        using FileSystemStream lease = Lock(entry);
        return await ApplyLockedAsync(entry, target, stock, repair, log, ct, backUpSaves, confirmExistingBackup: confirmExistingBackup);
    }

    /// <summary>Run legacy removal and fresh preparation under the same lease as generation application.</summary>
    public Task<FullSourceInstallationStatus> UpgradeLegacyAsync(Guid installationId,
        Func<Task> uninstall, Func<Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)>> prepare,
        Action<string> log, CancellationToken ct, string expectedInstallRoot) =>
        UpgradeLegacyWithMessagesAsync(installationId, uninstall, prepare, message => log(message.English), ct, expectedInstallRoot);

    internal async Task<FullSourceInstallationStatus> UpgradeLegacyWithMessagesAsync(Guid installationId,
        Func<Task> uninstall, Func<Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)>> prepare,
        Action<LogMessage> log, CancellationToken ct, string expectedInstallRoot, Func<long, Task>? preflight = null)
    {
        EnsureSupported();
        if (_cleanup is not null)
            await _cleanup.ForInstallation(installationId).WaitAsync(ct).ConfigureAwait(false);
        Ksp2InstallEntry entry = Entry(installationId, expectedInstallRoot);
        using FileSystemStream lease = Lock(entry);
        EnsureMutationAllowed(entry);
        if (ReadCatalog(entry) is not null)
            throw Loc.Message("Install.LegacyCatalogChanged").ToException(message => new InvalidDataException(message));
        ct.ThrowIfCancellationRequested();
        // Decide before legacy uninstall removes its rollback ZIP. A retry may no longer enter this path.
        bool preserveRedux = HasRetainedReduxDirectory(entry);
        string root = Root(entry);
        var snapshot = await SaveLegacySnapshotAsync(entry, preflight, log, ct);
        bool applying = false;
        try
        {
            using (snapshot is { } legacy ? new LegacyRestoreScope(_fs, root, legacy.Manifest, legacy.ModLocations) : null)
            {
                await RunLegacyUnderLeaseAsync(root, lease, uninstall);
                ClearLegacyArtifacts(root, preserveRedux);
            }
            ct.ThrowIfCancellationRequested();
            var (target, stock) = await prepare();
            if (stock is null || stock.ExistingArchive is not null || stock.SourceRoot != root)
                throw Loc.Message("Install.LegacyStockVerificationFailed").ToException(message => new InvalidDataException(message));
            // The normal apply path reauthenticates and hashes these same restored originals
            // before creating the operation. Keep the lease through that check.
            applying = true;
            var result = await ApplyLockedAsync(entry, target, stock, false, log, ct, legacyUpgrade: true);
            if (result.TransactionResult != InstallTransactionResult.Committed)
                throw new IOException("The release transaction did not commit.");
            if (snapshot is { } saved)
            {
                // A committed generation always wins, even if retiring the old copy is interrupted.
                if (TryFinishLegacyUpgrade(entry, saved.Record, saved.Path, log))
                    await Task.Run(() => RetireLegacySnapshot(root, saved.Path, saved.Manifest, stock.Stock, target.Manifest, log));
            }
            return result;
        }
        catch (Exception failure) when (snapshot is not null || !applying || failure is InsufficientDiskSpaceException)
        {
            if (snapshot is { } saved)
            {
                await Task.Run(() => TryRestoreLegacySnapshot(entry, saved.Path, saved.Manifest, saved.ModLocations, saved.Record, log));
            }
            else
                log(Loc.Message("Install.LegacyRemovedRetry"));
            if (failure is InsufficientDiskSpaceException)
            {
                // The failure occurred after uninstall started. Report the actual recovery outcome.
                var wrapped = failure.ToLogMessage().ToException(message => new IOException(message, failure));
                wrapped.Data[RECOVERY_GUIDANCE] = true;
                throw wrapped;
            }
            failure.Data[RECOVERY_GUIDANCE] = true;
            throw;
        }
    }

    private void ClearLegacyArtifacts(string root, bool preserveRedux)
    {
        if (!preserveRedux)
        {
            string redux = At(root, "Redux");
            string config = At(root, "Redux/Config");
            string core = At(root, CacheService.CORE_CONFIG);
            bool hasConfig = _fs.Directory.Exists(config);
            bool hasCore = _fs.File.Exists(core);
            if (hasConfig || hasCore)
            {
                if (hasConfig) _engine.ValidateControlledPath(config);
                if (hasCore) _engine.ValidateControlledPath(core);
                foreach (string child in _fs.Directory.EnumerateFileSystemEntries(redux))
                {
                    if ((hasConfig && string.Equals(child, config, RootComparison)) ||
                        (hasCore && string.Equals(child, core, RootComparison))) continue;
                    RemoveLegacyConversionArtifact(redux, _fs.Path.GetFileName(child));
                }
            }
            else
            {
                RemoveLegacyConversionArtifact(root, "Redux");
            }
        }
        foreach (string relative in new[] { "pm_cache", "prepatched.nodelete", "pm_summary.log" })
            RemoveLegacyConversionArtifact(root, relative);
    }

    private void RemoveLegacyConversionArtifact(string root, string relative)
    {
        string path = At(root, relative);
        _engine.ValidateControlledPath(path);
        if (_fs.Directory.Exists(path))
        {
            foreach (string child in _fs.Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
                _engine.ValidateControlledPath(child);
            CacheService.DeleteRestoreDirectory(_fs, path);
        }
        else if (_fs.File.Exists(path))
        {
            LegacyRestoreScope.Current?.Require(path, directory: false);
            _fs.File.Delete(path);
        }
    }

    private async Task<FullSourceInstallationStatus> ApplyLockedAsync(Ksp2InstallEntry entry,
        FullSourcePreparedTarget target, FullSourceStockPreparation? stock, bool repair, Action<LogMessage> log,
        CancellationToken ct, Action? backUpSaves = null, bool legacyUpgrade = false, Func<long, Task<bool?>>? confirmExistingBackup = null)
    {
        using var timing = RecipePerformance.Measure("install-apply-total");
        var production = CanRetirePayloads && _preparation.GetType() == typeof(FullSourcePreparationService)
            ? (FullSourcePreparationService)_preparation : null;
        StockBaselineManifest? verifiedStage = null;
        // A fresh install still owns the original read handles under the profile lease.
        // Check them against the live paths, then release them before the exclusive scan.
        using (target.StockInputs)
        {
            if (target.StockInputs is { } inputs && production is not null && !repair &&
                stock?.InstallationId == entry.Id && stock.SourceRoot == Root(entry) && !Exists(HeadPath(entry)))
                verifiedStage = await production.VerifyPreparedStageAsync(target, ct, entry.Id, stock, inputs).ConfigureAwait(false);
        }
        EnsureMutationAllowed(entry);
        FullSourceInstallationStatus? reconciled = ReconcileLocked(entry);
        bool repairMissingBackup = repair && reconciled?.ArchiveFailure is not null &&
            ReadCatalog(entry)?.Archive is { } missing && !Exists(missing.Path);
        if (!repairMissingBackup && reconciled?.ArchiveFailure is { } backupFailure && ReadCatalog(entry)?.Archive is { } badArchive)
            throw BackupUnavailable(badArchive.Path, backupFailure);
        // Explicit repair preserves prior payloads instead of requiring the damaged generation to pass retirement.
        if (CanRetirePayloads && !repair)
            RetireCompletedPayloadsLocked(entry, ct, retainDamagedAdditions: true);

        if (stock?.InstallationId is { } preparedId && preparedId != entry.Id)
            throw new InvalidDataException("Initial stock ownership preparation belongs to a different configured installation.");
        if (production is not null)
            verifiedStage ??= await production.VerifyPreparedStageAsync(target, ct, entry.Id, stock).ConfigureAwait(false);
        else
        {
            await _preparation.VerifyTargetAsync(target, ct).ConfigureAwait(false);
            if (stock is not null)
                await _preparation.VerifyStockAsync(stock, ct).ConfigureAwait(false);
        }
        byte[] targetContract = target.Manifest.ToJson();
        _ = StockBaselineManifest.FromJson(targetContract);
        ValidateIdentity(target.Identity);
        if (Digest(targetContract) != target.Identity.ManifestSha256)
            throw new InvalidDataException("The independently verified release identity and manifest disagree.");
        ValidateInputRoot(entry, target.SourceRoot);
        Catalog? catalog = ReadCatalog(entry);
        if (target.ExpectedGeneration is { } expected && (catalog is null || expected.Id != entry.Id ||
            expected.Root != catalog.InstallRoot || expected.Release != catalog.Release ||
            expected.OwnershipSha256 != Digest(catalog.Ownership)))
            throw Loc.Message("Install.Update.GenerationChanged").ToException(message => new InvalidDataException(message));
        if (repair && catalog is not null && catalog.Release?.MatchesRelease(target.Identity.ReleaseId, target.Identity.Channel,
                target.Identity.Version, target.Identity.ManifestSha256, target.Identity.PublishedManifestSha256) != true)
            throw Loc.Message("Install.Repair.ExactReleaseRequired").ToException(message => new InvalidDataException(message));
        if (target.InstalledBaseline is { } installed &&
            (!CanRetirePayloads || repair || installed.InstallationId != entry.Id ||
                catalog?.Release is not { } liveRelease || !liveRelease.MatchesManifestDigest(Digest(installed.Manifest.ToJson())) ||
                (installed.PublishedSourceSha256 is { } sourceDigest && !liveRelease.MatchesManifestDigest(sourceDigest))))
            throw Loc.Message("Install.Update.GenerationChanged").ToException(message => new InvalidDataException(message));
        var retention = target.TargetRetention;
        if (retention is not null)
        {
            string? previous = retention.PreviousManifestSha256;
            bool matchesGeneration = catalog is not null && repair == (previous is null) &&
                (repair || string.Equals(catalog.Release?.ManifestSha256, previous, StringComparison.OrdinalIgnoreCase));
            bool linux = _os.IsLinux() && !target.Manifest.HasUnixMetadata && target.ExpectedGeneration is { Release: not null };
            if (!(_os.IsWindows() || linux) || retention.InstallationId != entry.Id ||
                target.InstalledBaseline is not null || !matchesGeneration)
                throw new InvalidDataException("Prepared target retention does not belong to this installation and generation.");
        }
        bool fullPreparedStage = target.InstalledBaseline is null && retention is null;
        bool portableLinuxRelease = _os.IsNativeUnix() && !target.Manifest.HasUnixMetadata;
        if (fullPreparedStage && verifiedStage is null)
            VerifyTree(target.SourceRoot, target.Manifest, ct, portableSource: portableLinuxRelease);
        bool isInitialConversion = catalog is null;
        if (catalog is null)
        {
            if (repair || stock is null)
                throw Loc.Message("Install.FirstConversion.RequiresVerifiedStock").ToException(message => new InvalidDataException(message));
            bool adoptComplete = await VerifyStockPreparationAsync(entry, stock, ct).ConfigureAwait(false);
            if (portableLinuxRelease)
                stock = AddStockPermissions(entry, stock, ct);
            if (Exists(_fs.Path.Combine(Root(entry), "uninstall.zip")) && stock.ExistingArchive is null)
                throw new IOException("An existing backup requires an explicit reviewed migration. It has been preserved.");
            if (stock.ExistingArchive is { } initialBackup && Exists(PreservedBackupPath(entry, initialBackup)))
                throw new IOException("Existing legacy archive retention storage has no catalog ownership. All files were preserved.");
            if (Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")))
                throw new IOException("Uncataloged transaction evidence exists. It has been preserved.");
            catalog = new Catalog(FORMAT_VERSION, entry.Id, Root(entry), StorageRoot(entry), stock.Stock.ToJson(),
                stock.CurrentOwned.ToJson(), null, adoptComplete ? stock.ExistingArchive : null, stock.RetainedUnownedFiles.ToArray(),
                GetReleasedStockUnownedDirectories(entry, stock), RETENTION, null, null, null, stock.ExistingArchive, stock.RecoverySources);
        }
        else if (stock is not null)
        {
            await VerifyStockPreparationAsync(entry, stock, ct).ConfigureAwait(false);
            if (portableLinuxRelease)
                stock = AddStockPermissions(entry, stock, ct);
            if (!stock.Stock.ToJson().SequenceEqual(catalog.Stock))
                throw new InvalidDataException("Stock preparation differs from the original installation contract.");
        }

        StockBaselineManifest owned = Manifest(catalog.Ownership);
        StockBaselineManifest current = repair ? ObserveOwned(catalog.InstallRoot, owned, ct) : owned;
        StockBaselineManifest? verifiedCurrent = null;
        if (repair)
        {
            // ObserveOwned just read the surviving files under this lease. The engine checks
            // the starting layout, hashes undo inputs and rechecks everything before publication.
            verifiedCurrent = current;
        }
        else if (isInitialConversion && (_os.IsWindows() || portableLinuxRelease) && production is not null &&
            stock is { ExistingArchive: null } && stock.InstallationId == entry.Id &&
            stock.SourceRoot == Root(entry) && catalog.Ownership.AsSpan().SequenceEqual(catalog.Stock))
        {
            // VerifyStockAsync just verified this exact live tree. The engine still checks paths,
            // sizes, Unix modes and undo inputs, then hashes every original before publication.
            verifiedCurrent = current;
        }
        else if (!isInitialConversion)
        {
            try
            {
                VerifyTree(Root(entry), current, ct,
                    new InstallProgressMessage("Checking the existing installation", "Install.Progress.VerifyExistingInstallation"),
                    managedInstall: true);
            }
            catch (Exception failure) when (target.ExpectedGeneration is { Release: null } && IsManagedFileMismatch(failure))
            {
                throw FullSourcePreparationService.StockMismatch(Root(entry), failure.Data[MISMATCH_PATH] as string);
            }
            verifiedCurrent = current;
        }
        if (portableLinuxRelease)
        {
            // The repair observation omits missing paths. Recreate them with their last published modes.
            var nativeManifest = WithLinuxInstallPermissions(target.Manifest, owned, catalog.InstallRoot, catalog.UnownedDirectories, ct);
            target = target with
            {
                Manifest = nativeManifest,
                Identity = target.Identity with
                {
                    PublishedManifestSha256 = target.Identity.PublishedManifestSha256 ?? target.Identity.ManifestSha256,
                    ManifestSha256 = Digest(nativeManifest.ToJson())
                }
            };
        }
        VerifyCollisions(catalog, current, target.Manifest, ct, fromStock: isInitialConversion && stock?.Stock.BaselineIdentity == current.BaselineIdentity);
        StockBaselineManifest preparedLayout = target.Manifest;
        if (!fullPreparedStage)
        {
            preparedLayout = ChangedSourceContract(target.Manifest, current, catalog.RetainedFiles);
            if (retention?.Paths.Overlaps(preparedLayout.Files.Select(file => file.Path)) == true)
                throw new InvalidDataException("An installed file selected for reuse changed after preparation. Prepare the release again.");
            if (portableLinuxRelease)
                preparedLayout = preparedLayout.WithoutUnixPermissions();
            // Only reuse the scan when the live generation requires the exact authenticated stage.
            if (verifiedStage is null || !verifiedStage.ToJson().AsSpan().SequenceEqual(preparedLayout.ToJson()))
                VerifyTree(target.SourceRoot, preparedLayout, ct, portableSource: portableLinuxRelease);
        }
        Catalog previousCatalog = catalog;
        // Only the durable pending repair clears the missing pin. Reconciliation can then adopt a newly verified ZIP.
        if (repairMissingBackup)
            catalog = catalog with { Archive = null, BackupOmitted = true, ExistingBackup = null, RecoverySources = null };
        bool? confirmedStockBackup = target.ConfirmedStockBackup;
        bool keepBackup = confirmedStockBackup ?? entry.KeepStockBackup;
        if (catalog.Archive is { } existing && !keepBackup && confirmedStockBackup is null && !entry.StockBackupChoiceMade)
        {
            // Older launchers saved the default as false even when the player was never asked.
            // Only a verified archive and a committed install can consume this answer.
            if (confirmExistingBackup is null)
            {
                keepBackup = true;
                log(Loc.Message("Install.StockBackup.Retained"));
            }
            else
            {
                var profile = _configuration.Config.Ksp2Installs.Single(item => item.Id == entry.Id);
                ct.ThrowIfCancellationRequested();
                confirmedStockBackup = await confirmExistingBackup(existing.Length).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (confirmedStockBackup is null || profile.ExePath != entry.ExePath || profile.StockBackupChoiceMade ||
                    profile.KeepStockBackup || !ReferenceEquals(profile, _configuration.Config.Ksp2Installs.SingleOrDefault(item => item.Id == entry.Id)))
                    throw new OperationCanceledException(ct);
                keepBackup = confirmedStockBackup.Value;
            }
        }
        bool omitBackup = !keepBackup;
        string? archiveSource = stock?.SourceRoot;
        if (!omitBackup && catalog.Archive is null && archiveSource is null && catalog.ExistingBackup is null &&
            !Exists(ReleasedStockArchivePath(entry, catalog.Stock)))
        {
            // A cancelled first backup leaves a catalog but no release. The live tree was checked
            // against ownership above. Verify the complete stock contract if it also covers unowned files.
            bool verifiedStock = catalog.Release is null &&
                (catalog.Ownership.AsSpan().SequenceEqual(catalog.Stock) ||
                 TryVerifyRestoredStock(catalog, current, Manifest(catalog.Stock), ct) is not null);
            archiveSource = verifiedStock ? catalog.InstallRoot : RequireStockFolder(entry, catalog, ct, target.VerifiedBackupSource);
        }
        string sourceParent = StorageRoot(entry);
        if (!Exists(sourceParent))
            sourceParent = _fs.Path.GetDirectoryName(sourceParent)!;
        bool moveSource = target.MayConsumeSource && CanRetirePayloads &&
            _fs is RealFileSystem && _preparation is FullSourcePreparationService &&
            (_os.IsNativeUnix()
                ? StockArchive.CanRenameOnLinux(target.SourceRoot, sourceParent, requireSameGroup: true)
                : string.Equals(_fs.Path.GetPathRoot(target.SourceRoot), _fs.Path.GetPathRoot(sourceParent), StringComparison.OrdinalIgnoreCase)) &&
            HasExactSourceLayout(_fs, target.SourceRoot, preparedLayout, ct);
        EnsureMutationAllowed(entry);
        // Legacy upgrades already backed up saves before removing the old snapshot.
        backUpSaves?.Invoke();
        long archiveBytes = !omitBackup && catalog.Archive is null && target.PreparedArchive is null &&
            (catalog.ExistingBackup is not null || (!Exists(At(Root(entry), "uninstall.zip")) &&
                !Exists(ReleasedStockArchivePath(entry, catalog.Stock))))
            ? _archive.EstimateCreationSpace(Manifest(catalog.Stock)) : 0;
        Operation operation = Begin(entry, catalog, current, target.Manifest, target.Identity, log, repair,
            fullDirectorySource: moveSource && fullPreparedStage, bootConfigSettings: target.BootConfigSettings,
            archiveBytes: archiveBytes, stageOnDisk: moveSource) with { BackupOmitted = omitBackup, Archive = omitBackup ? null : catalog.Archive };
        if (isInitialConversion)
            Write(HeadPath(entry), catalog, "catalog-initialize");
        Write(OperationPath(entry, operation.TransactionId), operation, "operation-prepare");
        catalog = catalog with { Pending = operation.TransactionId };
        Write(HeadPath(entry), catalog, "catalog-pending", previousCatalog);
        try
        {
            log(Loc.Message(omitBackup ? "Install.Apply.PreparingReleaseFiles" : "Install.Apply.PreparingBackupAndReleaseFiles"));
            StockBaselineFile? archive = omitBackup ? null : await EnsureArchiveAsync(entry, catalog, archiveSource, target, log, ct).ConfigureAwait(false);
            Boundary("stage-create", () =>
            {
                _engine.ValidateControlledPath(operation.SourceRoot);
                if (Exists(operation.SourceRoot))
                    throw new InvalidDataException("The new owned source stage already exists. Evidence retained.");
                if (moveSource)
                {
                    _engine.ValidateControlledPath(target.SourceRoot);
                    if (!HasExactSourceLayout(_fs, target.SourceRoot, preparedLayout, ct))
                        throw new InvalidDataException("The prepared source changed before transfer. Evidence retained.");
                    // A published source must already match the recovery contract if the process stops after the rename.
                    if (portableLinuxRelease)
                        ApplySourcePermissions(target.SourceRoot, SourceContract(catalog, operation), ct);
                    if (_os.IsNativeUnix())
                        StockArchive.PublishLinuxDirectory(_fs, target.SourceRoot, operation.SourceRoot);
                    else
                        _fs.Directory.Move(target.SourceRoot, operation.SourceRoot);
                }
                else
                    StockArchive.CreateDirectory(_fs, operation.SourceRoot);
            });
            // Owned staging checks replacements up front and each addition before its first move.
            // The same checks cover a private copy made across volumes.
            bool verifyCopy = !moveSource && !operation.OwnedSourceStaging;
            // A cross-volume copy can omit unchanged files. Leave the original stage
            // to its receipt owner, which also checks the files the copy did not use.
            if (!moveSource)
                CopyTree(target.SourceRoot, operation.SourceRoot, SourceContract(catalog, operation), ct, verifyCopy);
            log(Loc.Message("Install.Apply.CheckingStagedRelease"));
            operation = operation with { Archive = archive };
            return ApplyPrepared(entry, catalog, operation, log, ct, verifiedCurrent, sourceVerified: verifyCopy,
                freshStock: isInitialConversion && !legacyUpgrade && !repair && verifiedCurrent is not null,
                confirmedStockBackup: confirmedStockBackup);
        }
        catch (OperationCanceledException failure)
        {
            RecoverCancellation(entry, failure);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<FullSourceInstallationStatus> UninstallAsync(Guid installationId, Action<string> log, CancellationToken ct,
        string? expectedInstallRoot = null)
    {
        EnsureSupported();
        if (_cleanup is not null)
            await _cleanup.ForInstallation(installationId).WaitAsync(ct).ConfigureAwait(false);
        Ksp2InstallEntry entry = Entry(installationId, expectedInstallRoot);
        using FileSystemStream lease = Lock(entry);
        return await UninstallLockedAsync(entry, message => log(message.English), ct);
    }

    private async Task<FullSourceInstallationStatus> UninstallLockedAsync(Ksp2InstallEntry entry, Action<LogMessage> log,
        CancellationToken ct, Func<Task>? beforeRestore = null)
    {
        EnsureMutationAllowed(entry);
        FullSourceInstallationStatus status = ReconcileLocked(entry, ct)
            ?? throw new InvalidDataException("The installation has no full-source catalog.");
        Catalog catalog = ReadCatalog(entry)!;
        bool hasBackup = Exists(_fs.Path.Combine(Root(entry), "uninstall.zip"));
        if (hasBackup && status.ArchiveFailure is { } archiveFailure)
            throw Loc.Message("Install.Backup.RestoreRequiresVerified").ToException(message =>
                new IOException(message, archiveFailure) { Data = { [RECOVERY_GUIDANCE] = true } });
        if (hasBackup && catalog.Archive is null)
            throw Loc.Message("Install.Backup.RestoreRequiresVerified").ToException(message =>
                new InvalidDataException(message) { Data = { [RECOVERY_GUIDANCE] = true } });
        StockBaselineManifest current = Manifest(catalog.Ownership);
        StockBaselineManifest stock = Manifest(catalog.Stock);
        StockBaselineManifest? restored = catalog.Release is not null || !hasBackup
            ? TryVerifyRestoredStock(catalog, current, stock, ct)
            : null;
        string? externalStock = restored is null && !hasBackup ? RequireStockFolder(entry, catalog, ct) : null;
        // Reuse the source verification under this lease. A failed download must leave Omni installed.
        if (beforeRestore is not null)
            await beforeRestore();
        string[]? existingStockPaths = null;
        if (restored is null)
        {
            // A missing older ZIP still belongs to the installed release. A failed restore
            // from a separate folder has its own archive-free rollback and private copy.
            if (CanRetirePayloads && (status.ArchiveFailure is null ||
                (externalStock is not null && catalog.LastResult == InstallTransactionResult.RolledBack &&
                 catalog.LastTransaction is { } last && Read<Operation>(OperationPath(entry, last)).IsExternalStockRestore)))
                RetireCompletedPayloadsLocked(entry, ct, retainDamagedAdditions: true);
            else if (CanRetirePayloads && externalStock is not null)
                RetirePreparingSourcesLocked(entry, catalog, ct);
            catalog = ReadCatalog(entry)!;
            VerifyTree(Root(entry), current, ct);
            existingStockPaths = VerifyCollisions(catalog, current, stock, ct, restoringStock: true);
        }
        EnsureMutationAllowed(entry);
        var stockSettings = hasBackup ? ReadStockBootConfig(catalog.Archive!, stock, log, ct) : [];
        Operation operation = Begin(entry, catalog, restored ?? current, stock, null, log, repair: restored is not null,
            stockArchiveSource: restored is null && hasBackup && CanRetirePayloads,
            fullDirectorySource: externalStock is not null,
            bootConfigSettings: stockSettings, existingStockPaths: existingStockPaths) with
        {
            Archive = hasBackup ? catalog.Archive : null, BackupOmitted = !hasBackup
        };
        Write(OperationPath(entry, operation.TransactionId), operation, "operation-prepare");
        Catalog previousCatalog = catalog;
        catalog = catalog with { Pending = operation.TransactionId };
        Write(HeadPath(entry), catalog, "catalog-pending", previousCatalog);
        try
        {
            StockArchive.CreateDirectory(_fs, StorageRoot(entry));
            if (externalStock is not null)
            {
                log(Loc.Message("Install.Restore.StagingStockFiles"));
                StockArchive.CreateDirectory(_fs, operation.SourceRoot);
                // Only the private copy can be consumed. Pin it during ApplyPrepared's source check.
                CopyTree(externalStock, operation.SourceRoot, stock, ct, verifyCopy: !operation.DirectPublication);
            }
            else if (operation.IsStockRepair || operation.StockArchiveSource)
            {
                log(Loc.Message(operation.IsStockRepair ? "Install.Restore.VerifiedStock" : "Install.Restore.StagingBackupFiles"));
                StockArchive.CreateDirectory(_fs, operation.SourceRoot);
            }
            else
            {
                log(Loc.Message("Install.Restore.StagingOriginalGame"));
                await _archive.RestoreToNewDirectoryAsync(catalog.Archive!.Path, stock, operation.SourceRoot, ct).ConfigureAwait(false);
            }
            return ApplyPrepared(entry, catalog, operation, log, ct,
                verifiedCurrent: operation.DirectPublication ? current : null,
                sourceVerified: externalStock is not null && !operation.DirectPublication);
        }
        catch (OperationCanceledException failure)
        {
            RecoverCancellation(entry, failure);
            throw;
        }
    }

    private FullSourceInstallationStatus ApplyPrepared(Ksp2InstallEntry entry, Catalog catalog, Operation operation,
        Action<LogMessage> log, CancellationToken ct, StockBaselineManifest? verifiedCurrent = null, bool sourceVerified = false,
        bool freshStock = false, bool? confirmedStockBackup = null)
    {
        InstallTransactionPlan plan = BuildPlan(entry, catalog, operation);
        using var pins = plan.UsesDirectPublication ? _engine.SelectPublicationPins(plan) : null;
        using var removalPins = freshStock && CanRetirePayloads && !plan.HasArchive && pins is not null
            ? new InstallTransactionEngine.ReadPins([]) : null;
        if (!sourceVerified)
        {
            using var verify = RecipePerformance.Measure("install-operation-source-verify");
            var source = SourceContract(catalog, operation);
            if (plan.UsesOwnedSourceStaging)
            {
                // The engine verifies each addition before moving it to a work slot or
                // admitting it for direct publication. Only Windows can pin bytes here.
                var files = source.Files.Where(file => !plan.MovesSourceFile(file) ||
                    pins?.Includes(At(plan.SourceRoot, file.Path)) == true);
                source = new StockBaselineManifest(source.BaselineIdentity, source.Provenance, files,
                    source.Directories, source.HasUnixMetadata ? source.UnixDirectoryModes : null);
            }
            VerifyTree(operation.SourceRoot, source, ct,
                new InstallProgressMessage("Verifying the transaction source files", "Install.Progress.VerifyTransactionSource"),
                portableSource: operation.StockArchiveSource || operation.IsStockRepair, publicationPins: pins);
        }
        Operation preparing = ReadOperation(entry, catalog);
        // Archive creation and source staging can outlast the first use check.
        EnsureMutationAllowed(entry);
        operation = operation with { Phase = "ready", PlanDigest = plan.GetDigest() };
        Write(OperationPath(entry, operation.TransactionId), operation, "operation-ready", preparing);
        log(Loc.Message("Install.Apply.ApplyingVerifiedGeneration"));
        InstallTransactionResult result = default;
        DiskSpaceService.Check(_diskSpace, operation.WorkRoot, _engine.EstimateRequiredSpace(plan), "Install.Disk.Install");
        using (RecipePerformance.Measure("install-transaction-total"))
            Boundary("engine-apply", () => result = _engine.Apply(plan, ct,
                text => log(InstallProgressLocalization.KnownMessage(text)), verifiedCurrent,
                verifyStockUndo: catalog.Release is null || operation.Release is null || operation.IsRepair, publicationPins: pins,
                freshStock: freshStock, removalPins: removalPins));
        Operation ready = operation;
        operation = operation with { Phase = "terminal", Result = result };
        Write(OperationPath(entry, operation.TransactionId), operation, "operation-result", ready);
        Catalog published = Publish(entry, catalog, operation, result, confirmedStockBackup);
        log(Loc.Message(CanRetirePayloads ? "Install.Cleanup.CheckingTemporaryFiles" : "Install.Apply.GenerationSaved"));
        using var retirementTiming = RecipePerformance.Measure("install-postcommit-total");
        if (CanRetirePayloads)
        {
            if (_cleanup is not null && operation.Release is not null)
            {
                // The engine just verified the live tree under this lease. Persist authority before returning.
                if (PreparePayloadRetirementLocked(entry, CancellationToken.None, generationJustVerified: true) is { } pending)
                {
                    var progressHold = InstallProgressClock.Current?.Retain();
                    var qosHold = InstallQualityOfService.Retain(_log);
                    var queuedPins = removalPins?.Detach();
                    bool queued = false;
                    try
                    {
                        queued = _cleanup.Enqueue(entry.Id, () =>
                        {
                            using (qosHold)
                            using (progressHold)
                            using (queuedPins)
                                CompletePayloadRetirement(pending, CancellationToken.None, log, removalPins: queuedPins);
                        });
                    }
                    finally
                    {
                        if (!queued)
                        {
                            queuedPins?.Dispose();
                            progressHold?.Dispose();
                            qosHold?.Dispose();
                        }
                    }
                }
            }
            else
            {
                RetireCompletedPayloadsLocked(entry, CancellationToken.None,
                    generationJustVerified: _fs is RealFileSystem && _boundary is null, progress: log,
                    removalPins: removalPins);
            }
        }
        return Status(published, null);
    }

    private Operation Begin(Ksp2InstallEntry entry, Catalog catalog, StockBaselineManifest current,
        StockBaselineManifest target, FullSourceReleaseIdentity? identity, Action<LogMessage> log, bool repair = false,
        bool stockArchiveSource = false, bool fullDirectorySource = false,
        IReadOnlyDictionary<string, string>? bootConfigSettings = null, long archiveBytes = 0, bool stageOnDisk = false,
        string[]? existingStockPaths = null)
    {
        Guid id = Guid.NewGuid();
        if (Exists(SourceRoot(entry, id)) || Exists(WorkRoot(entry, id)) || Exists(OperationPath(entry, id)) ||
            Exists(BackupCandidatePath(entry, id)))
            throw new InvalidDataException("New operation storage conflicts with retained evidence.");
        string storage = StorageRoot(entry);
        _engine.ValidateControlledPath(storage);
        StockArchive.CreateDirectory(_fs, storage);
        // New source and work names are absent canonical GUID siblings. Native identity checks reject
        // aliases and reparse points, so retained sibling metadata needs no ever-growing protected list.
        string[] protectedRoots = _configuration.Config.Ksp2Installs.Where(other => other.Id != entry.Id).Select(ProtectedRoot)
            .Concat(CanRetirePayloads ? [] : _fs.Directory.EnumerateDirectories(storage))
            .Append(CatalogRoot(entry))
            .Order(StringComparer.Ordinal).ToArray();
        if (protectedRoots.Length > 1024)
            throw new IOException("Retained operation storage needs reviewed retirement before another operation.");
        bool nativeWindows = _os.IsWindows() && _engine.IsNativeWindows;
        bool ownedSource = CanRetirePayloads && _fs is RealFileSystem &&
            (identity is not null || (nativeWindows && fullDirectorySource));
        var operation = new Operation(FORMAT_VERSION, id, entry.Id, Root(entry), SourceRoot(entry, id), WorkRoot(entry, id),
            Digest(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(catalog, JSON_OPTIONS)), current.ToJson(), target.ToJson(),
            target.ToJson(), identity, false, false, null, repair, protectedRoots,
            catalog.Archive, null, "preparing", null, ChangedFileStaging: true,
            SparseSourceStaging: identity is not null && CanRetirePayloads && !fullDirectorySource, StockArchiveSource: stockArchiveSource,
            MovedFileUndo: CanRetirePayloads,
            OwnedSourceStaging: ownedSource, DirectPublication: ownedSource && nativeWindows,
            ExistingStockPaths: existingStockPaths,
            // An empty record means the release has none, which differs from a catalog that never recorded them.
            BootConfigSettings: (bootConfigSettings ?? new Dictionary<string, string>())
                .Where(setting => BootConfigFile.IsValidSetting(setting.Key, setting.Value))
                .ToDictionary(setting => setting.Key, setting => setting.Value, StringComparer.Ordinal));
        // The archive may still be in preparation when estimating the plan.
        var estimateArchive = catalog.Archive ?? new StockBaselineFile(_fs.Path.Combine(Root(entry), "uninstall.zip"),
            1, new string('0', 64));
        var plan = BuildPlan(entry, catalog, operation with { Archive = estimateArchive }, current, target);
        long sourceBytes = stageOnDisk || stockArchiveSource ? 0 : SourceContract(catalog, operation).TotalBytes;
        long required = checked(archiveBytes + sourceBytes + _engine.EstimateRequiredSpace(plan));
        DiskSpaceService.Check(_diskSpace, storage, required, "Install.Disk.Install", log);
        return operation;
    }

    private FullSourceInstallationStatus? ReconcileLocked(Ksp2InstallEntry entry, CancellationToken ct = default)
    {
        Catalog? catalog = ReadCatalog(entry);
        if (catalog is null)
            return null;
        if (catalog.Pending is null)
        {
            if (Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")))
                throw new IOException("An active transaction has no pending catalog authority. Evidence retained.");
            catalog = FinishBackupRemoval(entry, catalog);
            ProjectIdentity(entry, catalog);
            return Status(catalog, ArchiveHealth(catalog, ct));
        }
        EnsureMutationAllowed(entry);
        Operation operation = ReadOperation(entry, catalog);
        InstallTransactionResult result;
        Exception? archiveFailure;
        // An earlier build writes ready before it enters the engine. Until the engine leaves its marker or work root,
        // no game file was touched, so such an operation rolls back like one that was still preparing.
        bool legacyReady = catalog.LegacyStored is not null && operation.Phase == "ready";
        if (operation.Phase == "preparing" || legacyReady)
        {
            if (Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")) || Exists(operation.WorkRoot))
                throw catalog.LegacyStored is not null ? LegacyPendingRefusal(entry) : new InvalidDataException(
                    "Engine evidence conflicts with preparation-only catalog authority. Evidence retained.");
            bool legacyBackupIncomplete = catalog.LegacyStored is not null && catalog.ExistingBackup is not null &&
                catalog.Archive is null;
            if (legacyBackupIncomplete)
            {
                StockBaselineFile original = catalog.ExistingBackup!;
                // An old promotion can rewrite its operation journal. Only roll back before any promotion work began.
                if (legacyReady || operation.Archive is not null || Exists(operation.SourceRoot) ||
                    Exists(BackupCandidatePath(entry, operation.TransactionId)) || Exists(PreservedBackupPath(entry, original)) ||
                    _fs.Directory.EnumerateFileSystemEntries(StorageRoot(entry), ".stock-archive-*.tmp").Any())
                    throw LegacyPendingRefusal(entry);
                try
                {
                    RequireBackupPin(original, CancellationToken.None);
                }
                catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    throw LegacyPendingRefusal(entry, failure);
                }
            }
            try
            {
                VerifyTree(Root(entry), Manifest(operation.Current), CancellationToken.None);
            }
            catch (InvalidDataException failure) when (legacyReady || legacyBackupIncomplete)
            {
                throw LegacyPendingRefusal(entry, failure);
            }
            if (!operation.BackupOmitted && catalog.ExistingBackup is not null && !legacyBackupIncomplete)
                operation = CompletePendingBackupPromotion(entry, catalog, operation);
            result = InstallTransactionResult.RolledBack;
            archiveFailure = operation.BackupOmitted && catalog.Archive is null ? null : ArchiveHealth(catalog);
            if (!operation.BackupOmitted && !legacyBackupIncomplete && catalog.Archive is null && Exists(_fs.Path.Combine(Root(entry), "uninstall.zip")))
            {
                try
                {
                    string path = _fs.Path.Combine(Root(entry), "uninstall.zip");
                    _engine.ValidateControlledPath(path);
                    StockBaselineFile verified = Task.Run(() => _archive.VerifyAndPinAsync(path, Manifest(catalog.Stock)))
                        .GetAwaiter().GetResult();
                    operation = operation with { Archive = verified };
                    archiveFailure = null;
                }
                catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    archiveFailure = failure;
                }
            }
        }
        else
        {
            InstallTransactionPlan plan = BuildPlan(entry, catalog, operation);
            bool unmarked = RequiresUnmarkedRecoveryCheck(plan, catalog, operation);
            (result, archiveFailure) = _engine.RecoverWithArchiveHealth(plan, unmarked, ct);
            if (operation.Result is { } recorded && recorded != result)
                throw new InvalidDataException("The recorded result conflicts with verified engine evidence.");
            // An interrupted opt-out restores the old pin. The new plan did not include that ZIP.
            if (result == InstallTransactionResult.RolledBack && operation.BackupOmitted && catalog.Archive is not null)
                archiveFailure = ArchiveHealth(catalog);
        }
        // Even an unhealthy backup must not hide a committed or restored generation. The operation file of an earlier
        // build stays as it was written, since this build cannot rewrite those bytes.
        if (operation.Phase != "preparing" && !legacyReady)
        {
            Operation previousOperation = operation;
            operation = operation with { Phase = "terminal", Result = result };
            Write(OperationPath(entry, operation.TransactionId), operation, "operation-recovered", previousOperation);
        }
        Catalog published = Publish(entry, catalog, operation, result);
        _log.Info($"Reconciled full-source installation {entry.Id}: {result}.");
        if (archiveFailure is not null)
            _log.Error("The original stock backup failed its independent health check.", archiveFailure);
        if (CanRetirePayloads && archiveFailure is null)
            RetireCompletedPayloadsLocked(entry, CancellationToken.None, retainDamagedAdditions: true);
        return Status(published, archiveFailure);
    }

    internal void EnsureGameStopped(string root, bool recheck = false)
    {
        if (_gameProcesses.IsRunning(root))
            throw Loc.Message(recheck ? "Install.Error.GameStartedDuringCheck" : "Install.Error.GameRunningOrUnknown")
                .ToException(message => new IOException(message) { Data = { [RECOVERY_GUIDANCE] = true } });
    }

    private void EnsureMutationAllowed(Ksp2InstallEntry entry, string? parkedRoot = null)
    {
        string root = Root(entry);
        EnsureGameStopped(root);
        _fileLocks.EnsureNoFilesInUse(parkedRoot ?? root, true);
        // Recheck after the file scan, which may retry a transient lock.
        EnsureGameStopped(root, recheck: true);
        Ksp2InstallEntry? configured = _configuration.Config.Ksp2Installs.SingleOrDefault(candidate => candidate.Id == entry.Id);
        if (configured is null)
            throw new InvalidDataException("The installation identity is no longer configured.");
        ValidateExpectedRoot(Root(configured), root);
        CheckMacTransactionStorage(entry, parkedRoot);
    }

    // APFS creates the transaction as a sibling of the game. A folder moved from
    // another group cannot safely receive its files. Check before removing a legacy game.
    private void CheckMacTransactionStorage(Ksp2InstallEntry entry, string? parkedRoot = null)
    {
        if (!_os.IsNativeMacOS() || _fs is not RealFileSystem)
            return;
        string storage = StorageRoot(entry);
        string parent = _fs.Directory.Exists(storage) ? storage : _fs.Path.GetDirectoryName(storage)!;
        if (!StockArchive.CanRenameOnLinux(parkedRoot ?? Root(entry), parent, requireSameGroup: true))
            throw Loc.Message("Install.Error.MacStorageGroup").ToException(message => new InvalidDataException(message));
    }

    private Catalog Publish(Ksp2InstallEntry entry, Catalog catalog, Operation operation, InstallTransactionResult result,
        bool? confirmedStockBackup = null)
    {
        byte[] ownership = catalog.Ownership;
        FullSourceReleaseIdentity? release = catalog.Release;
        StockBaselineManifest target = Manifest(operation.Target);
        var targetDirectories = target.Directories.ToHashSet(StringComparer.Ordinal);
        var retained = catalog.RetainedFiles.ToHashSet(StringComparer.Ordinal);
        if (result == InstallTransactionResult.Committed)
        {
            if (operation.IsStockRepair)
                RequireNoReappearedAdditions(catalog, target);
            ownership = OwnedManifest(target, retained);
            release = operation.Release;
        }
        bool removeBackup = result == InstallTransactionResult.Committed && operation.BackupOmitted;
        var archive = removeBackup ? null : operation.Archive ?? catalog.Archive;
        Catalog published = catalog with
        {
            Ownership = ownership, Release = release,
            ReleaseBootConfig = result == InstallTransactionResult.Committed
                ? (release is null ? null : operation.BootConfigSettings)
                : catalog.ReleaseBootConfig,
            StockBootConfigRestore = result == InstallTransactionResult.Committed
                ? (release is null ? operation.BootConfigSettings : null)
                : catalog.StockBootConfigRestore,
            Archive = archive,
            BackupOmitted = archive is null && (catalog.BackupOmitted || operation.BackupOmitted),
            BackupToRemove = removeBackup ? catalog.Archive : null,
            ExistingBackup = removeBackup ? null : catalog.ExistingBackup,
            RecoverySources = removeBackup ? null : catalog.RecoverySources,
            ReleaseIdentityMigrationPending = result != InstallTransactionResult.Committed && catalog.ReleaseIdentityMigrationPending,
            Pending = null, LastResult = result, LastTransaction = operation.TransactionId, LegacyStored = null,
            UnownedDirectories = result == InstallTransactionResult.Committed
                ? catalog.UnownedDirectories.Concat(Manifest(catalog.Ownership).Directories
                    .Where(path => !targetDirectories.Contains(path) &&
                        _fs.Directory.Exists(At(catalog.InstallRoot, path))))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                : catalog.UnownedDirectories
        };
        // The head still holds the earlier build's bytes when its pending operation was rolled back here.
        Write(HeadPath(entry), published, "catalog-ownership", catalog.LegacyStored ?? catalog);
        published = FinishBackupRemoval(entry, published, confirmedStockBackup);
        ProjectIdentity(entry, published, result == InstallTransactionResult.Committed ? confirmedStockBackup : null);
        return published;
    }

    private void ProjectIdentity(Ksp2InstallEntry entry, Catalog catalog, bool? confirmedStockBackup = null)
    {
        Ksp2InstallEntry? configured = _configuration.Config.Ksp2Installs.SingleOrDefault(candidate => candidate.Id == entry.Id);
        if (configured is null || !string.Equals(configured.ExePath, entry.ExePath,
                _os.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;

        // A rolled-back legacy observation has no published full-source release identity.
        if (catalog.ExistingBackup is not null && catalog.Release is null &&
            catalog.LastResult != InstallTransactionResult.Committed && !catalog.Ownership.SequenceEqual(catalog.Stock))
            return;
        GameVersion? version = null;
        if (catalog.Release is { } release)
        {
            string[] components = release.Version.Split('.');
            version = new GameVersion
            {
                VersionNumber = Version.Parse(string.Join('.', components[..4])),
                BuildNumber = components[4], Channel = release.Channel
            };
        }
        if (confirmedStockBackup is null &&
            ((configured.LastInstalledVersion?.Equals(version) == true && configured.LastInstalledVersion.Channel == version!.Channel) ||
             (version is null && configured.LastInstalledVersion is null)))
            return;
        // Configuration is a UI projection. Its save can fail without revoking the durable catalog result.
        Boundary("identity-projection", () =>
        {
            configured.LastInstalledVersion = version;
            if (confirmedStockBackup is { } keep)
            {
                configured.KeepStockBackup = keep;
                configured.StockBackupChoiceMade = true;
            }
            if (catalog.Release is { } identity)
                configured.ReleaseChannel = identity.Channel;
            _configuration.Save();
        });
    }

    private Exception? ArchiveHealth(Catalog catalog, CancellationToken ct = default)
    {
        if (catalog.Archive is not { } archive)
        {
            // Before the first release and ZIP publication there is no archive to recover.
            if (catalog.BackupOmitted || (catalog.Release is null && catalog.ExistingBackup is null &&
                !Exists(At(catalog.InstallRoot, "uninstall.zip"))))
                return null;
            return new IOException("The complete original stock archive has not yet been published.");
        }
        try
        {
            _engine.ValidateControlledPath(archive.Path);
            bool matched = BackupMatches(archive with { UnixMode = null }, ct);
            _lastArchiveChecks[catalog.InstallationId] = (archive, matched);
            if (!matched)
                throw new InvalidDataException("The immutable original stock archive bytes changed.");
            return null;
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return failure;
        }
    }

    private Dictionary<string, string> ReadStockBootConfig(StockBaselineFile archive, StockBaselineManifest stock,
        Action<LogMessage> log, CancellationToken ct)
    {
        try
        {
            var settings = _archive.ReadArchivedBootConfig(archive.Path, stock, ct);
            if (settings is { Count: <= BootConfigFile.MAX_SETTINGS })
                return settings;
            if (settings is not null)
                log(Loc.Message("Install.Backup.TooManyBootSettings"));
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            log(Loc.Message("Install.Backup.ReadBootSettingsFailed", failure.ToLogMessage()));
        }
        return [];
    }

    private async Task<StockBaselineFile> EnsureArchiveAsync(Ksp2InstallEntry entry, Catalog catalog,
        string? stockSource, FullSourcePreparedTarget target, Action<LogMessage> log, CancellationToken ct)
    {
        // Recovery or initial stock admission checked this pin. Apply reopens and verifies it before any mutation.
        if (catalog.Archive is { } existing)
            return existing;

        if (catalog.ExistingBackup is not null)
            return await PrepareExistingBackupAsync(entry, catalog, ct).ConfigureAwait(false);
        string path = _fs.Path.Combine(Root(entry), "uninstall.zip");
        StockBaselineManifest expected = Manifest(catalog.Stock);
        if (!Exists(path))
        {
            EnsureMutationAllowed(entry);
            if (TryReuseReleasedStockArchive(entry, catalog.Stock, ct) is { } retained)
                return retained;
            string source = stockSource ?? throw MissingStockSource(entry.Id, expected);
            _boundary?.Invoke("archive-create", false);
            StockBaselineFile pin;
            if (target.MayConsumeSource && target.PreparedArchive is { } prepared &&
                _preparation is FullSourcePreparationService production)
            {
                production.ValidatePreparedArchivePath(target.SourceRoot, prepared);
                if (prepared.StockManifestSha256 != Digest(catalog.Stock))
                    throw new InvalidDataException("The prepared recovery ZIP belongs to a different stock manifest.");
                log(Loc.Message("Install.Backup.PublishingPreparedArchive"));
                RequireBackupPin(prepared.Pin, ct);
                _engine.ValidateControlledPath(path);
                ct.ThrowIfCancellationRequested();
                // The pending catalog can verify and adopt the live ZIP if interrupted after the move.
                StockArchive.PublishFile(_fs, prepared.Pin.Path, path, overwrite: false);
                pin = prepared.Pin with { Path = path };
            }
            else
            {
                pin = await _archive.CreateWithPinAsync(source, path, expected, ct,
                    text => log(InstallProgressLocalization.KnownMessage(text)),
                    externalStock: !Overlaps(source, Root(entry)) && string.Equals(source, entry.StockSourceFolder, RootComparison)).ConfigureAwait(false);
            }
            _boundary?.Invoke("archive-create", true);
            log(Loc.Message("Install.Backup.ArchivePublished"));
            // The engine opens and hashes the published archive before its first write.
            return pin;
        }

        _engine.ValidateControlledPath(path);
        return await _archive.VerifyAndPinAsync(path, expected, ct).ConfigureAwait(false);
    }

    private async Task<bool> VerifyStockPreparationAsync(Ksp2InstallEntry entry, FullSourceStockPreparation stock, CancellationToken ct)
    {
        _ = StockBaselineManifest.FromJson(stock.Stock.ToJson());
        _ = StockBaselineManifest.FromJson(stock.CurrentOwned.ToJson());
        ValidatePaths(stock.RetainedUnownedFiles.ToArray());
        ValidatePaths(stock.UnownedDirectories.ToArray(), true);
        bool productionVerified = _preparation.GetType() == typeof(FullSourcePreparationService);
        if (!productionVerified || stock.ExistingArchive is not null)
            VerifyTree(Root(entry), stock.CurrentOwned, ct);
        if (stock.ExistingArchive is { } backup)
        {
            if (!_os.IsWindows() || stock.SourceRoot != "")
                throw new InvalidDataException("Existing-backup preparation requires the Windows archive source path.");
            ValidateArchiveReference(entry, backup);
            if (!productionVerified)
            {
                RequireBackupPin(backup, ct);
                await _archive.VerifyAsync(backup.Path, stock.Stock, ct).ConfigureAwait(false);
            }
            return true;
        }
        bool installedSource = (_os.IsWindows() || (_os.IsNativeUnix() && !stock.Stock.HasUnixMetadata)) &&
                               stock.InstallationId == entry.Id && stock.SourceRoot == Root(entry);
        if (!installedSource)
            ValidateInputRoot(entry, stock.SourceRoot);
        if (!productionVerified)
            VerifyTree(stock.SourceRoot, stock.Stock, ct);
        return false;
    }

    private FullSourceStockPreparation AddStockPermissions(Ksp2InstallEntry entry, FullSourceStockPreparation stock,
        CancellationToken ct)
    {
        if (stock.Stock.HasUnixMetadata)
            return stock;

        var archiveStock = ObserveLinuxStockPermissions(_fs, _engine, stock.Stock, stock.SourceRoot, ct);
        var owned = stock.SourceRoot == Root(entry) && stock.Stock.Files.SequenceEqual(stock.CurrentOwned.Files)
            ? archiveStock
            : ObserveLinuxStockPermissions(_fs, _engine, stock.CurrentOwned, Root(entry), ct);
        return stock with { Stock = archiveStock, CurrentOwned = owned };
    }

    internal static StockBaselineManifest ObserveLinuxStockPermissions(IFileSystem fs, InstallTransactionEngine paths,
        StockBaselineManifest manifest, string root, CancellationToken ct)
    {
        if (manifest.HasUnixMetadata)
            return manifest;
        var listings = new InstallTransactionEngine.StablePathListings();
        int ReadMode(string relative)
        {
            ct.ThrowIfCancellationRequested();
            string path = fs.Path.Combine(root, relative.Replace('/', fs.Path.DirectorySeparatorChar));
            paths.ValidateStableControlledPath(path, listings);
            return StockArchive.ReadUnixPermissions(fs, path)
                ?? throw new InvalidDataException("Linux stock permissions could not be read.");
        }
        return new StockBaselineManifest(manifest.BaselineIdentity, manifest.Provenance,
            manifest.Files.Select(file => file with { UnixMode = ReadMode(file.Path) }), manifest.Directories,
            manifest.Directories.ToDictionary(path => path, ReadMode, StringComparer.Ordinal));
    }

    private StockBaselineManifest WithLinuxInstallPermissions(StockBaselineManifest target, StockBaselineManifest owned,
        string root, IReadOnlyList<string> unownedDirectories, CancellationToken ct)
    {
        const int ownerDirectoryMode = (int)(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const int ownerFileMode = (int)(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var modes = owned.Files.ToDictionary(file => file.Path, file => file.UnixMode, StringComparer.Ordinal);
        var retained = unownedDirectories.ToHashSet(StringComparer.Ordinal);
        int DirectoryMode(string relative)
        {
            if (owned.UnixDirectoryModes.TryGetValue(relative, out int mode))
                return mode;
            if (!retained.Contains(relative))
                return ownerDirectoryMode;

            // The transaction leaves existing player directories such as Redux/Config in place.
            ct.ThrowIfCancellationRequested();
            string path = At(root, relative);
            _engine.ValidateControlledPath(path);
            if (!_fs.Directory.Exists(path))
                return ownerDirectoryMode;
            return StockArchive.ReadUnixPermissions(_fs, path) ?? ownerDirectoryMode;
        }

        return new StockBaselineManifest(target.BaselineIdentity, target.Provenance,
            target.Files.Select(file => file with
            {
                UnixMode = modes.GetValueOrDefault(file.Path) ??
                    (file.Path == Ksp2Install.KSP2_EXE_NAME || Ksp2Install.IsNativeMacExecutable(file.Path)
                        ? ownerDirectoryMode : ownerFileMode)
            }), target.Directories, target.Directories.ToDictionary(path => path, DirectoryMode, StringComparer.Ordinal));
    }

    private void ValidateInputRoot(Ksp2InstallEntry entry, string root)
    {
        _engine.ValidateControlledPath(root);
        if (!_fs.Directory.Exists(root) || Overlaps(root, Root(entry)) || Overlaps(root, StorageRoot(entry)) ||
            Overlaps(root, CatalogRoot(entry)))
            throw new InvalidDataException("Prepared input must be separate from installation, catalog and owned operation storage.");
    }

    private const string MANAGED_FILE_MISMATCH = "ManagedFileMismatch";
    private const string MISMATCH_PATH = "GenerationMismatchPath";
    internal const string RECOVERY_GUIDANCE = "InstallRecoveryGuidance";

    /// <summary>Check whether an installer error already explains how to continue.</summary>
    /// <param name="failure">The installation failure.</param>
    /// <returns>True if the launcher should omit generic reinstallation advice, false otherwise.</returns>
    public static bool HasRecoveryGuidance(Exception failure) =>
        failure.Data[RECOVERY_GUIDANCE] is true || failure.Data["MissingStockSource"] is Guid;

    internal static InvalidDataException ManagedFileMismatch(string message)
    {
        var failure = new InvalidDataException(message);
        failure.Data[MANAGED_FILE_MISMATCH] = true;
        return failure;
    }

    internal static bool IsManagedFileMismatch(Exception failure) => failure.Data[MANAGED_FILE_MISMATCH] is true;

    internal static InvalidDataException DirectoryModeMismatch(string path, int expectedMode) =>
        Loc.Message("Install.Error.DirectoryPermissions", path, Convert.ToString(expectedMode, 8).PadLeft(3, '0'))
            .ToException(message => new InvalidDataException(message) { Data = { [RECOVERY_GUIDANCE] = true } });

    private void VerifyTree(string root, StockBaselineManifest manifest, CancellationToken ct,
        InstallProgressMessage? phase = null, bool managedInstall = false, bool portableSource = false, bool externalStock = false,
        InstallTransactionEngine.ReadPins? publicationPins = null)
    {
        if (_os.IsNativeUnix() && !manifest.HasUnixMetadata && !portableSource)
            throw new InvalidDataException("Linux generation contracts require complete version-two Unix metadata.");
        foreach (string directory in manifest.Directories)
        {
            ct.ThrowIfCancellationRequested();
            string path = At(root, directory);
            _engine.ValidateControlledPath(path);
            if (!_fs.Directory.Exists(path))
                throw Mismatch(directory, $"An expected generation directory is missing: '{directory}'.");
            if (manifest.HasUnixMetadata && !StockArchive.UnixPermissionsMatch(_fs, path, manifest.UnixDirectoryModes[directory], externalStock))
            {
                if (managedInstall)
                    throw DirectoryModeMismatch(path, manifest.UnixDirectoryModes[directory]);
                throw new InvalidDataException($"Generation directory permissions differ from their contract: '{directory}'.");
            }
        }
        VisitManifestFiles(manifest, phase ?? new InstallProgressMessage("Verifying files on disk", "Install.Progress.VerifyDiskFiles"),
            ct, VerifyFile, showByteProgress: true);

        void VerifyFile(int index, InstallTransactionEngine.StablePathListings? listings, FileWorkProgress.WorkItem item)
        {
            StockBaselineFile file = manifest.Files[index];
            string path = At(root, file.Path);
            if (publicationPins?.Includes(path) == true)
            {
                _engine.VerifyAndHold(publicationPins, path, file, listings, ct, directPublication: true, item: item);
                return;
            }
            StockBaselineFile actual;
            try
            {
                actual = ObserveFile(path, file.Path, ct, file.UnixMode, listings, item);
            }
            catch (IOException cause) when (managedInstall && cause is (FileNotFoundException or DirectoryNotFoundException))
            {
                cause.Data[MANAGED_FILE_MISMATCH] = true;
                cause.Data[MISMATCH_PATH] = file.Path;
                throw;
            }
            if (externalStock)
                actual = actual with { UnixMode = file.UnixMode };
            if (actual != file)
                throw Mismatch(file.Path, $"Generation bytes differ from their independently expected contract: '{file.Path}'.");
        }

        InvalidDataException Mismatch(string relative, string message)
        {
            var failure = managedInstall ? ManagedFileMismatch(message) : new InvalidDataException(message);
            failure.Data[MISMATCH_PATH] = relative;
            return failure;
        }
    }

    private static IOException BackupUnavailable(string path, Exception? cause = null) =>
        Loc.Message("Install.Backup.UnavailableOrChanged", path).ToException(message =>
            new IOException(message, cause) { Data = { [RECOVERY_GUIDANCE] = true } });

    internal ManagedInstallBudget PreflightManagedInstall(Guid id, string expectedRoot, FullSourceReleaseIdentity? expectedRelease,
        StockBaselineManifest target, bool repair, CancellationToken ct, bool? confirmedStockBackup = null)
    {
        Ksp2InstallEntry entry = Entry(id, expectedRoot);
        entry.KeepStockBackup = confirmedStockBackup ?? entry.KeepStockBackup;
        using var lease = Lock(entry);
        Catalog catalog = ReadPublished(entry);
        if (catalog.Release != expectedRelease)
            throw Loc.Message("Install.Update.GenerationChanged").ToException(message => new InvalidDataException(message));
        // Detect a missing or truncated backup before downloading. Only explicit repair
        // can replace a missing pin. Apply still verifies the entire archive under lock.
        StockBaselineFile? backup = catalog.Archive;
        if (backup is not null)
        {
            _engine.ValidateControlledPath(backup.Path);
            if (repair && !Exists(backup.Path))
                backup = null;
        }
        bool needsOriginals = catalog.ExistingBackup is null || catalog.Archive is not null;
        if (backup is null && entry.KeepStockBackup && needsOriginals)
        {
            // A previous uninstall can leave the original ZIP beside the game.
            // Apply verifies its full hash and head again before moving it back.
            string released = ReleasedStockArchivePath(entry, catalog.Stock);
            if (Exists(released))
            {
                _engine.ValidateControlledPath(released);
                backup = RequireReleasedStockHead(entry, catalog.Stock).Archive! with { Path = released };
            }
        }
        if (backup is not null)
        {
            var info = _fs.FileInfo.New(backup.Path);
            if (!info.Exists || info.Length != backup.Length)
                throw BackupUnavailable(backup.Path);
        }
        var owned = Manifest(catalog.Ownership);
        bool portable = _os.IsNativeUnix() && !target.HasUnixMetadata;
        if (portable)
            target = WithLinuxInstallPermissions(target, owned, catalog.InstallRoot, catalog.UnownedDirectories, ct);
        VerifyPathCollisions(catalog.InstallRoot, owned, target, catalog.RetainedFiles, catalog.UnownedDirectories,
            ct, fromStock: catalog.Release is null, preflight: true, repair: repair);
        var newBackup = backup is null && entry.KeepStockBackup ? Manifest(catalog.Stock) : null;
        // The initial conversion can still use live stock. Once Redux is installed, ask for
        // its original distribution before spending time on a release we cannot apply.
        string? source = newBackup is not null && catalog.Release is not null && needsOriginals
            ? RequireStockFolder(entry, catalog, ct) : null;
        // A portable release inherits the installed modes. Use the same contract when
        // selecting which files to keep, including permission-only repairs.
        var linuxTarget = portable && _os.IsLinux() && catalog.Release is not null ? target : null;
        return new ManagedInstallBudget(id, owned, newBackup, repair, source, linuxTarget);
    }

    internal void PreflightInitialInstall(Guid id, string expectedRoot, FullSourceStockPreparation stock,
        StockBaselineManifest target, CancellationToken ct)
    {
        Ksp2InstallEntry entry = Entry(id, expectedRoot);
        CheckMacTransactionStorage(entry);
        string root = Root(entry);
        bool portableLinuxRelease = _os.IsNativeUnix() && !target.HasUnixMetadata;
        if (portableLinuxRelease)
            stock = AddStockPermissions(entry, stock, ct);
        string[] unownedDirectories = GetReleasedStockUnownedDirectories(entry, stock);
        if (portableLinuxRelease)
            target = WithLinuxInstallPermissions(target, stock.CurrentOwned, root, unownedDirectories, ct);
        VerifyPathCollisions(root, stock.CurrentOwned, target, stock.RetainedUnownedFiles,
            unownedDirectories, ct, stock.CurrentOwned.BaselineIdentity == stock.Stock.BaselineIdentity, preflight: true);
    }

    private string[]? VerifyCollisions(Catalog catalog, StockBaselineManifest current, StockBaselineManifest target, CancellationToken ct,
        bool fromStock = false, bool restoringStock = false)
    {
        if (_os.IsNativeUnix())
        {
            foreach (string directory in current.Directories.Intersect(target.Directories))
            {
                if (current.UnixDirectoryModes[directory] != target.UnixDirectoryModes[directory])
                    throw new NotSupportedException("Existing Unix directory permission changes require a metadata transaction before preparation.");
            }
        }
        return VerifyPathCollisions(catalog.InstallRoot, current, target, catalog.RetainedFiles, catalog.UnownedDirectories,
            ct, fromStock, restoringStock: restoringStock);
    }

    private string[]? VerifyPathCollisions(string root, StockBaselineManifest current, StockBaselineManifest target,
        IReadOnlyList<string> retainedFiles, IReadOnlyList<string> retainedDirectories, CancellationToken ct, bool fromStock,
        bool preflight = false, bool restoringStock = false, bool repair = false)
    {
        var conflicts = new List<string>();
        var retainedMismatches = new List<string>();
        var blockedDirectories = new HashSet<string>(StringComparer.Ordinal);
        var currentDirectories = current.Directories.ToHashSet(StringComparer.Ordinal);
        var allowedDirectories = retainedDirectories.ToHashSet(StringComparer.Ordinal);
        // Repair can replace damaged files and recreate missing paths. A change of
        // kind could instead destroy a player's folder or file at an owned name.
        if (repair)
        {
            foreach (string directory in current.Directories)
            {
                ct.ThrowIfCancellationRequested();
                string path = At(root, directory);
                if (_fs.File.Exists(path))
                    conflicts.Add(directory);
                else if (target.UnixDirectoryModes.TryGetValue(directory, out int expectedMode) && _fs.Directory.Exists(path))
                {
                    // Repair recreates missing directories but cannot change the permissions
                    // of a surviving folder that might also contain player files.
                    _engine.ValidateControlledPath(path);
                    if (!StockArchive.UnixPermissionsMatch(_fs, path, expectedMode))
                        throw DirectoryModeMismatch(path, expectedMode);
                }
            }
            foreach (var file in current.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (_fs.Directory.Exists(At(root, file.Path)))
                    conflicts.Add(file.Path);
            }
        }
        // Manifest directories are in parent-first order. A file at a directory path blocks its whole subtree.
        foreach (string directory in target.Directories.Where(path => !currentDirectories.Contains(path)))
        {
            ct.ThrowIfCancellationRequested();
            if (HasBlockedParent(directory))
            {
                blockedDirectories.Add(directory);
                continue;
            }
            string path = At(root, directory);
            _engine.ValidateControlledPath(path);
            if (!Exists(path))
                continue;
            if (!_fs.Directory.Exists(path))
                blockedDirectories.Add(directory);
            else if (allowedDirectories.Contains(directory))
                continue;
            conflicts.Add(directory);
        }

        var currentFiles = current.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var retained = retainedFiles.ToHashSet(StringComparer.Ordinal);
        var listings = !preflight && _fs is RealFileSystem ? new InstallTransactionEngine.StablePathListings() : null;
        foreach (StockBaselineFile file in target.Files.Where(file => !currentFiles.Contains(file.Path)))
        {
            ct.ThrowIfCancellationRequested();
            if (HasBlockedParent(file.Path))
                continue;
            string path = At(root, file.Path);
            if (retained.Contains(file.Path))
            {
                if (!_fs.File.Exists(path) || ObserveFile(path, file.Path, ct, file.UnixMode, listings) != file)
                    retainedMismatches.Add(file.Path);
            }
            else
            {
                // The locked apply checks every path again, including names absent during preflight.
                if (preflight && !Exists(path))
                    continue;
                if (listings is null)
                    _engine.ValidateControlledPath(path);
                else
                    _engine.ValidateNewManifestFilePath(path, listings);
                if (Exists(path))
                    conflicts.Add(file.Path);
            }
        }
        string[]? existingStockPaths = restoringStock && conflicts.Count != 0
            ? VerifyExistingStockPaths(root, target, conflicts, ct) : null;
        if (conflicts.Count != 0 || retainedMismatches.Count != 0)
        {
            var messages = new List<LogMessage>();
            if (conflicts.Count != 0 && restoringStock)
                messages.Add(Loc.Message("Install.Restore.StockConflicts", root, FormatPaths(conflicts)));
            else if (conflicts.Count != 0)
            {
                var reason = Loc.Message(fromStock ? "Install.Error.UnexpectedInStock" : "Install.Error.UnexpectedInInstall");
                messages.Add(Loc.Message("Install.Error.UnownedPaths", reason, root, FormatPaths(conflicts)));
            }
            if (retainedMismatches.Count != 0)
                messages.Add(Loc.Message("Install.Error.RetainedFileMismatch", root, FormatPaths(retainedMismatches)));
            var report = new LogMessage(string.Join("\n\n", messages.Select(m => m.English)),
                string.Join("\n\n", messages.Select(m => m.Localized)));
            var failure = report.ToException(message => new InvalidDataException(message));
            failure.Data[RECOVERY_GUIDANCE] = true;
            throw failure;
        }
        return existingStockPaths;

        static string FormatPaths(List<string> paths) => string.Join('\n', paths.Select(path => $"'{path}'"));

        bool HasBlockedParent(string path)
        {
            if (blockedDirectories.Count == 0)
                return false;
            int slash = path.LastIndexOf('/');
            return slash >= 0 && blockedDirectories.Contains(path[..slash]);
        }
    }

    private StockBaselineFile ObserveFile(string path, string relative, CancellationToken ct, int? expectedUnixMode = null,
        InstallTransactionEngine.StablePathListings? listings = null, FileWorkProgress.WorkItem item = default)
    {
        if (listings is null)
            _engine.ValidateControlledPath(path);
        else
            _engine.ValidateStableControlledPath(path, listings);
        using FileSystemStream input = _fs.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(OBSERVATION_BUFFER_BYTES);
        long length = 0;
        try
        {
            int read;
            while ((read = input.Read(buffer.AsSpan(0, OBSERVATION_BUFFER_BYTES))) != 0)
            {
                ct.ThrowIfCancellationRequested();
                length = checked(length + read);
                if (length > 130L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("Observed bytes exceed the operation budget.");
                hash.AppendData(buffer, 0, read);
                item.ReportBytes(length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        int? mode = expectedUnixMode is null ? null : StockArchive.ReadUnixPermissions(_fs, path) ?? expectedUnixMode;
        return new StockBaselineFile(relative, length, Convert.ToHexString(hash.GetHashAndReset()), mode);
    }

    private void VisitManifestFiles(StockBaselineManifest manifest, InstallProgressMessage phase, CancellationToken ct,
        Action<int, InstallTransactionEngine.StablePathListings?, FileWorkProgress.WorkItem> visit, bool showByteProgress = false)
    {
        var listings = _fs is RealFileSystem ? new InstallTransactionEngine.StablePathListings() : null;
        using var files = new FileWorkProgress(phase, manifest.Files.Count, showByteProgress ? manifest.TotalBytes : 0,
            showByteProgress: showByteProgress);
        if (listings is null || manifest.Files.Count < 64)
        {
            for (int index = 0; index < manifest.Files.Count; index++)
                Visit(index);
            return;
        }
        try
        {
            Parallel.For(0, manifest.Files.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, Visit);
        }
        catch (AggregateException failure)
        {
            var failures = failure.Flatten().InnerExceptions;
            var first = failures.FirstOrDefault(error => error is not OperationCanceledException) ?? failures[0];
            ExceptionDispatchInfo.Capture(first).Throw();
        }

        void Visit(int index)
        {
            ct.ThrowIfCancellationRequested();
            using var item = files.BeginFile();
            visit(index, listings, item);
            item.Complete(manifest.Files[index].Length);
        }
    }

    private StockBaselineManifest ObserveOwned(string root, StockBaselineManifest owned, CancellationToken ct)
    {
        if (_os.IsNativeUnix() && !owned.HasUnixMetadata)
            throw new InvalidDataException("Linux generation contracts require complete version-two Unix metadata.");
        var directories = new List<string>();
        foreach (string directory in owned.Directories)
        {
            ct.ThrowIfCancellationRequested();
            string path = At(root, directory);
            _engine.ValidateControlledPath(path);
            if (_fs.Directory.Exists(path))
                directories.Add(directory);
        }
        var observed = new StockBaselineFile?[owned.Files.Count];
        VisitManifestFiles(owned, new InstallProgressMessage("Checking the existing installation", "Install.Progress.VerifyExistingInstallation"),
            ct, (index, listings, _) =>
            {
                StockBaselineFile file = owned.Files[index];
                string path = At(root, file.Path);
                if (Exists(path))
                    observed[index] = ObserveFile(path, file.Path, ct, file.UnixMode, listings);
                else if (listings is not null)
                    _engine.ValidateStableControlledPath(path, listings);
                else
                    _engine.ValidateControlledPath(path);
            });
        return new StockBaselineManifest($"{owned.BaselineIdentity}:repair-observation", "explicit owned-file repair observation",
            observed.OfType<StockBaselineFile>(), directories,
            owned.HasUnixMetadata ? directories.ToDictionary(path => path, path => StockArchive.ReadUnixPermissions(_fs, At(root, path))
                ?? owned.UnixDirectoryModes[path], StringComparer.Ordinal) : null);
    }

    internal static bool HasExactSourceLayout(IFileSystem fs, string root, StockBaselineManifest manifest, CancellationToken ct,
        bool includeBootConfig = false, IReadOnlySet<string>? preservedFolders = null)
    {
        var files = manifest.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        if (includeBootConfig && manifest.DroppedBootConfig is { } boot)
            files.Add(boot.Path);
        var directories = manifest.Directories.ToHashSet(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            foreach (string path in fs.Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                string relative = fs.Path.GetRelativePath(root, path).Replace('\\', '/');
                FileAttributes attributes = fs.File.GetAttributes(path);
                if (preservedFolders?.Contains(relative) == true && (attributes & FileAttributes.Directory) != 0)
                    continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!directories.Remove(relative))
                        return false;
                    pending.Push(path);
                }
                else if (!files.Remove(relative))
                    return false;
            }
        }
        return files.Count == 0 && directories.Count == 0;
    }

    private void ApplySourcePermissions(string source, StockBaselineManifest manifest, CancellationToken ct)
    {
        var listings = new InstallTransactionEngine.StablePathListings();
        void Apply(string relative, int mode)
        {
            ct.ThrowIfCancellationRequested();
            string path = At(source, relative);
            _engine.ValidateStableControlledPath(path, listings);
            if (!StockArchive.UnixPermissionsMatch(_fs, path, mode))
                StockArchive.ApplyUnixPermissions(_fs, path, mode);
        }

        foreach (var (path, mode) in manifest.UnixDirectoryModes)
            Apply(path, mode);
        foreach (var file in manifest.Files)
            Apply(file.Path, file.UnixMode!.Value);
    }

    private void CopyTree(string inputRoot, string destination, StockBaselineManifest manifest, CancellationToken ct,
        bool verifyCopy = true)
    {
        foreach (string directory in manifest.Directories)
        {
            ct.ThrowIfCancellationRequested();
            _engine.ValidateControlledPath(At(destination, directory));
            StockArchive.CreateDirectory(_fs, At(destination, directory));
            if (manifest.HasUnixMetadata)
                StockArchive.ApplyUnixPermissions(_fs, At(destination, directory), manifest.UnixDirectoryModes[directory]);
            StockArchive.FlushLinuxDirectory(_fs, _fs.Path.GetDirectoryName(At(destination, directory))!);
        }
        var buffer = new byte[1024 * 1024];
        foreach (StockBaselineFile file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            string source = At(inputRoot, file.Path);
            string target = At(destination, file.Path);
            _engine.ValidateControlledPath(source);
            _engine.ValidateControlledPath(target);
            using FileSystemStream input = _fs.FileStream.New(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != file.Length)
                throw new InvalidDataException($"Source file '{source}' changed size before staging.");
            using var handle = _os.IsNativeUnix() && _fs is RealFileSystem
                ? _fs.File.OpenHandle(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                : null;
            using FileSystemStream output = handle is null
                ? _fs.FileStream.New(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                : _fs.FileStream.New(handle, FileAccess.Write, 4096, false);
            try
            {
                _boundary?.Invoke("stage-source-open", true);
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                }
                output.Flush(true);
                if (file.UnixMode is not null)
                    StockArchive.ApplyUnixPermissions(_fs, target, file.UnixMode.Value);
                StockArchive.FlushLinuxDirectory(_fs, _fs.Path.GetDirectoryName(target)!);
            }
            catch (Exception failure) when ((handle is not null || _os.IsWindows()) &&
                failure is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                try
                {
                    // Unix allows an open output to be renamed and replaced while the copy is in progress.
                    if (handle is null)
                        output.Dispose();
                    _engine.ValidateControlledPath(target);
                    if (handle is not null)
                        StockArchive.RequireLinuxFileIdentity(handle, target);
                    _fs.File.Delete(target);
                    StockArchive.FlushLinuxDirectory(_fs, _fs.Path.GetDirectoryName(target)!);
                }
                catch (Exception cleanupFailure) when (cleanupFailure is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    failure.Data["PartialSourceCleanupFailure"] = cleanupFailure;
                }
                throw;
            }
        }
        if (verifyCopy)
            VerifyTree(destination, manifest, ct);
    }

    private FullSourceInstallationStatus Status(Catalog catalog, Exception? archiveFailure) =>
        new(catalog.InstallationId, Manifest(catalog.Ownership), catalog.Release, catalog.LastResult, archiveFailure);

    private string At(string root, string path) => _fs.Path.Combine(root, path.Replace('/', _fs.Path.DirectorySeparatorChar));

    private void EnsureSupported()
    {
        if (!_os.IsWindows() && !_os.IsNativeUnix())
            throw new PlatformNotSupportedException("Full-source transactions require a verified Windows, Linux or Apple Silicon macOS native adapter. " +
                "Existing legacy host routes remain supported.");
    }

    private void RecoverCancellation(Ksp2InstallEntry entry, OperationCanceledException failure)
    {
        try
        {
            failure.Data["FullSourceRecovery"] = ReconcileLocked(entry);
        }
        catch (Exception recoveryFailure)
        {
            failure.Data["FullSourceRecoveryFailure"] = recoveryFailure;
        }
    }
}
