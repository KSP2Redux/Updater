using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class GameDataFolderServiceTest
{
    private const string SUPPORT = "/Users/eivind/Library/Application Support";
    private const string EDITOR = SUPPORT + "/Intercept Games/Kerbal Space Program 2";
    private const string PLAYER = SUPPORT + "/com.Intercept-Games.Kerbal-Space-Program-2";
    private const string OLD_PLAYER = SUPPORT + "/unity.Intercept Games.Kerbal Space Program 2";

    private static GameDataFolderService Build(bool isLinux, string userProfile = @"C:\Users\Eivind",
        bool isMacOS = false, string? macGameDataFolder = null, MockFileSystem? fs = null, string support = SUPPORT)
    {
        var fileSystem = fs ?? new MockFileSystem(o => o.SimulatingOperatingSystem(
            isLinux ? SimulationMode.Linux : SimulationMode.Windows));

        var environment = new Mock<IEnvironmentProvider>();
        environment.Setup(e => e.GetFolderPath(Environment.SpecialFolder.UserProfile)).Returns(userProfile);
        environment.Setup(e => e.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            .Returns(support);

        var operatingSystem = new Mock<IOperatingSystemService>();
        operatingSystem.Setup(o => o.IsLinux()).Returns(isLinux);
        operatingSystem.Setup(o => o.IsMacOS()).Returns(isMacOS);

        var wineRuntime = new Mock<IWineRuntimeService>();
        wineRuntime.Setup(w => w.GetGameDataFolder()).Returns(macGameDataFolder);

        return new GameDataFolderService(fileSystem, environment.Object, operatingSystem.Object, wineRuntime.Object);
    }

    private static Ksp2InstallEntry Entry(string exePath, string steamAppId = "954850") =>
        new() { ExePath = exePath, SteamAppId = steamAppId };

    // LocalLow has no SpecialFolder of its own, so it is built off the user profile.
    [Test]
    public void Resolve_OnWindows_IsTheLocalLowFolder()
    {
        // Arrange
        GameDataFolderService service = Build(isLinux: false);

        // Act
        string? folder = service.Resolve(Entry(@"C:\Games\KSP2\KSP2_x64.exe"));

        // Assert
        Assert.That(folder, Is.EqualTo(@"C:\Users\Eivind\AppData\LocalLow\Intercept Games\Kerbal Space Program 2"));
    }

    // The install is not consulted on Windows, so a machine with no install configured still gets a
    // folder to open.
    [Test]
    public void Resolve_OnWindowsWithNoInstall_StillResolves()
    {
        // Arrange
        GameDataFolderService service = Build(isLinux: false);

        // Act
        string? folder = service.Resolve(null);

        // Assert
        Assert.That(folder, Does.EndWith("Kerbal Space Program 2"));
    }

    // Under Proton the game writes into the Steam prefix beside the install rather than into the
    // real home directory.
    [Test]
    public void Resolve_OnLinux_IsInsideTheProtonPrefixBesideTheInstall()
    {
        // Arrange
        GameDataFolderService service = Build(isLinux: true);

        // Act
        string? folder = service.Resolve(Entry("/home/eivind/.steam/steam/steamapps/common/Kerbal Space Program 2/KSP2_x64.exe"));

        // Assert
        Assert.That(folder, Is.EqualTo(
            "/home/eivind/.steam/steam/steamapps/compatdata/954850/pfx/drive_c/users/steamuser/AppData/LocalLow/Intercept Games/Kerbal Space Program 2"));
    }

    [Test]
    public void Resolve_OnLinuxWithADifferentAppId_UsesThatPrefix()
    {
        // Arrange
        GameDataFolderService service = Build(isLinux: true);

        // Act
        string? folder = service.Resolve(Entry("/games/steamapps/common/KSP2/KSP2_x64.exe", steamAppId: "123456"));

        // Assert
        Assert.That(folder, Does.Contain("/compatdata/123456/pfx/"));
    }

    // An install outside a steamapps folder has no prefix to look in, and guessing would send the
    // user somewhere that does not exist.
    [Test]
    public void Resolve_OnLinuxOutsideSteam_FindsNothing()
    {
        // Arrange
        GameDataFolderService service = Build(isLinux: true);

        // Act
        string? folder = service.Resolve(Entry("/opt/ksp2/KSP2_x64.exe"));

        // Assert
        Assert.That(folder, Is.Null);
    }

    [Test]
    public void Resolve_OnLinuxWithNoInstall_FindsNothing()
    {
        // Arrange
        GameDataFolderService service = Build(isLinux: true);

        // Act
        string? folder = service.Resolve(null);

        // Assert
        Assert.That(folder, Is.Null);
    }

    // KSP2 runs inside a Wine prefix on macOS, so its data folder is wherever that prefix keeps it.
    [Test]
    public void Resolve_OnMacOS_IsTheFolderInsideTheWinePrefix()
    {
        // Arrange
        const string prefixFolder = "/Users/eivind/Library/Application Support/Ksp2Redux/wine-prefix/drive_c/users/eivind/AppData/LocalLow/Intercept Games/Kerbal Space Program 2";
        GameDataFolderService service = Build(isLinux: false, isMacOS: true, macGameDataFolder: prefixFolder);

        // Act
        string? folder = service.Resolve(Entry("/Users/eivind/Games/KSP2/KSP2_x64.exe"));

        // Assert
        Assert.That(folder, Is.EqualTo(prefixFolder));
    }

    // The native app is a Unity player of its own, so its saves are outside every Wine prefix.
    [TestCase(false, false, PLAYER)]
    [TestCase(false, true, PLAYER)]
    [TestCase(true, false, EDITOR)]
    [TestCase(true, true, EDITOR)]
    [TestCase(false, false, PLAYER, true)]
    [TestCase(false, true, PLAYER, true)]
    [TestCase(true, false, EDITOR, true)]
    [TestCase(true, true, EDITOR, true)]
    public void Resolve_OnMacOSWithNativeLaunch_IsTheUnityDataFolder(bool editor, bool player, string expected, bool oldPlayer = false)
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Linux));
        if (editor) fs.Directory.CreateDirectory(EDITOR);
        if (player) fs.Directory.CreateDirectory(PLAYER);
        if (oldPlayer) fs.Directory.CreateDirectory(OLD_PLAYER);
        GameDataFolderService service = Build(isLinux: false, isMacOS: true, macGameDataFolder: "/wine/prefix/folder", fs: fs);
        Ksp2InstallEntry entry = Entry("/Users/eivind/Games/KSP2/KSP2_x64.exe");
        entry.LaunchNatively = true;

        Assert.That(service.Resolve(entry), Is.EqualTo(expected));
        Assert.That(fs.Directory.Exists(EDITOR), Is.EqualTo(editor));
        Assert.That(fs.Directory.Exists(PLAYER), Is.EqualTo(player));
        Assert.That(fs.Directory.Exists(OLD_PLAYER), Is.EqualTo(oldPlayer));
        entry.LaunchNatively = false;
        Assert.That(service.Resolve(entry), Is.EqualTo("/wine/prefix/folder"));
    }

    [Test]
    public void MissingApplicationSupportUsesTheMacHomeWithoutCreatingFolders()
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Linux));
        var service = Build(isLinux: false, isMacOS: true, userProfile: "/Users/eivind", support: "", fs: fs);
        var entry = Entry("/games/KSP2/KSP2_x64.exe");
        entry.LaunchNatively = true;

        Assert.That(service.Resolve(entry), Is.EqualTo(PLAYER));
        Assert.That(fs.Directory.Exists(SUPPORT), Is.False);
    }

    [Test]
    public void MissingApplicationSupportDoesNotRedirectNativeSavesToTheWorkingDirectory()
    {
        var service = Build(isLinux: true, isMacOS: true, support: "");
        var entry = Entry("/games/KSP2/KSP2_x64.exe");
        entry.LaunchNatively = true;
        Assert.That(service.Resolve(entry), Is.Null);
    }

    [Test]
    public void SaveBackupsAndRestoresStayInTheChosenRuntimeAfterDowngrade()
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Linux));
        const string wine = "/wine/prefix/game";
        var folders = Build(isLinux: false, isMacOS: true, macGameDataFolder: wine, fs: fs);
        var entry = Entry("/games/KSP2/KSP2_x64.exe");
        var installs = new Mock<IKsp2InstallService>();
        installs.Setup(i => i.ActiveEntry).Returns(entry);
        installs.Setup(i => i.Entries).Returns([entry]);
        var config = Mock.Of<ILauncherConfigService>(c => c.GetLocalStorageDirectory() == "/launcher");
        var backups = new SaveBackupService(fs, new ZipFileService(fs), folders, installs.Object, config);
        fs.Directory.CreateDirectory(PLAYER + "/Saves");
        fs.Directory.CreateDirectory(OLD_PLAYER + "/Saves");
        fs.Directory.CreateDirectory(wine + "/Saves");
        fs.File.WriteAllText(PLAYER + "/Saves/game.json", "native");
        fs.File.WriteAllText(OLD_PLAYER + "/Saves/game.json", "unrelated");
        fs.File.WriteAllText(wine + "/Saves/game.json", "wine");

        var wineBackup = backups.BackUp("/games/KSP2")!;
        entry.LaunchNatively = true;
        Assert.That(backups.List(), Is.Empty);
        var nativeBackup = backups.BackUp("/games/KSP2")!;
        fs.File.WriteAllText(PLAYER + "/Saves/game.json", "new native");
        Assert.Throws<InvalidOperationException>(() => backups.Restore(wineBackup));
        backups.Restore(nativeBackup);
        Assert.That(fs.File.ReadAllText(PLAYER + "/Saves/game.json"), Is.EqualTo("native"));
        Assert.That(fs.File.ReadAllText(OLD_PLAYER + "/Saves/game.json"), Is.EqualTo("unrelated"));
        Assert.That(fs.Directory.Exists(EDITOR), Is.False);

        entry.LaunchNatively = false;
        Assert.That(backups.List().Single().Path, Is.EqualTo(wineBackup.Path));
        fs.File.WriteAllText(wine + "/Saves/game.json", "new wine");
        backups.Restore(wineBackup);
        Assert.That(fs.File.ReadAllText(wine + "/Saves/game.json"), Is.EqualTo("wine"));
        Assert.That(fs.File.ReadAllText(PLAYER + "/Saves/game.json"), Is.EqualTo("native"));
    }
}
