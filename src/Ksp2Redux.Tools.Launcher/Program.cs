using Avalonia;
using Avalonia.Logging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CommandLine;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Common.Services;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher;

sealed class Program
{
    public class Options
    {
        [Option("pid", Required = false, HelpText = "The process ID of the parent to kill if this is being rerun once updated")]
        public int? ParentProcessId { get; set; }

        [Option("exe", Required = false, HelpText = "The path of the executable to overwrite with this executable")]
        public string? Executable { get; set; }

        [Option("prev", Required = false, HelpText = "The previous executable path (used for cleanup in the 3 step update process")]
        public string? PreviousExecutablePath { get; set; }

        [Option("software-rendering", Required = false, HelpText = "Draw the launcher on the CPU instead of the GPU")]
        public bool SoftwareRendering { get; set; }

        [Option("no-composition", Required = false, HelpText = "Keep the GPU but skip the Windows UI composition layer")]
        public bool NoComposition { get; set; }
    }

    public static bool PartialUpdate { get; private set; }

    internal static string? SelfUpdateBlockReason { get; private set; }

    /// <summary>
    /// The rendering flags this launcher was started with, passed on to the new executable during a self-update.
    /// </summary>
    public static string RenderingFlags => GetRenderingFlags(_softwareRendering, _noComposition);

    private static bool _softwareRendering;
    private static bool _noComposition;

    private const int StageSettleDelay = 1000;

    internal static void ReplaceLauncherExecutable(string incoming, string installed, int? updateParent = null)
    {
        var fs = new RealFileSystem();
        PrepareUpdateStep(fs, incoming, installed, updateParent);
        // The download may be on another drive. Only replace the launcher once a complete
        // copy is beside it, so disk or sharing errors leave the previous build intact.
        string directory = fs.Path.GetDirectoryName(fs.Path.GetFullPath(installed))!;
        string staging = fs.Path.Combine(directory, $".redux-update-{Guid.NewGuid():N}.tmp");
        try
        {
            fs.File.Copy(incoming, staging);
            RetryUpdateFileChange(() => fs.File.Move(staging, installed, overwrite: true));
        }
        finally
        {
            fs.File.Delete(staging);
        }
    }

    internal static void DeletePreviousLauncher(string current, string previous, int? updateParent = null)
    {
        var fs = new RealFileSystem();
        PrepareUpdateStep(fs, current, previous, updateParent);
        RetryUpdateFileChange(() => fs.File.Delete(previous));
    }

    private static void PrepareUpdateStep(RealFileSystem fs, string current, string previous, int? updateParent)
    {
        string expected = fs.Path.GetFullPath(previous);
        if (LauncherInstance.SameExecutable(fs.Path.GetFullPath(current), expected))
            throw new InvalidDataException("The running launcher cannot replace or delete itself.");
        if (updateParent is { } pid)
            TryKillParent(pid, expected);
    }

