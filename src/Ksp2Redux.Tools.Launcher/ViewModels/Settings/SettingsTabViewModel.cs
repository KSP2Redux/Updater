using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.ViewModels.Steam;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.ViewModels.Settings;

public partial class SettingsTabViewModel : ViewModelBase
{
    private readonly ILocalizationService _localization;
    private readonly ITranslationUpdateService _translationUpdates;
    private readonly IFileSystem _fileSystem;
    private readonly ILauncherConfigService _launcherConfigService;
    private readonly IKsp2InstallService _ksp2InstallService;
    private readonly ITabNavigatorService _tabNavigatorService;
    private readonly HomeTabViewModel _homeTabViewModel;
    private readonly IAssemblyService _assemblyService;
    private readonly IMessageBoxService _messageBoxService;
    private readonly IEnvironmentProvider _environmentProvider;
    private readonly ILogService _log;
    private readonly IKsp2GameUninstallService _gameUninstallService;
    private readonly IInstallationStateService _installationStateService;
    private readonly IGameDataFolderService _gameDataFolderService;
    private readonly ISteamSessionService _steamSession;
    private readonly ISteamDialogService _steamDialogs;
    private readonly IFullSourceInstallationService? _fullSource;
    private readonly IReleasesFeedService _releasesFeedService;
    private readonly IWineRuntimeService _wineRuntimeService;
    private readonly IDiskSpaceService _diskSpaceService;
    private readonly IOperatingSystemService _operatingSystemService;
    private readonly ISaveBackupService _saveBackups;
    private readonly IGameProcessService _gameProcessService;

    public ObservableCollection<Ksp2InstallRowViewModel> Installs { get; } = [];
    public bool ChannelsLoaded = false;

