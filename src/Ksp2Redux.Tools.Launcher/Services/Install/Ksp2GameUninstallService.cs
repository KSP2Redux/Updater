using System.IO.Abstractions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

/// <summary>How a KSP2 install can be removed.</summary>
public enum Ksp2GameRemovalKind
{
    /// <summary>The folder is a KSP2 install the launcher can delete itself.</summary>
    DeleteFolder,

    /// <summary>The install belongs to a Steam library and must be uninstalled through Steam.</summary>
    UninstallThroughSteam,

    /// <summary>The folder is already gone.</summary>
    Missing,

    /// <summary>The folder does not look like a KSP2 install.</summary>
    NotAGameFolder,

    /// <summary>
    /// A shared Steam folder, transaction or backup prevents removal.
    /// </summary>
    Protected
}

/// <summary>The outcome of inspecting a KSP2 install for removal.</summary>
/// <param name="Kind">How the game can be removed.</param>
/// <param name="Folder">The install folder, the one holding KSP2_x64.exe.</param>
/// <param name="ProtectionReason">The reason the folder is protected, or null.</param>
public sealed record Ksp2GameRemoval(Ksp2GameRemovalKind Kind, string Folder, string? ProtectionReason = null);

public interface IKsp2GameUninstallService
{
    /// <summary>
    /// Works out how the game at <paramref name="exePath"/> can be removed, without changing anything.
    /// </summary>
    Ksp2GameRemoval Inspect(string exePath);

    /// <summary>
    /// Deletes the install folder of a <see cref="Ksp2GameRemovalKind.DeleteFolder"/> removal.
    /// </summary>
    /// <exception cref="InvalidOperationException">The removal is of any other kind.</exception>
    /// <exception cref="IOException">Thrown when the folder can no longer be deleted directly.</exception>
    Task DeleteAsync(Ksp2GameRemoval removal);
}

