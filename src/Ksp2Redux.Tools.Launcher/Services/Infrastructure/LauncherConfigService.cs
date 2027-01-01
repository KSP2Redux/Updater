using System.Diagnostics.CodeAnalysis;
using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

public class LauncherConfigService : ILauncherConfigService
{
    public event Action? ConfigSaved;
    private readonly IFileSystem _fileSystem;
    private readonly IEnvironmentProvider _environmentProvider;
    private readonly IMessageBoxService _messageBoxService;
    private readonly ILogService _log;
    private bool _showingSaveFailureDialog;

    public LauncherConfig Config { get; set; }
    public bool IsReadOnly { get; }
    private readonly JsonSerializerOptions StorageOptions = new() { WriteIndented = true };

    private const string LauncherConfigJson = "redux-launcher-config.json";

    public LauncherConfigService(IFileSystem fileSystem, IEnvironmentProvider environmentProvider,
        IMessageBoxService messageBoxService, ILogService log, IOperatingSystemService? operatingSystem = null, bool readOnly = false)
    {
        _fileSystem = fileSystem;
        _environmentProvider = environmentProvider;
        _messageBoxService = messageBoxService;
        _log = log;
        IsReadOnly = readOnly;
        GetOrCreateCurrentConfig(_fileSystem, operatingSystem ?? new OperatingSystemService());
    }

