using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Wrappers;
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
        const string extraDirectory = "KSP2_x64_Data/Extras";
        const string harmony = extraDirectory + "/0Harmony.dll";
        const string plugin = "KSP2_x64_Data/Plugins/extra.dll";
        var fs = new RealFileSystem();
        string root = fs.Path.Combine(fs.Path.GetTempPath(), $"redux-collision-{Guid.NewGuid():N}");
        try
        {
            Fixture fixture = Create(fs, root, legacyGame: restoreSnapshot, targetAdditions: [harmony, plugin]);
            using var services = (ServiceProvider)Services(fixture);
            Put(fs, fixture.Install, harmony, "published bytes"u8.ToArray());
            Put(fs, fixture.Install, plugin, "older bytes"u8.ToArray());
            if (!restoreSnapshot)
                fixture.Entry.FullSourceUnownedDirectories.Add(extraDirectory);
            if (restoreSnapshot)
            {
                // The legacy ZIP stores files only. Preserve the fixture's required empty directory.
                Put(fs, fixture.Install, "empty/player.txt", "user bytes"u8.ToArray());
                var cache = new CacheService(fs, services.GetRequiredService<IZipFileService>(),
                    services.GetRequiredService<IInstallationStateService>());
                cache.RecursivelyCreateCache(fixture.Install);
                Put(fs, fixture.Install, plugin, "snapshot bytes"u8.ToArray());
                Mock.Get(services.GetRequiredService<ICacheRestore>())
                    .Setup(c => c.Restore(false, true))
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
                    Assert.That(failure.Message, Does.Contain($"'{extraDirectory}'"));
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
                services.GetRequiredService<ICacheRestore>().Restore(false, true);
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, plugin)), Is.EqualTo("older bytes"));
            }
            fs.File.Delete(At(fs, fixture.Install, harmony));
            fs.File.Delete(At(fs, fixture.Install, plugin));
            if (restoreSnapshot)
            fs.Directory.Delete(At(fs, fixture.Install, extraDirectory));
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

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task FirstInstallRemembersTheChosenBackupAcrossUpdatesAndReinstall(bool legacy, bool keep)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = !keep;
        using var services = (ServiceProvider)Services(fixture);
        if (legacy)
        {
            PutLegacyBackup(fixture);
            Mock.Get(services.GetRequiredService<ICacheRestore>()).Setup(cache => cache.Restore(false, true))
                .Callback(() => fixture.Fs.File.Delete(BackupPath(fixture)));
        }
        var installer = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        string? saved = null;
        fixture.Configuration.Setup(config => config.Save()).Callback(() => saved = JsonSerializer.Serialize(fixture.Entry));
        int prompts = 0;
        plan.ConfirmConversionAsync = estimate =>
        {
            prompts++;
            Assert.That(estimate.KeepStockBackup, Is.EqualTo(!keep));
            return Task.FromResult<bool?>(keep);
        };

        Task Run() => installer.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        await Run();
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.EqualTo(keep));
        Assert.That(fixture.Entry.KeepStockBackup, Is.EqualTo(keep));
        var restored = JsonSerializer.Deserialize<Ksp2InstallEntry>(saved!)!;
        Assert.That(restored.KeepStockBackup, Is.EqualTo(keep));
        Assert.That(restored.StockBackupChoiceMade, Is.True);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        await Run();
        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.EqualTo(keep));

        // An uninstall clears the managed release. A new install on this profile
        // must still honor the choice, even when the player skipped the backup.
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        await fixture.Coordinator().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
        await Run();
        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.EqualTo(keep));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase("moved")]
    [TestCase("removed")]
    [TestCase("preference")]
    [TestCase("cancelled")]
    public async Task BackupChoiceCannotFollowAChangedProfileOrCancelledInstall(string change)
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        string hash = BackupHash(fixture);
        using var cancellation = new CancellationTokenSource();
        using var services = (ServiceProvider)Services(fixture);
        var plan = await SelectedPlan(fixture);
        plan.ConfirmConversionAsync = estimate =>
        {
            switch (change)
            {
                case "moved": fixture.Entry.ExePath = At(fixture.Fs, fixture.Root, "other/KSP2_x64.exe"); break;
                case "removed": fixture.Config.Ksp2Installs.Remove(fixture.Entry); break;
                case "preference": fixture.Entry.KeepStockBackup = !estimate.KeepStockBackup; break;
                case "cancelled": cancellation.Cancel(); break;
            }
            return Task.FromResult<bool?>(!estimate.KeepStockBackup);
        };

        await Assert.CatchAsync<OperationCanceledException>(() => services.GetRequiredService<IInstallPlanService>()
            .ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, cancellation.Token));
        Assert.That(BackupHash(fixture), Is.EqualTo(hash));
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LegacyUpgradeChecksTheSelectedSpaceBeforeRemovingTheOldGame(bool keep)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = !keep;
        PutLegacyBackup(fixture);
        string hash = BackupHash(fixture);
        using var services = (ServiceProvider)Services(fixture);
        var restore = Mock.Get(services.GetRequiredService<ICacheRestore>());
        restore.Setup(cache => cache.Restore(false, true)).Callback(() => fixture.Fs.File.Delete(BackupPath(fixture)));
        var installer = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        Task Run() => installer.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        // The game only fits without a new ZIP. Both options must still be reachable.
        plan.ConfirmConversionAsync = estimate =>
        {
            Assert.That(estimate.WithBackupBytes, Is.GreaterThan(estimate.WithoutBackupBytes));
            fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(estimate.WithBackupBytes - 1);
            return Task.FromResult<bool?>(null);
        };
        await Assert.CatchAsync<OperationCanceledException>(Run);
        plan.ConfirmConversionAsync = _ => Task.FromResult<bool?>(keep);
        if (keep)
        {
            await Assert.ThrowsAsync<InsufficientDiskSpaceException>(Run);
            restore.Verify(cache => cache.Restore(false, true), Times.Never);
            Assert.That(BackupHash(fixture), Is.EqualTo(hash));
            Assert.That(fixture.Entry.KeepStockBackup, Is.False);
            Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
            return;
        }

        await Run();
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.False);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase(true, false, false)]
    [TestCase(true, true, true)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    public async Task FirstOmniInstall_CanDeclineBeforeScanningStockOrBuildingGameFiles(bool legacy, bool keepBackup, bool separateCache)
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        var fixture = Create(fs, storage: separateCache ? @"D:\launcher" : null);
        fixture.Entry.KeepStockBackup = keepBackup;
        if (legacy)
            PutLegacyBackup(fixture);
        string? original = legacy ? BackupHash(fixture) : null;
        using var services = (ServiceProvider)Services(fixture);
        var plan = await SelectedPlan(fixture);
        var prompts = new List<InstallPlan.OmniConversion>();
        var streams = fs.Statistics.FileStream;
        string path = At(fs, fixture.Install, BUNDLE);
        int Reads() => streams[path].Methods.Count(method => method.Name is "Read" or "ReadAsync");
        int readsBefore = Reads();
        plan.ConfirmConversionAsync = conversion =>
        {
            prompts.Add(conversion);
            return Task.FromResult<bool?>(null);
        };
        var installer = services.GetRequiredService<IInstallPlanService>();
        Assert.That(async () => await installer.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { },
            (_, _) => { }, CancellationToken.None), Throws.InstanceOf<OperationCanceledException>());

        Assert.That(prompts, Has.Count.EqualTo(1));
        Assert.That(prompts[0].KeepStockBackup, Is.EqualTo(keepBackup));
        Assert.That(prompts[0].InstallBytes, Is.Positive);
        Assert.That(prompts[0].CacheBytes > 0, Is.EqualTo(separateCache));
        Assert.That(fixture.Entry.KeepStockBackup, Is.EqualTo(keepBackup));
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
        Assert.That(Reads(), Is.EqualTo(readsBefore), "Declining must not require a stock scan.");
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
            Is.EqualTo(legacy ? new[] { "release.json" } : Array.Empty<string>()));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
        if (legacy)
            Assert.That(BackupHash(fixture), Is.EqualTo(original));
        else
            Assert.That(fs.File.Exists(BackupPath(fixture)), Is.False);
        AssertTree(fs, fixture.Install, fixture.Stock);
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

    [TestCase(false)]
    [TestCase(true)]
    public async Task LegacyUpgrade_VerifiesRestoredStockOnceOnHandoff(bool changedAfterPreparation)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        PutLegacyBackup(fixture);
        var plan = await SelectedPlan(fixture);
        var streams = ((MockFileSystem)fixture.Fs).Statistics.FileStream;
        string path = At(fixture.Fs, fixture.Install, BUNDLE);
        int Reads() => streams[path].Methods.Count(method => method.Name is "Read" or "ReadAsync");
        int oneScan = 0;
        int prepared = 0;
        int beforeTransaction = 0;
        var messages = new List<string>();
        var phases = new ConcurrentQueue<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(_ => { }, phases.Enqueue);
        using var context = clock.Enter();
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name == "catalog-pending:publish" && !after)
                beforeTransaction = Reads();
        });
        Task Upgrade() => coordinator.UpgradeLegacyAsync(fixture.Entry.Id, () =>
        {
            string snapshot = fixture.Fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*").Single();
            Assert.That(messages.Any(line => line.Contains(snapshot, StringComparison.Ordinal)), Is.True,
                "The verified copy must be discoverable before the old game is removed.");
            var completed = phases.Where(p => p.Total > 0 && p.Completed == p.Total).ToArray();
            int check = Array.FindIndex(completed, p => p.Caption.StartsWith("Checking files for rollback", StringComparison.Ordinal));
            int copy = Array.FindIndex(completed, p => p.Caption.StartsWith("Copying files for rollback", StringComparison.Ordinal));
            Assert.That(check, Is.GreaterThanOrEqualTo(0));
            Assert.That(copy, Is.GreaterThan(check));
            Assert.That(completed[copy].Total, Is.EqualTo(completed[check].Total));
            fixture.Fs.File.Delete(BackupPath(fixture));
            return Task.CompletedTask;
        }, async () =>
        {
            var result = await fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null, CancellationToken.None);
            int start = Reads();
            await fixture.Preparation.VerifyStockAsync(result.Stock!, CancellationToken.None);
            prepared = Reads();
            oneScan = prepared - start;
            if (changedAfterPreparation)
                fixture.Fs.File.WriteAllBytes(path, new byte[fixture.Fs.FileInfo.New(path).Length]);
            return result;
        }, messages.Add, CancellationToken.None, fixture.Install);

        if (changedAfterPreparation)
        {
            await Assert.ThrowsAsync<InvalidDataException>(Upgrade);
            Assert.That(coordinator.HasPendingLegacyUpgrade(fixture.Entry.Id), Is.False);
            Assert.That(beforeTransaction, Is.Zero);
            Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True);
            AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
            return;
        }
        await Upgrade();
        Assert.That(coordinator.HasPendingLegacyUpgrade(fixture.Entry.Id), Is.False);
        Assert.That(oneScan, Is.Positive);
        Assert.That(beforeTransaction - prepared, Is.EqualTo(oneScan));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase("Checking files for rollback")]
    [TestCase("Copying files for rollback")]
    public async Task LegacyUpgrade_CancelRollbackCopyLeavesOriginalInPlace(string phase)
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        string backup = BackupHash(fixture);
        using var cancellation = new CancellationTokenSource();
        using var clock = new InstallProgressClock(_ => { }, sample =>
        {
            if (sample.Completed == 0 && sample.Total > 0 && sample.Caption.StartsWith(phase, StringComparison.Ordinal))
                cancellation.Cancel();
        });
        using var context = clock.Enter();
        await Assert.CatchAsync<OperationCanceledException>(() => fixture.Coordinator().UpgradeLegacyAsync(
            fixture.Entry.Id, () => throw new AssertionException("Uninstall started after cancellation."),
            () => throw new AssertionException("Preparation started after cancellation."),
            _ => { }, cancellation.Token, fixture.Install));
        Assert.That(BackupHash(fixture), Is.EqualTo(backup));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        string parent = fixture.Fs.Path.GetDirectoryName(fixture.Install)!;
        Assert.That(fixture.Fs.Directory.EnumerateDirectories(parent, ".redux-rollback-*"), Is.Empty);
    }

    /// <summary>
    /// A late file must survive both the cache restore and the coordinator's rollback.
    /// </summary>
    /// <param name="late">The new file relative to the installation.</param>
    /// <param name="when">The operation during which the file arrives.</param>
    /// <param name="originalFile">True if a file with the same name was in the rollback snapshot.</param>
    /// <returns>The verification task.</returns>
    [TestCase("notes.txt", "validation")]
    [TestCase("notes.txt", "validation", true)]
    [TestCase("shared/nested/notes.txt", "validation")]
    [TestCase("shared/nested/new/notes.txt", "validation")]
    [TestCase("KSP2_x64_Data/StreamingAssets/ReduxSDK/notes.txt", "validation")]
    [TestCase("UninstallTemp/notes.txt", "validation")]
    [TestCase("shared/nested/notes.txt", "deletion")]
    [TestCase("mods/notes.txt", "extraction")]
    [TestCase("mods/user.txt", "extraction")]
    [TestCase("disabled_plugins.cfg", "setting")]
    [TestCase("disabled_plugins.cfg", "setting", true)]
    [TestCase("Redux/config.json", "setting", true)]
    [TestCase("Redux/Config/nested/player.json", "setting", true)]
    [TestCase("Redux/leftovers/notes.txt", "restored")]
    [TestCase("Redux/leftovers/notes.txt", "restored", true)]
    [TestCase("pm_summary.log", "restored", true)]
    [TestCase("Redux/leftovers/notes.txt", "restored-zip")]
    [TestCase("disabled_plugins.cfg", "extracted-setting", true)]
    public async Task LegacyUpgrade_RefusesUnsavedFilesDuringUninstallAsync(string late, string when, bool originalFile = false)
    {
        var fixture = Create(legacyGame: true);
        var fs = (MockFileSystem)fixture.Fs;
        PutLegacyBackup(fixture);
        if (when is "restored-zip" or "extracted-setting")
        {
            using var stream = fs.File.Open(BackupPath(fixture), FileMode.Open, FileAccess.ReadWrite);
            using var archive = new ZipFileService(fs).NewArchive(stream, ZipArchiveMode.Update, false);
            using var content = archive.CreateEntry(late).Open();
            content.Write("old archive file"u8);
        }
        if (when == "extraction" || late.StartsWith("Redux/Config/", StringComparison.Ordinal))
        {
            // The ZIP recreates the parent of the late file, but only owns its own entry.
            using var stream = fs.File.Open(BackupPath(fixture), FileMode.Open, FileAccess.ReadWrite);
            using var archive = new ZipFileService(fs).NewArchive(stream, ZipArchiveMode.Update, false);
            archive.CreateEntry(when == "extraction" ? "mods/old.txt" : "Redux/Config/nested/old.json");
        }
        string backup = BackupHash(fixture);
        const string config = "Redux/Config/player.json";
        if (originalFile)
            Put(fs, fixture.Install, late, "parked pref file"u8.ToArray());
        Put(fs, fixture.Install, config, "player settings"u8.ToArray());
        Put(fs, fixture.Install, "shared/nested/legacy.bin", "legacy"u8.ToArray());
        Put(fs, fixture.Install, "KSP2_x64_Data/StreamingAssets/ReduxSDK/catalog.bin", "catalog"u8.ToArray());
        var zip = new Mock<IZipFileService>();
        zip.Setup(service => service.OpenRead(BackupPath(fixture))).Returns(() =>
        {
            if (when == "validation")
                AddFile();
            if (when == "setting" && !originalFile)
                Put(fs, fixture.Install, late, "parked pref file"u8.ToArray());
            return new ZipFileService(fs).NewArchive(fs.File.OpenRead(BackupPath(fixture)), ZipArchiveMode.Read, false);
        });
        if (when is "extraction" or "setting" or "extracted-setting")
            zip.Setup(service => service.ExtractToDirectory(It.IsAny<IZipArchive>(), fixture.Install, It.IsAny<bool>()))
                .Callback(AddFile);
        var cache = new CacheService(fs, zip.Object, Mock.Of<IInstallationStateService>());
        var messages = new List<string>();
        bool prepared = false;
        var failure = await Assert.CatchAsync(() => fixture.Coordinator().UpgradeLegacyAsync(fixture.Entry.Id, async () =>
        {
            await Task.Yield();
            using var intercept = when == "deletion"
                ? fs.Intercept.Deleting(FileSystemTypes.File, _ => AddFile(), "legacy.bin")
                : null;
            cache.RecursivelyRestoreCache(fixture.Install, keepConfig: true);
            if (when is "restored" or "restored-zip")
                AddFile();
        }, () =>
        {
            prepared = true;
            throw new InvalidOperationException("Unexpected preparation.");
        }, messages.Add, CancellationToken.None, fixture.Install));

        string[] retained = fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*-failed");
        Assert.That(retained, Has.Length.EqualTo(1), $"No rollback copy of '{late}' survived.");
        Assert.That(fs.File.ReadAllText(At(fs, retained.Single(), late)), Is.EqualTo("late player file"));
        if (when is "setting" or "extracted-setting")
            Assert.That(fs.File.ReadAllText(At(fs, retained.Single(), $"UninstallTemp/{late}")), Is.EqualTo("parked pref file"));
        if (originalFile)
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, late)), Is.EqualTo("parked pref file"));
        Assert.That(messages, Has.Some.Contains(retained.Single()));
        Assert.That(prepared, Is.False);
        Assert.That(failure, Is.InstanceOf<IOException>().Or.InstanceOf<InvalidDataException>());
        Assert.That(BackupHash(fixture), Is.EqualTo(backup));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, config)), Is.EqualTo("player settings"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));

        void AddFile() => Put(fs, fixture.Install, late, "late player file"u8.ToArray());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LegacyUpgrade_RejectsReplacedArchiveWithoutRetryingIt(bool validArchive)
    {
        var fixture = Create(legacyGame: true);
        PutLegacyBackup(fixture);
        var fs = fixture.Fs;
        string path = BackupPath(fixture);
        string original = BackupHash(fixture);
        byte[] replacement = fs.File.ReadAllBytes(path);
        if (validArchive)
        {
            using var changed = new ZipArchive(new MemoryStream(replacement), ZipArchiveMode.Update);
            changed.Entries[0].LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        }
        else
            replacement[^1] ^= 1;

        // An open archive can survive replacement of its directory entry on Linux.
        var zip = new Mock<IZipFileService>();
        zip.Setup(service => service.OpenRead(path)).Returns(() =>
            new ZipFileService(fs).NewArchive(new MemoryStream(fs.File.ReadAllBytes(path)), ZipArchiveMode.Read, false));
        zip.Setup(service => service.ExtractToDirectory(It.IsAny<IZipArchive>(), fixture.Install, false))
            .Callback(() => fs.File.WriteAllBytes(path, replacement));
        using var services = (ServiceProvider)Services(fixture);
        var cache = new CacheService(fs, zip.Object, services.GetRequiredService<IInstallationStateService>());
        var restore = Mock.Get(services.GetRequiredService<ICacheRestore>());
        restore.Setup(service => service.Restore(It.IsAny<bool>(), It.IsAny<bool>()))
            .Callback<bool, bool>((repatch, config) => cache.RecursivelyRestoreCache(fixture.Install, repatch, config));
        var plan = await SelectedPlan(fixture);
        var log = new List<string>();
        var failure = await Assert.CatchAsync(() => services.GetRequiredService<IInstallPlanService>().ApplyToFolder(
            plan, fixture.Install, message => log.Add(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None));

        string failed = fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*-failed").Single();
        Assert.That(fs.File.ReadAllBytes(At(fs, failed, "uninstall.zip")), Is.EqualTo(replacement));
        Assert.That(BackupHash(fixture), Is.EqualTo(original));
        Assert.That(log, Has.Some.Contains(failed));
        restore.Verify(service => service.Restore(true, It.IsAny<bool>()), Times.Never);
        zip.Verify(service => service.OpenRead(path), Times.Once);
        Assert.That(failure, Is.InstanceOf<InvalidDataException>());
        Assert.That(failure!.Message, Does.Contain("uninstall.zip"));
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
        Assert.That(coordinator.HasPendingLegacyUpgrade(fixture.Entry.Id), Is.False);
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

    /// <summary>
    /// A legacy upgrade must not discard a current BepInEx loader or activate one from the old ZIP.
    /// </summary>
    /// <param name="archivedLoader">True if the loader exists only in the ZIP.</param>
    /// <param name="mods">Where the BepInEx plugins are present, if anywhere.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, "live")]
    [TestCase(true, "live")]
    [TestCase(false, "archived")]
    [TestCase(true, "archived")]
    [TestCase(false, "unrelated")]
    [TestCase(true, "unrelated")]
    public async Task LegacyUpgrade_RecognizesBepInExLoaderBeforePreflightAsync(bool archivedLoader, string mods)
    {
        Fixture fixture = Create();
        PutLegacyBackup(fixture);
        const string loader = "WinHttp.dll";
        const string plugin = "BepInEx/plugins/player.dll";
        if (!archivedLoader)
            Put(fixture.Fs, fixture.Install, loader, "live loader"u8.ToArray());
        if (mods == "live")
            Put(fixture.Fs, fixture.Install, plugin, "plugin"u8.ToArray());
        using (var stream = fixture.Fs.File.Open(BackupPath(fixture), FileMode.Open, FileAccess.ReadWrite))
        using (var archive = new ZipFileService(fixture.Fs).NewArchive(stream, ZipArchiveMode.Update, true))
        {
            if (archivedLoader)
            {
                using Stream entry = archive.CreateEntry(loader).Open();
                entry.Write("archived loader"u8);
            }
            string path = mods == "archived" ? @"BepInEx\plugins\old.dll" : "BepInEx-backup/file.txt";
            using Stream other = archive.CreateEntry(path).Open();
            other.Write("old"u8);
        }

        string original = BackupHash(fixture);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Coordinator().UpgradeLegacyWithMessagesAsync(
            fixture.Entry.Id, () => throw new AssertionException("Unexpected uninstall."),
            () => throw new AssertionException("Unexpected preparation."), _ => { }, CancellationToken.None,
            fixture.Install, _ => throw new InvalidDataException("Reached release preflight.")));

        if (mods == "unrelated")
            Assert.That(failure!.Message, Is.EqualTo("Reached release preflight."));
        else
        {
            Assert.That(failure!.Message, Does.Contain(loader).And.Contain(fixture.Install).And.Contain("retry"));
            if (archivedLoader)
                Assert.That(failure.Message, Does.Contain("Uninstall Redux").And.Contain("Move"));
            else
                Assert.That(failure.Message, Does.Contain("move"));
        }
        Assert.That(BackupHash(fixture), Is.EqualTo(original));
        Assert.That(fixture.Fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*"), Is.Empty);
        if (!archivedLoader)
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, loader)), Is.EqualTo("live loader"));
        if (mods == "live")
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, plugin)), Is.EqualTo("plugin"));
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
        var cache = Mock.Get(services.GetRequiredService<ICacheRestore>());
        cache.Setup(c => c.Restore(false, true)).Callback(() =>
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
        Mock.Get(services.GetRequiredService<ICacheRestore>())
            .Setup(cache => cache.Restore(false, true))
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
        Mock.Get(services.GetRequiredService<ICacheRestore>())
            .Setup(cache => cache.Restore(false, true))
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
        Mock.Get(services.GetRequiredService<ICacheRestore>())
            .Setup(cache => cache.Restore(false, true))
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
        Mock.Get(services.GetRequiredService<ICacheRestore>())
            .Setup(cache => cache.Restore(false, true))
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
        int prompts = 0;
        plan.ConfirmConversionAsync = _ =>
        {
            prompts++;
            return Task.FromResult<bool?>(false);
        };
        Task Apply() => services.GetRequiredService<IInstallPlanService>().ApplyToFolder(
            plan, fixture.Install, message => log.Add(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);

        var error = await Assert.ThrowsAsync<PatchDownloadException>(Apply);
        Assert.That(FullSourceInstallationService.HasRecoveryGuidance(error!), Is.True);
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True, string.Join("\n", log));
        Assert.That(log, Has.Some.Contains("Restored your previous Redux installation"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);

        Assert.That(fixture.Entry.KeepStockBackup, Is.True);
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
        fixture.ResponseOverride = null;
        corruptOnUninstall = false;
        await Apply();
        Assert.That(prompts, Is.EqualTo(2));
        Assert.That(fixture.Entry.KeepStockBackup, Is.False);
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.True);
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
        var cache = Mock.Get(services.GetRequiredService<ICacheRestore>());
        string backupHash = BackupHash(fixture);
        bool uninstalled = false;
        cache.Setup(c => c.Restore(false, true)).Callback(() =>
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
