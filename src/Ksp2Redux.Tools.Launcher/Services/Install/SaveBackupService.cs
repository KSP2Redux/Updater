using System.IO.Abstractions;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

/// <summary>A zip of the player's saves and craft workspaces.</summary>
/// <param name="Path">The zip file.</param>
/// <param name="Created">When the backup was written, in local time.</param>
/// <param name="SizeBytes">The size of the zip file.</param>
public sealed record SaveBackup(string Path, DateTime Created, long SizeBytes);

public interface ISaveBackupService
{
    /// <summary>The folder the active install's backups are kept in, or null when its game data folder is unknown.</summary>
    string? BackupDirectory { get; }

    /// <summary>
    /// Zips the saves and craft workspaces from the game data folder, unless nothing changed since the newest backup
    /// of that folder. Only the newest backups of each game data folder are kept.
    /// </summary>
    /// <param name="installDir">The install about to change, used to find its game data folder. Null means the active install.</param>
    /// <param name="cancellationToken">Stops a backup of a large save folder.</param>
    /// <returns>The new backup, or null when there was nothing new to back up.</returns>
    SaveBackup? BackUp(string? installDir = null, CancellationToken cancellationToken = default);

    /// <summary>Lists the backups of the active install's game data folder, newest first.</summary>
    IReadOnlyList<SaveBackup> List();

    /// <summary>
    /// Puts back the saves and workspaces from <paramref name="backup"/> for the active install. The current ones
    /// are backed up first, and folders the backup does not contain are left alone. The caller makes sure KSP2 is
    /// not running.
    /// </summary>
    /// <exception cref="InvalidDataException">The backup is damaged or holds files outside the save folders.</exception>
    /// <exception cref="InvalidOperationException">The backup belongs to another game data folder.</exception>
    void Restore(SaveBackup backup);
}

