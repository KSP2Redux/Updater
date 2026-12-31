using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    /// <summary>
    /// The launcher and full-source CLI return a managed installation to stock and permit a fresh feed-selected install.
    /// </summary>
    /// <param name="useFullSourceCli">Whether to enter through the full-source CLI.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public Task UninstallPlan_ReturnsManagedInstallToStockAndAllowsFreshInstallAsync(bool useFullSourceCli) =>
        VerifyStockHandoffAndReinstallAsync(Create(), useFullSourceCli);

    [Test, Platform("Win")]
    public Task NativeStockHandoff_ReleasesStockAndAllowsFreshInstallAsync() =>
        VerifyStockHandoffAndReinstallAsync(NativeFixture(legacyGame: true), useFullSourceCli: false);

    private static async Task VerifyStockHandoffAndReinstallAsync(Fixture fixture, bool useFullSourceCli)
    {
        using var output = new StringWriter();
        List<string> backedUpBefore = [];
        CliContext context = Context(fixture, output, bootSettings: true, saves: ObserveBackups(fixture, backedUpBefore));

        Task ApplyPlanAsync(InstallPlan plan) =>
            context.InstallPlanService.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        await ApplyPlanAsync(new InstallPlan
        {
            FullSourceInstallationId = fixture.Entry.Id,
            FullSourceTarget = fixture.Target2,
            FullSourceStock = fixture.Stock,
        });
        byte[] originalBackup = fixture.Fs.File.ReadAllBytes(fixture.Archive);

        if (useFullSourceCli)
        {
            int result = await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
            {
                Operation = "uninstall", AssumeYes = true
            });
            Assert.That(result, Is.EqualTo(ExitCode.SUCCESS));
            using JsonDocument json = JsonDocument.Parse(output.ToString());
            Assert.That(json.RootElement.GetProperty("generation").GetString(), Is.EqualTo(fixture.Stock.Stock.BaselineIdentity));
            Assert.That(json.RootElement.GetProperty("result").GetString(), Is.EqualTo("Committed"));
        }
        else
        {
            var uninstall = new InstallPlan();
            uninstall.Uninstall();
            await ApplyPlanAsync(uninstall);
        }

        Assert.That(backedUpBefore, Is.EqualTo(new[] { "original stock executable", "full source generation two" }));
        foreach (var file in fixture.Stock.Stock.Files)
        {
            Assert.That(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, file.Path)),
                Is.EqualTo(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Stock.SourceRoot, file.Path))), file.Path);
        }
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "added.bin")), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Preserved(fixture);

        var coordinator = fixture.Service();
        Assert.That(coordinator.HasCatalog(fixture.Install), Is.False);
        var state = new InstallationStateService(fixture.Fs, new ZipFileService(fixture.Fs), coordinator);
        Assert.DoesNotThrow(() => state.EnsureLegacyMutationAllowed(fixture.Install));

        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string retiredBackup = fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
        Assert.That(fixture.Fs.File.ReadAllBytes(retiredBackup), Is.EqualTo(originalBackup));

        var reinstall = new InstallPlan
        {
            FullSourceReleaseId = fixture.Target3.Identity.ReleaseId,
            FullSourceChannel = fixture.Target3.Identity.Channel,
            FullSourceVersion = fixture.Target3.Identity.Version,
            FullSourceManifestSha256 = fixture.Target3.Identity.ManifestSha256,
        };
        fixture.Preparation.Setup(service => service.FetchSelectedPlanAsync(reinstall, fixture.Entry.Id, false, null,
            It.IsAny<CancellationToken>(), It.IsAny<Action<long, long>?>(),
                It.IsAny<Action<Ksp2Redux.Tools.Launcher.Localization.LogMessage>?>())).ReturnsAsync((fixture.Target3, fixture.Stock));
        var reinstallTarget = fixture.Target3 with { MayConsumeSource = true };
        fixture.Preparation.Setup(service => service.VerifyTargetAsync(reinstallTarget, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await ApplyPlanAsync(reinstall);

        Assert.That(coordinator.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target3.Identity));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(originalBackup));
        Assert.That(fixture.Fs.File.Exists(retiredBackup), Is.False);
        Preserved(fixture);

        var secondUninstall = new InstallPlan();
        secondUninstall.Uninstall();
        await ApplyPlanAsync(secondUninstall);
        Assert.That(fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single(), Is.EqualTo(retiredBackup));
        Assert.That(fixture.Fs.File.ReadAllBytes(retiredBackup), Is.EqualTo(originalBackup));
        Assert.That(coordinator.HasCatalog(fixture.Install), Is.False);

        if (fixture.Fs is RealFileSystem)
        {
            var cache = new CacheService(fixture.Fs, new ZipFileService(fixture.Fs), state);
            cache.RecursivelyCreateCache(fixture.Install);
            Put(fixture.Fs, fixture.Install, Ksp2Install.KSP2_EXE_NAME, "simulated legacy patch");
            cache.RecursivelyRestoreCache(fixture.Install);
            Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
            Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Entry.ExePath),
                Is.EqualTo(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Stock.SourceRoot, Ksp2Install.KSP2_EXE_NAME))));
            Assert.That(fixture.Fs.File.ReadAllBytes(retiredBackup), Is.EqualTo(originalBackup));
            Preserved(fixture);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task CleanStorefrontReinstall_DetachesOldGenerationAndAcceptsFreshInstall(bool pending, bool keepBackup)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = keepBackup;
        await Apply(fixture);
        if (pending)
        {
            var interrupted = fixture.Service((operation, after) =>
            {
                if (operation == "catalog-pending:publish" && after)
                    throw new IOException("Interrupted before entering the engine.");
            });
            await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted, fixture.Target3, initial: false));
        }
        var fs = fixture.Fs;
        string sibling = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        Put(fs, sibling, "keep.txt", USER_BYTES);
        RedownloadStock(fixture);

        var restarted = fixture.Service();
        if (pending)
            Assert.That(restarted.Reconcile(fixture.Entry.Id), Is.Null);
        else
            restarted.EnsureReady(fixture.Install);
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        Assert.That(fixture.Entry.LastInstalledVersion, Is.Null);
        Assert.That(fs.File.ReadAllText(At(fs, sibling, "keep.txt")), Is.EqualTo(USER_BYTES));
        Preserved(fixture);
        Generation(fixture, await Apply(fixture, restarted));
        Preserved(fixture);
    }

    private static void InterruptAfterReady(string operation, bool after)
    {
        if (operation == "operation-ready:publish" && after)
            throw new IOException("Interrupted before entering the engine.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CleanStorefrontReinstall_AfterFirstInstallFailure_ReleasesMissingBackup(bool rolledBack)
    {
        Fixture fixture = Create();
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, fixture.Service(InterruptAfterReady)));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.True);
        if (rolledBack)
            Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)?.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        RedownloadStock(fixture);
        var restarted = fixture.Service();
        Assert.That(restarted.Reconcile(fixture.Entry.Id), Is.Null);
        Generation(fixture, await Apply(fixture, restarted));
        Preserved(fixture);
    }

    private static async Task<Fixture> InterruptArchiveFreeInstallWithSharedConfigAsync()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        Put(fixture.Fs, fixture.Install, "Redux/Config/player.json", USER_BYTES);
        fixture.Fs.Directory.CreateDirectory(At(fixture.Fs, fixture.Target2.SourceRoot, "Redux/Config"));
        var original = fixture.Target2.Manifest;
        var manifest = new StockBaselineManifest(original.BaselineIdentity, original.Provenance,
            original.Files, original.Directories.Append("Redux/Config"));
        var target = fixture.Target2 with
        {
            Identity = fixture.Target2.Identity with { ManifestSha256 = Digest(manifest.ToJson()) },
            Manifest = manifest
        };
        fixture.Preparation.Setup(service => service.VerifyTargetAsync(target, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, fixture.Service(InterruptAfterReady), target));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        return fixture with { Target2 = target };
    }

    /// <summary>
    /// A completed rollback keeps shared settings until a storefront download replaces the game folder.
    /// </summary>
    /// <param name="redownload">Whether to replace the folder after rollback.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StockRedownload_AfterArchiveFreeRollback_AllowsRetryAsync(bool redownload)
    {
        Fixture fixture = await InterruptArchiveFreeInstallWithSharedConfigAsync();
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)?.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        var restarted = fixture.Service();
        if (redownload)
        {
            RedownloadStock(fixture);
            Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete byteS");
            var incomplete = LiveUseSnapshot(fixture);
            restarted.EnsureReady(fixture.Install);
            LiveUseUnchanged(fixture, incomplete);
            Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete bytes");
        }

        restarted.EnsureReady(fixture.Install);
        bool initial = !restarted.HasCatalog(fixture.Install);
        if (!redownload)
            Assert.That(initial, Is.False, "An ordinary rollback must keep the original catalog.");
        Generation(fixture, await Apply(fixture, restarted, initial: initial));
        Assert.That(restarted.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));
        if (!redownload)
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "Redux/Config/player.json")), Is.EqualTo(USER_BYTES));
    }

    /// <summary>
    /// A first install interrupted before the engine starts can roll back while its shared directories still exist.
    /// A cleared folder must instead wait for complete stock and leave the old transaction intact.
    /// </summary>
    /// <param name="redownload">Whether the store replaces the original game folder.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ArchiveFreeFirstInstall_InterruptedBeforeEngine_RecoversAfterRestart(bool redownload)
    {
        Fixture fixture = await InterruptArchiveFreeInstallWithSharedConfigAsync();
        var restarted = fixture.Service();
        if (!redownload)
        {
            var streams = ((Testably.Abstractions.Testing.MockFileSystem)fixture.Fs).Statistics.FileStream;
            int Reads() => streams[At(fixture.Fs, fixture.Install, BUNDLE)].Methods.Count(call => call.Name == "Read");
            int previousReads = Reads();
            int scanned = 0;
            restarted = fixture.Service((name, after) =>
            {
                if (name == "operation-recovered:publish" && !after)
                    scanned = Reads() - previousReads;
            });
            Assert.That(restarted.Reconcile(fixture.Entry.Id)?.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(scanned, Is.EqualTo(2), "Read the live bundle to EOF once before recording the unstarted rollback.");
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "Redux/Config/player.json")), Is.EqualTo(USER_BYTES));
            Preserved(fixture);
            return;
        }

        RedownloadStock(fixture);
        Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete byteS");
        var incomplete = LiveUseSnapshot(fixture);
        Assert.Throws<IOException>(() => restarted.Reconcile(fixture.Entry.Id));
        LiveUseUnchanged(fixture, incomplete);

        Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete bytes");
        Put(fixture.Fs, fixture.Install, "added.bin", USER_BYTES);
        var conflict = LiveUseSnapshot(fixture);
        Assert.Throws<IOException>(() => restarted.Reconcile(fixture.Entry.Id));
        LiveUseUnchanged(fixture, conflict);

        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "added.bin"));
        var before = LiveUseSnapshot(fixture);
        Assert.That(restarted.Reconcile(fixture.Entry.Id), Is.Null);
        string retired = fixture.Fs.Directory.EnumerateFiles(fixture.Storage, "*-reinstalled.json", SearchOption.AllDirectories).Single();
        before[retired] = before[fixture.Head];
        before.Remove(fixture.Head);
        Assert.That(LiveUseSnapshot(fixture), Is.EquivalentTo(before));
        Generation(fixture, await Apply(fixture, restarted));
    }

    private static async Task<Fixture> RedownloadAfterInterruptedStockHandoffAsync(bool archiveMoved)
    {
        Fixture fixture = Create();
        await Apply(fixture);
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "release-stock-backup" && after == archiveMoved)
                throw new IOException("Interrupted during stock backup handoff.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.EqualTo(!archiveMoved));
        RedownloadStock(fixture);
        return fixture;
    }

    /// <summary>
    /// A clean download can replace a committed stock generation whose ZIP was lost with the game folder.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task CleanStorefrontReinstall_AfterStockCommitBeforeBackupMove_ReleasesMissingBackup()
    {
        Fixture fixture = await RedownloadAfterInterruptedStockHandoffAsync(archiveMoved: false);
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        var restarted = fixture.Service();
        Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete byteS");
        restarted.EnsureReady(fixture.Install);
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));

        RedownloadStock(fixture);
        Assert.That(restarted.Reconcile(fixture.Entry.Id), Is.Null);
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        string retired = fixture.Fs.Directory.EnumerateFiles(fixture.Storage, "*-reinstalled.json", SearchOption.AllDirectories).Single();
        Assert.That(fixture.Fs.File.ReadAllBytes(retired), Is.EqualTo(head));
        Generation(fixture, await Apply(fixture, restarted));
        Preserved(fixture);
    }

    /// <summary>
    /// A retained ZIP still requires the recorded pin even when the store replaced the entire game folder.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task CleanStorefrontReinstall_AfterBackupMove_PreservesConflictingArchive()
    {
        Fixture fixture = await RedownloadAfterInterruptedStockHandoffAsync(archiveMoved: true);
        string archive = fixture.Fs.Directory.EnumerateFiles(fixture.Root, "*-released-stock.zip", SearchOption.AllDirectories).Single();
        fixture.Fs.File.WriteAllText(archive, USER_BYTES);
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);

        var restarted = fixture.Service();
        restarted.EnsureReady(fixture.Install);
        Assert.Throws<InvalidDataException>(() => restarted.Reconcile(fixture.Entry.Id));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
        Assert.That(fixture.Fs.File.ReadAllText(archive), Is.EqualTo(USER_BYTES));
        Preserved(fixture);
    }

    /// <summary>
    /// A failed startup save leaves the old release on record but its settings must stay out of a fresh download.
    /// </summary>
    /// <param name="saveRecovers">Whether saving succeeds when startup retries recovery before applying settings.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CleanStorefrontReinstall_StartupSaveFailureLeavesStockBootConfigIntact(bool saveRecovers)
    {
        Fixture fixture = Create();
        var settings = new Dictionary<string, string> { ["enable-directstorage"] = "True" };
        await Apply(fixture, target: WithBootSettings(fixture, fixture.Target2, settings));
        var original = Installs(fixture).Installs;
        original.TryLoadKsp2Install();
        original.ApplyActiveInstallBootConfig();
        Assert.That(fixture.Entry.BootConfigOriginals, Contains.Key("enable-directstorage"));
        RedownloadStock(fixture);
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        var config = Mock.Get(fixture.Configuration);
        config.Setup(service => service.TrySave()).Returns(false);
        var restarted = Installs(fixture).Installs;
        restarted.TryLoadKsp2Install();
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));

        config.Setup(service => service.TrySave()).Returns(saveRecovers);
        restarted.ApplyActiveInstallBootConfig();

        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));
        if (saveRecovers)
        {
            Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.False);
            Assert.That(restarted.Ksp2?.HasManagedCatalog, Is.False);
            Assert.That(fixture.Entry.BootConfigOriginals, Is.Empty);
            Assert.That(fixture.Entry.BootConfigReleaseSettings, Is.Null);
        }
        else
        {
            Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
            Assert.That(fixture.Entry.BootConfigOriginals, Contains.Key("enable-directstorage"));
            Assert.That(fixture.Entry.BootConfigReleaseSettings, Is.EqualTo(settings));
        }
    }

    [Test]
    public async Task CleanStorefrontReinstall_SaveFailureRetainsAuthorityUntilRetry()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        RedownloadStock(fixture);
        fixture.Entry.BootConfigOriginals["gfx-enable-gfx-jobs"] = "1";
        var version = fixture.Entry.LastInstalledVersion;
        var head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        var config = Mock.Get(fixture.Configuration);
        config.Setup(service => service.TrySave()).Returns(false);
        Assert.Throws<IOException>(() => fixture.Service().EnsureReady(fixture.Install));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
        Assert.That(fixture.Entry.LastInstalledVersion, Is.EqualTo(version));
        Assert.That(fixture.Entry.BootConfigOriginals, Contains.Key("gfx-enable-gfx-jobs"));
        config.Setup(service => service.TrySave()).Returns(true);
        fixture.Service().EnsureReady(fixture.Install);
        Assert.That(fixture.Entry.BootConfigOriginals, Is.Empty);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));
        Assert.That(fixture.Service().HasCatalog(fixture.Install), Is.False);
    }

    /// <summary>Neither side of an interrupted install is complete during a partial stock download.</summary>
    /// <param name="changed">Whether the original is corrupt or not yet downloaded.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task IncompleteStorefrontReinstall_ReportsOriginalInsteadOfAbsentReduxDirectory(bool changed)
    {
        Fixture fixture = Create(includeD3D12: true);
        fixture.Entry.KeepStockBackup = false;
        var interrupted = fixture.Service(engineFault: (step, after) =>
        {
            if (step == "journal-mutating:flush" && after)
                throw new IOException("Interrupted a first conversion.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        RedownloadStock(fixture);
        const string original = "obsolete.bin";
        if (changed)
            Put(fixture.Fs, fixture.Install, original, "stock obsolete byteS");
        else
            fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, original));
        var before = LiveUseSnapshot(fixture);
        var service = fixture.Service();
        var failure = Assert.Throws<IOException>(() => service.EnsureReady(fixture.Install))!;
        Assert.That(FullSourceInstallationService.HasRecoveryGuidance(failure), Is.True);
        Assert.That(failure.Message, Does.Contain(original).And.Not.Contain("D3D12"));
        LiveUseUnchanged(fixture, before);

        Put(fixture.Fs, fixture.Install, original, "stock obsolete bytes");
        service.EnsureReady(fixture.Install);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
        Generation(fixture, await Apply(fixture));
    }

    /// <summary>A leftover Redux addition must not prevent a clean retry after the player removes it.</summary>
    /// <param name="boundary">The journal record written before the interruption.</param>
    /// <returns>The verification task.</returns>
    [TestCase("prepared")]
    [TestCase("mutating")]
    [TestCase("committed")]
    public async Task IncompleteStorefrontReinstall_RemovingConflictAllowsRetry(string boundary)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var interrupted = fixture.Service(engineFault: (step, after) =>
        {
            if (step == $"journal-{boundary}:flush" && after)
                throw new IOException("Interrupted a first conversion.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        RedownloadStock(fixture);
        Put(fixture.Fs, fixture.Install, ADDITION, USER_BYTES);
        var before = LiveUseSnapshot(fixture);
        var service = fixture.Service();
        Assert.Catch(() => service.EnsureReady(fixture.Install));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ".redux-transaction.lock")), Is.False);
        LiveUseUnchanged(fixture, before);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ADDITION));
        service.EnsureReady(fixture.Install);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
        Preserved(fixture);
    }

    /// <summary>A conflict arriving during the game-in-use scan must preserve the previous catalog.</summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task IncompleteStorefrontReinstall_RechecksAdditionsBeforeRelease()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        RedownloadStock(fixture);
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        fixture.GameProcesses.Setup(service => service.IsRunning(fixture.Install)).Returns(() =>
        {
            Put(fixture.Fs, fixture.Install, ADDITION, USER_BYTES);
            return false;
        });
        var service = fixture.Service();
        service.EnsureReady(fixture.Install);
        Assert.That(service.HasCatalog(fixture.Install), Is.True);
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, ADDITION)), Is.EqualTo(USER_BYTES));
        fixture.GameProcesses.Setup(mock => mock.IsRunning(fixture.Install)).Returns(false);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ADDITION));
        service.EnsureReady(fixture.Install);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
    }

    [Test]
    public async Task IncompleteStorefrontReinstall_StockRepairRechecksMissingAdditionBeforeLocking()
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync(keepBackup: false);
        var service = fixture.Service((operation, after) =>
        {
            if (operation == "engine-apply" && after)
                throw new IOException("Interrupted before publishing stock repair.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        RedownloadStock(fixture);
        Put(fixture.Fs, fixture.Install, ADDITION, USER_BYTES);
        var before = LiveUseSnapshot(fixture);
        var restarted = fixture.Service();
        Assert.Throws<InvalidDataException>(() => restarted.EnsureReady(fixture.Install));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ".redux-transaction.lock")), Is.False);
        LiveUseUnchanged(fixture, before);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ADDITION));
        restarted.EnsureReady(fixture.Install);
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        Preserved(fixture);
    }

    [Test]
    public async Task IncompleteStorefrontReinstall_ConflictWhileSavingPreservesOldProfile()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        RedownloadStock(fixture);
        var version = fixture.Entry.LastInstalledVersion;
        fixture.Entry.BootConfigOriginals["gfx-enable-gfx-jobs"] = "1";
        var before = fixture.Fs.File.ReadAllBytes(fixture.Head);
        var config = Mock.Get(fixture.Configuration);
        config.Setup(service => service.TrySave()).Returns(() =>
        {
            Put(fixture.Fs, fixture.Install, ADDITION, USER_BYTES);
            return true;
        });
        var restarted = fixture.Service();
        Assert.Throws<IOException>(() => restarted.EnsureReady(fixture.Install));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(before));
        Assert.That(fixture.Entry.LastInstalledVersion, Is.EqualTo(version));
        Assert.That(fixture.Entry.BootConfigOriginals, Contains.Key("gfx-enable-gfx-jobs"));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, ADDITION)), Is.EqualTo(USER_BYTES));
        config.Setup(service => service.TrySave()).Returns(true);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ADDITION));
        restarted.EnsureReady(fixture.Install);
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        Preserved(fixture);
    }

    /// <summary>Cancellation while saving the stock profile leaves the original catalog and settings in force.</summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task SteamRedownload_CancellationBeforeReleaseRestoresProfileAsync()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        fixture.Entry.BootConfigOriginals["gfx-enable-gfx-jobs"] = "1";
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        string previous = JsonSerializer.Serialize(fixture.Entry);
        string? saved = null;
        using var cancellation = new CancellationTokenSource();
        Mock.Get(fixture.Configuration).Setup(service => service.TrySave()).Returns(() =>
        {
            saved = JsonSerializer.Serialize(fixture.Entry);
            cancellation.Cancel();
            return true;
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RedownloadClearedGameAsync(fixture, fixture.Service(), cancellation.Token));

        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
        Assert.That(JsonSerializer.Serialize(fixture.Entry), Is.EqualTo(previous));
        Assert.That(saved, Is.EqualTo(previous));
        Preserved(fixture);
    }

    /// <summary>Cancellation during optional cleanup stops deletion without undoing the verified Steam download.</summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Win")]
    public async Task SteamRedownload_CancellationDuringCleanupKeepsReleasedStockAsync()
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        var interrupted = fixture.Service(engineFault: (step, after) =>
        {
            if (step == "journal-prepared:flush" && after)
                throw new IOException("Interrupted a first conversion.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        var fs = fixture.Fs;
        byte[] head = fs.File.ReadAllBytes(fixture.Head);
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string source = fs.Directory.EnumerateDirectories(storage, "*-source").Single();
        string work = fs.Directory.EnumerateDirectories(storage, "*-work").Single();
        int SourceFiles() => fs.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Count();
        int before = SourceFiles();
        var evidence = LiveUseSnapshot(fixture with { Root = work });
        using var cancellation = new CancellationTokenSource();
        var service = fixture.Service(engineFault: (step, after) =>
        {
            if (step == "retirement-delete-file" && after)
                cancellation.Cancel();
        });

        bool released = await RedownloadClearedGameAsync(fixture, service, cancellation.Token);

        Assert.That(released, Is.True);
        Assert.That(cancellation.IsCancellationRequested, Is.True);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
        string retired = fs.Directory.EnumerateFiles(fixture.Storage, "*-reinstalled.json", SearchOption.AllDirectories).Single();
        Assert.That(fs.File.ReadAllBytes(retired), Is.EqualTo(head));
        Assert.That(SourceFiles(), Is.EqualTo(before - 1));
        Assert.That(LiveUseSnapshot(fixture with { Root = work }), Is.EquivalentTo(evidence));
        Preserved(fixture);
    }

    private static Task<bool> RedownloadClearedGameAsync(Fixture fixture, FullSourceInstallationService service, CancellationToken ct)
    {
        fixture.Fs.Directory.Delete(fixture.Install, true);
        fixture.Fs.Directory.CreateDirectory(fixture.Install);
        return service.TryRedownloadClearedGameAsync(fixture.Install, _ =>
        {
            RedownloadStock(fixture);
            return Task.CompletedTask;
        }, ct);
    }

    /// <summary>Only a verified replacement can release the private files of an interrupted first install.</summary>
    /// <param name="conflict">An optional reason to keep the original payloads.</param>
    /// <param name="boundary">The last complete journal state.</param>
    /// <returns>The verification task.</returns>
    [TestCase(null, "prepared")]
    [TestCase(null, "committed")]
    [TestCase(null, "mutating")]
    [TestCase(null, "rollback-additions")]
    [TestCase("bad addition record", "rollback-additions")]
    [TestCase("unknown")]
    [TestCase("changed")]
    [TestCase("plan")]
    [TestCase("authority")]
    [TestCase("other profile")]
    [Platform("Win")]
    public async Task CleanStorefrontReinstall_ReclaimsOnlyVerifiedInterruptedPayloads(string? conflict, string boundary = "mutating")
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        var fs = fixture.Fs;
        int index = fixture.Target2.Manifest.Files.ToList().FindIndex(file => file.Path == ADDITION);
        string checkpoint = boundary is "mutating" or "rollback-additions" ? $"install-{index}:publish" : $"journal-{boundary}:flush";
        var interrupted = fixture.Service(engineFault: (step, after) =>
        {
            if (step == checkpoint && after)
                throw new IOException("Interrupted a first conversion.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string source = fs.Directory.EnumerateDirectories(storage, "*-source").Single();
        string work = fs.Directory.EnumerateDirectories(storage, "*-work").Single();
        Assert.That(fs.File.Exists(At(fs, fixture.Install, ADDITION)), Is.EqualTo(boundary != "prepared"));
        if (boundary == "rollback-additions")
        {
            var recovery = fixture.Service(engineFault: (step, after) =>
            {
                if (step == "rollback-additions:flush" && after)
                    throw new IOException("Interrupted before rollback.");
            });
            Assert.Throws<IOException>(() => recovery.Reconcile(fixture.Entry.Id));
            Assert.That(fs.File.Exists(At(fs, work, "rollback-additions")), Is.True);
            Assert.That(fs.File.Exists(At(fs, work, "recovery")), Is.False);
            if (conflict == "bad addition record")
                Put(fs, work, "rollback-additions", USER_BYTES);
        }
        Put(fs, storage, "keep.txt", USER_BYTES);
        RedownloadStock(fixture);
        if (conflict == "unknown")
            Put(fs, source, "keep.txt", USER_BYTES);
        if (conflict == "changed")
        {
            string removed = fs.Directory.EnumerateFiles(At(fs, work, "removed")).First();
            byte[] bytes = fs.File.ReadAllBytes(removed);
            bytes[0] ^= 1;
            fs.File.WriteAllBytes(removed, bytes);
        }
        if (conflict == "plan")
            Put(fs, work, "plan.json", USER_BYTES);
        if (conflict == "authority")
            fs.File.Delete(At(fs, work, "windows-publication-v2"));
        if (conflict == "other profile")
            fixture.Configuration.Config.Ksp2Installs.Add(new Ksp2InstallEntry { ExePath = At(fs, source, "KSP2_x64.exe") });
        var before = fs.Directory.EnumerateFiles(storage, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => Digest(fs.File.ReadAllBytes(path)));
        var restarted = fixture.Service();
        if (conflict == "other profile")
            Assert.Throws<InvalidDataException>(() => restarted.Reconcile(fixture.Entry.Id));
        else
            Assert.That(restarted.Reconcile(fixture.Entry.Id), Is.Null);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, ".redux-transaction.lock")), Is.False);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, ".redux-transaction.active")), Is.False);
        Preserved(fixture);
        if (conflict is not null)
        {
            foreach (var (path, digest) in before)
                Assert.That(Digest(fs.File.ReadAllBytes(path)), Is.EqualTo(digest), path);
            return;
        }

        Assert.That(fs.Directory.Exists(source), Is.False);
        Assert.That(fs.Directory.EnumerateDirectories(work), Is.Empty);
        foreach (string path in new[] { At(fs, work, "plan.json"), At(fs, work, "journal"), At(fs, storage, "keep.txt") })
            Assert.That(Digest(fs.File.ReadAllBytes(path)), Is.EqualTo(before[path]));
        Put(fs, source, "keep.txt", USER_BYTES);
        Generation(fixture, await Apply(fixture));
        Assert.That(fs.File.ReadAllText(At(fs, source, "keep.txt")), Is.EqualTo(USER_BYTES));
    }

    /// <summary>
    /// A changed sibling profile permits verified stock to replace a pending install but cannot authorize deleting its payloads.
    /// </summary>
    /// <param name="retarget">Whether the other profile moved to a different game instead of being removed.</param>
    /// <param name="beforeEngine">Whether the interruption preceded creation of the transaction work directory.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [Platform("Win")]
    public async Task StockRedownload_ChangedSiblingProfile_PreservesInterruptedPayloadsAsync(bool retarget, bool beforeEngine)
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        var fs = fixture.Fs;
        Fixture other = Create(fs, At(fs, fixture.Root, "other"));
        fixture.Configuration.Config.Ksp2Installs.Add(other.Entry);
        int index = fixture.Target2.Manifest.Files.ToList().FindIndex(file => file.Path == ADDITION);
        var interrupted = beforeEngine ? fixture.Service(InterruptAfterReady) : fixture.Service(engineFault: (step, after) =>
        {
            if (step == $"install-{index}:publish" && after)
                throw new IOException("Interrupted after publishing a Redux file.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, ADDITION)), Is.EqualTo(!beforeEngine));
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        Assert.That(fs.Directory.EnumerateDirectories(storage, "*-work").Any(), Is.EqualTo(!beforeEngine));
        string source = fs.Directory.EnumerateDirectories(storage, "*-source").Single();
        Assert.That(fs.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories), Is.Not.Empty);
        var historical = LiveUseSnapshot(fixture with { Root = storage });

        var installs = Installs(fixture).Installs;
        if (retarget)
        {
            installs.UpdateInstallExePath(other.Entry.Id, At(fs, other.Stock.SourceRoot, Ksp2Install.KSP2_EXE_NAME));
            other.Entry.BootConfigOriginals["gfx-enable-gfx-jobs"] = "1";
        }
        else
        {
            installs.RemoveInstall(other.Entry.Id);
        }
        var otherFiles = LiveUseSnapshot(other);
        string otherSettings = JsonSerializer.Serialize(other.Entry);
        RedownloadStock(fixture);
        fs.File.Delete(At(fs, fixture.Install, "obsolete.bin"));
        var incomplete = LiveUseSnapshot(fixture);
        installs.TryLoadKsp2Install();
        LiveUseUnchanged(fixture, incomplete);

        Put(fs, fixture.Install, "obsolete.bin", "stock obsolete bytes");
        var restarted = fixture.Service();
        byte[] head = fs.File.ReadAllBytes(fixture.Head);
        Assert.That(restarted.Reconcile(fixture.Entry.Id), Is.Null);
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        string retired = fs.Directory.EnumerateFiles(fixture.Storage, "*-reinstalled.json", SearchOption.AllDirectories).Single();
        Assert.That(fs.File.ReadAllBytes(retired), Is.EqualTo(head));
        Assert.That(LiveUseSnapshot(fixture with { Root = storage }), Is.EquivalentTo(historical));
        Generation(fixture, await Apply(fixture, restarted, fixture.Target3));
        Assert.That(restarted.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target3.Identity));
        foreach (var (path, digest) in historical)
        {
            Assert.That(Digest(fs.File.ReadAllBytes(path)), Is.EqualTo(digest), path);
        }
        Assert.That(LiveUseSnapshot(other), Is.EquivalentTo(otherFiles));
        Assert.That(fixture.Configuration.Config.Ksp2Installs.Contains(other.Entry), Is.EqualTo(retarget));
        Assert.That(JsonSerializer.Serialize(other.Entry), Is.EqualTo(otherSettings));
    }

    private static void RedownloadStock(Fixture fixture)
    {
        var fs = fixture.Fs;
        fs.Directory.Delete(fixture.Install, true);
        foreach (string directory in fixture.Stock.Stock.Directories)
            fs.Directory.CreateDirectory(At(fs, fixture.Install, directory));
        foreach (StockBaselineFile file in fixture.Stock.Stock.Files)
            Put(fs, fixture.Install, file.Path, fs.File.ReadAllText(At(fs, fixture.Stock.SourceRoot, file.Path)));
        Put(fs, fixture.Install, BOOT, STOCK_BOOT);
        Put(fs, fixture.Install, UNKNOWN, USER_BYTES);
        Put(fs, fixture.Install, RETAINED, "explicit retained bytes");
        Put(fs, fixture.Install, "retired/user.bin", USER_BYTES);
    }

    /// <summary>
    /// An interrupted archive-free restoration must not carry its boot undo record or learned directories into a fresh game.
    /// </summary>
    /// <param name="entryPoint">The first operation to see the new folder.</param>
    /// <param name="previousBackup">Whether an earlier generation released a stock ZIP.</param>
    /// <returns>The verification task.</returns>
    [TestCase("install", false)]
    [TestCase("startup", false)]
    [TestCase("launch", false)]
    [TestCase("startup", true)]
    [TestCase("launch", true)]
    public async Task CleanStorefrontReinstall_AfterOmittedBackupStockCommit_DetachesBeforeUse(string entryPoint, bool previousBackup)
    {
        Fixture fixture = Create(includeD3D12: true);
        string? released = null;
        byte[]? originalBackup = null;
        if (previousBackup)
        {
            await Apply(fixture);
            originalBackup = fixture.Fs.File.ReadAllBytes(fixture.Archive);
            await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
            released = fixture.Fs.Directory.EnumerateFiles(fixture.Root, "*-released-stock.zip", SearchOption.AllDirectories).Single();
        }
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        await Apply(fixture);
        var original = Installs(fixture).Installs;
        original.TryLoadKsp2Install();
        original.ApplyActiveInstallBootConfig();
        Assert.That(fixture.Entry.BootConfigOriginals, Contains.Key("gfx-enable-gfx-jobs"));
        Put(fixture.Fs, fixture.Install, "D3D12/user.bin", USER_BYTES);
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "catalog-ownership:publish" && after)
                throw new IOException("Interrupted after publishing stock.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        fixture.Entry.StockSourceFolder = null;
        RedownloadStock(fixture);
        const string freshBoot = STOCK_BOOT + "gfx-enable-gfx-jobs=1\r\n";
        Put(fixture.Fs, fixture.Install, BOOT, freshBoot);

        if (entryPoint == "install")
        {
            var service = fixture.Service();
            service.EnsureReady(fixture.Install);
            Generation(fixture, await Apply(fixture, service, initial: !service.HasCatalog(fixture.Install)));
            Assert.That(fixture.Entry.BootConfigOriginals, Is.Empty);
            return;
        }

        var (installs, guard) = Installs(fixture);
        if (entryPoint == "launch")
        {
            using var lease = guard.AcquireLaunchLease(fixture.Install);
        }
        else
        {
            installs.TryLoadKsp2Install();
            installs.ApplyActiveInstallBootConfig();
        }

        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(freshBoot));
        Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.False);
        Assert.That(fixture.Entry.BootConfigOriginals, Is.Empty);
        Generation(fixture, await Apply(fixture));
        if (released is not null)
            Assert.That(fixture.Fs.File.ReadAllBytes(released), Is.EqualTo(originalBackup));
    }

    private static async Task InterruptUpdateAsync(Fixture fixture, bool afterEngine)
    {
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "engine-apply" && after == afterEngine)
                throw new IOException("Interrupted during the update.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted, fixture.Target3, initial: false));
    }

    /// <summary>
    /// Opening the launcher partway through a download must leave the folder eligible for detachment when it finishes.
    /// </summary>
    /// <param name="afterEngine">Whether a pending update reached the engine, or null for a published release.</param>
    /// <param name="hasExe">Whether the store has downloaded the executable.</param>
    /// <returns>The verification task.</returns>
    [TestCase(null, false)]
    [TestCase(null, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task IncompleteStorefrontReinstall_StartupAllowsDownloadToFinish(bool? afterEngine, bool hasExe)
    {
        Fixture fixture = Create();
        await Apply(fixture);
        if (afterEngine is { } completed)
        {
            await InterruptUpdateAsync(fixture, completed);
        }
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        RedownloadStock(fixture);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "obsolete.bin"));
        if (!hasExe)
        {
            fixture.Fs.File.Delete(fixture.Entry.ExePath);
        }

        var installs = Installs(fixture).Installs;
        installs.TryLoadKsp2Install();
        installs.ApplyActiveInstallBootConfig();
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ".redux-transaction.lock")), Is.False);
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));

        Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete bytes");
        if (!hasExe)
        {
            Put(fixture.Fs, fixture.Install, Ksp2Install.KSP2_EXE_NAME, "original stock executable");
        }
        installs.TryLoadKsp2Install();
        installs.ApplyActiveInstallBootConfig();
        Assert.That(installs.Ksp2?.HasManagedCatalog, Is.False);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));
        Generation(fixture, await Apply(fixture));
    }

    /// <summary>
    /// Recovery can still verify either side of an interrupted update when the lock file is gone.
    /// </summary>
    /// <param name="afterEngine">Whether the engine already committed the target.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingTransactionLock_RecoversCompleteManagedGeneration(bool afterEngine)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        await InterruptUpdateAsync(fixture, afterEngine);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ".redux-transaction.lock"));

        var restarted = fixture.Service();
        restarted.EnsureReady(fixture.Install);
        var target = afterEngine ? fixture.Target3 : fixture.Target2;
        Assert.That(restarted.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(target.Identity));
        Generation(fixture, restarted.Reconcile(fixture.Entry.Id)!);
    }

    /// <summary>
    /// A damaged managed install can still be selected for repair while boot writes are deferred.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task MissingTransactionLock_DamagedReleaseStillAllowsExplicitRepair()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ".redux-transaction.lock"));
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));

        var installs = Installs(fixture).Installs;
        installs.TryLoadKsp2Install();
        installs.ApplyActiveInstallBootConfig();
        Assert.That(installs.Ksp2?.ManagedRelease, Is.EqualTo(fixture.Target2.Identity));
        string boot = At(fixture.Fs, fixture.Install, BOOT);
        Assert.That(fixture.Fs.File.ReadAllText(boot), Is.EqualTo(STOCK_BOOT));

        Generation(fixture, await Apply(fixture, initial: false, repair: true));
        installs.ApplyActiveInstallBootConfig();
        Assert.That(fixture.Fs.File.ReadAllText(boot), Is.EqualTo(STOCK_BOOT + "gfx-enable-gfx-jobs=0\r\n"));
    }

    [TestCase("corrupt")]
    [TestCase("addon")]
    [TestCase("lock")]
    [TestCase("zip")]
    public async Task IncompleteStorefrontReinstall_KeepsItsGeneration(string state)
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync(keepBackup: state == "zip", clean: state != "addon");
        if (state != "lock")
            fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, ".redux-transaction.lock"));
        if (state == "corrupt")
            Put(fixture.Fs, fixture.Install, "obsolete.bin", "stock obsolete byteS");
        var service = fixture.Service();
        var before = LiveUseSnapshot(fixture);
        service.EnsureReady(fixture.Install);
        Assert.That(service.HasCatalog(fixture.Install), Is.True);
        Assert.That(LiveUseSnapshot(fixture), Is.EquivalentTo(before));
    }

    private static async Task<Fixture> RestoreStockOutsideLauncherAsync(bool keepBackup = true, bool clean = true)
    {
        Fixture fixture = Create(includeD3D12: true);
        fixture.Entry.KeepStockBackup = keepBackup;
        await Apply(fixture);
        fixture.Fs.Directory.Delete(At(fixture.Fs, fixture.Install, "D3D12"), recursive: true);

        // Store verification leaves Redux additions in place. A clean reinstall removes them.
        if (clean)
            fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "added.bin"));
        foreach (StockBaselineFile file in fixture.Stock.Stock.Files)
        {
            string original = At(fixture.Fs, fixture.Stock.SourceRoot, file.Path);
            Put(fixture.Fs, fixture.Install, file.Path, fixture.Fs.File.ReadAllText(original));
        }
        return fixture;
    }

    /// <summary>
    /// Repair can reinstall all Redux files while leaving stock-only files and directories on disk.
    /// </summary>
    /// <param name="keepBackup">Whether to restore missing stock files from the archive or a separate folder.</param>
    /// <returns>The verification task.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task MixedStock_UninstallAfterRepairPreservesOriginalsAndReleasesProfileAsync(bool keepBackup)
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync(keepBackup);
        if (!keepBackup)
            fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        Generation(fixture, await Apply(fixture, initial: false, repair: true));
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "obsolete.bin"));
        string original = At(fixture.Fs, fixture.Install, "retired/tree/owned.bin");
        var timestamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fixture.Fs.File.SetLastWriteTimeUtc(original, timestamp);
        Put(fixture.Fs, fixture.Install, "retired/tree/user.txt", USER_BYTES);

        var service = fixture.Service();
        var stock = await service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);

        Assert.That(stock.Generation.ToJson(), Is.EqualTo(fixture.Stock.Stock.ToJson()));
        Generation(fixture, stock);
        Assert.That(fixture.Fs.File.GetLastWriteTimeUtc(original), Is.EqualTo(timestamp));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "retired/tree/user.txt")), Is.EqualTo(USER_BYTES));
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
        var installs = Installs(fixture).Installs;
        installs.RemoveInstall(fixture.Entry.Id);
        Assert.That(installs.Entries, Is.Empty);
    }

    /// <summary>
    /// A single modified file blocks uninstall without reporting or changing verified originals.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task MixedStock_ConflictsListOnlyFilesThatDifferFromStockAsync()
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync();
        await Apply(fixture, initial: false, repair: true);
        Put(fixture.Fs, fixture.Install, "obsolete.bin", "STOCK OBSOLETE BYTES");
        var before = LiveUseSnapshot(fixture);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));

        Assert.That(failure!.Message, Does.Contain("obsolete.bin").And.Not.Contain("retired/tree"));
        LiveUseUnchanged(fixture, before);
    }

    /// <summary>
    /// The transaction checks the original files again after the initial collision scan.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task MixedStock_ChangedOriginalAfterVerificationStopsBeforeMutationAsync()
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync();
        await Apply(fixture, initial: false, repair: true);
        var service = fixture.Service((operation, after) =>
        {
            if (operation == "engine-apply" && !after)
                Put(fixture.Fs, fixture.Install, "obsolete.bin", USER_BYTES);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));

        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "obsolete.bin")), Is.EqualTo(USER_BYTES));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "added.bin")), Is.EqualTo("generation two addition"));
        Assert.That(service.HasCatalog(fixture.Install), Is.True);
    }

    /// <summary>
    /// Recovery must distinguish the stock files already on disk from the ones restored by the transaction.
    /// </summary>
    /// <param name="committed">Whether to interrupt publication before or after the engine commits.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MixedStock_InterruptedUninstallKeepsPreexistingStockPathsAsync(bool committed)
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync();
        await Apply(fixture, initial: false, repair: true);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "obsolete.bin"));
        var interrupted = fixture.Service((operation, after) =>
        {
            if (committed && operation == "engine-apply" && after)
                throw new IOException("Simulated interruption after commit.");
        }, (operation, after) =>
        {
            if (!committed && operation.StartsWith("install-", StringComparison.Ordinal) && after &&
                fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "obsolete.bin")))
                throw new IOException("Simulated interruption during publication.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));

        var service = fixture.Service();
        var stock = await service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Generation(fixture, stock);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
        Generation(fixture, await Apply(fixture, service));
    }

    /// <summary>
    /// Explicit uninstall releases an externally restored stock installation without a second stock source.
    /// </summary>
    /// <param name="keepBackup">Whether the original install requested an offline backup.</param>
    /// <param name="removeBackup">Whether the external reinstall also removed the archive.</param>
    /// <param name="clean">Whether the store removed the extra file that Redux installed.</param>
    /// <returns>The verification task.</returns>
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    [TestCase(false, false, true)]
    [TestCase(false, false, false)]
    public async Task ExternallyRestoredStock_UninstallReleasesProfileAsync(bool keepBackup, bool removeBackup, bool clean)
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync(keepBackup, clean);
        if (removeBackup)
            fixture.Fs.File.Delete(fixture.Archive);
        byte[]? backup = keepBackup && !removeBackup ? fixture.Fs.File.ReadAllBytes(fixture.Archive) : null;

        var installs = Installs(fixture).Installs;
        installs.TryLoadKsp2Install();
        Assert.That(installs.Ksp2?.ManagedRelease, Is.EqualTo(fixture.Target2.Identity));
        Assert.Throws<IOException>(() => installs.RemoveInstall(fixture.Entry.Id));

        var stock = await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);

        Assert.That(stock.Release, Is.Null);
        Assert.That(stock.Generation.ToJson(), Is.EqualTo(fixture.Stock.Stock.ToJson()));
        Generation(fixture, stock);
        Assert.That(fixture.Entry.LastInstalledVersion, Is.Null);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "added.bin")), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        if (backup is not null)
        {
            string retained = fixture.Fs.Directory.EnumerateFiles(fixture.Root, "*-released-stock.zip", SearchOption.AllDirectories).Single();
            Assert.That(fixture.Fs.File.ReadAllBytes(retained), Is.EqualTo(backup));
        }
        installs.RemoveInstall(fixture.Entry.Id);
        Assert.That(installs.Entries, Is.Empty);
    }

    /// <summary>
    /// Uninstall preserves a modified bundle or a changed Redux addition even with the stock executable.
    /// </summary>
    /// <param name="file">The file changed after the store restored stock.</param>
    /// <returns>The verification task.</returns>
    [TestCase(BUNDLE)]
    [TestCase("added.bin")]
    public async Task ExternallyRestoredStock_ModifiedFilePreservesInstallationAsync(string file)
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync(clean: false);
        string path = At(fixture.Fs, fixture.Install, file);
        Put(fixture.Fs, fixture.Install, file, fixture.Fs.File.ReadAllText(path).ToUpperInvariant());
        var before = LiveUseSnapshot(fixture);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));

        if (file == "added.bin")
            Assert.That(failure!.Message, Does.Contain(file));
        LiveUseUnchanged(fixture, before);
        Assert.That(fixture.Service().GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));
    }

    /// <summary>
    /// A restarted uninstall can recover the stock observation and release the profile after a rollback or commit.
    /// </summary>
    /// <param name="committed">Whether the engine committed before interruption.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExternallyRestoredStock_InterruptedUninstallCanRetryAsync(bool committed)
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync(keepBackup: false, clean: false);
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "engine-apply" && after == committed)
                throw new IOException("Simulated interruption during uninstall.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.Throws<IOException>(() => Installs(fixture).Installs.RemoveInstall(fixture.Entry.Id));

        var service = fixture.Service();
        var result = await service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Generation(fixture, result);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "added.bin")), Is.False);
        Generation(fixture, await Apply(fixture, service));
    }

    /// <summary>
    /// A file added after verification cannot be silently dropped from the catalog or removed on retry.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task ExternallyRestoredStock_FileReappearsBeforeCommitAsync()
    {
        Fixture fixture = await RestoreStockOutsideLauncherAsync();
        var service = fixture.Service((operation, after) =>
        {
            if (operation == "engine-apply" && !after)
                Put(fixture.Fs, fixture.Install, "added.bin", USER_BYTES);
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(service.HasCatalog(fixture.Install), Is.True);
        string added = At(fixture.Fs, fixture.Install, "added.bin");
        Assert.That(fixture.Fs.File.ReadAllText(added), Is.EqualTo(USER_BYTES));
        fixture.Fs.File.Move(added, At(fixture.Fs, fixture.Install, "saved.bin"));
        var result = await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Generation(fixture, result);
        Assert.That(service.HasCatalog(fixture.Install), Is.False);
    }

    [Test]
    public async Task OmittedBackup_RejectsWrongStockAndRetriesInterruptedHandoff()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        string stock = fixture.Stock.SourceRoot;
        fixture.Entry.StockSourceFolder = fixture.Target3.SourceRoot;
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "release-stock-catalog" && !after)
                throw new IOException("Stopped just before stock handoff.");
        });
        Task UninstallAsync(FullSourceInstallationService service) =>
            service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);

        var missing = await Assert.ThrowsAsync<InvalidDataException>(() => UninstallAsync(interrupted));
        Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(interrupted.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));
        fixture.Entry.StockSourceFolder = stock;
        await Assert.ThrowsAsync<IOException>(() => UninstallAsync(interrupted));
        Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.True);
        fixture.Entry.StockSourceFolder = null;
        await UninstallAsync(fixture.Service());
        Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fixture.Fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo("original stock executable"));
        Preserved(fixture);
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, true)]
    [TestCase(true, true, true)]
    public async Task StockHandoff_RetryChecksRestoredBytesBeforeAndAfterDownloading(bool moved, bool damageArchive,
        bool duringDownload)
    {
        Fixture fixture = Create();
        await Apply(fixture);
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "release-stock-backup" && after == moved)
                throw new IOException("Interrupted while releasing the original backup.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        var fs = fixture.Fs;
        string archive = moved ? fs.Directory.EnumerateFiles(fixture.Root, "*-released-stock.zip", SearchOption.AllDirectories).Single()
            : fixture.Archive;
        string path = damageArchive ? archive : fixture.Entry.ExePath;
        byte[] changed = fs.File.ReadAllBytes(path);
        changed[^1] ^= 1;
        if (!duringDownload)
            fs.File.WriteAllBytes(path, changed);

        bool downloaded = false;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service().UninstallToStockWithMessagesAsync(
            fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install,
            _ => throw new AssertionException("Patching started with damaged recovery data."), () =>
            {
                downloaded = true;
                if (duringDownload)
                    fs.File.WriteAllBytes(path, changed);
                return Task.CompletedTask;
            }));
        Assert.That(downloaded, Is.EqualTo(duringDownload));
        Assert.That(FullSourceInstallationService.HasRecoveryGuidance(error!), Is.True);
        Assert.That(fs.File.ReadAllBytes(path), Is.EqualTo(changed));
        Assert.That(fs.File.Exists(fixture.Head), Is.True);

        changed[^1] ^= 1;
        fs.File.WriteAllBytes(path, changed);
        var retry = new List<string>();
        await fixture.Service().UninstallToStockWithMessagesAsync(fixture.Entry.Id, _ => { }, CancellationToken.None,
            fixture.Install, _ =>
            {
                retry.Add("patch");
                return Task.CompletedTask;
            }, () =>
            {
                retry.Add("download");
                return Task.CompletedTask;
            });
        Assert.That(retry, Is.EqualTo(new[] { "download", "patch" }));
        Assert.That(fs.File.Exists(fixture.Head), Is.False);
    }

    [Test]
    public async Task Recover_InterruptedAfterMovingBackup_BlocksLegacyAndResumesFromVerifiedStock()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        byte[] originalBackup = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        var interruptedRetirement = fixture.Service(engineFault: (operation, after) =>
        {
            if (operation == "retirement-complete:write" && !after)
                throw new IOException("Launcher exited with a torn retirement receipt.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            interruptedRetirement.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(originalBackup));
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string tornReceipt = fixture.Fs.Directory.EnumerateFiles(storage, "payload-retirement.complete", SearchOption.AllDirectories)
            .Single(path => fixture.Fs.FileInfo.New(path).Length == 0);

        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "release-stock-backup" && after)
                throw new IOException("Launcher exited after moving the backup.");
        });

        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));

        var restarted = fixture.Service();
        var state = new InstallationStateService(fixture.Fs, new ZipFileService(fixture.Fs), restarted);
        Assert.That(restarted.DescribeStockBackup(fixture.Entry.Id), Is.EqualTo("pending recovery"),
            "The archive moved before the interruption. Reporting it missing would send the user looking for a replacement.");
        Assert.Throws<IOException>(() => state.EnsureLegacyMutationAllowed(fixture.Install));
        using (state.AcquireLaunchLease(fixture.Install)) { }
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Head), Is.True);
        Assert.That(fixture.Fs.FileInfo.New(tornReceipt).Length, Is.GreaterThan(0));

        string retiredBackup = fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
        fixture.Fs.File.WriteAllBytes(retiredBackup, new byte[] { 1, 2, 3 });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            restarted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.Throws<IOException>(() => state.EnsureLegacyMutationAllowed(fixture.Install));
        Assert.That(fixture.Fs.File.ReadAllBytes(retiredBackup), Is.EqualTo(new byte[] { 1, 2, 3 }));

        fixture.Fs.File.WriteAllBytes(retiredBackup, originalBackup);
        using var output = new StringWriter();
        Assert.That(await new FullSourceCommand().RunWithContextAsync(Context(fixture, output), new FullSourceSettings
        {
            Operation = "recover", Install = fixture.Entry.Id.ToString()
        }), Is.EqualTo(ExitCode.SUCCESS), output.ToString());
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        Assert.DoesNotThrow(() => state.EnsureLegacyMutationAllowed(fixture.Install));
        Preserved(fixture);
    }

    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    [TestCase(false, false, false)]
    public async Task StockHandoff_LearnedDirectoriesAreReusableOnlyByTheOriginalInstallation(bool sameProfile,
        bool configureCaseAlias, bool parkArchive)
    {
        Fixture fixture = Create();
        const string releaseFile = "Redux/managed.bin";
        const string releaseContents = "published Redux bytes";
        const string userFile = "Redux/config.json";
        Put(fixture.Fs, fixture.Target2.SourceRoot, releaseFile, releaseContents);
        var original = fixture.Target2.Manifest;
        var manifest = new StockBaselineManifest(original.BaselineIdentity, original.Provenance,
            original.Files.Append(new StockBaselineFile(releaseFile, releaseContents.Length,
                Digest(Encoding.UTF8.GetBytes(releaseContents)))), original.Directories.Append("Redux"));
        var target = fixture.Target2 with
        {
            Identity = fixture.Target2.Identity with { ManifestSha256 = Digest(manifest.ToJson()) },
            Manifest = manifest
        };
        fixture.Preparation.Setup(service => service.VerifyTargetAsync(target, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        await Apply(fixture, target: target);
        Put(fixture.Fs, fixture.Install, userFile, USER_BYTES);

        await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, releaseFile)), Is.False);
        if (parkArchive)
        {
            string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
            string archive = fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
            fixture.Fs.File.Move(archive, fixture.Fs.Path.Combine(fixture.Root, "parked-stock.zip"));
        }

        if (sameProfile)
        {
            Fixture reinstall = fixture;
            if (configureCaseAlias)
            {
                var stock = fixture.Stock with { UnownedDirectories = [.. fixture.Stock.UnownedDirectories, "redux"] };
                fixture.Preparation.Setup(service => service.VerifyStockAsync(stock, It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);
                reinstall = fixture with { Stock = stock };
            }
            reinstall.Service().PreflightInitialInstall(reinstall.Entry.Id, reinstall.Install, reinstall.Stock, manifest, CancellationToken.None);
            await Apply(reinstall, target: target);
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, releaseFile)), Is.EqualTo(releaseContents));
        }
        else
        {
            // A separate profile must make its own decision about the occupied path.
            var newEntry = new Ksp2InstallEntry { ExePath = fixture.Entry.ExePath };
            fixture.Configuration.Config.Ksp2Installs = [newEntry];
            var preflight = Assert.Throws<InvalidDataException>(() => fixture.Service().PreflightInitialInstall(newEntry.Id,
                fixture.Install, fixture.Stock, manifest, CancellationToken.None));
            Assert.That(preflight!.Message, Does.Contain("'Redux'"));
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture with { Entry = newEntry }, target: target));
            Assert.That(failure?.Message, Does.Contain("'Redux'"));
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, releaseFile)), Is.False);
        }
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, userFile)), Is.EqualTo(USER_BYTES));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BackupProgress_OnlyFinishesWhenTheChecksumMatches(bool damaged)
    {
        Fixture fixture = Create();
        await Apply(fixture);
        if (damaged)
        {
            byte[] bytes = fixture.Fs.File.ReadAllBytes(fixture.Archive);
            bytes[^1] ^= 1;
            fixture.Fs.File.WriteAllBytes(fixture.Archive, bytes);
        }

        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(_ => { }, samples.Add, new InstallProgressClockTest.ManualTime());
        using var context = clock.Enter();
        var status = fixture.Service().Reconcile(fixture.Entry.Id);
        Assert.That(status!.ArchiveFailure is not null, Is.EqualTo(damaged));
        var checks = samples.Where(sample => sample.Caption.StartsWith("Verifying the original game backup", StringComparison.Ordinal));
        Assert.That(checks.Any(sample => sample.Completed == 0), Is.True);
        Assert.That(checks.Any(sample => sample.Completed == sample.Total), Is.EqualTo(!damaged));
    }

    [Test]
    public async Task Diagnostics_DistinguishAnInactiveArchiveFromTheCurrentStockBackup()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        string archive = fixture.Fs.Directory.EnumerateFiles(fixture.Root, "*-released-stock.zip", SearchOption.AllDirectories).Single();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);

        var service = fixture.Service();
        var before = LiveUseSnapshot(fixture);
        Assert.That(service.DescribeStockBackup(fixture.Entry.Id),
            Is.EqualTo("not kept for this install (separate archive found, contents unchecked)"));
        Assert.That(LiveUseSnapshot(fixture), Is.EquivalentTo(before));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        fixture.Fs.File.Move(archive, archive + ".parked");
        Assert.That(service.DescribeStockBackup(fixture.Entry.Id), Is.EqualTo("not kept"));
    }

    [Test]
    public async Task Reinstall_InterruptedAfterReusingBackup_RecoversWithoutLeavingAnotherArchive()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        byte[] originalBackup = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        var interrupted = fixture.Service((operation, after) =>
        {
            if (operation == "reuse-released-stock-backup" && after)
                throw new IOException("Launcher exited after recovering the original archive.");
        });

        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(originalBackup));
        var resumed = fixture.Service();
        Assert.That(resumed.Reconcile(fixture.Entry.Id)?.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        await Apply(fixture, resumed);
        Assert.That(resumed.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));

        await resumed.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string retainedBackup = fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
        Assert.That(fixture.Fs.File.ReadAllBytes(retainedBackup), Is.EqualTo(originalBackup));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
    }

    [Test]
    public async Task StockHandoff_RetargetedProfileKeepsBothRootsIndependent()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string firstBackup = fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
        byte[] firstBackupBytes = fixture.Fs.File.ReadAllBytes(firstBackup);

        string secondRoot = fixture.Fs.Path.Combine(fixture.Root, "another-game");
        foreach (string path in fixture.Stock.Stock.Directories)
            fixture.Fs.Directory.CreateDirectory(At(fixture.Fs, secondRoot, path));
        foreach (StockBaselineFile file in fixture.Stock.Stock.Files)
            Put(fixture.Fs, secondRoot, file.Path, fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Stock.SourceRoot, file.Path)));
        Put(fixture.Fs, secondRoot, RETAINED, "explicit retained bytes");
        fixture.Entry.ExePath = fixture.Fs.Path.Combine(secondRoot, Ksp2Install.KSP2_EXE_NAME);
        var retargeted = fixture with { Install = secondRoot };

        await Apply(retargeted);
        Assert.That(retargeted.Service().GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));
        await retargeted.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, secondRoot);

        Assert.That(fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Count(), Is.EqualTo(2));
        Assert.That(fixture.Fs.File.ReadAllBytes(firstBackup), Is.EqualTo(firstBackupBytes));
        Assert.That(fixture.Fs.File.Exists(retargeted.Archive), Is.False);
    }

    [Test]
    public async Task StockHandoff_WindowsCaseOnlyRootRenameReusesStockEvidence()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string retainedBackup = fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
        byte[] expected = fixture.Fs.File.ReadAllBytes(retainedBackup);

        string intermediate = fixture.Fs.Path.Combine(fixture.Root, "game-renaming");
        string recased = fixture.Fs.Path.Combine(fixture.Root, "Game");
        fixture.Fs.Directory.Move(fixture.Install, intermediate);
        fixture.Fs.Directory.Move(intermediate, recased);
        fixture.Entry.ExePath = fixture.Fs.Path.Combine(recased, Ksp2Install.KSP2_EXE_NAME);
        var corrected = fixture with { Install = recased };

        await Apply(corrected);
        Assert.That(fixture.Fs.File.ReadAllBytes(corrected.Archive), Is.EqualTo(expected));
        Assert.That(fixture.Fs.File.Exists(retainedBackup), Is.False);
        await corrected.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, recased);
        Assert.That(fixture.Fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single(), Is.EqualTo(retainedBackup));
    }
}
