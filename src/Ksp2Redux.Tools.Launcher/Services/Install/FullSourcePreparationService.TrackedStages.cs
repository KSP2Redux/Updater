using System.IO.Abstractions;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Restoration;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private const string STAGE_RECEIPT_SUFFIX = ".stage-v1";
    private const int STAGE_RECEIPT_MAX_BYTES = 48 * 1024 * 1024;
    private static readonly StockArchiveLimits StageReceiptLimits = new();
    private sealed record StageReceipt(byte[] Stage, byte[]? Stock);

    // Keep the verified layout outside the movable tree and hold it open through apply.
    private FileSystemStream OpenStageLease(string stage, StockBaselineManifest manifest, StockBaselineManifest? stock)
    {
        RequireCacheChild(stage, "stages");
        if (_fs.File.Exists(stage) || _fs.Directory.Exists(stage))
            throw new InvalidDataException("The new prepared stage already exists. Evidence retained.");
        string receipt = stage + STAGE_RECEIPT_SUFFIX;
        _paths.ValidateControlledPath(receipt);
        byte[] contract = JsonSerializer.SerializeToUtf8Bytes(new StageReceipt(
            manifest.ToJson(StageReceiptLimits.MaxManifestBytes), stock?.ToJson(StageReceiptLimits.MaxManifestBytes)));
        FileSystemStream lease = _fs.FileStream.New(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            lease.Write(contract);
            lease.Flush(true);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal async Task ReleaseStageAsync(FullSourcePreparedTarget target)
    {
        if (target.StageLease is null)
            return;
        target.StageLease.Dispose();
        await SweepAbandonedStagesAsync();
    }

    internal async Task SweepAbandonedStagesAsync()
    {
        if (!CanRetirePreparationStages || !_fs.Directory.Exists(At(CacheRoot(), "stages")))
            return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var lease = await Task.Run(Lease).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SweepTrackedStages(string cache, CancellationToken ct)
    {
        string stages = At(cache, "stages");
        try
        {
            _paths.ValidateControlledPath(stages);
            if (!_fs.Directory.Exists(stages))
                return;
            foreach (string receipt in _fs.Directory.EnumerateFiles(stages, "*" + STAGE_RECEIPT_SUFFIX))
            {
                ct.ThrowIfCancellationRequested();
                string name = _fs.Path.GetFileName(receipt);
                if (!name.EndsWith(STAGE_RECEIPT_SUFFIX, StringComparison.Ordinal))
                    continue;
                string id = name[..^STAGE_RECEIPT_SUFFIX.Length];
                if (Guid.TryParseExact(id, "N", out Guid parsed) && id == parsed.ToString("N") && parsed != Guid.Empty)
                    TryRetireTrackedStage(At(stages, id), ct);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A later lease retries any stage that could not be enumerated safely.
        }
    }

    private void TryRetireTrackedStage(string stage, CancellationToken ct = default)
    {
        try
        {
            RequireCacheChild(stage, "stages");
            string receipt = stage + STAGE_RECEIPT_SUFFIX;
            _paths.ValidateControlledPath(receipt);
            using (FileSystemStream authority = _fs.FileStream.New(receipt, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (authority.Length <= 0 || authority.Length > STAGE_RECEIPT_MAX_BYTES)
                    return;
                byte[] bytes = new byte[authority.Length];
                authority.ReadExactly(bytes);
                StageReceipt? recorded = JsonSerializer.Deserialize<StageReceipt>(bytes);
                if (recorded?.Stage is null || !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(recorded)))
                    return;
                if (recorded.Stock is not null && !_os.IsWindows())
                    return;
                StockBaselineManifest manifest = ReadStageContract(recorded.Stage);
                _paths.DiscardVerifiedSourceTree(stage, manifest, ct);
                if (recorded.Stock is { } stockBytes)
                    RetireWindowsStageArchive(stage + ".zip", ReadStageContract(stockBytes));
            }
            _paths.ValidateControlledPath(receipt);
            _fs.File.Delete(receipt);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            // Active stages, changed bytes and unfamiliar contents are kept for a future attempt or inspection.
        }
    }

    private static StockBaselineManifest ReadStageContract(byte[] bytes)
    {
        StockBaselineManifest manifest;
        try
        {
            manifest = StockBaselineManifest.FromJson(bytes, StageReceiptLimits);
        }
        catch (Exception error) when (IsInvalidStageContract(error))
        {
            throw new InvalidDataException("The prepared stage receipt is unreadable. Evidence retained.", error);
        }
        if (!bytes.AsSpan().SequenceEqual(manifest.ToJson(StageReceiptLimits.MaxManifestBytes)))
            throw new InvalidDataException("The prepared stage receipt is noncanonical. Evidence retained.");
        return manifest;
    }

    private static bool IsInvalidStageContract(Exception error) =>
        error is ArgumentException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException;

    private void RetireWindowsStageArchive(string path, StockBaselineManifest stock)
    {
        _paths.ValidateControlledPath(path);
        if (_fs.Directory.Exists(path))
            throw new InvalidDataException("The prepared recovery ZIP is a directory. Evidence retained.");
        if (!_fs.File.Exists(path))
            return;
        try
        {
            _archive.VerifyAsync(path, stock, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error) when (IsInvalidStageContract(error))
        {
            throw new InvalidDataException("The prepared recovery ZIP is unreadable. Evidence retained.", error);
        }
        _paths.ValidateControlledPath(path);
        _fs.File.Delete(path);
    }
}
