using System.Diagnostics;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Starts KSP2 using an install's configured launch settings.
/// </summary>
public sealed class LaunchCommand : ReduxCommand<LaunchSettings>
{
    private const string DEFAULT_STEAM_APP_ID = "954850";
    private const string GAME_OUTPUT_LOG = "game-output.log";
    private const string NATIVE_MAC_RUNTIME = "native";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);

    protected override bool ChangesConfig => true;

    /// <inheritdoc />
    protected override async Task<int> RunAsync(
        CliContext context,
        LaunchSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.NoBanner)
        {
            CliBanner.Write(context.Output);
        }

        var entry = context.ResolveInstallEntry(settings.Install);
        if (entry is null)
        {
            return context.FailInstallNotFound(settings.Install);
        }

        var install = context.InstallService.Ksp2;
        if (install is not { IsValid: true })
        {
            return context.Output.Fail(
                ExitCode.INSTALL_NOT_FOUND,
                $"'{entry.Name}' does not point at a valid KSP2 install: {entry.ExePath}");
        }

        try
        {
            context.InstallationStateService.EnsureLaunchAllowed(install.InstallDir!);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FilesInUseException or NotSupportedException or UnauthorizedAccessException)
        {
            return context.Output.Fail(ExitCode.LAUNCH_FAILED, ex.Message);
        }

        // Steam on macOS cannot run KSP2, so LaunchThroughSteam is ignored there.
        if (context.OperatingSystemService.IsMacOS() && entry.LaunchNatively)
        {
            if (!context.OperatingSystemService.IsNativeMacOS() || install.FindNativeMacExecutable() is not { } executable)
            {
                return context.Output.Fail(ExitCode.LAUNCH_FAILED,
                    $"'{entry.Name}' is set to launch natively, but {Ksp2Install.MAC_APP_NAME} is unavailable. " +
                    $"Repair the install or run 'redux-launcher-cli installs set {entry.Id} --native-launch off' to use Wine and its separate saves.");
            }
            ProcessStartInfo nativeLaunch = new(executable) { WorkingDirectory = install.InstallDir };
            if (!string.IsNullOrWhiteSpace(entry.LaunchArguments))
            {
                nativeLaunch.Arguments = entry.LaunchArguments;
            }
            var output = GameOutputPath(context);
            return await StartAndReportAsync(context, CliWineProcesses.WithOutputTo(nativeLaunch, output), install.InstallDir,
                Ksp2Install.MAC_APP_NAME, settings, NATIVE_MAC_RUNTIME, cancellationToken, $"  Game output goes to {output}");
        }

        context.InstallService.ApplyActiveInstallBootConfig();
        if (context.OperatingSystemService.IsMacOS())
        {
            return await LaunchThroughWineAsync(context, entry, install, settings, cancellationToken);
        }

        if (entry.LaunchThroughSteam)
        {
            return await LaunchThroughSteamAsync(context, entry, cancellationToken);
        }

        if (context.OperatingSystemService.IsLinux())
        {
            return context.Output.Fail(
                ExitCode.LAUNCH_FAILED,
                $"KSP2 runs on Linux through Steam's Proton. Turn on launching through Steam with 'redux-launcher-cli installs set \"{entry.Name}\" --steam-launch on' and try again.");
        }

        // A direct Windows player must not inherit the CLI pipes. Unity writes to them even at shutdown.
        ProcessStartInfo startInfo = new(install.ExePath)
        {
            WorkingDirectory = install.InstallDir,
            UseShellExecute = true
        };
        if (!string.IsNullOrWhiteSpace(entry.LaunchArguments))
        {
            startInfo.Arguments = entry.LaunchArguments;
        }

        return await StartAndReportAsync(context, startInfo, install.InstallDir, install.ExePath, settings, null, cancellationToken, null);
    }

    private static string GameOutputPath(CliContext context)
    {
        var directory = context.FileSystem.Path.Combine(context.ConfigService.GetLocalStorageDirectory(), "logs");
        context.FileSystem.Directory.CreateDirectory(directory);
        return context.FileSystem.Path.Combine(directory, GAME_OUTPUT_LOG);
    }

    private static async Task<int> LaunchThroughWineAsync(
        CliContext context,
        Ksp2InstallEntry entry,
        Ksp2Install install,
        LaunchSettings settings,
        CancellationToken cancellationToken)
    {
        if (context.WineRuntimeService.Detect() is not { } runtime)
        {
            return context.Output.Fail(
                ExitCode.LAUNCH_FAILED,
                "The Windows player needs a Windows compatibility runtime, and none was found. " +
                "Install the macOS KSP2 Redux launcher into Applications, which carries one, or install CrossOver." + NativeHint());
        }

        if (!context.WineRuntimeService.IsRosettaInstalled())
        {
            return context.Output.Fail(ExitCode.LAUNCH_FAILED, WineRuntimeService.RosettaMissingMessage + NativeHint());
        }

        string NativeHint() => context.OperatingSystemService.IsNativeMacOS() && install.FindNativeMacExecutable() is not null
            ? $" To use the installed native player and its separate saves, run 'redux-launcher-cli installs set {entry.Id} --native-launch on'."
            : "";

        try
        {
            await context.WineRuntimeService.PrepareAsync(runtime, line => context.Output.Progress(line.English), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            return context.Output.Fail(ExitCode.LAUNCH_FAILED, $"Could not set up {runtime.DisplayName}: {e.Message}");
        }

        var gameOutput = GameOutputPath(context);
        var startInfo = CliWineProcesses.WithOutputTo(
            context.WineRuntimeService.CreateLaunchInfo(runtime, install.ExePath, install.InstallDir!, entry.LaunchArguments),
            gameOutput);

        var runtimeName = runtime.Kind == WineRuntimeKind.Bundled ? "the launcher's Wine runtime" : "CrossOver";
        return await StartAndReportAsync(context, startInfo, install.InstallDir, $"{install.ExePath} through {runtimeName}", settings, runtime.DisplayName, cancellationToken,
            $"  Wine and game output goes to {gameOutput}");
    }

    private static IDisposable? AcquireLaunchLease(CliContext context, string root, CancellationToken cancellationToken)
    {
        if (!context.Output.Capabilities.ShowProgress)
            return context.InstallationStateService.AcquireLaunchLease(root, cancellationToken);

        // Limit a long check to one stderr line per tenth. Keep stdout for the launch result.
        long lastTenth = -1;
        using var clock = new InstallProgressClock(_ => { }, phase =>
        {
            if (phase.Total is not > 0) return;
            long tenth = 10L * phase.Completed / phase.Total.Value;
            if (tenth <= lastTenth) return;
            lastTenth = tenth;
            context.Output.Progress(phase.Caption);
        });
        using var scope = clock.Enter();
        return context.InstallationStateService.AcquireLaunchLease(root, cancellationToken);
    }

    private static async Task<int> StartAndReportAsync(
        CliContext context,
        ProcessStartInfo startInfo,
        string installRoot,
        string description,
        LaunchSettings settings,
        string? runtime,
        CancellationToken cancellationToken,
        string? detail)
    {
        bool handedOff = false;
        bool checkedInstall = false;
        try
        {
            using IDisposable? lease = AcquireLaunchLease(context, installRoot, cancellationToken);
            checkedInstall = true;
            cancellationToken.ThrowIfCancellationRequested();
            using Process process = context.GameProcesses.StartTracked(startInfo)
                ?? throw new InvalidOperationException("The direct game launch returned no process handle.");
            handedOff = true;
            if (runtime == NATIVE_MAC_RUNTIME || lease is not null)
            {
                bool native = runtime == NATIVE_MAC_RUNTIME;
                try
                {
                    var (appeared, earlyExit) = await GameProcessService.WaitForTrackedStartAsync(
                        context.GameProcesses, process, installRoot, StartupTimeout, native, cancellationToken);
                    // After detection the normal running-game checks protect the install. If detection
                    // timed out, a waiting command can still hold just this game's lease until exit.
                    if (appeared)
                        lease?.Dispose();
                    if (native && earlyExit is not null and not 0)
                        return context.Output.Fail(ExitCode.LAUNCH_FAILED,
                            $"KSP2.app closed during startup (exit code {earlyExit}). " +
                            $"Check {startInfo.Environment["REDUX_GAME_OUTPUT"]} and whether macOS blocked the app. Try repairing the install.");
                    if (!appeared && earlyExit is null)
                        context.Output.Detail("The startup reservation expired before KSP2 appeared. A later external start cannot be excluded.");
                }
                catch (IOException failure) when (settings.ShouldWait)
                {
                    context.Output.Detail($"Could not confirm startup. Waiting for the launched process to exit. {failure.Message}");
                }
            }
            // No shared writes remain. Release the launcher before reporting the result or
            // honoring a request to wait for the exit code.
            context.ReleaseLauncherReservation?.Invoke();
            context.Output.Heading($"Started {description} (pid {process.Id}).");
            if (detail is not null)
            {
                context.Output.Detail(detail);
            }

            if (!settings.ShouldWait)
            {
                context.Output.Payload(
                    new { ok = true, pid = process.Id, waited = false, runtime },
                    () => context.Output.Result(process.Id.ToString()));
                return ExitCode.SUCCESS;
            }

            await process.WaitForExitAsync(cancellationToken);
            context.Output.Payload(
                new { ok = true, pid = process.Id, waited = true, exitCode = process.ExitCode, runtime },
                () => context.Output.Result(process.ExitCode.ToString()));

            return ExitCode.SUCCESS;
        }
        catch (OperationCanceledException)
        {
            return context.Output.Fail(ExitCode.CANCELLED, handedOff
                ? "Stopped waiting for the game to exit. The game is still running."
                : "cancelled.");
        }
        catch (Exception e)
        {
            if (!checkedInstall)
                return context.Output.Fail(ExitCode.LAUNCH_FAILED, $"The installation check failed before launch. {e.Message}");
            return context.Output.Fail(
                ExitCode.LAUNCH_FAILED,
                $"Could not start the game: {e.Message} It may have been moved, removed, or blocked by antivirus software.");
        }
    }

    // Steam owns the game process, so there is no pid or process-exit handle to report here.
    private static async Task<int> LaunchThroughSteamAsync(CliContext context, Ksp2InstallEntry entry,
        CancellationToken cancellationToken)
    {
        var appId = string.IsNullOrWhiteSpace(entry.SteamAppId) ? DEFAULT_STEAM_APP_ID : entry.SteamAppId;
        bool handedOff = false;
        bool checkedInstall = false;
        try
        {
            string root = context.FileSystem.Path.GetDirectoryName(entry.ExePath)!;
            using IDisposable? lease = AcquireLaunchLease(context, root, cancellationToken);
            checkedInstall = true;
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo
            {
                FileName = $"steam://rungameid/{appId}",
                UseShellExecute = true,
            };
            context.GameProcesses.Start(startInfo);
            handedOff = true;
            if (lease is not null && !await context.GameProcesses.WaitForStartAsync(root, StartupTimeout, cancellationToken))
                context.Output.Detail("The startup reservation expired before KSP2 appeared. A later Steam start cannot be excluded.");
        }
        catch (OperationCanceledException)
        {
            return context.Output.Fail(ExitCode.CANCELLED, handedOff
                ? "Stopped waiting for Steam startup. Steam may still start the game later."
                : "cancelled.");
        }
        catch (Exception e)
        {
            if (!checkedInstall)
                return context.Output.Fail(ExitCode.LAUNCH_FAILED, $"The installation check failed before launch. {e.Message}");
            return context.Output.Fail(
                ExitCode.LAUNCH_FAILED,
                $"Could not open Steam: {e.Message} Make sure Steam is installed and try again.");
        }

        context.ReleaseLauncherReservation?.Invoke();
        context.Output.Heading($"Asked Steam to run app {appId}.");
        context.Output.Payload(
            new { ok = true, steamAppId = appId, waited = false },
            () => context.Output.Result("started"));

        return ExitCode.SUCCESS;
    }
}