/// <summary>
/// Backs up the player's saves before the launcher changes the game, and restores them on request.
/// </summary>
public class SaveBackupService(
    IFileSystem fileSystem,
    IZipFileService zipFileService,
    IGameDataFolderService gameDataFolderService,
    IKsp2InstallService ksp2InstallService,
    ILauncherConfigService launcherConfigService,
    IOperatingSystemService? operatingSystem = null) : ISaveBackupService
{
    // StockWorkspaces is the game's own copy, so only the folders the player writes to are kept.
    private static readonly string[] PLAYER_FOLDERS = ["Saves", "Workspaces"];
    private const int BACKUPS_KEPT = 5;
    private const string FILE_PREFIX = "saves-";
    private readonly bool _linux = fileSystem.Path.DirectorySeparatorChar == '/' &&
                                   (operatingSystem ?? new OperatingSystemService()).IsLinux();
    private bool IsUnix => fileSystem.Path.DirectorySeparatorChar == '/';

    public string? BackupDirectory => ResolveGameDataFolder(null) is { } gameData ? DirectoryFor(gameData) : null;

    public SaveBackup? BackUp(string? installDir = null, CancellationToken cancellationToken = default) =>
        ResolveGameDataFolder(installDir) is { } gameData
            ? BackUpFolder(gameData, skipWhenUnchanged: true, prune: true, cancellationToken)
            : null;

    // On Linux each Proton prefix has its own saves, so every game data folder gets its own backups. Otherwise a
    // newer backup of one folder would make another look unchanged, and a restore could cross between them.
    private string DirectoryFor(string gameData, bool legacy = false)
    {
        bool exact = _linux && !legacy;
        var full = fileSystem.Path.GetFullPath(gameData);
        var normalized = exact ? full.TrimEnd('/') : full.TrimEnd('/', '\\').ToLowerInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var key = exact ? "linux-" + hash : hash[..12];
        return fileSystem.Path.Combine(launcherConfigService.GetLocalStorageDirectory(), "save-backups", key);
    }

    // The original lowercased key can represent several different Linux folders. Keep old ZIPs
    // read-only and exclude any key another configured prefix could also have written to.
    private HashSet<string> LegacyDirectories(Ksp2InstallEntry? active, string gameData)
    {
        string? PreviousDirectory(Ksp2InstallEntry? entry)
        {
            if (entry is null || launcherConfigService.GetPreviousSteamExePath(entry) is not { } previous)
                return null;
            var old = new Ksp2InstallEntry { ExePath = previous, SteamAppId = entry.SteamAppId };
            return gameDataFolderService.Resolve(old) is { } folder ? DirectoryFor(folder, legacy: true) : null;
        }

        var directories = new HashSet<string>(StringComparer.Ordinal) { DirectoryFor(gameData, legacy: true) };
        if (PreviousDirectory(active) is { } original)
            directories.Add(original);
        foreach (var other in ksp2InstallService.Entries)
        {
            if (other == active || gameDataFolderService.Resolve(other) is not { } data || data == gameData)
                continue;
            directories.Remove(DirectoryFor(data, legacy: true));
            if (PreviousDirectory(other) is { } previous)
                directories.Remove(previous);
        }
        return directories;
    }

    private SaveBackup? BackUpFolder(string gameData, bool skipWhenUnchanged, bool prune, CancellationToken cancellationToken)
    {
        var directory = DirectoryFor(gameData);
        if (IsLinkedBackupPath(directory))
            throw new InvalidOperationException("The save backup directory is a symbolic link.");
        var files = PLAYER_FOLDERS
            .Select(folder => fileSystem.Path.Combine(gameData, folder))
            .Where(fileSystem.Directory.Exists)
            .SelectMany(folder => fileSystem.Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .ToList();
        if (files.Count == 0) return null;

        var newestChange = files.Max(file => fileSystem.File.GetLastWriteTimeUtc(file));
        if (skipWhenUnchanged && ListIn(directory).FirstOrDefault() is { } newest && newestChange < fileSystem.File.GetLastWriteTimeUtc(newest.Path)) return null;

        fileSystem.Directory.CreateDirectory(directory);
        var path = fileSystem.Path.Combine(directory, $"{FILE_PREFIX}{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.zip");
        var partial = path + ".partial";
        try
        {
            using (var stream = fileSystem.File.Create(partial))
            using (var zip = zipFileService.NewArchive(stream, ZipArchiveMode.Create, false))
            {
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entryName = fileSystem.Path.GetRelativePath(gameData, file).Replace('\\', '/');
                    using var source = fileSystem.FileStream.New(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var target = zip.CreateEntry(entryName).Open();
                    source.CopyTo(target);
                }
            }

            fileSystem.File.Move(partial, path);
        }
        catch
        {
            try { fileSystem.File.Delete(partial); } catch { }
            throw;
        }

        if (prune)
        {
            foreach (var old in ListIn(directory).Skip(BACKUPS_KEPT))
            {
                // A zip the player has open in another program stays until the next backup.
                try { fileSystem.File.Delete(old.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        return ToBackup(path);
    }

    public IReadOnlyList<SaveBackup> List()
    {
        var active = ksp2InstallService.ActiveEntry;
        if (gameDataFolderService.Resolve(active) is not { } gameData)
            return [];
        var current = ListIn(DirectoryFor(gameData));
        if (!_linux || current.Count >= BACKUPS_KEPT)
            return current;
        var previous = LegacyDirectories(active, gameData).SelectMany(ListIn)
            .OrderByDescending(backup => backup.Created).Take(BACKUPS_KEPT - current.Count);
        return current.Concat(previous).OrderByDescending(backup => backup.Created).ToList();
    }

    private bool IsLinkedBackupPath(string path) =>
        IsUnix && fileSystem.Path.Exists(path) && (fileSystem.File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private List<SaveBackup> ListIn(string directory)
    {
        if (!fileSystem.Directory.Exists(directory) || IsLinkedBackupPath(directory)) return [];
        return fileSystem.Directory.EnumerateFiles(directory, FILE_PREFIX + "*.zip")
            .Where(path => !IsLinkedBackupPath(path))
            .Select(ToBackup)
            .OrderByDescending(backup => backup.Created)
            .ToList();
    }

    public void Restore(SaveBackup backup)
    {
        var active = ksp2InstallService.ActiveEntry;
        var gameData = gameDataFolderService.Resolve(active)
                       ?? throw new InvalidOperationException("The game data folder for the active install is unknown.");
        if (!BelongsToProfile(backup, active, gameData))
        {
            throw new InvalidOperationException("The backup belongs to the saves of another install.");
        }

        fileSystem.Directory.CreateDirectory(gameData);
        var staging = fileSystem.Path.Combine(gameData, $".redux-restore-{Guid.NewGuid():N}");
        try
        {
            Extract(backup.Path, staging);

            // Never skipped: a save copied in from elsewhere keeps its old timestamp and would look unchanged.
            // Not pruned either, so restoring cannot delete the oldest backup before the player has tried this one.
            BackUpFolder(gameData, skipWhenUnchanged: false, prune: false, CancellationToken.None);

            foreach (var folder in PLAYER_FOLDERS)
            {
                var restored = fileSystem.Path.Combine(staging, folder);
                if (!fileSystem.Directory.Exists(restored)) continue;

                var current = fileSystem.Path.Combine(gameData, folder);
                var replaced = fileSystem.Path.Combine(staging, folder + ".replaced");
                if (fileSystem.Directory.Exists(current)) fileSystem.Directory.Move(current, replaced);
                try
                {
                    fileSystem.Directory.Move(restored, current);
                }
                catch
                {
                    if (fileSystem.Directory.Exists(replaced)) fileSystem.Directory.Move(replaced, current);
                    throw;
                }
            }
        }
        finally
        {
            try { fileSystem.Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    private bool BelongsToProfile(SaveBackup backup, Ksp2InstallEntry? active, string gameData)
    {
        string? directory = fileSystem.Path.GetDirectoryName(fileSystem.Path.GetFullPath(backup.Path));
        string current = fileSystem.Path.GetFullPath(DirectoryFor(gameData));
        if (!IsUnix)
            return string.Equals(directory, current, StringComparison.OrdinalIgnoreCase);
        if (directory is null || directory != current && (!_linux || !LegacyDirectories(active, gameData).Contains(directory)))
            return false;
        return !IsLinkedBackupPath(directory) && !IsLinkedBackupPath(backup.Path);
    }

    private void Extract(string zipPath, string staging)
    {
        var root = fileSystem.Path.GetFullPath(staging) + fileSystem.Path.DirectorySeparatorChar;
        try
        {
            using var stream = fileSystem.File.OpenRead(zipPath);
            using var zip = zipFileService.NewArchive(stream, ZipArchiveMode.Read, false);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                var target = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(staging, entry.FullName));
                var topFolder = entry.FullName.Split('/', '\\')[0];
                if (!target.StartsWith(root, StringComparison.Ordinal) || !PLAYER_FOLDERS.Contains(topFolder))
                {
                    throw new InvalidDataException($"The backup holds a file outside the save folders: {entry.FullName}");
                }

                fileSystem.Directory.CreateDirectory(fileSystem.Path.GetDirectoryName(target)!);
                using var source = entry.Open();
                using var output = fileSystem.File.Create(target);
                source.CopyTo(output);
            }
        }
        catch (Exception e) when (e is not InvalidDataException)
        {
            throw new InvalidDataException($"The backup {fileSystem.Path.GetFileName(zipPath)} could not be read: {e.Message}", e);
        }
    }

    private string? ResolveGameDataFolder(string? installDir)
    {
        if (installDir is null)
            return gameDataFolderService.Resolve(ksp2InstallService.ActiveEntry);
        var matches = ksp2InstallService.Entries.Where(entry => IsInstallOf(entry, installDir));
        // A Mac profile selects either native saves or Wine. Only the exact requested
        // install can select that runtime, including on case-sensitive APFS volumes.
        if (!IsUnix)
            return gameDataFolderService.Resolve(matches.FirstOrDefault() ?? ksp2InstallService.ActiveEntry);
        return matches.Take(2).ToArray() is [var selected] ? gameDataFolderService.Resolve(selected) : null;
    }

    private bool IsInstallOf(Ksp2InstallEntry entry, string installDir) =>
        !string.IsNullOrWhiteSpace(entry.ExePath) && fileSystem.Path.GetDirectoryName(entry.ExePath) is { } directory &&
        string.Equals(
            fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(directory)),
            fileSystem.Path.TrimEndingDirectorySeparator(fileSystem.Path.GetFullPath(installDir)),
            IsUnix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private SaveBackup ToBackup(string path)
    {
        var info = fileSystem.FileInfo.New(path);
        return new SaveBackup(path, info.LastWriteTime, info.Length);
    }
}