    // Windows may still hold the executable briefly after WaitForExit. Keep the
    // retry bounded and propagate unrelated failures such as a full disk immediately.
    private static void RetryUpdateFileChange(Action change)
    {
        const int sharingViolation = 32, lockViolation = 33, userMappedFile = 1224;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                change();
                return;
            }
            catch (Exception error) when (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && attempt < 20 &&
                (error is UnauthorizedAccessException ||
                 error is IOException && (error.HResult & 0xffff) is sharingViolation or lockViolation or userMappedFile))
            {
                Thread.Sleep(250);
            }
        }
    }

    internal static void TryKillParent(int pid, string expectedExecutable)
    {
        if (pid <= 0 || pid == SystemEnvironmentProvider.Instance.ProcessId) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            // The original launcher normally exits immediately. Its PID can already belong to a new process.
            using var current = Process.GetCurrentProcess();
            if (process.StartTime > current.StartTime || !LauncherInstance.IsUpdateParent(process, expectedExecutable))
                return;
            process.Kill(false);
            // A terminated Linux process can remain visible until its own parent reaps it.
            process.WaitForExit(3000);
        }
        catch
        {
            // Failing to kill the parent (already exited, access denied, etc.) is expected
            // and explicitly not treated as a partial-update condition.
        }
    }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.IsTerminating && e.ExceptionObject is Exception ex) ReportCrash(ex);
        };

        static void ApplyOptions(Options options)
        {
            _softwareRendering = options.SoftwareRendering;
            _noComposition = options.NoComposition;
            if (options.Executable is not null || options.PreviousExecutablePath is not null)
            {
                try
                {
                    var fileSystem = new RealFileSystem();
                    var state = new InstallationStateService(fileSystem, new ZipFileService(fileSystem));
                    string configPath = fileSystem.Path.Combine(
                        LocalStoragePaths.GetLocalStorageDirectory(fileSystem, SystemEnvironmentProvider.Instance),
                        "redux-launcher-config.json");
                    if (!CheckSelfUpdateState(state, configPath))
                    {
                        LogService.WriteEarly(SelfUpdateBlockReason!);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    LogService.WriteEarly($"Launcher self-update was blocked: {ex.Message}");
                    SelfUpdateBlockReason = $"Launcher self-update was blocked: {ex.Message}";
                    return;
                }
            }
            if (options.ParentProcessId is { } pid && options.Executable is { } exe)
            {
                try
                {
#pragma warning disable RS0030
                    var whereAmI = Path.GetFullPath(Environment.ProcessPath!);
                    ReplaceLauncherExecutable(whereAmI, exe, pid);
                    Thread.Sleep(StageSettleDelay);
                    var stageArgs = $"--pid \"{Environment.ProcessId}\" --prev \"{whereAmI}\" {RenderingFlags}".TrimEnd();
                    var startInfo = new ProcessStartInfo(exe, stageArgs)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        StartDetached = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    };
                    Process.Start(startInfo);
                    Environment.Exit(0);
#pragma warning restore RS0030
                }
                catch (Exception e)
                {
                    LogService.WriteEarly($"Step 2 of update failed: {e}");
                    PartialUpdate = true;
                }
            }
            else if (options is { PreviousExecutablePath: { } previousExecutablePath, ParentProcessId: { } pidP })
            {
                try
                {
                    DeletePreviousLauncher(SystemEnvironmentProvider.Instance.ProcessPath!, previousExecutablePath, pidP);
                }
                catch (Exception e)
                {
                    LogService.WriteEarly($"Step 3 of update failed: {e}");
                    PartialUpdate = true;
                }
            }
        }

        IDisposable? reservation = null;
        try
        {
            var parsed = Parser.Default.ParseArguments<Options>(args);
            var options = (parsed as Parsed<Options>)?.Value;
            // Retain the original launcher's marker before the update step can terminate its parent.
            reservation = LauncherInstance.TryReserve(options?.ParentProcessId,
                options?.Executable ?? options?.PreviousExecutablePath);
            if (reservation is null)
            {
                ReportAlreadyRunning();
                return;
            }
            parsed.WithParsed(ApplyOptions);
            if (PartialUpdate || SelfUpdateBlockReason is not null)
            {
                reservation = LauncherInstance.TryReserveAfterFailedUpdate(reservation);
                if (reservation is null) return;
            }
            var builder = BuildAvaloniaApp();
            if (CreateWin32Options(_softwareRendering, _noComposition) is { } win32Options)
            {
                builder = builder.With(win32Options);
            }
            Logger.Sink = new AvaloniaLogSink();
            builder.StartWithClassicDesktopLifetime(args);
        }
        catch (Exception e)
        {
            ReportCrash(e);
#pragma warning disable RS0030
            Environment.Exit(1);
#pragma warning restore RS0030
        }
        finally
        {
            reservation?.Dispose();
        }
    }

    internal static bool CheckSelfUpdateState(IInstallationStateService state, string configurationPath)
    {
        SelfUpdateBlockReason = null;
        try
        {
            state.EnsureSelfUpdateAllowedFromFile(configurationPath);
            return true;
        }
        catch (IOException ex)
        {
            SelfUpdateBlockReason = ex.Message;
            return false;
        }
    }

    internal static string GetRenderingFlags(bool softwareRendering, bool noComposition)
    {
        var flags = new List<string>();
        if (softwareRendering) flags.Add("--software-rendering");
        if (noComposition) flags.Add("--no-composition");
        return string.Join(' ', flags);
    }

    internal static Win32PlatformOptions? CreateWin32Options(bool softwareRendering, bool noComposition)
    {
        if (softwareRendering)
        {
            return new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface]
            };
        }
        if (noComposition)
        {
            return new Win32PlatformOptions
            {
                CompositionMode = [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface]
            };
        }
        return null;
    }

    private static void ReportAlreadyRunning()
    {
        var message = LocalizationService.Default["App.AlreadyRunning"];
        LogService.WriteEarly(message);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) NativeMessageBox.ShowError(message, "KSP2 Redux");
    }

    private static int _crashReported;

    private static void ReportCrash(Exception e)
    {
        if (Interlocked.Exchange(ref _crashReported, 1) == 1) return;
        LogService.WriteEarly($"The launcher crashed: {e}");
        AvaloniaLogSink.Target?.Error("The launcher crashed.", e);
        App.ShowFatalError("KSP2 Redux closed because of an unexpected error", e);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure(() => new App())
            .UsePlatformDetect()
            .WithInterFont()
#if DEBUG
            .WithDeveloperTools()
#endif
            .LogToTrace();
}
