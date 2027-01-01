using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Changes an install profile's path and launch settings.
/// </summary>
public sealed class InstallsSetCommand : ReduxCommand<InstallsSetSettings>
{
    protected override bool ChangesConfig => true;

    /// <inheritdoc />
    protected override Task<int> RunAsync(
        CliContext context,
        InstallsSetSettings settings,
        CancellationToken cancellationToken)
    {
        if (settings is { Path: null, Arguments: null, ClearArguments: false, GraphicsJobs: null, SteamLaunch: null,
            NativeLaunch: null, SteamAppId: null, KeepStockBackup: null, StockSource: null })
        {
            return Task.FromResult(context.Output.Fail(
                ExitCode.USAGE_ERROR,
                "Nothing to change. Pass at least one of --path, --args, --clear-args, --graphics-jobs, --steam-launch, --native-launch, --steam-app-id, --keep-stock-backup or --stock-source."));
        }

        if (settings is { ClearArguments: true, Arguments: not null })
        {
            return Task.FromResult(context.Output.Fail(ExitCode.USAGE_ERROR, "Pass --args or --clear-args, not both."));
        }

        var arguments = settings.ClearArguments ? "" : settings.Arguments?.Trim();

        if (!CliSwitch.TryParse(settings.GraphicsJobs, out var graphicsJobs)
            || !CliSwitch.TryParse(settings.SteamLaunch, out var steamLaunch)
            || !CliSwitch.TryParse(settings.NativeLaunch, out var nativeLaunch)
            || !CliSwitch.TryParse(settings.KeepStockBackup, out var keepStockBackup))
        {
            return Task.FromResult(context.Output.Fail(ExitCode.USAGE_ERROR, "--graphics-jobs, --steam-launch, --native-launch and --keep-stock-backup take on or off."));
        }

        var steamAppId = settings.SteamAppId?.Trim();
        if (steamAppId is not null && (steamAppId.Length == 0 || !steamAppId.All(char.IsAsciiDigit)))
        {
            return Task.FromResult(context.Output.Fail(ExitCode.USAGE_ERROR, "--steam-app-id must be a number."));
        }

        var entry = context.ResolveInstallEntry(settings.Install);
        if (entry is null)
        {
            return Task.FromResult(context.FailInstallNotFound(settings.Install));
        }

        string? exePath = null;
        var install = context.InstallService.Ksp2;
        if (settings.Path is not null)
        {
            exePath = context.ResolveExePath(settings.Path);
            install = context.ReadInstall(exePath);
            if (install is not { IsValid: true })
            {
                return Task.FromResult(context.Output.Fail(ExitCode.INSTALL_NOT_FOUND, $"{exePath} is not a KSP2 install."));
            }
        }

        if (nativeLaunch == true && (!context.OperatingSystemService.IsNativeMacOS() || install?.FindNativeMacExecutable() is null))
        {
            return Task.FromResult(context.Output.Fail(ExitCode.USAGE_ERROR,
                "--native-launch on requires Apple Silicon and an installed KSP2.app with its Mac game files."));
        }

        string? stockSource = null;
        if (settings.StockSource is { } folder)
        {
            stockSource = FullSourcePreparationService.ResolveStockSourceFolder(context.FileSystem, folder,
                context.FileSystem.Path.GetDirectoryName(exePath ?? entry.ExePath));
            if (stockSource is null)
                return Task.FromResult(context.Output.Fail(ExitCode.USAGE_ERROR,
                    LocalizationService.Default.Message("Install.StockSource.InvalidFolder").English));
        }

        var service = context.InstallService;
        if (exePath is not null)
        {
            service.UpdateInstallExePath(entry.Id, exePath);
        }

        if (graphicsJobs is { } jobsOn)
        {
            service.UpdateInstallDisableGraphicsJobs(entry.Id, !jobsOn);
        }

        if (arguments is not null)
        {
            entry.LaunchArguments = arguments;
        }

        if (steamLaunch is { } steamOn)
        {
            entry.LaunchThroughSteam = steamOn;
        }

        if (nativeLaunch is { } nativeOn && nativeOn != entry.LaunchNatively)
        {
            entry.LaunchNatively = nativeOn;
            context.Output.Warn("The native Mac player and Wine use separate saves and backups. No files are moved.");
        }

        if (steamAppId is not null)
        {
            entry.SteamAppId = steamAppId;
        }

        if (keepStockBackup is { } keep)
        {
            entry.KeepStockBackup = keep;
            entry.StockBackupChoiceMade = true;
        }
        if (stockSource is not null) entry.StockSourceFolder = stockSource;
        service.NotifyInstallChanged(entry.Id);

        if (!context.ConfigPersisted(config => config.Ksp2Installs.Any(e =>
                e.Id == entry.Id
                && (exePath is null || e.ExePath == exePath)
                && (graphicsJobs is null || e.DisableGraphicsJobs == !graphicsJobs)
                && (keepStockBackup is null || (e.StockBackupChoiceMade && e.KeepStockBackup == keepStockBackup))
                && (stockSource is null || e.StockSourceFolder == stockSource)
                && (arguments is null || e.LaunchArguments == arguments)
                && (steamLaunch is null || e.LaunchThroughSteam == steamLaunch)
                && (nativeLaunch is null || e.LaunchNatively == nativeLaunch)
                && (steamAppId is null || e.SteamAppId == steamAppId))))
        {
            return Task.FromResult(context.Output.Fail(
                ExitCode.CONFIG_WRITE_FAILED,
                $"The changes could not be written to the launcher config at {context.ConfigService.Config.StoragePath}."));
        }

        if (steamLaunch == true && context.OperatingSystemService.IsMacOS())
        {
            context.Output.Warn("Steam cannot run KSP2 on macOS, so launching through Steam is ignored here.");
        }
        if (graphicsJobs is not null && context.OperatingSystemService.IsMacOS() && entry.LaunchNatively)
            context.Output.Warn("--graphics-jobs applies to Wine. The native Mac app uses its own graphics settings.");

        context.Output.Payload(
            new
            {
                ok = true,
                id = entry.Id,
                name = entry.Name,
                exePath = entry.ExePath,
                launchArguments = entry.LaunchArguments,
                graphicsJobs = !entry.DisableGraphicsJobs,
                keepStockBackup = entry.KeepStockBackup,
                stockSource = entry.StockSourceFolder,
                steamLaunch = entry.LaunchThroughSteam,
                nativeLaunch = entry.LaunchNatively,
                steamAppId = entry.SteamAppId,
            },
            () => context.Output.Result(entry.Name));

        return Task.FromResult(ExitCode.SUCCESS);
    }
}
