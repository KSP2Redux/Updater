using Ksp2Redux.Tools.BundleConversion.Bundles;
using System.Reflection;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Ksp2Redux.Tools.Cli;

/// <summary>
/// Entry point for the launcher CLI.
/// </summary>
public static class Program
{
    private const string APPLICATION_NAME = "redux-launcher-cli";

    /// <summary>
    /// Parses the command line and runs the requested command.
    /// </summary>
    /// <param name="args">The raw process arguments.</param>
    /// <returns>One of the values on <see cref="ExitCode" />.</returns>
    public static async Task<int> Main(string[] args)
    {
        CliCancellation.CancelOnInterrupt();

        // Help and parse errors go to stderr so stdout stays the data channel in every invocation.
        var console = CliConsole.Create(Console.Error, IsStyled(args), isInteractive: false);

        CommandApp app = new();
        app.Configure(config =>
        {
            config.SetApplicationName(APPLICATION_NAME);
            config.SetApplicationVersion(ApplicationVersion());
            config.ConfigureConsole(console);
            config.SetExceptionHandler((exception, _) => Report(console, exception));
            config.UseStrictParsing();
            config.SetHelpProvider(new CliHelpProvider(config.Settings));

            config.AddExample("install", "103669");
            config.AddExample("list", "--channel", "internal", "--take", "5");

            config.AddCommand<ChannelsCommand>("channels")
                .WithDescription("List the release feeds in the launcher config and the channel each one serves.");

            config.AddBranch("installs", installs =>
                {
                    installs.SetDescription("List and manage the KSP2 installs in the launcher config.");
                    installs.SetDefaultCommand<InstallsCommand>();

                    installs.AddCommand<InstallsAddCommand>("add")
                        .WithDescription("Add a KSP2 install, detecting the path when none is given.")
                        .WithExample("installs", "add", "D:\\Games\\KSP2", "--name", "Testing");

                    installs.AddCommand<InstallsRemoveCommand>("remove")
                        .WithDescription("Remove a KSP2 install from the config, leaving the game files alone.");

                    installs.AddCommand<InstallsUseCommand>("use")
                        .WithDescription("Make a KSP2 install the active one.");

                    installs.AddCommand<InstallsRenameCommand>("rename")
                        .WithDescription("Rename a KSP2 install.");

                    installs.AddCommand<InstallsChannelCommand>("set-channel")
                        .WithDescription("Move a KSP2 install to another release channel.");
                    installs.AddCommand<InstallsShowCommand>("show")
                        .WithDescription("Show every setting of a KSP2 install profile.");
                    installs.AddCommand<InstallsSetCommand>("set")
                        .WithDescription("Change a KSP2 install's path, launch settings, stock backup or recovery folder.")
                        .WithExample("installs", "set", "Testing", "--args=\"-popupwindow\"", "--graphics-jobs", "off");
                    installs.AddCommand<InstallsDeleteCommand>("delete")
                        .WithDescription("Delete a KSP2 install's game files from disk and remove its profile.");
                })
                .WithAlias("list-installs");

            config.AddBranch("steam", steam =>
            {
                steam.SetDescription("Sign in to Steam and download KSP2 with your own account. No Steam client needed.");
                steam.SetDefaultCommand<SteamStatusCommand>();

                steam.AddCommand<SteamStatusCommand>("status")
                    .WithDescription("Report which Steam account is signed in.")
                    .WithExample("steam", "status", "--check");
                steam.AddCommand<SteamLoginCommand>("login")
                    .WithDescription("Sign in to Steam by scanning a QR code, or with --password.")
                    .WithExample("steam", "login", "--password");
                steam.AddCommand<SteamLogoutCommand>("logout")
                    .WithDescription("Sign out of Steam and forget the saved login.");
                steam.AddCommand<SteamDownloadCommand>("download")
                    .WithDescription("Download KSP2 from Steam and add it as the active install profile.")
                    .WithExample("steam", "download", "~/Games");
            });

            config.AddBranch("settings", launcherSettings =>
            {
                launcherSettings.SetDescription("Show and change the launcher-wide settings: patch source, concurrent chunks and verbose logging.");
                launcherSettings.SetDefaultCommand<LauncherSettingsCommand>();

                launcherSettings.AddCommand<LauncherSettingsSetCommand>("set")
                    .WithDescription("Change the patch source, concurrent chunk downloads or verbose logging.")
                    .WithExample("settings", "set", "--patch-source", "github", "--concurrent-chunks", "8");
            });

            config.AddCommand<OpenCommand>("open")
                .WithDescription("Open the install, logs, game data or launcher storage folder in the file browser.")
                .WithExample("open", "game-data");

            config.AddCommand<NewsCommand>("news")
                .WithDescription("List the latest KSP2 Redux news posts.");

            config.AddCommand<DetectCommand>("detect")
                .WithDescription("Scan the usual Steam and Epic locations for a KSP2 install.");

            config.AddCommand<ListCommand>("list")
                .WithDescription("List the versions published to a channel, oldest first.")
                .WithExample("list", "--channel", "internal", "--take", "5");

            config.AddCommand<CurrentCommand>("current")
                .WithDescription("Report the Redux version currently installed into a KSP2 install.");

            config.AddCommand<InstallCommand>("install")
                .WithDescription("Install a specific version into a KSP2 install.")
                .WithExample("install", "103669")
                .WithExample("install", "--patch-file", "patch.zip");

            config.AddCommand<UpdateCommand>("update")
                .WithDescription("Install the newest version published to the install's channel.")
                .WithExample("update", "--dry-run");

            config.AddCommand<UninstallCommand>("uninstall")
                .WithDescription("Remove Redux from a KSP2 install, returning it to stock.");

            config.AddCommand<FullSourceCommand>("full-source")
                .WithDescription("Apply, repair, uninstall or recover a verified full-source generation.")
                .WithExample("full-source", "recover", "--install", "Testing");

            config.AddCommand<LaunchCommand>("launch")
                .WithDescription("Start KSP2 using the install's configured launch settings.");

            config.AddCommand<KillCommand>("kill")
                .WithDescription("Stop a running KSP2, for when it has hung.")
                .WithAlias("stop");

            config.AddCommand<DoctorCommand>("doctor")
                .WithDescription("Report the paths, installs and feeds the launcher can see.");

            config.AddBranch("cache", cache =>
            {
                cache.SetDescription("Report and empty the launcher's download cache.");
                cache.SetDefaultCommand<CacheCommand>();

                cache.AddCommand<CacheClearCommand>("clear")
                    .WithDescription("Delete cached manifests and downloads.")
                    .WithExample("cache", "clear", "--older-than", "30");
            });

            config.AddBranch("bundles", bundles =>
            {
                bundles.SetDescription("Retarget the stock bundles to the Redux URP shader bundles, and check or undo that.");
                bundles.SetDefaultCommand<BundlesVerifyCommand>();

                bundles.AddCommand<BundlesConvertCommand>("convert")
                    .WithDescription("Retarget embedded shader copies in the stock bundles to the replacement shader bundles.")
                    .WithExample("bundles", "convert", "--game", "D:\\Games\\KSP2", "--shader-manifest", "manifest.json", "--dry-run");
                bundles.AddCommand<BundlesRevertCommand>("revert")
                    .WithDescription("Put the stock bundles back and delete the converted copies, using the conversion journal.")
                    .WithExample("bundles", "revert", "--game", "D:\\Games\\KSP2");
                bundles.AddCommand<BundlesVerifyCommand>("verify")
                    .WithDescription("Check every journaled edit and converted copy against the files on disk.")
                    .WithExample("bundles", "verify", "--game", "D:\\Games\\KSP2");
            });

            config.AddCommand<LogsCommand>("logs")
                .WithDescription("Print the launcher's most recent log file.")
                .WithExample("logs", "--tail", "100");

            config.AddCommand<VersionCommand>("version")
                .WithDescription("Report the CLI's own version, and with --check whether a newer one is published.")
                .WithExample("version", "--check");

            config.AddCommand<SelfUpdateCommand>("self-update")
                .WithDescription("Replace this CLI with the newest published build.")
                .WithExample("self-update", "--check");

            config.AddCommand<SelfUninstallCommand>("self-uninstall")
                .WithDescription("Remove this CLI, leaving the launcher config alone.");

            config.AddCommand<CompletionCommand>("completion")
                .WithDescription("Print a shell completion script for pwsh or bash.")
                .WithExample("completion", "pwsh");

            config.AddCommand<CompleteCommand>("complete")
                .IsHidden();
        });

        var normalized = Normalize(args);
        var wantsVersion = Mentions(normalized, "--version", "-v");
        var wantsHelp = Mentions(normalized, "--help", "-h");
        var hasCommand = normalized.Any(CliCommandCatalog.IsTopLevelCommand);
        var showsHelp = !wantsVersion && (wantsHelp || !hasCommand);

        // The help screen is the CLI's front door, so it gets the logo the launcher window opens
        // with. Every other command draws its own, or nothing at all.
        if (showsHelp && IsStyled(args) && !Mentions(args, "--no-banner"))
        {
            CliBanner.Write(console);
        }

        // Global options carry no command, so they would otherwise be rejected by a root that has
        // no settings of its own rather than answered with the help they were asking for. Help goes
        // first because an unknown option is reported before a later argument is read.
        if (showsHelp && !wantsHelp)
        {
            await app.RunAsync(["--help", .. normalized]);
            return ExitCode.USAGE_ERROR;
        }

        int result = await app.RunAsync(normalized);
        var profile = RecipePerformance.Snapshot();
        if (profile.Count != 0)
            Console.Error.WriteLine($"Install I/O profile {System.Text.Json.JsonSerializer.Serialize(profile)}");
        return result;
    }

