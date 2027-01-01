using System.IO.Abstractions;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class Ksp2GameUninstallServiceTest
{
    private const string GAME = @"C:\Games\Kerbal Space Program 2";
    private const string STEAM_GAME = @"D:\SteamLibrary\steamapps\common\Kerbal Space Program 2";

    private MockFileSystem _fileSystem = null!;
    private Ksp2GameUninstallService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _fileSystem = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Windows));
        _service = CreateService(_fileSystem);
    }

    private static Ksp2GameUninstallService CreateService(IFileSystem files) =>
        new(files, Mock.Of<ILogService>(), new InstallationStateService(files, new ZipFileService(files)));

    private void CreateGame(string folder)
    {
        _fileSystem.Directory.CreateDirectory(_fileSystem.Path.Combine(folder, "KSP2_x64_Data", "Managed"));
        _fileSystem.File.WriteAllText(_fileSystem.Path.Combine(folder, "KSP2_x64.exe"), "exe");
        _fileSystem.File.WriteAllText(_fileSystem.Path.Combine(folder, "KSP2_x64_Data", "Managed", "Assembly-CSharp.dll"), "dll");
    }

    [Test]
    public void Inspect_StandaloneInstall_CanBeDeleted()
    {
        // Arrange
        CreateGame(GAME);

        // Act
        var removal = _service.Inspect(_fileSystem.Path.Combine(GAME, "KSP2_x64.exe"));

        // Assert
        Assert.That(removal, Is.EqualTo(new Ksp2GameRemoval(Ksp2GameRemovalKind.DeleteFolder, GAME)));
    }

    [Test]
    public void Inspect_ExeWithoutTheGameDataBesideIt_IsNotDeletable()
    {
        // Arrange
        _fileSystem.Directory.CreateDirectory(@"C:\Users\Eivind\Downloads");
        _fileSystem.File.WriteAllText(@"C:\Users\Eivind\Downloads\KSP2_x64.exe", "exe");
        _fileSystem.File.WriteAllText(@"C:\Users\Eivind\Downloads\taxes.pdf", "important");

        // Act
        var removal = _service.Inspect(@"C:\Users\Eivind\Downloads\KSP2_x64.exe");

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.NotAGameFolder));
    }

    // A portable copy unpacked loose into a shared folder passes the exe and data checks, and deleting the folder
    // would take everything else in it.
    [Test]
    public void Inspect_GameUnpackedBesideAnotherProgram_IsNotDeletable()
    {
        // Arrange
        const string downloads = @"C:\Users\Eivind\Downloads";
        CreateGame(downloads);
        _fileSystem.File.WriteAllText(_fileSystem.Path.Combine(downloads, "SteamSetup.exe"), "installer");

        // Act
        var removal = _service.Inspect(_fileSystem.Path.Combine(downloads, "KSP2_x64.exe"));

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.NotAGameFolder));
    }

    [Test]
    public void Inspect_GameUnpackedAmongManyUnrelatedFiles_IsNotDeletable()
    {
        // Arrange
        const string downloads = @"C:\Users\Eivind\Downloads";
        CreateGame(downloads);
        for (var i = 0; i < 11; i++)
        {
            _fileSystem.File.WriteAllText(_fileSystem.Path.Combine(downloads, $"document{i}.pdf"), "important");
        }

        // Act
        var removal = _service.Inspect(_fileSystem.Path.Combine(downloads, "KSP2_x64.exe"));

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.NotAGameFolder));
    }

    [Test]
    public void Inspect_GameAtTheRootOfADrive_IsNotDeletable()
    {
        // Arrange
        CreateGame(@"D:\");

        // Act
        var removal = _service.Inspect(@"D:\KSP2_x64.exe");

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.NotAGameFolder));
    }

    [Test]
    public void Inspect_ModdedReduxInstall_CanBeDeleted()
    {
        // Arrange
        CreateGame(GAME);
        foreach (var folder in new[] { "MonoBleedingEdge", "PDLauncher", "Redux", "BepInEx", "mods", ".egstore" })
        {
            _fileSystem.Directory.CreateDirectory(_fileSystem.Path.Combine(GAME, folder));
        }
        foreach (var file in new[]
                 {
                     "UnityPlayer.dll", "UnityCrashHandler64.exe", "prepatched.nodelete", "redux.log",
                     "redux.log.old", "Ksp2.log", "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt",
                     "ReShade.ini", "dxgi.dll", "notes.txt"
                 })
        {
            _fileSystem.File.WriteAllText(_fileSystem.Path.Combine(GAME, file), "x");
        }
        // An unreadable backup protects the folder, so the legacy backup is a valid empty archive.
        byte[] emptyZip = [0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        _fileSystem.File.WriteAllBytes(_fileSystem.Path.Combine(GAME, "uninstall.zip"), emptyZip);

        // Act
        var removal = _service.Inspect(_fileSystem.Path.Combine(GAME, "KSP2_x64.exe"));

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.DeleteFolder));
    }

    [Test]
    public void Inspect_FolderGone_IsMissing()
    {
        // Act
        var removal = _service.Inspect(_fileSystem.Path.Combine(GAME, "KSP2_x64.exe"));

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.Missing));
    }

    // Deleting a Steam library copy behind Steam's back leaves Steam believing it is still installed.
    [Test]
    public void Inspect_SteamLibraryInstall_GoesThroughSteam()
    {
        // Arrange
        CreateGame(STEAM_GAME);
        _fileSystem.File.WriteAllText(@"D:\SteamLibrary\steamapps\appmanifest_954850.acf", "manifest");

        // Act
        var removal = _service.Inspect(_fileSystem.Path.Combine(STEAM_GAME, "KSP2_x64.exe"));

        // Assert
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.UninstallThroughSteam));
    }

    [Test]
    public async Task DeleteAsync_InSteamLibraryWithoutSteamManifest_DeletesOnlyTheGame()
    {
        CreateGame(STEAM_GAME);
        const string neighbor = @"D:\SteamLibrary\steamapps\common\Other Game";
        _fileSystem.Directory.CreateDirectory(neighbor);
        _fileSystem.File.WriteAllText($@"{neighbor}\game.exe", "other game");
        var removal = _service.Inspect(_fileSystem.Path.Combine(STEAM_GAME, "KSP2_x64.exe"));
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.DeleteFolder));

        await _service.DeleteAsync(removal);

        Assert.That(_fileSystem.Directory.Exists(STEAM_GAME), Is.False);
        Assert.That(_fileSystem.File.ReadAllText($@"{neighbor}\game.exe"), Is.EqualTo("other game"));
    }

    [TestCase(@"D:\SteamLibrary")]
    [TestCase(@"D:\SteamLibrary\steamapps")]
    [TestCase(@"D:\SteamLibrary\steamapps\common")]
    [TestCase(@"D:\SteamLibrary\SteamApps\COMMON\Other Game\..")]
    public void Inspect_LooseGameInSharedSteamFolder_IsProtectedEvenWithoutManifest(string folder)
    {
        const string neighbor = @"D:\SteamLibrary\steamapps\common\Other Game";
        _fileSystem.Directory.CreateDirectory(neighbor);
        _fileSystem.File.WriteAllText($@"{neighbor}\game.exe", "other game");
        CreateGame(folder);

        var removal = _service.Inspect(_fileSystem.Path.Combine(folder, "KSP2_x64.exe"));

        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.Protected));
        Assert.That(removal.ProtectionReason, Does.Contain("Steam"));
    }

    [Test]
    public void Inspect_MixedCaseSteamAppsOnCaseSensitiveDrive_ProtectsLibraryRoot()
    {
        _fileSystem = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Linux));
        _fileSystem.Directory.CreateDirectory("/games/SteamApps/common/Other Game");
        CreateGame("/games");

        var removal = CreateService(_fileSystem).Inspect("/games/KSP2_x64.exe");

        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.Protected));
    }

    [Test]
    public async Task DeleteAsync_FolderBecameASteamLibrary_LeavesFilesAndAttributesAlone()
    {
        CreateGame(GAME);
        var removal = _service.Inspect($@"{GAME}\KSP2_x64.exe");
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.DeleteFolder));

        const string neighbor = $@"{GAME}\steamapps\common\Other Game";
        const string file = $@"{neighbor}\game.exe";
        _fileSystem.Directory.CreateDirectory(neighbor);
        _fileSystem.File.WriteAllText(file, "other game");
        _fileSystem.File.SetAttributes(file, FileAttributes.ReadOnly);

        await Assert.ThrowsAsync<IOException>(() => _service.DeleteAsync(removal));

        Assert.That(_fileSystem.File.ReadAllText(file), Is.EqualTo("other game"));
        Assert.That(_fileSystem.File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly), Is.True);
        Assert.That(_fileSystem.File.Exists($@"{GAME}\KSP2_x64.exe"), Is.True);
    }

    [Test]
    public async Task DeleteAsync_SteamManifestAppearsWhileClearingReadOnlyFiles_LeavesGameForSteam()
    {
        CreateGame(STEAM_GAME);
        const string exe = $@"{STEAM_GAME}\KSP2_x64.exe";
        const string manifest = @"D:\SteamLibrary\steamapps\appmanifest_954850.acf";
        _fileSystem.File.SetAttributes(exe, FileAttributes.ReadOnly);
        var removal = _service.Inspect(exe);
        Assert.That(removal.Kind, Is.EqualTo(Ksp2GameRemovalKind.DeleteFolder));

        var files = new Mock<IFile>();
        files.Setup(f => f.Exists(It.IsAny<string>())).Returns((string path) => _fileSystem.File.Exists(path));
        files.Setup(f => f.GetAttributes(It.IsAny<string>())).Returns((string path) => _fileSystem.File.GetAttributes(path));
        files.Setup(f => f.SetAttributes(exe, It.IsAny<FileAttributes>())).Callback<string, FileAttributes>((path, attributes) =>
        {
            _fileSystem.File.SetAttributes(path, attributes);
            _fileSystem.File.WriteAllText(manifest, "manifest");
        });
        var service = CreateService(Mock.Of<IFileSystem>(fs =>
            fs.File == files.Object && fs.Path == _fileSystem.Path && fs.Directory == _fileSystem.Directory));

        await Assert.ThrowsAsync<IOException>(() => service.DeleteAsync(removal));

        Assert.That(_fileSystem.File.Exists(manifest), Is.True);
        Assert.That(_fileSystem.File.Exists(exe), Is.True);
    }

    [Test]
    public async Task DeleteAsync_DeletesTheWholeInstallAndNothingBeside()
    {
        // Arrange
        CreateGame(GAME);
        _fileSystem.Directory.CreateDirectory(@"C:\Games\Other Game");
        var readOnlyFile = _fileSystem.Path.Combine(GAME, "readonly.txt");
        _fileSystem.File.WriteAllText(readOnlyFile, "x");
        _fileSystem.File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);

        // Act
        await _service.DeleteAsync(_service.Inspect(_fileSystem.Path.Combine(GAME, "KSP2_x64.exe")));

        // Assert
        Assert.That(_fileSystem.Directory.Exists(GAME), Is.False);
        Assert.That(_fileSystem.Directory.Exists(@"C:\Games\Other Game"), Is.True);
    }

    [Test]
    public async Task DeleteAsync_NotAGameFolder_Throws()
    {
        // Arrange
        _fileSystem.Directory.CreateDirectory(@"C:\Users\Eivind\Downloads");

        // Act
        var removal = new Ksp2GameRemoval(Ksp2GameRemovalKind.NotAGameFolder, @"C:\Users\Eivind\Downloads");

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.DeleteAsync(removal));
        Assert.That(_fileSystem.Directory.Exists(@"C:\Users\Eivind\Downloads"), Is.True);
    }
}
