using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

// Space follows the live installation even when the selected recipe reads from a different stock folder.
internal sealed record ManagedInstallBudget(Guid InstallationId, StockBaselineManifest Current,
    StockBaselineManifest? NewBackup = null, bool Repair = false, string? VerifiedBackupSource = null,
    StockBaselineManifest? LinuxTarget = null);

public partial class FullSourcePreparationService
{
    private const long PREPARATION_RESERVE_BYTES = 512L * 1024 * 1024;

    // Budget both sides of each patch while the private input and its output coexist.
    // A legacy install has not yet revealed its storefront, so allow the largest package.
    internal long PrepatchWorkingBytes(FullSourceReleaseDescriptor descriptor, StockBaselineManifest prepatch,
        IEnumerable<StockBaselineManifest> originals, string? distribution = null)
    {
        var lengths = originals.SelectMany(source => source.Files).GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(file => file.Length), StringComparer.OrdinalIgnoreCase);
        var outputs = prepatch.Files.ToDictionary(file => file.Path, file => file.Length, StringComparer.OrdinalIgnoreCase);
        var ignored = FileInformation.IgnoreFiles(_fs);
        return distribution is null ? descriptor.PrepatchResources!.Keys.Max(Estimate) : Estimate(distribution);

        long Estimate(string store)
        {
            long bytes = 0;
            foreach (var operation in ReadPrepatch(descriptor, store).Operations)
            {
                string path = StockBaselineManifest.NormalizePath(operation.FileName.Replace('\\', '/'));
                if (operation.Action == PatchOperation.PatchAction.Remove ||
                    ignored.Contains(path.Replace('/', _fs.Path.DirectorySeparatorChar)))
                    continue;
                long output = outputs.GetValueOrDefault(path);
                long input = operation.Action == PatchOperation.PatchAction.Patch ? lengths.GetValueOrDefault(path, output) : 0;
                bytes = checked(bytes + input + output + 8192);
            }
            return bytes;
        }
    }

    private long EstimateArchiveSpace(StockBaselineManifest stock) => _os.IsWindows()
        ? new StockArchive(_fs, _zip, compressEntries: true).EstimateCreationSpace(stock)
        : _archive.EstimateCreationSpace(stock);

    // Legacy restore checks the minimum viable route before changing any files. A fresh install
    // can show a cold-cache estimate using only the release descriptor, before fetching its recipe.
    private InstallPlan.OmniConversion EstimateConversionSpace(Guid id, FullSourceReleaseDescriptor descriptor,
        StockBaselineManifest? prepatch, CancellationToken ct, ReleaseRecipeManifest? recipe = null,
        long restoreGrowth = 0, long legacyZipBytes = 0, long rollbackBytes = 0, bool cached = false, bool offerChoice = false)
    {
        var entry = Entry(id);
        string install = InstallRoot(entry);
        string storage = At(_fs.Path.GetDirectoryName(install)!, $".redux-fullsource-{id:N}");
        string stages = At(CacheRoot(), "stages");
        CreateDirectory(stages);
        var baselines = descriptor.Baselines.Select(source => StockBaselineManifest.FromJson(source.Manifest)).ToArray();
        var target = StockBaselineManifest.FromJson(descriptor.TargetManifest);
        // A profile can move while its old archive stays beside the previous game.
        // Count a backup until we can match its root and stock contract.
        long archive = entry.KeepStockBackup || offerChoice
            ? EstimateBackupGrowth(install, storage, baselines, legacyZipBytes > 0, ct) : 0;
        long transaction = baselines.Min(source => EstimateTransaction(install, storage, source, target, source));
        long packs = prepatch is null ? baselines.Min(RequiredPackBytes) : RequiredPackBytes(prepatch);
        long working = prepatch is null || cached ? 0
            : prepatch.HasUnixMetadata ? prepatch.TotalBytes : PrepatchWorkingBytes(descriptor, prepatch, baselines);
        bool shared = SameVolume(stages, install);
        bool stageOnGameDrive = !shared && StageDirectory(stages, id) != stages;
        long cacheBytes = 0;
        if (!shared)
        {
            long cachedStage = stageOnGameDrive ? 0 : target.TotalBytes;
            cacheBytes = checked(working + cachedStage + packs + PREPARATION_RESERVE_BYTES);
        }
        // Extraction can reclaim the overlay immediately, but the ZIP remains until extraction succeeds.
        long sharedPeak = shared ? checked(working + EstimateSharedPeak(stages, install, target.TotalBytes, 0, packs, transaction)) : 0;
        return new InstallPlan.OmniConversion(Required(0), Required(archive), cacheBytes, entry.KeepStockBackup);

        long Required(long backupBytes)
        {
            long peak = shared ? checked(sharedPeak + backupBytes)
                : EstimateGamePeak(target.TotalBytes, backupBytes, transaction, stageOnGameDrive);
            long afterRestore = checked(restoreGrowth - legacyZipBytes + peak);
            return checked(rollbackBytes + Math.Max(0, Math.Max(restoreGrowth, afterRestore)));
        }

        long RequiredPackBytes(StockBaselineManifest source) => recipe is null ? descriptor.DownloadBytes
            : EstimatePackCacheGrowth(ReleaseRecipePipeline.GetRequiredPackIndices(recipe, source).Select(index => recipe.Packs[index]), ct);
    }

    private long EstimateBackupGrowth(string install, string storage, StockBaselineManifest[] baselines, bool legacy, CancellationToken ct)
    {
        bool unix = _os.IsNativeUnix();
        var portable = unix && baselines.Any(source => !source.HasUnixMetadata)
            ? RetainedPortableBaselines(install, storage, ct) : null;
        var missing = baselines.Where(source => portable != null && !source.HasUnixMetadata
            ? !portable.Contains(Digest(source.ToJson())) : !HasMatchingBackup(install, storage, source)).ToArray();
        if (missing.Length == 0)
            return 0;
        long maximum = missing.Max(EstimateArchiveSpace);
        if (!legacy || missing.Length == baselines.Length)
            return maximum;

        // A multi-store recipe may list several original games. An exact
        // match on the backed-up executable can rule out the other stores
        // before the overlay is removed. Ambiguous cases keep the allowance.
        using var backup = _fs.File.OpenRead(At(install, "uninstall.zip"));
        using var zip = _zip.NewArchive(backup, ZipArchiveMode.Read, false);
        var exe = zip.Entries.FirstOrDefault(file =>
            file.FullName.Equals(Ksp2Install.KSP2_EXE_NAME, StringComparison.OrdinalIgnoreCase));
        if (exe is null || !baselines.Any(source => source.Files.Any(file =>
                file.Path == Ksp2Install.KSP2_EXE_NAME && file.Length == exe.Length)))
            return maximum;
        using var input = exe.Open();
        string hash = Convert.ToHexString(SHA256.HashData(input));
        bool Matches(StockBaselineManifest source) => source.Files.Any(file =>
            file.Path == Ksp2Install.KSP2_EXE_NAME && file.Length == exe.Length && file.Sha256 == hash);
        return baselines.Any(Matches) && !missing.Any(Matches) ? 0 : maximum;
    }

    // A portable release omits the permissions recorded in a local Unix backup.
    // Match the complete archive name first, then compare its portable contract.
    // HasReusableBackup checks actual restored modes again before staging.
    private HashSet<string> RetainedPortableBaselines(string install, string storage, CancellationToken ct)
    {
        var retained = new HashSet<string>(StringComparer.Ordinal);
        if (!_fs.Directory.Exists(storage))
            return retained;
        _paths.ValidateControlledPath(storage);
        foreach (string path in _fs.Directory.EnumerateFiles(storage, "*-released-stock.zip"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (_archive.ReadEmbeddedManifest(path, ct) is not { } bytes)
                    continue;
                string name = FullSourceInstallationService.ReleasedStockArchiveName(install, bytes, windows: false);
                if (_fs.Path.GetFileName(path) != name)
                    continue;
                var stored = StockBaselineManifest.FromJson(bytes);
                if (stored.HasUnixMetadata && stored.ToJson().AsSpan().SequenceEqual(bytes))
                    retained.Add(Digest(stored.WithoutUnixPermissions().ToJson()));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                JsonException or ArgumentException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
            {
                // An unreadable or unrelated archive cannot lower the required free space.
            }
        }
        return retained;
    }

    private bool SameVolume(string stages, string install) => _fs is RealFileSystem && _os.IsNativeUnix()
        ? StockArchive.CanRenameOnLinux(stages, install)
        : string.Equals(_fs.Path.GetPathRoot(stages), _fs.Path.GetPathRoot(install), StringComparison.OrdinalIgnoreCase);

    internal long EstimateTransaction(string install, string storage, StockBaselineManifest current, StockBaselineManifest target,
        StockBaselineManifest original, IEnumerable<string>? retained = null)
    {
        // Portable targets inherit the current modes at apply. Only changed bytes
        // need new slots. Mode-bearing releases can explicitly change permissions.
        if (_os.IsNativeUnix() && !target.HasUnixMetadata)
            current = current.WithoutUnixPermissions();
        var estimate = new InstallTransactionPlan(Guid.NewGuid(), install, At(storage, "estimate-source"),
            At(storage, "estimate-work"), current, target, original,
            new StockBaselineFile(At(install, "uninstall.zip"), 1, new string('0', 64)),
            retained, useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: _fs is RealFileSystem);
        return _paths.EstimateRequiredSpace(estimate);
    }

    internal long EstimateSharedPeak(string stages, string install, long staged, long archive, long cacheGrowth, long transaction)
    {
        // Release packs are retired after reconstruction. A different APFS group
        // still requires a second stage in the installation's own storage.
        long applyGrowth = 0;
        if (_fs is RealFileSystem && _os.IsNativeMacOS() &&
            !StockArchive.CanRenameOnLinux(stages, install, requireSameGroup: true))
            applyGrowth = staged;
        return checked(staged + archive + Math.Max(cacheGrowth + PREPARATION_RESERVE_BYTES, transaction + applyGrowth));
    }

    private static long EstimateGamePeak(long staged, long archive, long transaction, bool stageOnGameDrive) =>
        checked(staged + Math.Max(archive + transaction, stageOnGameDrive ? PREPARATION_RESERVE_BYTES : 0));

    private bool CheckPreparationSpace(
        string cacheStages, string stages, StockBaselineManifest staged, StockBaselineManifest target,
        long cacheGrowth, FullSourceStockPreparation? stock, ManagedInstallBudget? installed,
        Action<LogMessage>? log, CancellationToken ct)
    {
        long cachedStage = stages == cacheStages ? staged.TotalBytes : 0;
        long preparation = checked(cachedStage + cacheGrowth + PREPARATION_RESERVE_BYTES);
        if ((stock?.InstallationId ?? installed?.InstallationId) is not { } id)
        {
            DiskSpaceService.Check(_space, cacheStages, preparation, "Install.Disk.Download", log);
            if (stages != cacheStages)
                DiskSpaceService.Check(_space, stages, checked(staged.TotalBytes + PREPARATION_RESERVE_BYTES), "Install.Disk.Install", log);
            return false;
        }

        string install = InstallRoot(Entry(id));
        string storage = At(_fs.Path.GetDirectoryName(install)!, $".redux-fullsource-{id:N}");
        bool createArchive = stock is { ExistingArchive: null } && (stock.ConfirmedStockBackup ?? Entry(id).KeepStockBackup) &&
            !HasReusableBackup(install, storage, stock, ct);
        var newBackup = createArchive ? stock!.Stock : installed?.NewBackup;
        long archive = newBackup is null ? 0 : EstimateArchiveSpace(newBackup);
        var filePaths = target.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        StockBaselineManifest current = stock?.CurrentOwned ?? installed!.Current;
        long transaction = EstimateTransaction(install, storage, current, target, stock?.Stock ?? current,
            stock?.RetainedUnownedFiles.Where(filePaths.Contains));
        if (installed is { Repair: true } && (_os.IsWindows() || installed.LinuxTarget is not null))
        {
            // The published contract cannot describe damage. The repair stage contains only
            // files that failed the live comparison. Allow for replacements and their undo.
            long largest = 0;
            foreach (var file in staged.Files)
            {
                var live = _fs.FileInfo.New(At(install, file.Path));
                if (live.Exists)
                    transaction = checked(transaction + live.Length + file.Length);
                largest = Math.Max(largest, file.Length);
            }
            transaction = checked(transaction + largest);
        }
        if (SameVolume(cacheStages, install))
        {
            long peak = EstimateSharedPeak(stages, install, staged.TotalBytes, archive, cacheGrowth, transaction);
            DiskSpaceService.Check(_space, stages, peak, "Install.Disk.Install", log);
            return createArchive;
        }
        long gamePeak = EstimateGamePeak(staged.TotalBytes, archive, transaction, stages != cacheStages);
        DiskSpaceService.Check(_space, cacheStages, preparation, "Install.Disk.Download", log);
        DiskSpaceService.Check(_space, install, gamePeak, "Install.Disk.Install", log);
        return createArchive;
    }

    private bool HasReusableBackup(string install, string storage, FullSourceStockPreparation stock, CancellationToken ct)
    {
        if (!_fs.Directory.Exists(storage) || !_fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Any())
            return false;
        var contract = _os.IsNativeUnix()
            ? FullSourceInstallationService.ObserveLinuxStockPermissions(_fs, _paths, stock.Stock, stock.SourceRoot, ct)
            : stock.Stock;
        return HasMatchingBackup(install, storage, contract);
    }

    private bool HasMatchingBackup(string install, string storage, StockBaselineManifest contract)
    {
        string file = FullSourceInstallationService.ReleasedStockArchiveName(install, contract.ToJson(), _os.IsWindows());
        return _fs.File.Exists(At(storage, file));
    }
}
