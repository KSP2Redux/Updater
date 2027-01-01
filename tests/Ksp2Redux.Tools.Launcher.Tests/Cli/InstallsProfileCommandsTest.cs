using System.Text.RegularExpressions;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Tests.Models;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Cli;

public class InstallsProfileCommandsTest
{
    private const string GAME = @"C:\Games\Kerbal Space Program 2";

    private static (CliCommandHarness Harness, Guid Id) WithProfile()
    {
        var harness = new CliCommandHarness();
        var entry = harness.Installs.AddInstall(harness.CreateGame(GAME), "Testing");
        entry.LaunchArguments = "-popupwindow";
        return (harness, entry.Id);
    }

    [Test]
    public async Task Set_LaunchSettings_AreSavedToTheProfile()
    {
        // Arrange
        var (harness, id) = WithProfile();

        // Act
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context, new InstallsSetSettings
        {
            Install = "Testing",
            Arguments = " -popupwindow -screen-width 1920 ",
            GraphicsJobs = "off",
            KeepStockBackup = "on",
            SteamLaunch = "on",
            SteamAppId = "123",
        });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        var saved = harness.Installs.Entries.Single(e => e.Id == id);
        Assert.That(saved.LaunchArguments, Is.EqualTo("-popupwindow -screen-width 1920"));
        Assert.That(saved.DisableGraphicsJobs, Is.True);
        Assert.That(saved.KeepStockBackup, Is.True);
        Assert.That(saved.LaunchThroughSteam, Is.True);
        Assert.That(saved.SteamAppId, Is.EqualTo("123"));
        Assert.That(harness.FileSystem.File.ReadAllText(harness.Context.ConfigService.Config.StoragePath), Does.Contain("-screen-width 1920"));
    }

    [Test]
    public async Task Set_StockSourceNormalizesTrailingSeparator()
    {
        var (harness, id) = WithProfile();
        const string source = @"C:\Games\Original";
        harness.CreateGame(source);
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context,
            new InstallsSetSettings { Install = "Testing", StockSource = source + @"\" });

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Installs.Entries.Single(e => e.Id == id).StockSourceFolder, Is.EqualTo(source));
    }

    [TestCase(@"C:\")]
    [TestCase(@"C:\Games")]
    [TestCase(GAME)]
    [TestCase(@"Z:\Missing")]
    public async Task Set_InvalidOrOverlappingStockSourceLeavesProfileUnchanged(string source)
    {
        var (harness, id) = WithProfile();
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context,
            new InstallsSetSettings { Install = "Testing", StockSource = source, KeepStockBackup = "on" });

        Assert.That(exit, Is.EqualTo(ExitCode.USAGE_ERROR));
        var profile = harness.Installs.Entries.Single(e => e.Id == id);
        Assert.That(profile.StockSourceFolder, Is.Null);
        Assert.That(profile.KeepStockBackup, Is.False);
    }

    [Test]
    public async Task Set_ClearArguments_LeavesNone()
    {
        // Arrange
        var (harness, id) = WithProfile();

        // Act
        await new InstallsSetCommand().RunWithContextAsync(harness.Context, new InstallsSetSettings { Install = "Testing", ClearArguments = true });

        // Assert
        Assert.That(harness.Installs.Entries.Single(e => e.Id == id).LaunchArguments, Is.Empty);
    }

    [TestCase("maybe", null)]
    [TestCase(null, "sometimes")]
    public async Task Set_SwitchThatIsNeitherOnNorOff_ChangesNothing(string? graphicsJobs, string? steamLaunch)
    {
        // Arrange
        var (harness, id) = WithProfile();

        // Act
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context, new InstallsSetSettings
        {
            Install = "Testing",
            Arguments = "-changed",
            GraphicsJobs = graphicsJobs,
            SteamLaunch = steamLaunch,
        });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.USAGE_ERROR));
        Assert.That(harness.Installs.Entries.Single(e => e.Id == id).LaunchArguments, Is.EqualTo("-popupwindow"));
    }

    [Test]
    public async Task Set_ArgumentsAndClearArguments_IsAUsageError()
    {
        // Arrange
        var (harness, id) = WithProfile();

        // Act
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context,
            new InstallsSetSettings { Install = "Testing", Arguments = "-x", ClearArguments = true });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.USAGE_ERROR));
        Assert.That(harness.Installs.Entries.Single(e => e.Id == id).LaunchArguments, Is.EqualTo("-popupwindow"));
    }

    [Test]
    public async Task Set_NothingGiven_IsAUsageError()
    {
        // Arrange
        var (harness, _) = WithProfile();

        // Act
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context, new InstallsSetSettings { Install = "Testing" });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.USAGE_ERROR));
    }

    [TestCase("on", true)]
    [TestCase("OFF", false)]
    [TestCase("true", true)]
    [TestCase("0", false)]
    public void TryParseSwitch_OnOrOff_Parses(string value, bool expected)
    {
        // Act
        var ok = CliSwitch.TryParse(value, out var parsed);

        // Assert
        Assert.That(ok, Is.True);
        Assert.That(parsed, Is.EqualTo(expected));
    }

    [Test]
    public async Task Show_Profile_ReportsEveryLaunchSetting()
    {
        // Arrange
        var (harness, _) = WithProfile();

        // Act
        var exit = await new InstallsShowCommand().RunWithContextAsync(harness.Context, new InstallsShowSettings { Install = "Testing" });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        var json = harness.Json;
        Assert.That(json.GetProperty("launchArguments").GetString(), Is.EqualTo("-popupwindow"));
        Assert.That(json.GetProperty("graphicsJobs").GetBoolean(), Is.True);
        Assert.That(json.GetProperty("steamLaunch").GetBoolean(), Is.False);
        Assert.That(json.GetProperty("nativeLaunch").GetBoolean(), Is.False);
        Assert.That(json.GetProperty("nativeAvailable").GetBoolean(), Is.False);
        Assert.That(json.GetProperty("active").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Set_NativeLaunchValidatesTheNewPathAndCanBeClearedAfterDowngrade()
    {
        var (harness, id) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);
        const string mixed = @"C:\Games\Mixed";
        var exe = harness.CreateGame(mixed);
        var binary = Ksp2InstallTest.PutMacLayer(harness.FileSystem, mixed);
        var entry = harness.Installs.Entries.Single(e => e.Id == id);
        var command = new InstallsSetCommand();
        var exit = await command.RunWithContextAsync(harness.Context, new InstallsSetSettings
        {
            Install = "Testing", Path = mixed, NativeLaunch = "on",
        });

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("nativeLaunch").GetBoolean(), Is.True);
        Assert.That(entry.ExePath, Is.EqualTo(exe));
        Assert.That(entry.LaunchNatively, Is.True);
        harness.Results.GetStringBuilder().Clear();
        await new InstallsShowCommand().RunWithContextAsync(harness.Context, new InstallsShowSettings { Install = "Testing" });
        Assert.That(harness.Json.GetProperty("nativeAvailable").GetBoolean(), Is.True);
        Assert.That(harness.Json.GetProperty("nativeLaunch").GetBoolean(), Is.True);

        harness.FileSystem.File.Delete(binary);
        harness.Results.GetStringBuilder().Clear();
        exit = await command.RunWithContextAsync(harness.Context, new InstallsSetSettings { Install = "Testing", NativeLaunch = "off" });
        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(entry.LaunchNatively, Is.False);
    }

    [TestCase("on", false, true)]
    [TestCase("on", true, false)]
    [TestCase("maybe", true, true)]
    public async Task Set_InvalidNativeLaunchDoesNotPartiallyEditAProfile(string option, bool supported, bool installed)
    {
        var (harness, id) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(supported);
        if (installed) Ksp2InstallTest.PutMacLayer(harness.FileSystem, GAME);
        var exit = await new InstallsSetCommand().RunWithContextAsync(harness.Context,
            new InstallsSetSettings { Install = "Testing", Arguments = "-changed", NativeLaunch = option });

        Assert.That(exit, Is.EqualTo(ExitCode.USAGE_ERROR));
        var entry = harness.Installs.Entries.Single(e => e.Id == id);
        Assert.That(entry.LaunchNatively, Is.False);
        Assert.That(entry.LaunchArguments, Is.EqualTo("-popupwindow"));
    }

    [Test]
    public async Task Launch_ImmediatelyRejectedNativePlayerFailsEvenWithoutWaiting([Values] bool wait)
    {
        var (harness, lease) = WithNativeLaunch(() => TestHelpers.StartShortLivedPlayer(137));
        harness.GameProcesses.Setup(g => g.WaitForStartAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((string _, TimeSpan _, CancellationToken token) => new TaskCompletionSource<bool>().Task.WaitAsync(token));
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context,
            new LaunchSettings { NoBanner = true, ShouldWait = wait }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(exit, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        Assert.That(harness.Json.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain("137").And.Contain("game-output.log"));
        lease.Verify(l => l.Dispose(), Times.AtLeastOnce);
        harness.Wine.Verify(w => w.Detect(), Times.Never);
    }

    [Test]
    public async Task Launch_CleanEarlyNativeExitKeepsWaitResult()
    {
        var (harness, lease) = WithNativeLaunch(() => TestHelpers.StartShortLivedPlayer(0));
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context,
            new LaunchSettings { NoBanner = true, ShouldWait = true }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("exitCode").GetInt32(), Is.Zero);
        lease.Verify(l => l.Dispose(), Times.AtLeastOnce);
    }

    [Test]
    public async Task Launch_CancellingNativeStartupDoesNotStopThePlayer()
    {
        using var cancellation = new CancellationTokenSource();
        var (harness, lease) = WithNativeLaunch(System.Diagnostics.Process.GetCurrentProcess);
        harness.GameProcesses.Setup(g => g.WaitForStartAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((string _, TimeSpan _, CancellationToken token) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<bool>(token);
            });
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context,
            new LaunchSettings { NoBanner = true }, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(exit, Is.EqualTo(ExitCode.CANCELLED));
        lease.Verify(l => l.Dispose(), Times.AtLeastOnce);
        harness.GameProcesses.Verify(g => g.StopAsync(), Times.Never);
    }

    private static (CliCommandHarness Harness, Mock<IDisposable> Lease) WithNativeLaunch(Func<System.Diagnostics.Process> startPlayer)
    {
        var lease = new Mock<IDisposable>();
        var source = new Mock<IFullSourceInstallationService>();
        source.Setup(s => s.AcquireLaunchLease(GAME, It.IsAny<CancellationToken>())).Returns(lease.Object);
        var harness = new CliCommandHarness(source.Object);
        harness.Installs.AddInstall(harness.CreateGame(GAME), "Testing");
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);
        Ksp2InstallTest.PutMacLayer(harness.FileSystem, GAME);
        harness.Installs.ActiveEntry!.LaunchNatively = true;
        harness.GameProcesses.Setup(g => g.StartTracked(It.IsAny<System.Diagnostics.ProcessStartInfo>())).Returns(startPlayer);
        return (harness, lease);
    }

    [Test]
    public async Task SourcePlayerWithoutFacadeCanBeAddedAndLaunchItsAttachedNativePlayer()
    {
        var harness = new CliCommandHarness();
        string exe = harness.CreateGame(GAME);
        string binary = Ksp2InstallTest.PutMacLayer(harness.FileSystem, GAME);
        string managed = harness.FileSystem.Path.Combine(GAME, "KSP2_x64_Data", "Managed");
        string assembly = harness.FileSystem.Path.Combine(managed, "Ksp2Redux.dll");
        harness.FileSystem.File.WriteAllText(assembly, "source player");
        harness.Modules.Setup(m => m.ReadModule(harness.FileSystem.Path.Combine(managed, "Assembly-CSharp.dll")))
            .Throws(new FileNotFoundException());
        harness.Modules.Setup(m => m.ReadModule(assembly)).Returns(() => Ksp2InstallTest.ReduxVersionModule("Ksp2Redux"));
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);
        harness.GameProcesses.Setup(g => g.StartTracked(It.IsAny<System.Diagnostics.ProcessStartInfo>()))
            .Returns(() => System.Diagnostics.Process.GetCurrentProcess());
        harness.GameProcesses.Setup(g => g.WaitForStartAsync(GAME, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var added = await new InstallsAddCommand().RunWithContextAsync(harness.Context,
            new InstallsAddSettings { Path = exe, Name = "Source" });
        Assert.That(added, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("version").GetString(), Is.EqualTo("0.2.9.0.105289"));
        Assert.That(harness.Installs.Ksp2?.HasManagedCatalog, Is.False);
        harness.Results.GetStringBuilder().Clear();
        var selected = await new InstallsSetCommand().RunWithContextAsync(harness.Context,
            new InstallsSetSettings { Install = "Source", NativeLaunch = "on" });
        Assert.That(selected, Is.EqualTo(ExitCode.SUCCESS));
        harness.Results.GetStringBuilder().Clear();
        var launched = await new LaunchCommand().RunWithContextAsync(harness.Context,
            new LaunchSettings { Install = "Source", NoBanner = true });
        Assert.That(launched, Is.EqualTo(ExitCode.SUCCESS));
        harness.GameProcesses.Verify(g => g.StartTracked(It.Is<System.Diagnostics.ProcessStartInfo>(s =>
            s.WorkingDirectory == GAME && s.ArgumentList.Contains(binary))), Times.Once);
    }

    [Test]
    public async Task Launch_OnNativeMac_UsesTheSelectedProfileAndKeepsGameOutputOutOfJson()
    {
        var (harness, _) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);
        const string mixed = @"C:\Games\Mixed";
        var entry = harness.Installs.AddInstall(harness.CreateGame(mixed), "Native");
        var binary = Ksp2InstallTest.PutMacLayer(harness.FileSystem, mixed);
        entry.LaunchNatively = true;
        entry.LaunchThroughSteam = true;
        entry.LaunchArguments = "-logFile \"my log.txt\"";
        harness.GameProcesses.Setup(g => g.StartTracked(It.IsAny<System.Diagnostics.ProcessStartInfo>()))
            .Returns(() => System.Diagnostics.Process.GetCurrentProcess());
        harness.GameProcesses.Setup(g => g.WaitForStartAsync(mixed, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { Install = "Native", NoBanner = true });

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("runtime").GetString(), Is.EqualTo("native"));
        harness.Wine.Verify(w => w.Detect(), Times.Never);
        harness.GameProcesses.Verify(g => g.StartTracked(It.Is<System.Diagnostics.ProcessStartInfo>(s =>
            s.WorkingDirectory == mixed && s.Environment["REDUX_GAME_PROGRAM"] == binary &&
            s.Environment["REDUX_GAME_OUTPUT"]!.EndsWith("game-output.log") && s.Arguments.EndsWith(entry.LaunchArguments))), Times.Once);
    }

    [Test]
    public async Task Doctor_ReportsRecoveryDetailsWithoutTheOriginalFolderPath()
    {
        var (harness, id) = WithProfile();
        harness.Modules.Setup(m => m.ReadModule(It.IsAny<string>()))
            .Returns(() => TestHelpers.GenerateMockVersionID(("VERSION_TEXT", "0.2.9.0.109473"),
                ("DEBUG_INFO", "BUILD_INFO"), ("CHANNEL_NAME", "beta")).module);
        const string original = @"C:\PrivateStockFolder";
        harness.FileSystem.Directory.CreateDirectory(original);
        harness.Installs.Entries.Single(e => e.Id == id).StockSourceFolder = original;
        harness.FileSystem.File.WriteAllText(harness.FileSystem.Path.Combine(GAME, "uninstall.zip"), "truncated");

        await new DoctorCommand().RunWithContextAsync(harness.Context, new DoctorSettings { IsOffline = true });

        var row = harness.Json.GetProperty("installs")[0];
        Assert.That(row.GetProperty("InstallType").GetString(), Is.EqualTo("legacy"));
        Assert.That(row.GetProperty("Backup").GetString(), Does.StartWith("invalid"));
        Assert.That(row.GetProperty("OriginalGameFolder").GetString(), Does.StartWith("available"));
        Assert.That(harness.Results.ToString(), Does.Not.Contain("PrivateStockFolder"));
    }

    [Test]
    public async Task Doctor_ReportsTheNativeOptInAndWhetherThisInstallCanLaunchIt()
    {
        var (harness, id) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);
        harness.Installs.Entries.Single(e => e.Id == id).LaunchNatively = true;
        var binary = Ksp2InstallTest.PutMacLayer(harness.FileSystem, GAME);
        var doctor = new DoctorCommand();
        await doctor.RunWithContextAsync(harness.Context, new DoctorSettings { IsOffline = true });
        Assert.That(harness.Json.GetProperty("nativeLaunch").GetBoolean(), Is.True);
        Assert.That(harness.Json.GetProperty("nativeAvailable").GetBoolean(), Is.True);

        harness.FileSystem.File.Delete(binary);
        harness.Results.GetStringBuilder().Clear();
        await doctor.RunWithContextAsync(harness.Context, new DoctorSettings { IsOffline = true });
        Assert.That(harness.Json.GetProperty("nativeLaunch").GetBoolean(), Is.True);
        Assert.That(harness.Json.GetProperty("nativeAvailable").GetBoolean(), Is.False);
    }

    [Test]
    public async Task Launch_OnMacWhenNativeLayerIsGone_OffersAnExplicitSwitchBackToWine()
    {
        var (harness, id) = WithProfile();
        var entry = harness.Installs.Entries.Single(e => e.Id == id);
        entry.LaunchNatively = true;
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);

        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { NoBanner = true });

        Assert.That(exit, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        Assert.That(entry.LaunchNatively, Is.True);
        harness.Wine.Verify(w => w.Detect(), Times.Never);
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain("--native-launch off"));
        Assert.That(CliParsingTest.Parse<InstallsSetSettings>(["installs", "set", "Testing", "--native-launch", "off"]), Is.Zero);
    }

    [Test]
    public async Task Delete_Confirmed_DeletesTheGameAndItsProfile()
    {
        // Arrange
        var (harness, id) = WithProfile();

        // Act
        var exit = await new InstallsDeleteCommand().RunWithContextAsync(harness.Context, new InstallsDeleteSettings { Install = "Testing", AssumeYes = true });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.FileSystem.Directory.Exists(GAME), Is.False);
        Assert.That(harness.Installs.Entries.Any(e => e.Id == id), Is.False);
        Assert.That(harness.Json.GetProperty("deleted").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Delete_ConfirmedForSteamCommon_KeepsBothGamesAndProfile()
    {
        const string common = @"L:\SteamLibrary\steamapps\common";
        var harness = new CliCommandHarness();
        string exe = harness.CreateGame(common);
        var entry = harness.Installs.AddInstall(exe, "Testing");
        harness.FileSystem.File.WriteAllText(@"L:\SteamLibrary\steamapps\appmanifest_954850.acf", "manifest");
        harness.FileSystem.Directory.CreateDirectory($@"{common}\Other Game");
        harness.FileSystem.File.WriteAllText($@"{common}\Other Game\game.exe", "other game");

        int exit = await new InstallsDeleteCommand().RunWithContextAsync(harness.Context,
            new InstallsDeleteSettings { Install = "Testing", AssumeYes = true });

        Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_FAILED));
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain("Steam").And.Contain(common));
        Assert.That(harness.FileSystem.File.Exists(exe), Is.True);
        Assert.That(harness.FileSystem.File.ReadAllText($@"{common}\Other Game\game.exe"), Is.EqualTo("other game"));
        Assert.That(harness.Installs.Entries.Any(e => e.Id == entry.Id), Is.True);
    }

    [Test]
    public async Task Delete_NoTerminalAndNoYes_DeletesNothing()
    {
        // Arrange
        var (harness, id) = WithProfile();

        // Act
        var exit = await new InstallsDeleteCommand().RunWithContextAsync(harness.Context, new InstallsDeleteSettings { Install = "Testing" });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.USAGE_ERROR));
        Assert.That(harness.FileSystem.File.Exists($@"{GAME}\KSP2_x64.exe"), Is.True);
        Assert.That(harness.Installs.Entries.Any(e => e.Id == id), Is.True);
    }

    [Test]
    public async Task Delete_NotAGameFolder_DeletesNothing()
    {
        // Arrange
        var (harness, id) = WithProfile();
        harness.FileSystem.Directory.Delete($@"{GAME}\KSP2_x64_Data", recursive: true);

        // Act
        var exit = await new InstallsDeleteCommand().RunWithContextAsync(harness.Context, new InstallsDeleteSettings { Install = "Testing", AssumeYes = true });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_NOT_FOUND));
        Assert.That(harness.FileSystem.File.Exists($@"{GAME}\KSP2_x64.exe"), Is.True);
        Assert.That(harness.Installs.Entries.Any(e => e.Id == id), Is.True);
    }

    // Steam cannot run KSP2 on macOS.
    [Test]
    public async Task Launch_OnMacOSWithSteamLaunchTicked_GoesThroughWineAndSaysWhenThereIsNone()
    {
        // Arrange
        var (harness, id) = WithProfile();
        harness.Installs.Entries.Single(e => e.Id == id).LaunchThroughSteam = true;
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.Wine.Setup(w => w.Detect()).Returns((WineRuntime?)null);

        // Act
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { NoBanner = true });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain("compatibility runtime"));
        harness.Wine.Verify(w => w.Detect(), Times.Once);
    }

    [Test]
    public async Task Launch_MissingWineOffersInstalledNativePlayerWithoutAutomaticallySwitching()
    {
        var (harness, id) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.OperatingSystem.Setup(o => o.IsNativeMacOS()).Returns(true);
        Ksp2InstallTest.PutMacLayer(harness.FileSystem, GAME);
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { NoBanner = true });
        Assert.That(exit, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain($"{id} --native-launch on"));
        Assert.That(harness.Installs.ActiveEntry!.LaunchNatively, Is.False);
        harness.GameProcesses.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Launch_OnMacOSWithoutRosetta_SaysHowToInstallIt()
    {
        // Arrange
        var (harness, _) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsMacOS()).Returns(true);
        harness.Wine.Setup(w => w.Detect()).Returns(new WineRuntime(WineRuntimeKind.Bundled, "Wine", "/runtime/wine/bin/wine", "/runtime", "/prefix"));
        harness.Wine.Setup(w => w.IsRosettaInstalled()).Returns(false);

        // Act
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { NoBanner = true });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain("softwareupdate --install-rosetta"));
        harness.Wine.Verify(w => w.PrepareAsync(It.IsAny<WineRuntime>(), It.IsAny<Action<LogMessage>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Launch_OnLinuxWithoutSteamLaunch_SaysToTurnItOn()
    {
        // Arrange
        var (harness, _) = WithProfile();
        harness.OperatingSystem.Setup(o => o.IsLinux()).Returns(true);

        // Act
        var exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { NoBanner = true });

        // Assert
        Assert.That(exit, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        var hint = Regex.Match(harness.Json.GetProperty("error").GetString()!, "'redux-launcher-cli ([^']*)'").Groups[1].Value;
        string[] args = [.. Regex.Matches(hint, "\"([^\"]*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value)];
        Assert.That(CliParsingTest.Parse<InstallsSetSettings>(args), Is.Zero);
        Assert.That(args, Is.EqualTo(new[] { "installs", "set", "Testing", "--steam-launch", "on" }));
    }
}