    // CommandLineParser answered to a help verb, so it keeps working here rather than turning into
    // an unknown command for whatever script already calls it. The version verb is a real command.
    private static string[] Normalize(string[] args)
    {
        if (args.Length == 0)
        {
            return args;
        }

        if (string.Equals(args[0], "help", StringComparison.OrdinalIgnoreCase))
        {
            return [.. args.Skip(1), "--help"];
        }

        return args;
    }

    private static bool Mentions(string[] args, params string[] flags) =>
        args.Any(argument => flags.Contains(argument, StringComparer.OrdinalIgnoreCase));

    private static int Report(IAnsiConsole console, Exception exception)
    {
        if (exception is CommandParseException { Pretty: { } pretty })
        {
            console.Write(pretty);
        }
        else
        {
            console.MarkupLine($"[bold {CliTheme.BRAND_RED.ToMarkup()}]error:[/] {Markup.Escape(exception.Message)}");
        }

        console.MarkupLine($"Run [bold]{APPLICATION_NAME} --help[/] to see the available commands.");
        return ExitCode.USAGE_ERROR;
    }

    private static bool IsStyled(string[] args)
    {
        var mode = ColorModeFrom(args);
        return mode switch
        {
            ColorMode.Always => true,
            ColorMode.Never => false,
            _ => !Console.IsErrorRedirected,
        };
    }

    // The colour option is read off the raw arguments because help and parse errors are written
    // before there is a parsed settings object to read it from.
    private static ColorMode ColorModeFrom(string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var value = args[index] switch
            {
                "--color" when index + 1 < args.Length => args[index + 1],
                var argument when argument.StartsWith("--color=", StringComparison.OrdinalIgnoreCase) => argument["--color=".Length..],
                _ => null,
            };

            if (value is not null && Enum.TryParse<ColorMode>(value, ignoreCase: true, out var mode))
            {
                return mode;
            }
        }

        return ColorMode.Auto;
    }

    private static string ApplicationVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "unknown";
}
