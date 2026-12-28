using System.Diagnostics;
using System.IO.Abstractions;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using MsBox.Avalonia.Enums;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Launcher.Services.Feeds;


public interface IUpdateService
{

    public Task<bool> CheckAndPerformUpdateAsync();

    /// <summary>
    /// Ask the user to download the launcher themselves, and open the releases page.
    /// </summary>
    /// <returns>A task that completes when the user closes the message.</returns>
    Task ShowManualDownloadAsync();

    event Action<bool>? DownloadingChanged;
}

/// <summary>
/// Service for checking updates to the launcher specifically, will use the AssemblyVersion property
/// </summary>
public class UpdateService : IUpdateService
{
    public event Action<bool>? DownloadingChanged;

    internal const double UPDATE_DIALOG_MSBOX_MAX_HEIGHT = 730;

    private HttpClient _http;
    private string _owner;
    private string _repo;
    private Version? _version;
    private IFileSystem _fileSystem;
    private IEnvironmentProvider _environmentProvider;
    private IAssemblyService _assemblyService;
    private ILauncherConfigService _launcherConfigService;
    private IMessageBoxService _messageBoxService;
    private ILogService _log;
    private readonly IInstallationStateService _installationStateService;
    private readonly InstallCleanupQueue? _cleanup;

    private static bool _isSingleFile;
    private bool _checkInProgress;
    private bool _blockedMessageShown;

    private class GitHubReleaseAsset
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }

    private class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("assets")] public GitHubReleaseAsset[] Assets { get; set; } = [];
        [JsonPropertyName("body")] public string? Body { get; set; }
    }

    // Release notes are commonly edited on GitHub after the build was already tagged and uploaded,
    // so this is built fresh from whatever the release currently says rather than anything baked in
    // at build time. Pure and dependency-free so it's unit-testable without standing up the whole service.
    public static string BuildUpdateFoundMessage(Version newVersion, string? releaseNotes, string actionMessageKey = "Update.ActionMessage")
    {
        var actionMessage = Loc[actionMessageKey];

        // The body is markdown meant for the releases page. This dialog is a plain text control, so
        // it gets the words without the markup, and without the part of the page aimed at someone
        // choosing which file to download.
        var plain = ReleaseNotesFormatter.ToPlainText(releaseNotes);

        if (string.IsNullOrWhiteSpace(plain))
        {
            return Loc.Format("Update.WhatsNew.NoNotes", newVersion, actionMessage);
        }

        return Loc.Format("Update.WhatsNew.WithNotes", newVersion, plain.Trim(), actionMessage);
    }

    // The message builder is static and public, so this reads the shared service.
    private static ILocalizationService Loc => LocalizationService.Default;

    public UpdateService(ILauncherConfigService launcherConfigService, IFileSystem fileSystem, IEnvironmentProvider environmentProvider, IAssemblyService assemblyService, IMessageBoxService messageBoxService, ILogService log, IInstallationStateService installationStateService, InstallCleanupQueue? cleanup = null)
    {
        _installationStateService = installationStateService;
        _cleanup = cleanup;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(
            new ProductHeaderValue("Ksp2Redux.Tools.Launcher", assemblyService.GetName().Version?.ToString() ?? "0.0.0")));
        _fileSystem = fileSystem;
        _environmentProvider = environmentProvider;
        _assemblyService = assemblyService;
        _messageBoxService = messageBoxService;
        _launcherConfigService = launcherConfigService;
        _log = log;
        _version = assemblyService.GetVersion();
        var uri = new Uri(launcherConfigService.Config.LauncherRepo.TrimEnd('/'));
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        _owner = parts[0];
        _repo = parts[1];
#pragma warning disable IL3000
        _isSingleFile = string.IsNullOrEmpty(_assemblyService.GetEntryAssembly()?.Location);
