using System.Reflection;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Spectre.Console;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Reports the paths, installs and feeds the launcher can see, for pasting into a support thread.
/// </summary>
public sealed class DoctorCommand : ReduxCommand<DoctorSettings>
{
    private sealed record InstallReport(
        Guid Id,
        string Name,
        bool Active,
        string Channel,
        string ExePath,
        bool Valid,
        string? Version,
        string? Distribution,
        long? FreeSpaceBytes,
        string InstallType,
        string Backup,
        string OriginalGameFolder);

    private const int LABEL_WIDTH = 14;



    private sealed record FeedReport(string? Channel, string Repository, string Filename, bool Ok, string? Error);

    /// <inheritdoc />
    protected override async Task<int> RunAsync(
        CliContext context,
        DoctorSettings settings,
        CancellationToken cancellationToken)
    {
        context.InstallService.TryLoadKsp2Install();
        var activeId = context.InstallService.ActiveEntry?.Id;

        var installs = context.InstallService.Entries
            .Select(entry =>
            {
                var install = context.ReadInstall(entry.ExePath);
                var recovery = context.InstallationStateService.DescribeRecovery(entry, install);
                return new InstallReport(
                    entry.Id,
                    entry.Name,
                    entry.Id == activeId,
                    entry.ReleaseChannel,
                    entry.ExePath,
                    install is { IsValid: true },
                    install?.GameVersion is null ? null : CliContext.FormatVersion(install.GameVersion),
                    install?.Distribution.ToString(),
                    context.DiskSpaceService.GetAvailableFreeSpace(entry.ExePath),
                    recovery.InstallType, recovery.Backup, recovery.OriginalGameFolder);
            })
            .ToList();

        List<FeedReport> feeds = [];
        if (!settings.IsOffline)
        {
            feeds.AddRange((await context.LoadFeedsAsync())
                .Select(r => new FeedReport(r.Channel, r.Feed.Repository, r.Feed.Filename, r.IsOk, r.Error)));
        }

        var detected = context.DetectorService.DetectKsp2InstallLocation();
        var isMac = context.OperatingSystemService.IsMacOS();
        var nativeLaunch = isMac && context.InstallService.ActiveEntry?.LaunchNatively == true;
        var nativeAvailable = context.OperatingSystemService.IsNativeMacOS() &&
            context.InstallService.Ksp2?.FindNativeMacExecutable() is not null;
        var wineRuntime = isMac ? context.WineRuntimeService.Detect() : null;
        // The login name is half of the credentials, and this report is meant for pasting into support threads.
        var steamSignedIn = context.SteamSession.HasSavedLogin;
        var cacheDirectory = context.DownloadCacheDirectory;
        var cacheBytes = DirectorySize(context, cacheDirectory);

        context.Output.Payload(
            new
            {
                ok = true,
                version = Version(),
                configPath = context.ConfigService.Config.StoragePath,
                storageDirectory = context.ConfigService.GetLocalStorageDirectory(),
                logFile = context.LogService.CurrentLogFilePath,
                downloadCache = cacheDirectory,
                downloadCacheBytes = cacheBytes,
                detectedInstall = detected,
                gameDataFolder = context.GameDataFolderService.Resolve(context.InstallService.ActiveEntry),
                gameLog = context.GameDataFolderService.ResolvePlayerLog(context.InstallService.ActiveEntry),
                nativeLaunch = isMac ? nativeLaunch : (bool?)null,
                nativeAvailable = isMac ? nativeAvailable : (bool?)null,
                wineRuntime = wineRuntime is null ? null : new { kind = wineRuntime.Kind.ToString(), wine = wineRuntime.WineBinary, prefix = wineRuntime.PrefixPath },
                rosettaInstalled = isMac ? context.WineRuntimeService.IsRosettaInstalled() : (bool?)null,
                steamSignedIn,
                installs,
                feeds,
                feedsChecked = !settings.IsOffline,
            },
            () =>
            {
                WriteReport(context, settings, installs, feeds, detected, cacheDirectory, cacheBytes);
                WriteMacAndSteam(context, wineRuntime, steamSignedIn, nativeLaunch, nativeAvailable);
            });

        return ExitCode.SUCCESS;
    }

