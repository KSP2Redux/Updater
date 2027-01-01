using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Abstractions;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.ViewModels.Steam;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.ViewModels.Home;

public partial class HomeTabViewModel : ViewModelBase
{
    private readonly ISteamDialogService? _stockDialogs;
    private readonly IKsp2InstallService _ksp2InstallService;
    private readonly ILauncherConfigService _launcherConfigService;
    private readonly IReleasesFeedService _releasesFeedService;
    private readonly IInstallPlanService _installPlanService;
    private readonly IUpdateService _updateService;
    private readonly IOperatingSystemService _operatingSystemService;
    private readonly IWineRuntimeService _wineRuntimeService;
    private readonly IGameProcessService _gameProcessService;
    private readonly IInstallationStateService _installationStateService;
    private readonly IMessageBoxService _messageBoxService;
    private readonly IEnvironmentProvider _environmentProvider;
    private readonly IFileSystem _fileSystem;
    private readonly ILogService _log;
    private readonly ILocalizationService _localization;

    public ObservableCollection<GameVersionViewModel> Versions { get; } = [];
    public ObservableCollection<Ksp2InstallChoiceViewModel> Installs { get; } = [];

    [ObservableProperty]
    public partial GameVersionViewModel? SelectedVersion { get; set; }

    // Keep the attempted route when a refresh changes the selection. Do not retain the plan or its download requests.
    internal (Guid? InstallId, string Description) LastInstallAttempt { get; private set; }

    [ObservableProperty]
    public partial Ksp2InstallChoiceViewModel? SelectedInstall { get; set; }

    [ObservableProperty]
    public partial bool IsInstallSwitcherEnabled { get; set; }

    [ObservableProperty]
    public partial bool FeedRefreshFailed { get; set; }

    /// <summary>
    /// Whether some channel's release list can only be read by a newer launcher. The other channels keep working.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLauncherUpdateNeeded))]
    public partial bool FeedNeedsNewerLauncher { get; set; }

    /// <summary>Whether Home asks the user to update the launcher.</summary>
    public bool IsLauncherUpdateNeeded => InstallationDisabled || FeedNeedsNewerLauncher;

