using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Services;
using Testably.Abstractions;
using Testably.Abstractions.Testing;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase(false), TestCase(true), Platform("Win")]
    public async Task InitialInstall_ReportsAllUnownedPathsBeforeRequestingReleasePacks(bool restoreSnapshot)
    {
        const string harmony = "KSP2_x64_Data/Managed/0Harmony.dll";
        const string plugin = "KSP2_x64_Data/Plugins/extra.dll";
        var fs = new RealFileSystem();
        string root = fs.Path.Combine(fs.Path.GetTempPath(), $"redux-collision-{Guid.NewGuid():N}");
        try
        {
            Fixture fixture = Create(fs, root, targetAdditions: [harmony, plugin]);
            using var services = (ServiceProvider)Services(fixture);
            Put(fs, fixture.Install, harmony, "published bytes"u8.ToArray());
            Put(fs, fixture.Install, plugin, "older bytes"u8.ToArray());
            if (!restoreSnapshot)
                fixture.Entry.FullSourceUnownedDirectories.Add("KSP2_x64_Data/Managed");
            if (restoreSnapshot)
            {
                // The legacy ZIP stores files only. Preserve the fixture's required empty directory.
                Put(fs, fixture.Install, "empty/player.txt", "user bytes"u8.ToArray());
                var cache = new CacheService(fs, services.GetRequiredService<IZipFileService>(),
                    services.GetRequiredService<IInstallationStateService>());
                cache.RecursivelyCreateCache(fixture.Install);
                Put(fs, fixture.Install, plugin, "snapshot bytes"u8.ToArray());
                Mock.Get(services.GetRequiredService<ICacheService>())
                    .Setup(c => c.RecursivelyRestoreCache(fixture.Install, false, true))
                    .Callback(() => cache.RecursivelyRestoreCache(fixture.Install, keepConfig: true));
            }

            var plan = await SelectedPlan(fixture);
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => services.GetRequiredService<IInstallPlanService>()
                .ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

            Assert.Multiple(() =>
            {
                Assert.That(failure!.Message, Does.Contain(harmony).And.Contain(plugin));
                Assert.That(failure.Message, Does.Contain(fixture.Install).And.Contain("stock KSP2")
                    .And.Contain("refused to overwrite").And.Contain("manually delete"));
                if (restoreSnapshot)
                    Assert.That(failure.Message, Does.Contain("'KSP2_x64_Data/Managed'"));
                Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
                    Is.EqualTo(restoreSnapshot ? new[] { "release.json" } : Array.Empty<string>()));
                Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, harmony)), Is.EqualTo("published bytes"));
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, plugin)),
                    Is.EqualTo(restoreSnapshot ? "snapshot bytes" : "older bytes"));
            });

            if (restoreSnapshot)
            {
                // The conflicting files also exist inside the old uninstall archive.
                Assert.That(fs.File.Exists(BackupPath(fixture)), Is.True);
                services.GetRequiredService<ICacheService>().RecursivelyRestoreCache(fixture.Install, false, true);
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, plugin)), Is.EqualTo("older bytes"));
            }
            fs.File.Delete(At(fs, fixture.Install, harmony));
            fs.File.Delete(At(fs, fixture.Install, plugin));
            if (restoreSnapshot)
                fs.Directory.Delete(At(fs, fixture.Install, "KSP2_x64_Data/Managed"));
            await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
                _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            AssertTree(fs, fixture.Install, fixture.Target);
            Assert.That(fixture.Requests.Count(request => request.Url.EndsWith("/release.json", StringComparison.Ordinal)), Is.EqualTo(1));
        }
        finally
        {
            if (fs.Directory.Exists(root))
                fs.Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task InitialInstall_FileCreatedAfterPreflightIsPreserved()
    {
        const string plugin = "KSP2_x64_Data/Plugins/extra.dll";
        Fixture fixture = Create(targetAdditions: [plugin]);
        fixture.ResponseOverride = (url, offset, _) =>
        {
            Put(fixture.Fs, fixture.Install, plugin, "new user file"u8.ToArray());
            return fixture.Response(url, offset);
        };
        using var services = (ServiceProvider)Services(fixture);
        var plan = await SelectedPlan(fixture);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => services.GetRequiredService<IInstallPlanService>()
            .ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure!.Message, Does.Contain(plugin));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, plugin)), Is.EqualTo("new user file"));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
    }

    [TestCase("catalog-ownership:publish")]
    [TestCase("cancel")]
    [TestCase("stage-create")]
    [TestCase("uninstall")]
    public async Task LegacyUpgrade_RestoresLegacyFilesAndSettingsOnFailure(string fault)
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        string zip = BackupHash(fixture);
        const string added = "added-during-upgrade.txt";
        const string mod = "mods/added-during-upgrade.txt";
        const string boot = "KSP2_x64_Data/boot.config";
        Put(fixture.Fs, fixture.Install, boot, "custom settings"u8.ToArray());
        Put(fixture.Fs, fixture.Install, BUNDLE, "converted bytes"u8.ToArray());
        var plan = await SelectedPlan(fixture);
        using var cancellation = new CancellationTokenSource();
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name == fault && after == (fault == "catalog-ownership:publish"))
                throw new IOException("Interrupted application");
        });
        var log = new List<string>();
        var failure = await Assert.CatchAsync(() => coordinator.UpgradeLegacyAsync(fixture.Entry.Id, () =>
        {
            fixture.Fs.File.Delete(BackupPath(fixture));
            fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, boot));
            Put(fixture.Fs, fixture.Install, added, "new file"u8.ToArray());
            Put(fixture.Fs, fixture.Install, mod, "new mod"u8.ToArray());
            if (fault == "uninstall")
                throw new IOException("Interrupted uninstall");
            CopyTree(fixture.Fs, fixture.StockRoot, fixture.Install, fixture.Stock);
            if (fault == "cancel")
                cancellation.Cancel();
            return Task.CompletedTask;
        }, () => fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null, cancellation.Token),
            log.Add, cancellation.Token, fixture.Install));

        if (fault == "cancel")
            Assert.That(failure, Is.InstanceOf<OperationCanceledException>());
        else
            Assert.That(failure.Message, Is.EqualTo(fault == "uninstall" ? "Interrupted uninstall" : "Interrupted application"));
        if (fault == "catalog-ownership:publish")
        {
            Assert.That(coordinator.HasCatalog(fixture.Install), Is.True);
            AssertTree(fixture.Fs, fixture.Install, fixture.Target);
            Assert.That(log, Has.Some.Contains("Previous installation retained"));
            return;
        }
        Assert.That(coordinator.HasCatalog(fixture.Install), Is.False, string.Join("\n", log));
        Assert.That(BackupHash(fixture), Is.EqualTo(zip));
        string saved = fixture.Fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*-failed").Single();
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, saved, added)), Is.EqualTo("new file"));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, saved, "mods/user.txt")), Is.False);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, mod)), Is.EqualTo("new mod"));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, boot)), Is.EqualTo("custom settings"));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BUNDLE)), Is.EqualTo("converted bytes"));
    }

    [Test]
    public async Task LegacyUpgrade_RejectsInvalidReleaseBeforeRemovingInstalledBuild()
    {
        Fixture fixture = Create();
        PutLegacyBackup(fixture);
        string legacyFile = At(fixture.Fs, fixture.Install, "Redux/legacy.bin");
        Put(fixture.Fs, fixture.Install, "Redux/legacy.bin", "legacy addition"u8.ToArray());
        byte[] originalBackup = fixture.Fs.File.ReadAllBytes(BackupPath(fixture));
        fixture.Transport.Setup(t => t.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidDataException("Publisher contract invalid."));
        using var services = (ServiceProvider)Services(fixture);
        var cache = Mock.Get(services.GetRequiredService<ICacheService>());
        cache.Setup(c => c.RecursivelyRestoreCache(fixture.Install, false, true)).Callback(() =>
        {
            fixture.Fs.File.Delete(legacyFile);
            fixture.Fs.File.Delete(BackupPath(fixture));
        });
        var plan = new InstallPlan { FullSourceReleaseId = RELEASE_ID, FullSourceChannel = CHANNEL, FullSourceVersion = VERSION };
        var service = services.GetRequiredService<IInstallPlanService>();

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(failure!.Message, Is.EqualTo("Publisher contract invalid."));
        Assert.That(fixture.Fs.File.ReadAllText(legacyFile), Is.EqualTo("legacy addition"));
        Assert.That(fixture.Fs.File.ReadAllBytes(BackupPath(fixture)), Is.EqualTo(originalBackup));
        Assert.That(fixture.Requests, Is.Empty);
    }

    [TestCase("space")]
    [TestCase("installDrive")]
    [TestCase("cacheDrive")]
    [TestCase("unknown")]
    [TestCase("offline")]
    [TestCase("invalid")]
    public async Task LegacyUpgrade_PreflightFailurePreservesSnapshot(string fault)
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        var fixture = Create(fs, storage: fault is "installDrive" or "cacheDrive" ? @"D:\launcher" : null);
        PutLegacyBackup(fixture);
        string originalBackup = BackupHash(fixture);
        const string config = "Redux/Config/player.json";
        Put(fs, fixture.Install, config, "player preference"u8.ToArray());
        Put(fs, fixture.Install, Ksp2Install.KSP2_EXE_NAME, "installed snapshot"u8.ToArray());
        using var services = (ServiceProvider)Services(fixture);
        bool uninstalled = false;
        Mock.Get(services.GetRequiredService<ICacheService>())
            .Setup(cache => cache.RecursivelyRestoreCache(fixture.Install, false, true))
            .Callback(() =>
            {
                uninstalled = true;
                fs.File.Delete(BackupPath(fixture));
                CopyTree(fs, fixture.StockRoot, fixture.Install, fixture.Stock);
            });
        var plan = await SelectedPlan(fixture);
        if (fault is "space" or "unknown")
            fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>()))
                .Returns(fault == "space" ? 1024 * 1024L : (long?)null);
        if (fault is "installDrive" or "cacheDrive")
        {
            string drive = fault == "installDrive" ? fixture.Install : At(fs, fixture.Storage, "full-source-preparation-v1/stages");
            fixture.Space.Setup(space => space.GetAvailableFreeSpace(drive)).Returns(1024 * 1024L);
        }
        if (fault == "offline")
            fixture.ResponseOverride = (_, _, _) => throw new InvalidDataException("Marker unavailable.");
        if (fault == "invalid")
        {
            var descriptor = fixture.Patch.FullSource!;
            fixture.Patch = fixture.Patch with { FullSource = descriptor with { DownloadBytes = descriptor.DownloadBytes + 1 } };
        }

        var error = await Assert.CatchAsync(() => services.GetRequiredService<IInstallPlanService>().ApplyToFolder(
            plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(uninstalled, Is.False);
        Assert.That(error, Is.InstanceOf(fault switch
        {
            "space" or "installDrive" or "cacheDrive" => typeof(InsufficientDiskSpaceException),
            "unknown" => typeof(IOException),
            "offline" => typeof(PatchDownloadException),
            _ => typeof(InvalidDataException)
        }));
        Assert.That(BackupHash(fixture), Is.EqualTo(originalBackup));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, config)), Is.EqualTo("player preference"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, Ksp2Install.KSP2_EXE_NAME)), Is.EqualTo("installed snapshot"));
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()), Is.All.EqualTo("release.json"));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
    }

    [TestCase("Redux/Config/preferences")]
    [TestCase("Redux/config.json")]
    [TestCase("disabled_plugins.cfg")]
    [TestCase("feature_defaults.cfg")]
    [TestCase("Mods/example/plugin.dll")]
    public async Task LegacyUpgrade_BudgetsRollbackEvenForRemovedFilesAndReusesTheMarkerOnRetry(string retained)
    {
        var fixture = Create();
        var fs = fixture.Fs;
        PutLegacyBackup(fixture);
        fixture.Entry.KeepStockBackup = false;
        // Start with the spelling a Windows player used when creating their mods folder.
        fs.File.Delete(At(fs, fixture.Install, "mods/user.txt"));
        fs.Directory.Delete(At(fs, fixture.Install, "mods"));
        const string overlay = "Redux/legacy.bin";
        byte[] contents = new byte[2 * 1024 * 1024];
        Put(fs, fixture.Install, retained, contents);
        using var services = (ServiceProvider)Services(fixture);
        var plan = await SelectedPlan(fixture);
        Task Apply() => services.GetRequiredService<IInstallPlanService>().ApplyToFolder(
            plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        // The marker fits, the release does not. Retained files do not count as reclaimed space.
        long free = 512L * 1024 * 1024 + fixture.Patch.Size + 1024;
        fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(() => free);
        var error = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(Apply);
        Assert.That(error!.Path, Is.EqualTo(fixture.Install));
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.True);
        Put(fs, fixture.Install, overlay, contents);
        Mock.Get(services.GetRequiredService<ICacheService>())
            .Setup(cache => cache.RecursivelyRestoreCache(fixture.Install, false, true))
            .Callback(() =>
            {
                fs.File.Delete(At(fs, fixture.Install, overlay));
                fs.File.Delete(BackupPath(fixture));
                free += contents.Length;
            });
        // Reclaiming the overlay cannot pay for its independent rollback copy.
        await Assert.ThrowsAsync<InsufficientDiskSpaceException>(Apply);
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.True);
        free += 4 * 1024 * 1024;
        await Apply();
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(fs.FileInfo.New(At(fs, fixture.Install, retained)).Length, Is.EqualTo(contents.Length));
        Assert.That(fixture.Requests.Count(request => request.Url.EndsWith("/release.json", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task LegacyUpgrade_FinalVolumeCheckReportsTheRestoredGame()
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        using var services = (ServiceProvider)Services(fixture);
        string storage = At(fixture.Fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        Mock.Get(services.GetRequiredService<ICacheService>())
            .Setup(cache => cache.RecursivelyRestoreCache(fixture.Install, false, true))
            .Callback(() =>
            {
                fixture.Fs.File.Delete(BackupPath(fixture));
                fixture.Space.Setup(space => space.GetAvailableFreeSpace(storage)).Returns(0L);
            });
        var log = new List<string>();
        var plan = await SelectedPlan(fixture);
        var error = await Assert.ThrowsAsync<IOException>(() => services.GetRequiredService<IInstallPlanService>().ApplyToFolder(
            plan, fixture.Install, message => log.Add(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(error!.InnerException, Is.TypeOf<InsufficientDiskSpaceException>());
        Assert.That(FullSourceInstallationService.HasRecoveryGuidance(error), Is.True);
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True, string.Join("\n", log));
        Assert.That(log, Has.Some.Contains("Restored your previous Redux installation"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
    }

    [TestCase(false), TestCase(true)]
    public async Task LegacyUpgrade_FailedPackDownloadRestoresSnapshotAndCanRetry(bool corruptCachedMarker)
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        bool corruptOnUninstall = corruptCachedMarker;
        using var services = (ServiceProvider)Services(fixture);
        Mock.Get(services.GetRequiredService<ICacheService>())
            .Setup(cache => cache.RecursivelyRestoreCache(fixture.Install, false, true))
            .Callback(() =>
            {
                fixture.Fs.File.Delete(BackupPath(fixture));
                if (!corruptOnUninstall)
                    return;
                string marker = At(fixture.Fs, fixture.Storage,
                    $"full-source-preparation-v1/downloads/patches/{fixture.Patch.ChecksumSha256.ToUpperInvariant()}.patch");
                byte[] bytes = fixture.Fs.File.ReadAllBytes(marker);
                bytes[0] ^= 1;
                fixture.Fs.File.WriteAllBytes(marker, bytes);
            });
        fixture.ResponseOverride = (url, offset, _) => url.EndsWith("/release.json", StringComparison.Ordinal)
            ? fixture.Response(url, offset) : throw new InvalidDataException("Release pack unavailable.");
        var log = new List<string>();
        var plan = await SelectedPlan(fixture);
        Task Apply() => services.GetRequiredService<IInstallPlanService>().ApplyToFolder(
            plan, fixture.Install, message => log.Add(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);

        var error = await Assert.ThrowsAsync<PatchDownloadException>(Apply);
        Assert.That(FullSourceInstallationService.HasRecoveryGuidance(error!), Is.True);
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True, string.Join("\n", log));
        Assert.That(log, Has.Some.Contains("Restored your previous Redux installation"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);

        fixture.ResponseOverride = null;
        corruptOnUninstall = false;
        await Apply();
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(fixture.Requests.Count(request => request.Url.EndsWith("/release.json", StringComparison.Ordinal)),
            Is.EqualTo(corruptCachedMarker ? 2 : 1));
    }

    [TestCase(false, false, false), TestCase(true, false, false), TestCase(false, false, true)]
    [TestCase(false, true, false), TestCase(true, true, false), TestCase(false, true, true)]
    public async Task LegacyUpgrade_SelectedPlanUninstallsBeforeStockVerification(bool damageStock, bool viaCli, bool badAuthority)
    {
        Fixture fixture = Create();
        PutLegacyBackup(fixture);
        Put(fixture.Fs, fixture.Install, "Redux/legacy.bin", "legacy addition"u8.ToArray());
        Put(fixture.Fs, fixture.Install, BUNDLE, "legacy converted bytes"u8.ToArray());
        using var services = (ServiceProvider)Services(fixture);
        var cache = Mock.Get(services.GetRequiredService<ICacheService>());
        string backupHash = BackupHash(fixture);
        bool uninstalled = false;
        cache.Setup(c => c.RecursivelyRestoreCache(fixture.Install, false, true)).Callback(() =>
        {
            uninstalled = true;
            foreach (var file in fixture.Stock.Files)
                Put(fixture.Fs, fixture.Install, file.Path, fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.StockRoot, file.Path)));
            fixture.Fs.Directory.Delete(At(fixture.Fs, fixture.Install, "Redux"), true);
            fixture.Fs.File.Delete(BackupPath(fixture));
            if (damageStock) Put(fixture.Fs, fixture.Install, BUNDLE, "unrestored bytes"u8.ToArray());
            if (badAuthority)
                fixture.Transport.Setup(t => t.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidDataException("Publisher contract invalid."));
        });
        var plan = new InstallPlan { FullSourceReleaseId = RELEASE_ID, FullSourceChannel = CHANNEL, FullSourceVersion = VERSION };
        var service = services.GetRequiredService<IInstallPlanService>();
        Task RunPlan() => service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        bool shouldFail = damageStock || badAuthority;
        string? error = null;
        if (viaCli)
        {
            using var output = new StringWriter();
            var context = new CliContext(services, new CliOutput(output, isJson: true));
            int result = await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
            {
                Operation = "apply", Release = RELEASE_ID, Channel = CHANNEL,
                Install = fixture.Entry.Id.ToString(), NoUpdateCheck = true
            }, CancellationToken.None);
            Assert.That(result, Is.EqualTo(shouldFail ? ExitCode.INSTALL_FAILED : ExitCode.SUCCESS), output.ToString());
            if (shouldFail)
            {
                using var json = JsonDocument.Parse(output.ToString());
                Assert.That(json.RootElement.GetProperty("exitCode").GetInt32(), Is.EqualTo(result));
                error = json.RootElement.GetProperty("error").GetString();
            }
        }
        else if (shouldFail)
            error = (await Assert.ThrowsAsync<InvalidDataException>(RunPlan))!.Message;
        else
            await RunPlan();

        if (shouldFail)
        {
            Assert.That(BackupHash(fixture), Is.EqualTo(backupHash));
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BUNDLE)), Is.EqualTo("legacy converted bytes"));
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "Redux/legacy.bin")), Is.EqualTo("legacy addition"));
            if (badAuthority) Assert.That(error, Is.EqualTo("Publisher contract invalid."));
            else Assert.That(error, Does.Contain("Verify integrity"));
            Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
                Is.EqualTo(new[] { "release.json" }), "Only recipe metadata can precede stock verification.");
            Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
        }
        else
        {
            AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        }
        Assert.That(uninstalled, Is.True);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }
}
