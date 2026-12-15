using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

public class LaunchStopButtonTest
{
    private TaskCompletionSource _gameExited = null!;
    private TaskCompletionSource _gameTracked = null!;
    private MainWindow _window = null!;

    private Button SidebarButton(string name) =>
        _window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

    private HomeTabViewModel Start(bool gameAppears = true)
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();

        _gameExited = new TaskCompletionSource();
        _gameTracked = new TaskCompletionSource();
        TestAppBuilder.GameProcessService
            .Setup(g => g.WaitForStartAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(gameAppears);
        TestAppBuilder.GameProcessService
            .Setup(g => g.WaitForExitAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) =>
            {
                _gameTracked.TrySetResult();
                return _gameExited.Task.WaitAsync(token);
            });
        TestAppBuilder.GameProcessService.Setup(g => g.StopAsync())
            .Returns(Task.CompletedTask)
            .Callback(() => _gameExited.TrySetResult());

        var window = new MainWindow { DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>() };
        _window = window;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
    }

    private async Task Pump()
    {
        await _gameTracked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTest]
    public async Task DirectLaunch_WhileTheGameRuns_ShowsAnEnabledStopButton()
    {
        var home = Start();

        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        Assert.Multiple(() =>
        {
            Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
            Assert.That(home.MainButtonEnabled, Is.True);
            Assert.That(SidebarButton("CancelButton").IsVisible, Is.True, "The cancel image button should replace Launch.");
            Assert.That(SidebarButton("CancelButton").IsEffectivelyEnabled, Is.True);
            Assert.That(SidebarButton("LaunchButton").IsVisible, Is.False);
        });
        TestAppBuilder.GameProcessService.Verify(g => g.Start(It.Is<ProcessStartInfo>(s =>
            s.FileName.EndsWith("KSP2_x64.exe") && s.Arguments == "")), Times.Once);

        _gameExited.SetResult();
        await launching;
        await Pump();

        Assert.Multiple(() =>
        {
            Assert.That(home.MainButtonShown, Is.Not.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
            Assert.That(SidebarButton("CancelButton").IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task SteamLaunch_WhileTheGameRuns_ShowsTheStopButtonInsteadOfLaunch()
    {
        var home = Start();
        TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>().ActiveEntry!.LaunchThroughSteam = true;

        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
        TestAppBuilder.GameProcessService.Verify(g => g.Start(It.Is<ProcessStartInfo>(s =>
            s.FileName == "steam://rungameid/954850" && s.UseShellExecute)), Times.Once);

        _gameExited.SetResult();
        await launching;
    }

    [AvaloniaTest]
    public async Task ClickingStop_Confirmed_StopsTheGameAndReturnsToLaunch()
    {
        var home = Start();
        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        home.CancelCurrentMainButtonActionCommand.Execute(null);
        await Pump();
        await launching;

        TestAppBuilder.GameProcessService.Verify(g => g.StopAsync(), Times.Once);
        Assert.That(home.MainButtonShown, Is.Not.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
    }

    [AvaloniaTest]
    public async Task ClickingStop_Declined_LeavesTheGameRunning()
    {
        var home = Start();
        TestAppBuilder.MessageBoxService.Setup(m => m.ShowMessageBoxAsOwnedAsync(
                "Stop KSP2", It.IsAny<string>(), ButtonEnum.YesNo, It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()))
            .ReturnsAsync(ButtonResult.No);
        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        home.CancelCurrentMainButtonActionCommand.Execute(null);
        await Pump();

        TestAppBuilder.GameProcessService.Verify(g => g.StopAsync(), Times.Never);
        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Cancel));

        _gameExited.SetResult();
        await launching;
    }

    [AvaloniaTest]
    public async Task StopFails_ShowsAnErrorAndKeepsTheStopButtonUsable()
    {
        var home = Start();
        TestAppBuilder.GameProcessService.Setup(g => g.StopAsync()).ThrowsAsync(new InvalidOperationException("Access is denied."));
        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        home.CancelCurrentMainButtonActionCommand.Execute(null);
        await Pump();

        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(
            "Couldn't Stop KSP2", It.Is<string>(s => s.Contains("Access is denied.")),
            It.IsAny<ButtonEnum>(), It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Once);
        Assert.Multiple(() =>
        {
            Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
            Assert.That(home.MainButtonEnabled, Is.True);
        });

        _gameExited.SetResult();
        await launching;
    }

    [AvaloniaTest]
    public async Task ButtonRefreshWhileTheGameRuns_KeepsTheStopButton()
    {
        var home = Start();
        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        home.RefreshMainButtonState();

        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Cancel));

        _gameExited.SetResult();
        await launching;
    }

    [AvaloniaTest]
    public async Task GameAppearsThenExits_RaisesGameLaunchedThenGameExitedOnce()
    {
        var home = Start();
        List<string> events = [];
        home.GameLaunched += (_, _) => events.Add("launched");
        home.GameExited += (_, _) => events.Add("exited");

        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();
        Assert.That(events, Is.EqualTo(new[] { "launched" }), "The station should stay away while the game runs.");

        _gameExited.SetResult();
        await launching;

        Assert.That(events, Is.EqualTo(new[] { "launched", "exited" }));
    }

    [AvaloniaTest]
    public async Task StoppingTheGame_RaisesGameExited()
    {
        var home = Start();
        var exited = 0;
        home.GameExited += (_, _) => exited++;
        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        home.CancelCurrentMainButtonActionCommand.Execute(null);
        await Pump();
        await launching;

        Assert.That(exited, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task ClosingTheWindow_WhileTheGameRuns_ClosesIt()
    {
        var home = Start();
        var launching = home.LaunchGameCommand.ExecuteAsync(null);
        await Pump();

        _window.Close();
        await Pump();

        Assert.That(_window.IsVisible, Is.False);
        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync("Still working", It.IsAny<string>(),
            It.IsAny<ButtonEnum>(), It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Never);

        _gameExited.SetResult();
        await launching;
    }

    [AvaloniaTest]
    public async Task GameNeverAppears_ButtonGoesBackToLaunch()
    {
        var home = Start(gameAppears: false);
        var raised = 0;
        home.GameLaunched += (_, _) => raised++;
        home.GameExited += (_, _) => raised++;

        await home.LaunchGameCommand.ExecuteAsync(null);

        Assert.That(raised, Is.Zero, "The station should not fly off or come back for a game that never started.");

        Assert.That(home.MainButtonShown, Is.Not.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
        TestAppBuilder.GameProcessService.Verify(g => g.WaitForExitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaTest]
    public async Task StartFails_ShowsCouldntLaunchAndNeverShowsStop()
    {
        var home = Start();
        TestAppBuilder.GameProcessService.Setup(g => g.Start(It.IsAny<ProcessStartInfo>()))
            .Throws(new InvalidOperationException("blocked by antivirus"));

        await home.LaunchGameCommand.ExecuteAsync(null);

        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(
            "Couldn't Launch", It.Is<string>(s => s.Contains("blocked by antivirus")),
            It.IsAny<ButtonEnum>(), It.IsAny<Icon>(), It.IsAny<object>(), It.IsAny<WindowStartupLocation>()), Times.Once);
        Assert.That(home.MainButtonShown, Is.Not.EqualTo(HomeTabViewModel.MainButtonState.Cancel));
        TestAppBuilder.GameProcessService.Verify(g => g.WaitForStartAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
