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
        VerifyStockHandoffAndReinstallAsync(NativeFixture(), useFullSourceCli: false);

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
