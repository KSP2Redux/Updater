using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private const long PREPARATION_RESERVE_BYTES = 512L * 1024 * 1024;

    private long EstimateArchiveSpace(StockBaselineManifest stock) => _os.IsWindows()
        ? new StockArchive(_fs, _zip, compressEntries: true).EstimateCreationSpace(stock)
        : _archive.EstimateCreationSpace(stock);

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
        bool sameVolume = _fs is RealFileSystem && _os.IsNativeUnix()
            ? StockArchive.CanRenameOnLinux(stages, install)
            : string.Equals(_fs.Path.GetPathRoot(stages), _fs.Path.GetPathRoot(install), StringComparison.OrdinalIgnoreCase);
        var filePaths = target.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        StockBaselineManifest current = stock?.CurrentOwned ?? installed!.Manifest;
        var estimate = new InstallTransactionPlan(Guid.NewGuid(), install, At(storage, "estimate-source"),
            At(storage, "estimate-work"), current, target, stock?.Stock ?? current,
            new StockBaselineFile(At(install, "uninstall.zip"), 1, new string('0', 64)),
            stock?.RetainedUnownedFiles.Where(filePaths.Contains), useChangedFileStaging: true,
            useMovedFileUndo: true, useOwnedSourceStaging: _fs is RealFileSystem);
        long transaction = _paths.EstimateRequiredSpace(estimate);
        if (sameVolume)
        {
            // Linux releases the packs before applying the generation. Windows retains them during application.
            long peak = checked(staged.TotalBytes + archive + Math.Max(cacheGrowth + PREPARATION_RESERVE_BYTES,
                transaction + (_os.IsWindows() ? cacheGrowth : 0)));
            DiskSpaceService.Check(_space, stages, peak, "Install.Disk.Install", log);
        }
        else
        {
            DiskSpaceService.Check(_space, stages, preparation, "Install.Disk.Download", log);
            DiskSpaceService.Check(_space, install, checked(archive + staged.TotalBytes + transaction), "Install.Disk.Install", log);
        }
        return createArchive;
    }

    private bool HasReusableBackup(string install, string storage, FullSourceStockPreparation stock, CancellationToken ct)
    {
        if (!_fs.Directory.Exists(storage) || !_fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Any())
            return false;
        var contract = _os.IsNativeUnix()
            ? FullSourceInstallationService.ObserveLinuxStockPermissions(_fs, _paths, stock.Stock, stock.SourceRoot, ct)
            : stock.Stock;
        string file = FullSourceInstallationService.ReleasedStockArchiveName(install, contract.ToJson(), _os.IsWindows());
        return _fs.File.Exists(At(storage, file));
    }
}
