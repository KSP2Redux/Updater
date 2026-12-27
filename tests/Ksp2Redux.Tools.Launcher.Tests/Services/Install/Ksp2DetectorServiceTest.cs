using System.Text.Json;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class Ksp2DetectorServiceTest
{
    private const string SteamRoot = @"C:\Program Files (x86)\Steam";

    [TestCase("steam"), TestCase("root"), Platform("Linux")]
    public async Task NativeLinux_SteamAliasDetectionAndLegacyProfilesReserveTheSameInstallationAsync(string alias)
    {
        using var fixture = new NativeLinuxFixture($"-steam-{alias}");
        var fs = fixture.FileSystem;
        string storage = fs.Path.Combine(fixture.Root, "launcher");
        var env = new Mock<IEnvironmentProvider>();
        env.Setup(e => e.GetFolderPath(Environment.SpecialFolder.UserProfile)).Returns(fixture.Root);
        env.Setup(e => e.GetEnvironmentVariable("KSP2REDUX_LAUNCHER_STORAGE")).Returns(storage);
        var log = Mock.Of<ILogService>();
        var os = new OperatingSystemService();
        string steam = fs.Path.Combine(fixture.Root, ".local/share/Steam");
        string link = fs.Path.Combine(fixture.Root, ".steam", alias);
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(link)!);
        fs.Directory.CreateSymbolicLink(link, "../.local/share/Steam");
        const string gamePath = "steamapps/common/Kerbal Space Program 2";
        string game = fs.Path.Combine(steam, gamePath);
        string oldGame = fs.Path.Combine(link, gamePath);
        string exe = fs.Path.Combine(game, Ksp2Install.KSP2_EXE_NAME);
        fs.Directory.CreateDirectory(game);
        fs.File.WriteAllText(exe, "old snapshot");
        string manifest = fs.Path.Combine(steam, "steamapps/appmanifest_954850.acf");
        fs.File.WriteAllText(manifest, "\"installdir\" \"Kerbal Space Program 2\"");

        var detector = new Ksp2DetectorService(fs, env.Object, os, log);
        Assert.That(detector.DetectKsp2InstallLocation(), Is.EqualTo(exe));

        var entry = new Ksp2InstallEntry { ExePath = fs.Path.Combine(oldGame, Ksp2Install.KSP2_EXE_NAME), LaunchThroughSteam = true };
        var original = new LauncherConfig { Ksp2Installs = [entry], ActiveKsp2InstallId = entry.Id };
        fs.Directory.CreateDirectory(storage);
        string path = fs.Path.Combine(storage, "redux-launcher-config.json");
        fs.File.WriteAllText(path, JsonSerializer.Serialize(original));
        LauncherConfigService Load() => new(fs, env.Object, Mock.Of<IMessageBoxService>(), log);
        fs.File.WriteAllText(manifest, "\"installdir\" \"Different game\"");
        Assert.That(Load().Config.Ksp2Installs.Single().ExePath, Is.EqualTo(entry.ExePath));
        fs.File.WriteAllText(manifest, "\"installdir\" \"Kerbal Space Program 2\"");
        string marker = fs.Path.Combine(game, ".redux-transaction.active");
        fs.File.WriteAllText(marker, "pending");
        Assert.That(Load().Config.Ksp2Installs.Single().ExePath, Is.EqualTo(entry.ExePath));
        fs.File.Delete(marker);

        var config = Load();
        Assert.That(config.Config.Ksp2Installs.Single().ExePath, Is.EqualTo(exe));
        Assert.That(config.Config.ActiveKsp2InstallId, Is.EqualTo(entry.Id));
        Assert.That(config.Config.Ksp2Installs.Single().LaunchThroughSteam, Is.True);
        var saved = JsonSerializer.Deserialize<LauncherConfig>(fs.File.ReadAllText(path))!;
        Assert.That(saved.Ksp2Installs.Single().ExePath, Is.EqualTo(exe));

        FullSourceInstallationService Coordinator(LauncherConfigService configuration) =>
            new(fs, configuration, new ZipFileService(fs), Mock.Of<IDiskSpaceService>(), Mock.Of<IFullSourcePreparationService>(),
                os, log, Mock.Of<IGameProcessService>(), new InstallFileLockService(fs, os));
        using var cancellation = new CancellationTokenSource();
        Task Uninstall()
        {
            Assert.Catch<IOException>(() => Coordinator(Load()).AcquireLaunchLease(game));
            Assert.Throws<InvalidDataException>(() => Coordinator(config).AcquireLaunchLease(oldGame));

            // A stale profile pointing through the old link cannot be retargeted around an active reservation.
            fs.File.WriteAllText(path, JsonSerializer.Serialize(original));
            var stale = Load();
            Assert.That(stale.Config.Ksp2Installs.Single().ExePath, Is.EqualTo(entry.ExePath));
            Assert.Throws<InvalidDataException>(() => Coordinator(stale).AcquireLaunchLease(oldGame));
            cancellation.Cancel();
            return Task.CompletedTask;
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => Coordinator(config).UpgradeLegacyAsync(entry.Id,
            Uninstall, () => throw new InvalidOperationException(), _ => { }, cancellation.Token, game));
        using var nextLaunch = Coordinator(config).AcquireLaunchLease(game);
        Assert.That(nextLaunch, Is.Not.Null);
    }

    private static (Ksp2DetectorService Service, MockFileSystem FileSystem, Mock<ILogService> Log) MakeService()
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Windows));
        var env = new MockEnvironmentProvider();
        var os = new Mock<IOperatingSystemService>();
        os.Setup(o => o.IsLinux()).Returns(false);
        var log = new Mock<ILogService>();
        fs.Directory.CreateDirectory(SteamRoot);
        return (new Ksp2DetectorService(fs, env, os.Object, log.Object), fs, log);
    }

    [Test]
    public void DetectKsp2InstallLocation_LibraryFoldersVdfExistsButParsesToNothing_LogsAWarning()
    {
        var (service, fs, log) = MakeService();
        // A file caught mid-write by Steam - present, but the regex finds no "path" entries in it.
        fs.Directory.CreateDirectory(fs.Path.Combine(SteamRoot, "steamapps"));
        fs.File.WriteAllText(fs.Path.Combine(SteamRoot, "steamapps", "libraryfolders.vdf"), "not valid vdf content");

        service.DetectKsp2InstallLocation();

        log.Verify(l => l.Warn(
            It.Is<string>(s => s.Contains("libraryfolders.vdf") && s.Contains("no library paths")),
            It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Test]
    public void DetectKsp2InstallLocation_AppManifestExistsButInstallDirUnparseable_LogsAWarning()
    {
        var (service, fs, log) = MakeService();
        fs.Directory.CreateDirectory(fs.Path.Combine(SteamRoot, "steamapps"));
        fs.File.WriteAllText(fs.Path.Combine(SteamRoot, "steamapps", "appmanifest_954850.acf"), "not valid acf content");

        service.DetectKsp2InstallLocation();

        log.Verify(l => l.Warn(
            It.Is<string>(s => s.Contains("appmanifest_954850.acf") && s.Contains("installdir")),
            It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Test]
    public void DetectKsp2InstallLocation_NoLibraryFoldersVdfAtAll_DoesNotLogAWarning()
    {
        // Not having extra libraries configured is the normal case and shouldn't look like a parse failure.
        var (service, fs, log) = MakeService();

        service.DetectKsp2InstallLocation();

        log.Verify(l => l.Warn(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
