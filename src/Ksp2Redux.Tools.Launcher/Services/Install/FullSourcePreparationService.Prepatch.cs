using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Services;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private const string PREPATCH_STAGE_PREFIX = "prepatch-";

    private Stream OpenVerifiedPrepatch(FullSourceReleaseDescriptor descriptor, string distribution)
    {
        Stream input = InstallPlanService.OpenEmbeddedPrepatch(distribution);
        try
        {
            if (descriptor.PrepatchResources is null || !descriptor.PrepatchResources.TryGetValue(distribution, out string? expected) ||
                !Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The embedded prepatch differs from the release's pinned normalization package.");
            input.Position = 0;
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private PatchManifest ReadPrepatch(FullSourceReleaseDescriptor descriptor, string distribution)
    {
        using Stream input = OpenVerifiedPrepatch(descriptor, distribution);
        return ReadPrepatchManifest(_zip, input);
    }

    private static PatchManifest ReadPrepatchManifest(IZipFileService zip, Stream input)
    {
        using IZipArchive archive = zip.NewArchive(input, ZipArchiveMode.Read, true);
        IZipArchiveEntry metadata = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("The embedded prepatch has no manifest.");
        if (metadata.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("The embedded prepatch metadata exceeds its budget.");
        using Stream stream = metadata.Open();
        PatchManifest manifest = JsonSerializer.Deserialize<PatchManifest>(stream)
            ?? throw new InvalidDataException("The embedded prepatch metadata is empty.");
        if (manifest.Operations.Count > 100000)
            throw new InvalidDataException("The embedded prepatch contains too many operations.");
        return manifest;
    }

    internal static PatchOperation? PrepatchExecutable(IZipFileService zip, Stream package) =>
        ReadPrepatchManifest(zip, package).Operations.FirstOrDefault(op => op.FileName == Ksp2Install.KSP2_EXE_NAME);

    // The original executable identifies the storefront even for publisher-defined baseline names.
    // Every candidate still has to match the complete contract before restore.
    internal static Distribution? OriginalStockDistribution(StockBaselineManifest stock, IZipFileService zip)
    {
        string? hash = stock.Files.FirstOrDefault(file => file.Path == Ksp2Install.KSP2_EXE_NAME)?.Sha256;
        if (hash is null) return null;

        foreach (var storefront in new[] { Distribution.Steam, Distribution.Epic })
        {
            using Stream package = InstallPlanService.OpenEmbeddedPrepatch(storefront.ToString());
            var executable = PrepatchExecutable(zip, package);
            if (executable?.OriginalHash is { Length: 32 } original && hash.Equals(Convert.ToHexString(original), StringComparison.OrdinalIgnoreCase))
                return storefront;
            if (executable?.FinalHash is { Length: 32 } portable && hash.Equals(Convert.ToHexString(portable), StringComparison.OrdinalIgnoreCase))
                return Distribution.Portable;
        }
        return null;
    }

    private List<FullSourceBaselineDefinition> BaselineDefinitions(FullSourceReleaseDescriptor descriptor, Ksp2InstallEntry? selected = null)
    {
        var result = descriptor.Baselines.ToList();
        if (ReleaseManifestValidator.GetPrepatchBaseline(descriptor) is not { } prepatch)
            return result;
        var entries = selected is null ? _configuration.Config.Ksp2Installs.Where(IsSourceProfile).ToArray() : new[] { selected };
        foreach (Ksp2InstallEntry entry in entries)
        {
            string root = InstallRoot(entry);
            string archive = At(root, "uninstall.zip");
            IReadOnlyDictionary<string, long>? lengths = null;
            if (_fs.File.Exists(archive))
            {
                try
                {
                    lengths = _archive.GetCandidateFileLengths(archive);
                }
                catch (Exception error) when (selected is null && IsArchiveReadFailure(error))
                {
                    // Optional length hints from a broken donor must not block a verified stock folder.
                }
            }
            foreach (string distribution in new[] { "Steam", "Epic", "Portable" })
            {
                // A normalized tree alone never authenticates an original portable install.
                if (distribution == "Portable" && _fs.File.Exists(At(root, "prepatched.nodelete")) &&
                    entry.FullSourceBaselineIdentity != OriginalBaselineIdentity(descriptor, distribution))
                    continue;
                var derived = DeriveOriginalBaseline(descriptor, prepatch, distribution, root, lengths);
                if (derived is null)
                    continue;
                var contract = StockBaselineManifest.FromJson(derived.Manifest);
                if (result.Any(existing => SameFiles(StockBaselineManifest.FromJson(existing.Manifest), contract)))
                    continue;
                result.Add(derived);
            }
        }
        return result;
    }

    private static string OriginalBaselineIdentity(FullSourceReleaseDescriptor descriptor, string distribution) =>
        $"redux-original-windows-{distribution.ToLowerInvariant()}-{descriptor.PrepatchManifestSha256!.ToLowerInvariant()}";

    private static bool SameFiles(StockBaselineManifest left, StockBaselineManifest right) =>
        left.Files.SequenceEqual(right.Files) && left.Directories.SequenceEqual(right.Directories);

    private IEnumerable<(string Path, PatchOperation Operation)> PrepatchOperations(
        FullSourceReleaseDescriptor descriptor, string distribution)
    {
        var ignored = FileInformation.IgnoreFiles(_fs);
        foreach (PatchOperation operation in ReadPrepatch(descriptor, distribution).Operations)
        {
            string path = StockBaselineManifest.NormalizePath(operation.FileName.Replace('\\', '/'));
            if (!ignored.Contains(path.Replace('/', _fs.Path.DirectorySeparatorChar)))
                yield return (path, operation);
        }
    }

    private FullSourceBaselineDefinition? DeriveOriginalBaseline(FullSourceReleaseDescriptor descriptor,
        StockBaselineManifest prepatch, string distribution, string root, IReadOnlyDictionary<string, long>? observedLengths)
    {
        var files = prepatch.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var original = descriptor.Baselines.SelectMany(definition => StockBaselineManifest.FromJson(definition.Manifest).Files)
            .GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var (path, operation) in PrepatchOperations(descriptor, distribution))
        {
            if (operation.Action == PatchOperation.PatchAction.Add)
            {
                files.Remove(path);
            }
            else if (operation.Action == PatchOperation.PatchAction.Remove)
            {
                if (original.TryGetValue(path, out var removed))
                {
                    if (removed.Distinct().Count() != 1)
                        throw new InvalidDataException("Original contracts disagree on a removed prepatch file.");
                    files[path] = removed[0];
                }
            }
            else
            {
                if (operation.OriginalHash is not { Length: 32 } || !files.TryGetValue(path, out var final))
                    throw new InvalidDataException("A prepatch operation lacks an independently pinned original file.");
                string hash = Convert.ToHexString(operation.OriginalHash);
                StockBaselineFile? known = original.GetValueOrDefault(path)?.SingleOrDefault(file => file.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase));
                long length;
                if (known is not null)
                    length = known.Length;
                else if (final.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    length = final.Length;
                else if (observedLengths is not null && observedLengths.TryGetValue(path, out long archived))
                    length = archived;
                else if (TryOriginalFileLength(At(root, path)) is { } observed)
                    length = observed;
                else
                    return null;
                // Length observations are never authority. Each input must match the pinned
                // original hash, including when selected for a private overlay.
                files[path] = final with { Length = length, Sha256 = hash };
            }
        }
        var stock = new StockBaselineManifest(OriginalBaselineIdentity(descriptor, distribution),
            $"Original Windows {distribution} bytes derived from pinned prepatch {descriptor.PrepatchManifestSha256}",
            files.Values, prepatch.Directories);
        return new FullSourceBaselineDefinition(stock.ToJson(), []);
    }

    private long? TryOriginalFileLength(string path)
    {
        try
        {
            _paths.ValidateControlledPath(path);
            return _fs.File.Exists(path) ? _fs.FileInfo.New(path).Length : null;
        }
        catch (Exception failure) when (IsUnavailableStockSource(failure))
        {
            // A linked or unavailable file cannot supply a length hint for this distribution.
            return null;
        }
    }

    internal async Task<bool> CanReusePrepatchAsync(StockBaselineManifest prepatch, StockBaselineManifest inputs,
        Action<LogMessage>? log, CancellationToken ct)
    {
        string final = BaselineRoot(prepatch);
        if (await AdoptSupersededBaselineAsync(prepatch, prepatch, final, ct))
        {
            PruneSupersededBaselines(prepatch);
            return true;
        }
        string? mismatch = null;
        if (await TreeMatchesAsync(final, inputs, ct, mismatchPath: path => mismatch = path))
        {
            if (SupersededBaselines(prepatch).Count != 0 && await TreeMatchesAsync(final, prepatch, ct))
                PruneSupersededBaselines(prepatch);
            return true;
        }
        if (mismatch is not null)
            log?.Invoke(Loc.Message("Install.PrepatchMismatch", mismatch));
        return false;
    }

    // Only displace an invalid baseline after its replacement has passed full verification.
    internal async Task PublishPrepatchAsync(string staging, StockBaselineManifest prepatch, Action<LogMessage>? log,
        CancellationToken ct)
    {
        bool verified;
        using (RecipePerformance.Measure("install-prepatch-verify"))
            verified = await TreeMatchesAsync(staging, prepatch, ct);
        if (!verified)
            throw new InvalidDataException("The applied prepatch does not match the release's pinned common baseline.");
        ct.ThrowIfCancellationRequested();
        string final = BaselineRoot(prepatch);
        CreateDirectory(_fs.Path.GetDirectoryName(final)!);
        RequireCacheChild(final, "baselines");
        _paths.ValidateControlledPath(staging);
        if (!_fs.Directory.Exists(final))
        {
            _fs.Directory.Move(staging, final);
            return;
        }

        string cache = CacheRoot();
        string previous = At(cache, $"{PREPATCH_STAGE_PREFIX}{Guid.NewGuid():N}");
        _paths.ValidateControlledPath(previous);
        _fs.Directory.Move(final, previous);
        try
        {
            _fs.Directory.Move(staging, final);
        }
        catch
        {
            _fs.Directory.Move(previous, final);
            throw;
        }
        if (!TryDiscardPrepatchCopy(cache, previous, prepatch, CancellationToken.None))
            log?.Invoke(Loc.Message("Install.PrepatchPreserved", previous));
    }

    private async Task<RecipeSource> PreparePrepatchSourceAsync(AuthorityRelease release,
        StockBaselineManifest prepatch, ReleaseRecipeManifest recipe, FullSourceTargetRetention? retention,
        FullSourceStockPreparation? stockPreparation, CancellationToken ct, Action<LogMessage>? reportPreparation,
        Guid? installationId, bool ownStage, ManagedInstallBudget? budget, RecipeSource? admitted)
    {
        using var timing = RecipePerformance.Measure("install-prepatch-total");
        var descriptor = release.Descriptor;
        if (_os.IsWindows())
            await Task.Run(() => DiscardVerifiedPrepatchCopies(prepatch, ct), ct);
        string final = BaselineRoot(prepatch);
        var inputs = ReleaseRecipePipeline.GetRecipeInputContract(recipe, prepatch, retention?.Paths);
        if (await CanReusePrepatchAsync(prepatch, inputs, reportPreparation, ct))
            return new RecipeSource(prepatch, final, Projected: true);
        string cache = CacheRoot();
        string staging = At(cache, $"{PREPATCH_STAGE_PREFIX}{Guid.NewGuid():N}");
        if (_os.IsNativeUnix() && admitted is { Projected: false } retry && !prepatch.HasUnixMetadata)
        {
            // The retry just verified live bytes and permissions. Compare only the byte contract
            // to the portable release. Partial ownership still needs an independent stock source.
            var live = new RecipeSource(retry.Contract.WithoutUnixPermissions(), retry.Root);
            if (MatchPrepatchDistribution(descriptor, prepatch, live) is { } store)
            {
                var prepared = await PrepareTouchedPrepatchAsync(descriptor, prepatch, live, store, staging, ct, reportPreparation);
                return prepared with { VerifiedLive = retry.VerifiedLive };
            }
            admitted = null;
        }
        string? distribution = null;
        Action? discardWorkingCopy = null;
        bool selectedFolderChecked = false;
        if (_os.IsNativeUnix() && stockPreparation is null)
        {
            var profiles = _configuration.Config.Ksp2Installs;
            (distribution, discardWorkingCopy) = await RestorePrepatchArchiveAsync(descriptor, prepatch, staging,
                profiles.Where(entry => entry.Id == installationId), ct, reportPreparation);
            // A repair can read just its inputs from the selected folder. Such a folder is
            // never eligible for a complete working copy, backup or stock restoration.
            if (distribution is null && _os.IsLinux() && !prepatch.HasUnixMetadata)
            {
                var paths = ownStage && retention is not null && budget is { Repair: true, LinuxTarget: not null }
                    ? PrepatchInputPaths(descriptor, inputs) : null;
                var selected = await TrySelectedOriginalAsync(descriptor, prepatch, installationId, paths, ct);
                selectedFolderChecked = true;
                if (selected is not null && CanOverlayLinuxDonor(selected, installationId, cache) &&
                    MatchPrepatchDistribution(descriptor, prepatch, selected) is { } store)
                    return await PrepareTouchedPrepatchAsync(descriptor, prepatch, selected, store, staging, ct, reportPreparation);
                admitted = selected is { Projected: false } ? selected : null;
            }
            if (distribution is null)
                (distribution, discardWorkingCopy) = await RestorePrepatchArchiveAsync(descriptor, prepatch, staging,
                    profiles.Where(entry => entry.Id != installationId), ct, reportPreparation);
        }
        RecipeSource? original = null;
        string? backup = null;
        if (distribution is null)
        {
            if (stockPreparation is { ExistingArchive: null, SourceRoot.Length: > 0 })
                admitted = new RecipeSource(stockPreparation.Stock, stockPreparation.SourceRoot);
            (original, distribution) = await SelectPrepatchOriginalAsync(descriptor, prepatch, admitted, ct,
                reportPreparation, installationId, inputs, selectedFolderChecked, release.ConfirmedStockBackup);
            if (_os.IsWindows())
            {
                // Recheck against the selected storefront and exact original files.
                var target = StockBaselineManifest.FromJson(descriptor.TargetManifest);
                var staged = retention is null ? target : ReleaseRecipePipeline.RetainedStageContract(target, retention.Paths);
                var packs = ReleaseRecipePipeline.GetRequiredPackIndices(recipe, prepatch, retention?.Paths);
                long growth = EstimatePackCacheGrowth(packs.Select(index => recipe.Packs[index]), ct);
                string stages = At(cache, "stages");
                CreateDirectory(stages);
                CheckPreparationSpace(stages, StageDirectory(stages, ownStage ? installationId : null), staged, target,
                    checked(growth + PrepatchWorkingBytes(descriptor, prepatch, [original.Contract], distribution)),
                    stockPreparation, budget, reportPreparation, ct);
            }
            if (!prepatch.HasUnixMetadata && (_os.IsWindows() ||
                _os.IsNativeUnix() && stockPreparation is { ExistingArchive: null } && original.Root == stockPreparation.SourceRoot ||
                stockPreparation is null && CanOverlayLinuxDonor(original, installationId, cache)))
                return await PrepareTouchedPrepatchAsync(descriptor, prepatch, original, distribution, staging, ct, reportPreparation);
            if (_os.IsWindows())
                await Task.Run(() => DiscardVerifiedPrepatchCopies(original.Contract, ct), ct);
            (backup, discardWorkingCopy) = await PreparePrepatchWorkingCopyAsync(original, staging, ct, reportPreparation, prepatch);
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            await ApplyVerifiedPrepatchAsync(descriptor, distribution, staging, reportPreparation);
            ct.ThrowIfCancellationRequested();
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.VerifyingPrepatch"));
            await PublishPrepatchAsync(staging, prepatch, reportPreparation, ct);
        }
        catch (Exception failure)
        {
            DiscardFailedWorkingCopy(discardWorkingCopy, staging, failure);
            throw;
        }
        if (backup is not null && original is not null)
            PruneSupersededBackups(original.Contract, backup);
        PruneSupersededBaselines(prepatch);
        return new RecipeSource(prepatch, final, Projected: true);
    }

    private bool CanOverlayLinuxDonor(RecipeSource original, Guid? installationId, string cache)
    {
        if (!_os.IsLinux() || original.Contract.HasUnixMetadata ||
            installationId is not { } id || Entry(id) is not { SelectedStockSourceFolder: { } folder } profile)
            return false;

        // Read the selected donor in place only when preparation and apply cannot write
        // there. The recipe still checks its inputs before and after use.
        string install = InstallRoot(profile);
        string storage = At(_fs.Path.GetDirectoryName(install)!, $".redux-fullsource-{id:N}");
        string catalog = At(_configuration.GetLocalStorageDirectory(), $"full-source-v1/{id:N}");
        return original.Root == ResolveStockSourceFolder(_fs, folder, install) &&
            !Overlaps(original.Root, cache) && !Overlaps(original.Root, storage) && !Overlaps(original.Root, catalog);
    }

    /// <summary>Discard abandoned Windows prepatch working copies under the preparation lease.</summary>
    internal void DiscardVerifiedPrepatchCopies(StockBaselineManifest contract, CancellationToken ct)
    {
        if (!_os.IsWindows())
            return;
        try
        {
            string cache = CacheRoot();
            foreach (string path in _fs.Directory.EnumerateDirectories(cache, PREPATCH_STAGE_PREFIX + "*").ToArray())
            {
                ct.ThrowIfCancellationRequested();
                TryDiscardPrepatchCopy(cache, path, contract, ct);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // An unavailable cache must not prevent preparation from reporting its own result.
        }
    }

    private bool IsPrepatchStage(string cache, string path)
    {
        string name = _fs.Path.GetFileName(path);
        return _fs.Path.GetDirectoryName(path) == cache && name.StartsWith(PREPATCH_STAGE_PREFIX, StringComparison.Ordinal) &&
            Guid.TryParseExact(name.AsSpan(PREPATCH_STAGE_PREFIX.Length), "N", out Guid id) && id != Guid.Empty &&
            name == $"{PREPATCH_STAGE_PREFIX}{id:N}";
    }

    private Action? BindPrepatchCleanup(string staging, StockBaselineManifest original, StockBaselineManifest? prepatch)
    {
        if (!IsPrepatchStage(CacheRoot(), staging))
            return null;
        var cleanup = _paths.BindWorkingCopyCleanup(staging);
        return () =>
        {
            if (!IsPrepatchStage(CacheRoot(), staging)) return;
            // The embedded patch can have added or removed files before it stopped.
            var layout = new StockBaselineManifest(original.BaselineIdentity, original.Provenance,
                original.Files.UnionBy(prepatch?.Files ?? [], file => file.Path).Select(file => file with { UnixMode = null }),
                original.Directories.Union(prepatch?.Directories ?? []));
            cleanup(layout);
        };
    }

    private static void DiscardFailedWorkingCopy(Action? discard, string staging, Exception failure)
    {
        try
        {
            discard?.Invoke();
        }
        catch (Exception cleanupFailure) when (cleanupFailure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            failure.Data["PrepatchCleanupFailure"] = cleanupFailure;
            failure.Data["PrepatchStagingPath"] = staging;
        }
    }

    private bool TryDiscardPrepatchCopy(string cache, string path, StockBaselineManifest contract, CancellationToken ct)
    {
        if (!IsPrepatchStage(cache, path))
            return false;
        try
        {
            if (_fs.Directory.Exists(path))
                _paths.DiscardVerifiedSourceTree(path, contract, ct);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Existing entries must match one independently verified contract in full before cleanup.
            return false;
        }
    }

    private async Task<RecipeSource> PrepareTouchedPrepatchAsync(FullSourceReleaseDescriptor descriptor,
        StockBaselineManifest prepatch, RecipeSource original, string distribution, string staging,
        CancellationToken ct, Action<LogMessage>? reportPreparation)
    {
        var operations = PrepatchOperations(descriptor, distribution).ToArray();
        var originalFiles = original.Contract.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var touched = operations.Where(item => item.Operation.Action != PatchOperation.PatchAction.Remove)
            .Select(operation => operation.Path).ToHashSet(StringComparer.Ordinal);
        var patched = new StockBaselineManifest(prepatch.BaselineIdentity, prepatch.Provenance,
            prepatch.Files.Where(file => touched.Contains(file.Path)));
        if (prepatch.Files.Any(file => !touched.Contains(file.Path) && originalFiles.GetValueOrDefault(file.Path) != file))
            throw new InvalidDataException("The untouched prepatch files do not match the publisher's stock contract.");
        var inputs = operations.Where(item => item.Operation.Action == PatchOperation.PatchAction.Patch)
            .Select(operation => originalFiles[operation.Path]).ToArray();
        EnsureSpace(CacheRoot(), checked(inputs.Sum(file => file.Length) + patched.TotalBytes));
        CreateDirectory(staging);
        try
        {
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.PreparingPrepatchInputs", inputs.Length));
            foreach (var file in inputs)
            {
                string output = At(staging, file.Path);
                CreateDirectory(_fs.Path.GetDirectoryName(output)!);
                await CopyFileAsync(At(original.Root, file.Path), output, file, ct);
            }
            await ApplyVerifiedPrepatchAsync(descriptor, distribution, staging, reportPreparation);
            if (!await TreeMatchesAsync(staging, patched, ct))
                throw new InvalidDataException("The patched files differ from the pinned common baseline.");
            reportPreparation?.Invoke(Loc.Message(patched.Files.Count == 1
                ? "Install.Preparation.CheckedOnePrepatchFile" : "Install.Preparation.CheckedPrepatchFiles", patched.Files.Count));
            return new RecipeSource(prepatch, original.Root, Projected: true)
            {
                Overlay = new ReleaseRecipeSourceOverlay(staging, patched.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal)),
                CachedOriginal = original.Root == BaselineRoot(original.Contract) ? original.Contract : null
            };
        }
        catch
        {
            if (!TryDiscardPrepatchCopy(CacheRoot(), staging, patched, CancellationToken.None))
            {
                var unpatched = new StockBaselineManifest(original.Contract.BaselineIdentity, original.Contract.Provenance, inputs);
                TryDiscardPrepatchCopy(CacheRoot(), staging, unpatched, CancellationToken.None);
            }
            throw;
        }
    }

    private async Task ApplyVerifiedPrepatchAsync(FullSourceReleaseDescriptor descriptor, string distribution,
        string staging, Action<LogMessage>? reportPreparation)
    {
        reportPreparation?.Invoke(Loc.Message("Install.ApplyingPrepatch"));
        using var timing = RecipePerformance.Measure("install-prepatch-apply");
        using Stream input = OpenVerifiedPrepatch(descriptor, distribution);
        using var patch = new Ksp2Patch(_fs, _zip.NewArchive(input, ZipArchiveMode.Read, true));
        await patch.AsyncApply(SystemEnvironmentProvider.Instance, staging,
            error: message => throw new InvalidDataException(message));
    }

    private static bool IsArchiveReadFailure(Exception error) =>
        error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException || IsInvalidManifest(error);

    private async Task<bool> TryRestoreLinuxDonorAsync(string archive, StockBaselineManifest stock, string staging, CancellationToken ct)
    {
        try
        {
            await _archive.RestoreToNewDirectoryAsync(archive, stock, staging, ct);
            return true;
        }
        catch (Exception failure) when (failure is InvalidDataException or EndOfStreamException &&
                                        !failure.Data.Contains("StockArchiveCleanupFailure"))
        {
            // Restore publishes only after verifying every file. A bad ZIP leaves the destination
            // absent. Cancellation, write failures and incomplete cleanup must still stop repair.
            return false;
        }
    }

    private async Task<(string? Distribution, Action? Discard)> RestorePrepatchArchiveAsync(FullSourceReleaseDescriptor descriptor,
        StockBaselineManifest prepatch, string staging, IEnumerable<Ksp2InstallEntry> candidates, CancellationToken ct,
        Action<LogMessage>? reportPreparation)
    {
        foreach (var entry in candidates.Where(IsSourceProfile))
        {
            ct.ThrowIfCancellationRequested();
            string archive;
            StockBaselineManifest? stored;
            List<FullSourceBaselineDefinition> definitions;
            try
            {
                archive = At(InstallRoot(entry), "uninstall.zip");
                _paths.ValidateControlledPath(archive);
                if (!_fs.File.Exists(archive))
                    continue;
                var bytes = _archive.ReadEmbeddedManifest(archive, ct);
                stored = bytes is null ? null : StockBaselineManifest.FromJson(bytes);
                if (stored is not { HasUnixMetadata: true })
                    continue;
                definitions = BaselineDefinitions(descriptor, entry);
            }
            catch (Exception error) when (IsArchiveReadFailure(error))
            {
                continue;
            }
            var storedFiles = stored.Files.Select(file => file with { UnixMode = null }).ToArray();
            foreach (var definition in definitions)
            {
                var original = StockBaselineManifest.FromJson(definition.Manifest);
                if (!original.Files.SequenceEqual(storedFiles) || !original.Directories.SequenceEqual(stored.Directories) ||
                    MatchPrepatchDistribution(descriptor, prepatch, new RecipeSource(original, staging)) is not { } distribution)
                    continue;
                reportPreparation?.Invoke(Loc.Message("Install.Preparation.RestoringPrepatchCopy"));
                if (await TryRestoreLinuxDonorAsync(archive, stored, staging, ct))
                    return (distribution, BindPrepatchCleanup(staging, original, prepatch));
                break;
            }
        }
        return default;
    }

    /// <summary>Select verified original inputs and their matching embedded prepatch.</summary>
    /// <param name="descriptor">The authenticated release descriptor.</param>
    /// <param name="prepatch">The complete normalized stock contract.</param>
    /// <param name="admitted">Stock verified for the current install or retry, if available.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="reportPreparation">Optional stock cache status messages.</param>
    /// <param name="installationId">The installation requesting stock inputs.</param>
    /// <param name="recipeInputs">Required normalized files when preparing a Windows release.</param>
    /// <param name="selectedFolderChecked">True if the selected folder was already checked before trying other archives.</param>
    /// <param name="confirmedStockBackup">The choice for this installation, or null to use the saved setting.</param>
    /// <returns>The complete storefront contract and source, marked as projected if only the overlay inputs were verified.</returns>
    internal async Task<(RecipeSource Source, string Distribution)> SelectPrepatchOriginalAsync(
        FullSourceReleaseDescriptor descriptor, StockBaselineManifest prepatch, RecipeSource? admitted,
        CancellationToken ct, Action<LogMessage>? reportPreparation = null, Guid? installationId = null,
        StockBaselineManifest? recipeInputs = null, bool selectedFolderChecked = false, bool? confirmedStockBackup = null)
    {
        using var timing = RecipePerformance.Measure("install-prepatch-original-source");
        ct.ThrowIfCancellationRequested();
        if (admitted is { Projected: false } && MatchPrepatchDistribution(descriptor, prepatch, admitted) is { } admittedDistribution)
            return (admitted, admittedDistribution);

        var paths = _os.IsWindows() && !prepatch.HasUnixMetadata && recipeInputs is not null
            ? PrepatchInputPaths(descriptor, recipeInputs) : null;
        RecipeSource? original = selectedFolderChecked ? null
            : await TrySelectedOriginalAsync(descriptor, prepatch, installationId, paths, ct);
        if (original is null)
        {
            var definitions = BaselineDefinitions(descriptor);
            original = paths is null
                ? await SelectBaselineAsync(definitions, ct, reportPreparation: reportPreparation, installationId: installationId,
                    confirmedStockBackup: confirmedStockBackup)
                : await SelectVerifiedBaselineAsync(definitions, ct, null, null, reportPreparation, installationId, paths, confirmedStockBackup);
        }
        string distribution = MatchPrepatchDistribution(descriptor, prepatch, original)
            ?? throw new InvalidDataException("No pinned storefront prepatch matches the verified original stock contract.");
        return (original, distribution);
    }

    private HashSet<string> PrepatchInputPaths(FullSourceReleaseDescriptor descriptor, StockBaselineManifest recipeInputs)
    {
        var paths = recipeInputs.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The executable identifies the storefront even if the recipe retains it.
        paths.Add(Ksp2Install.KSP2_EXE_NAME);
        foreach (string store in descriptor.PrepatchResources!.Keys)
        {
            foreach (var (path, operation) in PrepatchOperations(descriptor, store))
            {
                if (operation.Action == PatchOperation.PatchAction.Patch)
                    paths.Add(path);
            }
        }
        return paths;
    }

    private async Task<RecipeSource?> TrySelectedOriginalAsync(FullSourceReleaseDescriptor descriptor,
        StockBaselineManifest prepatch, Guid? installationId, IReadOnlySet<string>? paths, CancellationToken ct)
    {
        if (installationId is not { } id || Entry(id) is not { SelectedStockSourceFolder: { } folder } profile ||
            ResolveStockSourceFolder(_fs, folder, InstallRoot(profile)) is not { } root)
            return null;

        // Without a recovery ZIP the installed files can be missing or have Redux lengths.
        // Derive the complete storefront contract from the pinned hashes and donor length hints.
        // Only private patch overlays can use a subset of that contract.
        foreach (string distribution in new[] { "Steam", "Epic", "Portable" })
        {
            ct.ThrowIfCancellationRequested();
            if (distribution == "Portable" && _fs.File.Exists(At(root, Ksp2Install.PrepatchMarker)))
                continue;
            var definition = DeriveOriginalBaseline(descriptor, prepatch, distribution, root, null);
            if (definition is null)
                continue;
            var stock = StockBaselineManifest.FromJson(definition.Manifest);
            var inputs = paths is null ? stock : PrepatchInputContract(stock, paths);
            try
            {
                if (await TreeMatchesAsync(root, inputs, ct, externalStock: true, identifyStorefront: paths is not null))
                    return new RecipeSource(stock, root, Projected: paths is not null);
            }
            catch (Exception failure) when (IsUnavailableStockSource(failure))
            {
                // A disconnected or linked source must not block the other verified inputs.
                return null;
            }
        }
        return null;
    }

    private string? MatchPrepatchDistribution(FullSourceReleaseDescriptor descriptor, StockBaselineManifest prepatch,
        RecipeSource original)
    {
        string? distribution = null;
        var lengths = original.Contract.Files.ToDictionary(file => file.Path, file => file.Length, StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in new[] { "Steam", "Epic", "Portable" })
        {
            var definition = DeriveOriginalBaseline(descriptor, prepatch, candidate, original.Root, lengths);
            if (definition is null || !SameFiles(StockBaselineManifest.FromJson(definition.Manifest), original.Contract))
                continue;
            if (distribution is not null)
                throw new InvalidDataException("Multiple embedded prepatches match the original stock contract.");
            distribution = candidate;
        }
        return distribution;
    }

    internal async Task<(string? Backup, Action? Discard)> PreparePrepatchWorkingCopyAsync(RecipeSource original, string staging,
        CancellationToken ct, Action<LogMessage>? reportPreparation = null, StockBaselineManifest? prepatch = null)
    {
        using var timing = RecipePerformance.Measure("install-prepatch-working-copy");
        string cache = CacheRoot();
        string backup = At(cache, $"prepatch-backups/{Digest(original.Contract.ToJson()).ToLowerInvariant()}.zip");
        _paths.ValidateControlledPath(staging);
        if (_fs.Directory.Exists(staging) || _fs.File.Exists(staging))
            throw new IOException("The prepatch working directory already exists.");
        if (_fs.File.Exists(backup) || await AdoptSupersededBackupAsync(original.Contract, backup, ct))
        {
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.RestoringPrepatchCopy"));
            await _archive.RestoreToNewDirectoryAsync(backup, original.Contract, staging, ct);
            return (backup, BindPrepatchCleanup(staging, original.Contract, prepatch));
        }

        // The installation coordinator creates its own recovery archive. The temporary prepatch
        // working tree can be copied straight from the verified stock baseline.
        long allocationOverhead = checked(4096L * (original.Contract.Files.Count + original.Contract.Directories.Count + 1));
        EnsureSpace(cache, checked(original.Contract.TotalBytes + allocationOverhead));
        CreateDirectory(cache);
        _paths.CreateWorkingDirectory(staging);
        var discard = BindPrepatchCleanup(staging, original.Contract, prepatch);
        try
        {
            CreateBaselineDirectories(staging, original.Contract);
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.CopyingPrepatchStock", original.Contract.Files.Count));
            using var files = new FileWorkProgress(
                new InstallProgressMessage("Copying and verifying stock files for prepatch", "Install.Progress.CopyingPrepatchStock"),
                original.Contract.Files.Count);
            foreach (var file in original.Contract.Files)
            {
                using var item = files.BeginFile();
                await CopyFileAsync(At(original.Root, file.Path), At(staging, file.Path), file, ct);
                item.Complete();
            }
        }
        catch (Exception failure)
        {
            DiscardFailedWorkingCopy(discard, staging, failure);
            throw;
        }
        return (null, discard);
    }
}
