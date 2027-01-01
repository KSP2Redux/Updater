using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private async Task<(StockBaselineManifest Target, PreparedStockArchive? Archive)> ReconstructWithBackupAsync(
        string stage, (string SourceRoot, StockBaselineManifest Stock)? backup,
        Func<CancellationToken, Task<StockBaselineManifest>> reconstruct, Action<LogMessage>? progress,
        CancellationToken ct)
    {
        if (backup is not { } source)
            return (await reconstruct(ct), null);

        using var timing = RecipePerformance.Measure("install-overlapped-backup-and-reconstruction");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        string archivePath = stage + ".zip";
        _paths.ValidateControlledPath(archivePath);
        var archive = new StockArchive(_fs, _zip, availableSpace: _space.GetAvailableFreeSpace, compressEntries: _os.IsWindows())
        {
            CleanupLog = _paths.CleanupLog
        };
        var targetTask = reconstruct(token);
        var archiveTask = Task.Run(async () =>
        {
            using var background = InstallProgressClock.EnterBackground();
            StockBaselineFile pin = await archive.CreateWithPinAsync(source.SourceRoot, archivePath, source.Stock, token,
                progress is null ? null : text => progress(InstallProgressLocalization.KnownMessage(text)));
            return new PreparedStockArchive(pin, Digest(source.Stock.ToJson()));
        }, token);

        try
        {
            Task first = await Task.WhenAny(targetTask, archiveTask);
            // Preserve the original failure, including whether a failed download can switch mirrors.
            await first;
            if (first == archiveTask && !targetTask.IsCompleted)
                progress?.Invoke(Loc.Message("Install.Preparation.BackupVerifiedBuildingFiles"));
            await Task.WhenAll(targetTask, archiveTask);
            ct.ThrowIfCancellationRequested();
            return (targetTask.Result, archiveTask.Result);
        }
        catch (Exception failure)
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(targetTask, archiveTask); }
            catch (Exception siblingFailure) when (siblingFailure != failure)
            {
                failure.Data["ConcurrentPreparationFailure"] = siblingFailure;
            }
            catch (Exception) { }
            if (archiveTask.IsCompletedSuccessfully)
                await DiscardFailedArchiveAsync(stage, archiveTask.Result, failure);
            throw;
        }
    }

    private async Task DiscardFailedArchiveAsync(string stage, PreparedStockArchive archive, Exception failure)
    {
        try { await DiscardPreparedArchiveAsync(stage, archive); }
        catch (Exception cleanupFailure) { failure.Data["PreparedArchiveCleanupFailure"] = cleanupFailure; }
    }

    private (string SourceRoot, StockBaselineManifest Stock)? SelectParallelBackup(string stage, long stageBytes,
        string recipeSource, bool hasPrepatchOverlay, FullSourceStockPreparation? stock, CancellationToken ct)
    {
        bool linux = _os.IsNativeUnix();
        if ((!_os.IsWindows() && !linux) || _fs is not RealFileSystem ||
            stock is not { ExistingArchive: null, InstallationId: { } id, SourceRoot.Length: > 0 } ||
            stock.SourceRoot != InstallRoot(Entry(id)))
            return null;
        string stageParent = _fs.Path.GetDirectoryName(stage)!;
        // The overlay and backup both open the original stock tree read-only.
        if (linux
            ? !hasPrepatchOverlay || recipeSource != stock.SourceRoot ||
              !StockArchive.CanRenameOnLinux(stock.SourceRoot, stageParent, requireSameGroup: true)
            : !string.Equals(_fs.Path.GetPathRoot(stage), _fs.Path.GetPathRoot(stock.SourceRoot), StringComparison.OrdinalIgnoreCase) ||
              (hasPrepatchOverlay ? recipeSource != stock.SourceRoot : Overlaps(stock.SourceRoot, recipeSource)))
            return null;

        // Preparation has already excluded installations with a reusable backup.
        long required = checked(stageBytes + EstimateArchiveSpace(stock.Stock));
        if (_space.GetAvailableFreeSpace(stageParent) is not { } free || free < required)
            return null;

        // The cleanup receipt and the ZIP must describe the same observed permissions.
        var contract = linux
            ? FullSourceInstallationService.ObserveLinuxStockPermissions(_fs, _paths, stock.Stock, stock.SourceRoot, ct)
            : stock.Stock;
        return (stock.SourceRoot, contract);
    }

    internal void ValidatePreparedArchivePath(string stage, PreparedStockArchive archive)
    {
        RequireStage(stage);
        if (archive.Pin.Path != stage + ".zip")
            throw new InvalidDataException("The recovery ZIP is outside its prepared release stage.");
        _paths.ValidateControlledPath(archive.Pin.Path);
    }

    internal async Task DiscardPreparedArchiveAsync(string stage, PreparedStockArchive archive)
    {
        using var audit = _paths.TrackCleanup("stage-archive", archive.Pin.Path);
        ValidatePreparedArchivePath(stage, archive);
        if (!_fs.File.Exists(archive.Pin.Path))
        {
            audit.Complete = true;
            return;
        }
        audit.Start();
        if (await ObserveArchiveAsync(archive.Pin.Path, CancellationToken.None) != archive.Pin)
            throw new InvalidDataException("The unpublished recovery ZIP changed. Evidence retained.");
        _paths.ValidateControlledPath(archive.Pin.Path);
        _fs.File.Delete(archive.Pin.Path);
        audit.Removed(archive.Pin.Length);
        audit.Complete = true;
    }
}
