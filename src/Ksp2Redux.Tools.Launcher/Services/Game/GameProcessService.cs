using System.Diagnostics;
using System.IO.Abstractions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Mac;

namespace Ksp2Redux.Tools.Launcher.Services.Game;

/// <summary>
/// Existing game lifecycle and native process detection used by GUI, CLI and installation guards.
/// </summary>
/// <param name="operatingSystem">The host platform.</param>
/// <param name="wineRuntime">The legacy Wine adapter.</param>
/// <param name="log">The launcher log.</param>
/// <param name="fileSystem">The host path abstraction.</param>
public class GameProcessService(IOperatingSystemService operatingSystem, IWineRuntimeService wineRuntime, ILogService log,
    IFileSystem fileSystem) : IGameProcessService
{
    private static readonly TimeSpan StartPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ExitPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);
    internal Func<IReadOnlyList<(int Pid, bool UnderWine)>> FindMacPlayers { get; init; } = GameProcessFinder.FindOnMacOS;

    /// <inheritdoc />
    public void Start(ProcessStartInfo startInfo)
    {
        using var process = StartTracked(startInfo);
    }

    /// <inheritdoc />
    public Process? StartTracked(ProcessStartInfo startInfo)
    {
        var process = Process.Start(startInfo);
        if (process is null && !startInfo.UseShellExecute)
        {
            throw LocalizationService.Default.Message("Game.DidNotStart", startInfo.FileName)
                .ToException(message => new InvalidOperationException(message));
        }
        return process;
    }

    public bool IsRunning()
    {
        try { return FindGame().Count > 0; }
        catch (IOException failure) when (operatingSystem.IsMacOS())
        {
            // Refuse save restoration if ps failed. A failed inspection is not an idle game.
            log.Warn(failure.Message);
            return true;
        }
    }

    /// <inheritdoc />
    public bool IsRunning(string installRoot)
    {
        if (!operatingSystem.IsWindows())
            return FindGame().Count > 0;
        string intendedExe = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(installRoot, Ksp2Install.KSP2_EXE_NAME));
        foreach (int pid in FindGame(requireReliableInspection: true))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                string? executable = process.MainModule?.FileName;
                if (executable is null || fileSystem.Path.GetFullPath(executable).Equals(intendedExe, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (ArgumentException)
            {
                // The process exited between discovery and inspection.
            }
            catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                log.Warn($"Could not identify running KSP2 process {pid}: {failure.Message}");
                return true;
            }
        }
        return false;
    }

    /// <inheritdoc />
    public Task<bool> WaitForStartAsync(string installRoot, TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitForStartAsync(() => IsRunning(installRoot), timeout, cancellationToken);

    /// <summary>Wait for game detection or the tracked player's early exit, whichever happens first.</summary>
    /// <param name="games">The launcher's game process detector.</param>
    /// <param name="player">The tracked child process.</param>
    /// <param name="installRoot">The game folder protected by the startup reservation.</param>
    /// <param name="timeout">How long to wait for process detection.</param>
    /// <param name="nativeMac">Wait one poll before accepting a native macOS start.</param>
    /// <param name="cancellationToken">Cancels observation without killing the player.</param>
    /// <returns>Whether the player appeared, and the exit code if it closed during startup.</returns>
    public static async Task<(bool Appeared, int? ExitCode)> WaitForTrackedStartAsync(
        IGameProcessService games, Process player, string installRoot, TimeSpan timeout, bool nativeMac,
        CancellationToken cancellationToken)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = watch.Token;
        try
        {
            var exited = player.WaitForExitAsync(token);
            var detected = DetectAsync();
            var first = await Task.WhenAny(exited, detected).WaitAsync(timeout, token);
            cancellationToken.ThrowIfCancellationRequested();
            if (first == exited) await exited;
            if (player.HasExited) return (false, player.ExitCode);
            return (await detected, null);
        }
        catch (TimeoutException)
        {
            // Bound the whole handoff, including a slow process list or the initial macOS delay.
            return (false, null);
        }
        finally
        {
            watch.Cancel();
        }

        async Task<bool> DetectAsync()
        {
            // macOS can show the executable in ps briefly before rejecting it. Let the child
            // survive one polling interval before accepting a positive observation.
            if (nativeMac)
                await Task.Delay(StartPollInterval, token);
            return await games.WaitForStartAsync(installRoot, timeout, token);
        }
    }

    public Task<bool> WaitForStartAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitForStartAsync(() => FindGame().Count > 0, timeout, cancellationToken);

    public Task WaitForExitAsync(CancellationToken cancellationToken) =>
        WaitForGameAsync(() => FindGame().Count > 0, starting: false, cancellationToken);

    private async Task<bool> WaitForStartAsync(Func<bool> isRunning, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // A zero timeout requests one immediate observation.
        if (timeout <= TimeSpan.Zero)
            return await Task.Run(isRunning, cancellationToken);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await WaitForGameAsync(isRunning, starting: true, deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task WaitForGameAsync(Func<bool> isRunning, bool starting, CancellationToken cancellationToken)
    {
        int failures = 0;
        while (true)
        {
            try
            {
                // A process query already in progress can outlive the startup deadline.
                if (await Task.Run(isRunning, cancellationToken).WaitAsync(cancellationToken) == starting)
                    return;
                failures = 0;
            }
            catch (IOException failure) when (operatingSystem.IsMacOS() && failures < 2)
            {
                failures++;
                log.Warn($"Could not check for KSP2 on macOS: {failure.Message}");
            }
            await Task.Delay(starting ? StartPollInterval : ExitPollInterval, cancellationToken);
        }
    }

    public async Task StopAsync()
    {
        var errors = operatingSystem.IsMacOS()
            ? await StopMacGamesAsync(FindMacPlayers(), wineRuntime, message => log.Warn(message), CancellationToken.None)
            : await KillPlayersAsync(FindGame(), CancellationToken.None);

        if (errors.Count == 0) return;
        var failures = errors.Select(error =>
            LocalizationService.Default.Message("Game.StopFailure", error.Pid, LogMessage.Literal(error.Error))).ToList();
        var joined = new LogMessage(
            string.Join(", ", failures.Select(failure => failure.English)),
            string.Join(", ", failures.Select(failure => failure.Localized)));
        throw LocalizationService.Default.Message("Game.CouldNotStop", joined)
            .ToException(message => new InvalidOperationException(message));
    }

    /// <summary>Stops only the macOS players confirmed by the user and still present.</summary>
    /// <param name="confirmed">The game processes presented for confirmation.</param>
    /// <param name="wineRuntime">The runtime for Windows players.</param>
    /// <param name="warn">Reports a Wine shutdown failure before trying individual processes.</param>
    /// <param name="cancellationToken">Cancels the shutdown request.</param>
    /// <returns>Failures to stop individual players.</returns>
    public static async Task<IReadOnlyList<(int Pid, string Error)>> StopMacGamesAsync(
        IReadOnlyList<(int Pid, bool UnderWine)> confirmed, IWineRuntimeService wineRuntime,
        Action<string> warn, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var running = GameProcessFinder.FindOnMacOS();
        // Ending a Wine prefix stops every game using it. Leave it alone for native players and
        // when another Windows player has appeared since the user confirmed the request.
        if (CanEndWineSession(confirmed, running) && wineRuntime.Detect() is { } runtime)
        {
            try
            {
                using var stop = Process.Start(wineRuntime.CreateStopInfo(runtime));
                if (stop is not null)
                    await stop.WaitForExitAsync(cancellationToken).WaitAsync(KillTimeout, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                warn($"Could not end the Wine session: {e.Message}");
            }
            running = GameProcessFinder.FindOnMacOS();
        }
        return await KillPlayersAsync(running.Intersect(confirmed).Select(game => game.Pid), cancellationToken);
    }

    internal static bool CanEndWineSession(IReadOnlyList<(int Pid, bool UnderWine)> confirmed,
        IReadOnlyList<(int Pid, bool UnderWine)> running) =>
        running.Any(game => game.UnderWine) && running.All(game => !game.UnderWine || confirmed.Contains(game));

    private static async Task<IReadOnlyList<(int Pid, string Error)>> KillPlayersAsync(
        IEnumerable<int> pids, CancellationToken cancellationToken)
    {
        List<(int, string)> errors = [];
        foreach (var pid in pids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(cancellationToken).WaitAsync(KillTimeout, cancellationToken);
            }
            catch (ArgumentException)
            {
                // It exited between discovery and shutdown.
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                errors.Add((pid, e.Message));
            }
        }
        return errors;
    }

    private IReadOnlyList<int> FindGame(bool requireReliableInspection = false)
    {
        if (operatingSystem.IsMacOS()) return FindMacPlayers().Select(game => game.Pid).ToList();
        if (operatingSystem.IsLinux()) return GameProcessFinder.FindUnderProton(fileSystem);

        var exeName = Ksp2Install.KSP2_EXE_NAME;
        var processName = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeName[..^4] : exeName;
        List<int> found = [];
        foreach (var name in new[] { processName, exeName })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    found.Add(process.Id);
                    process.Dispose();
                }
            }
            catch (Exception e)
            {
                if (requireReliableInspection)
                    throw new IOException($"Could not inspect KSP2 process use before installation: {e.Message}", e);
                log.Warn($"Could not look for {name}: {e.Message}");
            }
        }
        return found;
    }
}
