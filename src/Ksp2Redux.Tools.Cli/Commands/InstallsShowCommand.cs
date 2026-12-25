using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Shows every setting of one install profile.
/// </summary>
public sealed class InstallsShowCommand : ReduxCommand<InstallsShowSettings>
{
    /// <inheritdoc />
    protected override Task<int> RunAsync(
        CliContext context,
        InstallsShowSettings settings,
        CancellationToken cancellationToken)
    {
        var entry = context.ResolveInstallEntry(settings.Install);
        if (entry is null)
        {
            return Task.FromResult(context.FailInstallNotFound(settings.Install));
        }

        var install = context.ReadInstall(entry.ExePath);
        var active = context.InstallService.ActiveEntry?.Id == entry.Id;
        var version = install?.GameVersion is null ? null : CliContext.FormatVersion(install.GameVersion);
        var steamLaunchApplies = !context.OperatingSystemService.IsMacOS();
        var nativeAvailable = context.OperatingSystemService.IsNativeMacOS() && install?.FindNativeMacExecutable() is not null;

        context.Output.Payload(
            new
            {
                ok = true,
                id = entry.Id,
                name = entry.Name,
                active,
                exePath = entry.ExePath,
                valid = install is { IsValid: true },
                distribution = install?.Distribution.ToString(),
                version,
                channel = entry.ReleaseChannel,
                launchArguments = entry.LaunchArguments,
                graphicsJobs = !entry.DisableGraphicsJobs,
                keepStockBackup = entry.KeepStockBackup,
                stockSource = entry.StockSourceFolder,
                steamLaunch = entry.LaunchThroughSteam,
                nativeLaunch = entry.LaunchNatively,
                nativeAvailable,
                steamAppId = entry.SteamAppId,
            },
            () =>
            {
                context.Output.Result(entry.Name);
                Row(context, "id", entry.Id.ToString());
                Row(context, "active", active ? "yes" : "no");
                Row(context, "path", entry.ExePath);
                Row(context, "state", install is { IsValid: true } ? install.Distribution.ToString() : "not a valid KSP2 install");
                Row(context, "version", version ?? "(unknown)");
                Row(context, "channel", ReleaseChannels.DisplayName(entry.ReleaseChannel));
                var arguments = string.IsNullOrWhiteSpace(entry.LaunchArguments) ? "(none)" : entry.LaunchArguments;
                Row(context, "launch args", steamLaunchApplies && entry.LaunchThroughSteam ? $"{arguments} (not used while launching via Steam)" : arguments);
                Row(context, "keep stock backup", entry.KeepStockBackup ? "on" : "off");
                if (entry.StockSourceFolder is { } source) Row(context, "stock source", source);
                var jobs = entry.DisableGraphicsJobs ? "off" : "on";
                Row(context, "graphics jobs", !steamLaunchApplies && entry.LaunchNatively ? $"{jobs} (Wine only)" : jobs);
                Row(context, "steam launch", !steamLaunchApplies ? "not used on macOS"
                    : entry.LaunchThroughSteam ? $"on (app {entry.SteamAppId})" : "off");
                if (!steamLaunchApplies)
                    Row(context, "native launch", entry.LaunchNatively
                        ? nativeAvailable ? "on" : "on (unavailable, repair or use --native-launch off for Wine)"
                        : nativeAvailable ? "off (Wine)" : "off (Wine, no native player available)");
            });

        return Task.FromResult(ExitCode.SUCCESS);
    }

    private static void Row(CliContext context, string label, string value) =>
        context.Output.Result($"  {$"{label}:",-15}{value}");
}
