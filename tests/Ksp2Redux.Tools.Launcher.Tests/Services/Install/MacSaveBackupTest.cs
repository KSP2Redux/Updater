using System.IO.Compression;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Tests.Models;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class MacSaveBackupTest
{
    private const string Home = "/Users/player";
    private const string Support = Home + "/Library/Application Support";
    private const string Editor = Support + "/Intercept Games/Kerbal Space Program 2";
    private const string Native = Support + "/unity.Intercept Games.Kerbal Space Program 2";
    private const string MixedInstall = Home + "/Games/Omni";
    private const string WindowsInstall = Home + "/Games/Snapshot";
    private static readonly string[] PlayerFiles = ["Saves/SinglePlayer/Default/autosave_1.json", "Workspaces/rocket.json"];

    [Test]
    public void CaseDistinctMacProfilesBackUpOnlyTheRequestedRuntime()
    {
        // Model case-sensitive APFS even on a default case-insensitive host.
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Linux));
        var environment = Mock.Of<IEnvironmentProvider>(e =>
            e.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) == Support);
        var os = Mock.Of<IOperatingSystemService>(o => o.IsMacOS() && o.IsNativeMacOS());
        const string wine = Home + "/wine/LocalLow";
        var folders = new GameDataFolderService(fs, environment, os, Mock.Of<IWineRuntimeService>(w => w.GetGameDataFolder() == wine));
        var windows = new Ksp2InstallEntry { ExePath = MixedInstall.ToLowerInvariant() + "/KSP2_x64.exe" };
        var mac = new Ksp2InstallEntry { ExePath = MixedInstall + "/KSP2_x64.exe", LaunchNatively = true };
        var profiles = new Mock<IKsp2InstallService>();
        profiles.Setup(i => i.ActiveEntry).Returns(windows);
        profiles.Setup(i => i.Entries).Returns([windows, mac]);
        var config = Mock.Of<ILauncherConfigService>(c => c.GetLocalStorageDirectory() == Home + "/launcher");
        var service = new SaveBackupService(fs, new ZipFileService(fs), folders, profiles.Object, config, os);
        foreach (string folder in new[] { wine, Native })
        {
            fs.Directory.CreateDirectory(folder + "/Saves");
            fs.File.WriteAllText(folder + "/Saves/save.json", folder);
        }

        var saved = service.BackUp(MixedInstall)!;
        Assert.That(service.List(), Is.Empty);
        Assert.Throws<InvalidOperationException>(() => service.Restore(saved));
        profiles.Setup(i => i.ActiveEntry).Returns(mac);
        Assert.That(service.List().Single().Path, Is.EqualTo(saved.Path));
        Assert.That(service.BackUp(Home + "/unknown"), Is.Null);
        Assert.That(fs.File.ReadAllText(wine + "/Saves/save.json"), Is.EqualTo(wine));
    }

    [Test, Platform("MacOsX,Linux")]
    public void LinkedHistoryCannotExposeAnotherRuntimesSaves()
    {
        using var native = new NativeLinuxFixture("-linked-save-backups");
        var fs = native.FileSystem;
        string wine = fs.Path.Combine(native.Root, "wine");
        string mac = fs.Path.Combine(native.Root, "native");
        var folders = new Mock<IGameDataFolderService>();
        folders.Setup(f => f.Resolve(null)).Returns(wine);
        var profiles = new Mock<IKsp2InstallService>();
        profiles.Setup(i => i.Entries).Returns([]);
        var config = Mock.Of<ILauncherConfigService>(c => c.GetLocalStorageDirectory() == native.Root);
        var service = new SaveBackupService(fs, new ZipFileService(fs), folders.Object, profiles.Object, config);
        foreach (string folder in new[] { wine, mac })
        {
            fs.Directory.CreateDirectory(fs.Path.Combine(folder, "Saves"));
            fs.File.WriteAllText(fs.Path.Combine(folder, "Saves/save.json"), folder);
        }
        var windows = service.BackUp()!;
        folders.Setup(f => f.Resolve(null)).Returns(mac);
        string directory = service.BackupDirectory!;
        fs.Directory.CreateDirectory(directory);
        string alias = fs.Path.Combine(directory, "saves-linked.zip");
        fs.File.CreateSymbolicLink(alias, windows.Path);
        Assert.That(service.List(), Is.Empty);
        Assert.Throws<InvalidOperationException>(() => service.Restore(windows with { Path = alias }));
        fs.File.Delete(alias);
        fs.Directory.Delete(directory);
        fs.Directory.CreateSymbolicLink(directory, fs.Path.GetDirectoryName(windows.Path)!);
        Assert.That(service.List(), Is.Empty);
        Assert.Throws<InvalidOperationException>(() => service.BackUp());
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(mac, "Saves/save.json")), Is.EqualTo(mac));
        Assert.That(fs.File.Exists(windows.Path), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InactiveNativeUpdateAndDowngradePreserveBothSaveHistoriesAcrossRestarts(bool crossOver)
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.MacOS));
        var environment = new Mock<IEnvironmentProvider>();
        environment.Setup(e => e.GetFolderPath(Environment.SpecialFolder.UserProfile)).Returns(Home);
        environment.Setup(e => e.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).Returns(Support);
        environment.Setup(e => e.UserName).Returns("player");
        var os = Mock.Of<IOperatingSystemService>(o => o.IsMacOS() && o.IsNativeMacOS());
        var log = Mock.Of<ILogService>();
        var zip = new ZipFileService(fs);
        string prefixUser = crossOver
            ? Support + "/CrossOver/Bottles/KSP2Redux/drive_c/users/crossover"
            : Support + "/Ksp2Redux/wine-prefix/drive_c/users/player";
        string wine = prefixUser + "/AppData/LocalLow/Intercept Games/Kerbal Space Program 2";
        if (crossOver)
            Write("/Applications/CrossOver.app/Contents/SharedSupport/CrossOver/bin/wine", "");
        else
        {
            Write(Support + "/Ksp2Redux/wine-runtime/runtime.json", "{}");
            Write(Support + "/Ksp2Redux/wine-runtime/wine/bin/wine", "");
        }

        var (installs, backups) = OpenLauncher();
        var windows = installs.AddInstall(Write(WindowsInstall + "/KSP2_x64.exe", "windows"));
        var mixed = installs.AddInstall(Write(MixedInstall + "/KSP2_x64.exe", "omni"));
        var binary = Ksp2InstallTest.PutMacLayer(fs, MixedInstall);
        mixed.LaunchNatively = true;
        installs.NotifyInstallChanged(mixed.Id);
        WritePlayerFiles(wine, "old wine");
        WritePlayerFiles(Native, "old native");
        var oldWine = backups.BackUp()!;
        var wineBytes = fs.File.ReadAllBytes(oldWine.Path);

        // A CLI update may target another profile while the launcher still shows the Wine one.
        installs.SetTargetInstall(mixed.Id);
        Assert.That(installs.Ksp2!.FindNativeMacExecutable(), Is.EqualTo(binary));
        var oldNative = backups.BackUp(MixedInstall)!;
        Assert.That(installs.ActiveEntry!.Id, Is.EqualTo(windows.Id));
        Assert.That(backups.List().Single().Path, Is.EqualTo(oldWine.Path));
        AssertArchive(oldNative, "old native");
        AssertArchive(oldWine, "old wine");
        fs.File.SetLastWriteTimeUtc(oldNative.Path, DateTime.UtcNow.AddDays(-1));
        WritePlayerFiles(wine, "new wine");
        WritePlayerFiles(Native, "new native");
        Assert.Throws<InvalidOperationException>(() => backups.Restore(oldNative));
        AssertPlayerFiles("new wine", "new native");

        // Model the older snapshot removing the Mac layer, then reopen the persisted profile.
        installs.SetActiveInstall(mixed.Id);
        fs.Directory.Delete(MixedInstall + "/KSP2.app", recursive: true);
        fs.Directory.Delete(MixedInstall + "/Redux/Addressables/StandaloneOSX");
        (installs, backups) = OpenLauncher();
        Assert.That(installs.Ksp2!.FindNativeMacExecutable(), Is.Null);
        var stale = installs.ActiveEntry!;
        Assert.That(stale.Id, Is.EqualTo(mixed.Id));
        Assert.That(stale.LaunchNatively, Is.True);
        Assert.That(backups.List().Single().Path, Is.EqualTo(oldNative.Path));
        var afterDowngrade = backups.BackUp(MixedInstall)!;
        AssertArchive(afterDowngrade, "new native");
        WritePlayerFiles(Native, "before native restore");
        Assert.Throws<InvalidOperationException>(() => backups.Restore(oldWine));
        AssertPlayerFiles("new wine", "before native restore");
        backups.Restore(oldNative);
        AssertPlayerFiles("new wine", "old native");
        var nativeSafetyCopy = backups.List().Single(b => b.Path != oldNative.Path && b.Path != afterDowngrade.Path);
        AssertArchive(nativeSafetyCopy, "before native restore");

        stale.LaunchNatively = false;
        installs.NotifyInstallChanged(stale.Id);
        (installs, backups) = OpenLauncher();
        Assert.That(installs.ActiveEntry!.Id, Is.EqualTo(mixed.Id));
        Assert.That(backups.List().Single().Path, Is.EqualTo(oldWine.Path));
        Assert.That(fs.File.ReadAllBytes(oldWine.Path), Is.EqualTo(wineBytes));
        Assert.Throws<InvalidOperationException>(() => backups.Restore(nativeSafetyCopy));
        backups.Restore(oldWine);
        AssertPlayerFiles("old wine", "old native");
        Assert.That(fs.File.ReadAllBytes(oldWine.Path), Is.EqualTo(wineBytes));
        AssertArchive(backups.List().Single(b => b.Path != oldWine.Path), "new wine");
        AssertArchive(nativeSafetyCopy, "before native restore");

        (Ksp2InstallService, SaveBackupService) OpenLauncher()
        {
            var config = new LauncherConfigService(fs, environment.Object, Mock.Of<IMessageBoxService>(), log, os);
            var profiles = new Ksp2InstallService(config, fs, Mock.Of<IModuleDefinitionService>(), log, new InstallationStateService(fs, zip));
            profiles.TryLoadKsp2Install();
            var runtime = new WineRuntimeService(fs, environment.Object, config, Mock.Of<IProcessRunner>(), log);
            var folders = new GameDataFolderService(fs, environment.Object, os, runtime);
            return (profiles, new SaveBackupService(fs, zip, folders, profiles, config, os));
        }

        string Write(string path, string text)
        {
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path)!);
            fs.File.WriteAllText(path, text);
            return path;
        }

        void WritePlayerFiles(string folder, string content)
        {
            foreach (var path in PlayerFiles) Write($"{folder}/{path}", $"{content} {path}");
        }

        void AssertPlayerFiles(string expectedWine, string expectedNative)
        {
            Assert.That(fs.Directory.Exists(Editor), Is.False);
            foreach (var path in PlayerFiles)
            {
                Assert.That(fs.File.ReadAllText($"{wine}/{path}"), Is.EqualTo($"{expectedWine} {path}"));
                Assert.That(fs.File.ReadAllText($"{Native}/{path}"), Is.EqualTo($"{expectedNative} {path}"));
            }
        }

        void AssertArchive(SaveBackup backup, string content)
        {
            using var archive = zip.NewArchive(fs.File.OpenRead(backup.Path), ZipArchiveMode.Read, false);
            Assert.That(archive.Entries.Select(entry => entry.FullName), Is.EquivalentTo(PlayerFiles));
            foreach (var path in PlayerFiles)
            {
                using var reader = new StreamReader(archive.GetEntry(path)!.Open());
                Assert.That(reader.ReadToEnd(), Is.EqualTo($"{content} {path}"));
            }
        }
    }
}
