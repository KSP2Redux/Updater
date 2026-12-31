using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Ksp2Redux.Tools.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

public class DiagnosticInfoTest
{
    [AvaloniaTest]
    public void PreviewIdentity_DistinguishesBuildsWithTheSameNumericVersion()
    {
        const string revision = "ba776a102393db8b152d2d4322a8da78f681e117";
        var numeric = new Version(0, 6, 5, 4);
        TestAppBuilder.AssemblyService.Setup(a => a.GetVersion()).Returns(numeric);
        var settings = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();
        Assert.That(settings.LauncherVersion, Is.EqualTo("0.6.5.4"));
        foreach (int preview in new[] { 8, 9 })
        {
            TestAppBuilder.AssemblyService.Setup(a => a.GetInformationalVersion()).Returns($"0.6.5.4-preview.{preview}+{revision}");
            Assert.That(settings.LauncherVersionText, Does.Contain($"0.6.5.4 Preview {preview} ({revision[..10]})"));
            Assert.That(settings.BuildDiagnosticInfo(), Does.Contain($"0.6.5.4 Preview {preview} ({revision})"));
        }
        TestAppBuilder.AssemblyService.Setup(a => a.GetInformationalVersion()).Returns($"0.6.5.5+{revision}");
        Assert.That(settings.LauncherVersion, Is.EqualTo($"0.6.5.5 ({revision[..10]})"));
    }