    [MemberNotNull(nameof(Config))]
    private void GetOrCreateCurrentConfig(IFileSystem fileSystem, IOperatingSystemService operatingSystem)
    {
        var storageDir = GetLocalStorageDirectory();
        if (!IsReadOnly)
            _fileSystem.Directory.CreateDirectory(storageDir);
        var configFilePath = GetConfigFilePath();
        _log.Info($"Loading launcher config from {configFilePath}");

        LauncherConfig? config = null;

        try
        {
            config = JsonSerializer.Deserialize<LauncherConfig>(fileSystem.File.ReadAllText(configFilePath));
            if (config is null)
            {
                _log.Warn($"Config file deserialized to null at {configFilePath}. Using default settings.");
                BackUpUnreadableConfig(fileSystem, configFilePath);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _log.Info($"No launcher config at {configFilePath} yet. Using default settings.");
        }
        // Only unreadable content counts as corrupt. A file held by an antivirus scan or a sync tool
        // is still the player's config, and replacing it would lose every install profile.
        catch (JsonException ex)
        {
            _log.Warn($"Could not deserialize launcher config at {configFilePath} ({ex.Message}). Using default settings.");
            BackUpUnreadableConfig(fileSystem, configFilePath);
        }

        if (config is null)
        {
            Config = new(configFilePath);
            if (IsReadOnly) return;
            Save();
            _log.Info("Fresh launcher config written to disk.");
        }
        else
        {
            Config = config;
            Config.StoragePath = configFilePath;
            bool didMigrate = RepairNullEntries();
            _log.Info($"Launcher config loaded. Installs={Config.Ksp2Installs.Count}, Feeds={Config.Feeds.Count}, ActiveInstall={Config.ActiveKsp2InstallId}");
            didMigrate |= MigrateLegacySingleInstall(storageDir);
            if (operatingSystem.IsLinux())
                didMigrate |= MigrateLinuxSteamAliases(storageDir);
            didMigrate |= MigratePublicFeeds();
            didMigrate |= ClampDownloadConcurrency();
            if (didMigrate && !IsReadOnly)
            {
                _log.Info("Launcher config migrated to the current schema.");
                Save();
            }
        }
    }

    private bool RepairNullEntries()
    {
        // JSON null bypasses the property initializers. An explicitly empty feed list is valid.
        bool repaired = Config.Ksp2Installs is null || Config.Feeds is null;
        Config.Ksp2Installs ??= [];
        Config.Feeds ??= new LauncherConfig().Feeds;
        repaired |= Config.Ksp2Installs.RemoveAll(entry => entry is null) != 0;
        repaired |= Config.Feeds.RemoveAll(feed => feed is null) != 0;
        if (!repaired)
            return false;

        if (Config.Ksp2Installs.Count == 0)
            Config.ActiveKsp2InstallId = null;
        _log.Warn("Recovered null install or feed entries in the launcher config.");
        BackUpUnreadableConfig(_fileSystem, Config.StoragePath, overwrite: false);
        return true;
    }

    private void BackUpUnreadableConfig(IFileSystem fileSystem, string configFilePath, bool overwrite = true)
    {
        if (IsReadOnly) return;
        var backup = $"{configFilePath}.bak";
        try
        {
            if (!overwrite && fileSystem.File.Exists(backup))
                return;
            fileSystem.File.Copy(configFilePath, backup, overwrite);
            _log.Warn($"Kept a copy of the unreadable launcher config at {backup}");
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not keep a copy of the unreadable launcher config at {backup} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private bool MigratePublicFeeds()
    {
        bool didMigrate = false;
        foreach (var feed in Config.Feeds)
        {
            if (feed.PublicChannel is null)
                continue;

            string r2Url = $"{LauncherConfig.R2_MANIFEST_BASE_URL}/{feed.Filename}";
            string githubUrl = $"{LauncherConfig.GITHUB_MANIFEST_BASE_URL}/{feed.Filename}";
            if (!string.Equals(feed.R2ManifestUrl, r2Url, StringComparison.Ordinal))
            {
                feed.R2ManifestUrl = r2Url;
                didMigrate = true;
            }
            if (!string.Equals(feed.GitHubManifestUrl, githubUrl, StringComparison.Ordinal))
            {
                feed.GitHubManifestUrl = githubUrl;
                didMigrate = true;
            }
        }

        return didMigrate;
    }

    private bool ClampDownloadConcurrency()
    {
        int clamped = Math.Clamp(Config.MaxConcurrentChunkDownloads, 1, 8);
        if (Config.MaxConcurrentChunkDownloads == clamped)
            return false;

        Config.MaxConcurrentChunkDownloads = clamped;
        return true;
    }

    // A profile listed by a read-only command must keep its ID until the first writer
    // saves it. A restored old config must never adopt an earlier profile's storage.
    private Guid LegacyProfileId(string storage, string exePath)
    {
        string? root = _fileSystem.Path.GetDirectoryName(exePath);
        string? parent = string.IsNullOrEmpty(root) ? null : _fileSystem.Path.GetDirectoryName(root);
        for (int attempt = 0; ; attempt++)
        {
            byte[] key = Encoding.UTF8.GetBytes($"{storage}\0{exePath}\0{attempt}");
            var id = new Guid(SHA256.HashData(key).AsSpan(0, 16));
            if (_fileSystem.Path.Exists(_fileSystem.Path.Combine(storage, "full-source-v1", id.ToString("N"))))
                continue;
            if (parent is not null && _fileSystem.Path.Exists(_fileSystem.Path.Combine(parent, $".redux-fullsource-{id:N}")))
                continue;
            return id;
        }
    }

    private bool MigrateLegacySingleInstall(string storage)
    {
        var didMigrate = false;
        if (Config.Ksp2Installs.Count == 0 && !string.IsNullOrWhiteSpace(Config.Ksp2InstallPath))
        {
            var entry = new Ksp2InstallEntry
            {
                Id = LegacyProfileId(storage, Config.Ksp2InstallPath),
                ExePath = Config.Ksp2InstallPath,
                ReleaseChannel = string.IsNullOrEmpty(Config.ReleaseChannel) ? "beta" : Config.ReleaseChannel,
                LastInstalledVersion = Config.LastInstalledVersion,
                Name = DeriveDefaultInstallName(Config.Ksp2InstallPath),
                LaunchThroughSteam = Config.LaunchThroughSteam,
                SteamAppId = string.IsNullOrEmpty(Config.SteamAppId) ? "954850" : Config.SteamAppId,
                LaunchArguments = Config.LaunchArguments
            };
            Config.Ksp2Installs.Add(entry);
            Config.ActiveKsp2InstallId = entry.Id;
            Config.Ksp2InstallPath = "";
            Config.LastInstalledVersion = null;
            didMigrate = true;
        }

        if (Config.Ksp2Installs.Count > 0 &&
            (Config.ActiveKsp2InstallId is null ||
             Config.Ksp2Installs.TrueForAll(e => e.Id != Config.ActiveKsp2InstallId)))
        {
            Config.ActiveKsp2InstallId = Config.Ksp2Installs[0].Id;
            didMigrate = true;
        }

        return didMigrate;
    }

    private bool MigrateLinuxSteamAliases(string storage)
    {
        bool changed = false;
        foreach (var entry in Config.Ksp2Installs)
        {
            string physical = Ksp2DetectorService.ResolveLinuxSteamAlias(_fileSystem, _environmentProvider, entry.ExePath, _log);
            if (physical == entry.ExePath)
                continue;
            // A coordinator may already hold the reservation even before it publishes a catalog.
            if (_fileSystem.Path.Exists(_fileSystem.Path.Combine(storage, "full-source-v1", entry.Id.ToString("N"))) ||
                _fileSystem.Path.Exists(_fileSystem.Path.Combine(_fileSystem.Path.GetDirectoryName(physical)!, ".redux-transaction.active")))
                continue;
            entry.PreviousSteamExePath = entry.ExePath;
            entry.ExePath = physical;
            changed = true;
        }
        return changed;
    }

    public string? GetPreviousSteamExePath(Ksp2InstallEntry entry)
    {
        if (entry.PreviousSteamExePath is not { } previous || previous == entry.ExePath)
            return null;
        return Ksp2DetectorService.ResolveLinuxSteamAlias(_fileSystem, _environmentProvider, previous, _log) == entry.ExePath
            ? previous : null;
    }

    public static string DeriveDefaultInstallName(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return "KSP2";
        var trimmed = exePath.TrimEnd('/', '\\');
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        if (lastSep <= 0) return "KSP2";
        var dir = trimmed[..lastSep];
        var prevSep = dir.LastIndexOfAny(['/', '\\']);
        var leaf = prevSep < 0 ? dir : dir[(prevSep + 1)..];
        return string.IsNullOrEmpty(leaf) ? "KSP2" : leaf;
    }
    
    // Called directly from dozens of UI property-changed callbacks (renaming an install, toggling a
    // checkbox, etc.) via Ksp2InstallService, so a transient I/O failure here (AppData briefly
    // unreachable - a OneDrive redirect, a USB drive, a network share) must never throw back into a
    // data-binding callback and crash the whole app. Report and swallow instead.
    public void Save() => TrySave();

    /// <inheritdoc />
    public bool TrySave()
    {
        if (IsReadOnly) return false;
        try
        {
            var directory = _fileSystem.Path.GetDirectoryName(Config.StoragePath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException($"Could not determine config directory from storage path '{Config.StoragePath}'.");

            _fileSystem.Directory.CreateDirectory(directory);
            var temporary = $"{Config.StoragePath}.tmp";
            _fileSystem.File.WriteAllText(temporary, JsonSerializer.Serialize(Config, StorageOptions));
            _fileSystem.File.Move(temporary, Config.StoragePath, overwrite: true);
            _log.Info($"Launcher config saved to {Config.StoragePath}");
            ConfigSaved?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to save launcher config to {Config.StoragePath}", ex);
            ReportSaveFailure(ex);
            return false;
        }
    }

    private void ReportSaveFailure(Exception ex)
    {
        if (_showingSaveFailureDialog) return;
        _showingSaveFailureDialog = true;
        try
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    // The config is read before the container finishes, so this service reads the shared localization.
                    await _messageBoxService.ShowMessageBoxAsOwnedAsync(LocalizationService.Default["Config.SaveFailed.Title"],
                        LocalizationService.Default.Format("Config.SaveFailed.Message", ex.Message, Config.StoragePath),
                        windowStartupLocation: WindowStartupLocation.CenterOwner);
                }
                finally
                {
                    _showingSaveFailureDialog = false;
                }
            });
        }
        catch (Exception dispatchEx)
        {
            _log.Error("Could not show save-failure dialog.", dispatchEx);
            _showingSaveFailureDialog = false;
        }
    }

    private string GetConfigFilePath()
    {
        return _fileSystem.Path.Combine(GetLocalStorageDirectory(), LauncherConfigJson);
    }

    public string GetLocalStorageDirectory()
    {
        return LocalStoragePaths.GetLocalStorageDirectory(_fileSystem, _environmentProvider);
    }
}
