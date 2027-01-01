using System.IO.Abstractions;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.News;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.ViewModels.Community;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Mods;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    public const int HomeTabId = 0;
    public const int CommunityTabId = 1;
    public const int ModsTabId = 2;
    public const int SettingsTabId = 3;

    private int _lastNonSettingsTab = HomeTabId;

    private readonly INewsItemCollectionService _newsCollectionService;
    private readonly ILauncherConfigService _launcherConfigService;
    private readonly IReleasesFeedService _releasesFeedService;
    private readonly ITabNavigatorService _tabNavigatorService;
    private readonly IFileSystem _fileSystem;
    private readonly INewsService _newsService;
    private readonly IManifestReleasesFeedProviderService _manifestReleasesFeedProviderService;
    private readonly IUpdateService _updateService;
    private readonly IKsp2DetectorService _ksp2DetectorService;
    private readonly ISteamDialogService _steamDialogs;
    private readonly IKsp2InstallService _ksp2InstallService;
    private readonly IFullSourceInstallationService? _fullSource;
    private readonly IMessageBoxService _messageBoxService;
    private readonly IWindowPlacementService _windowPlacementService;
    private readonly ILogService _log;
    private readonly ILocalizationService _localization;
    private readonly TaskCompletionSource _mainWindowOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [ObservableProperty]
    public partial bool IsUpdateDownloading { get; set; }
    public HomeTabViewModel HomeTab { get; }
    public CommunityTabViewModel CommunityTab { get; }
    public ModsTabViewModel ModsTab { get; }
    public SettingsTabViewModel SettingsTab { get; }

    public Shared.NewsCollectionViewModel NewsCollectionViewModel { get; }
    internal Task StartupInitialization { get; }

    [ObservableProperty]
    public partial int CurrentTab { get; set; }

    // Drives the blurred backdrop behind whichever glass panel (Home log, Community
    // article, Settings, Mods) is currently on screen. Home and Community don't always
    // have one showing, so this has to react to their own visibility state too, not just
    // which tab is selected.
    [ObservableProperty]
    public partial bool IsContentPanelVisible { get; set; }

    public MainWindowViewModel(HomeTabViewModel homeTab, CommunityTabViewModel communityTab, ModsTabViewModel modsTab,
        SettingsTabViewModel settingsTabViewModel, IKsp2InstallService ksp2InstallService,
        INewsItemCollectionService newsCollectionService, ILauncherConfigService launcherConfigService,
        IReleasesFeedService releasesFeedService, ITabNavigatorService tabNavigatorService, IFileSystem fileSystem,
        INewsService newsService, IManifestReleasesFeedProviderService manifestReleasesFeedProviderService, IUpdateService updateService,
        IKsp2DetectorService ksp2DetectorService, IMessageBoxService messageBoxService, IWindowPlacementService windowPlacementService, ILogService log,
        ISteamDialogService steamDialogs, ILocalizationService localization, IFullSourceInstallationService? fullSource = null)
    {
        _localization = localization;
        _steamDialogs = steamDialogs;
        _newsCollectionService = newsCollectionService;
        _launcherConfigService = launcherConfigService;
        _windowPlacementService = windowPlacementService;
        _releasesFeedService = releasesFeedService;
        _tabNavigatorService = tabNavigatorService;
        _fileSystem = fileSystem;
        _newsService = newsService;
        _manifestReleasesFeedProviderService = manifestReleasesFeedProviderService;
        _ksp2DetectorService = ksp2DetectorService;
        _messageBoxService = messageBoxService;
        _ksp2InstallService = ksp2InstallService;
        _fullSource = fullSource;
        _log = log;

        _updateService = updateService;
        _updateService.DownloadingChanged += downloading =>
            Dispatcher.UIThread.Post(() => IsUpdateDownloading = downloading);

        _tabNavigatorService.CurrentTabChanged += CurrentTabChanged;

        _ksp2InstallService.ActiveInstallChanged += (_, _) =>
            Dispatcher.UIThread.Post(async () => await CheckActiveInstallWarnings());

        _ = LoadNews().ContinueWith(LogErrors);
        // The news come from the feed of the language, so a new language needs a new fetch.
        _localization.LanguageChanged += (_, _) =>
            Dispatcher.UIThread.Post(() => _ = LoadNews().ContinueWith(LogErrors));
        ksp2InstallService.TryLoadKsp2Install();
        if (!NeedsLegacyRecovery(ksp2InstallService.ActiveEntry))
            ksp2InstallService.ApplyActiveInstallBootConfig();

        HomeTab = homeTab;
        CommunityTab = communityTab;
        ModsTab = modsTab;
        SettingsTab = settingsTabViewModel;
        NewsCollectionViewModel = new Shared.NewsCollectionViewModel(newsCollectionService.NewsCollection);

        HomeTab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeTabViewModel.IsInstallLogVisible))
            {
                UpdateContentPanelVisible();
            }
        };
        HomeTab.FeedsRefreshed += (_, _) => SyncValidChannels();
        CommunityTab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CommunityTabViewModel.NewsVisible))
            {
                UpdateContentPanelVisible();
            }
            else if (e.PropertyName == nameof(CommunityTabViewModel.SelectedNewsId))
            {
                SyncSelectedNews();
            }
        };
        UpdateContentPanelVisible();

        StartupInitialization = InitializeAsync().ContinueWith(HandleInitializeFailure);

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(10)
        };

        timer.Tick += async (sender, args) =>
        {
            if (HomeTab.IsOperationRunning)
            {
                return;
            }

            try
            {
                if (!await _updateService.CheckAndPerformUpdateAsync()) HomeTab.DisableInstallation();
            }
            catch (Exception ex)
            {
                // This is an async void-shaped event handler (DispatcherTimer.Tick), so an unhandled
                // exception here would crash the whole app on a background tick unrelated to anything
                // the user just did.
                _log.Error("Periodic update check failed unexpectedly.", ex);
            }
        };

        timer.Start();
    }

    private void LogErrors(Task antecedent)
    {
        if (antecedent.IsFaulted)
        {
            _log.Error("Background task faulted.", antecedent.Exception);
        }
    }

    /// <summary>
    /// Returns the placement the window should restore to, validated against the current
    /// monitor layout, or null to use the built-in defaults (first run, or garbage data).
    /// </summary>
    public WindowPlacement? GetRestoredWindowPlacement(IReadOnlyList<Avalonia.PixelRect> screenWorkingAreas, double minWidth, double minHeight) =>
        _windowPlacementService.Sanitize(_launcherConfigService.Config.WindowPlacement, screenWorkingAreas, minWidth, minHeight);

    public void SaveWindowPlacement(WindowPlacement placement)
    {
        _launcherConfigService.Config.WindowPlacement = placement;
        _launcherConfigService.Save();
    }

    public Task LaunchExternalLinkAsync(TopLevel? topLevel, string url)
        => ExternalLinkLauncher.LaunchAsync(topLevel, url, _messageBoxService, _log);

    // Startup initialization failing is more severe than a background task like the news feed
    // failing to load (which just leaves a list empty) - if this throws, feeds/install detection/
    // the update check may not have run at all, so tell the user instead of failing silently.
    private void HandleInitializeFailure(Task antecedent)
    {
        if (!antecedent.IsFaulted) return;
        _log.Error("Startup initialization failed.", antecedent.Exception);
        Dispatcher.UIThread.Post(async () =>
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Main.StartupError.Title"],
                _localization["Main.StartupError.Message"], windowStartupLocation: WindowStartupLocation.CenterOwner);
        });
    }

    private async Task InitializeAsync()
    {
        _log.Info("MainWindow initializing.");
        // The executable or entire game folder can be missing during a rollback. Use the
        // configured profiles and offer recovery even if the update and feed services are offline.
        var interrupted = _ksp2InstallService.Entries.Where(NeedsLegacyRecovery).ToArray();
        if (interrupted.Length != 0)
        {
            await _mainWindowOpened.Task;
            await HomeTab.RunBlockingOperationAsync(async () =>
            {
                foreach (var entry in interrupted)
                    await OfferLegacyRecoveryAsync(entry);
                _ksp2InstallService.TryLoadKsp2Install();
            });
        }
        // Not awaited: Steam can take seconds to answer and nothing below depends on it.
        _ = SettingsTab.ResumeSteamSessionAsync();

        if (!await _updateService.CheckAndPerformUpdateAsync()) HomeTab.DisableInstallation();

        // Prompts need the main window as owner, or they open hidden behind it.
        await _mainWindowOpened.Task;

        await LoadReleaseFeedsAsync();
        SwitchToNewerStableIfPending();
        await HomeTab.UpdateVersionsList(false);
        _log.Info("MainWindow initialization complete.");

        // Player prompts come last so they cannot hold back loading the channels.
        if (Program.SelfUpdateBlockReason is { } updateBlockReason)
        {
            _log.Warn(updateBlockReason);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync("Launcher Update Blocked", updateBlockReason,
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        if (Program.PartialUpdate)
        {
            _log.Warn("Partial update detected from a prior launch.");
            var updateDir = _fileSystem.Path.Combine(_launcherConfigService.GetLocalStorageDirectory(), "update");
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Main.PartialUpdate.Title"],
                _localization.Format("Main.PartialUpdate.Message", updateDir), windowStartupLocation: WindowStartupLocation.CenterOwner);
        }

        if (_ksp2InstallService.Entries.Count == 0)
        {
            await OfferFirstInstallAsync();
            SwitchToNewerStableIfPending();
        }

        await CheckActiveInstallWarnings();
    }

    /// <summary>Unblocks the startup prompts. Call once the main window is shown.</summary>
    public void OnMainWindowOpened() => _mainWindowOpened.TrySetResult();

    private bool NeedsLegacyRecovery(Ksp2InstallEntry? entry)
    {
        if (entry is null || _fullSource is null) return false;
        try
        {
            return _fullSource.HasPendingLegacyUpgrade(entry.Id);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Error($"Could not check recovery information for {entry.Name}.", failure);
            return true;
        }
    }

    private async Task OfferLegacyRecoveryAsync(Ksp2InstallEntry entry)
    {
        string root = _fileSystem.Path.GetDirectoryName(entry.ExePath) ?? entry.ExePath;
        string location = root;
        var result = new List<string>();
        try
        {
            await _fullSource!.RecoverLegacyUpgradeAsync(entry.Id, root, async snapshot =>
            {
                location = snapshot;
                var answer = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Install.LegacyRecovery.Title"],
                    _localization.Format("Install.LegacyRecovery.Offer", entry.Name, root, snapshot),
                    ButtonEnum.YesNo, Icon.Question, windowStartupLocation: WindowStartupLocation.CenterOwner);
                if (answer != ButtonResult.Yes) return false;
                HomeTab.InstallPhase = new(_localization["Install.LegacyRecovery.Restoring"]);
                HomeTab.IsProgressVisible = true;
                HomeTab.IsInstallLogVisible = true;
                return true;
            }, message =>
            {
                _log.Info(message.English);
                result.Add(message.Localized);
            });
            if (result.Count != 0)
                await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Install.LegacyRecovery.Result"],
                    string.Join("\n", result), windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or FilesInUseException or ArgumentException)
        {
            _log.Error($"Could not recover the installation at {root}.", failure);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Install.LegacyRecovery.Result"],
                _localization.Format("Install.LegacyRecovery.Failed", entry.Name, location, failure.Message),
                ButtonEnum.Ok, Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        finally
        {
            HomeTab.IsInstallLogVisible = false;
            HomeTab.IsProgressVisible = false;
            HomeTab.InstallPhase = null;
        }
    }

    private void SwitchToNewerStableIfPending()
    {
        if (_launcherConfigService.Config.AutoSwitchedToStable ||
            _ksp2InstallService.ActiveEntry is not { ReleaseChannel: ReleaseChannels.SNAPSHOT } entry ||
            NeedsLegacyRecovery(entry) ||
            _ksp2InstallService.Ksp2 is not { Distribution: Distribution.Redux, GameVersion: { } installed } install ||
            !_releasesFeedService.ReleasesFeed.TryGetValue(ReleaseChannels.STABLE, out var feed) ||
            feed.GetLatestVersion() is not { } latest || !latest.IsNewerThan(installed))
            return;

        // Follow the picker for early builds with a stale embedded version and managed games
        // that would need an explicit switch back to a legacy patch.
        var plan = feed.GetFullSourcePlan(latest);
        if (install.IsInstalledVersion(latest, plan) || install.RequiresExplicitSelection(latest, plan))
            return;

        _launcherConfigService.Config.AutoSwitchedToStable = true;
        _ksp2InstallService.UpdateInstallReleaseChannel(entry.Id, ReleaseChannels.STABLE);
    }

    private async Task LoadReleaseFeedsAsync()
    {
        var releaseDownloadCacheDir = _fileSystem.Path.Combine(_launcherConfigService.GetLocalStorageDirectory(), "download-cache");
        _fileSystem.Directory.CreateDirectory(releaseDownloadCacheDir);
        _log.Info($"Loading {_launcherConfigService.Config.Feeds.Count} release feed(s) into {releaseDownloadCacheDir}.");
        foreach (var feed in _launcherConfigService.Config.Feeds)
        {
            _log.Info($"Adding feed: {feed.Repository} / {feed.Filename}");
            _releasesFeedService.Add(new ManifestReleasesFeed(
                _manifestReleasesFeedProviderService, _log, releaseDownloadCacheDir, feed));
        }
        await HomeTab.RefreshManifestsAsync();
        SettingsTab.SetLoaded();
    }

    private void SyncValidChannels()
    {
        foreach (var channel in _releasesFeedService.ReleasesFeed.Keys.Where(channel => !SettingsTab.ValidChannels.Contains(channel)))
        {
            SettingsTab.ValidChannels.Add(channel);
        }
    }

    private async Task OfferFirstInstallAsync()
    {
        _log.Info("No KSP2 installs registered, attempting auto-detection.");
        if (_ksp2DetectorService.DetectKsp2InstallLocation() is { } installLocation)
        {
            _log.Info($"Detected KSP2 install at {installLocation}, prompting user to add.");
            var option = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Main.InstallFound.Title"],
                _localization.Format("Main.InstallFound.Message", installLocation), ButtonEnum.YesNo,
                windowStartupLocation: WindowStartupLocation.CenterOwner);

            if (option == ButtonResult.Yes)
            {
                _ksp2InstallService.AddInstall(installLocation);
                _log.Info($"User added detected KSP2 install at {installLocation}.");
            }
            else
            {
                _log.Info("User declined to add detected KSP2 install.");
            }
        }
        else
        {
            _log.Warn("KSP2 install was not auto-detected.");
            var option = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Main.InstallNotFound.Title"],
                _localization["Main.InstallNotFound.Message"],
                ButtonEnum.YesNo, windowStartupLocation: WindowStartupLocation.CenterOwner);

            if (option == ButtonResult.Yes)
            {
                try
                {
                    await _steamDialogs.DownloadGameAsync();
                }
                catch (Exception ex)
                {
                    _log.Error("Downloading KSP2 from Steam failed.", ex);
                    await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Steam.DownloadFailed.Title"], ex.UserMessage(),
                        windowStartupLocation: WindowStartupLocation.CenterOwner);
                }
            }
        }
    }

    private async Task CheckActiveInstallWarnings()
    {
        if (NeedsLegacyRecovery(_ksp2InstallService.ActiveEntry)) return;
        var ksp2 = _ksp2InstallService.ClaimActiveInstallForFirstCheckThisSession();
        if (ksp2 is null) return;

        if (!ksp2.IsValid)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Main.InvalidExe.Title"],
                _localization.Format("Main.InvalidExe.Message", ksp2.ExePath),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        if (ksp2.VersionDetectionException is { } e)
        {
            _log.Error("Could not detect the installed KSP2 version.", e);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Main.VersionDetection.Title"],
                _localization["Main.VersionDetection.Message"], windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    private async Task LoadNews()
    {
        await _newsService.FetchNews();
        List<News> newsList = await _newsService.FindAllNews();
        // Only after a successful fetch, so a failed refresh in a new language keeps the old list.
        _newsCollectionService.NewsCollection.Clear();
        foreach (News news in newsList)
        {
            _newsCollectionService.Add(new Shared.NewsItemViewModel(news));
        }

        MaybeAutoSelectLatestCommunityNews();
        SyncSelectedNews();
    }

    // Marks the post the Community tab shows in the sidebar list.
    private void SyncSelectedNews()
    {
        foreach (var item in NewsCollectionViewModel.NewsCollection)
        {
            item.IsSelected = item.NewsId == CommunityTab.SelectedNewsId;
        }
    }

    private void CurrentTabChanged(object? sender, ITabNavigatorService.CurrentTabChangedEventArgs e)
    {
        CurrentTab = e.CurrentTab;
    }

    partial void OnCurrentTabChanging(int oldValue, int newValue)
    {
        if (oldValue != SettingsTabId)
        {
            _lastNonSettingsTab = oldValue;
        }
    }

    partial void OnCurrentTabChanged(int value)
    {
        if (value == CommunityTabId)
        {
            MaybeAutoSelectLatestCommunityNews();
        }

        UpdateContentPanelVisible();
    }

    private void UpdateContentPanelVisible()
    {
        IsContentPanelVisible = CurrentTab switch
        {
            HomeTabId => HomeTab.IsInstallLogVisible,
            CommunityTabId => CommunityTab.NewsVisible,
            ModsTabId => true,
            SettingsTabId => true,
            _ => false
        };
    }

    // Opening Community with nothing selected yet is a dead end for the user, so jump
    // straight to the latest post instead of making them click into the list first.
    private void MaybeAutoSelectLatestCommunityNews()
    {
        if (CurrentTab != CommunityTabId || CommunityTab.NewsVisible) return;
        if (NewsCollectionViewModel.NewsCollection.Count == 0) return;

        CommunityTab.SetSelectedNewsId(NewsCollectionViewModel.NewsCollection[0].NewsId);
    }

    [RelayCommand]
    private void HandleEscape()
    {
        switch (CurrentTab)
        {
            case CommunityTabId when CommunityTab.NewsVisible:
                CommunityTab.DeselectNewsCommand.Execute(null);
                break;
            case HomeTabId when HomeTab.IsInstallLogVisible:
                HomeTab.IsInstallLogVisible = false;
                break;
            case SettingsTabId when SettingsTab.IsRenamingInstall:
                SettingsTab.CancelRenameInstall();
                break;
            case SettingsTabId:
                CurrentTab = _lastNonSettingsTab;
                break;
        }
    }

    [RelayCommand]
    private void GoToTab(string tabId)
    {
        CurrentTab = int.Parse(tabId);
    }
}
