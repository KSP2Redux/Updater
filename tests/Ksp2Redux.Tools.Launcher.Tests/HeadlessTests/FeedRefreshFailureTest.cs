using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Ksp2Redux.Tools.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

public class FeedRefreshFailureTest
{
    private const string DefaultChannel = "beta";
    private const string OtherChannel = "stable";

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task BothChannelsOffline_AskOncePerInteractiveRefreshAndNeverOnATimer(bool accept)
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).ReturnsAsync(true);
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();
        var config = TestAppBuilder.ServiceProvider.GetRequiredService<ILauncherConfigService>().Config;
        var original = config.PatchDownloadSource;
        var chosen = accept ? original.GetAlternate() : original;
        int prompts = 0;
        TestAppBuilder.MessageBoxService.Setup(m => m.ShowMessageBoxAsOwnedAsync(
                It.Is<string>(title => title.EndsWith("Manifest Failed")), It.IsAny<string>(),
                MsBox.Avalonia.Enums.ButtonEnum.YesNo, It.IsAny<MsBox.Avalonia.Enums.Icon>(),
                It.IsAny<object>(), It.IsAny<Avalonia.Controls.WindowStartupLocation>()))
            .Callback(() => prompts++)
            .ReturnsAsync(accept ? MsBox.Avalonia.Enums.ButtonResult.Yes : MsBox.Avalonia.Enums.ButtonResult.No);
        var fetches = new List<(string, PatchDownloadSource)>();
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .Returns<FeedInfo>(feed =>
            {
                fetches.Add((feed.Filename, config.PatchDownloadSource));
                return Task.FromException<ReleaseManifest?>(new PatchDownloadException(config.PatchDownloadSource, "offline"));
            });

        var window = new MainWindow { DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>() };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var home = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        Assert.That(prompts, Is.EqualTo(1));
        Assert.That(config.PatchDownloadSource, Is.EqualTo(chosen));
        Assert.That(fetches.Count, Is.EqualTo(accept ? 3 : 2));
        Assert.That(fetches, Does.Contain((config.Feeds[0].Filename, chosen)));
        Assert.That(fetches, Does.Contain((config.Feeds[1].Filename, chosen)));
        Assert.That(home.FeedRefreshFailed, Is.True);

        await home.RefreshFeedsInBackgroundAsync();
        Assert.That(prompts, Is.EqualTo(1));
        await home.RefreshFeedsCommand.ExecuteAsync(null);
        Assert.That(prompts, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task RefreshFeeds_R2ManifestFails_OffersGitHubMirror()
    {
        await VerifyManifestFailureOffersAlternateMirror(PatchDownloadSource.R2);
    }

    [AvaloniaTest]
    public async Task RefreshFeeds_GitHubManifestFails_OffersR2Mirror()
    {
        await VerifyManifestFailureOffersAlternateMirror(PatchDownloadSource.GitHub);
    }

    [AvaloniaTest]
    public async Task RefreshFeeds_ManifestFetchThrows_ShowsWarningBannerUntilNextSuccessfulRefresh()
    {
        // Arrange
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();

        ReleaseManifest MakeManifest(string channel) => new()
        {
            Channel = channel,
            GeneratedAt = new DateTime(2020, 1, 4),
            Patches = [],
            SchemaVersion = 1
        };

        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.Is<FeedInfo>(f => f.Filename.Contains(DefaultChannel))))
            .ReturnsAsync(MakeManifest(DefaultChannel));
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.Is<FeedInfo>(f => f.Filename.Contains(DefaultChannel) == false)))
            .ReturnsAsync(MakeManifest(OtherChannel));

        MainWindow window = new MainWindow
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var homeTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.False);

        var warningText = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .FirstOrDefault(t => t.Name == "FeedRefreshWarning");
        Assert.That(warningText, Is.Not.Null);
        Assert.That(warningText!.IsVisible, Is.False);

        // Act - simulate the feed fetch failing on the next refresh (e.g. network drop)
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));

        await homeTabViewModel.RefreshFeedsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // Assert - banner shows while the feed is failing
        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.True);
        Assert.That(warningText.IsVisible, Is.True);

        // Act - the feed recovers on the following refresh
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.Is<FeedInfo>(f => f.Filename.Contains(DefaultChannel))))
            .ReturnsAsync(MakeManifest(DefaultChannel));
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.Is<FeedInfo>(f => f.Filename.Contains(DefaultChannel) == false)))
            .ReturnsAsync(MakeManifest(OtherChannel));

        await homeTabViewModel.RefreshFeedsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // Assert - banner clears once refreshes succeed again
        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.False);
        Assert.That(warningText.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task RefreshFeeds_StartedOffline_FilesEveryFeedUnderItsChannelOnceOnline()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));

        MainWindow window = new MainWindow
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var homeTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        var settingsTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();
        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.True);
        Assert.That(settingsTabViewModel.ValidChannels, Is.Empty);

        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .ReturnsAsync((FeedInfo f) => new ReleaseManifest
            {
                Channel = f.Filename.Contains(DefaultChannel) ? DefaultChannel : OtherChannel,
                GeneratedAt = new DateTime(2020, 1, 4),
                Patches = [],
                SchemaVersion = 1
            });

        await homeTabViewModel.RefreshFeedsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.False);
        Assert.That(settingsTabViewModel.ValidChannels, Is.EquivalentTo(new[] { DefaultChannel, OtherChannel }));
        Assert.That(TestAppBuilder.ServiceProvider.GetRequiredService<IReleasesFeedService>().ReleasesFeed.Keys,
            Is.EquivalentTo(new[] { DefaultChannel, OtherChannel }));
    }

    [AvaloniaTest]
    public async Task RefreshFeeds_OneFeedRecovers_AddsItsChannelWhileTheOtherStillFails()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .ThrowsAsync(new HttpRequestException("network unreachable"));

        MainWindow window = new MainWindow
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.Is<FeedInfo>(f => f.Filename.Contains(DefaultChannel))))
            .ReturnsAsync(new ReleaseManifest
            {
                Channel = DefaultChannel,
                GeneratedAt = new DateTime(2020, 1, 4),
                Patches = [],
                SchemaVersion = 1
            });

        var homeTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        await homeTabViewModel.RefreshFeedsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.True);
        Assert.That(TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>().ValidChannels,
            Is.EquivalentTo(new[] { DefaultChannel }));
    }

    [AvaloniaTest]
    public async Task TimerRefresh_WhileTheMirrorIsDown_NeverAsksAndNeverOverlaps()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();

        MainWindow window = new()
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var configService = TestAppBuilder.ServiceProvider.GetRequiredService<ILauncherConfigService>();
        var source = configService.Config.PatchDownloadSource;
        var manifestFetch = new TaskCompletionSource<ReleaseManifest?>();
        var fetches = 0;
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .Returns(() =>
            {
                fetches++;
                return manifestFetch.Task;
            });
        TestAppBuilder.MessageBoxService.Invocations.Clear();

        var homeTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        var firstTick = homeTabViewModel.RefreshFeedsInBackgroundAsync();
        var secondTick = homeTabViewModel.RefreshFeedsInBackgroundAsync();
        Assert.That(fetches, Is.EqualTo(1), "A tick landing while a refresh still runs must not start a second one.");

        manifestFetch.SetException(new PatchDownloadException(source, "offline"));
        await Task.WhenAll(firstTick, secondTick);

        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<MsBox.Avalonia.Enums.ButtonEnum>(), It.IsAny<MsBox.Avalonia.Enums.Icon>(), It.IsAny<object>(),
            It.IsAny<Avalonia.Controls.WindowStartupLocation>()), Times.Never);
        Assert.That(configService.Config.PatchDownloadSource, Is.EqualTo(source));
        Assert.That(homeTabViewModel.FeedRefreshFailed, Is.True);
    }

    [AvaloniaTest]
    public async Task ChannelInANewerFormat_AsksForALauncherUpdateAndKeepsTheOtherChannel()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).ReturnsAsync(true);
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();
        TestAppBuilder.MessageBoxService.Invocations.Clear();
        TestAppBuilder.UpdateService.Invocations.Clear();
        bool newer = true;
        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .Returns<FeedInfo>(async feed =>
            {
                await Task.CompletedTask;
                bool beta = feed.Filename.Contains(DefaultChannel);
                if (beta && newer)
                    return ReleaseManifestValidator.Read("{\"schemaVersion\":5}"u8);
                return new ReleaseManifest
                {
                    Channel = beta ? DefaultChannel : OtherChannel, GeneratedAt = new DateTime(2020, 1, 4), Patches = [], SchemaVersion = 1
                };
            });

        MainWindow window = new()
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var home = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        var banner = window.GetVisualDescendants().OfType<Avalonia.Controls.Border>().Single(b => b.Name == "LauncherUpdateBanner");
        var text = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Single(t => t.Name == "FeedNeedsNewerLauncherText");
        void VerifyBanner()
        {
            Assert.That(banner.IsVisible && text.IsVisible, Is.True);
            Assert.That(text.Text, Does.Contain("newer launcher"));
            Assert.That(home.FeedRefreshFailed, Is.False, "The list was reached, so the connection warning would mislead.");
            Assert.That(home.InstallationDisabled, Is.False);
        }

        VerifyBanner();
        Assert.That(TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>().ValidChannels,
            Is.EquivalentTo(new[] { OtherChannel }));
        await home.RefreshFeedsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        VerifyBanner();
        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(It.Is<string>(title => title.EndsWith("Manifest Failed")), It.IsAny<string>(),
            MsBox.Avalonia.Enums.ButtonEnum.YesNo, It.IsAny<MsBox.Avalonia.Enums.Icon>(), It.IsAny<object>(),
            It.IsAny<Avalonia.Controls.WindowStartupLocation>()), Times.Never);

        // The update check found nothing to install, so the button must not appear to do nothing.
        await home.UpdateLauncher();
        TestAppBuilder.UpdateService.Verify(u => u.ShowManualDownloadAsync(), Times.Once);
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).ReturnsAsync(false);
        await home.UpdateLauncher();
        TestAppBuilder.UpdateService.Verify(u => u.ShowManualDownloadAsync(), Times.Once);

        newer = false;
        await home.RefreshFeedsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.That(banner.IsVisible, Is.False);
    }

    private static async Task VerifyManifestFailureOffersAlternateMirror(PatchDownloadSource failedSource)
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();

        ReleaseManifest MakeManifest(FeedInfo feed) => new()
        {
            Channel = feed.Filename.Contains(DefaultChannel) ? DefaultChannel : OtherChannel,
            GeneratedAt = new DateTime(2020, 1, 4),
            Patches = [],
            SchemaVersion = 1
        };

        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .Returns<FeedInfo>(feed => Task.FromResult<ReleaseManifest?>(MakeManifest(feed)));

        MainWindow window = new()
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var configService = TestAppBuilder.ServiceProvider.GetRequiredService<ILauncherConfigService>();
        configService.Config.PatchDownloadSource = failedSource;
        var alternateSource = failedSource.GetAlternate();

        TestAppBuilder.ManifestReleasesFeedProviderService
            .Setup(m => m.GetManifest(It.IsAny<FeedInfo>()))
            .Returns<FeedInfo>(feed =>
            {
                if (configService.Config.PatchDownloadSource == failedSource)
                {
                    return Task.FromException<ReleaseManifest?>(new PatchDownloadException(
                        failedSource,
                        "simulated manifest failure"));
                }
                return Task.FromResult<ReleaseManifest?>(MakeManifest(feed));
            });

        var homeTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<HomeTabViewModel>();
        await homeTabViewModel.RefreshFeedsCommand.ExecuteAsync(null);

        Assert.That(configService.Config.PatchDownloadSource, Is.EqualTo(alternateSource));
        TestAppBuilder.MessageBoxService.Verify(m => m.ShowMessageBoxAsOwnedAsync(
            $"{failedSource} Manifest Failed",
            It.Is<string>(text => text.Contains($"Retry using {alternateSource}?")),
            MsBox.Avalonia.Enums.ButtonEnum.YesNo,
            It.IsAny<MsBox.Avalonia.Enums.Icon>(),
            It.IsAny<object>(),
            It.IsAny<Avalonia.Controls.WindowStartupLocation>()), Times.Once);
    }
}
