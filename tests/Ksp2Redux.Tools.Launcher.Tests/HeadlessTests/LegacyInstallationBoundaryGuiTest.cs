using System.Diagnostics;
using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

/// <summary>
/// Tests the production GUI boundary with actual cache and install services over disposable mock roots.
/// </summary>
public class LegacyInstallationBoundaryGuiTest
{
    private const string INSTALL_ROOT = @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2";

    private static void Bootstrap(bool pending, bool fullArchive)
    {
        TestHelpers.MockKsp2StockSteamInstall();
        TestHelpers.MockMessageBoxAcceptAll();
        TestAppBuilder.UpdateService.Setup(service => service.CheckAndPerformUpdateAsync()).ReturnsAsync(true);
        TestAppBuilder.NewsProviderService.Setup(service => service.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        if (fullArchive)
        {
            using Stream input = TestAppBuilder.FileSystem.File.Create(TestAppBuilder.FileSystem.Path.Combine(INSTALL_ROOT, "uninstall.zip"));
            using var archive = new ZipArchive(input, ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry(StockBaselineManifest.MANIFEST_PATH).Open());
            writer.Write("invalid metadata still protects");
        }
        if (pending)
            TestAppBuilder.FileSystem.File.WriteAllText(TestAppBuilder.FileSystem.Path.Combine(INSTALL_ROOT, ".redux-transaction.active"), "");
        TestAppBuilder.FileSystem.File.WriteAllText(TestAppBuilder.FileSystem.Path.Combine(INSTALL_ROOT, "unknown.txt"), "unowned bytes");
        TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>()
            .AddInstall(TestAppBuilder.FileSystem.Path.Combine(INSTALL_ROOT, "KSP2_x64.exe"));
        TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        Dispatcher.UIThread.RunJobs();
    }

    private static Dictionary<string, byte[]> Snapshot() =>
        TestAppBuilder.FileSystem.Directory.EnumerateFiles(INSTALL_ROOT, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, TestAppBuilder.FileSystem.File.ReadAllBytes);

    private static async Task AssertBlockedLaunchAsync(bool macOS, bool throughSteam)
    {
        Bootstrap(true, false);
        var install = TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>();
        install.ActiveEntry!.LaunchThroughSteam = throughSteam;
        TestAppBuilder.OperatingSystemService.Setup(service => service.IsMacOS()).Returns(macOS);
        var before = Snapshot();
        var home = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();

        await home.LaunchGame();

        TestAppBuilder.GameProcessService.Verify(service => service.Start(It.IsAny<ProcessStartInfo>()), Times.Never);
        TestAppBuilder.WineRuntimeService.Verify(service => service.Detect(), Times.Never);
        Assert.That(Snapshot(), Is.EqualTo(before));
        Assert.That(TestAppBuilder.MessageBoxService.Invocations.Any(call =>
            call.Arguments.OfType<string>().Any(text => text.Contains("unfinished installation transaction"))), Is.True);
    }

    /// <summary>
    /// Pending state prevents starting the native game process.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public Task PendingTransactionBlocksDirectGuiLaunch() => AssertBlockedLaunchAsync(false, false);

    /// <summary>
    /// Pending state prevents opening Steam's game-launch URL.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public Task PendingTransactionBlocksSteamGuiLaunch() => AssertBlockedLaunchAsync(false, true);

    /// <summary>
    /// Pending state prevents Wine detection, preparation and launch.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public Task PendingTransactionBlocksWineGuiLaunch() => AssertBlockedLaunchAsync(true, true);

    private static void InterruptLegacyRestore()
    {
        TestAppBuilder.EnvironmentProvider.ProcessPath = @"C:\Tools\redux-launcher.exe";
        Bootstrap(false, false);
        var fs = TestAppBuilder.FileSystem;
        fs.File.Delete($@"{INSTALL_ROOT}\unknown.txt");
        TestHelpers.InterruptLegacyRestore(fs, TestAppBuilder.ZipFileService, INSTALL_ROOT);
    }

    [AvaloniaTest]
    public async Task InterruptedLegacyRestore_RejectsProfileChangeDuringBundleRevert()
    {
        InterruptLegacyRestore();
        var installs = TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>();
        TestAppBuilder.BundleConversion
            .Setup(service => service.RevertAsync(INSTALL_ROOT, It.IsAny<Action<LogMessage>>(), It.IsAny<CancellationToken>()))
            .Callback(() => installs.ActiveEntry!.ExePath = @"C:\Other\KSP2_x64.exe").Returns(Task.CompletedTask);
        var before = Snapshot();

        await TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>().UninstallRedux();

        Assert.That(installs.ActiveEntry!.ExePath, Is.EqualTo(@"C:\Other\KSP2_x64.exe"));
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task InterruptedLegacyRestore_SettingsRecoversMissingExecutableAndParkedPreferences()
    {
        InterruptLegacyRestore();
        var fs = TestAppBuilder.FileSystem;
        fs.Directory.CreateDirectory($@"{INSTALL_ROOT}\UninstallTemp\Redux\BundleConversion");
        fs.File.WriteAllText($@"{INSTALL_ROOT}\UninstallTemp\Redux\BundleConversion\journal", "parked");
        bool revertedWithJournal = false;
        TestAppBuilder.BundleConversion
            .Setup(service => service.RevertAsync(INSTALL_ROOT, It.IsAny<Action<LogMessage>>(), It.IsAny<CancellationToken>()))
            .Callback(() => revertedWithJournal = fs.File.Exists($@"{INSTALL_ROOT}\Redux\BundleConversion\journal"))
            .Returns(Task.CompletedTask);
        var installs = TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>();
        installs.TryLoadKsp2Install();
        Assert.That(installs.Ksp2!.IsValid, Is.False);

        await TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>().UninstallRedux();

        Assert.That(installs.Ksp2!.IsValid, Is.True);
        Assert.That(revertedWithJournal, Is.True);
        Assert.That(fs.File.ReadAllText($@"{INSTALL_ROOT}\KSP2_x64.exe"), Is.EqualTo("original"));
        Assert.That(fs.File.ReadAllText($@"{INSTALL_ROOT}\Redux\Config\settings.json"), Is.EqualTo("current"));
        Assert.That(fs.File.ReadAllText($@"{INSTALL_ROOT}\KSP2_x64_Data\StreamingAssets\game.bundle"), Is.EqualTo("original bundle"));
        Assert.That(fs.File.Exists($@"{INSTALL_ROOT}\uninstall.zip"), Is.False);
        TestAppBuilder.BundleConversion.Verify(service => service.RevertAsync(INSTALL_ROOT, It.IsAny<Action<LogMessage>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A completed full archive is preserved through Settings' direct Redux restore path.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public async Task DirectSettingsRestorePreservesFullArchiveAndUnknownFiles()
    {
        Bootstrap(false, true);
        var before = Snapshot();
        var settings = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();

        await settings.UninstallRedux();

        Assert.That(Snapshot(), Is.EqualTo(before));
        Assert.That(TestAppBuilder.MessageBoxService.Invocations.Any(call =>
            call.Arguments.OfType<string>().Any(text => text.Contains("claims a full stock backup"))), Is.True);
        TestAppBuilder.ZipFileService.Verify(service => service.OpenRead(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// A stock game with a catalog but no live archive can reach the normal uninstall confirmation.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public async Task DirectSettingsRestoreOffersRetryForManagedStockWithoutLiveArchive()
    {
        Bootstrap(false, false);
        var fullSource = new Mock<IFullSourceInstallationService>();
        fullSource.Setup(service => service.HasCatalog(INSTALL_ROOT)).Returns(true);
        var settings = ActivatorUtilities.CreateInstance<SettingsTabViewModel>(TestAppBuilder.ServiceProvider, fullSource.Object);
        string confirmation = LocalizationService.Default["Settings.UninstallRedux.Confirm"];
        TestAppBuilder.MessageBoxService.Setup(service => service.ShowMessageBoxAsOwnedAsync(
            It.IsAny<string>(), confirmation, ButtonEnum.YesNo, It.IsAny<Icon>(), It.IsAny<object>(),
            It.IsAny<WindowStartupLocation>())).ReturnsAsync(ButtonResult.No);

        await settings.UninstallRedux();

        TestAppBuilder.MessageBoxService.Verify(service => service.ShowMessageBoxAsOwnedAsync(
            It.IsAny<string>(), confirmation, ButtonEnum.YesNo, It.IsAny<Icon>(), It.IsAny<object>(),
            It.IsAny<WindowStartupLocation>()), Times.Once);
    }

    /// <summary>
    /// A pending marker survives Settings' direct Redux restore path.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public async Task DirectSettingsRestorePreservesPendingMarker()
    {
        Bootstrap(true, true);
        var before = Snapshot();

        await TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>().UninstallRedux();

        Assert.That(Snapshot(), Is.EqualTo(before));
        Assert.That(TestAppBuilder.MessageBoxService.Invocations.Any(call =>
            call.Arguments.OfType<string>().Any(text => text.Contains("unfinished installation transaction"))), Is.True);
    }

    /// <summary>
    /// A completed full archive permits the ordinary GUI process launch.
    /// </summary>
    /// <returns>The completed test.</returns>
    [AvaloniaTest]
    public async Task CompletedFullArchivePermitsGuiLaunch()
    {
        Bootstrap(false, true);
        TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>().ActiveEntry!.LaunchThroughSteam = false;
        TestAppBuilder.GameProcessService.Setup(service => service.WaitForStartAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var before = Snapshot();

        await TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>().LaunchGame();

        TestAppBuilder.GameProcessService.Verify(service => service.Start(It.IsAny<ProcessStartInfo>()), Times.Once);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }
}
