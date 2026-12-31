using System.IO.Compression;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Moq;
using Testably.Abstractions;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class CacheServiceTest
{
    private const string InstallDir = @"C:\Games\Ksp2";

    private static void WriteGame(RealFileSystem fs, string root)
    {
        string managed = fs.Path.Combine(root, "KSP2_x64_Data", "Managed");
        fs.Directory.CreateDirectory(managed);
        fs.File.WriteAllText(fs.Path.Combine(root, "KSP2_x64.exe"), "original");
        fs.File.WriteAllText(fs.Path.Combine(managed, "Assembly-CSharp.dll"), "game code");
    }

    private static (CacheService Service, MockFileSystem FileSystem, Mock<IZipFileService> ZipFileService) MakeService()
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.Directory.CreateDirectory(InstallDir);
        fs.Directory.CreateDirectory(fs.Path.GetTempPath());
        var zipFileService = new Mock<IZipFileService>();
        return (new CacheService(fs, zipFileService.Object, Mock.Of<IInstallationStateService>()), fs, zipFileService);
    }

    [Test]
    public void RecursivelyCreateCache_ZipCreationFails_DeletesThePartialTempFile()
    {
        var (service, fs, zipFileService) = MakeService();
        zipFileService.Setup(z => z.NewArchive(It.IsAny<Stream>(), It.IsAny<ZipArchiveMode>(), It.IsAny<bool>()))
            .Throws(new IOException("disk full"));

        Assert.Throws<IOException>(() => service.RecursivelyCreateCache(InstallDir));

        var leftoverTempFiles = fs.Directory.EnumerateFiles(fs.Path.GetTempPath(), "uninstall-*.zip");
        Assert.That(leftoverTempFiles, Is.Empty, "A failed snapshot must not leave a partial temp file behind.");
    }

    [Test]
    public void RecursivelyRestoreCache_UninstallZipMissing_ThrowsCacheRestoreExceptionWithContext()
    {
        var (service, _, _) = MakeService();

        var ex = Assert.Throws<CacheRestoreException>(() => service.RecursivelyRestoreCache(InstallDir));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Directory, Is.EqualTo(InstallDir));
            Assert.That(ex.ExpectedFile, Is.EqualTo("uninstall.zip"));
        });
    }

    [Test]
    public void HarmlessLooseFilesDoNotNeedWriteAccessToTheParent()
    {
        var (service, fs, zip) = MakeService();
        string note = fs.Path.Combine(InstallDir, "player-notes.txt");
        string backup = fs.Path.Combine(InstallDir, "uninstall.zip");
        fs.File.WriteAllText(note, "player notes");
        fs.File.WriteAllText(backup, "snapshot");
        zip.Setup(z => z.OpenRead(backup)).Returns(TestHelpers.LegacyGameArchive);

        using (fs.Intercept.Creating(FileSystemTypes.Directory, _ => throw new UnauthorizedAccessException("read-only parent"), "Redux-preserved-*"))
            service.RecursivelyRestoreCache(InstallDir, true);

        Assert.That(fs.File.ReadAllText(note), Is.EqualTo("player notes"));
        zip.Verify(z => z.ExtractToDirectory(It.IsAny<IZipArchive>(), InstallDir, true), Times.Once);
    }

    [Test]
    public void RestoreChecksTheLiveOutputOnlyAtRemovalAndKeepsLateEdits()
    {
        var (service, fs, zip) = MakeService();
        const string name = "game.dll";
        string path = fs.Path.Combine(InstallDir, name);
        string backup = fs.Path.Combine(InstallDir, "uninstall.zip");
        fs.File.WriteAllText(path, "installed");
        fs.File.WriteAllText(backup, "snapshot");
        zip.Setup(z => z.OpenRead(backup)).Returns(TestHelpers.LegacyGameArchive);
        var outputs = new Dictionary<string, byte[]> { [name] = SHA256.HashData("installed"u8) };
        int Reads() => fs.Statistics.FileStream[path].Methods.Count(call => call.Name is "Read" or "ReadAsync");

        using var restore = service.OpenRestore(InstallDir, CancellationToken.None, patchOutputs: outputs);
        Assert.That(Reads(), Is.Zero, "Reservation should only inspect names.");
        fs.File.WriteAllText(path, "player edit during revert");
        restore.Restore();

        Assert.That(Reads(), Is.EqualTo(2), "One short read and EOF.");
        string folder = fs.Directory.EnumerateDirectories(fs.Path.GetDirectoryName(InstallDir)!, "Redux-preserved-*").Single();
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(folder, name)), Is.EqualTo("player edit during revert"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RestoreWithReadOnlyParentNeedsRecoveryOnlyForChangedOutputs(bool edited)
    {
        var (service, fs, zip) = MakeService();
        string path = fs.Path.Combine(InstallDir, "game.dll");
        string backup = fs.Path.Combine(InstallDir, "uninstall.zip");
        fs.File.WriteAllText(path, edited ? "player edit" : "installed");
        fs.File.WriteAllText(backup, "snapshot");
        zip.Setup(z => z.OpenRead(backup)).Returns(TestHelpers.LegacyGameArchive);
        var outputs = new Dictionary<string, byte[]> { ["game.dll"] = SHA256.HashData("installed"u8) };
        using var denied = fs.Intercept.Creating(FileSystemTypes.Directory,
            _ => throw new UnauthorizedAccessException("read-only parent"), "Redux-preserved-*");
        if (edited)
        {
            Assert.Throws<IOException>(() => service.OpenRestore(InstallDir, CancellationToken.None, patchOutputs: outputs));
            Assert.That(fs.File.ReadAllText(path), Is.EqualTo("player edit"));
            Assert.That(fs.File.Exists(backup), Is.True);
            return;
        }

        using var restore = service.OpenRestore(InstallDir, CancellationToken.None, patchOutputs: outputs);
        restore.Restore();
        Assert.That(fs.File.Exists(path), Is.False);
    }

    [Test]
    public void RecoveryFolderIsReservedBeforeAnyGameFileCanBeRemoved()
    {
        var (service, fs, zip) = MakeService();
        string exe = fs.Path.Combine(InstallDir, "KSP2_x64.exe");
        string note = fs.Path.Combine(InstallDir, "player-notes.txt");
        string backup = fs.Path.Combine(InstallDir, "uninstall.zip");
        fs.File.WriteAllText(exe, "patched game");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "old-plugin.dll"), "preserve this");
        fs.File.WriteAllText(note, "player notes");
        fs.File.WriteAllText(backup, "snapshot");
        zip.Setup(z => z.OpenRead(backup)).Returns(TestHelpers.LegacyGameArchive);

        using (fs.Intercept.Creating(FileSystemTypes.Directory, _ => throw new UnauthorizedAccessException("read-only parent"), "Redux-preserved-*"))
        {
            var failure = Assert.Throws<IOException>(() => service.RecursivelyRestoreCache(InstallDir, true));
            Assert.That(failure!.Message, Does.Contain("read-only parent").And.Contain("personal files"));
            Assert.That(FullSourceInstallationService.HasRecoveryGuidance(failure), Is.True);
        }
        Assert.That(fs.File.ReadAllText(exe), Is.EqualTo("patched game"));
        Assert.That(fs.File.ReadAllText(note), Is.EqualTo("player notes"));
        Assert.That(fs.File.ReadAllText(backup), Is.EqualTo("snapshot"));
        Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.False);
        zip.Verify(z => z.ExtractToDirectory(It.IsAny<IZipArchive>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public void RecursivelyRestoreCache_RemovesReduxSdkFilesButKeepsStockBundles()
    {
        // The uninstall snapshot skips StreamingAssets, so files a patch adds there survive a restore
        // unless they are purged. The player build adds the linked addressables under ReduxSDK.
        var (service, fs, zipFileService) = MakeService();
        string streamingAssets = fs.Path.Combine(InstallDir, "KSP2_x64_Data", "StreamingAssets");
        string reduxSdk = fs.Path.Combine(streamingAssets, "ReduxSDK");
        string stockBundle = fs.Path.Combine(streamingAssets, "aa", "StandaloneWindows64", "stock.bundle");
        fs.Directory.CreateDirectory(fs.Path.Combine(reduxSdk, "ExternalAddressables"));
        fs.File.WriteAllText(fs.Path.Combine(reduxSdk, "linked-addressables-build.json"), "{}");
        fs.File.WriteAllText(fs.Path.Combine(reduxSdk, "ExternalAddressables", "catalog.json"), "{}");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(stockBundle)!);
        fs.File.WriteAllText(stockBundle, "stock");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        zipFileService.Setup(z => z.OpenRead(It.IsAny<string>()))
            .Returns(TestHelpers.LegacyGameArchive);

        service.RecursivelyRestoreCache(InstallDir);

        Assert.Multiple(() =>
        {
            Assert.That(fs.Directory.Exists(reduxSdk), Is.False, "Linked addressables must not outlive an uninstall.");
            Assert.That(fs.File.Exists(stockBundle), Is.True, "Stock bundles in StreamingAssets must be left alone.");
        });
    }

    // Windows refuses to delete a read-only file, which stopped the restore with the folder half emptied.
    [Test]
    public void RecursivelyRestoreCache_ReadOnlyFile_IsClearedAndRestored()
    {
        var (service, fs, zipFileService) = MakeService();
        string readOnlyFile = fs.Path.Combine(InstallDir, "KSP2_x64_Data", "Managed", "Assembly-CSharp.dll");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(readOnlyFile)!);
        fs.File.WriteAllText(readOnlyFile, "redux");
        fs.File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        zipFileService.Setup(z => z.OpenRead(It.IsAny<string>()))
            .Returns(TestHelpers.LegacyGameArchive);

        service.RecursivelyRestoreCache(InstallDir);

        Assert.That(fs.File.Exists(readOnlyFile), Is.False);
        zipFileService.Verify(z => z.ExtractToDirectory(It.IsAny<Ksp2Redux.Tools.Common.Wrappers.IZipArchive>(), InstallDir, true), Times.Once);
    }

    [Test]
    public void RecursivelyRestoreCache_DamagedSnapshot_LeavesTheInstallUntouched()
    {
        var (service, fs, zipFileService) = MakeService();
        string exe = fs.Path.Combine(InstallDir, "KSP2_x64.exe");
        string config = fs.Path.Combine(InstallDir, "Redux", "Config", "settings.json");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(config)!);
        fs.File.WriteAllText(exe, "redux");
        fs.File.WriteAllText(config, "{}");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        var damaged = new Mock<Stream> { CallBase = true };
        damaged.SetupGet(s => s.CanRead).Returns(true);
        damaged.Setup(s => s.Read(It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>()))
            .Throws(new InvalidDataException("CRC mismatch"));
        var entry = new Mock<Ksp2Redux.Tools.Common.Wrappers.IZipArchiveEntry>();
        entry.SetupGet(e => e.FullName).Returns("KSP2_x64.exe");
        entry.Setup(e => e.Open()).Returns(damaged.Object);
        var archive = new Mock<Ksp2Redux.Tools.Common.Wrappers.IZipArchive>();
        archive.SetupGet(a => a.Entries).Returns([entry.Object]);
        zipFileService.Setup(z => z.OpenRead(It.IsAny<string>())).Returns(archive.Object);
        zipFileService.Setup(z => z.ExtractToDirectory(archive.Object, InstallDir, true))
            .Throws(new InvalidDataException("CRC mismatch"));

        Assert.Throws<InvalidDataException>(() => service.RecursivelyRestoreCache(InstallDir, true));

        Assert.Multiple(() =>
        {
            Assert.That(fs.File.ReadAllText(exe), Is.EqualTo("redux"));
            Assert.That(fs.File.Exists(config), Is.True);
            Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.False);
        });
    }

    // A restore that crashed left its UninstallTemp behind. Once the install had a Redux/Config again, moving it
    // aside hit the leftover copy and every later update failed.
    [Test]
    public void RecursivelyRestoreCache_LeftoverUninstallTemp_KeepsTheLiveConfigAndRestores()
    {
        var (service, fs, zipFileService) = MakeService();
        string liveConfig = fs.Path.Combine(InstallDir, "Redux", "Config", "settings.json");
        string leftoverConfig = fs.Path.Combine(InstallDir, "UninstallTemp", "Redux", "Config", "settings.json");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(liveConfig)!);
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(leftoverConfig)!);
        fs.File.WriteAllText(liveConfig, "live");
        fs.File.WriteAllText(leftoverConfig, "leftover");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        zipFileService.Setup(z => z.OpenRead(It.IsAny<string>()))
            .Returns(TestHelpers.LegacyGameArchive);

        service.RecursivelyRestoreCache(InstallDir, true);

        Assert.Multiple(() =>
        {
            Assert.That(fs.File.ReadAllText(liveConfig), Is.EqualTo("live"));
            Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.False);
        });
    }

    [TestCase(@"UninstallTemp\Redux\Config\settings.json")]
    [TestCase(@"C:\Games\Ksp2\UninstallTemp\Redux\Config\settings.json")]
    [TestCase("./UninstallTemp/Redux/Config/settings.json")]
    [TestCase(@"Redux\..\uninstalltemp/Redux/Config/settings.json")]
    [TestCase("UninstallTemp./Redux/Config/settings.json")]
    [TestCase("GameData./Mods/KSP1/part.cfg")]
    [TestCase(@"Redux\config.json\not-a-preference")]
    [TestCase("disabled_plugins.cfg/")]
    public void RecursivelyRestoreCache_ArchiveCannotOverwriteParkedSettings(string path)
    {
        var (service, fs, zip) = MakeService();
        string config = fs.Path.Combine(InstallDir, "Redux", "Config");
        string preference = fs.Path.Combine(config, "settings.json");
        fs.Directory.CreateDirectory(config);
        fs.File.WriteAllText(preference, "current");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        var entry = new Mock<IZipArchiveEntry>();
        entry.SetupGet(item => item.FullName).Returns(path);
        entry.Setup(item => item.Open()).Returns(Stream.Null);
        var archive = new Mock<IZipArchive>();
        using var valid = TestHelpers.LegacyGameArchive();
        archive.SetupGet(a => a.Entries).Returns([.. valid.Entries, entry.Object]);
        zip.Setup(z => z.OpenRead(It.IsAny<string>())).Returns(archive.Object);

        Assert.Throws<InvalidDataException>(() => service.RecursivelyRestoreCache(InstallDir, keepConfig: true));
        Assert.That(fs.File.ReadAllText(preference), Is.EqualTo("current"));
        Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.False);
    }

    [Test]
    public void RecursivelyRestoreCache_MigrationPreservesDeletedSettingsDirectory()
    {
        var (service, fs, zip) = MakeService();
        string config = fs.Path.Combine(InstallDir, "Redux", "Config");
        RestoreArchivedSettings(fs, zip);

        service.RecursivelyRestoreCache(InstallDir, keepConfig: true);

        Assert.That(fs.Directory.Exists(config), Is.False);
        Assert.That(fs.File.Exists(fs.Path.Combine(InstallDir, "uninstall.zip")), Is.False);
    }

    [Test]
    public void RecursivelyRestoreCache_InterruptedRestoreKeepsSettingsAcrossRetry(
        [Values] bool repatch, [Values] bool reset, [Values] bool interruptRecovery)
    {
        var (service, fs, zip) = MakeService();
        string config = fs.Path.Combine(InstallDir, "Redux", "Config");
        string preference = fs.Path.Combine(config, "settings.json");
        string[] settings = [@"Redux\config.json", "disabled_plugins.cfg", "feature_defaults.cfg"];
        if (!reset)
        {
            fs.Directory.CreateDirectory(config);
            fs.File.WriteAllText(preference, "current");
            foreach (string setting in settings)
                fs.File.WriteAllText(fs.Path.Combine(InstallDir, setting), "current " + setting);
        }
        RestoreArchivedSettings(fs, zip, interrupt: true);

        // A second failure prevents the restore from replacing the settings extracted from the ZIP.
        using (interruptRecovery ? fs.Intercept.Deleting(FileSystemTypes.Directory,
                   _ => throw new IOException("Interrupted during recovery."), "Config") : null)
        {
            Assert.Throws<IOException>(() => service.RecursivelyRestoreCache(InstallDir, repatch, keepConfig: !repatch));
        }
        if (interruptRecovery)
            Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.True);
        else
        {
            AssertCurrentSettings();
            string streaming = fs.Path.Combine(InstallDir, "KSP2_x64_Data", "StreamingAssets");
            fs.Directory.CreateDirectory(streaming);
            string exe = fs.Path.Combine(InstallDir, "KSP2_x64.exe");
            Assert.That(CacheService.InterruptedRestoreRoot(fs, exe), Is.EqualTo(InstallDir));
            string unexpected = fs.Path.Combine(InstallDir, "UninstallTemp", "Missing", "KSP2_x64.exe", "notes.txt");
            fs.File.WriteAllText(unexpected, "personal");
            Assert.That(CacheService.InterruptedRestoreRoot(fs, exe), Is.Null);
            Assert.Throws<InvalidDataException>(() => CacheService.PrepareInterruptedRestore(fs, zip.Object, InstallDir));
            Assert.Throws<InvalidDataException>(() => service.RecursivelyRestoreCache(InstallDir, isForRepatch: true));
            Assert.That(fs.File.ReadAllText(unexpected), Is.EqualTo("personal"));
            fs.File.Delete(unexpected);
        }

        // A new launcher has only the on-disk state. A rollback uses the same repatch route.
        var retry = new CacheService(fs, zip.Object, Mock.Of<IInstallationStateService>());
        retry.RecursivelyRestoreCache(InstallDir, isForRepatch: true);

        AssertCurrentSettings();
        Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.False);
        Assert.That(fs.File.Exists(fs.Path.Combine(InstallDir, "uninstall.zip")), Is.True);

        void AssertCurrentSettings()
        {
            Assert.That(fs.Directory.Exists(config), Is.EqualTo(!reset));
            if (!reset)
                Assert.That(fs.File.ReadAllText(preference), Is.EqualTo("current"));
            Assert.That(fs.File.Exists(fs.Path.Combine(config, "deleted.json")), Is.False);
            foreach (string setting in settings)
            {
                string path = fs.Path.Combine(InstallDir, setting);
                Assert.That(fs.File.Exists(path), Is.EqualTo(!reset), setting);
                if (!reset)
                    Assert.That(fs.File.ReadAllText(path), Is.EqualTo("current " + setting));
            }
        }
    }

    [Test]
    public void InterruptedRestoreRemainsAvailableWhenStagingIsLocked([Values] bool deleted)
    {
        var (service, fs, zip) = MakeService();
        TestHelpers.InterruptLegacyRestore(fs, zip, InstallDir, deletedConfig: deleted);
        string exe = fs.Path.Combine(InstallDir, "KSP2_x64.exe");
        using (fs.Intercept.Deleting(FileSystemTypes.Directory, _ => throw new IOException("Locked"), "UninstallTemp"))
        {
            Assert.Throws<IOException>(() => service.RecursivelyRestoreCache(InstallDir, keepConfig: true));
            Assert.Throws<IOException>(() => service.RecursivelyRestoreCache(InstallDir, isForRepatch: true));
        }

        Assert.That(CacheService.InterruptedRestoreRoot(fs, exe), Is.EqualTo(InstallDir));
        service.RecursivelyRestoreCache(InstallDir, keepConfig: true);
        Assert.That(fs.File.Exists(exe), Is.True);
        string setting = fs.Path.Combine(InstallDir, "Redux", "Config", "settings.json");
        Assert.That(fs.File.Exists(setting), Is.EqualTo(!deleted));
        if (!deleted)
            Assert.That(fs.File.ReadAllText(setting), Is.EqualTo("current"));
    }

    [TestCase("Missing")]
    [TestCase("UninstallTemp")]
    public void InterruptedRestorePreservesTheMarkerIfAParentCannotBeRemoved(string parent)
    {
        var (service, fs, zip) = MakeService();
        RestoreArchivedSettings(fs, zip);
        string exe = fs.Path.Combine(InstallDir, "KSP2_x64.exe");
        string temp = fs.Path.Combine(InstallDir, "UninstallTemp");
        string missing = fs.Path.Combine(temp, "Missing");
        string note = fs.Path.Combine(parent == "Missing" ? missing : temp, "notes.txt");
        fs.Directory.CreateDirectory(fs.Path.Combine(InstallDir, "KSP2_x64_Data", "StreamingAssets"));
        fs.Directory.CreateDirectory(fs.Path.Combine(missing, "KSP2_x64.exe"));
        using (fs.Intercept.Deleting(FileSystemTypes.Directory, _ =>
               {
                   fs.File.WriteAllText(note, "personal");
                   throw new IOException("Directory is no longer empty.");
               }, parent))
        {
            Assert.Throws<IOException>(() => service.RecursivelyRestoreCache(InstallDir, isForRepatch: true));
        }

        Assert.That(CacheService.InterruptedRestoreRoot(fs, exe), Is.Null);
        Assert.Throws<InvalidDataException>(() => service.RecursivelyRestoreCache(InstallDir, isForRepatch: true));
        Assert.That(fs.File.ReadAllText(note), Is.EqualTo("personal"));
        fs.File.Delete(note);
        Assert.That(CacheService.InterruptedRestoreRoot(fs, exe), Is.EqualTo(InstallDir));
        service.RecursivelyRestoreCache(InstallDir, isForRepatch: true);
        Assert.That(fs.Directory.Exists(temp), Is.False);
    }

    private static void RestoreArchivedSettings(MockFileSystem fs, Mock<IZipFileService> zip, bool interrupt = false)
    {
        string config = fs.Path.Combine(InstallDir, "Redux", "Config");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        zip.Setup(z => z.OpenRead(It.IsAny<string>())).Returns(TestHelpers.LegacyGameArchive);
        zip.Setup(z => z.ExtractToDirectory(It.IsAny<IZipArchive>(), InstallDir, true)).Callback(() =>
        {
            fs.Directory.CreateDirectory(config);
            fs.File.WriteAllText(fs.Path.Combine(config, "settings.json"), "archived");
            fs.File.WriteAllText(fs.Path.Combine(config, "deleted.json"), "archived");
            fs.File.WriteAllText(fs.Path.Combine(InstallDir, "Redux", "config.json"), "archived");
            fs.File.WriteAllText(fs.Path.Combine(InstallDir, "disabled_plugins.cfg"), "archived");
            fs.File.WriteAllText(fs.Path.Combine(InstallDir, "feature_defaults.cfg"), "archived");
            if (interrupt)
            {
                interrupt = false;
                throw new IOException("Interrupted after extracting settings.");
            }
        });
    }

    [Test]
    public void LegacyRestore_PreservesRootPreferencesWithoutCreatingRedux()
    {
        var (service, fs, zip) = MakeService();
        string disabled = fs.Path.Combine(InstallDir, "disabled_plugins.cfg");
        string features = fs.Path.Combine(InstallDir, "feature_defaults.cfg");
        fs.File.WriteAllText(disabled, "plugin");
        fs.File.WriteAllText(features, "feature");
        fs.File.WriteAllText(fs.Path.Combine(InstallDir, "uninstall.zip"), "zip");
        zip.Setup(z => z.OpenRead(It.IsAny<string>())).Returns(TestHelpers.LegacyGameArchive);

        service.RecursivelyRestoreCache(InstallDir, keepConfig: true);

        Assert.That(fs.File.ReadAllText(disabled), Is.EqualTo("plugin"));
        Assert.That(fs.File.ReadAllText(features), Is.EqualTo("feature"));
        Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "Redux")), Is.False);
    }

    [Test]
    public void InterruptedLegacyRestore_RecoversCorePreferencesAndDeletedFeatures()
    {
        var (service, fs, zip) = MakeService();
        TestHelpers.InterruptLegacyRestore(fs, zip, InstallDir);
        string temp = fs.Path.Combine(InstallDir, "UninstallTemp");
        string config = fs.Path.Combine(InstallDir, "Redux", "config.json");
        string disabled = fs.Path.Combine(InstallDir, "disabled_plugins.cfg");
        string features = fs.Path.Combine(InstallDir, "feature_defaults.cfg");
        fs.File.WriteAllText(fs.Path.Combine(temp, "Redux", "config.json"), "current");
        fs.File.WriteAllText(fs.Path.Combine(temp, "disabled_plugins.cfg"), "plugin");
        fs.Directory.CreateDirectory(fs.Path.Combine(temp, "Missing", "feature_defaults.cfg"));
        fs.Directory.CreateDirectory(fs.Path.Combine(InstallDir, "Redux"));
        fs.File.WriteAllText(config, "stale");
        fs.File.WriteAllText(disabled, "stale");
        fs.File.WriteAllText(features, "stale");

        CacheService.PrepareInterruptedRestore(fs, zip.Object, InstallDir);
        service.RecursivelyRestoreCache(InstallDir, keepConfig: true);

        Assert.That(fs.File.ReadAllText(config), Is.EqualTo("current"));
        Assert.That(fs.File.ReadAllText(disabled), Is.EqualTo("plugin"));
        Assert.That(fs.File.Exists(features), Is.False);
        Assert.That(fs.Directory.Exists(temp), Is.False);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false, "GameData/Mods")]
    [TestCase(true, false, "GameData/Mods")]
    [TestCase(true, true, "KSP2_x64_Data/Mods")]
    [TestCase(true, false, "KSP2_x64_Data/Mods")]
    [TestCase(false, false, "scripts")]
    [TestCase(true, false, "scripts")]
    [TestCase(true, true, "scripts")]
    [TestCase(true, false, "Scripts", IncludePlatform = "Win")]
    [TestCase(false, false, "BepInEx")]
    [TestCase(true, false, "BepInEx")]
    [TestCase(true, true, "BepInEx")]
    [TestCase(true, false, "bepinex", IncludePlatform = "Win")]
    [Platform("Win,Linux,MacOsX")]
    public void LegacyRestore_PreservesCurrentMods(bool staleArchive, bool removed, string relative = "Mods")
    {
        var fs = new RealFileSystem();
        var zip = new ZipFileService(fs);
        var cache = new CacheService(fs, zip, new InstallationStateService(fs, zip));
        string root = fs.Path.Combine(fs.Path.GetTempPath(), $"redux-mods-{Guid.NewGuid():N}");
        string archive = fs.Path.Combine(root, "uninstall.zip");
        string mods = fs.Path.Combine(root, relative);
        string current = fs.Path.Combine(mods, "current.txt");
        string added = fs.Path.Combine(mods, "new.txt");
        string deleted = fs.Path.Combine(mods, "removed.txt");
        fs.Directory.CreateDirectory(root);
        try
        {
            WriteGame(fs, root);
            cache.RecursivelyCreateCache(root);
            if (staleArchive)
            {
                // Older launchers included KSP1 imports and Lua scripts in uninstall.zip.
                using var stream = fs.File.Open(archive, FileMode.Open, FileAccess.ReadWrite);
                using var update = zip.NewArchive(stream, ZipArchiveMode.Update, true);
                using (var writer = new StreamWriter(update.CreateEntry(fs.Path.Combine(relative, "current.txt")).Open()))
                    writer.Write("old");
                using (var writer = new StreamWriter(update.CreateEntry(relative + "/removed.txt").Open()))
                    writer.Write("deleted");
            }
            if (!removed)
            {
                fs.Directory.CreateDirectory(mods);
                fs.File.WriteAllText(current, "current");
                fs.File.WriteAllText(added, "new");
            }
            cache.RecursivelyRestoreCache(root, isForRepatch: true);
            CheckMods();
            cache.RecursivelyRestoreCache(root, keepConfig: true);
            CheckMods();

            cache.RecursivelyCreateCache(root);
            using var fresh = zip.OpenRead(archive);
            Assert.That(fresh.Entries.Select(e => e.FullName.Replace('\\', '/')),
                Is.EquivalentTo(new[] { "KSP2_x64.exe", "KSP2_x64_Data/Managed/Assembly-CSharp.dll" }));

            void CheckMods()
            {
                Assert.That(fs.Directory.Exists(mods), Is.EqualTo(!removed));
                if (!removed)
                {
                    Assert.That(fs.DirectoryInfo.New(fs.Path.GetDirectoryName(mods)!).EnumerateDirectories().Select(item => item.Name),
                        Does.Contain(fs.Path.GetFileName(relative)));
                    Assert.That(fs.File.ReadAllText(current), Is.EqualTo("current"));
                    Assert.That(fs.File.ReadAllText(added), Is.EqualTo("new"));
                }
                Assert.That(fs.File.Exists(deleted), Is.False);
                Assert.That(fs.Directory.Exists(fs.Path.Combine(root, "UninstallTemp")), Is.False);
            }
        }
        finally
        {
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// A plain uninstall restores the original loader while keeping the player's current plugins.
    /// </summary>
    [Test, Platform("Win,Linux,MacOsX")]
    public void LegacyUninstall_RestoresTheLoaderAndKeepsCurrentBepInExPlugins()
    {
        using var native = new NativeLinuxFixture("-legacy-bepinex");
        var fs = native.FileSystem;
        var zip = new ZipFileService(fs);
        var cache = new CacheService(fs, zip, new InstallationStateService(fs, zip));
        string loader = fs.Path.Combine(native.Root, "winhttp.dll");
        string plugin = fs.Path.Combine(native.Root, "BepInEx", "plugins", "player.dll");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(plugin)!);
        fs.File.WriteAllText(loader, "original loader");
        fs.File.WriteAllText(plugin, "old");
        WriteGame(fs, native.Root);
        cache.RecursivelyCreateCache(native.Root);
        fs.File.Delete(loader);
        fs.File.WriteAllText(plugin, "current");

        cache.RecursivelyRestoreCache(native.Root);

        Assert.That(fs.File.ReadAllText(loader), Is.EqualTo("original loader"));
        Assert.That(fs.File.ReadAllText(plugin), Is.EqualTo("current"));
    }

    [TestCase("mods", false)]
    [TestCase("Mods", true)]
    [TestCase("GameData/Mods", false)]
    [TestCase("KSP2_x64_Data/Mods", true)]
    [TestCase("BepInEx", false)]
    [TestCase("BepInEx", true)]
    [Platform("MacOsX")]
    public void MacInterruptedLegacyRestore_RespectsTheVolumeAndPreservesThePlayersModFolder(string folder, bool removed)
    {
        using var native = new NativeLinuxFixture("-interrupted-mods");
        var fs = native.FileSystem;
        string root = native.Root;
        var zip = new ZipFileService(fs);
        var cache = new CacheService(fs, zip, new InstallationStateService(fs, zip));
        string archive = fs.Path.Combine(root, "uninstall.zip");
        string temp = fs.Path.Combine(root, "UninstallTemp");
        string missing = fs.Path.Combine(temp, "Missing");
        fs.File.WriteAllText(fs.Path.Combine(root, "KSP2_x64.exe"), "stock");
        fs.Directory.CreateDirectory(fs.Path.Combine(root, "KSP2_x64_Data/Managed"));
        fs.Directory.CreateDirectory(fs.Path.Combine(root, "KSP2_x64_Data/StreamingAssets"));
        fs.File.WriteAllText(fs.Path.Combine(root, "KSP2_x64_Data/Managed/Assembly-CSharp.dll"), "assembly");
        cache.RecursivelyCreateCache(root);
        bool insensitive = fs.File.Exists(fs.Path.Combine(root, "UNINSTALL.ZIP"));
        string actual = insensitive ? folder.Replace("Mods", "MODS", StringComparison.Ordinal) : folder;
        string archived = insensitive && folder == "mods" ? "Mods" : folder;
        using (var stream = fs.File.Open(archive, FileMode.Open, FileAccess.ReadWrite))
        using (var update = zip.NewArchive(stream, ZipArchiveMode.Update, true))
        using (var writer = new StreamWriter(update.CreateEntry(archived + "/old.cfg").Open()))
            writer.Write("stale");

        fs.File.Delete(fs.Path.Combine(root, "KSP2_x64.exe"));
        fs.Directory.CreateDirectory(fs.Path.Combine(missing, "Redux/Config"));
        fs.Directory.CreateDirectory(fs.Path.Combine(root, archived));
        fs.File.WriteAllText(fs.Path.Combine(root, archived, "old.cfg"), "partly extracted");
        fs.Directory.CreateDirectory(fs.Path.Combine(removed ? missing : temp, actual));
        if (!removed)
            fs.File.WriteAllText(fs.Path.Combine(temp, actual, "current.cfg"), "keep");

        CacheService.PrepareInterruptedRestore(fs, zip, root);
        cache.RecursivelyRestoreCache(root, keepConfig: true);

        Assert.That(fs.Directory.Exists(temp), Is.False);
        Assert.That(fs.File.Exists(fs.Path.Combine(root, archived, "old.cfg")), Is.False);
        Assert.That(fs.Directory.Exists(fs.Path.Combine(root, actual)), Is.EqualTo(!removed));
        if (removed)
            return;
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(root, actual, "current.cfg")), Is.EqualTo("keep"));
        string parent = fs.Path.GetDirectoryName(fs.Path.Combine(root, actual))!;
        Assert.That(fs.DirectoryInfo.New(parent).GetDirectories().Select(item => item.Name), Does.Contain(fs.Path.GetFileName(actual)));
        cache.RecursivelyCreateCache(root);
        using var fresh = zip.OpenRead(archive);
        Assert.That(fresh.Entries.Any(entry => entry.FullName.EndsWith(".cfg", StringComparison.Ordinal)), Is.False);
    }

    [TestCase(false, "Mods")]
    [TestCase(true, "Mods")]
    [TestCase(false, "GameData/Mods")]
    [TestCase(true, "KSP2_x64_Data/Mods")]
    [TestCase(false, "scripts")]
    [TestCase(true, "scripts")]
    [TestCase(false, "BepInEx")]
    [TestCase(true, "BepInEx")]
    public void InterruptedLegacyRestore_RecoversOnlyExpectedModStaging(bool removed, string relative)
    {
        var (cache, fs, zip) = MakeService();
        TestHelpers.InterruptLegacyRestore(fs, zip, InstallDir);
        string missing = fs.Path.Combine(InstallDir, "UninstallTemp", "Missing");
        string parked = fs.Path.Combine(InstallDir, "UninstallTemp", relative);
        string live = fs.Path.Combine(InstallDir, relative);
        fs.Directory.CreateDirectory(missing);
        fs.Directory.CreateDirectory(live);
        fs.File.WriteAllText(fs.Path.Combine(live, "current.txt"), "old");
        if (removed)
            fs.Directory.CreateDirectory(fs.Path.Combine(missing, relative.ToLowerInvariant()));
        else
        {
            fs.Directory.CreateDirectory(parked);
            fs.File.WriteAllText(fs.Path.Combine(parked, "current.txt"), "current");
        }

        // A staged mod folder has no purpose if the ZIP lacks mods. Never discard unrelated files.
        Assert.Throws<InvalidDataException>(() => CacheService.PrepareInterruptedRestore(fs, zip.Object, InstallDir));
        using (var stream = fs.File.Open(fs.Path.Combine(InstallDir, "uninstall.zip"), FileMode.Open, FileAccess.ReadWrite))
        using (var update = new ZipFileService(fs).NewArchive(stream, ZipArchiveMode.Update, true))
        using (var writer = new StreamWriter(update.CreateEntry(relative + "/current.txt").Open()))
            writer.Write("old");

        if (relative == "scripts")
        {
            string other = fs.Path.Combine(InstallDir, "UninstallTemp", "Redux", "scripts");
            fs.Directory.CreateDirectory(other);
            Assert.Throws<InvalidDataException>(() => CacheService.PrepareInterruptedRestore(fs, zip.Object, InstallDir));
            fs.Directory.Delete(other);
        }
        CacheService.PrepareInterruptedRestore(fs, zip.Object, InstallDir);
        using (fs.Intercept.Deleting(FileSystemTypes.Directory, _ => throw new IOException("Locked mods."), fs.Path.GetFileName(relative)))
            Assert.Throws<IOException>(() => cache.RecursivelyRestoreCache(InstallDir, keepConfig: true));
        Assert.That(CacheService.InterruptedRestoreRoot(fs, fs.Path.Combine(InstallDir, "KSP2_x64.exe")), Is.EqualTo(InstallDir));
        CacheService.PrepareInterruptedRestore(fs, zip.Object, InstallDir);
        cache.RecursivelyRestoreCache(InstallDir, keepConfig: true);
        Assert.That(fs.Directory.Exists(live), Is.EqualTo(!removed));
        if (!removed)
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(live, "current.txt")), Is.EqualTo("current"));
        Assert.That(fs.Directory.Exists(fs.Path.Combine(InstallDir, "UninstallTemp")), Is.False);
    }

    [TestCase("Redux/linked", true)]
    [TestCase("Redux/linked", false)]
    [TestCase("Redux/user.txt", true)]
    [TestCase("Redux/user.txt", false)]
    [TestCase("uninstall.zip", true)]
    [TestCase("uninstall.zip", false)]
    [TestCase("UninstallTemp", false)]
    [TestCase("KSP2_x64_Data/StreamingAssets", false)]
    [TestCase("KSP2_x64_Data/StreamingAssets/ReduxSDK", false)]
    [TestCase("mods", false)]
    [TestCase("Mods", false)]
    [TestCase("GameData/Mods", false)]
    [TestCase("KSP2_x64_Data/Mods", false)]
    [TestCase("scripts", false)]
    [TestCase("BepInEx", false)]
    [TestCase("Redux/scripts", false)]
    [TestCase("KSP2_x64_Data/StreamingAssets/user", false)]
    [TestCase("pfx/dosdevices/disk", false)]
    [Platform("Win,Linux,MacOsX")]
    public void LegacyCache_RejectsLinksBeforeChangingFiles(string path, bool create)
    {
        var fs = new RealFileSystem();
        var zip = new ZipFileService(fs);
        var service = new CacheService(fs, zip, new InstallationStateService(fs, zip));
        string root = fs.Path.Combine(fs.Path.GetTempPath(), $"redux-legacy-links-{Guid.NewGuid():N}");
        string install = fs.Path.Combine(root, "game");
        string outside = fs.Path.Combine(root, "outside");
        string user = fs.Path.Combine(outside, "user.txt");
        string game = fs.Path.Combine(install, "game.txt");
        string archive = fs.Path.Combine(install, "uninstall.zip");
        try
        {
            fs.Directory.CreateDirectory(install);
            fs.Directory.CreateDirectory(outside);
            fs.File.WriteAllText(user, "user");
            fs.File.WriteAllText(game, "stock");
            WriteGame(fs, install);
            service.RecursivelyCreateCache(install);
            byte[] backup = fs.File.ReadAllBytes(archive);
            fs.File.WriteAllText(game, "patched");
            string link = fs.Path.Combine(install, path);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(link)!);
            if (path.StartsWith("pfx/", StringComparison.Ordinal))
                fs.Directory.CreateDirectory(fs.Path.Combine(install, "pfx", "drive_c"));
            if (path == "uninstall.zip")
            {
                string target = fs.Path.Combine(outside, "backup.zip");
                fs.File.Move(archive, target);
                fs.File.CreateSymbolicLink(archive, target);
            }
            else if (path == "Redux/user.txt")
                fs.File.CreateSymbolicLink(link, user);
            else
                fs.Directory.CreateSymbolicLink(link, outside);

            if (path is "mods" or "Mods" or "GameData/Mods" or "KSP2_x64_Data/Mods" or "scripts" or "BepInEx" or "KSP2_x64_Data/StreamingAssets/user"
                or "pfx/dosdevices/disk")
            {
                // An ordinary snapshot skips these links. Only a ZIP targeting one must be blocked.
                service.RecursivelyCreateCache(install);
                service.RecursivelyRestoreCache(install, true);
                using (var stream = fs.File.Open(archive, FileMode.Open, FileAccess.ReadWrite))
                using (var update = zip.NewArchive(stream, ZipArchiveMode.Update, true))
                using (var writer = new StreamWriter(update.CreateEntry(path + "/user.txt").Open()))
                    writer.Write("archived");
                backup = fs.File.ReadAllBytes(archive);
            }
            if (create)
                Assert.Throws<IOException>(() => service.RecursivelyCreateCache(install));
            else
                Assert.Throws<IOException>(() => service.RecursivelyRestoreCache(install, true));

            Assert.That(fs.File.ReadAllText(game), Is.EqualTo("patched"));
            Assert.That(fs.File.ReadAllText(user), Is.EqualTo("user"));
            Assert.That(fs.File.ReadAllBytes(archive), Is.EqualTo(backup));
            Assert.That(fs.File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint), Is.True);
        }
        finally
        {
            fs.Directory.Delete(root, true);
        }
    }

    [Test]
    public void AddFolder_ManagedShapesRuntime_IsIncludedInUninstallSnapshot()
    {
        using var game = new NativeLinuxFixture("-legacy-zip");
        var fs = game.FileSystem;
        WriteGame(fs, game.Root);
        string managedDirectory = fs.Path.Combine(game.Root, "KSP2_x64_Data", "Managed");
        string shapesPath = fs.Path.Combine(managedDirectory, "ShapesRuntime.dll");
        fs.File.WriteAllText(shapesPath, "stock shapes");
        var zip = new ZipFileService(fs);
        var service = new CacheService(fs, zip, new InstallationStateService(fs, zip));

        service.RecursivelyCreateCache(game.Root);

        using var archive = zip.OpenRead(fs.Path.Combine(game.Root, "uninstall.zip"));
        var entry = archive.GetEntry("KSP2_x64_Data/Managed/ShapesRuntime.dll");
        Assert.That(entry, Is.Not.Null);
        using var reader = new StreamReader(entry!.Open());
        Assert.That(reader.ReadToEnd(), Is.EqualTo("stock shapes"));
    }
}
