using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private const string STAGE_RECEIPT_SUFFIX = ".stage-v1";
    private const int STAGE_RECEIPT_MAX_BYTES = 48 * 1024 * 1024;
    private static readonly StockArchiveLimits StageReceiptLimits = new();
    private sealed record StageReceipt(byte[] Stage, byte[]? Stock)
    {
        // Old receipts always describe a stage beside the receipt. Only the launcher cache owns receipts.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Guid? InstallationId { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InstallRoot { get; init; }
    }

    private string StageDirectory(string cacheStages, Guid? owner)
    {
        if (!_os.IsWindows() || owner is not { } id)
            return cacheStages;
        string install = InstallRoot(Entry(id));
        if (SameVolume(cacheStages, install))
            return cacheStages;

        // Keep the movable directory on the destination volume. Never stage inside a game tree.
        string stages = At(_fs.Path.GetDirectoryName(install)!, $".redux-stages-{id:N}");
        _paths.ValidateControlledPath(stages);
        RequireOutsideInstallations(stages);
        return stages;
    }

    // Derive the only permitted sibling from the current configuration, even during crash cleanup.
    private string RequireStage(string stage, Guid? owner = null)
    {
        string cache = At(CacheRoot(), "stages");
        string name = _fs.Path.GetFileName(stage);
        string local = At(cache, name);
        if (stage == local)
        {
            RequireCacheChild(stage, "stages");
            return stage;
        }
        if (_os.IsWindows() && Guid.TryParseExact(name, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == name)
        {
            string? directory = _fs.Path.GetDirectoryName(stage);
            var candidates = _configuration.Config.Ksp2Installs.Where(entry =>
                entry.Id != Guid.Empty && (owner is null || owner == entry.Id) &&
                _fs.Path.GetFileName(directory) == $".redux-stages-{entry.Id:N}").Take(2).ToArray();
            if (candidates.Length == 1 && stage == At(StageDirectory(cache, candidates[0].Id), name))
            {
                _paths.ValidateControlledPath(stage);
                return local;
            }
        }
        throw new InvalidDataException("Prepared stage does not belong to the configured installation.");
    }

    // Keep the verified layout outside the movable tree and hold it open through apply.
    private FileSystemStream OpenStageLease(string stage, StockBaselineManifest manifest, StockBaselineManifest? stock,
        Guid? owner = null)
    {
        string local = RequireStage(stage, owner);
        if (_fs.File.Exists(stage) || _fs.Directory.Exists(stage) ||
            (stock is not null && (_fs.File.Exists(stage + ".zip") || _fs.Directory.Exists(stage + ".zip"))))
            throw new InvalidDataException("The new prepared stage already exists. Evidence retained.");
        string receipt = local + STAGE_RECEIPT_SUFFIX;
        _paths.ValidateControlledPath(receipt);
        byte[] contract = JsonSerializer.SerializeToUtf8Bytes(new StageReceipt(
            manifest.ToJson(StageReceiptLimits.MaxManifestBytes), stock?.ToJson(StageReceiptLimits.MaxManifestBytes))
        {
            InstallationId = local == stage ? null : owner,
            InstallRoot = local == stage ? null : InstallRoot(Entry(owner!.Value))
        });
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
        // Cancellation can skip Apply entirely after a successful preparation.
        target.StockInputs?.Dispose();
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

    private void TryRetireTrackedStage(string local, CancellationToken ct = default)
    {
        try
        {
            RequireCacheChild(local, "stages");
            string receipt = local + STAGE_RECEIPT_SUFFIX;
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
                string stage = local;
                if (recorded.InstallationId is not null || recorded.InstallRoot is not null)
                {
                    if (!_os.IsWindows() || recorded.InstallationId is not { } id || id == Guid.Empty)
                        return;
                    var candidates = _configuration.Config.Ksp2Installs.Where(entry => entry.Id == id).Take(2).ToArray();
                    if (candidates.Length != 1 || InstallRoot(candidates[0]) != recorded.InstallRoot ||
                        !_fs.Directory.Exists(recorded.InstallRoot))
                        return;
                    string directory = StageDirectory(_fs.Path.GetDirectoryName(local)!, id);
                    stage = At(directory, _fs.Path.GetFileName(local));
                    if (stage == local)
                        return;
                    _paths.ValidateControlledPath(stage);
                }
                var stock = recorded.Stock is null ? null : ReadStageContract(recorded.Stock);
                if (_os.IsNativeUnix() && stock is { HasUnixMetadata: false })
                    return;
                StockBaselineManifest manifest = ReadStageContract(recorded.Stage);
                // Either writer may have finished before the other was interrupted.
                bool archiveRetired = stock is null || TryRetireStageArchive(stage + ".zip", stock, ct);
                bool stageRetired = _paths.TryDiscardTrackedStage(stage, manifest, ct);
                if (!archiveRetired || !stageRetired)
                    return;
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
        catch (Exception error) when (IsInvalidManifest(error))
        {
            throw new InvalidDataException("The prepared stage receipt is unreadable. Evidence retained.", error);
        }
        if (!bytes.AsSpan().SequenceEqual(manifest.ToJson(StageReceiptLimits.MaxManifestBytes)))
            throw new InvalidDataException("The prepared stage receipt is noncanonical. Evidence retained.");
        return manifest;
    }

    private static bool IsInvalidManifest(Exception error) =>
        error is ArgumentException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException;

    private bool TryRetireStageArchive(string path, StockBaselineManifest stock, CancellationToken ct)
    {
        using var audit = _paths.TrackCleanup("stage-archive", path);
        try
        {
            _paths.ValidateControlledPath(path);
            if (_fs.Directory.Exists(path))
                return false;
            var archive = _fs.FileInfo.New(path);
            if (!archive.Exists)
            {
                audit.Complete = true;
                return true;
            }
            long length = archive.Length;
            audit.Start();
            bool nativeUnix = _fs is RealFileSystem && _os.IsNativeUnix();
            var original = nativeUnix ? StockArchive.LinuxIdentity(path) : default;
            // Only the current canonical format is written beside a stage. Avoid accepting a
            // legacy archive whose extra boot.config entry is ignored during ordinary restore.
            if (_archive.ReadEmbeddedManifest(path, ct) is not { } embedded || !embedded.AsSpan().SequenceEqual(stock.ToJson()))
                return false;
            if (nativeUnix)
            {
                string parent = _fs.Path.GetDirectoryName(path)!;
                if (_os.IsNativeMacOS())
                    RequireLegacyStageMount(parent, path);
                using var handle = _os.IsNativeMacOS()
                    ? _fs.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None) : null;
                using var input = handle is null ? OpenLegacyStageInput(parent, path)
                    : _fs.FileStream.New(handle, FileAccess.Read, 64 * 1024, false);
                _archive.VerifyAsync(input, stock, ct).GetAwaiter().GetResult();
                if (handle is not null)
                    StockArchive.RequireLinuxFileIdentity(handle, path);
                var current = StockArchive.LinuxIdentity(path);
                if (current.Inode != original.Inode || current.Mount != original.Mount ||
                    current.DeviceMajor != original.DeviceMajor || current.DeviceMinor != original.DeviceMinor)
                    return false;
                _fs.File.Delete(path);
                audit.Removed(length);
                StockArchive.FlushLinuxDirectory(_fs, parent);
                audit.Complete = true;
                return true;
            }
            _archive.VerifyAsync(path, stock, ct).GetAwaiter().GetResult();
            _paths.ValidateControlledPath(path);
            _fs.File.Delete(path);
            audit.Removed(length);
            audit.Complete = true;
            return true;
        }
        catch (Exception error) when (IsArchiveReadFailure(error))
        {
            return false;
        }
    }
}