    public ObservableCollection<string> ValidChannels { get; } = [];
    public IReadOnlyList<PatchDownloadSource> PatchDownloadSources { get; } = Enum.GetValues<PatchDownloadSource>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNativeLaunchOption))]
    [NotifyPropertyChangedFor(nameof(ShowGraphicsJobsOption))]
    public partial Ksp2InstallRowViewModel? SelectedInstall { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSteamLaunchOptions))]
    public partial bool HasSelectedInstall { get; set; }

    /// <summary>False on macOS, where the game starts natively or through Wine.</summary>
    public bool IsSteamLaunchSupported { get; }

    public bool ShowSteamLaunchOptions => HasSelectedInstall && IsSteamLaunchSupported;

    // Keep the opt-out available if a downgrade removes the app. Automatically selecting Wine would
    // also switch the active saves and backups without the player's consent.
    public bool ShowNativeLaunchOption => SelectedInstall is { } row && _operatingSystemService.IsMacOS()
        && (row.LaunchNatively || _homeTabViewModel.HasNativeMacApp);

    // This preference changes the Windows player's boot.config. The native app owns its own settings.
    public bool ShowGraphicsJobsOption => SelectedInstall is { } row
        && (!_operatingSystemService.IsMacOS() || !row.LaunchNatively);

    [ObservableProperty]
    public partial bool CanRemoveSelectedInstall { get; set; }

    [ObservableProperty]
    public partial bool VerboseLogging { get; set; }

    [ObservableProperty]
    public partial bool ParallaxMotion { get; set; }

    [ObservableProperty]
    public partial bool DownloadTranslationUpdates { get; set; }

    [ObservableProperty]
    public partial PatchDownloadSource PatchDownloadSource { get; set; }

    [ObservableProperty]
    public partial int MaxConcurrentChunkDownloads { get; set; }

    [ObservableProperty]
    public partial bool IsAddingInstall { get; set; }

    [ObservableProperty]
    public partial bool IsRenamingInstall { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UninstallKsp2ButtonText))]
    public partial bool IsUninstallingKsp2 { get; set; }

    public string UninstallKsp2ButtonText =>
        _localization[IsUninstallingKsp2 ? "Settings.UninstallKsp2.ButtonBusy" : "Settings.UninstallKsp2.Button"];

    [ObservableProperty]
    public partial string RenameText { get; set; } = string.Empty;

    /// <summary>
    /// True with a live session or a saved login. A saved login stays valid until Steam revokes it, and the
    /// download reconnects with it on its own.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSteamSignedIn { get; set; }

    [ObservableProperty]
    public partial string SteamStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSteamBusy { get; set; }

    /// <summary>True while a live Steam connection is up, as opposed to only a saved login.</summary>
    [ObservableProperty]
    public partial bool IsSteamConnected { get; set; }

    /// <summary>True while the launcher is reconnecting to Steam or signing in.</summary>
    [ObservableProperty]
    public partial bool IsSteamConnecting { get; set; }

    [ObservableProperty]
    public partial string SteamIndicatorTooltip { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanDownloadFromSteam { get; set; }

    [ObservableProperty]
    public partial string DownloadFromSteamTooltip { get; set; } = string.Empty;

    private bool _isResumingSteam;
    private bool _steamResumeFailed;

    partial void OnIsSteamBusyChanged(bool value) => SyncSteamStatus();


    public string LauncherVersion => ExecutingAssemblyService.DisplayVersion(_assemblyService, compact: true);

    public string LauncherVersionText => _localization.Format("Settings.LauncherVersion", LauncherVersion);

    // English alone is no choice at all, so the picker stays hidden until a translation is in the build or downloaded.
    public bool ShowLanguagePicker => _localization.AvailableLanguages.Count > 1;

    public ObservableCollection<LanguageOption> LanguageChoices { get; } = [];

    [ObservableProperty]
    public partial LanguageOption? SelectedLanguage { get; set; }

    private bool _suppressLanguageChange;

    partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        if (_suppressLanguageChange || value is null) return;
        _launcherConfigService.Config.Language = value.CultureName;
        _launcherConfigService.Save();
        _localization.SetLanguage(value.CultureName);
    }

    // The "Automatic" entry carries text, so the list is rebuilt whenever the language changes.
    private void RebuildLanguageChoices()
    {
        var configured = _launcherConfigService.Config.Language;
        _suppressLanguageChange = true;
        try
        {
            LanguageChoices.Clear();
            LanguageChoices.Add(new LanguageOption(string.Empty, _localization["Settings.Language.Automatic"]));
            foreach (var language in _localization.AvailableLanguages) LanguageChoices.Add(language);
            SelectedLanguage = LanguageChoices.FirstOrDefault(language =>
                string.Equals(language.CultureName, configured, StringComparison.OrdinalIgnoreCase)) ?? LanguageChoices[0];
        }
        finally
        {
            _suppressLanguageChange = false;
        }
    }

    private void OnLanguageChanged()
    {
        // A pick in the picker switches the language while the picker is still handling it. Rebuilding the
        // list there kept the pick selected but left the closed picker blank, so the rebuild waits for it.
        Dispatcher.UIThread.Post(RebuildLanguageChoices);
        foreach (var row in Installs) row.RefreshLocalizedText();
        OnPropertyChanged(nameof(UninstallKsp2ButtonText));
        OnPropertyChanged(nameof(LauncherVersionText));
        SyncSteamStatus();
    }

    private bool _suppressActiveSync;

    public void SetLoaded()
    {
        ChannelsLoaded = true;
    }

    partial void OnSelectedInstallChanged(Ksp2InstallRowViewModel? value)
    {
        IsRenamingInstall = false;
        HasSelectedInstall = value is not null;
        CanRemoveSelectedInstall = value is not null;
        if (_suppressActiveSync) return;
        if (value is null) return;
        _ksp2InstallService.SetActiveInstall(value.Id);
        _homeTabViewModel.RefreshMainButtonState();
    }

    /// <summary>
    /// Construct settings with installation safeguards and localized launcher messages.
    /// </summary>
    /// <param name="fileSystem">The filesystem abstraction.</param>
    /// <param name="launcherConfigService">The launcher configuration.</param>
    /// <param name="ksp2InstallService">The installation selection service.</param>
    /// <param name="tabNavigatorService">The launcher navigation service.</param>
    /// <param name="homeTabViewModel">The home view model.</param>
    /// <param name="assemblyService">The installed assembly inspector.</param>
    /// <param name="messageBoxService">The confirmation and error dialogs.</param>
    /// <param name="environmentProvider">The process environment.</param>
    /// <param name="log">The English file log.</param>
    /// <param name="gameDataFolderService">The game data locator.</param>
    /// <param name="steamSession">The existing Steam session.</param>
    /// <param name="steamDialogs">The Steam sign-in dialogs.</param>
    /// <param name="operatingSystemService">The host platform service.</param>
    /// <param name="gameUninstallService">The legacy game uninstall service.</param>
    /// <param name="installationStateService">The installation ownership boundary.</param>
    /// <param name="localization">The localized message source.</param>
    /// <param name="releasesFeedService">The release feeds.</param>
    /// <param name="wineRuntimeService">The Wine runtime service.</param>
    /// <param name="diskSpaceService">The disk space service.</param>
    /// <param name="saveBackups">The save backup service.</param>
    /// <param name="gameProcessService">The game process service.</param>
    /// <param name="fullSource">The optional full-source coordinator.</param>
    public SettingsTabViewModel(IFileSystem fileSystem, ILauncherConfigService launcherConfigService,
        IKsp2InstallService ksp2InstallService,
        ITabNavigatorService tabNavigatorService, HomeTabViewModel homeTabViewModel, IAssemblyService assemblyService,
        IMessageBoxService messageBoxService, IEnvironmentProvider environmentProvider, ILogService log,
        IGameDataFolderService gameDataFolderService, ISteamSessionService steamSession, ISteamDialogService steamDialogs,
        IOperatingSystemService operatingSystemService, IKsp2GameUninstallService gameUninstallService,
        IInstallationStateService installationStateService,
        ILocalizationService localization, IReleasesFeedService releasesFeedService, IWineRuntimeService wineRuntimeService,
        IDiskSpaceService diskSpaceService, ISaveBackupService saveBackups, IGameProcessService gameProcessService,
        ITranslationUpdateService translationUpdates, IFullSourceInstallationService? fullSource = null)
    {
        _fullSource = fullSource;
        _installationStateService = installationStateService;
        _localization = localization;
        _translationUpdates = translationUpdates;
        _releasesFeedService = releasesFeedService;
        _wineRuntimeService = wineRuntimeService;
        _diskSpaceService = diskSpaceService;
        _operatingSystemService = operatingSystemService;
        _saveBackups = saveBackups;
        _gameProcessService = gameProcessService;
        _gameUninstallService = gameUninstallService;
        IsSteamLaunchSupported = !operatingSystemService.IsMacOS();
        _steamSession = steamSession;
        _steamDialogs = steamDialogs;
        _steamSession.SignInChanged += (_, _) => Dispatcher.UIThread.Post(SyncSteamStatus);
        SyncSteamStatus();
        _fileSystem = fileSystem;
        _gameDataFolderService = gameDataFolderService;
        _tabNavigatorService = tabNavigatorService;
        _launcherConfigService = launcherConfigService;
        _ksp2InstallService = ksp2InstallService;
        _homeTabViewModel = homeTabViewModel;
        _homeTabViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HomeTabViewModel.HasNativeMacApp))
                OnPropertyChanged(nameof(ShowNativeLaunchOption));
        };
        _assemblyService = assemblyService;
        _messageBoxService = messageBoxService;
        _environmentProvider = environmentProvider;
        _log = log;
        _launcherConfigService.ConfigSaved += () => Dispatcher.UIThread.Post(SyncDownloadSettings);

        _ksp2InstallService.InstallsChanged += (_, _) => RebuildInstalls();
        _ksp2InstallService.ActiveInstallChanged += (_, _) =>
        {
            SyncSelectedInstall();
            OnPropertyChanged(nameof(ShowNativeLaunchOption));
            OnPropertyChanged(nameof(ShowGraphicsJobsOption));
            RefreshSaveBackups();
        };
        RebuildInstalls();
        RefreshSaveBackups();

        _suppressSettingsSave = true;
        try
        {
            VerboseLogging = _launcherConfigService.Config.VerboseLogging;
            ParallaxMotion = _launcherConfigService.Config.ParallaxMotion;
            DownloadTranslationUpdates = _launcherConfigService.Config.DownloadTranslationUpdates;
            PatchDownloadSource = _launcherConfigService.Config.PatchDownloadSource;
            MaxConcurrentChunkDownloads = _launcherConfigService.Config.MaxConcurrentChunkDownloads;
        }
        finally
        {
            _suppressSettingsSave = false;
        }
        _log.MinimumLevel = VerboseLogging ? LogLevel.Debug : LogLevel.Info;

        RebuildLanguageChoices();
        _localization.LanguageChanged += (_, _) => OnLanguageChanged();
        _localization.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ILocalizationService.AvailableLanguages)) return;
            Dispatcher.UIThread.Post(() =>
            {
                RebuildLanguageChoices();
                OnPropertyChanged(nameof(ShowLanguagePicker));
            });
        };
    }

    partial void OnDownloadTranslationUpdatesChanged(bool value)
    {
        if (_suppressSettingsSave) return;
        _launcherConfigService.Config.DownloadTranslationUpdates = value;
        _launcherConfigService.Save();

        // Off drops the downloaded texts at once. On fetches them now rather than at the next start.
        _translationUpdates.ApplyCached();
        _localization.SetLanguage(_launcherConfigService.Config.Language);
        if (value) _ = UpdateTranslationsAsync();
    }

    private async Task UpdateTranslationsAsync()
    {
        try
        {
            await Task.Run(() => _translationUpdates.UpdateAsync());
        }
        catch (Exception ex)
        {
            _log.Error("Updating the translations failed.", ex);
        }
    }

    private void SyncDownloadSettings()
    {
        _suppressSettingsSave = true;
        try
        {
            PatchDownloadSource = _launcherConfigService.Config.PatchDownloadSource;
            MaxConcurrentChunkDownloads = _launcherConfigService.Config.MaxConcurrentChunkDownloads;
            ParallaxMotion = _launcherConfigService.Config.ParallaxMotion;
        }
        finally
        {
            _suppressSettingsSave = false;
        }
    }

    private bool _suppressSettingsSave;

    partial void OnVerboseLoggingChanged(bool value)
    {
        _log.MinimumLevel = value ? LogLevel.Debug : LogLevel.Info;
        if (_suppressSettingsSave) return;
        _launcherConfigService.Config.VerboseLogging = value;
        _launcherConfigService.Save();
    }

    partial void OnParallaxMotionChanged(bool value)
    {
        if (_suppressSettingsSave) return;
        _launcherConfigService.Config.ParallaxMotion = value;
        _launcherConfigService.Save();
    }

    partial void OnPatchDownloadSourceChanged(PatchDownloadSource value)
    {
        if (_suppressSettingsSave) return;
        _launcherConfigService.Config.PatchDownloadSource = value;
        _launcherConfigService.Save();
    }

    partial void OnMaxConcurrentChunkDownloadsChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 8);
        if (clamped != value)
        {
            MaxConcurrentChunkDownloads = clamped;
            return;
        }
        if (_suppressSettingsSave) return;
        _launcherConfigService.Config.MaxConcurrentChunkDownloads = clamped;
        _launcherConfigService.Save();
    }

    private void RebuildInstalls()
    {
        var activeId = _ksp2InstallService.ActiveEntry?.Id;
        var entries = _ksp2InstallService.Entries;

        // Keep existing row VMs when IDs match, otherwise focus is lost on bound TextBoxes.
        var structuralChange = Installs.Count != entries.Count;
        if (!structuralChange)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (Installs[i].Id != entries[i].Id) { structuralChange = true; break; }
            }
        }

        if (structuralChange)
        {
            Installs.Clear();
            foreach (var entry in entries)
            {
                Installs.Add(new Ksp2InstallRowViewModel(_fileSystem, _ksp2InstallService, _messageBoxService, _localization, entry, entry.Id == activeId));
            }
        }
        SyncSelectedInstall();
    }

    private void SyncSelectedInstall()
    {
        var activeId = _ksp2InstallService.ActiveEntry?.Id;
        var match = activeId is null ? null : Installs.FirstOrDefault(r => r.Id == activeId);
        if (activeId is not null && match is null)
        {
            _log.Warn($"Active install {activeId} is missing from the Settings install list ({Installs.Count} rows, UI thread: {Dispatcher.UIThread.CheckAccess()}).");
        }
        foreach (var row in Installs)
        {
            var shouldBeActive = row.Id == activeId;
            if (row.IsActive != shouldBeActive) row.IsActive = shouldBeActive;
        }
        CanRemoveSelectedInstall = match is not null;
        if (ReferenceEquals(SelectedInstall, match)) return;
        _suppressActiveSync = true;
        try { SelectedInstall = match; }
        finally { _suppressActiveSync = false; }
    }

    private const string STEAM_INSTALL_DIR = "C:/Program Files (x86)/Steam/steamapps/common/Kerbal Space Program 2/KSP2_x64.exe";

    private FilePickerFileType Ksp2Exe => new(_localization["Settings.FilePicker.Ksp2Exe.FileType"])
    {
        Patterns = ["KSP2_x64.exe"]
    };

    private FilePickerFileType Patch => new(_localization["Settings.FilePicker.Patch.FileType"])
    {
        Patterns = ["*.patch"]
    };

    [RelayCommand]
    public Task AddInstall() => AddInstallFromPickerAsync(() => DoOpenFilePickerAsync());

    internal async Task AddInstallFromPickerAsync(Func<Task<IStorageFile?>> pick)
    {
        if (IsAddingInstall) return;
        IsAddingInstall = true;
        try
        {
            IStorageFile? chosenPath;
            try
            {
                chosenPath = await pick();
            }
            catch (Exception ex)
            {
                _log.Error("Failed to open the file picker for adding an install.", ex);
                await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                    _localization.Format("Settings.FilePicker.Failed", ex.UserMessage()), windowStartupLocation: WindowStartupLocation.CenterOwner);
                return;
            }
            if (chosenPath is null) return;

            var path = chosenPath.Path.LocalPath;
            var existing = _ksp2InstallService.Entries.FirstOrDefault(e =>
                string.Equals(e.ExePath, path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                _ksp2InstallService.SetActiveInstall(existing.Id);
                return;
            }
            _ksp2InstallService.AddInstall(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"], ex.UserMessage(),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        finally
        {
            IsAddingInstall = false;
        }
    }

    [RelayCommand]
    public void BeginRenameInstall()
    {
        if (SelectedInstall is not { } row) return;
        RenameText = row.Name;
        IsRenamingInstall = true;
    }

    /// <summary>
    /// Applies the typed name to the selected profile. A blank name keeps the old one.
    /// </summary>
    [RelayCommand]
    public void CommitRenameInstall()
    {
        if (!IsRenamingInstall) return;
        IsRenamingInstall = false;

        var name = RenameText.Trim();
        if (name.Length == 0 || SelectedInstall is not { } row || name == row.Name) return;
        row.Name = name;
    }

    [RelayCommand]
    public void CancelRenameInstall() => IsRenamingInstall = false;

    [RelayCommand]
    public async Task BrowseExePath()
    {
        if (SelectedInstall is not { } row) return;

        IStorageFile? chosen;
        try
        {
            chosen = await DoOpenFilePickerAsync(row.ExePath);
        }
        catch (Exception ex)
        {
            _log.Error("Failed to open the file picker for an install path.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.FilePicker.Failed", ex.UserMessage()), windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        if (chosen is null) return;
        row.ExePath = chosen.Path.LocalPath;
    }

    [RelayCommand]
    public async Task SignInWithSteam()
    {
        if (IsSteamBusy) return;
        IsSteamBusy = true;
        try
        {
            if (!await _steamSession.TryResumeAsync(CancellationToken.None))
            {
                await _steamDialogs.ShowSignInAsync();
            }
        }
        finally
        {
            IsSteamBusy = false;
            SyncSteamStatus();
        }
    }

    [RelayCommand]
    public async Task SignOutOfSteam()
    {
        var revoked = await _steamSession.SignOutAsync();
        SyncSteamStatus();
        if (revoked) return;

        await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Steam.SignedOut.Title"],
            SteamSessionService.RevokeFailedMessage, icon: Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
    }

    [RelayCommand]
    public async Task DownloadFromSteam()
    {
        if (IsSteamBusy) return;
        IsSteamBusy = true;
        try
        {
            var exePath = await _steamDialogs.DownloadGameAsync();
            if (exePath is null) return;

            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Steam.DownloadComplete.Title"],
                _localization["Steam.DownloadComplete.Message"],
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            _tabNavigatorService.GoToHome();
        }
        catch (Exception ex)
        {
            _log.Error("Downloading KSP2 from Steam failed.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Steam.DownloadFailed.Title"], ex.UserMessage(),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        finally
        {
            IsSteamBusy = false;
            SyncSteamStatus();
        }
    }

    /// <summary>Reconnects the saved Steam login, if any. Does nothing while connected or already reconnecting.</summary>
    public async Task ResumeSteamSessionAsync()
    {
        if (_steamSession.IsSignedIn || !_steamSession.HasSavedLogin || _isResumingSteam) return;

        _isResumingSteam = true;
        SyncSteamStatus();
        try
        {
            // TryResumeAsync forgets a revoked login, so one still saved after a failure is only offline.
            var resumed = await _steamSession.TryResumeAsync(CancellationToken.None);
            _steamResumeFailed = !resumed && _steamSession.HasSavedLogin;
        }
        catch (Exception ex)
        {
            _log.Warn($"Couldn't reconnect to Steam at startup: {ex.Message}");
            _steamResumeFailed = true;
        }
        finally
        {
            _isResumingSteam = false;
            SyncSteamStatus();
        }
    }

    /// <summary>Reconnects a saved Steam login, or opens the sign-in window when there is none.</summary>
    [RelayCommand]
    public async Task ConnectSteam()
    {
        if (_steamSession.IsSignedIn || _isResumingSteam || IsSteamBusy) return;

        if (_steamSession.HasSavedLogin)
        {
            await ResumeSteamSessionAsync();
        }
        else
        {
            await SignInWithSteam();
        }
    }

    private void SyncSteamStatus()
    {
        var savedAccount = _steamSession.SavedAccountName;
        IsSteamSignedIn = _steamSession.IsSignedIn || savedAccount is not null;
        SteamStatus = _steamSession.Account is { } account
            ? _localization.Format("Steam.Status.SignedIn", account.DisplayName)
            : savedAccount is null
                ? _localization["Steam.Status.NotSignedIn"]
                : _isResumingSteam
                    ? _localization.Format("Steam.Status.SignedInConnecting", savedAccount)
                    : _steamResumeFailed
                        ? _localization.Format("Steam.Status.SignedInOffline", savedAccount)
                        : _localization.Format("Steam.Status.SignedIn", savedAccount);

        IsSteamConnected = _steamSession.IsSignedIn;
        IsSteamConnecting = !IsSteamConnected && (_isResumingSteam || IsSteamBusy);
        CanDownloadFromSteam = IsSteamSignedIn && !IsSteamBusy;
        DownloadFromSteamTooltip = _localization[IsSteamSignedIn ? "Settings.DownloadFromSteam.Tooltip" : "Settings.DownloadFromSteam.SignInTooltip"];
        SteamIndicatorTooltip = IsSteamConnected ? _localization.Format("Steam.Indicator.Connected", SteamStatus)
            : IsSteamConnecting ? _localization["Steam.Indicator.Connecting"]
            : savedAccount is not null ? _localization.Format("Steam.Indicator.Reconnect", SteamStatus)
            : _localization["Steam.Indicator.NotSignedIn"];
    }

    [RelayCommand]
    public async Task RemoveSelectedInstall()
    {
        if (SelectedInstall is not { } row) return;

        var result = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Confirm.Title"],
            _localization.Format("Settings.RemoveProfile.Message", row.Name),
            ButtonEnum.YesNo, windowStartupLocation: WindowStartupLocation.CenterOwner);
        if (result != ButtonResult.Yes) return;

        await RemoveProfileAsync(row.Id);
    }

    private async Task RemoveProfileAsync(Guid id)
    {
        try
        {
            _ksp2InstallService.RemoveInstall(id);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"], ex.UserMessage(),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    [RelayCommand]
    public async Task OpenInstallFolder()
    {
        var exePath = _ksp2InstallService.ActiveEntry?.ExePath;
        var folder = string.IsNullOrWhiteSpace(exePath) ? null : _fileSystem.Path.GetDirectoryName(exePath);
        if (string.IsNullOrWhiteSpace(folder) || !_fileSystem.Directory.Exists(folder))
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization["Settings.OpenInstallFolder.NotFound"],
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.OpenInstallFolder.Failed", e.Message),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    /// <summary>
    /// Opens the folder KSP2 keeps its saves and settings in.
    /// </summary>
    // Unity only creates this the first time the game runs, so a path that resolves but is not there
    // yet is a different problem from one that cannot be worked out at all, and says so.
    [RelayCommand]
    public async Task OpenGameDataFolder()
    {
        var folder = _gameDataFolderService.Resolve(_ksp2InstallService.ActiveEntry);

        if (string.IsNullOrWhiteSpace(folder))
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization["Settings.GameData.Unknown"],
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        if (!_fileSystem.Directory.Exists(folder))
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Settings.GameData.NotYet.Title"],
                _localization.Format("Settings.GameData.NotYet.Message", folder),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            _log.Error($"Failed to open the game data folder at {folder}.", e);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.GameData.OpenFailed", e.Message),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    public async Task<IStorageFile?> DoOpenFilePickerAsync(string? startNear = null)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow?.StorageProvider is not { } provider)
            throw _localization.Message("Settings.FilePicker.NoWindow").ToException(message => new InvalidOperationException(message));

        IStorageFolder? startFolder = null;
        var lastKnownPath = startNear ?? _ksp2InstallService.ActiveEntry?.ExePath;
        var lastKnownFolder = string.IsNullOrWhiteSpace(lastKnownPath) ? null : _fileSystem.Path.GetDirectoryName(lastKnownPath);
        if (!string.IsNullOrEmpty(lastKnownFolder) && _fileSystem.Directory.Exists(lastKnownFolder))
        {
            startFolder = await provider.TryGetFolderFromPathAsync(lastKnownFolder);
        }
        startFolder ??= await provider.TryGetFolderFromPathAsync(STEAM_INSTALL_DIR);
        startFolder ??= await provider.TryGetWellKnownFolderAsync(WellKnownFolder.Desktop);

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions()
        {
            Title = _localization["Settings.FilePicker.Ksp2Exe.Title"],
            AllowMultiple = false,
            FileTypeFilter = [Ksp2Exe],
            SuggestedStartLocation = startFolder
        });

        return files?.Count >= 1 ? files[0] : null;
    }

    /// <summary>
    /// Removes the selected profile's copy of KSP2 from the computer, then the profile itself.
    /// </summary>
    [RelayCommand]
    public async Task UninstallKsp2()
    {
        if (IsUninstallingKsp2 || SelectedInstall is not { } row || await RefuseWhileBusyAsync()) return;

        var removal = _gameUninstallService.Inspect(row.ExePath);
        switch (removal.Kind)
        {
            case Ksp2GameRemovalKind.Protected:
                await _messageBoxService.ShowMessageBoxAsOwnedAsync("Can't Uninstall KSP2", removal.ProtectionReason!,
                    icon: Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
                return;
            case Ksp2GameRemovalKind.NotAGameFolder:
                await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Settings.UninstallKsp2.NotAGameFolder.Title"],
                    _localization.Format("Settings.UninstallKsp2.NotAGameFolder.Message", removal.Folder, Ksp2Install.KSP2_EXE_NAME),
                    icon: Icon.Warning, windowStartupLocation: WindowStartupLocation.CenterOwner);
                return;

            case Ksp2GameRemovalKind.Missing:
                if (await ConfirmAsync(_localization["Settings.UninstallKsp2.Missing.Title"],
                        _localization.Format("Settings.UninstallKsp2.Missing.Message", row.Name)))
                {
                    await RemoveProfileAsync(row.Id);
                }
                return;

            case Ksp2GameRemovalKind.UninstallThroughSteam:
                if (!await ConfirmAsync(_localization["Settings.UninstallKsp2.Confirm.Title"],
                        _localization.Format("Settings.UninstallKsp2.ThroughSteam.Message", row.Name)))
                {
                    return;
                }
                try
                {
                    _installationStateService.EnsureLegacyMutationAllowed(removal.Folder);
                    Process.Start(new ProcessStartInfo("steam://uninstall/954850") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    _log.Error("Failed to hand the KSP2 uninstall to Steam.", ex);
                    await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                        _localization.Format("Settings.UninstallKsp2.SteamFailed", ex.Message), windowStartupLocation: WindowStartupLocation.CenterOwner);
                    return;
                }
                await RemoveProfileAsync(row.Id);
                return;
        }

        if (!await ConfirmAsync(_localization["Settings.UninstallKsp2.Confirm.Title"],
                _localization.Format("Settings.UninstallKsp2.Confirm.Message", removal.Folder, row.Name)))
        {
            return;
        }

        IsUninstallingKsp2 = true;
        try
        {
            await _gameUninstallService.DeleteAsync(removal);
            _ksp2InstallService.RemoveInstall(row.Id);
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to delete the KSP2 install at {removal.Folder}.", ex);
            _ksp2InstallService.TryLoadKsp2Install();
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.UninstallKsp2.Failed", ex.UserMessage()),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        finally
        {
            IsUninstallingKsp2 = false;
        }

        _messageBoxService.ShowSnackbar(_localization["Settings.UninstallKsp2.Done"]);
    }

    private async Task<bool> ConfirmAsync(string title, string text) =>
        await _messageBoxService.ShowMessageBoxAsOwnedAsync(title, text, ButtonEnum.YesNo, Icon.Warning,
            windowStartupLocation: WindowStartupLocation.CenterOwner) == ButtonResult.Yes;

    public async Task UninstallRedux()
    {
        if (await RefuseWhileBusyAsync()) return;
        var active = _ksp2InstallService.ActiveEntry;
        var activeId = active?.Id;
        var activeExe = active?.ExePath;
        if (string.IsNullOrWhiteSpace(activeExe))
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization["Settings.UninstallRedux.NoInstall"],
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        var installDir = _fileSystem.Path.GetDirectoryName(activeExe);
        bool hasUninstallState;
        try
        {
            hasUninstallState = !string.IsNullOrEmpty(installDir) &&
                (_fileSystem.File.Exists(_fileSystem.Path.Combine(installDir, "uninstall.zip")) ||
                    _fullSource?.HasCatalog(installDir) == true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.UninstallRedux.Failed", ex.UserMessage()),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }
        if (!hasUninstallState)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization["Settings.UninstallRedux.NotInstalled"], windowStartupLocation:WindowStartupLocation.CenterOwner);
            return;
        }

        var result = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Confirm.Title"],
            _localization["Settings.UninstallRedux.Confirm"],
            ButtonEnum.YesNo, windowStartupLocation:WindowStartupLocation.CenterOwner);
        if (result != ButtonResult.Yes || await RefuseWhileBusyAsync()) return;
        if (_ksp2InstallService.ActiveEntry is not { } selected || selected.Id != activeId || selected.ExePath != activeExe)
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.UninstallRedux.Failed", "The selected installation changed. Select it again."),
                windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        _tabNavigatorService.GoToHome();

        await _homeTabViewModel.UninstallRedux();
    }

    /// <summary>Gets the installation actions and their current availability.</summary>
    public HomeTabViewModel InstallActions => _homeTabViewModel;

    [RelayCommand]
    private async Task RepairGameFiles()
    {
        if (!_homeTabViewModel.IsRepairAvailable || await RefuseWhileBusyAsync())
            return;
        _tabNavigatorService.GoToHome();
        await _homeTabViewModel.RepairReduxCommand.ExecuteAsync(null);
    }

    public async Task InstallFromPatchFile()
    {
        if (await RefuseWhileBusyAsync()) return;
        IStorageFile? chosenPath;
        try
        {
            chosenPath = await DoOpenPatchFilePickerAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Failed to open the file picker for a patch file.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.FilePicker.Failed", ex.UserMessage()), windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        if (chosenPath is null || await RefuseWhileBusyAsync()) return;

        _tabNavigatorService.GoToHome();

        await _homeTabViewModel.InstallFromPatchFile(chosenPath.Path.LocalPath);
    }


    public async Task<IStorageFile?> DoOpenPatchFilePickerAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow?.StorageProvider is not { } provider)
            throw _localization.Message("Settings.FilePicker.NoWindow").ToException(message => new InvalidOperationException(message));
        var startFolder = await provider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions()
        {
            Title = _localization["Settings.FilePicker.Patch.Title"],
            AllowMultiple = false,
            FileTypeFilter = [Patch],
            SuggestedStartLocation = startFolder
        });

        return files?.Count >= 1 ? files[0] : null;
    }

    /// <summary>The save backups, newest first, as the Settings list shows them.</summary>
    public ObservableCollection<SaveBackupChoice> SaveBackups { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreSaveBackupCommand))]
    public partial SaveBackupChoice? SelectedSaveBackup { get; set; }

    /// <summary>Reads the backups from disk again, keeping the selection when that backup still exists.</summary>
    public void RefreshSaveBackups()
    {
        var selected = SelectedSaveBackup?.Backup.Path;
        SaveBackups.Clear();
        foreach (var backup in _saveBackups.List())
        {
            SaveBackups.Add(new SaveBackupChoice(backup, $"{backup.Created:g}  ·  {SteamDownloadViewModel.FormatBytes(backup.SizeBytes)}"));
        }

        SelectedSaveBackup = SaveBackups.FirstOrDefault(choice => choice.Backup.Path == selected) ?? SaveBackups.FirstOrDefault();
    }

    private bool CanRestoreSaveBackup() => SelectedSaveBackup is not null;

    [RelayCommand(CanExecute = nameof(CanRestoreSaveBackup))]
    public async Task RestoreSaveBackup()
    {
        if (SelectedSaveBackup is not { } choice || await RefuseWhileBusyAsync("Settings.SaveBackups.Busy")) return;

        var answer = await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Confirm.Title"],
            _localization.Format("Settings.SaveBackups.Confirm", choice.DisplayName),
            ButtonEnum.YesNo, windowStartupLocation: WindowStartupLocation.CenterOwner);
        // KSP2 can be started while the question is open.
        if (answer != ButtonResult.Yes || await RefuseWhileBusyAsync("Settings.SaveBackups.Busy")) return;

        try
        {
            await _homeTabViewModel.RunBlockingOperationAsync(() => Task.Run(() => _saveBackups.Restore(choice.Backup)));
            _log.Info($"Restored the saves from {choice.Backup.Path}.");
            _messageBoxService.ShowSnackbar(_localization["Settings.SaveBackups.Restored"]);
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to restore the saves from {choice.Backup.Path}.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.SaveBackups.Failed", ex.UserMessage()), windowStartupLocation: WindowStartupLocation.CenterOwner);
        }

        RefreshSaveBackups();
    }

    // Every action here that changes the game's folders refuses while KSP2 runs or the launcher is busy with
    // another one, since two of them writing the same folder leave it half of each.
    private async Task<bool> RefuseWhileBusyAsync(string messageKey = "Settings.Busy")
    {
        if (!_homeTabViewModel.IsOperationRunning && !_gameProcessService.IsRunning()) return false;
        await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
            _localization[messageKey], windowStartupLocation: WindowStartupLocation.CenterOwner);
        return true;
    }

    [RelayCommand]
    public async Task OpenSaveBackupsFolder()
    {
        try
        {
            var directory = _saveBackups.BackupDirectory
                            ?? throw new InvalidOperationException(_localization["Settings.GameData.Unknown"]);
            _fileSystem.Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Failed to open the save backups folder.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.SaveBackups.FolderFailed", ex.Message), windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    public async Task OpenLogsFolder()
    {
        try
        {
            var logsDir = LocalStoragePaths.GetLogsDirectory(_fileSystem, _environmentProvider);
            _fileSystem.Directory.CreateDirectory(logsDir);
            Process.Start(new ProcessStartInfo(logsDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Failed to open the logs folder.", ex);
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Dialog.Error.Title"],
                _localization.Format("Settings.LogsFolder.Failed", ex.Message), windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
    }

    /// <summary>
    /// Everything a bug report needs in one paste-ready block: launcher version, active install
    /// details, OS, game data folder, and the tails of the launcher log and KSP2's Player.log - so a
    /// support conversation doesn't have to start with four separate questions before diagnosis can even begin.
    /// The user's home folder is shown as <c>~</c>.
    /// </summary>
    public string BuildDiagnosticInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"KSP2 Redux Launcher v{ExecutingAssemblyService.DisplayVersion(_assemblyService)}");
        // A launcher process that differs from the OS architecture is an x64 build running under Rosetta or emulation.
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), launcher process {RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"Culture: {CultureInfo.CurrentCulture.Name}, launcher language {_localization.Culture.Name}");
        sb.AppendLine($"Patch downloads: source={PatchDownloadSource}, concurrency={MaxConcurrentChunkDownloads}");
        var downloadCache = _fileSystem.Path.Combine(_launcherConfigService.GetLocalStorageDirectory(), "download-cache");
        sb.AppendLine($"Download cache: {downloadCache} ({SteamDownloadViewModel.FormatBytes(DirectorySize(downloadCache))})");
        // Only whether a login is saved: the account name is half of the credentials.
        sb.AppendLine($"Steam: {(_steamSession.HasSavedLogin ? "signed in" : "not signed in")}");
        AppendFeeds(sb);
        if (_operatingSystemService.IsMacOS()) AppendMacRuntime(sb);

        sb.AppendLine("Installs:");
        foreach (var install in _ksp2InstallService.Entries)
        {
            var active = install.Id == _ksp2InstallService.ActiveEntry?.Id;
            var macOS = _operatingSystemService.IsMacOS();
            var native = macOS && install.LaunchNatively;
            var launch = native ? "native" : macOS ? "wine" : install.LaunchThroughSteam ? "steam" : "direct";
            var graphicsJobs = native ? "app default" : install.DisableGraphicsJobs ? "off" : "on";
            var free = _diskSpaceService.GetAvailableFreeSpace(install.ExePath) is { } bytes ? SteamDownloadViewModel.FormatBytes(bytes) : "unknown";
            var arguments = string.IsNullOrWhiteSpace(install.LaunchArguments) ? "none" : "set";
            sb.AppendLine($"{(active ? "*" : " ")} {install.Name} [{install.ReleaseChannel}] launch={launch}, graphicsJobs={graphicsJobs}, launchArguments={arguments}, free={free}");
            sb.AppendLine($"    {install.ExePath}");
        }

        if (_ksp2InstallService.ActiveEntry is { } entry)
        {
            sb.AppendLine($"Active install: {entry.Name}");
            var ksp2 = _ksp2InstallService.Ksp2;
            sb.AppendLine(ksp2 is { IsValid: true }
                ? $"Detected: {ksp2.Distribution}, version {ksp2.GameVersion}"
                : "Detected: (not currently detected as valid)");
            sb.AppendLine($"Install type: {ksp2?.DiagnosticType ?? "unknown"}");
            var installDir = _fileSystem.Path.GetDirectoryName(entry.ExePath);
            sb.AppendLine($"Backup: {DescribeBackup(entry, installDir, ksp2)}");
            var source = string.IsNullOrWhiteSpace(entry.StockSourceFolder) ? "not configured"
                : FullSourcePreparationService.ResolveStockSourceFolder(_fileSystem, entry.StockSourceFolder, installDir) is null
                    ? "unavailable" : "available (contents unchecked)";
            sb.AppendLine($"Original game folder: {source}");
            sb.AppendLine($"Selected: {DescribeSelection()}");
            var attempt = _homeTabViewModel.LastInstallAttempt;
            if (attempt.InstallId == entry.Id)
                sb.AppendLine($"Last attempt: {attempt.Description}");
        }
        else
        {
            sb.AppendLine("Active install: (none configured)");
        }

        var gameDataFolder = _gameDataFolderService.Resolve(_ksp2InstallService.ActiveEntry);
        sb.AppendLine($"Game data folder: {gameDataFolder ?? "(unknown)"}");

        AppendLogTail(sb, "Recent log", _log.CurrentLogFilePath, 100);
        AppendLogTail(sb, "KSP2 Player.log", _gameDataFolderService.ResolvePlayerLog(_ksp2InstallService.ActiveEntry), 50);

        // The report gets pasted into public support threads, and the home folder name is often the player's real name.
        // Unity and Wine write paths with either separator, so both spellings of the home folder are replaced.
        var home = _environmentProvider.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var report = sb.ToString();
        if (string.IsNullOrEmpty(home)) return report;
        foreach (var spelling in new[] { home, home.Replace('\\', '/'), home.Replace('/', '\\') }.Distinct())
        {
            report = report.Replace(spelling, "~", StringComparison.OrdinalIgnoreCase);
        }

        return report;
    }

    private string DescribeBackup(Ksp2InstallEntry entry, string? installDir, Ksp2Install? install)
    {
        if (installDir is null) return "unknown";
        try
        {
            if (install?.HasManagedCatalog == true)
                return _fullSource is FullSourceInstallationService service ? service.DescribeStockBackup(entry.Id) : "unknown";
            string path = _fileSystem.Path.Combine(installDir, "uninstall.zip");
            if (!_fileSystem.File.Exists(path)) return install?.Distribution is Distribution.Redux or Distribution.Prepatched
                ? "missing" : "none";
            // Legacy snapshots have no independent checksum. Check only the bounded ZIP directory.
            using var stream = _fileSystem.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            InstallationStateService.CheckDirectoryBudget(stream);
            return "present (ZIP directory checked, contents unchecked)";
        }
        catch (InvalidDataException)
        {
            return install?.HasManagedCatalog == true ? "unknown (invalid catalog or path)" : "invalid (ZIP directory)";
        }
        catch (Exception failure) when (FullSourcePreparationService.IsUnavailableStockSource(failure))
        {
            return "unavailable";
        }
    }

    private string DescribeSelection()
    {
        var selected = _homeTabViewModel.SelectedVersion;
        if (selected is null) return "none";
        string type = selected.Channel == "installed" ? "installed"
            : !_releasesFeedService.ReleasesFeed.TryGetValue(selected.Channel, out var feed) ? "unknown"
            : feed.GetFullSourcePlan(selected.Version) is null ? "legacy" : "Omni";
        return $"{type} {selected.Version}";
    }

    private void AppendFeeds(StringBuilder sb)
    {
        sb.AppendLine(_releasesFeedService.Feeds.Count == 0 ? "Feeds: (none loaded)" : "Feeds:");
        foreach (var feed in _releasesFeedService.Feeds)
        {
            var status = feed.LastUpdateException is { } failure ? $"FAILED: {failure.Message}" : "ok";
            sb.AppendLine($"  {feed.Info.Filename} [{feed.CurrentChannel}] {status}");
        }
    }

    private void AppendMacRuntime(StringBuilder sb)
    {
        var runtime = _wineRuntimeService.Detect();
        sb.AppendLine(runtime is null
            ? "Wine runtime: none found"
            : $"Wine runtime: {runtime.Kind} ({runtime.DisplayName}), wine={runtime.WineBinary}, prefix={runtime.PrefixPath}");
        sb.AppendLine($"Rosetta: {(_wineRuntimeService.IsRosettaInstalled() ? "installed" : "missing")}");
    }

    private long DirectorySize(string directory)
    {
        try
        {
            return _fileSystem.Directory.Exists(directory)
                ? _fileSystem.Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(file => _fileSystem.FileInfo.New(file).Length)
                : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private const int LOG_TAIL_BYTES = 256 * 1024;

    private void AppendLogTail(StringBuilder sb, string title, string? path, int lineCount)
    {
        sb.AppendLine();
        sb.AppendLine($"--- {title} ---");
        if (path is null || !_fileSystem.File.Exists(path))
        {
            sb.AppendLine("(no log file available)");
            return;
        }

        try
        {
            // The launcher and KSP2 keep their logs open for writing, which a plain read is refused on Windows.
            using var stream = _fileSystem.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // A long game session can write a Player.log of hundreds of MB, and this runs on the UI thread.
            var startsMidLine = stream.Length > LOG_TAIL_BYTES;
            if (startsMidLine) stream.Seek(-LOG_TAIL_BYTES, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            if (startsMidLine) reader.ReadLine();
            Queue<string> tail = new(lineCount);
            while (reader.ReadLine() is { } line)
            {
                if (tail.Count == lineCount) tail.Dequeue();
                tail.Enqueue(line);
            }

            sb.AppendLine(string.Join(_environmentProvider.NewLine, tail));
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(could not read log file: {ex.Message})");
        }
    }
}

/// <summary>A save backup with the text the Settings list shows for it.</summary>
public sealed record SaveBackupChoice(SaveBackup Backup, string DisplayName);
