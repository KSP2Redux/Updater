using Ksp2Redux.Tools.BundleConversion.Bundles;
using System.Buffers;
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

    private record AuthorityRelease(FeedInfo Feed, ReleasePatch Patch, string Authority, string Channel)
    {
        // A listed release can still name its hosted descriptor. ReadDescriptorAsync reads it for a selected release.
        internal FullSourceReleaseDescriptor Descriptor => Patch.FullSource
            ?? throw new InvalidOperationException("The release descriptor has not been read.");
        internal IReadOnlyList<byte[]> TrustedStageManifests { get; init; } = [];
        // Every Omni release the same feed lists in this channel.
        internal IReadOnlyList<AuthorityRelease> Listed { get; init; } = [];
        internal RecipeArtifact? LegacyRecipe { get; init; }
        internal InstallTransactionEngine.ReadPins? VerifiedInputs { get; init; }
        internal long? StockScanStarted { get; init; }
        internal bool ApplyImmediately { get; init; }
    }

    internal sealed record RecipeArtifact(string Url, string Marker, string Sha256, string PackPrefix, ReleaseRecipeManifest Manifest,
        bool HasMirror)
    {
        // The updates of skipped builds that were combined into this recipe, oldest first. Their packs follow each other
        // in the recipe. Empty for a recipe that was published as it is.
        internal IReadOnlyList<CombinedUpdate> Updates { get; init; } = [];

        internal (string Url, bool HasMirror) Pack(int index)
        {
            foreach (var update in Updates)
            {
                if (index < update.PackCount)
                    return (PackUrl(update.Url, update.PackPrefix, index), update.HasMirror);
                index -= update.PackCount;
            }
            return (PackUrl(Url, PackPrefix, index), HasMirror);
        }

        private static string PackUrl(string marker, string prefix, int index) =>
            new Uri(new Uri(marker), $"{prefix}pack-{index:D6}.bin").AbsoluteUri;
    }
    internal record RecipeSource(StockBaselineManifest Contract, string Root, Guid? InstalledId = null, bool Projected = false)
    {
        internal string? PublishedSourceSha256 { get; init; }
        internal ReleaseRecipeSourceOverlay? Overlay { get; init; }
        internal StockBaselineManifest? CachedOriginal { get; init; }
        internal (StockBaselineManifest Current, long ScanStarted, FullSourceReleaseIdentity? Release)? VerifiedLive { get; init; }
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
    /// <param name="log">The diagnostic log for temporary file cleanup.</param>
    public FullSourcePreparationService(IFileSystem fileSystem, ILauncherConfigService configuration,
        IManifestReleasesFeedProviderService feeds, IPatchDownloadService downloads, Func<ISteamDepotDownloader> steam,
        IZipFileService zip, IDiskSpaceService space, IOperatingSystemService os,
        Action<string>? validateFileStreams = null, ILogService? log = null)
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
        _paths = new InstallTransactionEngine(fileSystem, space.GetAvailableFreeSpace, validateFileStreams: validateFileStreams)
        {
            CleanupLog = log is null ? null : message => log.Info(message, member: nameof(InstallTransactionEngine.CleanupLog))
        };
        _archive = new StockArchive(fileSystem, zip, availableSpace: space.GetAvailableFreeSpace) { CleanupLog = _paths.CleanupLog };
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
        RecipeArtifact? legacyRecipe = null, Func<StockBaselineManifest, ManagedInstallBudget>? preflightUpdate = null,
        bool applyImmediately = false) =>
        FetchSelectedPlanCoreAsync(plan, installationId, hasCatalog, installedRelease, ct, downloadProgress,
            reportPreparation, prepareBackup, preflight, ownStage: true, legacyRecipe: legacyRecipe, preflightUpdate: preflightUpdate,
            applyImmediately: applyImmediately);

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
            var space = EstimateConversionSpace(installationId, descriptor, prepatch, ct, recipe.Manifest, restoreGrowth,
                legacyZipBytes, rollbackBytes, cached);
            if (space.CacheBytes > 0)
                DiskSpaceService.Check(_space, At(CacheRoot(), "stages"), space.CacheBytes, "Install.Disk.Download", log);
            DiskSpaceService.Check(_space, InstallRoot(Entry(installationId)), space.InstallBytes, "Install.Disk.Install", log);
            await ConfirmConversionAsync(plan, installationId, descriptor, log, ct, space);
            return recipe;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConfirmConversionAsync(InstallPlan plan, Guid id, FullSourceReleaseDescriptor descriptor,
        Action<LogMessage>? log, CancellationToken ct, InstallPlan.OmniConversion? legacySpace = null)
    {
        ct.ThrowIfCancellationRequested();
        bool keepBackup = Entry(id).KeepStockBackup;
        log?.Invoke(Loc.Message(keepBackup ? "Install.FirstConversion.WithBackup" : "Install.FirstConversion.WithoutBackup"));
        if (plan.ConfirmConversionAsync is not { } confirm)
            return;
        // On fresh stock, ask before a potentially long scan or any private patching.
        // The exact transaction and cache growth are checked once the storefront is verified.
        var estimate = legacySpace ?? EstimateConversionSpace(id, descriptor, ReleaseManifestValidator.GetPrepatchBaseline(descriptor), ct);
        if (!await confirm(estimate) || Entry(id).KeepStockBackup != estimate.KeepStockBackup)
            throw new OperationCanceledException(ct);
        ct.ThrowIfCancellationRequested();
    }

    private async Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)> FetchSelectedPlanCoreAsync(
        InstallPlan plan, Guid installationId, bool hasCatalog, FullSourceReleaseIdentity? installedRelease,
        CancellationToken ct, Action<long, long>? downloadProgress, Action<LogMessage>? reportPreparation, bool prepareBackup,
        Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = null, bool ownStage = false,
        RecipeArtifact? legacyRecipe = null, Func<StockBaselineManifest, ManagedInstallBudget>? preflightUpdate = null,
        bool applyImmediately = false)
    {
        string advice = REFRESH_RELEASE;
        try
        {
            plan.UpdateRoute = null;
            AuthorityRelease release = await ResolveSelectedPlanAsync(plan, ct);
            advice = "Install.Error.PreparationFailed";
            // A rolled-back first conversion can leave a catalog with stock files
            // and no published release. The player still needs the backup choice.
            if (legacyRecipe is null && installedRelease is null && !plan.IsFullSourceRepair)
                await ConfirmConversionAsync(plan, installationId, release.Descriptor, reportPreparation, ct);
            if (!hasCatalog)
            {
                plan.UpdateRoute = FullSourceUpdateRoute.Stock;
                return await PrepareInitialInstallAsync(release with { LegacyRecipe = legacyRecipe }, installationId, ct,
                    downloadProgress, reportPreparation, prepareBackup, preflight, ownStage, applyImmediately);
            }
            var budget = preflightUpdate?.Invoke(StockBaselineManifest.FromJson(release.Descriptor.TargetManifest));
            // The catalog we are replacing is independent of the folder supplying recipe inputs.
            // Bind even a fallback through a different stock donor to the preflight generation.
            string? expectedRoot = applyImmediately && ownStage && budget is not null ? InstallRoot(Entry(installationId)) : null;
            using var inputs = ownStage && !plan.IsFullSourceRepair && budget is not null && _paths.IsNativeWindows
                ? _paths.SelectReadPins((InstallRoot(Entry(installationId)), budget.Current.Files))
                : null;
            var prepared = await PrepareTargetAsync(release with { VerifiedInputs = inputs, ApplyImmediately = applyImmediately },
                ct, downloadProgress, installationId,
                plan.IsFullSourceRepair ? null : installedRelease, plan.IsFullSourceRepair,
                reportPreparation: reportPreparation, ownStage: ownStage, budget: budget, plan: plan);
            if (budget is { VerifiedBackupSource: { } folder, NewBackup: { } stock })
                prepared = prepared with { VerifiedBackupSource = (folder, stock) };
            if (expectedRoot is not null && budget is not null && prepared.StageLease is not null)
                prepared = prepared with { ExpectedGeneration = (budget.InstallationId, expectedRoot, Digest(budget.Current.ToJson()), installedRelease) };
            return (prepared, null);
        }
        catch (Exception failure) when (legacyRecipe is null && failure is not OperationCanceledException)
        {
            // Legacy rollback reports its own outcome. Only the underlying cause can add advice there.
            failure.Data[PREPARATION_ADVICE] ??= advice;
            throw;
        }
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
        Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = null, bool ownStage = false, bool applyImmediately = false)
    {
        if (release.LegacyRecipe is null)
            await SweepLegacyStagesBeforeStockAsync(release, ct);
        reportPreparation?.Invoke(Loc.Message("Install.Preparation.CheckingStock"));
        InstallTransactionEngine.ReadPins? inputs = null;
        try
        {
            FullSourceStockPreparation stock;
            long scanStarted = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (RecipePerformance.Measure("install-stock-admission"))
                stock = await PrepareStockAsync(installationId, [release], ct,
                    ownStage && _paths.IsNativeWindows ? SelectInputs : null);
            preflight?.Invoke(stock, StockBaselineManifest.FromJson(release.Descriptor.TargetManifest));
            bool recheckStock = applyImmediately && ownStage && _os.IsNativeUnix() && stock.ExistingArchive is null &&
                stock.SourceRoot == InstallRoot(Entry(installationId)) && SameFiles(stock.Stock, stock.CurrentOwned);
            var target = await PrepareTargetAsync(release with
                {
                    VerifiedInputs = inputs, StockScanStarted = recheckStock ? scanStarted : null,
                    ApplyImmediately = applyImmediately
                },
                ct, downloadProgress, installationId,
                stockPreparation: stock, reportPreparation: reportPreparation, prepareBackup: prepareBackup, ownStage: ownStage);
            if (applyImmediately && target.StageLease is not null && inputs is { Held.IsEmpty: false })
            {
                target = target with { StockInputs = inputs };
                inputs = null;
            }
            return (target, stock);
        }
        finally
        {
            // Only the single-use launcher stage can take ownership of the handles.
            inputs?.Dispose();
        }

        InstallTransactionEngine.ReadPins? SelectInputs(string root, StockBaselineManifest owned)
        {
            inputs?.Dispose();
            return inputs = _paths.SelectReadPins((root, owned.Files));
        }
    }

    private async Task<FullSourcePreparedTarget> PrepareTargetAsync(AuthorityRelease release, CancellationToken ct,
        Action<long, long>? downloadProgress,
        Guid? installationId = null, FullSourceReleaseIdentity? installedRelease = null, bool repair = false,
        FullSourceStockPreparation? stockPreparation = null, Action<LogMessage>? reportPreparation = null, bool prepareBackup = false,
        bool ownStage = false, ManagedInstallBudget? budget = null, InstallPlan? plan = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using FileSystemStream lease = await Task.Run(() => Lease(stockPreparation is null ? release : null, ct), ct);
            FullSourceReleaseDescriptor descriptor = release.Descriptor;
            // Only an immediate apply checks these same bytes and native modes again under the installation lease.
            var live = release.ApplyImmediately && ownStage && !repair && _os.IsNativeUnix() &&
                budget is { Repair: false, Current.HasUnixMetadata: true } && budget.InstallationId == installationId
                ? budget.Current : null;
            long markerBytes = 0;
            RecipeArtifact? stock = null;
            // A missing marker can arrive after others in the batch have completed. Carry their
            // progress into the full release instead of resetting the download counter to zero.
            void UpdateMarkerProgress(long bytes, long total)
            {
                markerBytes = bytes;
                downloadProgress?.Invoke(bytes, total);
            }

            if (installationId is { } id && installedRelease is not null)
            {
                var update = descriptor.UpdateArtifacts?.FirstOrDefault(candidate => installedRelease.MatchesManifestDigest(candidate.SourceDigest));
                string? inline = descriptor.UpdateSourceDigests?.FirstOrDefault(installedRelease.MatchesManifestDigest);
                if (update is not null || inline is not null)
                    reportPreparation?.Invoke(Loc.Message("Install.Preparation.CheckingDirectUpdate"));

                if (update is not null &&
                    await TryReadDirectUpdateAsync(release, update, UpdateMarkerProgress, reportPreparation, ct) is { } direct)
                {
                    markerBytes = update.MarkerSize;
                    if (await TryUpdateAsync(direct, update.SourceDigest) is { } result)
                        return result;
                }
                if (inline is not null)
                {
                    // The full release can include its own direct update. Read this marker only once.
                    stock = await ReadFullReleaseAsync();
                    if (await TryUpdateAsync(stock, inline) is { } result)
                        return result;
                }
                else if (update is null &&
                    await FindSkippedUpdatesAsync(release, installedRelease.MatchesManifestDigest, ct, reportPreparation) is { Count: > 0 } skipped &&
                    await TryCombineUpdatesAsync(release, skipped, UpdateMarkerProgress, reportPreparation, ct) is { } combined)
                {
                    markerBytes = skipped.Sum(step => step.Update.MarkerSize);
                    if (await TryUpdateAsync(combined, skipped[0].Update.SourceDigest) is { } result)
                        return result;
                }

                async Task<FullSourcePreparedTarget?> TryUpdateAsync(RecipeArtifact artifact, string sourceDigest)
                {
                    var installed = ReleaseRecipePipeline.GetSourceContract(artifact.Manifest, sourceDigest);
                    var source = await VerifyInstalledRecipeSourceAsync(id, installed, installedRelease, sourceDigest, ct,
                        release.VerifiedInputs, live);
                    if (source is null)
                    {
                        reportPreparation?.Invoke(Loc.Message("Install.Preparation.IncompatibleUpdateSource"));
                        return null;
                    }
                    bool combined = artifact.Updates.Count > 0;
                    if (plan is not null)
                        plan.UpdateRoute = combined ? FullSourceUpdateRoute.Combined : FullSourceUpdateRoute.Direct;
                    reportPreparation?.Invoke(Loc.Message(combined ? "Install.Preparation.CombinedUpdate" : "Install.Preparation.DirectUpdate"));
                    return await PrepareArtifactAsync(release, artifact, source, markerBytes, downloadProgress, ct,
                        installationId, reportPreparation: reportPreparation, ownStage: ownStage, budget: budget);
                }
            }

            async Task<RecipeArtifact> ReadFullReleaseAsync()
            {
                var artifact = await InspectArtifactAsync(release, ArtifactUrl(descriptor.R2ArtifactUrl, descriptor.GitHubArtifactUrl),
                    release.Patch.Size, release.Patch.ChecksumSha256, "", markerBytes, descriptor.DownloadBytes, downloadProgress, ct);
                markerBytes += release.Patch.Size;
                ReleaseRecipePipeline.ValidateFeedArtifact(artifact.Manifest, descriptor, release.Patch.Size);
                return artifact;
            }

            ct.ThrowIfCancellationRequested();
            if (plan is not null)
                plan.UpdateRoute = FullSourceUpdateRoute.Stock;
            stock ??= await ReadFullReleaseAsync();
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.PreparingStock"));
            // A stock donor cannot prove the live generation that apply will replace. A first
            // install can also leave a catalog owning stock after rollback, with no release yet.
            var prepatch = ReleaseManifestValidator.GetPrepatchBaseline(descriptor);
            RecipeSource? source = null;
            var current = repair ? null : budget?.Current;
            string? verifiedRoot = null;
            long scanStarted = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (current is not null && installationId is { } managedId)
            {
                verifiedRoot = InstallRoot(Entry(managedId));
                await VerifyManagedUpdateSourceAsync(verifiedRoot, current, ct, fromStock: installedRelease is null,
                    pins: installedRelease is null ? release.VerifiedInputs : null);
                // For a retry after rollback, prepatch selection can compare the verified
                // files to the complete original storefront contract without a second scan.
                if (installedRelease is null && prepatch is not null &&
                    (_os.IsWindows() || _os.IsNativeUnix() && current.HasUnixMetadata && !prepatch.HasUnixMetadata))
                    source = new RecipeSource(current, verifiedRoot)
                    {
                        VerifiedLive = live is null ? null : (live, scanStarted, null)
                    };
                if (installedRelease is null && prepatch is null)
                {
                    // Reuse the stock scan only for a complete published baseline. Ownership
                    // alone can omit retained files that the recipe needs.
                    byte[] contract = current.ToJson();
                    if (descriptor.Baselines.Any(baseline => baseline.Manifest.AsSpan().SequenceEqual(contract)))
                        source = new RecipeSource(current, verifiedRoot, Projected: _os.IsWindows());
                }
            }

            // Repair compares the target with the live files because the previous generation
            // can be damaged. Linux preflight also supplies the required permissions.
            FullSourceTargetRetention? retention = null;
            var linuxTarget = release.ApplyImmediately && ownStage ? budget?.LinuxTarget : null;
            if ((repair || installedRelease is not null) && installationId is { } retainingId && (_os.IsWindows() || linuxTarget is not null))
            {
                string root = verifiedRoot ?? InstallRoot(Entry(retainingId));
                var owned = current?.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                var paths = new HashSet<string>(StringComparer.Ordinal);
                var files = (linuxTarget ?? StockBaselineManifest.FromJson(descriptor.TargetManifest)).Files;
                await CheckFilesAsync(files, files.Count, ct, async (file, listings, _, token) =>
                {
                    // Compare verified contracts without rereading owned files. Retained unowned
                    // files are absent from the ownership contract and need a live comparison.
                    bool retain = owned?.GetValueOrDefault(file.Path) is { } previous
                        ? previous == file
                        : await MatchesAsync(At(root, file.Path), file, token, listings);
                    if (retain)
                    {
                        lock (paths)
                            paths.Add(file.Path);
                    }
                    return true;
                });
                retention = new FullSourceTargetRetention(retainingId, paths.ToFrozenSet(StringComparer.Ordinal), installedRelease?.ManifestSha256);
            }
            // Normalized recipe inputs omit boot.config. Older exact copies still need a
            // source when the installed file no longer matches the published bytes.
            bool NeedsHistoricalBootSource(Guid id) =>
                descriptor.BootConfigSettings is null &&
                ReleaseRecipePipeline.GetHistoricalBootPackIndices(stock.Manifest) is null &&
                StockBaselineManifest.FromJson(descriptor.TargetManifest).DroppedBootConfig is { Length: <= BootConfigFile.MAX_BYTES } boot &&
                TryReadHistoricalBootFromSource(InstallRoot(Entry(id)), boot, ct) is null;

            // A separately requested recovery ZIP still requires complete storefront verification.
            if (prepatch is not null && release.ApplyImmediately && ownStage && retention is not null &&
                ReleaseRecipePipeline.GetRecipeInputContract(stock.Manifest, prepatch, retention.Paths).Files.Count == 0 &&
                !NeedsHistoricalBootSource(retention.InstallationId))
                source = new RecipeSource(prepatch, InstallRoot(Entry(retention.InstallationId)), Projected: true);
            else if (prepatch is not null)
                source = await PreparePrepatchSourceAsync(descriptor, prepatch, stock.Manifest, retention, stockPreparation, ct,
                    reportPreparation, installationId, ownStage, budget, source);
            else
                source ??= await SelectBaselineAsync(descriptor.Baselines, ct, stock.Manifest, retention?.Paths, reportPreparation, installationId);
            try
            {
                return await PrepareArtifactAsync(release, stock, source, markerBytes, downloadProgress, ct,
                    installationId, retention, reportPreparation, stockPreparation, prepareBackup, ownStage, budget);
            }
            finally
            {
                if (source.Overlay is { } overlay)
                {
                    var patch = new StockBaselineManifest(source.Contract.BaselineIdentity, source.Contract.Provenance,
                        source.Contract.Files.Where(file => overlay.Paths.Contains(file.Path)));
                    TryDiscardPrepatchCopy(CacheRoot(), overlay.Root, patch, CancellationToken.None);
                }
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
        bool hasMirror = HasMirror(release, source.HasPublicMirrors);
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

    private static bool HasMirror(AuthorityRelease release, bool hasPublicMirrors) =>
        hasPublicMirrors && release.Feed.PublicChannel == release.Descriptor.Channel;

    private async Task<FullSourcePreparedTarget> PrepareArtifactAsync(AuthorityRelease release, RecipeArtifact artifact,
        RecipeSource selection, long markerBytes, Action<long, long>? downloadProgress,
        CancellationToken ct, Guid? installationId, FullSourceTargetRetention? retention = null,
        Action<LogMessage>? reportPreparation = null, FullSourceStockPreparation? recoveryStock = null, bool prepareBackup = false,
        bool ownStage = false, ManagedInstallBudget? budget = null)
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
                    var profile = Entry(selectedId);
                    string install = InstallRoot(profile);
                    if (install != source)
                        bootBytes = TryReadHistoricalBootFromSource(install, historicalBoot, ct);
                    // Keep the cache for game files. Only the selected donor's boot.config
                    // needs to match the historical target when the live copy was edited.
                    if (bootBytes is null && installed is null && profile.SelectedStockSourceFolder is { } folder &&
                        source == BaselineRoot(contract) && ResolveStockSourceFolder(_fs, folder, install) is { } donor &&
                        donor != source)
                        bootBytes = TryReadHistoricalBootFromSource(donor, historicalBoot, ct);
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

        string cacheStages = At(CacheRoot(), "stages");
        CreateDirectory(cacheStages);
        string stages = StageDirectory(cacheStages, ownStage ? installationId : null);
        if (stages != cacheStages)
            CreateDirectory(stages);
        int[] requiredPacks = ReleaseRecipePipeline.GetRequiredPackIndices(manifest, contract, retainedPaths);
        bool separateBootArtifact = !ReferenceEquals(bootArtifact, artifact);
        if (bootPacks is not null && !separateBootArtifact)
            requiredPacks = requiredPacks.Union(bootPacks).Order().ToArray();
        int[] extraPacks = separateBootArtifact ? bootPacks! : [];
        var mainPacks = requiredPacks.Select(index => manifest.Packs[index]).ToArray();
        var bootOnlyPacks = extraPacks.Select(index => bootArtifact.Manifest.Packs[index]).ToArray();
        long mainBytes = markerBytes + PackDownloadBytes(mainPacks);
        long totalBytes = mainBytes + PackDownloadBytes(bootOnlyPacks);
        long cacheGrowth = EstimatePackCacheGrowth(mainPacks.Concat(bootOnlyPacks), ct);
        if (budget is null && installed is not null)
            budget = new ManagedInstallBudget(installed.InstallationId, installed.Manifest);
        bool buildRecovery = CheckPreparationSpace(cacheStages, stages, staged, targetContract,
            cacheGrowth, recoveryStock, budget, reportPreparation, ct);

        int packCount = requiredPacks.Length + extraPacks.Length;
        if (packCount != 0)
            reportPreparation?.Invoke(Loc.Message("Install.Preparation.ReleasePacks"));
        string stage = At(stages, Guid.NewGuid().ToString("N"));
        var backup = prepareBackup && buildRecovery
            ? SelectParallelBackup(stage, staged.TotalBytes, source, selection.Overlay is not null, recoveryStock, ct)
            : null;
        // The space check includes pending downloads, the stage and the optional archive.
        // Start both private writers under one receipt, after the original tree has been verified.
        bool overlapPacks = release.ApplyImmediately && ownStage && CanRetirePreparationStages &&
            !_os.IsNativeMacOS() && release.LegacyRecipe is null && retention is null && installed is null &&
            recoveryStock is { ExistingArchive: null } && installationId is { } owner && historicalBoot is null &&
            (backup is not null
                ? requiredPacks.Length > 0 && recoveryStock.RetainedUnownedFiles.Count == 0 && recoveryStock.UnownedDirectories.Count == 0
                : !buildRecovery && !Entry(owner).KeepStockBackup && requiredPacks.Length > 1);
        string?[] downloadedPacks = [];
        string?[]? bootEvidencePacks = null;
        async Task<string?[]> DownloadAsync(CancellationToken token, Action<int, string>? ready = null)
        {
            // Downloads have their own byte counter. Let the install bar show reconstruction.
            using var background = ready is null ? null : InstallProgressClock.EnterBackground();
            using var packs = new FileWorkProgress(
                new InstallProgressMessage("Preparing release packs", "Install.Progress.PreparingReleasePacks"),
                packCount, InstallProgressMessages.Packs);
            var paths = await DownloadPacksAsync(release, artifact, requiredPacks, markerBytes, totalBytes, downloadProgress, packs, token, ready);
            if (bootPacks is not null)
            {
                bootEvidencePacks = separateBootArtifact
                    ? await DownloadPacksAsync(release, bootArtifact, extraPacks, mainBytes, totalBytes, downloadProgress, packs, token)
                    : paths;
                bootBytes = _pipeline.ReadHistoricalBootConfig(bootArtifact.Manifest, bootEvidencePacks, token);
            }
            return paths;
        }
        if (!overlapPacks)
            downloadedPacks = await DownloadAsync(ct);
        var bootSettings = historicalBoot is null ? descriptor.BootConfigSettings
            : ReadHistoricalBootSettings(historicalBoot, bootBytes);
        // Pack downloads can consume space on the staging volume.
        if (!overlapPacks && packCount != 0)
            EnsureSpace(stages, staged.TotalBytes);
        Action<string>? detail = reportPreparation is null
            ? null : text => reportPreparation(InstallProgressLocalization.KnownMessage(text));
        FileSystemStream? stageLease = ownStage && CanRetirePreparationStages
            ? OpenStageLease(stage, staged, backup?.Stock, installationId)
            : null;

        StockBaselineManifest Reconstruct(CancellationToken token, Func<int, long, string>? waitForPack = null)
        {
            var pipeline = stageLease is null ? _pipeline : new ReleaseRecipePipeline(_pipeline)
            {
                VerifiedInputs = release.VerifiedInputs,
                InputsRecheckedAtApply = selection.VerifiedLive is { } managed
                    ? (source, managed.Current.WithoutUnixPermissions(), managed.ScanStarted)
                    : release.StockScanStarted is { } started && recoveryStock is not null
                        ? (recoveryStock.SourceRoot, recoveryStock.Stock, started) : null
            };
            if (waitForPack is not null)
                return pipeline.PrepareWhileDownloading(artifact.Marker, artifact.Sha256, descriptor.TargetManifestSha256,
                    waitForPack, source, contract, stage, token, projected, detail, selection.Overlay);
            if (artifact.Updates.Count != 0)
                return pipeline.PrepareCombined(manifest, descriptor.TargetManifestSha256, downloadedPacks, source, contract,
                    stage, token, retainedPaths, detail, selection.Overlay);
            if (installed is not null || projected)
                return pipeline.PrepareDownloadedFromRecipeInputs(artifact.Marker, artifact.Sha256,
                    descriptor.TargetManifestSha256, downloadedPacks, source, contract, stage, token, retainedPaths, detail,
                    selection.Overlay);
            return pipeline.PrepareDownloaded(artifact.Marker, artifact.Sha256,
                descriptor.TargetManifestSha256, downloadedPacks, source, contract, stage, token, retainedPaths, detail);
        }

        async Task<StockBaselineManifest> BuildAsync(CancellationToken token)
        {
            if (!overlapPacks)
                return await Task.Run(() => Reconstruct(token), token);
            var result = await ReconstructDuringDownloadAsync(requiredPacks, stages, DownloadAsync, Reconstruct, token);
            downloadedPacks = result.Packs;
            return result.Target;
        }

        PreparedStockArchive? preparedArchive = null;
        try
        {
            if (overlapPacks)
                reportPreparation?.Invoke(Loc.Message(backup is null
                    ? "Install.Preparation.BuildWhileDownloading" : "Install.Preparation.BuildAndBackUpWhileDownloading"));
            else
                reportPreparation?.Invoke(packCount != 0
                    ? Loc.Message(backup is null ? "Install.Preparation.PacksReady" : "Install.Preparation.PacksReadyWithBackup", packCount)
                    : Loc.Message(backup is null ? "Install.Preparation.Reconstructing" : "Install.Preparation.ReconstructingWithBackup"));
            StockBaselineManifest target;
            (target, preparedArchive) = await ReconstructWithBackupAsync(stage, backup, BuildAsync, reportPreparation, ct);
            if (_os.IsNativeUnix() || _os.IsWindows() && ownStage)
            {
                if (installed is null && ReleaseManifestValidator.GetPrepatchBaseline(descriptor) is { } prepatch &&
                    (_os.IsWindows() || source == BaselineRoot(prepatch)))
                {
                    await RetireCachedInputsAsync(prepatch, reportPreparation);
                    if (_os.IsWindows() && selection.CachedOriginal is { } original)
                        await RetireCachedInputsAsync(original, reportPreparation);
                }
                DiscardUsedDownloads(downloadedPacks, artifact);
                if (separateBootArtifact && bootEvidencePacks is not null)
                    DiscardUsedDownloads(bootEvidencePacks, bootArtifact);
            }
            return new FullSourcePreparedTarget(Identity(release), target, stage, release.Feed.SnapshotAuthority())
            {
                InstalledBaseline = installed, TargetRetention = retention,
                BootConfigSettings = bootSettings?.ToFrozenDictionary(StringComparer.Ordinal),
                HistoricalBootConfig = bootBytes, PreparedArchive = preparedArchive, StageLease = stageLease,
                VerifiedStage = stageLease is null ? null : (stage, staged)
            };
        }
        catch (Exception failure)
        {
            if (preparedArchive is not null)
                await DiscardFailedArchiveAsync(stage, preparedArchive, failure);
            if (stageLease is not null)
            {
                stageLease.Dispose();
                await Task.Run(() => TryRetireTrackedStage(At(cacheStages, _fs.Path.GetFileName(stage))));
            }
            // An original edited during the download or build can surface as a bad output.
            // Diagnose the exact live file only on failure, before asking for a clean copy.
            if (failure is InvalidDataException && selection.VerifiedLive is { } managed)
                await VerifyManagedUpdateSourceAsync(source, managed.Current, ct, fromStock: managed.Release is null);
            if (failure is InvalidDataException && release.StockScanStarted is not null && recoveryStock?.SourceRoot == source)
            {
                string? changed = null;
                if (!await TreeMatchesAsync(source, recoveryStock.Stock, ct, mismatchPath: path => changed = path))
                    throw StockMismatch(source, changed);
            }
            throw;
        }
    }

    private const string PREPARATION_ADVICE = "ReleasePreparationAdvice";
    private const string REFRESH_RELEASE = "Install.Error.RefreshRelease";

    // The legacy status explains which files are live. A failed transfer can still be retried.
    internal static void MarkLegacyInstallPreserved(Exception failure)
    {
        if (failure.Data[PREPARATION_ADVICE] is not REFRESH_RELEASE && FindRecoveryCause(failure) is (null, null))
            failure.Data[FullSourceInstallationService.RECOVERY_GUIDANCE] = true;
    }

    /// <summary>Find the failed source when switching to the other public mirror can help.</summary>
    /// <param name="failure">The error from reading a feed or installing a release.</param>
    /// <returns>The failed source, or null if switching mirrors is unavailable.</returns>
    public static PatchDownloadSource? FailedMirror(Exception? failure) =>
        FindRecoveryCause(failure).Download is PatchDownloadException { CanSwitchSource: true } download
            ? download.DownloadSource : null;

    /// <summary>Choose retry advice for the launcher and CLI without replacing the original error.</summary>
    /// <param name="failure">The error reported by the install plan.</param>
    /// <returns>The applicable guidance, or null for errors handled by the caller.</returns>
    public static LogMessage? FailureGuidance(Exception failure)
    {
        var (specific, download) = FindRecoveryCause(failure);
        if (specific is not null)
            return specific == failure ? null : specific.ToLogMessage();
        if (download is not null)
            return Loc.Message("Install.Error.DownloadRetry");
        return failure.Data[PREPARATION_ADVICE] is string key ? Loc.Message(key) : null;
    }

    private static (Exception? Specific, Exception? Download) FindRecoveryCause(Exception? failure)
    {
        // A pack transfer can fail inside reconstruction. Specific recovery instructions
        // still take precedence over an outer download error, even when a mirror exists.
        Exception? download = null;
        for (Exception? cause = failure; cause is not null; cause = cause.InnerException)
        {
            if (FullSourceInstallationService.HasRecoveryGuidance(cause))
                return (cause, null);
            // Keep the first mirror decision even if a transport exception wraps it.
            if (download is not PatchDownloadException && cause is (PatchDownloadException or HttpRequestException or HttpIOException))
                download = cause;
        }
        return (null, download);
    }

    private async Task<(StockBaselineManifest Target, string?[] Packs)> ReconstructDuringDownloadAsync(
        int[] requiredPacks, string stages, Func<CancellationToken, Action<int, string>, Task<string?[]>> download,
        Func<CancellationToken, Func<int, long, string>, StockBaselineManifest> reconstruct, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ready = requiredPacks.ToDictionary(index => index,
            _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        Task<string?[]> downloads = download(stop.Token, (index, path) => ready[index].SetResult(path));
        Task<StockBaselineManifest> building = Task.Run(() => reconstruct(stop.Token, WaitForPack), stop.Token);
        Task first = await Task.WhenAny(downloads, building);
        try
        {
            // A failed transfer must stop exact copies and files using already available packs too.
            await first;
            return (await building, await downloads);
        }
        catch (Exception failure)
        {
            // Join both workers before releasing the stage. Keep the first error for mirror fallback.
            await stop.CancelAsync();
            try { await (first == downloads ? (Task)building : downloads); }
            catch (Exception other) when (other != failure && other is not OperationCanceledException)
            {
                failure.Data["ConcurrentPreparationFailure"] = other;
            }
            catch (Exception) { }
            throw;
        }

        string WaitForPack(int index, long remaining)
        {
            // The synchronous recipe runs on a worker. A failed queue can leave some packs unscheduled.
            Task<string> path = ready[index].Task;
            if (!path.IsCompleted)
                Task.WhenAny(path, downloads).WaitAsync(ct).GetAwaiter().GetResult();
            if (downloads.IsCompleted)
                downloads.GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            EnsureSpace(stages, remaining);
            return path.GetAwaiter().GetResult();
        }
    }

    // One checksum names a single cache file and transfer even when several indices require it.
    private static long PackDownloadBytes(IEnumerable<ReleaseRecipePack> packs) =>
        packs.DistinctBy(pack => pack.Sha256, StringComparer.OrdinalIgnoreCase).Sum(pack => (long)pack.Length);

    private async Task<string?[]> DownloadPacksAsync(AuthorityRelease release, RecipeArtifact artifact, int[] requiredPacks,
        long completedBytes, long totalBytes, Action<long, long>? downloadProgress, FileWorkProgress packs, CancellationToken ct,
        Action<int, string>? ready = null)
    {
        using var timing = RecipePerformance.Measure("install-pack-cache-or-download");
        // Fill each free slot immediately, keeping both pending requests and transfer buffers bounded.
        int concurrency = Math.Clamp(_configuration.Config.MaxConcurrentChunkDownloads, 1, 8);
        var manifest = artifact.Manifest;
        var downloadedPacks = new string?[manifest.Packs.Count];
        long packBytes = PackDownloadBytes(requiredPacks.Select(index => manifest.Packs[index]));
        var enqueue = _downloads.CreateQueue(_configuration.Config.PatchDownloadSource, concurrency, packBytes,
            _ => { }, (bytes, _) => downloadProgress?.Invoke(completedBytes + bytes, totalBytes));
        var options = new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct };
        var groups = requiredPacks.GroupBy(index => manifest.Packs[index].Sha256, StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(groups, options, async (group, token) =>
        {
            int index = group.First();
            var pack = manifest.Packs[index];
            var (url, hasMirror) = artifact.Pack(index);
            using var item = packs.BeginFile();
            var request = Request(release.Feed, url, pack.Length, pack.Sha256, release.Descriptor.Version, hasMirror);
            string path = await enqueue(request, token);
            downloadedPacks[index] = path;
            ready?.Invoke(index, path);
            item.Complete();
            foreach (int duplicate in group.Skip(1))
            {
                using var reuse = packs.BeginFile();
                downloadedPacks[duplicate] = path;
                ready?.Invoke(duplicate, path);
                reuse.Complete();
            }
        });
        downloadProgress?.Invoke(completedBytes + packBytes, totalBytes);
        return downloadedPacks;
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
        FullSourceReleaseIdentity installedRelease, string sourceDigest, CancellationToken ct, InstallTransactionEngine.ReadPins? pins,
        StockBaselineManifest? live)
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
        long scanStarted = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (live is not null && !contract.HasUnixMetadata)
        {
            await VerifyManagedUpdateSourceAsync(root, live, ct);
            // Unowned files may be part of the published baseline. Check those bytes
            // separately without dropping the native permissions on the owned subset.
            var portable = live.WithoutUnixPermissions();
            if (!SameFiles(portable, contract))
            {
                var owned = portable.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                var extra = new StockBaselineManifest(contract.BaselineIdentity, contract.Provenance,
                    contract.Files.Where(file => owned.GetValueOrDefault(file.Path) != file), contract.Directories);
                if (!await TreeMatchesAsync(root, extra, ct))
                    return null;
            }
        }
        else if (_os.IsWindows())
            await VerifyManagedUpdateSourceAsync(root, contract, ct, pins: pins);
        else
        {
            live = null;
            if (!await TreeMatchesAsync(root, contract, ct))
                return null;
        }
        return new RecipeSource(contract, root, installationId)
        {
            VerifiedLive = live is null ? null : (live, scanStarted, installedRelease),
            PublishedSourceSha256 = normalized.Equals(sourceDigest, StringComparison.OrdinalIgnoreCase) ? null : sourceDigest
        };
    }

    private async Task VerifyManagedUpdateSourceAsync(string root, StockBaselineManifest contract, CancellationToken ct,
        bool fromStock = false, InstallTransactionEngine.ReadPins? pins = null)
    {
        string? mismatch = null;
        if (await TreeMatchesAsync(root, contract, ct, mismatchPath: path => mismatch = path, pins: pins))
            return;
        if (mismatch is not null && contract.UnixDirectoryModes.TryGetValue(mismatch, out int expectedMode) &&
            _fs.Directory.Exists(At(root, mismatch)))
            throw FullSourceInstallationService.DirectoryModeMismatch(At(root, mismatch), expectedMode);
        if (fromStock)
            throw StockMismatch(root, mismatch);

        var failure = FullSourceInstallationService.ManagedFileMismatch(
            $"Installed Redux file or folder '{mismatch ?? root}' is missing or has changed. Repair the installation before updating.");
        failure.Data[FullSourceInstallationService.RECOVERY_GUIDANCE] = true;
        throw failure;
    }

    /// <inheritdoc />
    public async Task<FullSourceStockPreparation> FetchStockAsync(Guid installationId, CancellationToken ct)
    {
        EnsureSupported();
        var releases = new List<AuthorityRelease>();
        foreach (var release in await ReleasesAsync(ct))
        {
            releases.Add(await ReadDescriptorAsync(release, ct));
        }
        return await PrepareStockAsync(installationId, releases, ct);
    }

    /// <inheritdoc />
    public async Task<FullSourceStockPreparation> FetchStockAsync(Guid installationId, FullSourcePreparedTarget target, CancellationToken ct)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolvePreparedAsync(target, ct);
        return await PrepareStockAsync(installationId, [release], ct);
    }

    private async Task<FullSourceStockPreparation> PrepareStockAsync(Guid installationId, List<AuthorityRelease> releases, CancellationToken ct,
        Func<string, StockBaselineManifest, InstallTransactionEngine.ReadPins?>? selectInputs = null)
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
        var mismatches = new HashSet<string>(StringComparer.Ordinal);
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
                var pins = selected is null ? selectInputs?.Invoke(root, owned) : null;
                if (!await TreeMatchesAsync(root, owned, ct, mismatchPath: path => mismatches.Add(path),
                        pins: pins, identifyStorefront: candidates.Count > 1))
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
            // Other storefronts are expected to have a different executable. Do not
            // blame it when a matching executable led us to an actual file mismatch.
            if (mismatches.Count > 1)
                mismatches.Remove(Ksp2Install.KSP2_EXE_NAME);
            throw StockMismatch(root, mismatches.Count == 1 ? mismatches.Single() : null);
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

    internal async Task<StockBaselineManifest> VerifyPreparedStageAsync(FullSourcePreparedTarget target, CancellationToken ct,
        Guid? installationId = null, FullSourceStockPreparation? stock = null, InstallTransactionEngine.ReadPins? stockInputs = null)
    {
        EnsureSupported();
        AuthorityRelease release = await ResolvePreparedAsync(target, ct);
        string local = RequireStage(target.SourceRoot, installationId);
        if (target.VerifiedStage is { } original && original.Path != target.SourceRoot)
            throw new InvalidDataException("The prepared target moved outside its stage lease.");
        var staged = target.Manifest;
        if (target.TargetRetention is { } retention)
        {
            bool linux = _os.IsLinux() && !target.Manifest.HasUnixMetadata && target.ExpectedGeneration is { Release: not null };
            if (!(_os.IsWindows() || linux) || target.InstalledBaseline is not null)
                throw new InvalidDataException("Target retention is incompatible with this prepared release.");
            _ = Entry(retention.InstallationId);
            staged = ReleaseRecipePipeline.RetainedStageContract(target.Manifest, retention.Paths);
        }
        if (target.InstalledBaseline is { } installed)
        {
            string digest = installed.PublishedSourceSha256 ?? Digest(installed.Manifest.ToJson());
            bool matchingSource = release.Descriptor.UpdateSourceDigests?.Contains(digest, StringComparer.OrdinalIgnoreCase) == true ||
                release.Descriptor.UpdateArtifacts?.Any(artifact => artifact.SourceDigest.Equals(digest, StringComparison.OrdinalIgnoreCase)) == true ||
                await FindSkippedUpdatesAsync(release, listed => digest.Equals(listed, StringComparison.OrdinalIgnoreCase), ct) is { Count: > 0 };
            if (!matchingSource)
                throw new InvalidDataException("The changed-file stage has no matching authenticated installed baseline.");
            _ = Entry(installed.InstallationId);
            staged = ReleaseRecipePipeline.UpdateStageContract(target.Manifest, installed.Manifest);
        }
        // The recipe already read back every closed file. A single-use handoff still verifies
        // the transaction source after the move or copy. The receipt alone never certifies bytes.
        bool immediate = installationId is not null && target.MayConsumeSource &&
            target.StageLease is { CanWrite: true } lease && lease.Name == local + STAGE_RECEIPT_SUFFIX &&
            target.VerifiedStage is { } verified && verified.Manifest.ToJson().AsSpan().SequenceEqual(staged.ToJson());
        if (!immediate && !await TreeMatchesAsync(target.SourceRoot, staged, ct))
            throw new InvalidDataException("Prepared target bytes differ from their authenticated stage contract.");
        if (stock is not null)
            await VerifyStockAsync(stock, ct, release, immediate ? stockInputs : null);
        return staged;
    }

    /// <inheritdoc />
    public Task VerifyStockAsync(FullSourceStockPreparation preparation, CancellationToken ct) =>
        VerifyStockAsync(preparation, ct, null);

    private async Task VerifyStockAsync(FullSourceStockPreparation preparation, CancellationToken ct, AuthorityRelease? freshTarget,
        InstallTransactionEngine.ReadPins? stockInputs = null)
    {
        EnsureSupported();
        Ksp2InstallEntry entry = Entry(preparation.InstallationId
            ?? throw new InvalidDataException("Production stock preparation requires its configured installation identity."));
        if (preparation.AuthorityFeed is null || preparation.Release is null)
            throw new InvalidDataException("Production stock preparation requires its independently selected configured authority.");
        // Admission of both trees uses the same fresh authority snapshot when they share a release.
        AuthorityRelease release = freshTarget is not null && freshTarget.Feed.HasSameAuthority(preparation.AuthorityFeed) &&
            preparation.Release == Identity(freshTarget)
            ? freshTarget
            : await ResolveAsync(preparation.Release.ReleaseId, preparation.Release.Channel, ct, preparation.AuthorityFeed);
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
        string? mismatch = null;
        if (!await TreeMatchesAsync(preparation.SourceRoot, preparation.Stock, ct, mismatchPath: path => mismatch ??= path,
                pins: installedSource ? stockInputs : null))
            throw StockMismatch(preparation.SourceRoot, mismatch);
        if (!installedSource && !await TreeMatchesAsync(install, preparation.CurrentOwned, ct, mismatchPath: path => mismatch ??= path))
            throw StockMismatch(install, mismatch);
    }

    internal static LogMessage StockRecoveryMessage(string root, string? mismatch)
    {
        var detail = mismatch is null ? Loc.Message("Install.Error.StockMismatch", root)
            : Loc.Message("Install.Error.StockMismatchPath", root, mismatch);
        return Loc.Message("Install.Error.StockRecovery", detail);
    }

    internal static InvalidDataException StockMismatch(string root, string? mismatch)
    {
        var failure = StockRecoveryMessage(root, mismatch)
            .ToException(message => new InvalidDataException(message));
        failure.Data["FullSourceStockMismatch"] = true;
        failure.Data[FullSourceInstallationService.RECOVERY_GUIDANCE] = true;
        return failure;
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
        AuthorityRelease[] matches = releases.Where(release => release.Patch.ReleaseId == releaseId &&
            release.Channel == channel).ToArray();
        if (matches.Length == 0)
            throw Loc.Message("Install.Release.Unavailable", releaseId, ReleaseChannels.DisplayName(channel))
                .ToException(message => new InvalidDataException(message) { Data = { [PREPARATION_ADVICE] = REFRESH_RELEASE } });
        if (matches.Length != 1)
            throw new InvalidDataException("The requested release and channel do not identify one fresh configured-authority entry.");
        AuthorityRelease selected = await ReadDescriptorAsync(matches[0], ct);
        return selected with
        {
            // Stage cleanup is optional, so it does not download the descriptors of the other releases.
            TrustedStageManifests = releases.Where(release => release != matches[0] && release.Patch.FullSource is not null)
                .Append(selected).Select(release => release.Descriptor.TargetManifest).ToArray(),
            Listed = releases.Where(release => release.Feed == matches[0].Feed && release.Channel == channel).ToArray()
        };
    }

    private async Task<AuthorityRelease> ReadDescriptorAsync(AuthorityRelease release, CancellationToken ct)
    {
        if (release.Patch.Omni is not { } reference)
            return release;
        var source = _configuration.Config.PatchDownloadSource;
        try
        {
            var descriptor = await _feeds.GetDescriptorAsync(release.Feed, reference, ct);
            var patch = release.Patch with { Omni = null, FullSource = descriptor };
            ValidateAuthority(new ReleaseManifest
            {
                SchemaVersion = 3, Channel = release.Channel, GeneratedAt = patch.ReleasedAt, Patches = [patch]
            }, release.Authority);
            return release with { Patch = patch };
        }
        catch (Exception failure) when (release.Feed.PublicChannel is not null && IsUnavailable(failure, ct))
        {
            throw new PatchDownloadException(source, $"Could not load the {source} release details.", failure);
        }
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
        ValidateAuthority(trusted.Manifest, trusted.Authority);
        return trusted.Manifest.Patches.Where(patch => patch.ReleaseId is not null)
            .Select(patch => new AuthorityRelease(feed, patch, trusted.Authority, trusted.Manifest.Channel)).ToList();
    }

    private void ValidateAuthority(ReleaseManifest manifest, string authority)
    {
        if (authority.StartsWith("online-https:", StringComparison.Ordinal))
            ReleaseManifestValidator.ValidateHosted(manifest, _os.IsNativeUnix());
        else
            ReleaseManifestValidator.Validate(manifest);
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

    private static StockBaselineManifest PrepatchInputContract(StockBaselineManifest stock, IReadOnlySet<string> paths) =>
        new(stock.BaselineIdentity, stock.Provenance,
            stock.Files.Where(file => paths.Contains(file.Path)), stock.Directories);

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
                ? PrepatchInputContract(stock, prepatchInputs)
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
        Action<string>? mismatchPath = null, InstallTransactionEngine.ReadPins? pins = null, bool identifyStorefront = false)
    {
        // Avoid starting several large reads for an incompatible storefront.
        var remaining = manifest.Files.AsEnumerable();
        int count = manifest.Files.Count;
        long bytes = manifest.TotalBytes;
        if (identifyStorefront && manifest.Files.FirstOrDefault(file => file.Path == Ksp2Install.KSP2_EXE_NAME) is { } executable)
        {
            if (!await MatchesAsync(At(root, executable.Path), executable, ct, externalStock: externalStock, pins: pins))
            {
                mismatchPath?.Invoke(executable.Path);
                return false;
            }
            remaining = remaining.Where(file => file.Path != executable.Path);
            count--;
            bytes -= executable.Length;
        }
        if (!TreeDirectoriesMatch(root, manifest, ct, externalStock, mismatchPath))
            return false;

        return await CheckFilesAsync(remaining, count, ct, (file, listings, item, token) =>
            MatchesAsync(At(root, file.Path), file, token, listings, externalStock, pins, item), mismatchPath, bytes);
    }

    // A check can stop on the first failure (stock or installed generation) or visit
    // every path to collect the files that Repair can keep. No files change in this pass.
    private async Task<bool> CheckFilesAsync(IEnumerable<StockBaselineFile> candidates, int count, CancellationToken ct,
        Func<StockBaselineFile, InstallTransactionEngine.StablePathListings?, FileWorkProgress.WorkItem, CancellationToken, Task<bool>> check,
        Action<string>? mismatchPath = null, long totalBytes = 0)
    {
        // A full scan already knows the byte total. Retention can skip reads, so it only reports files.
        using var files = new FileWorkProgress(
            new InstallProgressMessage("Verifying local game files", "Install.Progress.VerifyingLocalGameFiles"), count,
            totalBytes, showByteProgress: true);
        if (_fs is RealFileSystem && count >= 64)
        {
            int mismatch = 0;
            var listings = new InstallTransactionEngine.StablePathListings();
            await Parallel.ForEachAsync(candidates, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = ct
            }, async (file, token) =>
            {
                if (Volatile.Read(ref mismatch) != 0)
                    return;
                using var item = files.BeginFile();
                if (!await check(file, listings, item, token))
                {
                    if (Interlocked.Exchange(ref mismatch, 1) == 0)
                        mismatchPath?.Invoke(file.Path);
                    return;
                }
                item.Complete(file.Length);
            });
            return mismatch == 0;
        }

        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            using var item = files.BeginFile();
            if (!await check(file, null, item, ct))
            {
                mismatchPath?.Invoke(file.Path);
                return false;
            }
            item.Complete(file.Length);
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
        InstallTransactionEngine.StablePathListings? listings = null, bool externalStock = false,
        InstallTransactionEngine.ReadPins? pins = null, FileWorkProgress.WorkItem item = default)
    {
        ct.ThrowIfCancellationRequested();
        if (pins?.Includes(path) == true)
            return _paths.VerifyAndHold(pins, path, expected, listings, ct, allowMismatch: true, item: item);
        if (listings is null)
            _paths.ValidateControlledPath(path);
        else
            _paths.ValidateStableControlledPath(path, listings);
        if (!_fs.File.Exists(path) || _fs.FileInfo.New(path).Length != expected.Length)
            return false;
        bool measure = item.ReportsBytes && expected.Length >= 1024 * 1024;
        int bufferSize = measure ? 1 : (int)Math.Clamp(expected.Length, 4096, 1024 * 1024);
        await using var input = _fs.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, true);
        byte[] hash = measure ? await HashWithProgressAsync(input, item, ct) : await SHA256.HashDataAsync(input, ct);
        return Convert.ToHexString(hash).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase) &&
            (expected.UnixMode is null || StockArchive.UnixPermissionsMatch(_fs, path, expected.UnixMode.Value, externalStock));
    }

    // Reuse the verification read for the progress bar, with a single pooled buffer instead
    // of a second buffering layer on the file stream. Only the clock publishes samples.
    internal static async Task<byte[]> HashWithProgressAsync(Stream input, FileWorkProgress.WorkItem item, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long processed = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = await input.ReadAsync(buffer.AsMemory(), ct);
                if (read == 0)
                    return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, read);
                processed += read;
                item.ReportBytes(processed);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
        try
        {
            CreateDirectory(patches);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw PatchDownloadService.CacheAccessFailure(storage, failure);
        }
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
        RequireOutsideInstallations(root);
        return root;
    }

    private void RequireOutsideInstallations(string root)
    {
        foreach (var entry in _configuration.Config.Ksp2Installs)
        {
            if (!string.IsNullOrWhiteSpace(entry.ExePath) && _fs.Path.IsPathFullyQualified(entry.ExePath) && _fs.Path.GetDirectoryName(entry.ExePath) is { } install &&
                _paths.OverlapsProfileDirectory(root, install))
                throw new InvalidDataException("Preparation storage overlaps a configured installation.");
        }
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
