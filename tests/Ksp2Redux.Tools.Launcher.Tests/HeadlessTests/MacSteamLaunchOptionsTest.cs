using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Tests.Models;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Ksp2Redux.Tools.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

// Steam cannot run KSP2 on macOS.
public class MacSteamLaunchOptionsTest
{
    private static SettingsTabViewModel Start(bool isMacOS, bool native = false)
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsMacOS()).Returns(isMacOS);
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsNativeMacOS()).Returns(native);
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockKsp2StockSteamInstall();
        TestHelpers.MockMessageBoxAcceptAll();

        var window = new MainWindow { DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>() };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();
    }

    [AvaloniaTest]
    public async Task NativeLaunch_RequiresAnInstalledPlayer_AndKeepsTheOptOutAfterDowngrade()
    {
        var settings = Start(isMacOS: true, native: true);
        var home = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        var fs = TestAppBuilder.FileSystem;
        var entry = settings.SelectedInstall!;
        Assert.That(settings.ShowNativeLaunchOption, Is.False);

        var root = fs.Path.GetDirectoryName(entry.ExePath)!;
        var binary = Ksp2InstallTest.PutMacLayer(fs, root);
        home.RefreshMainButtonState();
        Assert.That(settings.ShowNativeLaunchOption, Is.True);
        Assert.That(entry.LaunchNatively, Is.False);
        Assert.That(settings.ShowGraphicsJobsOption, Is.True);
        entry.LaunchNatively = true;
        Assert.That(settings.ShowGraphicsJobsOption, Is.False);
        entry.LaunchArguments = "-popupwindow";
        home.RefreshMainButtonState();
        Assert.That(home.MainButtonEnabled, Is.True);
        await home.LaunchGameCommand.ExecuteAsync(null);
        TestAppBuilder.GameProcessService.Verify(g => g.Start(It.Is<ProcessStartInfo>(s =>
            s.FileName == binary && s.WorkingDirectory == root && s.Arguments == "-popupwindow")), Times.Once);
        TestAppBuilder.WineRuntimeService.Verify(w => w.IsRosettaInstalled(), Times.Never);

        fs.File.Delete(binary);
        home.RefreshMainButtonState();
        Assert.That(home.MainButtonEnabled, Is.False);
        Assert.That(home.MainButtonTooltip, Does.Contain("KSP2.app"));
        Assert.That(settings.ShowNativeLaunchOption, Is.True);
        Assert.That(entry.LaunchNatively, Is.True);

        entry.LaunchNatively = false;
        home.RefreshMainButtonState();
        Assert.That(settings.ShowNativeLaunchOption, Is.False);
        Assert.That(settings.ShowGraphicsJobsOption, Is.True);
        Assert.That(home.MainButtonTooltip, Does.Contain("runtime"));
    }

    [AvaloniaTest]
    public async Task OpenGameDataFolder_UsesTheSelectedRuntime_WithoutCreatingANativeFolder()
    {
        TestAppBuilder.WineRuntimeService.Setup(w => w.GetGameDataFolder()).Returns(@"C:\Wine\Prefix");
        var settings = Start(isMacOS: true, native: true);
        var fs = TestAppBuilder.FileSystem;
        var entry = settings.SelectedInstall!;
        Ksp2InstallTest.PutMacLayer(fs, fs.Path.GetDirectoryName(entry.ExePath)!);
        await settings.OpenGameDataFolder();
        entry.LaunchNatively = true;
        await settings.OpenGameDataFolder();

        const string native = @"C:\AppDataLocal\unity.Intercept Games.Kerbal Space Program 2";
        foreach (var expected in new[] { @"C:\Wine\Prefix", native })
            TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(
                It.IsAny<string>(), It.Is<string>(s => s.Contains(expected)), It.IsAny<ButtonEnum>(),
                It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Once);
        Assert.That(fs.Directory.Exists(native), Is.False);
        Assert.That(fs.Directory.Exists(@"C:\AppDataLocal\Intercept Games\Kerbal Space Program 2"), Is.False);
    }

    [AvaloniaTest]
    public void DiagnosticInfo_ReportsTheChosenRuntimeAndItsOwnLog()
    {
        TestAppBuilder.WineRuntimeService.Setup(w => w.GetGameDataFolder()).Returns(@"C:\Wine\Prefix");
        var settings = Start(isMacOS: true, native: true);
        var fs = TestAppBuilder.FileSystem;
        TestAppBuilder.EnvironmentProvider.SetFolderPath(Environment.SpecialFolder.UserProfile, @"C:\Users\Player");
        var entry = settings.SelectedInstall!;
        Ksp2InstallTest.PutMacLayer(fs, fs.Path.GetDirectoryName(entry.ExePath)!);
        const string nativeLogs = @"C:\Users\Player\Library\Logs\Intercept Games\Kerbal Space Program 2";
        fs.Directory.CreateDirectory(nativeLogs);
        fs.File.WriteAllText(nativeLogs + @"\Player.log", "native log message");
        fs.Directory.CreateDirectory(@"C:\Wine\Prefix");
        fs.File.WriteAllText(@"C:\Wine\Prefix\Player.log", "wine log message");

        entry.LaunchNatively = true;
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("launch=native, graphicsJobs=app default")
            .And.Contain("native log message").And.Not.Contain("wine log message"));

        entry.LaunchNatively = false;
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("launch=wine").And.Contain("wine log message").And.Not.Contain("native log message"));
    }

    [AvaloniaTest]
    public void SteamLaunchOptions_OnMacOS_AreHidden()
    {
        // Act
        var settings = Start(isMacOS: true);

        // Assert
        Assert.That(settings.HasSelectedInstall, Is.True);
        Assert.That(settings.ShowSteamLaunchOptions, Is.False);
    }

    [AvaloniaTest]
    public void SteamLaunchOptions_OnWindows_AreShown()
    {
        // Act
        var settings = Start(isMacOS: false);

        // Assert
        Assert.That(settings.ShowSteamLaunchOptions, Is.True);
    }

    [AvaloniaTest]
    public async Task LaunchGame_OnMacOSWithSteamLaunchTicked_UsesTheWineRuntime()
    {
        // Arrange
        var settings = Start(isMacOS: true);
        settings.SelectedInstall!.LaunchThroughSteam = true;
        TestAppBuilder.WineRuntimeService.Setup(w => w.Detect()).Returns((WineRuntime?)null);
        var home = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();

        // Act
        await home.LaunchGameCommand.ExecuteAsync(null);

        // Assert
        TestAppBuilder.WineRuntimeService.Verify(w => w.Detect(), Times.AtLeastOnce);
        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(
                "Couldn't Launch", It.Is<string>(s => s.Contains("compatibility runtime")),
                It.IsAny<ButtonEnum>(), It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()),
            Times.Once);
    }

    // The runtime is an Intel build, and macOS only offers to install Rosetta for apps opened from Finder.
    [AvaloniaTest]
    public async Task LaunchGame_OnMacOSWithoutRosetta_SaysHowToInstallItAndStartsNothing()
    {
        // Arrange
        Start(isMacOS: true);
        TestAppBuilder.WineRuntimeService.Setup(w => w.Detect())
            .Returns(new WineRuntime(WineRuntimeKind.Bundled, "Wine", "/runtime/wine/bin/wine", "/runtime", "/prefix"));
        TestAppBuilder.WineRuntimeService.Setup(w => w.IsRosettaInstalled()).Returns(false);
        var home = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();

        // Act
        await home.LaunchGameCommand.ExecuteAsync(null);

        // Assert
        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(
                "Rosetta Needed", WineRuntimeService.RosettaMissingMessage,
                It.IsAny<ButtonEnum>(), It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()),
            Times.Once);
        TestAppBuilder.WineRuntimeService.Verify(w => w.PrepareAsync(It.IsAny<WineRuntime>(), It.IsAny<Action<LogMessage>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
