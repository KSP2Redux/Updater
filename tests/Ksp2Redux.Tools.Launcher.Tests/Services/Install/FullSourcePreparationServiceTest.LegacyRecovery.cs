using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    private static string RecoveryRecord(Fixture fixture) =>
        At(fixture.Fs, fixture.Storage, $"full-source-v1/{fixture.Entry.Id:N}/legacy-upgrade.json");

    private static async Task<(string Snapshot, string ArchiveHash)> InterruptLegacyUpgrade(Fixture fixture, bool parkMods = false)
    {
        var fs = fixture.Fs;
        PutLegacyBackup(fixture);
        var hash = BackupHash(fixture);
        Put(fs, fixture.Install, "KSP2_x64_Data/boot.config", "old settings"u8.ToArray());
        fixture.Entry.ReleaseChannel = "snapshot";
        fixture.Entry.LastInstalledVersion = new GameVersion
        {
            VersionNumber = new Version(1, 2, 3, 4), BuildNumber = "100", Channel = "snapshot"
        };
        var processes = new Mock<IGameProcessService>();
        var service = fixture.Coordinator(gameProcesses: processes.Object);
        bool recorded = false;
        await Assert.ThrowsAsync<IOException>(() => service.UpgradeLegacyAsync(fixture.Entry.Id, () =>
        {
            recorded = fs.File.Exists(RecoveryRecord(fixture));
            fs.File.Delete(BackupPath(fixture));
            fs.File.Delete(fixture.Entry.ExePath);
            Put(fs, fixture.Install, "KSP2_x64_Data/boot.config", "interrupted settings"u8.ToArray());
            if (parkMods)
            {
                fs.Directory.CreateDirectory(At(fs, fixture.Install, "UninstallTemp/Missing"));
                fs.Directory.Move(At(fs, fixture.Install, "mods"), At(fs, fixture.Install, "UninstallTemp/mods"));
                Put(fs, fixture.Install, "mods/stale.txt", "from old ZIP"u8.ToArray());
            }
            // Prevent the exception handler from restoring the files in this process.
            processes.Setup(g => g.IsRunning(fixture.Install)).Returns(true);
            throw new IOException("Interrupted the old installer");
        }, () => throw new AssertionException("Should not prepare a release"), _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(recorded, Is.True, "The recovery record must be durable before uninstall starts.");
        Assert.That(fs.File.Exists(fixture.Entry.ExePath), Is.False);
        return (fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*").Single(), hash);
    }

    [Test]
    public async Task LegacyRecovery_DeclineThenRestartRestoresThePreviousGameAndParkedMods([Values] bool parkMods)
    {
        await CheckRestartedLegacyUpgrade(Create(), parkMods);
    }

    [AvaloniaTest]
    [TestCase(ButtonResult.Yes), TestCase(ButtonResult.No), TestCase(ButtonResult.None)]
    public async Task LegacyRecovery_MainWindowOffersAnInactiveIncompleteInstallBeforeUpdating(ButtonResult answer)
    {
        TestHelpers.MockKsp2StockSteamInstall();
        TestHelpers.MockMessageBoxAcceptAll();
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        var provider = TestAppBuilder.ServiceProvider;
        var fs = TestAppBuilder.FileSystem;
        var fixture = Create(fs);
        var (snapshot, hash) = await InterruptLegacyUpgrade(fixture, parkMods: true);
        var installs = provider.GetRequiredService<IKsp2InstallService>();
        var active = installs.AddInstall(@"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2\KSP2_x64.exe");
        provider.GetRequiredService<ILauncherConfigService>().Config.Ksp2Installs.Add(fixture.Entry);
        var prompts = new List<string>();
        string title = LocalizationService.Default["Install.LegacyRecovery.Title"];
        TestAppBuilder.MessageBoxService.Setup(m => m.ShowMessageBoxAsOwnedAsync(title,
            It.Is<string>(message => message.Contains(fixture.Entry.Name) && message.Contains(fixture.Install) && message.Contains(snapshot)),
            ButtonEnum.YesNo, Icon.Question, null, WindowStartupLocation.CenterOwner))
            .Callback(() => prompts.Add("offer")).ReturnsAsync(answer);
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Callback(() => prompts.Add("update")).ReturnsAsync(true);
        var main = ActivatorUtilities.CreateInstance<MainWindowViewModel>(provider, fixture.Coordinator());
        Assert.That(prompts, Is.Empty);
        var window = new MainWindow { DataContext = main };
        try
        {
            window.Show();
            await main.StartupInitialization.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(prompts, Is.EqualTo(new[] { "offer", "update" }));
            Assert.That(installs.ActiveEntry?.Id, Is.EqualTo(active.Id));
            Assert.That(main.HomeTab.BlocksClosing, Is.False);
            Assert.That(fixture.Coordinator().HasPendingLegacyUpgrade(fixture.Entry.Id), Is.EqualTo(answer != ButtonResult.Yes));
            Assert.That(fs.File.Exists(fixture.Entry.ExePath), Is.EqualTo(answer == ButtonResult.Yes));
            if (answer == ButtonResult.Yes)
                Assert.That(BackupHash(fixture), Is.EqualTo(hash));
        }
        finally
        {
            window.Close();
        }
    }

    [Test, Platform("Linux,MacOsX")]
    public async Task LegacyRecovery_NativeRestartRestoresThePreviousGameAndParkedMods()
    {
        using var native = new NativeLinuxFixture("-legacy-recovery");
        await CheckRestartedLegacyUpgrade(await CreateLinuxPrepatchFixtureAsync(native), parkMods: true);
    }

    private static async Task CheckRestartedLegacyUpgrade(Fixture fixture, bool parkMods)
    {
        var fs = fixture.Fs;
        var (snapshot, hash) = await InterruptLegacyUpgrade(fixture, parkMods);
        byte[] record = fs.File.ReadAllBytes(RecoveryRecord(fixture));
        fixture.Entry.LastInstalledVersion = null;
        fixture.Entry.ReleaseChannel = "beta";
        Put(fs, fixture.Install, "new-player-file.txt", "still here"u8.ToArray());
        string? offered = null;
        bool accepted = false;
        int prompts = 0;
        var results = new List<string>();
        Task<bool> Restart() => fixture.Coordinator().RecoverLegacyUpgradeAsync(fixture.Entry.Id, fixture.Install,
            path =>
            {
                prompts++;
                offered = path;
                return Task.FromResult(accepted);
            }, message => results.Add(message.English));
        Assert.That(await Restart(), Is.False);
        Assert.That(offered, Is.EqualTo(snapshot));
        Assert.That(fs.File.ReadAllBytes(RecoveryRecord(fixture)), Is.EqualTo(record));
        Assert.That(fs.File.Exists(fixture.Entry.ExePath), Is.False);
        Assert.That(fs.Directory.Exists(snapshot + "-failed"), Is.False);
        accepted = true;
        Assert.That(await Restart(), Is.True);
        Assert.That(fixture.Coordinator().HasPendingLegacyUpgrade(fixture.Entry.Id), Is.False);
        Assert.That(await Restart(), Is.False);
        Assert.That(prompts, Is.EqualTo(2));
        Assert.That(results, Has.Some.Contains(snapshot + "-failed"));
        Assert.That(BackupHash(fixture), Is.EqualTo(hash));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "KSP2_x64_Data/boot.config")), Is.EqualTo("old settings"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        Assert.That(fs.File.ReadAllText(At(fs, snapshot + "-failed", "new-player-file.txt")), Is.EqualTo("still here"));
        if (parkMods)
            Assert.That(fs.File.ReadAllText(At(fs, snapshot + "-failed", "mods/stale.txt")), Is.EqualTo("from old ZIP"));
        Assert.That(fixture.Entry.LastInstalledVersion?.BuildNumber, Is.EqualTo("100"));
        Assert.That(fixture.Entry.ReleaseChannel, Is.EqualTo("snapshot"));
        AssertTree(fs, fixture.Install, fixture.Stock);
        Assert.DoesNotThrow(() => fixture.Coordinator().AcquireLaunchLease(fixture.Install)?.Dispose());
    }

    [TestCase("corrupt record"), TestCase("changed record"), TestCase("changed snapshot")]
    [TestCase("ambiguous mods"), TestCase("move during confirmation")]
    [TestCase("boot"), TestCase("extra"), TestCase("missing mods"), TestCase("changed profile"), TestCase("running")]
    public async Task LegacyRecovery_UnsafeRestoreKeepsBothFoldersAndTheRecord(string fault)
    {
        var fixture = Create();
        var fs = fixture.Fs;
        var (snapshot, _) = await InterruptLegacyUpgrade(fixture);
        string receipt = RecoveryRecord(fixture);
        string previous = At(fs, snapshot, "uninstall.zip");
        var processes = new Mock<IGameProcessService>();
        switch (fault)
        {
            case "corrupt record": fs.File.WriteAllText(receipt, "{}"); break;
            case "changed snapshot": fs.File.WriteAllText(previous, "unexpected"); break;
            case "boot": fs.File.WriteAllText(At(fs, snapshot, "KSP2_x64_Data/boot.config"), "new settings"); break;
            case "extra": Put(fs, snapshot, "unrecognized.dll", [12]); break;
            case "ambiguous mods": Put(fs, fixture.Install, "UninstallTemp/mods/other.txt", [13]); break;
            case "missing mods": fs.Directory.Move(At(fs, fixture.Install, "mods"), At(fs, fixture.Root, "saved-mods")); break;
            case "changed profile": fixture.Entry.ExePath = At(fs, fixture.StockRoot, Ksp2Install.KSP2_EXE_NAME); break;
            case "running": processes.Setup(g => g.IsRunning(fixture.Install)).Returns(true); break;
        }
        var service = fixture.Coordinator(gameProcesses: processes.Object);
        byte[] archive = fs.File.ReadAllBytes(previous);
        var failure = await Assert.CatchAsync(() => service.RecoverLegacyUpgradeAsync(fixture.Entry.Id, fixture.Install,
            _ =>
            {
                if (fault == "changed record")
                    fs.File.WriteAllText(receipt, "replaced during confirmation");
                if (fault == "move during confirmation")
                    fixture.Entry.ExePath = At(fs, fixture.StockRoot, Ksp2Install.KSP2_EXE_NAME);
                return Task.FromResult(true);
            }, _ => { }));
        Assert.That(failure, Is.InstanceOf<IOException>().Or.InstanceOf<InvalidDataException>());
        Assert.That(fs.File.ReadAllBytes(previous), Is.EqualTo(archive));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "KSP2_x64_Data/boot.config")), Is.EqualTo("interrupted settings"));
        Assert.That(fs.File.Exists(receipt), Is.True);
        Assert.That(fs.Directory.Exists(snapshot + "-failed"), Is.False);
    }

    [TestCase("legacy-restore-park", true)]
    [TestCase("legacy-upgrade-finished", false)]
    public async Task LegacyRecovery_RestartDuringRestorationDoesNotSwapTheGameTwice(string boundary, bool after)
    {
        await CheckInterruptedRestoration(Create(), boundary, after);
    }

    [Test, Platform("Linux,MacOsX")]
    public async Task LegacyRecovery_NativeRestartDuringFolderSwapResumesAfterTheLastMove([Values] bool movedMods)
    {
        using var native = new NativeLinuxFixture("-legacy-resume");
        await CheckInterruptedRestoration(await CreateLinuxPrepatchFixtureAsync(native), "legacy-restore-park",
            after: true, movedMods);
    }

    private static async Task CheckInterruptedRestoration(Fixture fixture, string boundary, bool after, bool movedMods = false)
    {
        var (snapshot, hash) = await InterruptLegacyUpgrade(fixture, parkMods: true);
        var interrupted = fixture.Coordinator((name, completed) =>
        {
            if (name == boundary && completed == after)
                throw new IOException("Interrupted during recovery");
        });
        int offers = 0;
        Task<bool> Restore(FullSourceInstallationService service) => service.RecoverLegacyUpgradeAsync(fixture.Entry.Id,
            fixture.Install, _ => { offers++; return Task.FromResult(true); }, _ => { });
        await Assert.ThrowsAsync<IOException>(() => Restore(interrupted));
        Assert.That(fixture.Fs.Directory.Exists(snapshot + "-failed"), Is.True);
        Assert.That(fixture.Fs.File.Exists(RecoveryRecord(fixture)), Is.True);
        if (movedMods)
            fixture.Fs.Directory.Move(At(fixture.Fs, snapshot + "-failed", "UninstallTemp/mods"),
                At(fixture.Fs, snapshot, "mods"));
        Assert.That(await Restore(fixture.Coordinator()), Is.True);
        Assert.That(offers, Is.EqualTo(boundary == "legacy-restore-park" ? 2 : 1));
        Assert.That(BackupHash(fixture), Is.EqualTo(hash));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        Assert.That(fixture.Fs.File.Exists(RecoveryRecord(fixture)), Is.False);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [Test]
    public async Task LegacyRecovery_CommittedReleaseCanNeverBeReplacedFromALeftoverRecord([Values] bool beforePublication)
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        var plan = await SelectedPlan(fixture);
        var processes = new Mock<IGameProcessService>();
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (beforePublication && name == "engine-apply" && after)
            {
                // Leave reconciliation for the next launcher, after the engine committed.
                processes.Setup(service => service.IsRunning(fixture.Install)).Returns(true);
                throw new IOException("Interrupted before publishing the new catalog");
            }
            if (!beforePublication && name == "legacy-upgrade-finished" && !after)
                throw new IOException("Interrupted after publishing the release");
        }, gameProcesses: processes.Object);
        Task Upgrade() => coordinator.UpgradeLegacyAsync(fixture.Entry.Id, () =>
        {
            fixture.Fs.File.Delete(BackupPath(fixture));
            return Task.CompletedTask;
        }, () => fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null, CancellationToken.None),
            _ => { }, CancellationToken.None, fixture.Install);
        if (beforePublication)
            await Assert.ThrowsAsync<IOException>(Upgrade);
        else
            await Upgrade();
        var restarted = fixture.Coordinator();
        Assert.That(restarted.HasPendingLegacyUpgrade(fixture.Entry.Id), Is.True);
        string snapshot = fixture.Fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*").Single();
        Assert.That(await restarted.RecoverLegacyUpgradeAsync(fixture.Entry.Id, fixture.Install,
            _ => throw new AssertionException("A committed release was offered a rollback"), _ => { }), Is.True);
        Assert.That(restarted.HasPendingLegacyUpgrade(fixture.Entry.Id), Is.False);
        Assert.That(restarted.GetPublishedIdentity(fixture.Entry.Id)!.ReleaseId, Is.EqualTo(RELEASE_ID));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(fixture.Fs.Directory.Exists(snapshot), Is.True);
    }

    [Test]
    public async Task LegacyRecovery_AnInterruptedUpgradeProtectsThisProfileUntilThePlayerDecides()
    {
        var fixture = Create();
        await InterruptLegacyUpgrade(fixture);
        var service = fixture.Coordinator();
        var state = new InstallationStateService(fixture.Fs, new ZipFileService(fixture.Fs), service);
        Assert.That(state.Inspect(fixture.Install).LaunchBlockReason, Is.Not.Null);
        Assert.Throws<IOException>(() => state.EnsureLegacyMutationAllowed(fixture.Install));
        Assert.Throws<IOException>(() => state.EnsureLaunchAllowed(fixture.Install));
        Assert.Throws<IOException>(() => service.AcquireLaunchLease(fixture.Install)?.Dispose());
        Assert.Throws<IOException>(() => service.AcquireProfileChangeLease(fixture.Entry.Id, removing: true)?.Dispose());
        Assert.Throws<IOException>(() => service.AcquireProfileChangeLease(fixture.Entry.Id)?.Dispose());
        Assert.DoesNotThrow(() => state.EnsureLegacyMutationAllowed(fixture.StockRoot));
    }

    [Test]
    public async Task LegacyRecovery_FailurePublishingTheRecordLeavesTheOriginalGameInPlace()
    {
        var fixture = Create();
        PutLegacyBackup(fixture);
        string hash = BackupHash(fixture);
        var service = fixture.Coordinator((name, after) =>
        {
            if (name == "legacy-upgrade:publish" && !after)
                throw new IOException("Could not save recovery information");
        });
        await Assert.ThrowsAsync<IOException>(() => service.UpgradeLegacyAsync(fixture.Entry.Id,
            () => throw new AssertionException("Uninstall started without recovery information"),
            () => throw new AssertionException("Should not prepare a release"), _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(fixture.Fs.File.Exists(RecoveryRecord(fixture)), Is.False);
        Assert.That(BackupHash(fixture), Is.EqualTo(hash));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }
}