    [AvaloniaTest]
    public async Task BuildDiagnosticInfo_ActiveInstallAndLogPresent_BundlesEverythingIntoOneBlock()
    {
        // Arrange
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();

        MainWindow window = new MainWindow
        {
            DataContext = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>()
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var settingsTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();
        TestAppBuilder.ServiceProvider.GetRequiredService<ILogService>().Info("marker line for the diagnostic tail");

        // Act
        string diagnosticInfo = settingsTabViewModel.BuildDiagnosticInfo();

        // Assert
        Assert.That(diagnosticInfo, Does.Contain("KSP2 Redux Launcher v"));
        Assert.That(diagnosticInfo, Does.Contain("Active install:"));
        Assert.That(diagnosticInfo, Does.Contain("Install type: stock"));
        Assert.That(diagnosticInfo, Does.Contain("Original game folder: not configured"));
        Assert.That(diagnosticInfo, Does.Contain("--- Recent log ---"));
        Assert.That(diagnosticInfo, Does.Contain("marker line for the diagnostic tail"),
            "The launcher keeps its log open for writing, so the tail has to be read with a share mode that allows that.");
    }

    [AvaloniaTest]
    public void BuildDiagnosticInfo_ChecksTheLegacySnapshotDirectoryWithoutExtractingIt()
    {
        TestHelpers.MockKsp2StockSteamInstall();
        var fs = TestAppBuilder.FileSystem;
        const string root = @"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program 2";
        TestAppBuilder.ModuleDefinitionService.Setup(m => m.ReadModule(It.IsAny<string>()))
            .Returns(() => TestHelpers.GenerateMockVersionID(("VERSION_TEXT", "0.2.9.0.109473"),
                ("DEBUG_INFO", "BUILD_INFO"), ("CHANNEL_NAME", "beta")).module);
        var installs = TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>();
        installs.AddInstall(fs.Path.Combine(root, "KSP2_x64.exe"), "Existing snapshot");
        var settings = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("Install type: legacy").And.Contain("Backup: missing"));
        string path = fs.Path.Combine(root, "uninstall.zip");
        using (var output = fs.File.Create(path))
        using (var zip = new ZipFileService(fs).NewArchive(output, System.IO.Compression.ZipArchiveMode.Create, false))
            zip.CreateEntry("original.txt");
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("Backup: present (ZIP directory checked"));
        Assert.That(fs.File.Exists(fs.Path.Combine(root, "original.txt")), Is.False);
        fs.File.WriteAllText(path, "truncated");
        Assert.That(settings.BuildDiagnosticInfo(), Does.Contain("Backup: invalid"));
        Assert.That(fs.File.ReadAllText(path), Is.EqualTo("truncated"));
    }

    [AvaloniaTest]
    public void BuildDiagnosticInfo_ReportsTheSetupWithoutPrivateValues()
    {
        // Arrange
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsMacOS()).Returns(true);
        TestAppBuilder.WineRuntimeService.Setup(w => w.Detect()).Returns(
            new WineRuntime(WineRuntimeKind.Bundled, "Wine 10", "/Applications/KSP2 Redux.app/wine", "/Applications/KSP2 Redux.app", "/prefix"));
        TestAppBuilder.WineRuntimeService.Setup(w => w.IsRosettaInstalled()).Returns(false);
        var installs = TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>();
        var install = installs.AddInstall(@"C:\Games\KSP2\KSP2_x64.exe", "Main");
        installs.SetActiveInstall(install.Id);
        install.LaunchArguments = "-secret-token abc123";

        var settingsTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();

        // Act
        string diagnosticInfo = settingsTabViewModel.BuildDiagnosticInfo();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(diagnosticInfo, Does.Contain("launcher process"));
            Assert.That(diagnosticInfo, Does.Contain("Culture:"));
            Assert.That(diagnosticInfo, Does.Contain("Download cache:"));
            Assert.That(diagnosticInfo, Does.Contain("Steam: not signed in"));
            Assert.That(diagnosticInfo, Does.Contain("Feeds:"));
            Assert.That(diagnosticInfo, Does.Contain("Wine runtime: Bundled (Wine 10)"));
            Assert.That(diagnosticInfo, Does.Contain("Rosetta: missing"));
            Assert.That(diagnosticInfo, Does.Contain("* Main [beta] launch=wine, graphicsJobs=on, launchArguments=set, free="));
            Assert.That(diagnosticInfo, Does.Not.Contain("abc123"), "Launch arguments can hold anything, so only whether they are set is reported.");
        });
    }

    [AvaloniaTest]
    public void BuildDiagnosticInfo_GameRunning_IncludesItsPlayerLogAndHidesTheHomeFolder()
    {
        // Arrange
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsMacOS()).Returns(false);
        TestAppBuilder.EnvironmentProvider.SetFolderPath(Environment.SpecialFolder.UserProfile, @"C:\Users\Jebediah Kerman");
        var fileSystem = TestAppBuilder.FileSystem;
        var gameData = @"C:\Users\Jebediah Kerman\AppData\LocalLow\Intercept Games\Kerbal Space Program 2";
        fileSystem.Directory.CreateDirectory(gameData);
        using var game = fileSystem.FileStream.New(fileSystem.Path.Combine(gameData, "Player.log"), FileMode.Create, FileAccess.Write, FileShare.Read);
        using (var writer = new StreamWriter(game, leaveOpen: true))
        {
            writer.WriteLine("NullReferenceException in the flight scene");
            writer.WriteLine("Loading C:/Users/Jebediah Kerman/AppData/LocalLow/Intercept Games/Kerbal Space Program 2/Saves/quicksave.json");
        }

        var settingsTabViewModel = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>();

        // Act
        string diagnosticInfo = settingsTabViewModel.BuildDiagnosticInfo();

        // Assert
        Assert.That(diagnosticInfo, Does.Contain("NullReferenceException in the flight scene"));
        Assert.That(diagnosticInfo, Does.Contain(@"Game data folder: ~\AppData\LocalLow"));
        Assert.That(diagnosticInfo, Does.Not.Contain("Jebediah"));
    }

    [AvaloniaTest]
    public void BuildDiagnosticInfo_HugePlayerLog_ReportsOnlyWholeLinesFromItsEnd()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsMacOS()).Returns(false);
        TestAppBuilder.EnvironmentProvider.SetFolderPath(Environment.SpecialFolder.UserProfile, @"C:\Users\Val");
        var fileSystem = TestAppBuilder.FileSystem;
        var gameData = @"C:\Users\Val\AppData\LocalLow\Intercept Games\Kerbal Space Program 2";
        fileSystem.Directory.CreateDirectory(gameData);
        var padding = new string('x', 10_000);
        fileSystem.File.WriteAllLines(fileSystem.Path.Combine(gameData, "Player.log"),
            Enumerable.Range(0, 40).Select(i => $"frame {i:00} {padding}"));

        var diagnosticInfo = TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>().BuildDiagnosticInfo();

        var playerLog = diagnosticInfo[diagnosticInfo.IndexOf("--- KSP2 Player.log ---", StringComparison.Ordinal)..]
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        Assert.That(playerLog, Is.Not.Empty);
        Assert.That(playerLog, Has.All.Match(@"^frame \d\d x{10000}$"), "A line cut by the seek should be left out.");
        Assert.That(playerLog[^1], Does.StartWith("frame 39 "));
        Assert.That(playerLog[0], Does.Not.StartWith("frame 00 "), "Only the end of a large log should be read.");
    }

    [AvaloniaTest]
    public void CopyDiagnosticInfoButton_ReportFails_KeepsTheLauncherRunning()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();
        var main = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = main };
        window.Show();
        main.CurrentTab = MainWindowViewModel.SettingsTabId;
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
        TestAppBuilder.DiskSpaceService.Setup(d => d.GetAvailableFreeSpace(It.IsAny<string>()))
            .Throws(new IOException("drive went away"));
        var copy = window.GetVisualDescendants().OfType<Button>()
            .Single(b => Equals(b.Content, "Copy Diagnostic Info"));

        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.That(() => { for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs(); }, Throws.Nothing);
    }
}