    private static void WriteReport(
        CliContext context,
        DoctorSettings settings,
        IReadOnlyList<InstallReport> installs,
        IReadOnlyList<FeedReport> feeds,
        string? detected,
        string cacheDirectory,
        long cacheBytes)
    {
        var fancy = context.Output.Capabilities.FancyResults;

        context.Output.Result($"redux-launcher-cli {Version()}");

        context.Output.Section("Paths");
        WritePath(context, "config", context.ConfigService.Config.StoragePath);
        WritePath(context, "storage", context.ConfigService.GetLocalStorageDirectory());
        WritePath(context, "log file", context.LogService.CurrentLogFilePath);
        WritePath(context, "download cache", $"{cacheDirectory} ({CliFormat.Bytes(cacheBytes)})");
        WritePath(context, "detected KSP2", detected);
        WritePath(context, "game data", context.GameDataFolderService.Resolve(context.InstallService.ActiveEntry));

        context.Output.Section("Installs");
        if (installs.Count == 0)
        {
            context.Output.Result("  (the launcher config lists none)");
        }

        foreach (var install in installs)
        {
            context.Output.Result($"{(install.Active ? "*" : " ")} {install.Name}  [{ReleaseChannels.DisplayName(install.Channel)}]  {install.Id}");
            WritePath(context, "  path", install.ExePath);
            context.Output.Result($"    {"state:",-14}{(install.Valid ? install.Distribution : "not a valid KSP2 install")}");
            context.Output.Result($"    {"version:",-14}{install.Version ?? "(unknown)"}");
            context.Output.Result($"    {"install type:",-14}{install.InstallType}");
            context.Output.Result($"    {"backup:",-14}{install.Backup}");
            context.Output.Result($"    {"stock folder:",-14}{install.OriginalGameFolder}");
            if (!fancy)
            {
                context.Output.Result($"    {"free:",-14}{(install.FreeSpaceBytes is { } free ? CliFormat.Bytes(free) : "(unknown)")}");
            }
        }

        WriteFreeSpaceChart(context, installs);

        context.Output.Section("Feeds");
        if (settings.IsOffline)
        {
            context.Output.Result("  (skipped, --offline)");
            return;
        }

        if (feeds.Count == 0)
        {
            context.Output.Result("  (the launcher config lists none)");
        }

        var channelWidth = feeds.Max(feed => ReleaseChannels.DisplayName(feed.Channel).Length);
        foreach (var feed in feeds)
        {
            context.Output.Result(feed.Ok
                ? $"  ok      {ReleaseChannels.DisplayName(feed.Channel).PadRight(channelWidth)}  {feed.Repository} / {feed.Filename}"
                : $"  FAILED  {feed.Repository} / {feed.Filename}: {feed.Error}");
        }
    }

    private static void WriteMacAndSteam(CliContext context, WineRuntime? wineRuntime, bool steamSignedIn,
        bool nativeLaunch, bool nativeAvailable)
    {
        if (nativeLaunch)
        {
            context.Output.Section("macOS");
            context.Output.Result(nativeAvailable ? "  native player (KSP2.app)"
                : "  Native launch is selected but unavailable. Repair the install or use --native-launch off for Wine and its separate saves.");
        }
        else if (context.OperatingSystemService.IsMacOS())
        {
            context.Output.Section("macOS");
            if (nativeAvailable)
                context.Output.Result("  KSP2.app is available with --native-launch on. It uses separate saves.");
            if (wineRuntime is null)
            {
                context.Output.Result("  no Wine runtime found: install the macOS launcher into Applications, or CrossOver");
            }
            else
            {
                context.Output.Result($"  {"runtime:",-16}{(wineRuntime.Kind == WineRuntimeKind.Bundled
                    ? $"bundled with the launcher ({wineRuntime.DisplayName})"
                    : "the CrossOver app")}");
                WritePath(context, "wine", wineRuntime.WineBinary);
                WritePath(context, "prefix", wineRuntime.PrefixPath);
            }

            context.Output.Result($"  {"rosetta:",-16}{(context.WineRuntimeService.IsRosettaInstalled()
                ? "installed"
                : "missing, run: softwareupdate --install-rosetta --agree-to-license")}");
        }

        context.Output.Section("Steam");
        context.Output.Result(steamSignedIn ? "  signed in" : "  not signed in");
    }

    // A path is the one value here long enough to wrap, so on a terminal it is drawn as a path that
    // shortens from the middle instead.
    private static void WritePath(CliContext context, string label, string? path)
    {
        var caption = $"{label}:";

        if (string.IsNullOrWhiteSpace(path))
        {
            context.Output.Result($"  {caption,-16}(none)");
            return;
        }

        if (!context.Output.Capabilities.FancyResults)
        {
            context.Output.Result($"  {caption,-16}{path}");
            return;
        }

        Grid grid = new();
        grid.AddColumn(new GridColumn().NoWrap().Width(LABEL_WIDTH + 4).PadLeft(0).PadRight(0));
        grid.AddColumn();
        grid.AddRow(new Markup($"  [{CliTheme.DETAIL_STYLE}]{Markup.Escape(caption)}[/]"), CliOutput.Render(CliCell.Path(path)));
        context.Output.ResultConsole.Write(grid);
    }

    private static void WriteFreeSpaceChart(CliContext context, IReadOnlyList<InstallReport> installs)
    {
        var measured = installs.Where(install => install.FreeSpaceBytes is > 0).ToList();
        if (!context.Output.Capabilities.FancyResults || measured.Count == 0)
        {
            return;
        }

        BarChart chart = new()
        {
            Label = $"[{CliTheme.DETAIL_STYLE}]free disk space, GB[/]",
            LabelAlignment = Justify.Left,
            ShowValues = true,
        };

        foreach (var install in measured)
        {
            chart.AddItem(install.Name, Math.Round(install.FreeSpaceBytes!.Value / (1024d * 1024 * 1024), 1), CliTheme.SUCCESS);
        }

        context.Output.ResultConsole.Write(chart);
    }

    private static string Version() =>
        typeof(DoctorCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    private static long DirectorySize(CliContext context, string directory)
    {
        try
        {
            if (!context.FileSystem.Directory.Exists(directory))
            {
                return 0;
            }

            return context.FileSystem.Directory
                .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(file => context.FileSystem.FileInfo.New(file).Length);
        }
        catch (Exception e)
        {
            context.LogService.Error($"Could not measure the download cache at {directory}", e);
            return 0;
        }
    }
}
