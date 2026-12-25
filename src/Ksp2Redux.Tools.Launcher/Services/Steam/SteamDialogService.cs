using System.IO.Abstractions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.ViewModels.Steam;
using Ksp2Redux.Tools.Launcher.Views.Steam;

namespace Ksp2Redux.Tools.Launcher.Services.Steam;

public interface ISteamDialogService
{
    /// <summary>
    /// Shows the "Sign in with Steam" window.
    /// </summary>
    /// <returns>True when the player signed in.</returns>
    Task<bool> ShowSignInAsync();

    /// <summary>
    /// Asks where to put the game, then downloads it from Steam and adds it as an install, signing in first
    /// when needed.
    /// </summary>
    /// <returns>The new install's exe path, or null when the player cancelled.</returns>
    Task<string?> DownloadGameAsync();

    Task<string?> PickStockSourceAsync(bool download);
}

/// <summary>
/// Opens the Steam windows over the launcher's main window.
/// </summary>
public class SteamDialogService(
    ISteamSessionService session,
    ISteamDepotDownloader downloader,
    IKsp2InstallService installService,
    IFileSystem fileSystem,
    IEnvironmentProvider environmentProvider,
    ILogService log,
    ILocalizationService localization) : ISteamDialogService
{
    private static Window? OwnerWindow =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public async Task<bool> ShowSignInAsync()
    {
        if (OwnerWindow is not { } owner) return false;

        var window = new SteamSignInWindow(new SteamSignInViewModel(session, log, localization));
        return await window.ShowDialog<bool>(owner);
    }

    public Task<string?> DownloadGameAsync() => DownloadGameAsync(registerInstall: true);

    public async Task<string?> PickStockSourceAsync(bool download)
    {
        if (OwnerWindow is not { } owner) return null;
        if (download)
        {
            string? exe = await DownloadGameAsync(registerInstall: false);
            return exe is null ? null : fileSystem.Path.GetDirectoryName(exe);
        }
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = localization["Install.StockSource.Folder"], AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async Task<string?> DownloadGameAsync(bool registerInstall)
    {
        if (OwnerWindow is not { } owner) return null;

        if (!session.IsSignedIn && !await session.TryResumeAsync(CancellationToken.None) && !await ShowSignInAsync())
        {
            return null;
        }

        var target = await PickTargetFolderAsync(owner);
        if (target is null) return null;

        if (!registerInstall)
            ValidateStockDownloadTarget(target);
        var window = new SteamDownloadWindow(new SteamDownloadViewModel(target, downloader, installService, fileSystem, log, localization, registerInstall));
        return await window.ShowDialog<string?>(owner);
    }

    // A stock download must never replace files in a live game installation.
    internal void ValidateStockDownloadTarget(string target)
    {
        var paths = new InstallTransactionEngine(fileSystem);
        paths.ValidateControlledPath(target);
        if (installService.Entries.Any(entry => fileSystem.Path.IsPathFullyQualified(entry.ExePath) &&
            fileSystem.Path.GetDirectoryName(entry.ExePath) is { } root && paths.OverlapsProfileDirectory(target, root)) ||
            (fileSystem.Directory.Exists(target) && fileSystem.Directory.EnumerateFileSystemEntries(target).Any()))
            throw new IOException(localization["Install.StockSource.Empty"]);
    }

    private async Task<string?> PickTargetFolderAsync(Window owner)
    {
        var games = fileSystem.Path.Combine(environmentProvider.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games");
        fileSystem.Directory.CreateDirectory(games);

        var start = await owner.StorageProvider.TryGetFolderFromPathAsync(games);
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = localization["Steam.FolderPicker.Title"],
            AllowMultiple = false,
            SuggestedStartLocation = start
        });

        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } chosen) return null;

        return SteamDepotDownloader.GameFolderIn(fileSystem, chosen);
    }
}