/// <summary>
/// Removes KSP2 installs from disk. Saves live in the game data folder and are kept.
/// </summary>
public class Ksp2GameUninstallService(IFileSystem fileSystem, ILogService log,
    IInstallationStateService installationStateService) : IKsp2GameUninstallService
{
    private const string DATA_FOLDER_NAME = "KSP2_x64_Data";
    private const string STEAM_APP_MANIFEST = "appmanifest_954850.acf";
    private const int MAX_UNKNOWN_ENTRIES = 10;

    // Top-level entries of stock Steam, Epic and portable installs, of Redux, and of the BepInEx/SpaceWarp loader.
    private static readonly HashSet<string> KnownEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        Ksp2Install.KSP2_EXE_NAME, DATA_FOLDER_NAME, "UnityPlayer.dll", "UnityCrashHandler64.exe", "MonoBleedingEdge",
        "PDLauncher", "KSP2_x64_BackUpThisFolder_ButDontShipItWithYourGame", ".egstore", "prepatched.nodelete",
        "uninstall.zip", "Redux", "UninstallTemp", "mods", "Ksp2.log", "redux.log", "redux.log.old",
        "BepInEx", "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt",
    };

    internal static bool IsKnownGameEntry(string name) => KnownEntries.Contains(name);

    public Ksp2GameRemoval Inspect(string exePath)
    {
        string? folder = string.IsNullOrWhiteSpace(exePath) ? null : fileSystem.Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(folder) || !fileSystem.Directory.Exists(folder))
            return new Ksp2GameRemoval(Ksp2GameRemovalKind.Missing, folder ?? string.Empty);

        var removal = InspectFolder(NormalizeFolder(folder));
        if ((removal.Kind is Ksp2GameRemovalKind.DeleteFolder or Ksp2GameRemovalKind.UninstallThroughSteam) &&
            installationStateService.Inspect(removal.Folder).LegacyMutationBlockReason is { } reason)
            return new Ksp2GameRemoval(Ksp2GameRemovalKind.Protected, removal.Folder, reason);
        return removal;
    }

    private string NormalizeFolder(string folder) =>
        fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(folder));

    private Ksp2GameRemoval InspectFolder(string folder)
    {
        // A loose copy can have both game markers directly beside other games' folders.
        if (IsSteamApps(folder) || SteamAppsForCommon(folder) is not null)
            return SharedSteamFolder(folder);

        string? parent = fileSystem.Path.GetDirectoryName(folder);
        if (parent is null || !fileSystem.File.Exists(fileSystem.Path.Combine(folder, Ksp2Install.KSP2_EXE_NAME)) ||
            !fileSystem.Directory.Exists(fileSystem.Path.Combine(folder, DATA_FOLDER_NAME)))
            return new Ksp2GameRemoval(Ksp2GameRemovalKind.NotAGameFolder, folder);

        // Players add their own files. A Steam library, another program or many unrelated
        // entries indicate a shared folder. Check actual names even on case-sensitive drives.
        int unknown = 0;
        bool otherProgram = false;
        foreach (string entry in fileSystem.Directory.EnumerateFileSystemEntries(folder))
        {
            string name = fileSystem.Path.GetFileName(entry);
            if (KnownEntries.Contains(name))
                continue;
            if (IsSteamApps(entry) && fileSystem.Directory.Exists(entry))
                return SharedSteamFolder(folder);
            unknown++;
            otherProgram |= string.Equals(fileSystem.Path.GetExtension(name), ".exe", StringComparison.OrdinalIgnoreCase);
        }
        if (otherProgram || unknown > MAX_UNKNOWN_ENTRIES)
            return new Ksp2GameRemoval(Ksp2GameRemovalKind.NotAGameFolder, folder);

        bool steam = SteamAppsForCommon(parent) is { } steamApps &&
            fileSystem.File.Exists(fileSystem.Path.Combine(steamApps, STEAM_APP_MANIFEST));
        return new Ksp2GameRemoval(steam ? Ksp2GameRemovalKind.UninstallThroughSteam : Ksp2GameRemovalKind.DeleteFolder, folder);
    }

    private static Ksp2GameRemoval SharedSteamFolder(string folder) =>
        new(Ksp2GameRemovalKind.Protected, folder, LocalizationService.Default.Format("Settings.UninstallKsp2.SteamLibrary", folder));

    private bool IsSteamApps(string? folder) =>
        string.Equals(fileSystem.Path.GetFileName(folder), "steamapps", StringComparison.OrdinalIgnoreCase);

    private string? SteamAppsForCommon(string folder)
    {
        if (!string.Equals(fileSystem.Path.GetFileName(folder), "common", StringComparison.OrdinalIgnoreCase))
            return null;

        string? parent = fileSystem.Path.GetDirectoryName(folder);
        return IsSteamApps(parent) ? parent : null;
    }

    public async Task DeleteAsync(Ksp2GameRemoval removal)
    {
        if (removal.Kind != Ksp2GameRemovalKind.DeleteFolder)
            throw new InvalidOperationException($"A {removal.Kind} removal cannot be deleted by the launcher.");

        string folder = NormalizeFolder(removal.Folder);
        await Task.Run(() =>
        {
            // Confirmation and the read-only pass can each take time. Check the layout before
            // touching attributes and again before removing the tree, without rereading the backup.
            RequireStandaloneGame(folder);
            installationStateService.EnsureLegacyMutationAllowed(folder);
            log.Info($"Deleting KSP2 install at {folder}.");

            // Directory.Delete refuses read-only files on Windows.
            foreach (var file in fileSystem.Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var attributes = fileSystem.File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    fileSystem.File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }

            RequireStandaloneGame(folder);
            fileSystem.Directory.Delete(folder, recursive: true);
        });
        log.Info($"Deleted KSP2 install at {folder}.");
    }

    private void RequireStandaloneGame(string folder)
    {
        if (InspectFolder(folder).Kind != Ksp2GameRemovalKind.DeleteFolder)
            throw LocalizationService.Default.Message("Settings.UninstallKsp2.FolderChanged", folder)
                .ToException(message => new IOException(message)
                    { Data = { [FullSourceInstallationService.RECOVERY_GUIDANCE] = true } });
    }
}
