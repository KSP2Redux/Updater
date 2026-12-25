using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private const long PREPARATION_RESERVE_BYTES = 512L * 1024 * 1024;

    private static long PrepatchWorkingBytes(StockBaselineManifest prepatch, StockBaselineManifest? original)
    {
        long bytes = Math.Max(prepatch.TotalBytes, original?.TotalBytes ?? 0);
        long entries = Math.Max(prepatch.Files.Count + prepatch.Directories.Count,
            (original?.Files.Count ?? 0) + (original?.Directories.Count ?? 0));
        return checked(bytes + 4096L * (entries + 1));
    }

    private long EstimateArchiveSpace(StockBaselineManifest stock) => _os.IsWindows()
        ? new StockArchive(_fs, _zip, compressEntries: true).EstimateCreationSpace(stock)
        : _archive.EstimateCreationSpace(stock);

    // Before legacy restore we cannot know which stock contract will verify. Check the minimum
    // viable route now, then check the exact transaction after stock admission.
    private void CheckLegacyUpgradeSpace(Guid id, FullSourceReleaseDescriptor descriptor, StockBaselineManifest? prepatch,
        ReleaseRecipeManifest recipe, long restoreGrowth, long legacyZipBytes, long rollbackBytes, bool cached, Action<LogMessage> log, CancellationToken ct)
    {
        var entry = Entry(id);
        string install = InstallRoot(entry);
        string storage = At(_fs.Path.GetDirectoryName(install)!, $".redux-fullsource-{id:N}");
        string stages = At(CacheRoot(), "stages");
        CreateDirectory(stages);
        var baselines = descriptor.Baselines.Select(source => StockBaselineManifest.FromJson(source.Manifest)).ToArray();
        var target = StockBaselineManifest.FromJson(descriptor.TargetManifest);
        long archive = entry.KeepStockBackup && !HasReleasedBackup(storage) ? baselines.Min(EstimateArchiveSpace) : 0;
        long transaction = baselines.Min(source => EstimateTransaction(install, storage, source, target, source));
        long packs = prepatch is null ? baselines.Min(RequiredPackBytes) : RequiredPackBytes(prepatch);
        // The portable Linux path overlays only touched files. Other cold prepatches need a full tree.
        long working = prepatch is not null && (_os.IsWindows() || prepatch.HasUnixMetadata) && !cached
            ? PrepatchWorkingBytes(prepatch, baselines.MaxBy(source => source.TotalBytes)) : 0;
        bool shared = SameVolume(stages, install);
        if (!shared)
            DiskSpaceService.Check(_space, stages, checked(working + target.TotalBytes + packs + PREPARATION_RESERVE_BYTES),
                "Install.Disk.Download", log);
        // Extraction can reclaim the overlay immediately, but the ZIP remains until extraction succeeds.
        long peak = shared ? checked(working + EstimateSharedPeak(stages, install, target.TotalBytes, archive, packs, transaction))
            : checked(archive + target.TotalBytes + transaction);
        long afterRestore = checked(restoreGrowth - legacyZipBytes + peak);
        long required = checked(rollbackBytes + Math.Max(0, Math.Max(restoreGrowth, afterRestore)));
        DiskSpaceService.Check(_space, install, required, "Install.Disk.Install", log);

        long RequiredPackBytes(StockBaselineManifest source) => EstimatePackCacheGrowth(
            ReleaseRecipePipeline.GetRequiredPackIndices(recipe, source).Select(index => recipe.Packs[index]), ct);
    }

    private bool SameVolume(string stages, string install) => _fs is RealFileSystem && _os.IsNativeUnix()
        ? StockArchive.CanRenameOnLinux(stages, install)
        : string.Equals(_fs.Path.GetPathRoot(stages), _fs.Path.GetPathRoot(install), StringComparison.OrdinalIgnoreCase);

    private long EstimateTransaction(string install, string storage, StockBaselineManifest current, StockBaselineManifest target,
        StockBaselineManifest original, IEnumerable<string>? retained = null)
    {
        var estimate = new InstallTransactionPlan(Guid.NewGuid(), install, At(storage, "estimate-source"),
            At(storage, "estimate-work"), current, target, original,
            new StockBaselineFile(At(install, "uninstall.zip"), 1, new string('0', 64)),
            retained, useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: _fs is RealFileSystem);
        return _paths.EstimateRequiredSpace(estimate);
    }

    internal long EstimateSharedPeak(string stages, string install, long staged, long archive, long cacheGrowth, long transaction)
    {
        // Windows retains the packs during application. Unix releases them first. On APFS a
        // different cache group also requires copying into the installation's own storage.
        long applyGrowth = _os.IsWindows() ? cacheGrowth : 0;
        if (_fs is RealFileSystem && _os.IsNativeMacOS() &&
            !StockArchive.CanRenameOnLinux(stages, install, requireSameGroup: true))
            applyGrowth = staged;
        return checked(staged + archive + Math.Max(cacheGrowth + PREPARATION_RESERVE_BYTES, transaction + applyGrowth));
    }

    private bool CheckPreparationSpace(string stages, StockBaselineManifest staged, StockBaselineManifest target,
        long cacheGrowth, FullSourceStockPreparation? stock, FullSourceInstalledBaseline? installed,
        Action<LogMessage>? log, CancellationToken ct)
    {
        long preparation = checked(staged.TotalBytes + cacheGrowth + PREPARATION_RESERVE_BYTES);
        if ((stock?.InstallationId ?? installed?.InstallationId) is not { } id)
        {
            DiskSpaceService.Check(_space, stages, preparation, "Install.Disk.Download", log);
            return false;
        }

        string install = InstallRoot(Entry(id));
        string storage = At(_fs.Path.GetDirectoryName(install)!, $".redux-fullsource-{id:N}");
        bool createArchive = Entry(id).KeepStockBackup && stock is { ExistingArchive: null } && !HasReusableBackup(install, storage, stock, ct);
        long archive = createArchive ? EstimateArchiveSpace(stock!.Stock) : 0;
        var filePaths = target.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        StockBaselineManifest current = stock?.CurrentOwned ?? installed!.Manifest;
        long transaction = EstimateTransaction(install, storage, current, target, stock?.Stock ?? current,
            stock?.RetainedUnownedFiles.Where(filePaths.Contains));
        if (SameVolume(stages, install))
        {
            long peak = EstimateSharedPeak(stages, install, staged.TotalBytes, archive, cacheGrowth, transaction);
            DiskSpaceService.Check(_space, stages, peak, "Install.Disk.Install", log);
        }
        else
        {
            DiskSpaceService.Check(_space, stages, preparation, "Install.Disk.Download", log);
            DiskSpaceService.Check(_space, install, checked(archive + staged.TotalBytes + transaction), "Install.Disk.Install", log);
        }
        return createArchive;
    }

    private bool HasReleasedBackup(string storage) =>
        _fs.Directory.Exists(storage) && _fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Any();

    private bool HasReusableBackup(string install, string storage, FullSourceStockPreparation stock, CancellationToken ct)
    {
        if (!HasReleasedBackup(storage))
            return false;
        var contract = _os.IsNativeUnix()
            ? FullSourceInstallationService.ObserveLinuxStockPermissions(_fs, _paths, stock.Stock, stock.SourceRoot, ct)
            : stock.Stock;
        string file = FullSourceInstallationService.ReleasedStockArchiveName(install, contract.ToJson(), _os.IsWindows());
        return _fs.File.Exists(At(storage, file));
    }
}