#pragma warning restore IL3000
        _log.Info($"UpdateService initialized. Repo={_owner}/{_repo}, Version={_version}, SingleFile={_isSingleFile}");
    }

    /// <summary>
    /// Checks for an update from the provided GitHub repository, and downloads and installs it later
    /// </summary>
    /// <returns>Whether game installs and updates can remain enabled.</returns>
    public async Task<bool> CheckAndPerformUpdateAsync()
    {
        // Called on a 10-minute timer as well as at startup and from a manual button. If a check
        // (and its "Update Found" dialog) is still awaiting a response, skip instead of stacking
        // another dialog on top - left running overnight this used to pile up dozens of them.
        if (_checkInProgress)
        {
            _log.Info("An update check is already in progress, skipping this one.");
            return true;
        }
        _checkInProgress = true;
        try
        {
            if (!CanReplaceLauncher())
                return true;

            return await CheckAndPerformUpdateCoreAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            _log.Warn($"Launcher self-update was blocked: {ex.Message}");
            return false;
        }
        finally
        {
            _checkInProgress = false;
        }
    }

    private bool CanReplaceLauncher()
    {
        try
        {
            _installationStateService.EnsureSelfUpdateAllowed(_launcherConfigService.Config);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FilesInUseException or UnauthorizedAccessException or NotSupportedException)
        {
            // Launcher replacement checks every profile. Install plans enforce recovery for their own target folder.
            _log.Warn(ex.Message);
            if (ex is InvalidDataException)
                ShowBlockedOnce(ex.Message);
            return false;
        }
    }

    private void ShowBlockedOnce(string message)
    {
        if (_blockedMessageShown)
            return;
        _blockedMessageShown = true;
        // Not awaited: startup must not wait for the user to close the box.
        _ = ShowBlockedAsync(message);
    }

    private async Task ShowBlockedAsync(string message)
    {
        try
        {
            await _messageBoxService.ShowMessageBoxAsOwnedAsync(Loc["Main.StartupError.Title"], message,
                windowStartupLocation: WindowStartupLocation.CenterOwner);
        }
        catch (Exception ex)
        {
            _log.Error("Could not show why the launcher update check is blocked.", ex);
        }
    }

    private async Task<bool> CheckAndPerformUpdateCoreAsync()
    {
        var isMacOS = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        var releasesUrl = $"https://api.github.com/repos/{_owner}/{_repo}/releases";
        _log.Info($"Checking for launcher updates from {releasesUrl} (current version {_version}).");

        GitHubRelease[] releases;
        try
        {
            releases = await _http.GetFromJsonAsync<GitHubRelease[]>(releasesUrl) ?? [];
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to fetch releases from {releasesUrl}. Skipping update check.", ex);
            return true;
        }
        _log.Info($"GitHub returned {releases.Length} release(s).");

        var matchingReleases = releases.Where(r => r.TagName.StartsWith("updater-v") && !r.Prerelease)
            .Select(r =>
            {
                var versionPart = r.TagName.Replace("updater-v", "");
                return Version.TryParse(versionPart, out var v) ? new { Release = r, Version = v } : null;
            })
            .Where(v => v != null)
            .OrderByDescending(v => v!.Version)
            .ToList();

        if (matchingReleases.Count == 0)
        {
            _log.Warn("No releases matching the 'updater-v' tag prefix were found. Nothing to update to.");
            return true;
        }

        var latestRelease = matchingReleases.FirstOrDefault();
        _log.Info($"Latest available updater release: v{latestRelease!.Version} (current: {_version}).");

        if (latestRelease.Version > _version)
        {
            _log.Info($"Update available: v{latestRelease.Version}.");

            // Validate the release is actually installable BEFORE prompting. The CI workflow used
            // to create the release visibly and then upload the (large) platform binaries, so a
            // check landing in that window saw the new version with no usable asset yet - and
            // clicking OK on the dialog silently did nothing (reported as "won't update on first
            // click of ok"). An incomplete release is treated as not-yet-published: skip quietly
            // and let the next periodic check pick it up once its files are all there.
            // macOS matches on the extension because the CLI's asset also contains "macos".
            var platformKeyword = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" : isMacOS ? ".dmg" : "linux";
            var asset = latestRelease.Release.Assets
                .FirstOrDefault(a => a.Name.Contains(platformKeyword, StringComparison.OrdinalIgnoreCase));
            const string sha256Prefix = "sha256:";
            if (asset == null || asset.Digest?.StartsWith(sha256Prefix, StringComparison.OrdinalIgnoreCase) != true)
            {
                _log.Warn($"Release v{latestRelease.Version} has no usable '{platformKeyword}' asset yet (missing asset or sha256 digest - still uploading?). Skipping until a later check. Available assets: {string.Join(", ", latestRelease.Release.Assets.Select(a => a.Name))}");
                return true;
            }

            // The app bundle cannot replace itself, and the unsigned dmg needs the user to approve it anyway.
            if (isMacOS)
            {
                var macResult = await _messageBoxService.ShowScrollableMessageBoxAsOwnedAsync(Loc["Update.Found.Title"],
                    BuildUpdateFoundMessage(latestRelease.Version, latestRelease.Release.Body, "Update.ActionMessage.MacOS"),
                    UPDATE_DIALOG_MSBOX_MAX_HEIGHT, ButtonEnum.OkCancel, windowStartupLocation: WindowStartupLocation.CenterOwner);
                if (macResult != ButtonResult.Ok) return false;

                _log.Info($"Opening {asset.BrowserDownloadUrl} for a manual macOS update.");
                try
                {
                    Process.Start(new ProcessStartInfo(asset.BrowserDownloadUrl) { UseShellExecute = true });
                }
                catch (Exception e)
                {
                    _log.Error($"Failed to open {asset.BrowserDownloadUrl}.", e);
                    await ShowManualDownloadAsync();
                }
                return false;
            }

            if (!_isSingleFile)
            {
                _log.Warn("Running in non-single-file build, refusing to self-update.");
                await _messageBoxService.ShowMessageBoxAsOwnedAsync(Loc["Update.Found.Title"],
                    Loc["Update.NotSingleFile.Message"],
                    windowStartupLocation: WindowStartupLocation.CenterOwner);
                return false;
            }

            var result = await _messageBoxService.ShowScrollableMessageBoxAsOwnedAsync(Loc["Update.Found.Title"],
                BuildUpdateFoundMessage(latestRelease.Version, latestRelease.Release.Body), UPDATE_DIALOG_MSBOX_MAX_HEIGHT, ButtonEnum.OkCancel,
                windowStartupLocation: WindowStartupLocation.CenterOwner);

            if (result != ButtonResult.Ok) return false;

            if (!CanReplaceLauncher())
                return true;

            _log.Info($"Selected update asset: {asset.Name}.");
            var expectedHash = asset.Digest[sha256Prefix.Length..].Trim().ToLowerInvariant();

            DownloadingChanged?.Invoke(true);
            var restartTriggered = false;
            try
            {
                _log.Info($"Downloading {asset.Name} from {asset.BrowserDownloadUrl}.");
                using var response = await _http.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync();
                var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                {
                    _log.Error($"Checksum mismatch for {asset.Name}: expected {expectedHash}, got {actualHash}");
                    await ShowManualDownloadAsync();
                    return false;
                }
                _log.Info($"Downloaded {bytes.Length} bytes for {asset.Name}, checksum verified.");

                if (!CanReplaceLauncher())
                    return true;

                var updateDir = _fileSystem.Path.Combine(_launcherConfigService.GetLocalStorageDirectory(), "update");
                var updatePath = PrepareDownloadPath(_fileSystem, updateDir, asset.Name, _environmentProvider.ProcessPath!);
                await _fileSystem.File.WriteAllBytesAsync(updatePath, bytes);
                _log.Info($"Wrote update binary to {updatePath}. Triggering restart.");

                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    var chmod = await Process.RunAsync("chmod", ["+x", updatePath]);
                    if (chmod.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"chmod +x on {updatePath} exited with code {chmod.ExitCode}.");
                    }
                }

                if (_cleanup is not null)
                    await _cleanup.DrainAsync();
                if (!CanReplaceLauncher())
                    return true;

                TriggerRestart(updatePath);
                restartTriggered = true;
            }
            catch (Exception e)
            {
                _log.Error($"Update download/install failed for {asset.Name}.", e);
                await ShowManualDownloadAsync();
                return false;
            }
            finally
            {
                if (!restartTriggered) DownloadingChanged?.Invoke(false);
            }
        }
        else
        {
            _log.Info("Launcher is already up to date.");
        }

        return true;
    }
    
    internal static string PrepareDownloadPath(IFileSystem fs, string updateDir, string assetName, string current)
    {
        // After a partial update the running launcher may be the previous download itself.
        current = fs.Path.GetFullPath(current);
        updateDir = fs.Path.GetFullPath(updateDir);
        fs.Directory.CreateDirectory(updateDir);
        foreach (var stale in fs.Directory.EnumerateFiles(updateDir))
        {
            if (LauncherInstance.SameExecutable(stale, current)) continue;
            try { fs.File.Delete(stale); } catch { }
        }
        string candidate = fs.Path.GetFullPath(fs.Path.Combine(updateDir, assetName));
        return LauncherInstance.SameExecutable(candidate, current)
            ? fs.Path.Combine(updateDir, $"redux-update-{Guid.NewGuid():N}{fs.Path.GetExtension(assetName)}")
            : candidate;
    }

    /// <inheritdoc />
    public async Task ShowManualDownloadAsync()
    {
        var repo = _launcherConfigService.Config.LauncherRepo.TrimEnd('/');
        var releasesUrl = $"{repo}/releases";
        await _messageBoxService.ShowMessageBoxAsOwnedAsync(Loc["Update.Failed.Title"],
            Loc.Format("Update.Failed.Message", releasesUrl),
            windowStartupLocation: WindowStartupLocation.CenterOwner);
        try
        {
            Process.Start(new ProcessStartInfo(releasesUrl) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            _log.Error($"Failed to open releases page {releasesUrl}.", e);
        }
    }

    private void TriggerRestart(string newFilesPath)
    {
        var whereAmI = _environmentProvider.ProcessPath!;
        var args = $"--pid {_environmentProvider.ProcessId} --exe \"{_fileSystem.Path.GetFullPath(whereAmI)}\" {Program.RenderingFlags}".TrimEnd();
        var startInfo = new ProcessStartInfo(newFilesPath, args)
        {
            UseShellExecute = false,
            WorkingDirectory = _fileSystem.Path.GetDirectoryName(newFilesPath),
            // Its own session, so the new build outlives this process and its terminal on Linux.
            StartDetached = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        };

        Process.Start(startInfo);
        _environmentProvider.Exit(0);
    }
}
