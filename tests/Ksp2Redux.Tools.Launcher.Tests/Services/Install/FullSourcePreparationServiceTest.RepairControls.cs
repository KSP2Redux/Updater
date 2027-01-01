using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Ksp2Redux.Tools.Launcher.Views.Home;
using Ksp2Redux.Tools.Launcher.Views.Settings;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;
using Storefront = Ksp2Redux.Tools.Launcher.Models.Distribution;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    private const string REPAIR_ALTERNATE_VERSION = "2.0.0.1.201";

    [AvaloniaTest]
    public async Task Diagnostics_DistinguishManagedBackupDamageAndSelectedSourceWithoutExposingTheFolder()
    {
        var (fixture, _, settings, _, _, _, _) = await RepairControlsAsync(installedAvailable: true);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        string report = settings.BuildDiagnosticInfo();
        Assert.That(report, Does.Contain("Install type: Omni").And.Contain("Backup: present")
            .And.Contain("Original game folder: available").And.Not.Contain(fixture.StockRoot));
        Assert.That(report, Does.Contain("Selected: Omni").And.Contain(REPAIR_ALTERNATE_VERSION));
        string archive = BackupPath(fixture);
        fixture.Fs.File.WriteAllBytes(archive, "truncated"u8.ToArray());
        fixture.Entry.StockSourceFolder = fixture.Install;
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("Backup: invalid").And.Contain("Original game folder: unavailable"));
        Assert.That(fixture.Fs.File.ReadAllText(archive), Is.EqualTo("truncated"));
        fixture.Fs.File.Delete(archive);
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("Backup: missing"));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.True);
    }

    [AvaloniaTest]
    public async Task Diagnostics_RecordAnOmniToLegacyAttemptAfterTheTargetChanges()
    {
        var (fixture, home, settings, _, _, _, _) =
            await RepairControlsAsync(true, Mock.Of<ISteamDialogService>(), legacyTarget: true);
        string report = settings.BuildDiagnosticInfo();
        Assert.That(report, Does.Contain("Install type: Omni").And.Contain("Backup: not kept")
            .And.Contain("Original game folder: not configured").And.Contain("Selected: legacy"));
        await home.UpdateRedux();
        home.SelectedVersion = null;
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("Last attempt: Omni to legacy").And.Contain(REPAIR_ALTERNATE_VERSION));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.True);
    }

    [AvaloniaTest]
    public async Task WineOnlySuggestsRepairForAManagedMismatchAndClearsItOnRetry()
    {
        var runtime = new WineRuntime(WineRuntimeKind.Bundled, "Wine", "/runtime/wine/bin/wine", "/runtime", "/prefix");
        var wine = new Mock<IWineRuntimeService>();
        wine.Setup(w => w.Detect()).Returns(runtime);
        wine.Setup(w => w.IsRosettaInstalled()).Returns(true);
        wine.Setup(w => w.CreateLaunchInfo(runtime, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(new ProcessStartInfo("wine"));
        var state = new Mock<IInstallationStateService>();
        state.SetupSequence(s => s.AcquireLaunchLease(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Throws(new IOException("temporary error"))
            .Throws(FullSourceInstallationService.ManagedFileMismatch("changed file"))
            .Returns(Mock.Of<IDisposable>());
        var (_, home, _, _, messages, _, processes) = await RepairControlsAsync(true, wine: wine.Object, launchState: state.Object);
        string guidance = LocalizationService.Default["Home.Repair.FilesChanged"];
        await home.LaunchGame();
        Assert.That(home.IsRepairSuggested, Is.False);
        await home.LaunchGame();
        Assert.That(home.IsRepairSuggested, Is.True);
        messages.Verify(service => service.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(),
            It.Is<string>(text => text.Contains("Wine") && text.Contains(guidance)), ButtonEnum.Ok, It.IsAny<Icon>(),
            It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Once);
        processes.Verify(service => service.Start(It.IsAny<ProcessStartInfo>()), Times.Never);
        await home.LaunchGame();
        processes.Verify(service => service.Start(It.IsAny<ProcessStartInfo>()), Times.Once);
        Assert.That(home.IsRepairSuggested, Is.False);
    }

    [AvaloniaTest]
    public async Task RepairControls_OfferSettingsActionAndSuggestRepairAfterManagedFileMismatch()
    {
        var (fixture, home, settings, navigation, messages, plans, processes) = await RepairControlsAsync(installedAvailable: true);
        var homeView = new HomeTabView { DataContext = home };
        var settingsView = new SettingsTabView { DataContext = settings };
        Dispatcher.UIThread.RunJobs();
        var suggestion = homeView.FindControl<Border>("RepairSuggestion")!;
        Assert.That(suggestion.IsVisible, Is.False);
        Assert.That(settingsView.FindControl<Button>("RepairGameFilesButton")!.IsVisible, Is.True);

        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        await home.LaunchGame();
        Dispatcher.UIThread.RunJobs();
        Assert.That(suggestion.IsVisible, Is.True);
        processes.Verify(service => service.Start(It.IsAny<ProcessStartInfo>()), Times.Never);

        await settings.RepairGameFilesCommand.ExecuteAsync(null);
        navigation.Verify(service => service.GoToHome(), Times.Once);
        Assert.That(plans, Has.Count.EqualTo(1));
        Assert.That(plans[0].IsFullSourceRepair, Is.True);
        Assert.That(plans[0].FullSourceVersion, Is.EqualTo(VERSION));
        messages.Verify(service => service.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            ButtonEnum.YesNo, It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Never);
    }

    [AvaloniaTest]
    public async Task RepairControls_ReportUnavailableInstalledReleaseWithoutApplyingSelectedVersion()
    {
        var (_, home, settings, _, messages, plans, _) = await RepairControlsAsync(installedAvailable: false);

        Assert.That(home.IsRepairAvailable, Is.True);
        await settings.RepairGameFilesCommand.ExecuteAsync(null);

        Assert.That(plans, Is.Empty);
        messages.Verify(service => service.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(),
            It.Is<string>(body => body.Contains(VERSION) && body.Contains(ReleaseChannels.DisplayName(CHANNEL)) &&
                body.Contains("unavailable") && !body.Contains(REPAIR_ALTERNATE_VERSION)),
            ButtonEnum.Ok, It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Once);
    }

    [AvaloniaTest]
    public async Task RepairPromptsForStockAndRetriesSameInstall()
    {
        foreach (var choice in new[] { ButtonResult.Yes, ButtonResult.No, ButtonResult.Cancel })
            foreach (bool legacyTarget in new[] { false, true })
                await CheckStockPromptAsync(choice, legacyTarget);
    }

    private static async Task CheckStockPromptAsync(ButtonResult choice, bool legacyTarget)
    {
        var folders = new Mock<ISteamDialogService>();
        bool download = choice == ButtonResult.No;
        var (fixture, home, _, _, messages, plans, _) = await RepairControlsAsync(true, folders.Object, legacyTarget);
        folders.Setup(dialog => dialog.PickStockSourceAsync(download)).ReturnsAsync(fixture.StockRoot + @"\");
        messages.SetupSequence(service => service.ShowStockSourceChoiceAsOwnedAsync())
            .ReturnsAsync(choice).ReturnsAsync(ButtonResult.Cancel);
        if (legacyTarget)
            await home.UpdateRedux();
        else
            await home.RepairReduxCommand.ExecuteAsync(null);
        if (choice == ButtonResult.Cancel)
        {
            folders.VerifyNoOtherCalls();
            Assert.That(fixture.Entry.StockSourceFolder, Is.Null);
            Assert.That(plans.Count, Is.EqualTo(1));
            return;
        }
        folders.Verify(dialog => dialog.PickStockSourceAsync(download), Times.Once);
        Assert.That(fixture.Entry.StockSourceFolder, Is.EqualTo(fixture.StockRoot));
        Assert.That(plans.Count, Is.EqualTo(2));
        Assert.That(plans[0], Is.SameAs(plans[1]));
        Assert.That(plans[0].RestoreManagedStock, Is.EqualTo(legacyTarget));
        Assert.That(plans[0].IsFullSourceRepair, Is.EqualTo(!legacyTarget));
    }

    [AvaloniaTest]
    public async Task RepairRejectsAnInvalidSelectionBeforeRetryingAndPreservesPreviousSourceOnCancel()
    {
        var folders = new Mock<ISteamDialogService>();
        var (fixture, home, _, _, messages, plans, _) = await RepairControlsAsync(true, folders.Object);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        messages.SetupSequence(service => service.ShowStockSourceChoiceAsOwnedAsync())
            .ReturnsAsync(ButtonResult.Yes).ReturnsAsync(ButtonResult.Cancel);
        folders.Setup(dialog => dialog.PickStockSourceAsync(false)).ReturnsAsync(@"C:\");

        await home.RepairReduxCommand.ExecuteAsync(null);
        Assert.That(plans, Has.Count.EqualTo(1));
        Assert.That(fixture.Entry.StockSourceFolder, Is.EqualTo(fixture.StockRoot));
        messages.Verify(service => service.ShowStockSourceChoiceAsOwnedAsync(), Times.Exactly(2));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task RestoreOnlySavesAStockFolderAfterTheCoordinatorAcceptsIt(bool cancel)
    {
        var folders = new Mock<ISteamDialogService>();
        var (fixture, home, _, _, messages, plans, _) = await RepairControlsAsync(true, folders.Object, restoreStock: true);
        string wrong = At(fixture.Fs, fixture.Root, "frozen-target");
        folders.SetupSequence(dialog => dialog.PickStockSourceAsync(false)).ReturnsAsync(wrong).ReturnsAsync(fixture.StockRoot);
        var savedAtPrompt = new List<string?>();
        messages.Setup(service => service.ShowStockSourceChoiceAsOwnedAsync(It.Is<string?>(text => text != null && !text.Contains("Steam"))))
            .ReturnsAsync(() =>
            {
                savedAtPrompt.Add(fixture.Entry.StockSourceFolder);
                return cancel && plans.Count == 2 ? ButtonResult.Cancel : ButtonResult.Yes;
            });

        await home.UninstallRedux();
        Assert.That(plans.Count, Is.EqualTo(cancel ? 2 : 3));
        Assert.That(savedAtPrompt, Is.EqualTo(new string?[] { null, null }));
        Assert.That(fixture.Entry.StockSourceFolder, Is.EqualTo(cancel ? null : fixture.StockRoot));
        Assert.That(fixture.Entry.PendingStockSourceFolder, Is.Null);
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.EqualTo(cancel));
        var installed = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, BUNDLE));
        var original = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.StockRoot, BUNDLE));
        Assert.That(installed.SequenceEqual(original), Is.EqualTo(!cancel));
        folders.Verify(dialog => dialog.PickStockSourceAsync(true), Times.Never);
    }

    private static async Task<(Fixture Fixture, HomeTabViewModel Home, SettingsTabViewModel Settings,
        Mock<ITabNavigatorService> Navigator, Mock<IMessageBoxService> Messages, List<InstallPlan> Plans,
        Mock<IGameProcessService> Processes)> RepairControlsAsync(bool installedAvailable, ISteamDialogService? stockDialog = null,
            bool legacyTarget = false, bool restoreStock = false, IWineRuntimeService? wine = null, IInstallationStateService? launchState = null)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = stockDialog is null;
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
        var coordinator = fixture.Coordinator();
        await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None);

        var alternate = fixture.Patch with
        {
            Version = REPAIR_ALTERNATE_VERSION,
            FullSource = legacyTarget ? null : fixture.Patch.FullSource! with { Version = REPAIR_ALTERNATE_VERSION, ReleaseId = "repair-alternate" }
        };
        fixture.SuppliedFeed = fixture.Feed() with
        {
            Patches = installedAvailable ? [fixture.Patch, alternate] : [alternate]
        };
        IServiceProvider services = Services(fixture);
        var installs = services.GetRequiredService<IKsp2InstallService>();
        installs.TryLoadKsp2Install();
        var feed = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(), fixture.Storage, fixture.Config.Feeds[0]);
        Assert.That(await feed.UpdateManifest(), Is.True);
        var feeds = services.GetRequiredService<IReleasesFeedService>();
        feeds.Add(feed);
        var planService = new Mock<IInstallPlanService>();
        var applied = new List<InstallPlan>();
        planService.Setup(service => service.ApplyToFolder(It.IsAny<InstallPlan>(), fixture.Install, It.IsAny<Action<LogMessage>>(),
                It.IsAny<Action<long, long>>(), It.IsAny<Action<int, int>>(), It.IsAny<CancellationToken>(), It.IsAny<Action<InstallPhaseProgress>?>()))
            .Callback((InstallPlan plan, string _, Action<LogMessage> _, Action<long, long> _, Action<int, int> _, CancellationToken _, Action<InstallPhaseProgress>? _) =>
                applied.Add(plan))
            .Returns(() => restoreStock
                ? coordinator.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install)
                : stockDialog is not null && applied.Count == 1
                ? Task.FromException(FullSourcePreparationService.MissingStockSource(fixture.Entry.Id, Storefront.Steam)) : Task.CompletedTask);
        var messages = new Mock<IMessageBoxService>();
        var processes = new Mock<IGameProcessService>();
        var navigation = new Mock<ITabNavigatorService>();
        IInstallationStateService state = services.GetRequiredService<IInstallationStateService>();
        var host = wine is null ? fixture.Os.Object : Mock.Of<IOperatingSystemService>(s => s.IsMacOS() && s.IsNativeMacOS());
        var home = new HomeTabViewModel(installs, fixture.Configuration.Object, feeds, planService.Object,
            Mock.Of<IUpdateService>(), host, messages.Object, services.GetRequiredService<IEnvironmentProvider>(),
            fixture.Fs, Mock.Of<ILogService>(), wine ?? Mock.Of<IWineRuntimeService>(), processes.Object, launchState ?? state, steamDialogs: stockDialog);
        home.SelectedVersion = new GameVersionViewModel(feed.GetAllVersions().Single(version => version.BuildNumber == "201"));
        home.RefreshMainButtonState();
        var settings = new SettingsTabViewModel(fixture.Fs, fixture.Configuration.Object, installs, navigation.Object, home,
            Mock.Of<IAssemblyService>(), messages.Object, services.GetRequiredService<IEnvironmentProvider>(), Mock.Of<ILogService>(),
            Mock.Of<IGameDataFolderService>(), Mock.Of<ISteamSessionService>(), Mock.Of<ISteamDialogService>(), fixture.Os.Object,
            Mock.Of<IKsp2GameUninstallService>(), state, LocalizationService.Default, feeds, Mock.Of<IWineRuntimeService>(),
            Mock.Of<IDiskSpaceService>(), Mock.Of<ISaveBackupService>(service => service.List() == Array.Empty<SaveBackup>()),
            processes.Object, Mock.Of<ITranslationUpdateService>(), coordinator);
        return (fixture, home, settings, navigation, messages, applied, processes);
    }
}
