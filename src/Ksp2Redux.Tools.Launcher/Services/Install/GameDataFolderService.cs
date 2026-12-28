using System.IO.Abstractions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Mac;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public interface IGameDataFolderService
{
    /// <summary>
    /// Works out where KSP2 keeps its saves and settings.
    /// </summary>
    /// <param name="entry">The install to resolve it for, used on Linux to find the Proton prefix.</param>
    /// <returns>The folder path, which may not exist yet, or null when it cannot be worked out.</returns>
    string? Resolve(Ksp2InstallEntry? entry);

    /// <summary>Finds Unity's player log for the selected runtime.</summary>
    /// <param name="entry">The profile whose game log is wanted.</param>
    /// <returns>The log path, or null when the runtime's folder is unknown.</returns>
    string? ResolvePlayerLog(Ksp2InstallEntry? entry);
}

/// <summary>
/// Finds the folder Unity gives KSP2 for persistent data.
/// </summary>
// On Windows this is LocalLow, which has no SpecialFolder of its own, so it is built off the user
// profile. On Linux the game runs under Proton, so the same folder lives inside the Steam prefix
// beside the install. On macOS the native player and Wine each have their own save folders.
public class GameDataFolderService(
    IFileSystem fileSystem,
    IEnvironmentProvider environmentProvider,
    IOperatingSystemService operatingSystemService,
    IWineRuntimeService wineRuntimeService) : IGameDataFolderService
{
    private const string PUBLISHER_FOLDER = "Intercept Games";
    private const string GAME_FOLDER = "Kerbal Space Program 2";
    private const string MAC_BUNDLE_ID = "com.Intercept-Games.Kerbal-Space-Program-2";
    private const string STEAM_APPS_FOLDER = "steamapps";

    public string? Resolve(Ksp2InstallEntry? entry)
    {
        if (operatingSystemService.IsMacOS())
            return entry?.LaunchNatively == true ? ResolveNativeMac() : wineRuntimeService.GetGameDataFolder();
        return operatingSystemService.IsLinux() ? ResolveUnderProton(entry) : ResolveOnWindows();
    }

    /// <inheritdoc />
    public string? ResolvePlayerLog(Ksp2InstallEntry? entry)
    {
        if (operatingSystemService.IsMacOS() && entry?.LaunchNatively == true)
        {
            var home = environmentProvider.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return fileSystem.Path.IsPathFullyQualified(home)
                ? fileSystem.Path.Combine(home, "Library", "Logs", PUBLISHER_FOLDER, GAME_FOLDER, "Player.log") : null;
        }
        return Resolve(entry) is { } data ? fileSystem.Path.Combine(data, "Player.log") : null;
    }

    // Unity 6000.6 uses the bundle ID unless the Editor folder already exists.
    // It ignores the older unity.Company.Product path even when that folder contains saves.
    private string? ResolveNativeMac()
    {
        var support = environmentProvider.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(support))
        {
            // GetFolderPath can return an empty string before the first player launch.
            var home = environmentProvider.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home) || !fileSystem.Path.IsPathFullyQualified(home))
                return null;
            support = fileSystem.Path.Combine(home, "Library", "Application Support");
        }
        else if (!fileSystem.Path.IsPathFullyQualified(support)) return null;
        var editor = fileSystem.Path.Combine(support, PUBLISHER_FOLDER, GAME_FOLDER);
        return fileSystem.Directory.Exists(editor) ? editor : fileSystem.Path.Combine(support, MAC_BUNDLE_ID);
    }

    private string ResolveOnWindows()
    {
        var profile = environmentProvider.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return fileSystem.Path.Combine(profile, "AppData", "LocalLow", PUBLISHER_FOLDER, GAME_FOLDER);
    }

    // A Proton prefix sits next to the install: steamapps/common/<game> alongside
    // steamapps/compatdata/<appid>/pfx, and inside the prefix the game sees a normal Windows profile.
    // An install that is not under a steamapps folder has no prefix to look in.
    private string? ResolveUnderProton(Ksp2InstallEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(entry?.ExePath) || string.IsNullOrWhiteSpace(entry.SteamAppId))
        {
            return null;
        }

        var steamApps = FindSteamAppsFolder(entry.ExePath);
        if (steamApps is null)
        {
            return null;
        }

        return fileSystem.Path.Combine(
            steamApps,
            "compatdata",
            entry.SteamAppId,
            "pfx",
            "drive_c",
            "users",
            "steamuser",
            "AppData",
            "LocalLow",
            PUBLISHER_FOLDER,
            GAME_FOLDER);
    }

    private string? FindSteamAppsFolder(string exePath)
    {
        var directory = fileSystem.Path.GetDirectoryName(fileSystem.Path.GetFullPath(exePath));

        while (!string.IsNullOrEmpty(directory))
        {
            if (string.Equals(fileSystem.Path.GetFileName(directory), STEAM_APPS_FOLDER, StringComparison.OrdinalIgnoreCase))
            {
                return directory;
            }

            directory = fileSystem.Path.GetDirectoryName(directory);
        }

        return null;
    }
}
