using Ksp2Redux.Tools.BundleConversion.Bundles;
using System.Collections.Frozen;
using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

/// <summary>
/// Prepare exact full-source releases through configured online feeds and separately verified stock caches.
/// </summary>
/// <remarks>
/// Release and baseline definitions come from fresh configured authority metadata. Local paths, archives
/// and digests never supply authority. Recovery uses the coordinator's persisted evidence independently.
/// One cross-process cache lease excludes concurrent preparation writers.
/// </remarks>
public partial class FullSourcePreparationService : IFullSourcePreparationService
{
    private static LocalizationService Loc => LocalizationService.Default;
    private readonly IFileSystem _fs;
    private readonly ILauncherConfigService _configuration;
    private readonly IManifestReleasesFeedProviderService _feeds;
    private readonly IPatchDownloadService _downloads;
    private readonly Func<ISteamDepotDownloader> _steam;
    private readonly IDiskSpaceService _space;
    private readonly IOperatingSystemService _os;
    private readonly StockArchive _archive;
    private readonly IZipFileService _zip;
    private readonly InstallTransactionEngine _paths;
    private readonly ReleaseRecipePipeline _pipeline;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private record AuthorityRelease(FeedInfo Feed, ReleasePatch Patch, string Authority)
    {
        internal FullSourceReleaseDescriptor Descriptor => Patch.FullSource!;
        internal IReadOnlyList<byte[]> TrustedStageManifests { get; init; } = [];
        internal RecipeArtifact? LegacyRecipe { get; init; }
    }

    internal sealed record RecipeArtifact(string Url, string Marker, string Sha256, string PackPrefix, ReleaseRecipeManifest Manifest,
        bool HasMirror);
    internal record RecipeSource(StockBaselineManifest Contract, string Root, Guid? InstalledId = null, bool Projected = false)
    {
        internal string? PublishedSourceSha256 { get; init; }
        internal ReleaseRecipeSourceOverlay? Overlay { get; init; }
        internal StockBaselineManifest? CachedOriginal { get; init; }
    }

    /// <summary>
    /// Construct preparation using the launcher's existing authority, download, storefront and cache systems.
    /// </summary>
    /// <param name="fileSystem">The filesystem used for all access.</param>
    /// <param name="configuration">The explicit feed and installation configuration.</param>
    /// <param name="feeds">The fresh online authority transport.</param>
    /// <param name="downloads">The existing bounded, resumable verified download service.</param>
    /// <param name="steam">The deferred signed-in Steam service, avoiding the coordinator's installation-guard dependency cycle.</param>
    /// <param name="zip">The complete stock archive service.</param>
    /// <param name="space">The existing disk-space provider.</param>
    /// <param name="os">The launcher host platform.</param>
    /// <param name="validateFileStreams">The virtual filesystem stream validator, or null for native validation.</param>
    public FullSourcePreparationService(IFileSystem fileSystem, ILauncherConfigService configuration,
        IManifestReleasesFeedProviderService feeds, IPatchDownloadService downloads, Func<ISteamDepotDownloader> steam,
        IZipFileService zip, IDiskSpaceService space, IOperatingSystemService os,
        Action<string>? validateFileStreams = null)
    {
        if (fileSystem is RealFileSystem && validateFileStreams is not null)
            throw new ArgumentException("Native preparation cannot bypass Windows file stream validation.", nameof(validateFileStreams));
        _fs = fileSystem;
        _zip = zip;
        _configuration = configuration;
        _feeds = feeds;
        _downloads = downloads;
        _steam = steam;
        _space = space;
        _os = os;
        _archive = new StockArchive(fileSystem, zip, availableSpace: space.GetAvailableFreeSpace);
        _paths = new InstallTransactionEngine(fileSystem, space.GetAvailableFreeSpace, validateFileStreams: validateFileStreams);
        _pipeline = new ReleaseRecipePipeline(fileSystem, validateFileStreams);
    }

