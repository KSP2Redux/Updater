using System.IO.Abstractions;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.ViewModels.Settings;

public partial class Ksp2InstallRowViewModel : ViewModelBase
{
    private readonly IFileSystem _fileSystem;
    private readonly IKsp2InstallService _ksp2InstallService;
    private readonly IMessageBoxService _messageBoxService;
    private readonly ILocalizationService _localization;
    private readonly Ksp2InstallEntry _entry;

    [ObservableProperty]
    public partial bool KeepStockBackup { get; set; }

    internal void RefreshStockBackup() => KeepStockBackup = _entry.KeepStockBackup;

    partial void OnKeepStockBackupChanged(bool value)
    {
        if (_entry.KeepStockBackup == value) return;
        _entry.KeepStockBackup = value;
        _entry.StockBackupChoiceMade = true;
        _ksp2InstallService.NotifyInstallChanged(_entry.Id);
    }

    public Guid Id => _entry.Id;

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string ExePath { get; set; }

    [ObservableProperty]
    public partial string? ExePathError { get; set; }

    [ObservableProperty]
    public partial string ReleaseChannel { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial bool LaunchThroughSteam { get; set; }

    [ObservableProperty]
    public partial bool LaunchNatively { get; set; }

    [ObservableProperty]
    public partial string SteamAppId { get; set; }

    [ObservableProperty]
    public partial string? SteamAppIdError { get; set; }

    [ObservableProperty]
    public partial string LaunchArguments { get; set; }

    [ObservableProperty]
    public partial bool DisableGraphicsJobs { get; set; }

    public Ksp2InstallRowViewModel(IFileSystem fileSystem, IKsp2InstallService ksp2InstallService,
        IMessageBoxService messageBoxService, ILocalizationService localization, Ksp2InstallEntry entry, bool isActive)
    {
        _fileSystem = fileSystem;
        _ksp2InstallService = ksp2InstallService;
        _messageBoxService = messageBoxService;
        _localization = localization;
        _entry = entry;
        KeepStockBackup = entry.KeepStockBackup;
        Name = entry.Name;
        ExePath = entry.ExePath;
        ReleaseChannel = entry.ReleaseChannel;
        IsActive = isActive;
        LaunchThroughSteam = entry.LaunchThroughSteam;
        LaunchNatively = entry.LaunchNatively;
        SteamAppId = entry.SteamAppId;
        LaunchArguments = entry.LaunchArguments;
        DisableGraphicsJobs = entry.DisableGraphicsJobs;

        ExePathError = ValidateExePath(ExePath);
        SteamAppIdError = ValidateSteamAppId(SteamAppId);
    }

    partial void OnNameChanged(string value) => _ksp2InstallService.RenameInstall(_entry.Id, value);
    partial void OnExePathChanged(string value)
    {
        ExePathError = ValidateExePath(value);
        try
        {
            _ksp2InstallService.UpdateInstallExePath(_entry.Id, value);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (ExePath != _entry.ExePath)
                ExePath = _entry.ExePath;
            ExePathError = ex.UserMessage();
        }
    }
    partial void OnReleaseChannelChanged(string value)
    {
        if (string.IsNullOrEmpty(value)) return;

        var switchingToSnapshot = value == ReleaseChannels.SNAPSHOT && _entry.ReleaseChannel != ReleaseChannels.SNAPSHOT;

        _ksp2InstallService.UpdateInstallReleaseChannel(_entry.Id, value);

        if (switchingToSnapshot) _ = WarnAboutSnapshotChannelAsync();
    }

    private Task WarnAboutSnapshotChannelAsync()
        => _messageBoxService.ShowMessageBoxAsOwnedAsync(_localization["Settings.SnapshotWarning.Title"],
            _localization["Settings.SnapshotWarning.Message"],
            icon: Icon.Warning,
            windowStartupLocation: WindowStartupLocation.CenterOwner);
    partial void OnIsActiveChanged(bool value)
    {
        if (value) _ksp2InstallService.SetActiveInstall(_entry.Id);
    }

    partial void OnLaunchThroughSteamChanged(bool value)
    {
        if (_entry.LaunchThroughSteam == value) return;
        _entry.LaunchThroughSteam = value;
        _ksp2InstallService.NotifyInstallChanged(_entry.Id);
    }

    partial void OnLaunchNativelyChanged(bool value)
    {
        if (_entry.LaunchNatively == value) return;
        _entry.LaunchNatively = value;
        _ksp2InstallService.NotifyInstallChanged(_entry.Id);
    }

    partial void OnSteamAppIdChanged(string value)
    {
        var normalized = value?.Trim() ?? "";
        SteamAppIdError = ValidateSteamAppId(normalized);
        if (_entry.SteamAppId == normalized) return;
        _entry.SteamAppId = normalized;
        _ksp2InstallService.NotifyInstallChanged(_entry.Id);
    }

    partial void OnLaunchArgumentsChanged(string value)
    {
        var normalized = value ?? "";
        if (_entry.LaunchArguments == normalized) return;
        _entry.LaunchArguments = normalized;
        _ksp2InstallService.NotifyInstallChanged(_entry.Id);
    }

    partial void OnDisableGraphicsJobsChanged(bool value)
        => _ksp2InstallService.UpdateInstallDisableGraphicsJobs(_entry.Id, value);

    /// <summary>Words the validation errors again, after the language changed.</summary>
    public void RefreshLocalizedText()
    {
        ExePathError = ValidateExePath(ExePath);
        SteamAppIdError = ValidateSteamAppId(SteamAppId?.Trim() ?? "");
    }

    private string? ValidateExePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return _localization["Settings.Exe.Error.Required"];
        if (_fileSystem.Path.GetFileName(value) != Ksp2Install.KSP2_EXE_NAME) return _localization.Format("Settings.Exe.Error.WrongFile", Ksp2Install.KSP2_EXE_NAME);
        if (!_fileSystem.File.Exists(value)) return _localization["Settings.Exe.Error.Missing"];
        return null;
    }

    private string? ValidateSteamAppId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.All(char.IsAsciiDigit) ? null : _localization["Settings.SteamAppId.Error.NotNumeric"];
    }
}
