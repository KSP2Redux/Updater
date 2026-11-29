using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Restoration;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private async Task<(StockBaselineManifest Target, PreparedStockArchive? Archive)> ReconstructWithBackupAsync(
        string stage, long stageBytes, string recipeSource, FullSourceStockPreparation? stock,
        Func<CancellationToken, StockBaselineManifest> reconstruct, Action<bool> reportStart, Action<string>? progress, CancellationToken ct)
    {
        bool overlap = CanBuildBackupAlongsideTarget(stage, stageBytes, recipeSource, stock);
        reportStart(overlap);
        if (!overlap)
            return (await Task.Run(() => reconstruct(ct), ct), null);

        using var timing = RecipePerformance.Measure("install-overlapped-backup-and-reconstruction");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        string archivePath = stage + ".zip";
        _paths.ValidateControlledPath(archivePath);
        var archive = new StockArchive(_fs, _zip, availableSpace: _space.GetAvailableFreeSpace, compressEntries: true);
        var targetTask = Task.Run(() => reconstruct(token), token);
        var archiveTask = Task.Run(async () =>
        {
            StockBaselineFile pin = await archive.CreateWithPinAsync(stock!.SourceRoot, archivePath, stock.Stock, token, progress);
            return new PreparedStockArchive(pin, Digest(stock.Stock.ToJson()));
        }, token);

        try
        {
            Task first = await Task.WhenAny(targetTask, archiveTask);
            if (!first.IsCompletedSuccessfully)
                await stop.CancelAsync();
            if (first == archiveTask && archiveTask.IsCompletedSuccessfully && !targetTask.IsCompleted)
                progress?.Invoke("The stock recovery ZIP is verified. Release reconstruction is still running.");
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
            {
                try { await DiscardPreparedArchiveAsync(stage, archiveTask.Result); }
                catch (Exception cleanupFailure) { failure.Data["PreparedArchiveCleanupFailure"] = cleanupFailure; }
            }
            throw;
        }
    }

    private bool CanBuildBackupAlongsideTarget(string stage, long stageBytes, string recipeSource,
        FullSourceStockPreparation? stock)
    {
        if (!_os.IsWindows() || _fs is not RealFileSystem ||
            stock is not { ExistingArchive: null, InstallationId: { } id, SourceRoot.Length: > 0 } ||
            stock.SourceRoot != InstallRoot(Entry(id)) ||
            !string.Equals(_fs.Path.GetPathRoot(stage), _fs.Path.GetPathRoot(stock.SourceRoot), StringComparison.OrdinalIgnoreCase) ||
            Overlaps(stock.SourceRoot, recipeSource))
            return false;

        // A prior stock handoff may already own a recovery archive. The coordinator handles reuse.
        string parent = _fs.Path.GetDirectoryName(stock.SourceRoot)!;
        if (_fs.Directory.Exists(At(parent, $".redux-fullsource-{id:N}")))
            return false;

        // Reserve both writers' full lengths, including conservative ZIP expansion, headers and reserve.
        long required = checked(stageBytes + stock.Stock.TotalBytes + stock.Stock.TotalBytes / 8 +
                                (128L * 1024 * 1024) + 1024L * stock.Stock.Files.Count);
        return _space.GetAvailableFreeSpace(_fs.Path.GetDirectoryName(stage)!) is { } free && free >= required;
    }

    internal void ValidatePreparedArchivePath(string stage, PreparedStockArchive archive)
    {
        RequireCacheChild(stage, "stages");
        if (archive.Pin.Path != stage + ".zip")
            throw new InvalidDataException("The recovery ZIP is outside its prepared release stage.");
        _paths.ValidateControlledPath(archive.Pin.Path);
    }

    internal async Task DiscardPreparedArchiveAsync(string stage, PreparedStockArchive archive)
    {
        ValidatePreparedArchivePath(stage, archive);
        if (!_fs.File.Exists(archive.Pin.Path))
            return;
        if (await ObserveArchiveAsync(archive.Pin.Path, CancellationToken.None) != archive.Pin)
            throw new InvalidDataException("The unpublished recovery ZIP changed. Evidence retained.");
        _paths.ValidateControlledPath(archive.Pin.Path);
        _fs.File.Delete(archive.Pin.Path);
    }
}
