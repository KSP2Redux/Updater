using System.IO.Abstractions;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using static Ksp2Redux.Tools.Launcher.Models.InstallPlan;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public interface IInstallPlanService
{
    void Describe(InstallPlan installPlan, Action<LogMessage> log);

    Task ApplyToFolder(InstallPlan installPlan, string install, Action<LogMessage> log,
        Action<long, long> downloadProgress, Action<int, int> stepsProgress, CancellationToken ct,
        Action<InstallPhaseProgress>? progress = null);

    Task<FullSourceInstallationStatus> UninstallToStockAsync(Guid installationId, string install,
        Action<LogMessage> log, CancellationToken ct);
}

public class InstallPlanService(IFileSystem fileSystem, ICacheService cacheService, IEnvironmentProvider environmentProvider,
    IAssemblyService assemblyService, IModuleDefinitionService moduleDefinitionService, IZipFileService zipFileService,
    IDiskSpaceService diskSpaceService, IPatchDownloadService patchDownloadService,
    ILauncherConfigService launcherConfigService, IInstallationStateService installationStateService,
    IBundleConversionService? bundleConversionService = null,
    IInstallFileLockService? installFileLockService = null,
    IFullSourceInstallationService? fullSource = null,
    IFullSourcePreparationService? preparation = null,
    ISaveBackupService? saveBackupService = null,
    IBootConfigSettingsService? bootConfig = null,
    ILogService? diagnostics = null, IOperatingSystemService? os = null) : IInstallPlanService
{
    private const string EPIC_PREPATCH_NAME = "Ksp2Redux.Tools.Launcher.Prepatches.epic-prepatch.patch";
    private const string STEAM_PREPATCH_NAME = "Ksp2Redux.Tools.Launcher.Prepatches.steam-prepatch.patch";
    private const string PORTABLE_PREPATCH_NAME = "Ksp2Redux.Tools.Launcher.Prepatches.portable-prepatch.patch";
    private const long DISK_SAFETY_BYTES = 512L * 1024 * 1024;

    // Extra headroom on top of the raw estimate below, since patch application briefly holds both the
    // old and new copy of a changed file, and the download itself needs to sit on disk before it's applied.
    private const double RequiredSpaceSafetyMargin = 1.2;

    // The plan's lines reach the install log from instance and static members alike, so they read the shared service.
    private static ILocalizationService Loc => LocalizationService.Default;

    internal static Stream OpenEmbeddedPrepatch(string distribution)
    {
        string resource = distribution switch
        {
            "Steam" => STEAM_PREPATCH_NAME,
            "Epic" => EPIC_PREPATCH_NAME,
            "Portable" => PORTABLE_PREPATCH_NAME,
            _ => throw new InvalidDataException("Unsupported original game distribution.")
        };
        return typeof(InstallPlanService).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("The embedded prepatch package is missing.");
    }

    public void Describe(InstallPlan installPlan, Action<LogMessage> log)
    {
        if (installPlan.FullSourceReleaseId is not null)
        {
            log(Loc.Message("Install.PreparingRelease", DescribeRelease(installPlan.FullSourceChannel, installPlan.FullSourceVersion)));
            return;
        }
        if (installPlan.FullSourceTarget is { } target)
        {
            log(Loc.Message("Install.PreparingRelease", DescribeRelease(target.Identity.Channel, target.Identity.Version)));
            return;
        }
        if (installPlan.TargetVersion is { } version)
        {
            string build = $"{version.VersionNumber}.{version.BuildNumber}";
            log(Loc.Message("Install.PreparingRelease", DescribeRelease(version.Channel, build, version.Label)));
        }
        else
            log(Loc.Message("Install.PlanMade", installPlan.Steps.Count));
        for (var i = 0; i < installPlan.Steps.Count; i++)
        {
            log(installPlan.Steps[i] switch
            {
                UninstallStep => Loc.Message("Install.Step.Uninstall", i + 1, installPlan.Steps.Count),
                RevertToStockStep => Loc.Message("Install.Step.RevertToStock", i + 1, installPlan.Steps.Count),
                PrepatchStep => Loc.Message("Install.Step.Prepatch", i + 1, installPlan.Steps.Count),
                ApplyPatchStep apply => Loc.Message("Install.Step.ApplyPatchFile", i + 1, apply.Description, installPlan.Steps.Count),
            });
        }
    }

    private static LogMessage DescribeRelease(string? channel, string? build, string? label = null) =>
        string.IsNullOrWhiteSpace(label)
            ? Loc.Message("Install.ReleaseBuild", ReleaseChannels.DisplayName(channel), build)
            : Loc.Message("Install.LabeledReleaseBuild", ReleaseChannels.DisplayName(channel), label, build);

    private (long Extracted, long Compressed)? LegacyBackupSize(string install)
    {
        string path = fileSystem.Path.Combine(install, "uninstall.zip");
        if (!fileSystem.File.Exists(path))
            return null;
        using var input = fileSystem.File.OpenRead(path);
        using var archive = zipFileService.NewArchive(input, System.IO.Compression.ZipArchiveMode.Read, false);
        if (archive.Entries.Any(entry => entry.FullName == StockBaselineManifest.MANIFEST_PATH))
            return null;
        return (archive.Entries.Sum(entry => entry.Length), input.Length);
    }

    private void RequireInterruptedRestoreTarget(Guid id, string root)
    {
        var profiles = launcherConfigService.Config.Ksp2Installs;
        var matches = profiles.Where(profile => profile.Id == id).ToArray();
        if (id == Guid.Empty || matches.Length != 1 || matches[0].ExePath != fileSystem.Path.Combine(root, Ksp2Install.KSP2_EXE_NAME) ||
            CacheService.InterruptedRestoreRoot(fileSystem, matches[0].ExePath) != root || fullSource?.HasCatalog(root) == true)
            throw CacheService.UnsafeInterruptedRestore();

        var paths = new InstallTransactionEngine(fileSystem,
            validateFileStreams: fileSystem is Testably.Abstractions.RealFileSystem ? null : _ => { });
        if (paths.PathsOverlap(root, launcherConfigService.GetLocalStorageDirectory()) ||
            (environmentProvider.ProcessPath is { Length: > 0 } launcher && paths.PathsOverlap(root, launcher)) ||
            profiles.Any(profile => profile.Id != id && fileSystem.Path.GetDirectoryName(profile.ExePath) is { } other &&
                                    paths.OverlapsProfileDirectory(root, other)))
            throw CacheService.UnsafeInterruptedRestore();
    }

    public async Task ApplyToFolder(InstallPlan installPlan, string install, Action<LogMessage> log,
        Action<long, long> downloadProgress, Action<int, int> stepsProgress, CancellationToken ct,
        Action<InstallPhaseProgress>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(install);
        if (installPlan.Steps is [UninstallStep { InterruptedInstallationId: { } recoveryId }])
            RequireInterruptedRestoreTarget(recoveryId, install);
        using var qos = InstallQualityOfService.Acquire(diagnostics);
        Action<LogMessage> sink = log;
        using var clock = InstallProgressClock.Current is null
            ? InstallProgressLocalization.CreateClock(sink, progress)
            : null;
        using var scope = clock?.Enter();
        if (clock is not null)
            log = message => clock.Milestone(message.Localized, () => sink(message));
        Action<string> patchLog = installPlan.IsFullSource || installPlan.RestoreManagedStock
            ? text => log(InstallProgressLocalization.KnownMessage(text))
            : text => sink(InstallProgressLocalization.KnownMessage(text));

        Task ApplyPreparedAsync(Guid id, FullSourcePreparedTarget target, FullSourceStockPreparation? stock)
        {
            if (fullSource is FullSourceInstallationService service)
                return service.ApplyWithMessagesAsync(id, target, stock, installPlan.IsFullSourceRepair, log, ct, install,
                    () => BackUpSaves(install, log, ct), installPlan.ConfirmExistingBackupAsync);
            BackUpSaves(install, log, ct);
            return fullSource!.ApplyAsync(id, target, stock, installPlan.IsFullSourceRepair, patchLog, ct, install);
        }

        Task UpgradeLegacyAsync(Guid id, Func<Task> uninstall,
            Func<Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)>> prepare,
            Func<long, Task>? check = null)
        {
            if (fullSource is FullSourceInstallationService service)
                return service.UpgradeLegacyWithMessagesAsync(id, uninstall, prepare, log, ct, install, check);
            return fullSource!.UpgradeLegacyAsync(id, CheckAndUninstallAsync, prepare, patchLog, ct, install);

            async Task CheckAndUninstallAsync()
            {
                if (check is not null)
                    await check(0);
                await uninstall();
            }
        }

        Task UninstallLegacyAsync()
        {
            ct.ThrowIfCancellationRequested();
            var uninstall = new InstallPlan();
            uninstall.Uninstall(keepConfig: true);
            return ApplyToFolder(uninstall, install, log, downloadProgress, (_, _) => { }, ct);
        }

        if (installPlan.FullSourceReleaseId is not null)
        {
            if (preparation is null || fullSource is null || installPlan.Steps.Count != 0 ||
                installPlan.FullSourceTarget is not null || installPlan.FullSourceChannel is null ||
                installPlan.FullSourceVersion is null)
                throw new InvalidDataException("A feed-selected full-source plan requires preparation and cannot contain legacy steps.");
            var entry = launcherConfigService.Config.Ksp2Installs.Single(item => fileSystem.Path.GetDirectoryName(item.ExePath) == install);
            fullSource.EnsureReady(install);
            stepsProgress(0, 1);
            log(Loc.Message("Install.Preparation.AuthenticatingRelease"));
            bool hasCatalog = fullSource.HasCatalog(install);
            if (!hasCatalog && installPlan.IsFullSourceRepair)
                throw Loc.Message("Install.FirstConversion.RequiresVerifiedStock").ToException(message => new InvalidDataException(message));
            FullSourceReleaseIdentity? installedRelease = hasCatalog
                ? fullSource.GetPublishedIdentity(entry.Id)
                : null;
            if (installPlan.IsFullSourceRepair && !installPlan.MatchesInstalledRelease(installedRelease))
                throw Loc.Message("Install.Repair.ExactReleaseRequired").ToException(message => new InvalidDataException(message));
            Action<FullSourceStockPreparation, StockBaselineManifest>? preflight = !hasCatalog && fullSource is FullSourceInstallationService coordinator
                ? (original, target) => coordinator.PreflightInitialInstall(entry.Id, install, original, target, ct)
                : null;
            if (!hasCatalog && LegacyBackupSize(install) is { } backup)
            {
                var selected = preparation as FullSourcePreparationService;
                FullSourcePreparationService.RecipeArtifact? recipe = null;
                FullSourcePreparedTarget? legacyStage = null;

                async Task PreflightAsync(long rollbackBytes)
                {
                    if (selected is not null)
                    {
                        try
                        {
                            // Restore removes the overlay before extraction and retires the ZIP afterwards.
                            long removed = GetSnapshotSize(install, "",
                                [.. cacheService.IgnoredDirectories, fileSystem.Path.Combine("Redux", "Config")], ct,
                                keepPlayerSettings: true);
                            recipe = await selected.PreflightLegacyUpgradeAsync(installPlan, entry.Id,
                                backup.Extracted - removed, backup.Compressed, rollbackBytes, downloadProgress, log, ct);
                        }
                        catch (Exception failure)
                        {
                            failure.Data[FullSourceInstallationService.RECOVERY_GUIDANCE] = true;
                            log(Loc.Message("Install.LegacyStillInstalled"));
                            throw;
                        }
                    }
                }

                try
                {
                    await UpgradeLegacyAsync(entry.Id, UninstallLegacyAsync,
                        async () =>
                        {
                            try
                            {
                                var (preparedTarget, original) = selected is not null
                                    ? await selected.FetchOwnedSelectedPlanAsync(installPlan, entry.Id, false, null, ct, downloadProgress, log, preflight, legacyRecipe: recipe)
                                    : await preparation.FetchSelectedPlanAsync(installPlan, entry.Id, false, null, ct, downloadProgress, log);
                                legacyStage = preparedTarget;
                                installPlan.RequireFullSourceMatch(preparedTarget.Identity);
                                return (preparedTarget with { MayConsumeSource = true }, original);
                            }
                            catch (InvalidDataException failure) when (failure.Data.Contains("FullSourceStockMismatch"))
                            {
                                throw Loc.Message("Install.LegacyStockVerificationFailed").ToException(message => new InvalidDataException(message, failure));
                            }
                        }, PreflightAsync);
                }
                finally
                {
                    if (legacyStage is not null && selected is not null)
                        await ReleasePreparedTargetAsync(selected, legacyStage, log);
                }
                ApplyPublishedBootConfig(entry.Id, install, log);
                stepsProgress(1, 1);
                return;
            }
            Func<StockBaselineManifest, ManagedInstallBudget>? preflightUpdate = hasCatalog && fullSource is FullSourceInstallationService managed
                ? target => managed.PreflightManagedInstall(entry.Id, install, installedRelease, target, installPlan.IsFullSourceRepair, ct,
                    installPlan.ConfirmedStockBackup)
                : null;
            var (prepared, stock) = preparation is FullSourcePreparationService production
                ? await production.FetchOwnedSelectedPlanAsync(installPlan, entry.Id, hasCatalog, installedRelease, ct, downloadProgress, log, preflight,
                    prepareBackup: preflight is not null, preflightUpdate: preflightUpdate,
                    applyImmediately: preflight is not null || preflightUpdate is not null)
                : await preparation.FetchSelectedPlanAsync(installPlan, entry.Id, hasCatalog, installedRelease, ct, downloadProgress, log);
            try
            {
                installPlan.RequireFullSourceMatch(prepared.Identity);
                if (stock is null && !fullSource.HasCatalog(install))
                    stock = await preparation.FetchStockAsync(entry.Id, prepared, ct);
                log(Loc.Message("Install.Preparation.ApplyingRelease"));
                await Task.Run(() => ApplyPreparedAsync(entry.Id, prepared with { MayConsumeSource = true }, stock), ct);
            }
            finally
            {
                if (preparation is FullSourcePreparationService owner)
                    await ReleasePreparedTargetAsync(owner, prepared, log);
            }
            ApplyPublishedBootConfig(entry.Id, install, log);
            stepsProgress(1, 1);
            return;
        }
        if (installPlan.FullSourceTarget is { } target)
        {
            if (fullSource is null || installPlan.FullSourceInstallationId is not { } id || installPlan.Steps.Count != 0)
                throw new InvalidDataException("A full-source plan requires its configured identity and cannot contain legacy steps.");
            var entry = launcherConfigService.Config.Ksp2Installs.Single(item => item.Id == id);
            if (fileSystem.Path.GetDirectoryName(entry.ExePath) != install)
                throw new InvalidDataException("The full-source plan root differs from its configured installation.");
            if (!installPlan.IsFullSourceRepair && !fullSource.HasCatalog(install) && LegacyBackupSize(install) is not null)
            {
                if (preparation is null)
                    throw Loc.Message("Install.LegacyStockVerificationFailed").ToException(message => new InvalidDataException(message));
                await preparation.VerifyTargetAsync(target, ct);
                await UpgradeLegacyAsync(id, UninstallLegacyAsync,
                    async () => (target, await preparation.FetchStockAsync(id, target, ct)));
                ApplyPublishedBootConfig(id, install, log);
                stepsProgress(1, 1);
                return;
            }
            await Task.Run(() => ApplyPreparedAsync(id, target, installPlan.FullSourceStock), ct);
            ApplyPublishedBootConfig(id, install, log);
            stepsProgress(1, 1);
            return;
        }
        if (fullSource?.HasCatalog(install) == true && installPlan.Steps.Count == 1 &&
            installPlan.Steps[0] is UninstallStep or RevertToStockStep)
        {
            var entry = launcherConfigService.Config.Ksp2Installs.Single(item => fileSystem.Path.GetDirectoryName(item.ExePath) == install);
            await Task.Run(() => UninstallToStockAsync(entry.Id, install, log, ct), ct);
            stepsProgress(1, 1);
            return;
        }
        bool restoreStock = installPlan.RestoreManagedStock && installPlan.Steps is [RevertToStockStep, PrepatchStep, ApplyPatchStep, ..] &&
            fullSource?.HasCatalog(install) == true;
        if (!restoreStock)
            installationStateService.EnsureLegacyMutationAllowed(install);
        // Reject unsupported links before undoing a bundle conversion or retiring a managed release.
        if (cacheService is CacheService && installPlan.Steps.Any(step => step is UninstallStep or RevertToStockStep or PrepatchStep))
            CacheService.ValidateRestoreTree(fileSystem, install);
        // Patching, rollback and bundle conversion rewrite files in place. A file another program holds open (a
        // running KSP2, or a Unity editor that loaded the game's bundles) fails partway through and leaves old and
        // new files mixed, so nothing starts while any is held.
        if (installFileLockService is not null)
        {
            log(Loc.Message("Install.CheckingFiles"));
            await Task.Run(() => installFileLockService.EnsureNoFilesInUse(install), ct);
        }

        (long SnapshotDelta, long InstallGrowth)? handoff = null;
        Ksp2InstallEntry? managedEntry = null;
        if (restoreStock)
        {
            managedEntry = launcherConfigService.Config.Ksp2Installs.Single(item => fileSystem.Path.GetDirectoryName(item.ExePath) == install);
            handoff = fullSource!.EstimateStockHandoff(managedEntry.Id, install, cacheService.IgnoredDirectories);
        }
        EnsureEnoughDiskSpace(installPlan, install, log, handoff: handoff);
        var downloadByStep = new Dictionary<int, Task<string>>();

        async Task InstallLegacyAsync(StockBaselineManifest? stock)
        {
            // Keep the recovery location visible after the last progress update, including
            // a failed patch or a rollback that preserved another set of files.
            List<LogMessage> preserved = [];
            try
            {
                await ApplyLegacyStepsAsync(installPlan, install, log, patchLog, preserved.Add,
                    downloadProgress, stepsProgress, downloadByStep, stock, ct);
            }
            finally
            {
                foreach (var message in preserved)
                    log(message);
            }
        }

        async Task DownloadAsync()
        {
            await DownloadPatchesAsync(installPlan, install, log, downloadProgress, downloadByStep, ct);
            if (managedEntry is null)
                return;
            // Downloads can consume free space on the game volume. Check again before touching Omni.
            EnsureEnoughDiskSpace(installPlan, install, log, downloadsComplete: true, handoff: handoff);
            CacheService.ValidateRestoreTree(fileSystem, install);
            ct.ThrowIfCancellationRequested();
        }

        if (managedEntry is not null)
        {
            log(Loc.Message("Install.Preparation.CheckingStock"));
            await RestoreStockAsync(managedEntry.Id, install, log, ct, InstallLegacyAsync, DownloadAsync);
            return;
        }
        await DownloadAsync();
        if (installPlan.Steps.Count > 0) BackUpSaves(install, log, ct);
        await InstallLegacyAsync(null);
    }

    private async Task DownloadPatchesAsync(InstallPlan installPlan, string install, Action<LogMessage> log,
        Action<long, long> downloadProgress, Dictionary<int, Task<string>> downloadByStep, CancellationToken ct)
    {
        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requestSteps = installPlan.Steps
            .Select((step, index) => (request: step is ApplyPatchStep { DownloadRequest: { } request } ? request : null, index))
            .Where(item => item.request is not null)
            .ToList();
        var downloadTasks = patchDownloadService.EnqueueAll(
            requestSteps.Select(item => item.request!).ToList(),
            launcherConfigService.Config.PatchDownloadSource,
            launcherConfigService.Config.MaxConcurrentChunkDownloads,
            log,
            downloadProgress,
            downloadCts.Token);
        for (int index = 0; index < requestSteps.Count; index++)
        {
            downloadByStep.Add(requestSteps[index].index, downloadTasks[index]);
        }

        try
        {
            await foreach (var download in Task.WhenEach(downloadTasks))
            {
                await download;
            }
        }
        catch
        {
            downloadCts.Cancel();
            throw;
        }

        if (downloadTasks.Count > 0)
        {
            await EnsureNoFilesInUseAsync(install, log, ct);
        }
    }

    public Task<FullSourceInstallationStatus> UninstallToStockAsync(Guid installationId, string install,
        Action<LogMessage> log, CancellationToken ct) =>
        RestoreStockAsync(installationId, install, log, ct, null);

    private async Task<FullSourceInstallationStatus> RestoreStockAsync(Guid installationId, string install,
        Action<LogMessage> log, CancellationToken ct, Func<StockBaselineManifest?, Task>? installLegacy,
        Func<Task>? download = null)
    {
        if (fullSource is null)
            throw new InvalidOperationException("The full-source coordinator is not registered.");

        async Task BeforeRestoreAsync()
        {
            if (download is not null)
                await download();
            BackUpSaves(install, log, ct);
        }

        if (fullSource is FullSourceInstallationService coordinator)
            return await coordinator.UninstallToStockWithMessagesAsync(installationId, log, ct, install,
                installLegacy, BeforeRestoreAsync);

        await BeforeRestoreAsync();
        var status = await fullSource.UninstallToStockAsync(installationId,
            text => log(InstallProgressLocalization.KnownMessage(text)), ct, install);
        if (installLegacy is not null)
            await installLegacy(null);
        return status;
    }

    private async Task ApplyLegacyStepsAsync(InstallPlan installPlan, string install, Action<LogMessage> log,
        Action<string> patchLog, Action<LogMessage> preserved, Action<long, long> downloadProgress, Action<int, int> stepsProgress,
        IReadOnlyDictionary<int, Task<string>> downloadByStep, StockBaselineManifest? restoredStock, CancellationToken ct)
    {
        if (installPlan.RestoreManagedStock)
        {
            installationStateService.EnsureLegacyMutationAllowed(install);
            try
            {
                EnsureEnoughDiskSpace(installPlan, install, log, downloadsComplete: true);
            }
            catch (InsufficientDiskSpaceException failure)
            {
                throw Loc.Message("Install.StockRestoredDiskSpace", failure.ToLogMessage())
                    .ToException(message => new IOException(message, failure));
            }
        }

        var i = 0;
        bool mutationStarted = false;
        bool restoredLegacySnapshot = false;
        var recovery = new CacheService.LegacyPatchRecovery(fileSystem, install, preserved, diagnostics);
        recovery.Load(launcherConfigService.GetLocalStorageDirectory());

        async Task ApplyPatchAsync(Ksp2Patch patch)
        {
            try
            {
                await patch.AsyncApply(environmentProvider, install, patchLog, patchLog, logFiles: false,
                    recovery.RecordWrite, () => recovery.Prepare(patch, zipFileService), recovery.ForgetRemovedOutputs);
            }
            finally
            {
                // A sibling operation can fail after other swaps have completed.
                // A later uninstall still needs those hashes if rollback is blocked.
                recovery.Save();
            }
        }

        foreach (var step in installPlan.Steps)
        {
            installationStateService.EnsureLegacyMutationAllowed(install);
            try
            {
                runStep: switch (step)
                {
                case UninstallStep uninstall:
                {
                    log(Loc.Message("Install.Uninstalling"));
                    if (!fileSystem.File.Exists(fileSystem.Path.Combine(install, "uninstall.zip")))
                        throw new CacheRestoreException(install, "uninstall.zip");
                    if (uninstall.InterruptedInstallationId is { } id)
                        RequireInterruptedRestoreTarget(id, install);
                    using var snapshot = cacheService.OpenRestore(install, ct, preserved, uninstall.InterruptedInstallationId.HasValue,
                        recovery.Outputs);
                    // The bundle folder is not in the snapshot, and the restore deletes the journal, so undo
                    // the bundle conversion first. A bundle it could not put back would stay converted for good
                    // once the journal is gone, so a failed revert stops here with the Redux install intact.
                    await RevertBundleConversion(install, log, ct);
                    if (uninstall.InterruptedInstallationId is { } selectedId)
                        RequireInterruptedRestoreTarget(selectedId, install);
                    mutationStarted = true;
                    snapshot.Restore(keepConfig: uninstall.KeepConfig);
                    recovery.Clear();
                    restoredLegacySnapshot = true;
                    break;
                }
                case RevertToStockStep:
                {
                    using var snapshot = fileSystem.File.Exists(fileSystem.Path.Combine(install, "uninstall.zip"))
                        ? cacheService.OpenRestore(install, ct, preserved, patchOutputs: recovery.Outputs) : null;
                    // When patching follows, the conversion after it brings the bundles up to the new shader
                    // manifest, and the journal survives the repatch, so only a plain revert undoes it here.
                    if (!installPlan.Patches)
                    {
                        await RevertBundleConversion(install, log, ct);
                    }

                    if (snapshot is not null)
                    {
                        log(Loc.Message("Install.RevertingForRepatch"));
                        mutationStarted = true;
                        snapshot.Restore(isForRepatch: true);
                        recovery.Clear();
                        restoredLegacySnapshot = true;
                    }
                    else
                    {
                        log(Loc.Message("Install.NoRevertNeeded"));
                    }
                    break;
                }
                case PrepatchStep:
                {
                    log(Loc.Message("Install.ApplyingPrepatch"));
                    var exe = fileSystem.Path.Combine(install, Ksp2Install.KSP2_EXE_NAME);
                    bool stockOwnsMarker = restoredStock?.Files.Any(file => file.Path == Ksp2Install.PrepatchMarker) == true;
                    var distribution = SelectLegacyPrepatch(new Ksp2Install(fileSystem, moduleDefinitionService, exe),
                        stockOwnsMarker ? null : restoredStock);
                    if (distribution == Distribution.Redux)
                    {
                        throw Loc.Message("Install.Error.PrepatchOnRedux").ToException(message => new Exception(message));
                    }

                    mutationStarted = true;
                    if (!fileSystem.File.Exists(fileSystem.Path.Combine(install, "uninstall.zip")))
                    {
                        using var backup = InstallProgressClock.TrackActivity(new InstallProgressMessage(
                            "Backing up the original game files", "Install.Progress.BackingUpOriginalGameFiles"));
                        // A marker left by an earlier install must not turn restored stock into a prepatched game.
                        cacheService.RecursivelyCreateCache(install,
                            omitPrepatchMarker: !stockOwnsMarker && distribution != Distribution.Prepatched);
                    }

                    if (fileSystem.File.Exists(fileSystem.Path.Combine(install, "winhttp.dll")))
                    {
                        log(Loc.Message("Install.DeletingModloader"));
                        fileSystem.File.Delete(fileSystem.Path.Combine(install, "winhttp.dll"));
                    }

                    var patchFile = fileSystem.Path.Combine(fileSystem.Path.GetTempPath(), fileSystem.Path.GetRandomFileName());
                    switch (distribution)
                    {
                        case Distribution.Portable:
                        {
                            log(Loc.Message("Install.Prepatch.Portable"));
                            await using var stream = assemblyService.GetManifestResourceStream(PORTABLE_PREPATCH_NAME);
                            await using var fstream =
                                fileSystem.FileStream.New(patchFile, FileMode.OpenOrCreate, FileAccess.ReadWrite);
                            await stream?.CopyToAsync(fstream)!;
                            await fstream.FlushAsync();
                            break;
                        }
                        case Distribution.Steam:
                        {
                            log(Loc.Message("Install.Prepatch.Steam"));
                            await using var stream = assemblyService.GetManifestResourceStream(STEAM_PREPATCH_NAME);
                            await using var fstream =
                                fileSystem.FileStream.New(patchFile, FileMode.OpenOrCreate, FileAccess.ReadWrite);
                            await stream?.CopyToAsync(fstream)!;
                            await fstream.FlushAsync();
                            break;
                        }
                        case Distribution.Epic:
                        {
                            log(Loc.Message("Install.Prepatch.Epic"));
                            await using var stream = assemblyService.GetManifestResourceStream(EPIC_PREPATCH_NAME);
                            await using var fstream =
                                fileSystem.FileStream.New(patchFile, FileMode.OpenOrCreate, FileAccess.ReadWrite);
                            await stream?.CopyToAsync(fstream)!;
                            await fstream.FlushAsync();
                            break;
                        }
                        case Distribution.Prepatched:
                            // Shouldn't happen, but *could*. No patch file was written, so there is nothing to apply.
                            break runStep;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    try
                    {
                        installationStateService.EnsureLegacyMutationAllowed(install);
                        using var patch = Ksp2Patch.FromFile(fileSystem, zipFileService, patchFile);
                        await ApplyPatchAsync(patch);
                    }
                    finally
                    {
                        fileSystem.File.Delete(patchFile);
                    }
                    break;
                }

                case ApplyPatchStep apply:
                {
                    string patchPath;
                    if (downloadByStep.TryGetValue(i, out var downloadTask))
                    {
                        patchPath = await downloadTask;
                    }
                    else
                    {
                        patchPath = await apply.ResolvePath!(log, downloadProgress, ct);
                    }

                    installationStateService.EnsureLegacyMutationAllowed(install);
                    mutationStarted = true;
                    log(Loc.Message("Install.ApplyingReduxPatch"));
                    using (var patch = Ksp2Patch.FromFile(fileSystem, zipFileService, patchPath))
                    {
                        await ApplyPatchAsync(patch);
                    }
                    if (apply.DeleteAfter && fileSystem.File.Exists(patchPath))
                    {
                        log(Loc.Message("Install.CleaningPatch", patchPath));
                        try { fileSystem.File.Delete(patchPath); }
                        catch (Exception ex) { log(Loc.Message("Install.PatchDeleteFailed", patchPath, ex.ToLogMessage())); }
                    }
                    break;
                }
                }
            }
            catch (Exception ex)
            {
                // A scoped upgrade restores its independent snapshot. Retrying the
                // uninstall here could reopen an archive that was just rejected.
                if (!mutationStarted || (step is UninstallStep && LegacyRestoreScope.Current is not null))
                {
                    throw;
                }
                await RollbackOrRethrowAsync(install, log, preserved, recovery, ex, installPlan.RestoreManagedStock);
            }
            stepsProgress(++i, installPlan.Steps.Count);
            if (i < installPlan.Steps.Count)
            {
                try
                {
                    await Task.Delay(250, ct);
                }
                catch (OperationCanceledException ex) when (mutationStarted)
                {
                    await RollbackOrRethrowAsync(install, log, preserved, recovery, ex, installPlan.RestoreManagedStock);
                }
            }
        }

        // Full-source apply and uninstall return through the coordinator above. Only legacy
        // overlay patches need stock StreamingAssets conversion and its reversible journal.
        bool patched = installPlan.Patches;
        if (patched && bundleConversionService is not null)
        {
            // Some bundles converted and others not is a half-finished install, and reporting it as installed hid
            // that from players. So a failed or cancelled conversion rolls the install back like a failed patch.
            try
            {
                await Task.Run(() => bundleConversionService.ConvertAsync(install, log, ct), ct);
            }
            catch (Exception ex)
            {
                await RollbackOrRethrowAsync(install, log, preserved, recovery, ex, installPlan.RestoreManagedStock);
            }
        }

        // Boot settings follow the install outside the patching above. Removing Redux undoes them, installing applies them.
        if (installPlan.Steps.Count != 0 &&
            launcherConfigService.Config.Ksp2Installs.FirstOrDefault(item => fileSystem.Path.GetDirectoryName(item.ExePath) == install) is { } legacyEntry)
        {
            if (patched)
            {
                bootConfig?.SetReleaseSettings(legacyEntry, null);
                bootConfig?.Apply(legacyEntry);
            }
            else if (restoredLegacySnapshot)
            {
                bootConfig?.ForgetRestoredStockSettings(legacyEntry);
            }
            else
            {
                bootConfig?.Revert(legacyEntry);
            }
        }
    }

    private Distribution SelectLegacyPrepatch(Ksp2Install install, StockBaselineManifest? unmarkedStock)
    {
        if (install.Distribution == Distribution.Redux)
            return Distribution.Redux;
        if (unmarkedStock is not null)
            return FullSourcePreparationService.OriginalStockDistribution(unmarkedStock, zipFileService) ?? install.Storefront;

        // A downgrade can stop after the Omni catalog is retired but before the ZIP is written.
        // An exact original executable still needs its prepatch even if a stale marker survived.
        if (install.Distribution != Distribution.Prepatched || install.Storefront is not (Distribution.Steam or Distribution.Epic))
            return install.Distribution;
        string resource = install.Storefront == Distribution.Steam ? STEAM_PREPATCH_NAME : EPIC_PREPATCH_NAME;
        using var package = assemblyService.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("The embedded prepatch package is missing.");
        var executable = FullSourcePreparationService.PrepatchExecutable(zipFileService, package);
        using var input = fileSystem.File.OpenRead(install.ExePath);
        return executable?.OriginalHash is { Length: 32 } original && SHA256.HashData(input).AsSpan().SequenceEqual(original)
            ? install.Storefront : Distribution.Prepatched;
    }

    private static async Task ReleasePreparedTargetAsync(FullSourcePreparationService owner, FullSourcePreparedTarget target,
        Action<LogMessage> log)
    {
        try
        {
            if (target.PreparedArchive is { } backup)
                await owner.DiscardPreparedArchiveAsync(target.SourceRoot, backup);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log(Loc.Message("Install.Preparation.RetainedRecoveryZip", error.ToLogMessage()));
        }
        finally
        {
            try { await owner.ReleaseStageAsync(target); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log(Loc.Message("Install.Preparation.RetryCleanup", error.ToLogMessage()));
            }
        }
    }

    private void ApplyPublishedBootConfig(Guid id, string install, Action<LogMessage> log)
    {
        try
        {
            fullSource?.TryApplyPublishedBootConfig(id, install);
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            // A later operation can take the coordinator lock as soon as the generation commits.
            log(Loc.Message("Install.PublishedBootConfigDeferred", failure.ToLogMessage()));
        }
    }

    // Installs never touch saves, but a save opened in another game version may not load in this one, so the
    // backup is a way back rather than a precondition: a failed backup is reported and the install goes on.
    private void BackUpSaves(string install, Action<LogMessage> log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (saveBackupService is null) return;
        try
        {
            if (saveBackupService.BackUp(install, ct) is { } backup)
            {
                log(Loc.Message("Install.SavesBackedUp", fileSystem.Path.GetFileName(backup.Path)));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log(Loc.Message("Install.SavesBackupFailed", e.Message));
        }
    }

    private async Task EnsureNoFilesInUseAsync(string install, Action<LogMessage> log, CancellationToken ct)
    {
        if (installFileLockService is null)
        {
            return;
        }

        log(Loc.Message("Install.CheckingFiles"));
        await Task.Run(() => installFileLockService.EnsureNoFilesInUse(install), ct);
    }

    private async Task RevertBundleConversion(string install, Action<LogMessage> log, CancellationToken ct)
    {
        if (bundleConversionService is null)
        {
            return;
        }

        await Task.Run(() => bundleConversionService.RevertAsync(install, log, ct), ct);
    }

    // Runs during a rollback, which may follow a cancellation, so it does not take the plan's token.
    private async Task<Exception?> TryRevertBundleConversionAsync(string install, Action<LogMessage> log)
    {
        if (bundleConversionService is null)
        {
            return null;
        }

        try
        {
            await bundleConversionService.RevertAsync(install, log, CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            log(Loc.Message("Install.BundleRevertFailed", ex.ToLogMessage()));
            return ex;
        }
    }

    /// <summary>
    /// Called when a Prepatch/ApplyPatchFile step throws partway through. If a known-good snapshot
    /// (uninstall.zip) exists, restores it so a corrupt patch or a mid-write failure (e.g. disk full)
    /// doesn't leave the install half-patched, then throws <see cref="InstallFailedException"/> describing
    /// what happened. Note this restores the whole install to the last snapshot, which may discard other
    /// patches already applied earlier in the same plan - still strictly better than a half-patched install.
    /// If there is no snapshot to restore (nothing has been written to the install dir yet), rethrows the
    /// original exception unchanged.
    /// </summary>
    private async Task RollbackOrRethrowAsync(string install, Action<LogMessage> log, Action<LogMessage> preserved,
        CacheService.LegacyPatchRecovery recovery, Exception original, bool fromOmni)
    {
        installationStateService.EnsureLegacyMutationAllowed(install);
        if (!fileSystem.File.Exists(fileSystem.Path.Combine(install, "uninstall.zip")))
        {
            recovery.RestoreLooseInputs(includeRuntime: true);
            ExceptionDispatchInfo.Capture(original).Throw();
            return; // unreachable, keeps the compiler happy
        }

        log(Loc.Message("Install.StepFailed", original.ToLogMessage()));

        // The snapshot is a stock install, and the restore leaves the bundles in StreamingAssets as they are.
        // Converted bundles draw magenta in stock and in Redux builds from before the URP port, so the
        // conversion is undone too. The next install converts again if its build needs it.
        Exception? rollbackFailure = null;
        try
        {
            using var snapshot = cacheService.OpenRestore(install, CancellationToken.None, preserved, patchOutputs: recovery.Outputs);
            rollbackFailure = await TryRevertBundleConversionAsync(install, log);
            snapshot.Restore(isForRepatch: true);
            recovery.Clear();
            recovery.RestoreLooseInputs();
            if (launcherConfigService.Config.Ksp2Installs.FirstOrDefault(item => fileSystem.Path.GetDirectoryName(item.ExePath) == install) is { } entry)
                bootConfig?.ForgetRestoredStockSettings(entry);
        }
        catch (Exception rollbackEx)
        {
            rollbackFailure = rollbackFailure is null ? rollbackEx : new AggregateException(rollbackFailure, rollbackEx);
            try
            {
                recovery.RestoreLooseInputs(includeRuntime: true);
            }
            catch (Exception recoveryEx)
            {
                rollbackFailure = new AggregateException(rollbackFailure, recoveryEx);
            }
        }

        if (rollbackFailure is null)
        {
            log(fromOmni ? Loc.Message("Install.Downgrade.StockRestored") : Loc.Message("Install.RolledBack"));
            if (original is OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(original).Throw();
            }
            var error = fromOmni ? Loc.Message("Install.Downgrade.Retry", original.ToLogMessage())
                : Loc.Message("Install.Error.RolledBack", original.ToLogMessage());
            throw error.ToException(message =>
                new InstallFailedException(message, original, rolledBack: true));
        }

        log(Loc.Message("Install.RollbackFailed", rollbackFailure.ToLogMessage()));
        var key = FullSourceInstallationService.HasRecoveryGuidance(rollbackFailure)
            ? "Install.Error.RollbackBlocked" : "Install.Error.RollbackFailed";
        throw Loc.Message(key, original.ToLogMessage(), rollbackFailure.ToLogMessage())
            .ToException(message => new InstallFailedException(message, original, rolledBack: false));
    }

    private void EnsureEnoughDiskSpace(InstallPlan installPlan, string install, Action<LogMessage> log, bool downloadsComplete = false,
        (long SnapshotDelta, long InstallGrowth)? handoff = null)
    {
        void EnsureVolumeSpace(string path, long requiredBytes, string purposeKey) =>
            DiskSpaceService.Check(diskSpaceService, path, Math.Max(0, requiredBytes), purposeKey, log,
                requireKnown: installPlan.RestoreManagedStock);

        var remotePatches = installPlan.DownloadRequests.ToList();
        if (!downloadsComplete && remotePatches.Count > 0)
        {
            // Every patch is downloaded before the first step and kept until its own, and the patch being rebuilt
            // from its parts needs room for the parts and the whole at once.
            long largestPatch = remotePatches.Max(request => request.Patch.Size);
            long stagingRequired = checked(remotePatches.Sum(request => request.Patch.Size) + largestPatch + DISK_SAFETY_BYTES);
            EnsureVolumeSpace(
                remotePatches[0].StorageDirectory, stagingRequired,
                "Install.Disk.Download");
            EnsureVolumeSpace(
                fileSystem.Path.GetTempPath(), checked(largestPatch + DISK_SAFETY_BYTES),
                "Install.Disk.Temporary");
        }

        long requiredBytes = installPlan.Cost;

        // The first prepatch on an install snapshots the whole directory into uninstall.zip alongside it,
        // so that needs to fit on the same drive too.
        bool needsCacheSnapshot = installPlan.Steps.Any(step => step is PrepatchStep) &&
                                   (handoff.HasValue || !fileSystem.File.Exists(fileSystem.Path.Combine(install, "uninstall.zip")));
        if (needsCacheSnapshot)
        {
            long snapshotBytes = GetSnapshotSize(install, "", cacheService.IgnoredDirectories);
            snapshotBytes = Math.Max(0, checked(snapshotBytes + (handoff?.SnapshotDelta ?? 0)));
            requiredBytes = checked(requiredBytes + snapshotBytes);
            // The snapshot is built in the temp folder, usually on the system drive, before it moves beside the game.
            string temp = fileSystem.Path.GetTempPath();
            long temporaryBytes = checked(snapshotBytes + DISK_SAFETY_BYTES);
            if (handoff is { InstallGrowth: > 0 } estimate)
            {
                if (TempSharesVolume(temp, install))
                    temporaryBytes = checked(temporaryBytes + estimate.InstallGrowth);
            }
            EnsureVolumeSpace(temp, temporaryBytes, "Install.Disk.Temporary");
        }

        requiredBytes = (long)(requiredBytes * RequiredSpaceSafetyMargin);
        requiredBytes = checked(requiredBytes + (handoff?.InstallGrowth ?? 0));
        EnsureVolumeSpace(install, requiredBytes, "Install.Disk.Install");
    }

    private bool TempSharesVolume(string temp, string install)
    {
        if (fileSystem is Testably.Abstractions.RealFileSystem)
        {
            var platform = os ?? new OperatingSystemService();
            if (platform.IsNativeMacOS())
                return StockArchive.MacTempSharesVolume(temp, install);
            if (platform.IsLinux())
                return StockArchive.CanRenameOnLinux(fileSystem.Path.TrimEndingDirectorySeparator(temp), install);
        }
        return string.Equals(fileSystem.Path.GetPathRoot(temp), fileSystem.Path.GetPathRoot(install), StringComparison.OrdinalIgnoreCase);
    }

    private long GetSnapshotSize(string directory, string prefix, List<string> ignoredDirectories, CancellationToken ct = default,
        bool keepPlayerSettings = false)
    {
        ct.ThrowIfCancellationRequested();
        if (CacheService.IsIgnored(fileSystem, directory, prefix, ignoredDirectories)) return 0;

        long total = 0;
        var dir = fileSystem.DirectoryInfo.New(directory);
        foreach (var file in dir.GetFiles())
        {
            if (file.Name == "uninstall.zip" && prefix == "") continue;
            if (keepPlayerSettings && CacheService.IsPlayerSetting(fileSystem, directory, fileSystem.Path.Combine(prefix, file.Name))) continue;
            try { total = checked(total + file.Length); }
            catch (IOException) { /* file may have been removed/locked concurrently; ignore for this estimate */ }
        }

        foreach (var subDir in dir.GetDirectories())
        {
            if ((subDir.Attributes & FileAttributes.ReparsePoint) == 0)
                total = checked(total + GetSnapshotSize(subDir.FullName, fileSystem.Path.Combine(prefix, subDir.Name),
                    ignoredDirectories, ct, keepPlayerSettings));
        }
        return total;
    }

}