    /// <inheritdoc />
    public async Task<FullSourcePreparedTarget> FetchTargetAsync(string releaseId, string channel, CancellationToken ct,
        Action<long, long>? downloadProgress = null)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolveAsync(releaseId, channel, ct);
        return await PrepareTargetAsync(release, ct, downloadProgress);
    }

    /// <inheritdoc />
    public async Task<FullSourcePreparedTarget> FetchTargetAsync(string releaseId, string channel, FeedInfo feed, CancellationToken ct,
        Action<long, long>? downloadProgress = null)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolveAsync(releaseId, channel, ct, feed);
        return await PrepareTargetAsync(release, ct, downloadProgress);
    }

    /// <inheritdoc />
    public async Task<FullSourcePreparedTarget> FetchTargetForInstalledReleaseAsync(string releaseId, string channel,
        FeedInfo? feed, Guid installationId, FullSourceReleaseIdentity installedRelease, CancellationToken ct,
        Action<long, long>? downloadProgress = null)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolveAsync(releaseId, channel, ct, feed);
        return await PrepareTargetAsync(release, ct, downloadProgress, installationId, installedRelease);
    }

    /// <inheritdoc />
    public async Task<FullSourcePreparedTarget> FetchRepairTargetAsync(string releaseId, string channel,
        FeedInfo? feed, Guid installationId, CancellationToken ct, Action<long, long>? downloadProgress = null)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolveAsync(releaseId, channel, ct, feed);
        return await PrepareTargetAsync(release, ct, downloadProgress, installationId, repair: true);
    }

    /// <inheritdoc />
    public async Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation Stock)> FetchInitialInstallAsync(
        string releaseId, string channel, FeedInfo? feed, Guid installationId, CancellationToken ct,
        Action<long, long>? downloadProgress = null)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolveAsync(releaseId, channel, ct, feed);
        return await PrepareInitialInstallAsync(release, installationId, ct, downloadProgress);
    }

    /// <inheritdoc />
    public async Task<InstallPlan> ResolveInstallPlanAsync(string releaseId, string channel, CancellationToken ct, bool repair = false)
    {
        EnsureSupported();
        var release = await ResolveAsync(releaseId, channel, ct);
        return new InstallPlan
        {
            FullSourceReleaseId = releaseId, FullSourceChannel = channel,
            FullSourceVersion = release.Descriptor.Version,
            IsFullSourceRepair = repair,
            FullSourceManifestSha256 = release.Descriptor.GetNormalizedTargetManifestSha256(),
            FullSourcePublishedManifestSha256 = release.Descriptor.TargetManifestSha256,
            FullSourceFeed = release.Feed.SnapshotAuthority()
        };
    }

    /// <inheritdoc />
    public Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)> FetchSelectedPlanAsync(
        InstallPlan plan, Guid installationId, bool hasCatalog, FullSourceReleaseIdentity? installedRelease,
        CancellationToken ct, Action<long, long>? downloadProgress = null, Action<LogMessage>? reportPreparation = null) =>
        FetchSelectedPlanCoreAsync(plan, installationId, hasCatalog, installedRelease, ct, downloadProgress, reportPreparation, false);

    internal Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)> FetchSelectedPlanWithBackupAsync(
        InstallPlan plan, Guid installationId, CancellationToken ct, Action<long, long> downloadProgress, Action<LogMessage> reportPreparation,
        Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = null) =>
        FetchSelectedPlanCoreAsync(plan, installationId, false, null, ct, downloadProgress, reportPreparation, true, preflight);

    internal Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)> FetchOwnedSelectedPlanAsync(
        InstallPlan plan, Guid installationId, bool hasCatalog, FullSourceReleaseIdentity? installedRelease,
        CancellationToken ct, Action<long, long> downloadProgress, Action<LogMessage> reportPreparation,
        Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = null, bool prepareBackup = false,
        RecipeArtifact? legacyRecipe = null) =>
        FetchSelectedPlanCoreAsync(plan, installationId, hasCatalog, installedRelease, ct, downloadProgress,
            reportPreparation, prepareBackup, preflight, ownStage: true, legacyRecipe: legacyRecipe);

    internal async Task<RecipeArtifact> PreflightLegacyUpgradeAsync(InstallPlan plan, Guid installationId,
        long restoreGrowth, long legacyZipBytes, long rollbackBytes, Action<long, long> downloadProgress, Action<LogMessage> log, CancellationToken ct)
    {
        var release = await ResolveSelectedPlanAsync(plan, ct);
        var descriptor = release.Descriptor;
        var prepatch = ReleaseManifestValidator.GetPrepatchBaseline(descriptor);
        if (prepatch is not null)
        {
            foreach (string distribution in descriptor.PrepatchResources!.Keys)
            {
                using var resource = OpenVerifiedPrepatch(descriptor, distribution);
            }
        }

        await _gate.WaitAsync(ct);
        try
        {
            using var lease = await Task.Run(() => Lease(release, ct), ct);
            var recipe = await InspectArtifactAsync(release, ArtifactUrl(descriptor.R2ArtifactUrl, descriptor.GitHubArtifactUrl),
                release.Patch.Size, release.Patch.ChecksumSha256, "", 0, descriptor.DownloadBytes, downloadProgress, ct);
            ReleaseRecipePipeline.ValidateFeedArtifact(recipe.Manifest, descriptor, release.Patch.Size);
            bool cached = prepatch is not null && await CanReusePrepatchAsync(prepatch,
                ReleaseRecipePipeline.GetRecipeInputContract(recipe.Manifest, prepatch), log, ct);
            CheckLegacyUpgradeSpace(installationId, descriptor, prepatch, recipe.Manifest, restoreGrowth, legacyZipBytes, rollbackBytes, cached, log, ct);
            return recipe;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)> FetchSelectedPlanCoreAsync(
        InstallPlan plan, Guid installationId, bool hasCatalog, FullSourceReleaseIdentity? installedRelease,
        CancellationToken ct, Action<long, long>? downloadProgress, Action<LogMessage>? reportPreparation, bool prepareBackup,
        Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = null, bool ownStage = false,
        RecipeArtifact? legacyRecipe = null)
    {
        AuthorityRelease release = await ResolveSelectedPlanAsync(plan, ct);
        if (!hasCatalog)
            return await PrepareInitialInstallAsync(release with { LegacyRecipe = legacyRecipe }, installationId, ct,
                downloadProgress, reportPreparation, prepareBackup, preflight, ownStage);
        if (plan.IsFullSourceRepair)
            return (await PrepareTargetAsync(release, ct, downloadProgress, installationId, repair: true, reportPreparation: reportPreparation, ownStage: ownStage), null);
        return (await PrepareTargetAsync(release, ct, downloadProgress, installationId, installedRelease, reportPreparation: reportPreparation, ownStage: ownStage), null);
    }

    private async Task<AuthorityRelease> ResolveSelectedPlanAsync(InstallPlan plan, CancellationToken ct)
    {
        EnsureSupported();
        string releaseId = plan.FullSourceReleaseId ?? throw new InvalidDataException("The plan has no release selector.");
        string channel = plan.FullSourceChannel ?? throw new InvalidDataException("The plan has no release channel.");
        AuthorityRelease release = await ResolveAsync(releaseId, channel, ct, plan.FullSourceFeed);
        plan.RequireFullSourceMatch(Identity(release));
        return release;
    }

    private async Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation Stock)> PrepareInitialInstallAsync(
        AuthorityRelease release, Guid installationId, CancellationToken ct, Action<long, long>? downloadProgress,
        Action<LogMessage>? reportPreparation = null, bool prepareBackup = false,
        Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = null, bool ownStage = false)
    {
        if (release.LegacyRecipe is null)
            await SweepLegacyStagesBeforeStockAsync(release, ct);
        reportPreparation?.Invoke(Loc.Message("Install.Preparation.CheckingStock"));
        FullSourceStockPreparation stock;
        using (RecipePerformance.Measure("install-stock-admission"))
            stock = await PrepareStockAsync(installationId, [release], ct);
        preflight?.Invoke(stock, StockBaselineManifest.FromJson(release.Descriptor.TargetManifest));
        return (await PrepareTargetAsync(release, ct, downloadProgress, installationId, stockPreparation: stock,
            reportPreparation: reportPreparation, prepareBackup: prepareBackup, ownStage: ownStage), stock);
    }

    private async Task<FullSourcePreparedTarget> PrepareTargetAsync(AuthorityRelease release, CancellationToken ct,
        Action<long, long>? downloadProgress,
        Guid? installationId = null, FullSourceReleaseIdentity? installedRelease = null, bool repair = false,
        FullSourceStockPreparation? stockPreparation = null, Action<LogMessage>? reportPreparation = null, bool prepareBackup = false,
        bool ownStage = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using FileSystemStream lease = await Task.Run(() => Lease(stockPreparation is null ? release : null, ct), ct);
            FullSourceReleaseDescriptor descriptor = release.Descriptor;
            var update = descriptor.UpdateArtifacts?.FirstOrDefault(candidate =>
                installedRelease?.MatchesManifestDigest(candidate.SourceDigest) == true);
            long markerBytes = 0;
            if (installationId is { } id && installedRelease is not null && update is not null)
            {
                var artifact = await InspectArtifactAsync(release, ArtifactUrl(update.R2ArtifactUrl, update.GitHubArtifactUrl),
                    update.MarkerSize, update.MarkerSha256, update.AssetPrefix, markerBytes, update.DownloadBytes, downloadProgress, ct);
                markerBytes += update.MarkerSize;
                ReleaseRecipePipeline.ValidateUpdateFeedArtifact(artifact.Manifest, descriptor.TargetManifest, update);
                var installed = ReleaseRecipePipeline.GetSourceContract(artifact.Manifest, update.SourceDigest);
                if (await VerifyInstalledRecipeSourceAsync(id, installed, installedRelease, update.SourceDigest, ct) is { } installedSource)
                    return await PrepareArtifactAsync(release, artifact, installedSource, markerBytes, downloadProgress, ct,
                        installationId, reportPreparation: reportPreparation, ownStage: ownStage);
            }

            var stock = await InspectArtifactAsync(release, ArtifactUrl(descriptor.R2ArtifactUrl, descriptor.GitHubArtifactUrl),
                release.Patch.Size, release.Patch.ChecksumSha256, "", markerBytes, descriptor.DownloadBytes, downloadProgress, ct);
            markerBytes += release.Patch.Size;
            ReleaseRecipePipeline.ValidateFeedArtifact(stock.Manifest, descriptor, release.Patch.Size);
            string? sourceDigest = descriptor.UpdateSourceDigests?.FirstOrDefault(digest => installedRelease?.MatchesManifestDigest(digest) == true);
            if (installationId is { } inlineId && installedRelease is not null && sourceDigest is not null)
            {
                var contract = ReleaseRecipePipeline.GetSourceContract(stock.Manifest, sourceDigest);
                if (await VerifyInstalledRecipeSourceAsync(inlineId, contract, installedRelease, sourceDigest, ct) is { } installedSource)
                    return await PrepareArtifactAsync(release, stock, installedSource, markerBytes, downloadProgress, ct,
                        installationId, reportPreparation: reportPreparation, ownStage: ownStage);
            }

            reportPreparation?.Invoke(Loc.Message("Install.Preparation.PreparingStock"));
            // Without a verified direct source, the stock recipe can skip target files the installation already supplies.
            FullSourceTargetRetention? retention = null;
            if ((repair || installedRelease is not null) && installationId is { } retainingId && _os.IsWindows())
            {
                string root = InstallRoot(Entry(retainingId));
                var paths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in StockBaselineManifest.FromJson(descriptor.TargetManifest).Files)
                {
                    if (await MatchesAsync(At(root, file.Path), file, ct))
                        paths.Add(file.Path);
                }
                retention = new FullSourceTargetRetention(retainingId, paths.ToFrozenSet(StringComparer.Ordinal), installedRelease?.ManifestSha256);
            }
            var source = ReleaseManifestValidator.GetPrepatchBaseline(descriptor) is { } prepatch
                ? await PreparePrepatchSourceAsync(descriptor, prepatch, stock.Manifest, retention, stockPreparation, ct,
                    reportPreparation, installationId)
                : await SelectBaselineAsync(descriptor.Baselines, ct, stock.Manifest, retention?.Paths, reportPreparation, installationId);
            try
            {
                return await PrepareArtifactAsync(release, stock, source, markerBytes, downloadProgress, ct,
                    installationId, retention, reportPreparation, stockPreparation, prepareBackup, ownStage);
            }
            finally
            {
                if (source.Overlay is { } overlay)
                    DeleteTrash(overlay.Root);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RecipeArtifact> InspectArtifactAsync(AuthorityRelease release, (string Url, bool HasPublicMirrors) source,
        long size, string checksum, string packPrefix, long previousMarkerBytes, long declaredBytes,
        Action<long, long>? downloadProgress, CancellationToken ct)
    {
        using var timing = RecipePerformance.Measure("install-recipe-marker");
        bool hasMirror = source.HasPublicMirrors && release.Feed.PublicChannel == release.Descriptor.Channel;
        var request = Request(release.Feed, source.Url, size, checksum, release.Descriptor.Version, hasMirror);
        var downloads = _downloads.EnqueueAll([request], _configuration.Config.PatchDownloadSource,
            _configuration.Config.MaxConcurrentChunkDownloads, _ => { },
            (bytes, _) => downloadProgress?.Invoke(previousMarkerBytes + bytes, previousMarkerBytes + declaredBytes), ct);
        string marker = await downloads[0];
        // The downloader checks the cache against fresh authority after restore. Reuse the parsed
        // recipe only for that exact digest. Reconstruction also authenticates the on-disk marker.
        var manifest = release.LegacyRecipe is { } recipe && recipe.Sha256.Equals(checksum, StringComparison.OrdinalIgnoreCase) &&
            recipe.Manifest.TargetManifest.AsSpan().SequenceEqual(release.Descriptor.TargetManifest)
            ? recipe.Manifest
            : _pipeline.InspectDownloaded(marker, size, checksum, release.Descriptor.TargetManifestSha256, ct);
        return new RecipeArtifact(source.Url, marker, checksum, packPrefix, manifest, hasMirror);
    }

    private async Task<FullSourcePreparedTarget> PrepareArtifactAsync(AuthorityRelease release, RecipeArtifact artifact,
        RecipeSource selection, long markerBytes, Action<long, long>? downloadProgress,
        CancellationToken ct, Guid? installationId, FullSourceTargetRetention? retention = null,
        Action<LogMessage>? reportPreparation = null, FullSourceStockPreparation? recoveryStock = null, bool prepareBackup = false,
        bool ownStage = false)
    {
        FullSourceReleaseDescriptor descriptor = release.Descriptor;
        var (contract, source, installedId, projected) = selection;
        ReleaseRecipeManifest manifest = artifact.Manifest;
        var targetContract = StockBaselineManifest.FromJson(descriptor.TargetManifest);
        var installed = installedId is { } id
            ? new FullSourceInstalledBaseline(id, contract) { PublishedSourceSha256 = selection.PublishedSourceSha256 }
            : null;
        var staged = installed is not null ? ReleaseRecipePipeline.UpdateStageContract(targetContract, contract)
            : retention is null ? targetContract : ReleaseRecipePipeline.RetainedStageContract(targetContract, retention.Paths);
        IReadOnlySet<string>? retainedPaths = retention?.Paths;
        if (installed is not null)
        {
            // Installed recipe selection already authenticated the complete tree. Only reopen inputs
            // needed to build the stage. Apply checks the entire installed generation under its lock.
            var changedPaths = staged.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            retainedPaths = targetContract.Files.Select(file => file.Path)
                .Where(path => !changedPaths.Contains(path)).ToHashSet(StringComparer.Ordinal);
        }
        var historicalBoot = descriptor.BootConfigSettings is null ? targetContract.DroppedBootConfig : null;
        byte[]? bootBytes = null;
        RecipeArtifact bootArtifact = artifact;
        int[]? bootPacks = null;
        if (historicalBoot is not null)
        {
            if (historicalBoot.Length > BootConfigFile.MAX_BYTES)
                throw new InvalidDataException("Historical release boot.config exceeds the settings size limit.");
            bootPacks = ReleaseRecipePipeline.GetHistoricalBootPackIndices(manifest);
            if (bootPacks is null)
            {
                bootBytes = TryReadHistoricalBootFromSource(source, historicalBoot, ct);
                if (bootBytes is null && installationId is { } selectedId)
                {
                    // A normalized recipe cache may omit the file even when the selected game still has it.
                    string install = InstallRoot(Entry(selectedId));
                    if (install != source)
                        bootBytes = TryReadHistoricalBootFromSource(install, historicalBoot, ct);
                }
                if (bootBytes is null && artifact.PackPrefix.Length != 0)
                {
                    // A separate update might copy or reuse bytes from a boot.config which the player has since edited.
                    // The stock artifact describes the same authenticated target and can supply independent literals.
                    bootArtifact = await InspectArtifactAsync(release, ArtifactUrl(descriptor.R2ArtifactUrl, descriptor.GitHubArtifactUrl),
                        release.Patch.Size, release.Patch.ChecksumSha256, "", markerBytes, descriptor.DownloadBytes, downloadProgress, ct);
                    markerBytes += release.Patch.Size;
                    ReleaseRecipePipeline.ValidateFeedArtifact(bootArtifact.Manifest, descriptor, release.Patch.Size);
                    bootPacks = ReleaseRecipePipeline.GetHistoricalBootPackIndices(bootArtifact.Manifest);
                }
                if (bootBytes is null && bootPacks is null)
                    throw new InvalidDataException("The historical release boot.config cannot be reconstructed from verified inputs.");
            }
        }

        string stages = At(CacheRoot(), "stages");
        CreateDirectory(stages);
        int[] requiredPacks = ReleaseRecipePipeline.GetRequiredPackIndices(manifest, contract, retainedPaths);
        bool separateBootArtifact = !ReferenceEquals(bootArtifact, artifact);
        if (bootPacks is not null && !separateBootArtifact)
            requiredPacks = requiredPacks.Union(bootPacks).Order().ToArray();
        int[] extraPacks = separateBootArtifact ? bootPacks! : [];
        var mainPacks = requiredPacks.Select(index => manifest.Packs[index]).ToArray();
        var bootOnlyPacks = extraPacks.Select(index => bootArtifact.Manifest.Packs[index]).ToArray();
        long mainBytes = markerBytes + mainPacks.Sum(pack => (long)pack.Length);
        long totalBytes = mainBytes + bootOnlyPacks.Sum(pack => (long)pack.Length);
        long cacheGrowth = EstimatePackCacheGrowth(mainPacks.Concat(bootOnlyPacks), ct);
        bool buildRecovery = CheckPreparationSpace(stages, staged, targetContract, cacheGrowth, recoveryStock, installed, reportPreparation, ct);

        int packCount = requiredPacks.Length + extraPacks.Length;
        if (packCount != 0)
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.ReleasePacks"));
        string?[] downloadedPacks;
        string?[]? bootEvidencePacks = null;
        using (var packs = new FileWorkProgress(
                   new InstallProgressMessage("Preparing release packs", "Install.Progress.PreparingReleasePacks"),
                   packCount, InstallProgressMessages.Packs))
        {
            downloadedPacks = await DownloadPacksAsync(release, artifact, requiredPacks, markerBytes, totalBytes, downloadProgress, packs, ct);
            if (bootPacks is not null)
            {
                bootEvidencePacks = separateBootArtifact
                    ? await DownloadPacksAsync(release, bootArtifact, extraPacks, mainBytes, totalBytes, downloadProgress, packs, ct)
                    : downloadedPacks;
                bootBytes = _pipeline.ReadHistoricalBootConfig(bootArtifact.Manifest, bootEvidencePacks, ct);
            }
        }
        var bootSettings = historicalBoot is null ? descriptor.BootConfigSettings
            : ReadHistoricalBootSettings(historicalBoot, bootBytes);
        // Pack downloads can consume space on the staging volume.
        if (requiredPacks.Length != 0 || extraPacks.Length != 0)
            EnsureSpace(stages, staged.TotalBytes);
        string stage = At(stages, Guid.NewGuid().ToString("N"));

        Action<string>? detail = reportPreparation is null
            ? null : text => reportPreparation(InstallProgressLocalization.KnownMessage(text));
        StockBaselineManifest Reconstruct(CancellationToken token)
        {
            if (installed is not null || projected)
                return _pipeline.PrepareDownloadedFromRecipeInputs(artifact.Marker, artifact.Sha256,
                    descriptor.TargetManifestSha256, downloadedPacks, source, contract, stage, token, retainedPaths, detail,
                    selection.Overlay);
            return _pipeline.PrepareDownloaded(artifact.Marker, artifact.Sha256,
                descriptor.TargetManifestSha256, downloadedPacks, source, contract, stage, token, retainedPaths, detail);
        }
        var backup = prepareBackup && buildRecovery
            ? SelectParallelBackup(stage, staged.TotalBytes, source, selection.Overlay is not null, recoveryStock, ct)
            : null;
        FileSystemStream? stageLease = ownStage && CanRetirePreparationStages
            ? OpenStageLease(stage, staged, backup?.Stock)
            : null;
        StockBaselineManifest target;
        PreparedStockArchive? preparedArchive;
        try
        {
            (target, preparedArchive) = await ReconstructWithBackupAsync(
                stage, backup, Reconstruct,
                overlap => reportPreparation?.Invoke(packCount != 0
                    ? Loc.Message(overlap ? "Install.Preparation.PacksReadyWithBackup" : "Install.Preparation.PacksReady", packCount)
                    : Loc.Message(overlap ? "Install.Preparation.ReconstructingWithBackup" : "Install.Preparation.Reconstructing")),
                reportPreparation, ct);
        }
        catch
        {
            if (stageLease is not null)
            {
                stageLease.Dispose();
                await Task.Run(() => TryRetireTrackedStage(stage));
            }
            throw;
        }
        if (_os.IsNativeUnix() || _os.IsWindows() && ownStage)
        {
            if (installed is null && ReleaseManifestValidator.GetPrepatchBaseline(descriptor) is { } prepatch)
            {
                if (_os.IsWindows())
                {
                    await RetireCachedInputsAsync(prepatch, reportPreparation);
                    if (selection.CachedOriginal is { } original)
                        await RetireCachedInputsAsync(original, reportPreparation);
                }
                else if (source == BaselineRoot(prepatch))
                    TryDiscardPreparationTree(source, "baselines", prepatch);
            }
            DiscardUsedDownloads(downloadedPacks, artifact);
            if (separateBootArtifact && bootEvidencePacks is not null)
                DiscardUsedDownloads(bootEvidencePacks, bootArtifact);
        }
        return new FullSourcePreparedTarget(Identity(release), target, stage, release.Feed.SnapshotAuthority())
        {
            InstalledBaseline = installed, TargetRetention = retention,
            BootConfigSettings = bootSettings?.ToFrozenDictionary(StringComparer.Ordinal),
            HistoricalBootConfig = bootBytes, PreparedArchive = preparedArchive, StageLease = stageLease
        };
    }

    private async Task<string?[]> DownloadPacksAsync(AuthorityRelease release, RecipeArtifact artifact, int[] requiredPacks,
        long completedBytes, long totalBytes, Action<long, long>? downloadProgress, FileWorkProgress packs, CancellationToken ct)
    {
        using var timing = RecipePerformance.Measure("install-pack-cache-or-download");
        // Keep pending transport tasks bounded as well as active transfer buffers.
        int batchSize = Math.Clamp(_configuration.Config.MaxConcurrentChunkDownloads, 1, 8);
        var manifest = artifact.Manifest;
        var downloadedPacks = new string?[manifest.Packs.Count];
        downloadProgress?.Invoke(completedBytes, totalBytes);
        for (int first = 0; first < requiredPacks.Length; first += batchSize)
        {
            var requests = new List<PatchDownloadRequest>();
            int count = Math.Min(batchSize, requiredPacks.Length - first);
            for (int offset = 0; offset < count; offset++)
            {
                int index = requiredPacks[first + offset];
                var pack = manifest.Packs[index];
                requests.Add(Request(release.Feed, new Uri(new Uri(artifact.Url), $"{artifact.PackPrefix}pack-{index:D6}.bin").AbsoluteUri,
                    pack.Length, pack.Sha256, release.Descriptor.Version, artifact.HasMirror));
            }
            long batchStart = completedBytes;
            IReadOnlyList<Task<string>> tasks = _downloads.EnqueueAll(requests, _configuration.Config.PatchDownloadSource,
                batchSize, _ => { }, (bytes, _) => downloadProgress?.Invoke(batchStart + bytes, totalBytes), ct);
            string[] paths = await Task.WhenAll(tasks.Select(CountPackAsync));
            completedBytes += requests.Sum(request => request.Patch.Size);
            downloadProgress?.Invoke(completedBytes, totalBytes);
            for (int offset = 0; offset < count; offset++)
            {
                downloadedPacks[requiredPacks[first + offset]] = paths[offset];
            }
        }
        return downloadedPacks;

        async Task<string> CountPackAsync(Task<string> download)
        {
            using var item = packs.BeginFile();
            string path = await download;
            item.Complete();
            return path;
        }
    }

    private byte[]? TryReadHistoricalBootFromSource(string source, StockBaselineFile expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = At(source, expected.Path);
        _paths.ValidateControlledPath(path);
        if (!_fs.File.Exists(path))
            return null;
        try
        {
            using Stream input = _fs.File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != expected.Length)
                return null;
            byte[] bytes = new byte[(int)expected.Length];
            input.ReadExactly(bytes);
            return Digest(bytes).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase) ? bytes : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ReadHistoricalBootSettings(StockBaselineFile expected, byte[]? bytes)
    {
        if (bytes is null || bytes.Length > BootConfigFile.MAX_BYTES || bytes.Length != expected.Length ||
            !Digest(bytes).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Prepared historical boot.config differs from the fresh authenticated target contract.");
        var settings = BootConfigFile.ReadSettings(bytes);
        if (settings.Count > BootConfigFile.MAX_SETTINGS)
            throw new InvalidDataException("Historical release boot.config exceeds the settings count limit.");
        return settings;
    }

    private long EstimatePackCacheGrowth(IEnumerable<ReleaseRecipePack> requiredPacks, CancellationToken ct)
    {
        string? patches = null;
        long total = 0;
        foreach (var pack in requiredPacks.DistinctBy(pack => pack.Sha256, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            patches ??= At(CacheRoot(), "downloads/patches");
            string completed = At(patches, $"{pack.Sha256.ToUpperInvariant()}.patch");
            // The downloader can resume partial bytes or reclaim a rejected cache file before replacing it.
            long stored = Math.Min(pack.Length, CacheFileLength(completed));
            long partial = Math.Min(pack.Length, CacheFileLength(completed + ".partial"));
            total = checked(total + Math.Max(0, pack.Length - stored - partial));
        }
        return total;
    }

    private long CacheFileLength(string path)
    {
        _paths.ValidateControlledPath(path);
        return _fs.File.Exists(path) ? _fs.FileInfo.New(path).Length : 0;
    }

    private async Task<RecipeSource?> VerifyInstalledRecipeSourceAsync(Guid installationId, StockBaselineManifest contract,
        FullSourceReleaseIdentity installedRelease, string sourceDigest, CancellationToken ct)
    {
        string normalized = Digest(contract.ToJson());
        if (!installedRelease.MatchesManifestDigest(normalized))
        {
            // If catalog migration could only retain the older published digest, this installed-source recipe
            // cannot bind to its normalized identity. The stock path can still verify the live owned tree.
            if (contract.DroppedBootConfig is not null && installedRelease.MatchesManifestDigest(sourceDigest))
                return null;
            throw new InvalidDataException("The update recipe source differs from the installed release contract.");
        }
        string root = InstallRoot(Entry(installationId));
        if (await TreeMatchesAsync(root, contract, ct))
            return new RecipeSource(contract, root, installationId)
            {
                PublishedSourceSha256 = normalized.Equals(sourceDigest, StringComparison.OrdinalIgnoreCase) ? null : sourceDigest
            };

        // A normal Windows update must verify the old owned files before it can publish a new generation.
        if (_os.IsWindows())
            throw FullSourceInstallationService.ManagedFileMismatch("Installed Redux files differ from the update baseline. Repair the installation before updating.");
        return null;
    }

    /// <inheritdoc />
    public async Task<FullSourceStockPreparation> FetchStockAsync(Guid installationId, CancellationToken ct)
    {
        EnsureSupported();
        return await PrepareStockAsync(installationId, await ReleasesAsync(ct), ct);
    }

    /// <inheritdoc />
    public async Task<FullSourceStockPreparation> FetchStockAsync(Guid installationId, FullSourcePreparedTarget target, CancellationToken ct)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolvePreparedAsync(target, ct);
        return await PrepareStockAsync(installationId, [release], ct);
    }

    private async Task<FullSourceStockPreparation> PrepareStockAsync(Guid installationId, List<AuthorityRelease> releases, CancellationToken ct)
    {
        Ksp2InstallEntry entry = Entry(installationId);
        string root = InstallRoot(entry);
        string archivePath = At(root, "uninstall.zip");
        bool existingArchive = _fs.File.Exists(archivePath);
        if (existingArchive && !_os.IsWindows())
            throw new IOException("An existing uninstall.zip requires reviewed migration. It has been preserved.");
        var candidates = releases.SelectMany(release => BaselineDefinitions(release.Descriptor, entry).Select(baseline => (Release: release, Baseline: baseline)))
            .DistinctBy(candidate => Digest(candidate.Baseline.Manifest)).ToList();
        FullSourceBaselineDefinition? selected = null;
        AuthorityRelease? authority = null;
        StockBaselineManifest? selectedOwnership = null;
        InvalidDataException? coverageFailure = null;
        foreach (var candidate in candidates)
        {
            FullSourceBaselineDefinition baseline = candidate.Baseline;
            StockBaselineManifest stock = StockBaselineManifest.FromJson(baseline.Manifest);
            if (entry.FullSourceBaselineIdentity is { } identity && stock.BaselineIdentity != identity)
                continue;
            StockBaselineManifest owned;
            if (existingArchive)
            {
                ValidateStockInputPaths(root, stock);
                _paths.ValidateControlledPath(archivePath);
                try
                {
                    await _archive.VerifyAsync(archivePath, stock, ct);
                }
                catch (InvalidDataException failure)
                {
                    coverageFailure = failure;
                    continue;
                }
                owned = await CanonicalArchiveOwnershipAsync(root, stock, candidate.Release.Descriptor, entry, ct);
                if (!await TreeMatchesAsync(root, owned, ct))
                    continue;
            }
            else
            {
                owned = Ownership(stock, entry);
                if (!await TreeMatchesAsync(root, owned, ct))
                    continue;
            }
            if (selected is not null)
                throw new InvalidDataException("Multiple original stock contracts match. Configure the original baseline identity explicitly.");
            selected = baseline;
            authority = candidate.Release;
            selectedOwnership = owned;
        }
        if (selected is null)
        {
            if (coverageFailure is not null)
                ExceptionDispatchInfo.Capture(coverageFailure).Throw();
            var failure = new InvalidDataException("The configured installation does not match a complete trusted original stock ownership contract. Legacy conversion needs reviewed preparation.");
            failure.Data["FullSourceStockMismatch"] = true;
            throw failure;
        }
        StockBaselineManifest selectedStock = StockBaselineManifest.FromJson(selected.Manifest);
        if (existingArchive)
        {
            StockBaselineFile pin = await ObserveArchiveAsync(archivePath, ct);
            return new FullSourceStockPreparation(selectedStock, "", selectedOwnership!,
                entry.FullSourceRetainedUnownedFiles.ToArray(), entry.FullSourceUnownedDirectories.ToArray(), entry.Id,
                Identity(authority!), authority!.Feed.SnapshotAuthority(), pin);
        }
        if (CanUseInstalledStock(selectedStock) && (selectedOwnership!.ToJson().AsSpan().SequenceEqual(selectedStock.ToJson()) ||
            await TreeMatchesAsync(root, selectedStock, ct)))
        {
            return new FullSourceStockPreparation(selectedStock, root, selectedOwnership!,
                entry.FullSourceRetainedUnownedFiles.ToArray(), entry.FullSourceUnownedDirectories.ToArray(), entry.Id,
                Identity(authority!), authority!.Feed.SnapshotAuthority());
        }
        await _gate.WaitAsync(ct);
        try
        {
            using FileSystemStream lease = await Task.Run(Lease, ct);
            var prepared = await SelectBaselineAsync([selected], ct, installationId: installationId);
            return new FullSourceStockPreparation(prepared.Contract, prepared.Root, Ownership(prepared.Contract, entry),
                entry.FullSourceRetainedUnownedFiles.ToArray(), entry.FullSourceUnownedDirectories.ToArray(), entry.Id,
                Identity(authority!), authority!.Feed.SnapshotAuthority());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task VerifyTargetAsync(FullSourcePreparedTarget target, CancellationToken ct) =>
        VerifyPreparedStageAsync(target, ct);

    internal async Task<StockBaselineManifest> VerifyPreparedStageAsync(FullSourcePreparedTarget target, CancellationToken ct)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolvePreparedAsync(target, ct);
        RequireCacheChild(target.SourceRoot, "stages");
        var staged = target.Manifest;
        if (target.TargetRetention is { } retention)
        {
            if (!_os.IsWindows() || target.InstalledBaseline is not null)
                throw new InvalidDataException("Target retention is incompatible with this prepared release.");
            _ = Entry(retention.InstallationId);
            staged = ReleaseRecipePipeline.RetainedStageContract(target.Manifest, retention.Paths);
        }
        if (target.InstalledBaseline is { } installed)
        {
            string digest = installed.PublishedSourceSha256 ?? Digest(installed.Manifest.ToJson());
            bool matchingSource = release.Descriptor.UpdateSourceDigests?.Contains(digest, StringComparer.OrdinalIgnoreCase) == true ||
                release.Descriptor.UpdateArtifacts?.Any(artifact => artifact.SourceDigest.Equals(digest, StringComparison.OrdinalIgnoreCase)) == true;
            if (!matchingSource)
                throw new InvalidDataException("The changed-file stage has no matching authenticated installed baseline.");
            _ = Entry(installed.InstallationId);
            staged = ReleaseRecipePipeline.UpdateStageContract(target.Manifest, installed.Manifest);
        }
        if (!await TreeMatchesAsync(target.SourceRoot, staged, ct))
            throw new InvalidDataException("Prepared target bytes differ from their authenticated stage contract.");
        return staged;
    }

    /// <inheritdoc />
    public async Task VerifyStockAsync(FullSourceStockPreparation preparation, CancellationToken ct)
    {
        EnsureSupported();
        Ksp2InstallEntry entry = Entry(preparation.InstallationId
            ?? throw new InvalidDataException("Production stock preparation requires its configured installation identity."));
        if (preparation.AuthorityFeed is null || preparation.Release is null)
            throw new InvalidDataException("Production stock preparation requires its independently selected configured authority.");
        AuthorityRelease release = await ResolveAsync(preparation.Release.ReleaseId, preparation.Release.Channel, ct, preparation.AuthorityFeed);
        byte[] expected = preparation.Stock.ToJson();
        var definitions = BaselineDefinitions(release.Descriptor, entry).ToArray();
        // A definition published before boot.config left every contract lists it. It is the same contract as without it.
        FullSourceBaselineDefinition? definition = definitions.SingleOrDefault(baseline =>
            StockBaselineManifest.FromJson(baseline.Manifest).ToJson().AsSpan().SequenceEqual(expected));
        if (preparation.Release != Identity(release) || definition is null ||
            (entry.FullSourceBaselineIdentity is { } identity && identity != preparation.Stock.BaselineIdentity) ||
            !preparation.RetainedUnownedFiles.SequenceEqual(entry.FullSourceRetainedUnownedFiles, StringComparer.Ordinal) ||
            !preparation.UnownedDirectories.SequenceEqual(entry.FullSourceUnownedDirectories, StringComparer.Ordinal))
            throw new InvalidDataException("Stock or ownership differs from online baseline definitions and explicit installation exclusions.");
        if (preparation.ExistingArchive is { } existing)
        {
            if (!_os.IsWindows() || preparation.SourceRoot != "" || existing.Path != At(InstallRoot(entry), "uninstall.zip") ||
                await ObserveArchiveAsync(existing.Path, ct) != existing || definition is null)
                throw new InvalidDataException("Existing backup differs from its configured preparation pin.");
            ValidateStockInputPaths(InstallRoot(entry), preparation.Stock);
            await _archive.VerifyAsync(existing.Path, preparation.Stock, ct);
            StockBaselineManifest owned = await CanonicalArchiveOwnershipAsync(InstallRoot(entry), preparation.Stock, release.Descriptor, entry, ct);
            if (!owned.ToJson().AsSpan().SequenceEqual(preparation.CurrentOwned.ToJson()))
                throw new InvalidDataException("Legacy owned-file observation changed after preparation.");
            return;
        }
        if (!preparation.CurrentOwned.ToJson().AsSpan().SequenceEqual(Ownership(preparation.Stock, entry).ToJson()))
            throw new InvalidDataException("Initial stock ownership differs from its trusted contract.");
        string install = InstallRoot(entry);
        bool installedSource = CanUseInstalledStock(preparation.Stock) && preparation.SourceRoot == install;
        if (!installedSource && preparation.SourceRoot != BaselineRoot(preparation.Stock) && preparation.SourceRoot != entry.SelectedStockSourceFolder)
            throw new InvalidDataException("Stock source is outside its controlled baseline cache.");
        if (!await TreeMatchesAsync(preparation.SourceRoot, preparation.Stock, ct) ||
            (!installedSource && !await TreeMatchesAsync(install, preparation.CurrentOwned, ct)))
            throw new InvalidDataException("Stock or initially owned bytes differ from the independently expected baseline.");
    }

    private bool CanUseInstalledStock(StockBaselineManifest stock) =>
        _os.IsWindows() || (_os.IsNativeUnix() && !stock.HasUnixMetadata);

    private async Task<AuthorityRelease> ResolvePreparedAsync(FullSourcePreparedTarget target, CancellationToken ct)
    {
        if (target.AuthorityFeed is null)
            throw new InvalidDataException("Production target preparation requires its independently selected configured authority.");
        AuthorityRelease release = await ResolveAsync(target.Identity.ReleaseId, target.Identity.Channel, ct, target.AuthorityFeed);
        var publishedTarget = StockBaselineManifest.FromJson(release.Descriptor.TargetManifest);
        if (target.Identity != Identity(release) ||
            !target.Manifest.ToJson().AsSpan().SequenceEqual(publishedTarget.ToJson()))
            throw new InvalidDataException("Prepared release differs from fresh configured authority metadata.");
        var preparedSettings = target.BootConfigSettings;
        var publishedSettings = release.Descriptor.BootConfigSettings;
        if (publishedSettings is null && publishedTarget.DroppedBootConfig is { } historical)
            publishedSettings = ReadHistoricalBootSettings(historical, target.HistoricalBootConfig);
        if ((preparedSettings?.Count ?? 0) != (publishedSettings?.Count ?? 0) ||
            (preparedSettings is { Count: > 0 } && preparedSettings.Except(publishedSettings!).Any()))
            throw new InvalidDataException("Prepared release boot settings differ from fresh configured authority metadata. Prepare the release again.");
        return release;
    }

    private async Task<AuthorityRelease> ResolveAsync(string releaseId, string channel, CancellationToken ct, FeedInfo? selection = null)
    {
        if (string.IsNullOrWhiteSpace(releaseId) || string.IsNullOrWhiteSpace(channel))
            throw new InvalidDataException("An explicit release selector and channel are required.");
        List<AuthorityRelease> releases;
        if (selection is null)
        {
            releases = await ReleasesAsync(ct);
        }
        else
        {
            FeedInfo[] configured = _configuration.Config.Feeds.Where(feed => feed.HasSameAuthority(selection)).ToArray();
            if (configured.Length != 1)
                throw new InvalidDataException("The selected authority does not identify one currently configured feed.");
            var source = _configuration.Config.PatchDownloadSource;
            try
            {
                releases = await ReadReleasesAsync(configured[0], ct);
            }
            catch (Exception failure) when (configured[0].PublicChannel == channel && IsUnavailable(failure, ct))
            {
                throw new PatchDownloadException(source, $"Could not load the {source} release manifest.", failure);
            }
        }
        AuthorityRelease[] matches = releases.Where(release => release.Descriptor.ReleaseId == releaseId &&
            release.Descriptor.Channel == channel).ToArray();
        if (matches.Length == 0)
            throw Loc.Message("Install.Release.Unavailable", releaseId, ReleaseChannels.DisplayName(channel))
                .ToException(message => new InvalidDataException(message));
        if (matches.Length != 1)
            throw new InvalidDataException("The requested release and channel do not identify one fresh configured-authority entry.");
        return matches[0] with
        {
            TrustedStageManifests = releases.Select(release => release.Descriptor.TargetManifest).ToArray()
        };
    }

    private static bool IsUnavailable(Exception failure, CancellationToken ct) =>
        !ct.IsCancellationRequested && failure is HttpRequestException or HttpIOException or TaskCanceledException;

    private async Task<List<AuthorityRelease>> ReleasesAsync(CancellationToken ct)
    {
        var releases = new List<AuthorityRelease>();
        Exception? unavailable = null;
        foreach (FeedInfo feed in _configuration.Config.Feeds.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                releases.AddRange(await ReadReleasesAsync(feed, ct));
            }
            catch (Exception failure) when (IsUnavailable(failure, ct))
            {
                // Discovery may use another configured authority. Bound verification never takes this fallback.
                unavailable ??= failure;
            }
        }
        if (releases.Count == 0 && unavailable is not null)
            ExceptionDispatchInfo.Capture(unavailable).Throw();
        return releases;
    }

    private async Task<List<AuthorityRelease>> ReadReleasesAsync(FeedInfo feed, CancellationToken ct)
    {
        TrustedReleaseManifest trusted = await _feeds.GetTrustedManifestAsync(feed, ct);
        if (string.IsNullOrWhiteSpace(trusted.Authority) || trusted.Authority.Length > 4096)
            throw new InvalidDataException("The configured feed returned no authority evidence.");
        if (trusted.Authority.StartsWith("online-https:", StringComparison.Ordinal))
            ReleaseManifestValidator.ValidateHosted(trusted.Manifest, _os.IsNativeUnix());
        else
            ReleaseManifestValidator.Validate(trusted.Manifest);
        return trusted.Manifest.Patches.Where(patch => patch.FullSource is not null)
            .Select(patch => new AuthorityRelease(feed, patch, trusted.Authority)).ToList();
    }

    internal async Task<RecipeSource> SelectBaselineAsync(IReadOnlyList<FullSourceBaselineDefinition> definitions,
        CancellationToken ct, ReleaseRecipeManifest? recipe = null, IReadOnlySet<string>? retainedTargetPaths = null,
        Action<LogMessage>? reportPreparation = null, Guid? installationId = null)
    {
        RecipeSource source = await SelectVerifiedBaselineAsync(definitions, ct, recipe, retainedTargetPaths, reportPreparation, installationId);
        // A complete cached tree proves the contract, so the tree an earlier build kept for it is no longer needed.
        if (!source.Projected && source.Root == BaselineRoot(source.Contract))
            PruneSupersededBaselines(source.Contract);
        return source;
    }

    private async Task<RecipeSource> SelectVerifiedBaselineAsync(IReadOnlyList<FullSourceBaselineDefinition> definitions,
        CancellationToken ct, ReleaseRecipeManifest? recipe, IReadOnlySet<string>? retainedTargetPaths,
        Action<LogMessage>? reportPreparation, Guid? installationId, IReadOnlySet<string>? prepatchInputs = null)
    {
        var profile = installationId is { } id ? Entry(id) : null;
        InvalidDataException? archiveCoverageFailure = null;
        bool windows = _os.IsWindows();
        ReleaseRecipeManifest? stockRecipe = windows ? recipe : null;
        foreach (var definition in definitions)
        {
            StockBaselineManifest stock = StockBaselineManifest.FromJson(definition.Manifest);
            // Patch staging needs only the recipe inputs. Stock ownership and backup preparation still use the full tree.
            var inputs = prepatchInputs is not null
                ? new StockBaselineManifest(stock.BaselineIdentity, stock.Provenance,
                    stock.Files.Where(file => prepatchInputs.Contains(file.Path)), stock.Directories)
                : stockRecipe is null ? stock : ReleaseRecipePipeline.GetRecipeInputContract(stockRecipe, stock, retainedTargetPaths);
            bool projected = stockRecipe is not null || prepatchInputs is not null;
            if (profile?.SelectedStockSourceFolder is { } chosen)
            {
                string install = InstallRoot(profile);
                try
                {
                    if (!Overlaps(chosen, install) && await TreeMatchesAsync(chosen, inputs, ct, externalStock: true))
                        return new RecipeSource(stock, chosen, Projected: projected);
                }
                catch (Exception failure) when (IsUnavailableStockSource(failure))
                {
                    // A stale folder must not block verified cache inputs or the replacement prompt.
                }
            }
            string root = BaselineRoot(stock);
            // A tree an earlier build kept for this contract moves into place before anything needs the space to copy it.
            if (await AdoptSupersededBaselineAsync(stock, inputs, root, ct))
                return new RecipeSource(stock, root, Projected: projected);
            IReadOnlyList<StockBaselineFile> filesToCopy = inputs.Files;
            if (windows && !projected)
            {
                bool directoriesMatch = TreeDirectoriesMatch(root, inputs, ct);
                filesToCopy = await FindMissingCacheInputsAsync(root, filesToCopy, ct);
                if (directoriesMatch && filesToCopy.Count == 0)
                    return new RecipeSource(stock, root);
            }
            else if (await TreeMatchesAsync(root, inputs, ct))
            {
                return new RecipeSource(stock, root, Projected: projected);
            }
            if (projected)
            {
                foreach (var entry in _configuration.Config.Ksp2Installs.Where(IsSourceProfile))
                {
                    if (entry.FullSourceBaselineIdentity is { } identity && identity != stock.BaselineIdentity)
                        continue;
                    string installed = InstallRoot(entry);
                    if (await TreeMatchesAsync(installed, inputs, ct))
                        return new RecipeSource(stock, installed, Projected: true);
                }

                filesToCopy = await FindMissingCacheInputsAsync(root, filesToCopy, ct);
                if (filesToCopy.Count == 0)
                {
                    CreateDirectory(root);
                    CreateBaselineDirectories(root, inputs);
                    return new RecipeSource(stock, root, Projected: true);
                }
                foreach (var entry in _configuration.Config.Ksp2Installs.Where(IsSourceProfile))
                {
                    string installed = InstallRoot(entry);
                    string archive = At(installed, "uninstall.zip");
                    _paths.ValidateControlledPath(archive);
                    if (!_fs.File.Exists(archive))
                        continue;
                    try
                    {
                        CreateDirectory(root);
                        EnsureSpace(root, filesToCopy.Sum(file => file.Length));
                        CreateBaselineDirectories(root, inputs);
                        var requestedPaths = filesToCopy.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                        await CopyWindowsBaselineAsync(archive, installed, stock, root, ct, requestedPaths);
                        return new RecipeSource(stock, root, Projected: true);
                    }
                    catch (InvalidDataException failure)
                    {
                        archiveCoverageFailure = failure;
                        // Keep any files that completed before this source failed.
                        filesToCopy = await FindMissingCacheInputsAsync(root, filesToCopy, ct);
                        if (filesToCopy.Count == 0)
                            break;
                    }
                }
            }
            CreateDirectory(root);
            EnsureSpace(root, filesToCopy.Sum(file => file.Length));
            CreateBaselineDirectories(root, inputs);
            if (filesToCopy.Count != 0)
                reportPreparation?.Invoke(Loc.Message("Install.Preparation.PopulatingStockCache", filesToCopy.Count));
            using var cacheProgress = new FileWorkProgress(
                new InstallProgressMessage("Preparing the stock cache", "Install.Progress.PreparingStockCache"), filesToCopy.Count);
            foreach (var file in filesToCopy)
            {
                using var item = cacheProgress.BeginFile();
                string destination = At(root, file.Path);
                if (!windows && await MatchesAsync(destination, file, ct))
                {
                    item.Complete();
                    continue;
                }
                foreach (var entry in _configuration.Config.Ksp2Installs.Where(IsSourceProfile))
                {
                    string candidate = At(InstallRoot(entry), file.Path);
                    if (!await MatchesAsync(candidate, file, ct))
                        continue;
                    await CopyFileAsync(candidate, destination, file, ct);
                    break;
                }
                item.Complete();
            }
            cacheProgress.Dispose();
            if (await TreeMatchesAsync(root, inputs, ct))
                return new RecipeSource(stock, root, Projected: projected);
            if (projected)
                continue;
            foreach (var entry in _configuration.Config.Ksp2Installs.Where(IsSourceProfile))
            {
                string archive = At(InstallRoot(entry), "uninstall.zip");
                _paths.ValidateControlledPath(archive);
                if (!_fs.File.Exists(archive))
                    continue;
                if (windows)
                {
                    try
                    {
                        await CopyWindowsBaselineAsync(archive, InstallRoot(entry), stock, root, ct);
                    }
                    catch (InvalidDataException failure)
                    {
                        archiveCoverageFailure = failure;
                        continue;
                    }
                }
                else
                {
                    string restored = At(CacheRoot(), $"restore-{Guid.NewGuid():N}");
                    StockBaselineManifest archiveStock;
                    try
                    {
                        archiveStock = StockArchiveContract(archive, stock, ct);
                    }
                    catch (Exception failure) when (IsArchiveReadFailure(failure))
                    {
                        continue;
                    }
                    if (!await TryRestoreLinuxDonorAsync(archive, archiveStock, restored, ct))
                        continue;
                    try
                    {
                        foreach (StockBaselineFile file in stock.Files)
                            await CopyFileAsync(At(restored, file.Path), At(root, file.Path), file, ct);
                    }
                    finally
                    {
                        DeleteTrash(restored);
                    }
                }
                if (await TreeMatchesAsync(root, stock, ct))
                    return new RecipeSource(stock, root);
            }
        }
        if (profile is { KeepStockBackup: false } || profile?.SelectedStockSourceFolder is not null)
            throw MissingStockSource(profile.Id, definitions);
        if (archiveCoverageFailure is not null)
            ExceptionDispatchInfo.Capture(archiveCoverageFailure).Throw();
        // Exhaust reusable bytes before invoking a signed-in storefront download.
        foreach (var definition in definitions.Where(definition => definition.SteamDepots.Count != 0))
        {
            StockBaselineManifest stock = StockBaselineManifest.FromJson(definition.Manifest);
            string root = BaselineRoot(stock);
            await _steam().DownloadDepotsAsync(SteamDepotDownloader.KSP2_APP_ID,
                definition.SteamDepots.Select(depot => new SteamDepot(depot.DepotId, depot.ManifestId, 0)).ToArray(),
                root, new Progress<SteamDownloadProgress>(_ => { }), ct);
            if (!await TreeMatchesAsync(root, stock, ct))
                throw new InvalidDataException("Steam download differs from the publisher-pinned complete stock contract.");
            return new RecipeSource(stock, root);
        }
        if (profile is not null)
            throw MissingStockSource(profile.Id, definitions);
        throw new InvalidDataException("No supported complete baseline is available from verified local files, a full archive or configured Steam depot selectors.");
    }

    /// <summary>Normalize a selected source before saving it. Stock verification still checks all required bytes.</summary>
    /// <param name="fileSystem">The launcher's filesystem.</param>
    /// <param name="folder">The selected folder or command-line path.</param>
    /// <param name="install">The installation being changed.</param>
    /// <returns>A separate, controlled local directory, or null if the candidate is unusable.</returns>
    public static string? ResolveStockSourceFolder(IFileSystem fileSystem, string folder, string? install)
    {
        if (string.IsNullOrWhiteSpace(install) || string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            string source = fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(folder));
            var paths = new InstallTransactionEngine(fileSystem, validateFileStreams: fileSystem is RealFileSystem ? null : _ => { });
            return !paths.PathsOverlap(source, install) && fileSystem.Directory.Exists(source) ? source : null;
        }
        catch (Exception failure) when (IsUnavailableStockSource(failure))
        {
            return null;
        }
    }

    internal static bool IsUnavailableStockSource(Exception failure) =>
        failure is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private InvalidDataException MissingStockSource(Guid id, IReadOnlyList<FullSourceBaselineDefinition> definitions)
    {
        var storefronts = definitions.Select(definition => OriginalStockDistribution(StockBaselineManifest.FromJson(definition.Manifest), _zip))
            .Distinct().ToArray();
        return MissingStockSource(id, storefronts.Contains(Distribution.Steam) ? Distribution.Steam :
            storefronts.Length == 1 ? storefronts[0] : null);
    }

    internal static InvalidDataException MissingStockSource(Guid id, Distribution? storefront)
    {
        var instructions = storefront switch
        {
            Distribution.Steam => Loc.Message("Install.StockSource.Required"),
            Distribution.Epic => Loc.Message("Install.StockSource.Epic"),
            Distribution.Portable => Loc.Message("Install.StockSource.Portable"),
            _ => Loc.Message("Install.StockSource.Original")
        };
        var error = instructions.ToException(message => new InvalidDataException(message));
        error.Data["MissingStockSource"] = id;
        if (storefront != Distribution.Steam)
            error.Data["StockFolderOnly"] = true;
        return error;
    }

    private StockBaselineManifest StockArchiveContract(string archive, StockBaselineManifest expected, CancellationToken ct)
    {
        if (!_os.IsNativeUnix() || expected.HasUnixMetadata || _archive.ReadEmbeddedManifest(archive, ct) is not { } bytes)
            return expected;
        var stored = StockBaselineManifest.FromJson(bytes);
        // The archive supplies only local permission metadata. The publisher still supplies every expected byte.
        if (!stored.Directories.SequenceEqual(expected.Directories) ||
            !stored.Files.Select(file => file with { UnixMode = null }).SequenceEqual(expected.Files))
            throw new InvalidDataException("The archive does not contain the published stock file contract.");
        return stored;
    }

    private async Task<IReadOnlyList<StockBaselineFile>> FindMissingCacheInputsAsync(string root,
        IReadOnlyList<StockBaselineFile> files, CancellationToken ct)
    {
        if (!_fs.Directory.Exists(root))
            return files;

        var missing = new List<StockBaselineFile>();
        foreach (var file in files)
        {
            if (!await MatchesAsync(At(root, file.Path), file, ct))
                missing.Add(file);
        }
        return missing;
    }

    private Task CopyWindowsBaselineAsync(string archive, string install, StockBaselineManifest stock, string destination,
        CancellationToken ct, IReadOnlySet<string>? requestedPaths = null)
    {
        ValidateStockInputPaths(install, stock);
        return _archive.ReadAvailableSourcesAsync(archive, install, stock,
            async (file, input, token) =>
            {
                string path = At(destination, file.Path);
                if (!await MatchesAsync(path, file, token))
                    await WriteCacheCandidateAsync(input, path, file, token);
            }, ct,
            requestedPaths: requestedPaths);
    }

    private void CreateBaselineDirectories(string root, StockBaselineManifest stock)
    {
        foreach (string directory in stock.Directories)
        {
            CreateDirectory(At(root, directory));
            if (stock.HasUnixMetadata)
                StockArchive.ApplyUnixPermissions(_fs, At(root, directory), stock.UnixDirectoryModes[directory]);
        }
    }

    private void ValidateStockInputPaths(string root, StockBaselineManifest stock)
    {
        _paths.ValidateControlledPath(root);
        foreach (string path in stock.Files.Select(file => file.Path).Concat(stock.Directories))
        {
            _paths.ValidateControlledPath(At(root, path));
        }
    }

    private async Task<StockBaselineFile> ObserveArchiveAsync(string path, CancellationToken ct)
    {
        _paths.ValidateControlledPath(path);
        await using FileSystemStream input = _fs.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 130L * 1024 * 1024 * 1024)
            throw new InvalidDataException("Existing backup exceeds its byte budget.");
        return new StockBaselineFile(path, input.Length, Convert.ToHexString(await SHA256.HashDataAsync(input, ct)));
    }

    private async Task<StockBaselineManifest> CanonicalArchiveOwnershipAsync(string root, StockBaselineManifest stock,
        FullSourceReleaseDescriptor descriptor, Ksp2InstallEntry entry, CancellationToken ct)
    {
        var published = Ownership(StockBaselineManifest.FromJson(descriptor.TargetManifest), entry);
        if (await TreeMatchesAsync(root, published, ct))
            return published;
        return Ownership(stock, entry);
    }

    private static StockBaselineManifest Ownership(StockBaselineManifest stock, Ksp2InstallEntry entry)
    {
        string[] files = entry.FullSourceRetainedUnownedFiles.ToArray();
        string[] directories = entry.FullSourceUnownedDirectories.ToArray();
        _ = new StockBaselineManifest("explicit-exclusions", "configured initial ownership exclusions",
            files.Select(path => new StockBaselineFile(path, 0, new string('0', 64))), directories);
        if (files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            directories.Distinct(StringComparer.OrdinalIgnoreCase).Count() != directories.Length)
            throw new InvalidDataException("Initial ownership exclusions are duplicated.");
        return new StockBaselineManifest(stock.BaselineIdentity, stock.Provenance,
            stock.Files.Where(file => !files.Contains(file.Path, StringComparer.Ordinal)), stock.Directories,
            stock.HasUnixMetadata ? stock.UnixDirectoryModes : null);
    }

    private async Task<bool> TreeMatchesAsync(string root, StockBaselineManifest manifest, CancellationToken ct, bool externalStock = false,
        Action<string>? mismatchPath = null)
    {
        if (!TreeDirectoriesMatch(root, manifest, ct, externalStock, mismatchPath))
            return false;

        using var files = new FileWorkProgress(
            new InstallProgressMessage("Verifying local game files", "Install.Progress.VerifyingLocalGameFiles"), manifest.Files.Count);
        if (_fs is RealFileSystem && manifest.Files.Count >= 64)
        {
            int mismatch = 0;
            var listings = new InstallTransactionEngine.StablePathListings();
            await Parallel.ForEachAsync(manifest.Files, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = ct
            }, async (file, token) =>
            {
                if (Volatile.Read(ref mismatch) != 0)
                    return;
                using var item = files.BeginFile();
                if (!await MatchesAsync(At(root, file.Path), file, token, listings, externalStock))
                {
                    if (Interlocked.Exchange(ref mismatch, 1) == 0)
                        mismatchPath?.Invoke(file.Path);
                }
                item.Complete();
            });
            return mismatch == 0;
        }

        foreach (var file in manifest.Files)
        {
            using var item = files.BeginFile();
            if (!await MatchesAsync(At(root, file.Path), file, ct, externalStock: externalStock))
            {
                mismatchPath?.Invoke(file.Path);
                return false;
            }
            item.Complete();
        }
        return true;
    }

    private bool TreeDirectoriesMatch(string root, StockBaselineManifest manifest, CancellationToken ct, bool externalStock = false,
        Action<string>? mismatchPath = null)
    {
        _paths.ValidateControlledPath(root);
        if (!_fs.Directory.Exists(root))
            return false;
        foreach (string directory in manifest.Directories)
        {
            ct.ThrowIfCancellationRequested();
            string path = At(root, directory);
            _paths.ValidateControlledPath(path);
            if (!_fs.Directory.Exists(path) ||
                manifest.HasUnixMetadata && !StockArchive.UnixPermissionsMatch(_fs, path, manifest.UnixDirectoryModes[directory], externalStock))
            {
                mismatchPath?.Invoke(directory);
                return false;
            }
        }
        return true;
    }

    private async Task<bool> MatchesAsync(string path, StockBaselineFile expected, CancellationToken ct,
        InstallTransactionEngine.StablePathListings? listings = null, bool externalStock = false)
    {
        ct.ThrowIfCancellationRequested();
        if (listings is null)
            _paths.ValidateControlledPath(path);
        else
            _paths.ValidateStableControlledPath(path, listings);
        if (!_fs.File.Exists(path) || _fs.FileInfo.New(path).Length != expected.Length)
            return false;
        await using var input = _fs.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, ct)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase) &&
            (expected.UnixMode is null || StockArchive.UnixPermissionsMatch(_fs, path, expected.UnixMode.Value, externalStock));
    }

    private async Task CopyFileAsync(string source, string destination, StockBaselineFile expected, CancellationToken ct)
    {
        if (await MatchesAsync(destination, expected, ct))
            return;
        _paths.ValidateControlledPath(source);
        if (!_fs.File.Exists(source) || _fs.FileInfo.New(source).Length != expected.Length)
            throw new InvalidDataException("A prepared download or reused baseline file differs from its independent contract.");
        await using var input = _fs.FileStream.New(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        await WriteCacheCandidateAsync(input, destination, expected, ct);
    }

    private async Task WriteCacheCandidateAsync(Stream input, string destination, StockBaselineFile expected, CancellationToken ct)
    {
        CreateDirectory(_fs.Path.GetDirectoryName(destination)!);
        string candidates = At(CacheRoot(), "copy-candidates");
        CreateDirectory(candidates);
        string candidate = At(candidates, Guid.NewGuid().ToString("N"));
        _paths.ValidateControlledPath(candidate);
        await using (var output = _fs.FileStream.New(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
        {
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                long written = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) != 0)
                {
                    if (written + read > expected.Length)
                        throw new InvalidDataException("A preparation input grew beyond its independent file bound. Candidate retained.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    written += read;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
            await output.FlushAsync(ct);
        }
        if (expected.UnixMode is not null)
            StockArchive.ApplyUnixPermissions(_fs, candidate, expected.UnixMode.Value);
        if (!await MatchesAsync(candidate, expected, ct))
            throw new InvalidDataException("A source file changed during preparation. Candidate evidence was retained.");
        _paths.ValidateControlledPath(destination);
        StockArchive.PublishFile(_fs, candidate, destination, _fs.File.Exists(destination));
    }

    private PatchDownloadRequest Request(FeedInfo feed, string url, long length, string sha256, string version, bool hasMirror)
    {
        string storage = At(CacheRoot(), "downloads");
        string patches = At(storage, "patches");
        CreateDirectory(patches);
        string completed = At(patches, $"{sha256.ToUpperInvariant()}.patch");
        foreach (string path in new[] { completed, completed + ".partial", completed + ".tmp" })
        {
            _paths.ValidateControlledPath(path);
        }
        return new PatchDownloadRequest(feed, new ReleasePatch
        {
            Version = version, Requires = new PatchRequirement(), ReleasedAt = DateTime.MinValue,
            Url = url, Size = length, ChecksumSha256 = sha256
        }, storage) { HasRecipeMirror = hasMirror };
    }

    private FullSourceReleaseIdentity Identity(AuthorityRelease release)
    {
        var descriptor = release.Descriptor;
        string normalized = descriptor.GetNormalizedTargetManifestSha256();
        return new FullSourceReleaseIdentity(descriptor.ReleaseId, descriptor.Channel, descriptor.Version, normalized, release.Authority)
        {
            PublishedManifestSha256 = normalized.Equals(descriptor.TargetManifestSha256, StringComparison.OrdinalIgnoreCase)
                ? null : descriptor.TargetManifestSha256.ToUpperInvariant()
        };
    }

    private (string Url, bool HasPublicMirrors) ArtifactUrl(string r2Url, string githubUrl)
    {
        // The feed validator already checked both HTTPS marker names. Private feeds can repeat one location.
        // Keep only the selected URL so switching mirrors requires authenticating the release again.
        string selected = _configuration.Config.PatchDownloadSource == PatchDownloadSource.R2 ? r2Url : githubUrl;
        var github = new Uri(githubUrl);
        bool mirrored = new Uri(r2Url).GetLeftPart(UriPartial.Authority) == LauncherConfig.R2_MANIFEST_BASE_URL &&
            github.AbsoluteUri.StartsWith($"{LauncherConfig.PUBLIC_REPOSITORY}/", StringComparison.OrdinalIgnoreCase) &&
            github.Segments is ["/", _, _, "releases/", "download/", { Length: > 1 }, _];
        return (selected, mirrored);
    }

    private string BaselineRoot(StockBaselineManifest stock) => At(CacheRoot(), $"baselines/{Digest(stock.ToJson())}");

    private string CacheRoot()
    {
        string root = At(_configuration.GetLocalStorageDirectory(), "full-source-preparation-v1");
        _paths.ValidateControlledPath(root);
        foreach (var entry in _configuration.Config.Ksp2Installs)
        {
            if (!string.IsNullOrWhiteSpace(entry.ExePath) && _fs.Path.IsPathFullyQualified(entry.ExePath) && _fs.Path.GetDirectoryName(entry.ExePath) is { } install &&
                _paths.OverlapsProfileDirectory(root, install))
                throw new InvalidDataException("Preparation storage overlaps a configured installation.");
        }
        return root;
    }

    private bool CanRetirePreparationStages => _os.IsWindows() || _os.IsNativeUnix();

    private FileSystemStream Lease() => Lease(null, CancellationToken.None);

    private FileSystemStream Lease(AuthorityRelease? release, CancellationToken ct)
    {
        string root = CacheRoot();
        CreateDirectory(root);
        string path = At(root, ".preparation.lock");
        _paths.ValidateControlledPath(path);
        FileSystemStream lease = _fs.FileStream.New(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // Under the lease, so no other preparation is using what an earlier run left in the trash folder.
            SweepTrash();
            if (CanRetirePreparationStages)
            {
                SweepTrackedStages(root, ct);
                // macOS has always recorded ownership. Never adopt unrelated unmarked folders there.
                if (release is not null && !_os.IsNativeMacOS())
                    SweepLegacyStages(root, release.TrustedStageManifests, ct);
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private void RequireCacheChild(string path, string folder)
    {
        _paths.ValidateControlledPath(path);
        string parent = At(CacheRoot(), folder);
        if (!path.StartsWith(parent + _fs.Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            _fs.Path.GetDirectoryName(path) != parent)
            throw new InvalidDataException("Prepared input is outside its controlled cache stage.");
    }

    private Ksp2InstallEntry Entry(Guid id) => _configuration.Config.Ksp2Installs.Single(entry => entry.Id == id && id != Guid.Empty);

    private bool IsSourceProfile(Ksp2InstallEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.ExePath) && _fs.Path.IsPathFullyQualified(entry.ExePath) &&
        _fs.Path.GetFileName(entry.ExePath) == Ksp2Install.KSP2_EXE_NAME &&
        _fs.Path.GetDirectoryName(entry.ExePath) is { } directory && _paths.ProtectedProfileDirectory(directory) == directory;

    private string InstallRoot(Ksp2InstallEntry entry)
    {
        _paths.ValidateControlledPath(entry.ExePath);
        if (_fs.Path.GetFileName(entry.ExePath) != Ksp2Install.KSP2_EXE_NAME)
            throw new InvalidDataException("The configured executable is not a KSP2 installation identity.");
        return _fs.Path.GetDirectoryName(entry.ExePath)!;
    }

    private void CreateDirectory(string path)
    {
        _paths.ValidateControlledPath(path);
        StockArchive.CreateDirectory(_fs, path);
    }

    private void EnsureSpace(string path, long bytes)
    {
        DiskSpaceService.Check(_space, path, checked(bytes + PREPARATION_RESERVE_BYTES), "Install.Disk.Download");
    }

    private void EnsureSupported()
    {
        if (!_os.IsWindows() && !_os.IsNativeUnix())
            throw new PlatformNotSupportedException("Full-source preparation requires a verified Windows, Linux or Apple Silicon macOS host adapter.");
    }

    private string At(string root, string path) => _fs.Path.Combine(root, path.Replace('/', _fs.Path.DirectorySeparatorChar));
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private bool Overlaps(string left, string right) => _paths.PathsOverlap(left, right);
}