    public enum MainButtonState
    {
        Launch,
        Install,
        Update,
        Downgrade,
        Cancel
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDowngrade))]
    public partial MainButtonState MainButtonShown { get; set; }
    public bool IsDowngrade => MainButtonShown == MainButtonState.Downgrade;

    [ObservableProperty]
    public partial bool MainButtonEnabled { get; set; }

    [ObservableProperty]
    internal partial bool HasNativeMacApp { get; private set; }

    // Null/empty means "no tooltip" - the enabled states below intentionally clear this, since
    // a tooltip that just repeats the button's own label (e.g. "Install Ksp2Redux" on an already
    // labeled INSTALL button) is redundant clutter. It's only worth showing when it explains why
    // the button is disabled, which the label alone can't do.
    [ObservableProperty]
    public partial string? MainButtonTooltip { get; set; }

    [ObservableProperty]
    public partial bool IsProgressVisible { get; set; }

    [ObservableProperty]
    public partial float DownloadProgressMb { get; set; } = 250;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDownloadTotal))]
    public partial float DownloadProgressTotalMb { get; set; } = 450;

    public bool HasDownloadTotal => DownloadProgressTotalMb > 0;

    /// <summary>Download speed and time left while patches download, or null before it is measured.</summary>
    [ObservableProperty]
    public partial string? DownloadRateText { get; set; }

    [ObservableProperty]
    public partial float InstallProgressSteps { get; set; } = 1;

    [ObservableProperty]
    public partial float InstallProgressTotalSteps { get; set; } = 3;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstallPhase), nameof(IsPhaseIndeterminate), nameof(PhaseMaximum),
        nameof(PhaseValue), nameof(PhaseCaption), nameof(IsPhaseStalled))]
    public partial InstallPhaseProgress? InstallPhase { get; set; }

    public bool HasInstallPhase => InstallPhase is not null;
    public bool IsPhaseStalled => InstallPhase?.IsStalled == true;
    public bool IsPhaseIndeterminate => InstallPhase is { Total: null };
    public int PhaseMaximum => Math.Max(1, InstallPhase?.Total ?? 1);
    public int PhaseValue => InstallPhase?.Total == 0 ? 1 : InstallPhase?.Completed ?? 0;
    public string? PhaseCaption => FormatPhase(InstallPhase);

    [ObservableProperty]
    public partial string? LaunchProgressCaption { get; private set; }

    private string? FormatPhase(InstallPhaseProgress? phase) => phase?.Remaining is { } remaining
        ? $"{phase.Caption} · {FormatTimeLeft(remaining)}"
        : phase?.Caption;

    [ObservableProperty]
    public partial bool IsInstallLogVisible { get; set; }

    [ObservableProperty]
    public partial bool HasInstallError { get; private set; }

    internal Task ReportInstallIssueAsync(ILauncher launcher, IClipboard? clipboard)
    {
        // Keep local paths and logs out of the URL. The reporter chooses what to share.
        const string prompt = "What were you installing and what happened?\n\n" +
            "Diagnostics (Settings > Copy Diagnostic Info)\n" +
            "Review the copied logs for private information before pasting them here.\n";
        return ExternalLinkLauncher.LaunchAsync(launcher, clipboard,
            $"https://github.com/KSP2Redux/Updater/issues/new?body={Uri.EscapeDataString(prompt)}", _messageBoxService, _log);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLauncherUpdateNeeded))]
    public partial bool InstallationDisabled { get; set; }

    [ObservableProperty]
    public partial bool IsRepairAvailable { get; set; }

    [ObservableProperty]
    public partial bool IsRepairSuggested { get; set; }

    private string? _repairSuggestedExe;
    private readonly List<InstallLogEntry> _pendingLogEntries = [];

    /// <summary>The install log as timestamped lines, for showing each kind of line in its own colour.</summary>
    public ObservableCollection<InstallLogEntry> InstallLogEntries { get; } = [];
    private readonly Lock _installLogLock = new();
    private bool _installLogUpdateQueued;
    private CancellationTokenSource? _cancelCurrentOperation;
    // Cached and resumed patches count as downloaded the moment downloads start, so measuring starts after that jump.
    private static readonly TimeSpan DOWNLOAD_RATE_WARM_UP = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DOWNLOAD_RATE_REFRESH_INTERVAL = TimeSpan.FromSeconds(1);
    private TransferRateMeter _downloadRate = new();
    private readonly Stopwatch _downloadClock = new();
    private TimeSpan? _lastDownloadRateRefresh;

    public bool IsOperationRunning => _cancelCurrentOperation is not null;

    /// <summary>
    /// Whether closing the window now would cut off work on the game's files. A launch stays the current
    /// operation until the game exits, but once the game has started the launcher only waits for it.
    /// </summary>
    public bool BlocksClosing => IsOperationRunning && _gameSession is null;

    private bool _explainingClose;

    /// <summary>Tells the player the window stays open until the running operation ends. Shown once at a time.</summary>
    public async Task ExplainCloseWhileBusyAsync()
    {
        if (_explainingClose) return;
        _explainingClose = true;
        try
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.CloseWhileBusy.Title"],
                _localization["Home.CloseWhileBusy.Message"], ButtonEnum.Ok, Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        finally
        {
            _explainingClose = false;
        }
    }

    /// <summary>
    /// Runs work that changes the game's folders outside an install, such as restoring saves, as the current
    /// operation: the main button is off and no install, launch or second operation can start until it ends.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another operation is already running.</exception>
    public async Task RunBlockingOperationAsync(Func<Task> work)
    {
        if (IsOperationRunning) throw new InvalidOperationException("Another operation is already running.");
        using var operation = new CancellationTokenSource();
        _cancelCurrentOperation = operation;
        MainButtonEnabled = false;
        try
        {
            await work();
        }
        finally
        {
            _cancelCurrentOperation = null;
            UpdateMainButtonState();
        }
    }
    private CancellationTokenSource? _gameSession;
    private bool _stoppingGame;

    private static readonly TimeSpan DirectStartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SlowStartTimeout = TimeSpan.FromSeconds(120);

    public event EventHandler? GameLaunched;
    public event EventHandler? GameExited;
    public event EventHandler? FeedsRefreshed;

    public static Func<object, string> GameVersionGroupKeySelector { get; } =
        item => ReleaseChannels.DisplayName((item as GameVersionViewModel)?.Channel);

    /// <summary>
    /// Construct the home view using installation ownership and localized launcher messages.
    /// </summary>
    /// <param name="ksp2InstallService">The installation selection service.</param>
    /// <param name="launcherConfigService">The launcher configuration.</param>
    /// <param name="releasesFeedService">The release feeds.</param>
    /// <param name="installPlanService">The installation plan executor.</param>
    /// <param name="updateService">The launcher update service.</param>
    /// <param name="operatingSystemService">The host platform service.</param>
    /// <param name="messageBoxService">The confirmation and error dialogs.</param>
    /// <param name="environmentProvider">The process environment.</param>
    /// <param name="fileSystem">The filesystem abstraction.</param>
    /// <param name="log">The English file log.</param>
    /// <param name="wineRuntimeService">The existing Wine adapter.</param>
    /// <param name="gameProcessService">The game lifecycle service.</param>
    /// <param name="installationStateService">The installation ownership and launch leases.</param>
    /// <param name="localization">The localized message source, or the shared service when omitted.</param>
    /// <param name="steamDialogs">The stock folder picker and Steam download dialog.</param>
    public HomeTabViewModel(IKsp2InstallService ksp2InstallService,
        ILauncherConfigService launcherConfigService, IReleasesFeedService releasesFeedService, IInstallPlanService installPlanService, IUpdateService updateService, IOperatingSystemService operatingSystemService, IMessageBoxService messageBoxService, IEnvironmentProvider environmentProvider, IFileSystem fileSystem, ILogService log, IWineRuntimeService wineRuntimeService, IGameProcessService gameProcessService, IInstallationStateService installationStateService, ILocalizationService? localization = null, ISteamDialogService? steamDialogs = null)
    {
        _installationStateService = installationStateService;
        _localization = localization ?? LocalizationService.Default;
        MainButtonTooltip = _localization["Home.Tooltip.Loading"];
        _gameProcessService = gameProcessService;
        _ksp2InstallService = ksp2InstallService;
        _launcherConfigService = launcherConfigService;
        _releasesFeedService = releasesFeedService;
        _installPlanService = installPlanService;
        _updateService = updateService;
        _operatingSystemService = operatingSystemService;
        _wineRuntimeService = wineRuntimeService;
        _messageBoxService = messageBoxService;
        _stockDialogs = steamDialogs;
        _environmentProvider = environmentProvider;
        _fileSystem = fileSystem;
        _log = log;

        RebuildInstallsCollection();
        RebuildVersionsCollection();
        PropertyChanged += ReactToPropertyChanges;

        _ksp2InstallService.InstallsChanged += (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                RebuildInstallsCollection();
                UpdateMainButtonState();
            });
        _ksp2InstallService.ActiveInstallChanged += (_, _) =>
            Dispatcher.UIThread.Post(async () =>
            {
                SyncSelectedInstall();
                await UpdateVersionsList(false);
            });

        // Periodically re-pull the release feeds so newly published versions appear without a restart.
        var feedRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        feedRefreshTimer.Tick += async (_, _) => await RefreshFeedsInBackgroundAsync();
        feedRefreshTimer.Start();

        // The tooltip is computed text that is kept between updates, so it is worded again here.
        _localization.LanguageChanged += (_, _) => UpdateMainButtonState();
    }

    private void RebuildInstallsCollection()
    {
        Installs.Clear();
        foreach (var entry in _ksp2InstallService.Entries)
        {
            Installs.Add(new Ksp2InstallChoiceViewModel(entry));
        }
        IsInstallSwitcherEnabled = Installs.Count > 1;
        SyncSelectedInstall();
    }

    private bool _suppressInstallSelectionChange;
    private bool _appliedLaunchVersionDefault;
    private Guid? _versionsInstallId;

    private void SyncSelectedInstall()
    {
        var activeId = _ksp2InstallService.ActiveEntry?.Id;
        var match = activeId is null ? null : Installs.FirstOrDefault(i => i.Id == activeId);
        if (ReferenceEquals(SelectedInstall, match)) return;
        _suppressInstallSelectionChange = true;
        try { SelectedInstall = match; }
        finally { _suppressInstallSelectionChange = false; }
    }


    [RelayCommand]
    public async Task UpdateVersionsList(bool updateChannels = true)
    {
        if (updateChannels)
            await RefreshManifestsAsync();
        RebuildVersionsCollectionPreservingSelection();
        UpdateMainButtonState();
    }

    internal async Task RefreshManifestsAsync(bool offerMirrorSwitch = true)
    {
        if (_refreshingFeeds) return;
        _refreshingFeeds = true;
        try
        {
            bool failed = false;
            foreach (var feed in _releasesFeedService.Feeds)
            {
                bool succeeded = await feed.UpdateManifest();
                if (!succeeded && offerMirrorSwitch && CanOfferMirrorSwitch(feed.LastUpdateException))
                {
                    // Every public channel shares this choice. Never ask again or switch back in the same refresh.
                    offerMirrorSwitch = false;
                    try
                    {
                        succeeded = await OfferManifestMirrorSwitchAsync(feed);
                    }
                    catch (Exception error)
                    {
                        _log.Error($"Failed to switch mirrors for {feed.Info.Filename}.", error);
                    }
                }
                failed |= !succeeded && !feed.NeedsNewerLauncher;
            }
            FeedRefreshFailed = failed;
            FeedNeedsNewerLauncher = _releasesFeedService.Feeds.Any(feed => feed.NeedsNewerLauncher);
            FeedsRefreshed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _refreshingFeeds = false;
        }
    }

    private async Task<bool> OfferManifestMirrorSwitchAsync(ManifestReleasesFeed feed)
    {
        var source = _launcherConfigService.Config.PatchDownloadSource;
        var alternateSource = source.GetAlternate();
        var result = await _messageBoxService.ShowMessageBoxAsOwnedAsync(
            _localization.Format("Mirror.Manifest.Title", source),
            _localization.Format("Mirror.Manifest.Message", source, alternateSource),
            ButtonEnum.YesNo,
            windowStartupLocation: WindowStartupLocation.CenterOwner);
        if (result != ButtonResult.Yes)
        {
            return false;
        }

        _launcherConfigService.Config.PatchDownloadSource = alternateSource;
        _launcherConfigService.Save();
        return await feed.UpdateManifest();
    }

    private bool _refreshingFeeds;

    [RelayCommand]
    public Task RefreshFeeds() => RefreshFeedsAsync(offerMirrorSwitch: true);

    // Never asks to switch mirrors: when offline, every tick would otherwise stack another question.
    internal Task RefreshFeedsInBackgroundAsync() => RefreshFeedsAsync(offerMirrorSwitch: false);

    private async Task RefreshFeedsAsync(bool offerMirrorSwitch)
    {
        // Leave the versions list and main button alone while an install or update is running,
        // otherwise a background refresh would clobber the Cancel button mid operation.
        if (_cancelCurrentOperation is not null || _refreshingFeeds) return;
        await RefreshManifestsAsync(offerMirrorSwitch);
        RebuildVersionsCollectionPreservingSelection();
        UpdateMainButtonState();
    }

    // RebuildVersionsCollection resets SelectedVersion to a default, which would pull the user's
    // choice out from under them any time the list gets rebuilt - a periodic feed refresh, or an
    // unrelated settings change to the active install (which also fires ActiveInstallChanged).
    // Capture and restore it around the rebuild instead.
    private void RebuildVersionsCollectionPreservingSelection()
    {
        // A selected downgrade belongs to this profile. Startup may show the installed row
        // while the first release list is still loading.
        var previous = _appliedLaunchVersionDefault && _versionsInstallId == _ksp2InstallService.ActiveEntry?.Id
            ? SelectedVersion : null;
        RebuildVersionsCollection();
        if (previous is not null)
        {
            var match = Versions.FirstOrDefault(v =>
                v.Channel == previous.Channel && v.Version.Equals(previous.Version));
            if (match is not null) SelectedVersion = match;
        }
    }

    [RelayCommand]
    public async Task UpdateRedux()
    {
        await RunPatchProcess();
    }

    [RelayCommand]
    public async Task InstallRedux()
    {
        await RunPatchProcess();
    }

    [RelayCommand]
    private Task RepairRedux() => RunPatchProcess(repair: true);

    /// <summary>
    /// Launch the selected game after cancellable owned-file verification.
    /// </summary>
    /// <returns>The startup and game-session tracking task.</returns>
    [RelayCommand]
    public async Task LaunchGame()
    {
        if (_cancelCurrentOperation is not null || _gameSession is not null) return;
        // Re-validate right before using it rather than trusting whatever was cached at the last
        // refresh - the install could have been moved, had its drive ejected, or been deleted in
        // the meantime if the app was left idle.
        _ksp2InstallService.TryLoadKsp2Install();
        if (_ksp2InstallService.Ksp2 is not { IsValid: true })
        {
            UpdateMainButtonState();
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.LaunchFailed.Title"],
                _localization["Home.LaunchFailed.NotDetected"], windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        var activeEntry = _ksp2InstallService.ActiveEntry;
        if (activeEntry is null) return;

        try
        {
            _installationStateService.EnsureLaunchAllowed(_ksp2InstallService.Ksp2.InstallDir!);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FilesInUseException)
        {
            _log.Warn(ex.Message);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync("Couldn't Launch", ex.Message,
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _cancelCurrentOperation = cancellation;
        UpdateMainButtonState();
        try
        {
            // Before the Steam check: a config may still have LaunchThroughSteam set, and Steam on macOS cannot run KSP2.
            if (_operatingSystemService.IsMacOS() && activeEntry.LaunchNatively)
            {
                await LaunchNativeMacApp(_ksp2InstallService.Ksp2, activeEntry.LaunchArguments, cancellation.Token);
                return;
            }

            if (_operatingSystemService.IsMacOS())
            {
                await LaunchThroughWine(_ksp2InstallService.Ksp2, activeEntry.LaunchArguments, cancellation.Token);
                return;
            }

            if (activeEntry.LaunchThroughSteam)
            {
                var appId = activeEntry.SteamAppId;
                if (string.IsNullOrWhiteSpace(appId)) appId = "954850";
                var steamLaunch = new ProcessStartInfo
                {
                    FileName = $"steam://rungameid/{appId}",
                    UseShellExecute = true
                };
                if (!await TryStartGame(steamLaunch, "Failed to launch through Steam.",
                        ex => _localization.Format("Home.LaunchFailed.Steam", ex.UserMessage()), SlowStartTimeout, cancellation.Token)) return;
                return;
            }

            var directLaunch = new ProcessStartInfo
            {
                FileName = _ksp2InstallService.Ksp2.ExePath,
                WorkingDirectory = _ksp2InstallService.Ksp2.InstallDir
            };
            if (!string.IsNullOrWhiteSpace(activeEntry.LaunchArguments))
            {
                directLaunch.Arguments = activeEntry.LaunchArguments;
            }
            if (!await TryStartGame(directLaunch, "Failed to launch KSP2.",
                    ex => _localization.Format("Home.LaunchFailed.Direct", ex.UserMessage()), DirectStartTimeout, cancellation.Token)) return;
        }
        finally
        {
            _cancelCurrentOperation = null;
            UpdateMainButtonState();
        }
    }

    private async Task<IDisposable?> AcquireLaunchLeaseAsync(string root, CancellationToken cancellationToken)
    {
        bool finished = false;
        try
        {
            return await Task.Run(() =>
            {
                using var clock = InstallProgressLocalization.CreateClock(line => _log.Info(line.English), Report, _localization);
                using var scope = clock.Enter();
                return _installationStateService.AcquireLaunchLease(root, cancellationToken);
            }, cancellationToken);
        }
        finally
        {
            finished = true;
            LaunchProgressCaption = null;
        }

        void Report(InstallPhaseProgress phase)
        {
            // The clock's idle caption describes installation. Only show actual verification work.
            if (phase.Total is not > 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!finished) LaunchProgressCaption = FormatPhase(phase);
            });
        }
    }

    private async Task<bool> TryStartGame(ProcessStartInfo startInfo, string failureLog, Func<Exception, string> failureMessage,
        TimeSpan startTimeout, CancellationToken cancellationToken)
    {
        var install = _ksp2InstallService.Ksp2!;
        try
        {
            string root = install.InstallDir;
            if (!_operatingSystemService.IsMacOS())
                _ksp2InstallService.ApplyActiveInstallBootConfig();
            using IDisposable? lease = await AcquireLaunchLeaseAsync(root, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_repairSuggestedExe == install.ExePath)
                _repairSuggestedExe = null;
            if (_operatingSystemService.IsMacOS())
            {
                using var player = _gameProcessService.StartTracked(startInfo)
                    ?? throw new InvalidOperationException("The native game launch returned no process handle.");
                await TrackRunningGame(startTimeout, root, lease, player);
            }
            else
            {
                _gameProcessService.Start(startInfo);
                await TrackRunningGame(startTimeout, root, lease);
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _log.Error(failureLog, ex);
            string message = failureMessage(ex);
            if (FullSourceInstallationService.IsManagedFileMismatch(ex))
            {
                _repairSuggestedExe = install.ExePath;
                if (CanRepair(install))
                    message += $"{_environmentProvider.NewLine}{_environmentProvider.NewLine}{_localization["Home.Repair.FilesChanged"]}";
            }
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.LaunchFailed.Title"], message,
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return false;
        }
    }

    private async Task TrackRunningGame(TimeSpan startTimeout, string root, IDisposable? launchLease, Process? nativePlayer = null)
    {
        _gameSession = new CancellationTokenSource();
        var token = _gameSession.Token;
        var appeared = false;
        UpdateMainButtonState();
        try
        {
            bool started;
            int? earlyExit = null;
            if (nativePlayer is not null)
                (started, earlyExit) = await GameProcessService.WaitForNativeMacStartAsync(
                    _gameProcessService, nativePlayer, root, startTimeout, token);
            else
                started = launchLease is null
                    ? await _gameProcessService.WaitForStartAsync(startTimeout, token)
                    : await _gameProcessService.WaitForStartAsync(root, startTimeout, token);
            launchLease?.Dispose();
            if (earlyExit is { } code)
            {
                if (code != 0 && !_stoppingGame)
                {
                    _log.Error($"KSP2.app exited during startup with code {code}.");
                    await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.LaunchFailed.Title"],
                        _localization.Format("Home.LaunchFailed.NativeExit", code), icon: Icon.Error,
                        windowStartupLocation: WindowStartupLocation.CenterOwner);
                }
                return;
            }
            if (started)
            {
                appeared = true;
                GameLaunched?.Invoke(this, EventArgs.Empty);
                await _gameProcessService.WaitForExitAsync(token);
            }
            else
            {
                _log.Warn($"KSP2 did not appear within {startTimeout.TotalSeconds:0} seconds of launching.");
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            launchLease?.Dispose();
            _gameSession.Dispose();
            _gameSession = null;
            _stoppingGame = false;
            UpdateMainButtonState();
            if (appeared) GameExited?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task StopGame()
    {
        if (_stoppingGame || _gameSession is null) return;

        var answer = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.StopGame.Title"],
            _localization["Home.StopGame.Message"], ButtonEnum.YesNo, Icon.Warning,
            windowStartupLocation: WindowStartupLocation.CenterOwner);
        if (answer != ButtonResult.Yes || _gameSession is null) return;

        _stoppingGame = true;
        UpdateMainButtonState();
        try
        {
            await _gameProcessService.StopAsync();
            _gameSession?.Cancel();
        }
        catch (Exception ex)
        {
            _log.Error("Failed to stop KSP2.", ex);
            _stoppingGame = false;
            UpdateMainButtonState();
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.StopFailed.Title"],
                _localization.Format("Home.StopFailed.Message", ex.UserMessage()), icon: Icon.Error,
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    private async Task LaunchNativeMacApp(Ksp2Install ksp2, string? launchArguments, CancellationToken cancellationToken)
    {
        if (!_operatingSystemService.IsNativeMacOS() || ksp2.FindNativeMacExecutable() is not { } executable)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.LaunchFailed.Title"],
                _localization["Home.LaunchFailed.NoNativeApp"], windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        var nativeLaunch = new ProcessStartInfo { FileName = executable, WorkingDirectory = ksp2.InstallDir };
        if (!string.IsNullOrWhiteSpace(launchArguments))
            nativeLaunch.Arguments = launchArguments;
        await TryStartGame(nativeLaunch, "Failed to launch the native macOS app.",
            ex => _localization.Format("Home.LaunchFailed.Direct", ex.UserMessage()), DirectStartTimeout, cancellationToken);
    }

    private async Task LaunchThroughWine(Ksp2Install ksp2, string? launchArguments, CancellationToken cancellationToken)
    {
        if (_wineRuntimeService.Detect() is not { } runtime)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.LaunchFailed.Title"],
                _localization["Home.LaunchFailed.NoRuntime"],
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        if (!_wineRuntimeService.IsRosettaInstalled())
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.Rosetta.Title"], WineRuntimeService.RosettaMissingMessage,
                icon: Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        try
        {
            await _wineRuntimeService.PrepareAsync(runtime, line => AppendToInstallLog(line.Localized), cancellationToken);

            var startInfo = _wineRuntimeService.CreateLaunchInfo(runtime, ksp2.ExePath, ksp2.InstallDir!, launchArguments);
            _ksp2InstallService.ApplyActiveInstallBootConfig();
            using IDisposable? lease = await AcquireLaunchLeaseAsync(ksp2.InstallDir!, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _log.Info($"Launching KSP2 through {runtime.DisplayName} ({runtime.WineBinary}).");
            _gameProcessService.Start(startInfo);
            await TrackRunningGame(SlowStartTimeout, ksp2.InstallDir!, lease);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to launch KSP2 through {runtime.DisplayName}.", ex);
            UpdateMainButtonState();
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.LaunchFailed.Title"],
                _localization.Format("Home.LaunchFailed.Wine", runtime.DisplayName, ex.UserMessage()),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

    }

    [RelayCommand]
    public void CancelCurrentMainButtonAction()
    {
        if (_gameSession is not null)
        {
            _ = StopGame();
            return;
        }
        _cancelCurrentOperation?.Cancel();
    }

    private void ReactToPropertyChanges(object? sender, PropertyChangedEventArgs? e)
    {
        if (e?.PropertyName == nameof(SelectedVersion))
        {
            UpdateMainButtonState();
        }
        else if (e?.PropertyName == nameof(SelectedInstall))
        {
            if (_suppressInstallSelectionChange) return;
            if (SelectedInstall is { } choice)
            {
                _ksp2InstallService.SetActiveInstall(choice.Id);
            }
        }
    }

    
    public void RefreshMainButtonState() => UpdateMainButtonState();

    private void UpdateMainButtonState()
    {
        if (_gameSession is not null)
        {
            IsRepairAvailable = false;
            IsRepairSuggested = false;
            MainButtonShown = MainButtonState.Cancel;
            MainButtonEnabled = !_stoppingGame;
            MainButtonTooltip = _localization[_stoppingGame ? "Home.Tooltip.Stopping" : "Home.Tooltip.Stop"];
            return;
        }

        if (_cancelCurrentOperation is not null)
        {
            IsRepairAvailable = false;
            IsRepairSuggested = false;
            MainButtonShown = MainButtonState.Cancel;
            MainButtonEnabled = true;
            MainButtonTooltip = null;
            return;
        }

        _ksp2InstallService.TryLoadKsp2Install();
        var ksp2 = _ksp2InstallService.Ksp2;
        HasNativeMacApp = _operatingSystemService.IsNativeMacOS() && ksp2?.FindNativeMacExecutable() is not null;
        IsRepairAvailable = CanRepair(ksp2);
        IsRepairSuggested = IsRepairAvailable && ksp2 is not null &&
            (!ksp2.IsValid || _repairSuggestedExe == ksp2.ExePath);
        if (ksp2 is null || !ksp2.IsValid)
        {
            MainButtonEnabled = false;
            MainButtonShown = MainButtonState.Launch;
            MainButtonTooltip = ksp2?.InterruptedLegacyRestoreRoot is not null
                ? _localization["Home.Tooltip.InterruptedRestore"] : _localization["Home.Tooltip.NotDetected"];
            return;
        }

        // IsValid only confirms the exe exists - it says nothing about whether we could actually
        // read its version. Falling through without this check let Install/Update stay enabled with
        // an unknown "from" version, which crashed or hung once clicked (see issue #26).
        if (ksp2.GameVersion is null)
        {
            MainButtonEnabled = false;
            MainButtonShown = MainButtonState.Launch;
            MainButtonTooltip = _localization["Home.Tooltip.VersionUnknown"];
            return;
        }

        var selectedVersion = SelectedVersion;
        if (selectedVersion is null)
        {
            MainButtonEnabled = false;
            MainButtonShown = MainButtonState.Install;
            MainButtonTooltip = _localization["Home.Tooltip.SelectVersion"];
            return;
        }

        if (selectedVersion.Channel == "installed" || IsInstalledSelection(ksp2, selectedVersion))
        {
            MainButtonShown = MainButtonState.Launch;
            MainButtonTooltip = LaunchBlockedReason();
            MainButtonEnabled = MainButtonTooltip is null;
        }
        else
        {
            MainButtonEnabled = !InstallationDisabled;
            MainButtonShown = ksp2.Distribution != Distribution.Redux ? MainButtonState.Install
                : ksp2.IsDowngrade(selectedVersion.Version) ? MainButtonState.Downgrade : MainButtonState.Update;
            MainButtonTooltip = InstallationDisabled ? _localization["Home.Tooltip.LauncherUpdate"] : null;
        }
    }

    private string? LaunchBlockedReason()
    {
        var entry = _ksp2InstallService.ActiveEntry;
        if (_operatingSystemService.IsMacOS())
        {
            if (entry?.LaunchNatively == true)
                return HasNativeMacApp ? null : _localization["Home.LaunchFailed.NoNativeApp"];
            return _wineRuntimeService.Detect() is null ? _localization["Home.Tooltip.NoRuntime"] : null;
        }
        return _operatingSystemService.IsLinux() && entry?.LaunchThroughSteam != true
            ? _localization["Home.Tooltip.LinuxSteam"] : null;
    }

    private bool IsInstalledSelection(Ksp2Install install, GameVersionViewModel selection)
    {
        InstallPlan? plan = _releasesFeedService.ReleasesFeed.TryGetValue(selection.Channel, out var feed)
            ? feed.GetFullSourcePlan(selection.Version) : null;
        return install.IsInstalledVersion(selection.Version, plan);
    }

    private bool CanRepair(Ksp2Install? install) => install?.ManagedRelease is not null && !InstallationDisabled &&
        (_operatingSystemService.IsWindows() || _operatingSystemService.IsNativeUnix());

    private void RebuildVersionsCollection()
    {
        // We want to do this for the moment, we could fix this logic later at some point
        _ksp2InstallService.TryLoadKsp2Install();
        
        Versions.Clear();
        
        GameVersionViewModel? currentVersion = null;
        if (_ksp2InstallService.Ksp2 is { GameVersion: { } installedVersion } install)
        {
            // Promoted builds can still embed the beta channel. Published metadata
            // supplies the current channel and label, with stable taking precedence.
            var publishedVersion = install.ManagedRelease is not null ? null : _releasesFeedService.ReleasesFeed.Values
                .SelectMany(feed => feed.GetAllVersions())
                .Where(version => install.IsInstalledVersion(version))
                .OrderByDescending(version => version.Channel == ReleaseChannels.STABLE)
                .FirstOrDefault();
            // With no usable publication history, an embedded beta tag cannot distinguish a
            // snapshot from a promoted Stable release. Keep the installed identity intact.
            bool uncertain = install.ManagedRelease is null && publishedVersion is null &&
                installedVersion.Channel == ReleaseChannels.SNAPSHOT &&
                (FeedRefreshFailed || FeedNeedsNewerLauncher || _releasesFeedService.Feeds.Count == 0);
            currentVersion = new GameVersionViewModel(publishedVersion ?? installedVersion, showChannel: !uncertain)
            {
                Channel = "installed"
            };
            Versions.Add(currentVersion);
        }
        
        
        _versionsInstallId = _ksp2InstallService.ActiveEntry?.Id;
        var activeChannel = _ksp2InstallService.ActiveEntry?.ReleaseChannel;
        if (string.IsNullOrEmpty(activeChannel)
            || !_releasesFeedService.ReleasesFeed.TryGetValue(activeChannel, out var value))
        {
            SelectedVersion = currentVersion;
            return;
        }
        // Select the correct version with the release view
        foreach (var releaseView in value.GetAllVersions().Select(gv => new GameVersionViewModel(gv)))
        {
            if (Versions.All(x => !(x.Version.Equals(releaseView.Version) && x.Channel.Equals(releaseView.Channel))))
            {
                Versions.Add(releaseView);
            }
        }

        GameVersionViewModel? defaultVersion = currentVersion;
        if (!_appliedLaunchVersionDefault)
        {
            _appliedLaunchVersionDefault = true;
            var latest = value.GetLatestVersion();
            var latestPlan = latest is null ? null : value.GetFullSourcePlan(latest);
            if (latest is not null && (_ksp2InstallService.Ksp2 is not { } active ||
                (!active.IsInstalledVersion(latest, latestPlan) && !active.RequiresExplicitSelection(latest, latestPlan))))
            {
                defaultVersion = Versions.FirstOrDefault(v =>
                    v.Channel == activeChannel && v.Version.Equals(latest)) ?? currentVersion;
            }
        }
        SelectedVersion = defaultVersion;
    }

    private async Task RunPatchProcess(bool repair = false)
    {
        if (_cancelCurrentOperation is not null || _gameSession is not null || InstallationDisabled)
            return;

        _ksp2InstallService.TryLoadKsp2Install();
        var ksp2 = _ksp2InstallService.Ksp2;
        var selectedVersion = SelectedVersion;
        if (ksp2 is null || await BlockIfLauncherInsideInstallDir(ksp2.InstallDir) || (!repair && selectedVersion is null))
            return;
        InstallPlan? repairPlan = null;
        if (repair)
        {
            if (!CanRepair(ksp2) || ksp2.ManagedRelease is not { } installed)
                return;
            if (_releasesFeedService.ReleasesFeed.TryGetValue(installed.Channel, out var feed))
                repairPlan = feed.GetFullSourcePlan(ksp2.GameVersion!, repair: true);
            if (repairPlan?.MatchesInstalledRelease(installed) != true)
            {
                await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Install.Repair.Button"],
                    _localization.Format("Home.Repair.ReleaseUnavailable", installed.Version, ReleaseChannels.DisplayName(installed.Channel)),
                    ButtonEnum.Ok, windowStartupLocation: WindowStartupLocation.CenterOwner);
                return;
            }
        }

        if (!repair && ksp2.GameVersion is null)
        {
            Log(_localization.Message("Home.Log.VersionUnknown"));
            return;
        }

        if (!repair && ksp2.IsDowngrade(selectedVersion!.Version))
        {
            var displayed = Versions.FirstOrDefault(item => item.Channel == "installed")?.Version;
            var current = displayed is not null && ksp2.IsInstalledVersion(displayed) ? displayed : ksp2.GameVersion;
            var answer = await _messageBoxService.ShowMessageBoxAsOwnedAsync(
                _localization["Home.Downgrade.Title"],
                _localization.Format("Home.Downgrade.Message", current, selectedVersion.Version),
                ButtonEnum.YesNo, Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
            if (answer != ButtonResult.Yes) return;
        }

        ResetProgress();

        // Set up process cancellation trigger.
        _cancelCurrentOperation = new CancellationTokenSource();
        UpdateMainButtonState();

        Log(_localization.Message("Home.Log.CreatingPlan"));

        try
        {
            while (true)
            {
                var plan = repairPlan ?? _releasesFeedService.ReleasesFeed[selectedVersion!.Channel]
                    .GetPatchListToVersion(ksp2.GameVersion!, selectedVersion.Version, ksp2.HasManagedCatalog);
                if (plan.Steps.Count == 0 && !plan.IsFullSource)
                {
                    LogError(_localization.Message("Home.Log.NoRoute", selectedVersion?.Version));
                    LogOutcome(_localization.Message("Home.Log.NothingChanged"), InstallLogKind.Notice);
                    return;
                }
                try
                {
                    await RunPlanOnInstall(plan, ksp2.InstallDir);
                    break;
                }
                catch (Exception e) when (CanOfferMirrorSwitch(e))
                {
                    var failedSource = _launcherConfigService.Config.PatchDownloadSource;
                    var alternateSource = failedSource.GetAlternate();
                    var result = await _messageBoxService.ShowMessageBoxAsOwnedAsync(
                        _localization.Format("Mirror.Download.Title", failedSource),
                        _localization.Format("Mirror.Download.Message", failedSource, alternateSource),
                        ButtonEnum.YesNo,
                        windowStartupLocation: WindowStartupLocation.CenterOwner);
                    if (result != ButtonResult.Yes)
                    {
                        throw;
                    }

                    _cancelCurrentOperation.Cancel();
                    _cancelCurrentOperation.Dispose();
                    _cancelCurrentOperation = new CancellationTokenSource();
                    _launcherConfigService.Config.PatchDownloadSource = alternateSource;
                    _launcherConfigService.Save();
                    Log(_localization.Message("Home.Log.Retrying", alternateSource));
                }
            }
            if (_repairSuggestedExe == ksp2.ExePath)
                _repairSuggestedExe = null;
            RecordInstalledVersion();
            LogOutcome(_localization.Message("Home.Log.Installed"), InstallLogKind.Success);
        }
        catch (OperationCanceledException)
        {
            LogOutcome(_localization.Message("Home.Log.Cancelled"), InstallLogKind.Notice);
        }
        catch (InsufficientDiskSpaceException e)
        {
            await ShowNotEnoughDiskSpace(e);
        }
        catch (FilesInUseException e)
        {
            await ShowFilesInUse(e);
        }
        catch (InstallFailedException e)
        {
            LogError(e.ToLogMessage(), e);
        }
        catch (Exception e)
        {
            LogError(_localization.Message("Home.Log.UpdateError", e.ToLogMessage()), e);
            if (FullSourceInstallationService.IsManagedFileMismatch(e))
            {
                _repairSuggestedExe = ksp2.ExePath;
                if (CanRepair(ksp2))
                    LogOutcome(_localization.Message("Home.Repair.FilesChanged"), InstallLogKind.Notice);
            }
            else
                LogRecoveryAdvice(e);
        }
        finally
        {
            _cancelCurrentOperation = null;
            await FlushPendingLogWrites();
            IsProgressVisible = false;
            _ksp2InstallService.TryLoadKsp2Install();
            await UpdateVersionsList();
        }
    }

    private void RecordInstalledVersion()
    {
        _ksp2InstallService.TryLoadKsp2Install();
        _ksp2InstallService.UpdateLastInstalledVersion(_ksp2InstallService.Ksp2?.GameVersion);
    }

    private static PatchDownloadException? FindPatchDownloadException(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PatchDownloadException downloadException)
            {
                return downloadException;
            }
        }
        return null;
    }

    private bool CanOfferMirrorSwitch(Exception? exception) =>
        FindPatchDownloadException(exception) is { CanSwitchSource: true } downloadFailure &&
        downloadFailure.DownloadSource == _launcherConfigService.Config.PatchDownloadSource;

    public async Task InstallFromPatchFile(string path)
    {
        if (IsOperationRunning || _gameSession is not null) return;
        _ksp2InstallService.TryLoadKsp2Install();
        if (_ksp2InstallService.Ksp2 is { } target && await BlockIfLauncherInsideInstallDir(target.InstallDir))
        {
            return;
        }

        ResetProgress();
        
        var plan = new InstallPlan();
        plan.ApplyPatchFile(path);
        plan.Prepatch();
        plan.RevertToStock();
        
        _ksp2InstallService.TryLoadKsp2Install();
        var ksp2 = _ksp2InstallService.Ksp2;
        if (ksp2 is not { IsValid: true })
        {
            IsProgressVisible = false;
            if (ksp2?.InterruptedLegacyRestoreRoot is not null)
                await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                    _localization["Home.Tooltip.InterruptedRestore"], windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        
        _cancelCurrentOperation = new CancellationTokenSource();
        UpdateMainButtonState();
        
        try
        {
            await RunPlanOnInstall(plan, ksp2.InstallDir);
            RecordInstalledVersion();
            LogOutcome(_localization.Message("Home.Log.Installed"), InstallLogKind.Success);
        }
        catch (OperationCanceledException)
        {
            LogOutcome(_localization.Message("Home.Log.Cancelled"), InstallLogKind.Notice);
        }
        catch (InsufficientDiskSpaceException e)
        {
            await ShowNotEnoughDiskSpace(e);
        }
        catch (FilesInUseException e)
        {
            await ShowFilesInUse(e);
        }
        catch (InstallFailedException e)
        {
            LogError(e.ToLogMessage(), e);
        }
        catch (Exception e)
        {
            LogError(_localization.Message("Home.Log.UpdateError", e.ToLogMessage()), e);
            LogRecoveryAdvice(e);
        }
        finally
        {
            _cancelCurrentOperation = null;
            await FlushPendingLogWrites();
            IsProgressVisible = false;
            _ksp2InstallService.TryLoadKsp2Install();
            await UpdateVersionsList();
        }
    }

    // Runs the same uninstall plan as the command line. The plan undoes the bundle conversion before it restores
    // the stock files, because the restore deletes the conversion journal and the converted bundles in
    // StreamingAssets would stay converted, which draws the main menu magenta.
    /// <summary>
    /// Restore stock through the installation plan and refresh the selected installation.
    /// </summary>
    /// <returns>A task that completes after restoration and launcher state refresh.</returns>
    public async Task UninstallRedux()
    {
        if (IsOperationRunning || _gameSession is not null) return;
        _ksp2InstallService.TryLoadKsp2Install();
        if (_ksp2InstallService.Ksp2 is not { } ksp2)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization["Settings.UninstallRedux.NoInstall"], windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        string? interrupted = ksp2.InterruptedLegacyRestoreRoot;
        string root = interrupted ?? ksp2.InstallDir;
        var active = _ksp2InstallService.ActiveEntry;
        if (string.IsNullOrWhiteSpace(root) || (interrupted is not null && active?.ExePath != ksp2.ExePath))
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization["Install.LegacyRestore.Unsafe"], windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        if (await BlockIfLauncherInsideInstallDir(root))
        {
            return;
        }

        ResetProgress();

        _cancelCurrentOperation = new CancellationTokenSource();
        UpdateMainButtonState();

        var plan = new InstallPlan();
        plan.Uninstall(interruptedInstallationId: interrupted is null ? null : active!.Id);

        var uninstalled = false;
        try
        {
            await RunPlanOnInstall(plan, root);
            LogOutcome(_localization.Message("Settings.UninstallRedux.Done"), InstallLogKind.Success);
            uninstalled = true;
        }
        catch (OperationCanceledException)
        {
            LogOutcome(_localization.Message("Home.Log.Cancelled"), InstallLogKind.Notice);
        }
        catch (FilesInUseException e)
        {
            await ShowFilesInUse(e);
        }
        catch (Exception e)
        {
            LogError(e.ToLogMessage(), e);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.UninstallRedux.Failed", e.UserMessage()),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        finally
        {
            _cancelCurrentOperation = null;
            await FlushPendingLogWrites();
            IsProgressVisible = false;
            _ksp2InstallService.TryLoadKsp2Install();
            await UpdateVersionsList();
        }

        if (uninstalled) _messageBoxService.ShowSnackbar(_localization["Settings.UninstallRedux.Done"]);
    }

    // Certain install plans replace or delete the launcher's own files. If the launcher is running
    // from inside the KSP2 install folder those files are locked (Windows) or would be pulled out
    // from under the running process, so the install fails partway. Warn and refuse rather than let
    // it break. This is a hard block - there's no safe "proceed anyway".
    private async Task<bool> BlockIfLauncherInsideInstallDir(string installDir)
    {
        if (!IsLauncherInsideInstallDir(installDir)) return false;

        _log.Warn($"Refusing to install: launcher is running from inside the install directory \"{installDir}\".");
        await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.CantInstallHere.Title"],
            _localization["Home.CantInstallHere.Message"],
            ButtonEnum.Ok, windowStartupLocation: WindowStartupLocation.CenterOwner);
        return true;
    }

    private async Task ShowNotEnoughDiskSpace(InsufficientDiskSpaceException e)
    {
        LogError(e.ToLogMessage(), e);
        LogOutcome(_localization.Message("Home.Log.NothingChanged"), InstallLogKind.Notice);
        await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.DiskSpace.Title"],
            _localization.Format("Home.DiskSpace.Message", e.UserMessage(), e.Path),
            ButtonEnum.Ok, Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
    }

    private async Task ShowFilesInUse(FilesInUseException e)
    {
        LogError(e.ToLogMessage(), e);
        await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.FilesInUse.Title"], e.UserMessage(),
            ButtonEnum.Ok, Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
    }

    private bool IsLauncherInsideInstallDir(string installDir)
    {
        var launcherPath = _environmentProvider.ProcessPath;
        if (string.IsNullOrEmpty(launcherPath) || string.IsNullOrEmpty(installDir)) return false;

        var launcherDir = _fileSystem.Path.GetDirectoryName(_fileSystem.Path.GetFullPath(launcherPath));
        if (string.IsNullOrEmpty(launcherDir)) return false;

        var comparison = _operatingSystemService.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var installFull = TrimTrailingSeparators(_fileSystem.Path.GetFullPath(installDir));
        var launcherFull = TrimTrailingSeparators(launcherDir);

        return launcherFull.Equals(installFull, comparison)
            || launcherFull.StartsWith(installFull + _fileSystem.Path.DirectorySeparatorChar, comparison);
    }

    private string TrimTrailingSeparators(string path) =>
        path.TrimEnd(_fileSystem.Path.DirectorySeparatorChar, _fileSystem.Path.AltDirectorySeparatorChar);

    private async Task<string> PickStockSourceAsync(ISteamDialogService dialogs, InvalidDataException failure,
        string install, CancellationToken ct)
    {
        string? folderOnlyMessage = failure.Data["StockFolderOnly"] is true ? failure.UserMessage() : null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var choice = await _messageBoxService.ShowStockSourceChoiceAsOwnedAsync(folderOnlyMessage);
            if (choice != ButtonResult.Yes && (choice != ButtonResult.No || folderOnlyMessage is not null))
                throw new OperationCanceledException();
            ct.ThrowIfCancellationRequested();
            var folder = await dialogs.PickStockSourceAsync(choice == ButtonResult.No);
            if (folder is null) throw new OperationCanceledException();
            ct.ThrowIfCancellationRequested();
            if (FullSourcePreparationService.ResolveStockSourceFolder(_fileSystem, folder, install) is { } source)
                return source;
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Install.StockSource.Title"],
                _localization["Install.StockSource.InvalidFolder"], windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    private async Task<bool> ConfirmConversionAsync(string version, InstallPlan.OmniConversion estimate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string gameSpace = DiskCapacity.Format(estimate.InstallBytes);
        string space = estimate.CacheBytes > 0
            ? _localization.Format("Install.FirstConversion.SeparateCache", gameSpace, DiskCapacity.Format(estimate.CacheBytes))
            : _localization.Format("Install.FirstConversion.Space", gameSpace);
        string recovery = estimate.KeepStockBackup
            ? _localization["Install.FirstConversion.WithBackup"]
            : _localization["Install.FirstConversion.WithoutBackup"] + "\n\n" +
              _localization.Format("Install.FirstConversion.EnableBackup", _localization["Settings.StockBackup.Label"]);
        var answer = await _messageBoxService.ShowMessageBoxAsOwnedAsync(
            _localization["Install.FirstConversion.Title"],
            _localization.Format("Install.FirstConversion.Message", version, space, recovery),
            ButtonEnum.YesNo, Icon.Question, windowStartupLocation: WindowStartupLocation.CenterOwner);
        return answer == ButtonResult.Yes;
    }

    private async Task RunPlanOnInstall(InstallPlan plan, string installDir)
    {
        var entryId = _ksp2InstallService.TargetEntry?.Id;
        var from = _ksp2InstallService.Ksp2?.DiagnosticType ?? "unknown";
        var target = plan.IsFullSource ? $"Omni {plan.FullSourceVersion} ({plan.FullSourceChannel})"
            : plan.TargetVersion is { } versionTarget ? $"legacy {versionTarget}"
            : plan.Patches ? "local patch" : "stock";
        string attempt = plan.IsFullSourceRepair ? $"repair {target}" : $"{from} to {target}";
        LastInstallAttempt = (entryId, attempt);
        UpdateStepsProgress(0, plan.Steps.Count);
        _installPlanService.Describe(plan, Log);

        var operation = _cancelCurrentOperation!;
        Ksp2InstallEntry? sourceProfile = null;
        bool finished = false;
        if (plan.IsFullSource || plan.RestoreManagedStock)
            InstallPhase = new("");
        if (plan.FullSourceVersion is { } version && !plan.IsFullSourceRepair)
            plan.ConfirmConversionAsync = estimate => Dispatcher.UIThread.InvokeAsync(
                () => ConfirmConversionAsync(version, estimate, operation.Token));
        try
        {
            while (true)
            {
                try
                {
                    await Task.Run(() => _installPlanService.ApplyToFolder(plan, installDir, Log,
                        UpdateDownloadProgress, UpdateStepsProgress, operation.Token, Report), operation.Token);
                    break;
                }
                catch (InvalidDataException e) when (e.Data["MissingStockSource"] is Guid && _stockDialogs is not null)
                {
                    var id = (Guid)e.Data["MissingStockSource"]!;
                    sourceProfile = _ksp2InstallService.Entries.Single(entry => entry.Id == id);
                    sourceProfile.PendingStockSourceFolder = await PickStockSourceAsync(_stockDialogs, e, installDir, operation.Token);
                }
            }
            if (sourceProfile is not null)
            {
                sourceProfile.StockSourceFolder = sourceProfile.PendingStockSourceFolder;
                _launcherConfigService.Save();
            }
        }
        finally
        {
            if (plan.UpdateRoute is { } route)
                LastInstallAttempt = (entryId, $"{attempt}, route={route}");
            plan.ConfirmConversionAsync = null;
            if (sourceProfile is not null) sourceProfile.PendingStockSourceFolder = null;
            finished = true;
            InstallPhase = null;
        }

        void Report(InstallPhaseProgress phase)
        {
            Dispatcher.UIThread.Post(() =>
            {
                // Cleanup can keep the old plan's clock alive after another operation starts.
                if (!finished && ReferenceEquals(_cancelCurrentOperation, operation))
                    InstallPhase = phase;
            });
        }

        void UpdateStepsProgress(int current, int max)
        {
            Dispatcher.UIThread.Post(() =>
            {
                InstallProgressSteps = current;
                InstallProgressTotalSteps = max;
            });
        }

        void UpdateDownloadProgress(long value, long max)
        {
            Dispatcher.UIThread.Post(() =>
            {
                DownloadProgressMb = value / 1024f / 1024f;
                DownloadProgressTotalMb = max / 1024f / 1024f;
                UpdateDownloadRate(value, max);
            });
        }
    }

    private void ResetProgress()
    {
        ResetInstallLog();
        IsInstallLogVisible = true;
        IsProgressVisible = true;
        DownloadProgressMb = 0;
        DownloadProgressTotalMb = 0;
        InstallProgressSteps = 0;
        InstallProgressTotalSteps = 1;
        DownloadRateText = null;
        _downloadRate = new TransferRateMeter();
        _downloadClock.Reset();
        _lastDownloadRateRefresh = null;
    }

    internal void UpdateDownloadRate(long downloaded, long total)
    {
        if (total <= 0 || downloaded >= total)
        {
            DownloadRateText = null;
            return;
        }

        if (!_downloadClock.IsRunning) _downloadClock.Start();
        var now = _downloadClock.Elapsed;
        if (now < DOWNLOAD_RATE_WARM_UP) return;

        _downloadRate.Sample(downloaded, now);
        if (_lastDownloadRateRefresh is { } last && now - last < DOWNLOAD_RATE_REFRESH_INTERVAL) return;
        if (_downloadRate.BytesPerSecond is not { } rate || rate < 1) return;

        _lastDownloadRateRefresh = now;
        var remaining = TimeSpan.FromSeconds((total - downloaded) / rate);
        DownloadRateText = _localization.Format("Home.Progress.Rate",
            SteamDownloadViewModel.FormatBytes((long)rate), FormatTimeLeft(remaining));
    }

    private string FormatTimeLeft(TimeSpan remaining) => remaining.TotalMinutes switch
    {
        < 1 => _localization.Format("Home.Progress.TimeLeft.Seconds", Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))),
        < 60 => _localization.Format("Home.Progress.TimeLeft.Minutes", (int)Math.Ceiling(remaining.TotalMinutes)),
        _ => _localization.Format("Home.Progress.TimeLeft.Hours", (int)remaining.TotalHours, remaining.Minutes),
    };

    // The log file always gets English, and the install log on screen the user's language.
    internal void Log(LogMessage message)
    {
        _log.Info(message.English);
        AppendToInstallLog(message.Localized);
    }

    // Real install/patch failures used to go through Log(), which always writes at Info - grepping a
    // user's log file for "ERROR" to find out what went wrong turned up nothing, since the failure and
    // its stack trace were filed alongside routine progress lines.
    internal void LogError(LogMessage message, Exception? exception = null)
    {
        _log.Error(message.English, exception);
        AppendToInstallLog(message.Localized, InstallLogKind.Error);
    }

    private void LogRecoveryAdvice(Exception failure)
    {
        if (FullSourceInstallationService.HasRecoveryGuidance(failure))
            return;
        if (FullSourcePreparationService.FailureGuidance(failure) is { } advice)
            LogOutcome(advice, InstallLogKind.Notice);
        else
            LogOutcome(_localization.Message("Home.Log.InvalidState"), InstallLogKind.Error);
    }

    // The line that says how an operation ended, so the log can show it as the result.
    internal void LogOutcome(LogMessage message, InstallLogKind kind)
    {
        if (kind == InstallLogKind.Error) _log.Error(message.English);
        else _log.Info(message.English);
        AppendToInstallLog(message.Localized, kind);
    }

    private void AppendToInstallLog(string message, InstallLogKind kind = InstallLogKind.Info)
    {
        bool queueUpdate;
        lock (_installLogLock)
        {
            _pendingLogEntries.Add(new InstallLogEntry(DateTime.Now, message, kind));
            queueUpdate = !_installLogUpdateQueued;
            if (queueUpdate) _installLogUpdateQueued = true;
        }
        if (queueUpdate)
        {
            Dispatcher.UIThread.Post(FlushInstallLogToUi, DispatcherPriority.Background);
        }
    }

    private void FlushInstallLogToUi()
    {
        InstallLogEntry[] entries;
        lock (_installLogLock)
        {
            entries = [.. _pendingLogEntries];
            _pendingLogEntries.Clear();
            _installLogUpdateQueued = false;
        }
        foreach (var entry in entries)
        {
            InstallLogEntries.Add(entry);
            if (entry.IsError)
                HasInstallError = true;
        }
    }

    private Task FlushPendingLogWrites() =>
        Dispatcher.UIThread.InvokeAsync(FlushInstallLogToUi, DispatcherPriority.Background).GetTask();

    private void ResetInstallLog()
    {
        lock (_installLogLock)
        {
            _pendingLogEntries.Clear();
            _installLogUpdateQueued = false;
        }
        InstallLogEntries.Clear();
        HasInstallError = false;
    }
    
    public void DisableInstallation()
    {
        InstallationDisabled = true;
        UpdateMainButtonState();
    }

    public async Task UpdateLauncher()
    {
        try
        {
            // The check offers nothing when GitHub cannot be reached or has no newer release yet.
            if (await _updateService.CheckAndPerformUpdateAsync() && FeedNeedsNewerLauncher)
                await _updateService.ShowManualDownloadAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Manual launcher update failed.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Home.UpdateFailed.Title"],
                _localization.Format("Home.UpdateFailed.Message", ex.UserMessage()), windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }
}

/// <summary>What a line in the install log reports.</summary>
public enum InstallLogKind
{
    Info,
    Error,
    /// <summary>The operation finished and changed what it set out to.</summary>
    Success,
    /// <summary>The operation ended without changing anything: cancelled, or nothing to do.</summary>
    Notice,
}

/// <summary>A line of the install log, in the user's language.</summary>
public sealed record InstallLogEntry(DateTime Time, string Text, InstallLogKind Kind)
{
    public string TimeText => Time.ToString("HH:mm:ss");
    public string DisplayText => Kind == InstallLogKind.Success ? $"✓ {Text}" : Text;
    public bool IsError => Kind == InstallLogKind.Error;
    public bool IsSuccess => Kind == InstallLogKind.Success;
    public bool IsNotice => Kind == InstallLogKind.Notice;

    /// <summary>The line as it is copied to the clipboard.</summary>
    public override string ToString() => $"{TimeText}  {Text}";
}
