using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Moq;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    /// <summary>
    /// The real native Linux coordinator publishes, changes channel, repairs and restores its complete fixture stock.
    /// </summary>
    /// <returns>The native fixture task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Linux,MacOsX")]
    public async Task NativeLinux_CoordinatorInstallChannelRepairUninstallAsync(bool missingArchive)
    {
        using var fixture = new NativeLinuxFixture("-coordinator");
        string root = fixture.Root;
        var fs = fixture.FileSystem;
        string game = fs.Path.Combine(root, "game");
        string original = fs.Path.Combine(root, "stock");
        string source = fs.Path.Combine(root, "target");
        var oldFiles = new Dictionary<string, string>
        {
            [Ksp2Install.KSP2_EXE_NAME] = "owned stock executable",
            ["KSP2_x64_Data/boot.config"] = "fixture=stock\n",
            ["KSP2_x64_Data/StreamingAssets/content.bin"] = "owned stock content",
            ["KSP2_x64_Data/StreamingAssets/stock-only.bin"] = "stock-only content"
        };
        var targetFiles = oldFiles.Where(file => !file.Key.EndsWith("/stock-only.bin", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Replace("stock", "target", StringComparison.Ordinal));
        targetFiles["Redux/new.bin"] = "new release content";
        StockBaselineManifest stock = CoordinatorLinuxTree(fs, original, "owned-linux-original", oldFiles);
        _ = CoordinatorLinuxTree(fs, game, "owned-linux-original", oldFiles);
        StockBaselineManifest target = CoordinatorLinuxTree(fs, source, "owned-linux-target", targetFiles);
        string user = fs.Path.Combine(game, "mods", "user.txt");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(user)!);
        fs.File.WriteAllText(user, "unknown user bytes");
        AddWinePrefix(fs, game, root);
        var entry = new Ksp2InstallEntry { ExePath = fs.Path.Combine(game, Ksp2Install.KSP2_EXE_NAME), Name = "Owned native Linux", KeepStockBackup = true };
        var config = new LauncherConfig { Ksp2Installs = [entry], ActiveKsp2InstallId = entry.Id, Feeds = [] };
        var configuration = new Mock<ILauncherConfigService>();
        configuration.SetupGet(service => service.Config).Returns(config);
        configuration.Setup(service => service.TrySave()).Returns(true);
        string storage = fs.Path.Combine(root, "launcher");
        fs.Directory.CreateDirectory(storage);
        configuration.Setup(service => service.GetLocalStorageDirectory()).Returns(storage);
        var preparation = new Mock<IFullSourcePreparationService>();
        preparation.Setup(service => service.VerifyTargetAsync(It.IsAny<FullSourcePreparedTarget>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        preparation.Setup(service => service.VerifyStockAsync(It.IsAny<FullSourceStockPreparation>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var space = new Mock<IDiskSpaceService>();
        space.Setup(service => service.GetAvailableFreeSpace(It.IsAny<string>())).Returns(long.MaxValue);
        var processes = new Mock<IGameProcessService>(MockBehavior.Strict);
        processes.Setup(service => service.IsRunning(game)).Returns(false);
        var os = new OperatingSystemService();
        string operations = fs.Path.Combine(root, $".redux-fullsource-{entry.Id:N}");
        bool stagedWithoutRemovedCopy = false;
        FullSourceInstallationService Coordinator(Action<string, bool>? boundary = null) =>
            new(fs, configuration.Object, new ZipFileService(fs), space.Object, preparation.Object, os,
                Mock.Of<ILogService>(), processes.Object, new InstallFileLockService(fs, os), operationBoundary: boundary);
        var identity = new FullSourceReleaseIdentity("owned-linux-release", "beta", "2.0.0.1.200",
            Convert.ToHexString(SHA256.HashData(target.ToJson())), "fixture:explicit-native-linux-authority");
        var prepared = new FullSourcePreparedTarget(identity, target, source);
        var baseline = new FullSourceStockPreparation(stock, original, stock, [], [], entry.Id, identity);
        // A bad private input should never instruct the player to change directory permissions.
        string privateFolder = fs.Path.Combine(source, "Redux");
        StockArchive.ApplyUnixPermissions(fs, privateFolder, 448);
        var invalidInput = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Coordinator().ApplyAsync(entry.Id, prepared, baseline, false, _ => { }, CancellationToken.None));
        Assert.That(invalidInput!.Data.Contains(FullSourceInstallationService.RECOVERY_GUIDANCE), Is.False);
        Assert.That(Coordinator().HasCatalog(game), Is.False);
        StockArchive.ApplyUnixPermissions(fs, privateFolder, target.UnixDirectoryModes["Redux"]);
        await Coordinator((step, after) =>
        {
            if (step != "engine-apply" || !after)
                return;
            string work = fs.Directory.GetDirectories(operations, "*-work").Single();
            Assert.That(fs.Directory.GetFiles(fs.Path.Combine(work, "removed")), Has.Length.EqualTo(1));
            Assert.That(fs.Directory.GetFiles(fs.Path.Combine(work, "undo")), Has.Length.EqualTo(2));
            string ownedSource = fs.Directory.GetDirectories(operations, "*-source").Single();
            Assert.That(fs.File.Exists(fs.Path.Combine(ownedSource, "Redux", "new.bin")), Is.False);
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(game, "Redux", "new.bin")), Is.EqualTo("new release content"));
            stagedWithoutRemovedCopy = true;
        }).ApplyAsync(entry.Id, prepared, baseline, false, _ => { }, CancellationToken.None);
        Assert.That(stagedWithoutRemovedCopy, Is.True);
        string archive = fs.Path.Combine(game, "uninstall.zip");
        byte[] originalArchive = fs.File.ReadAllBytes(archive);
        void AssertPayloadsRetired()
        {
            Assert.That(fs.Directory.GetDirectories(operations, "*-source"), Is.Empty);
            foreach (string work in fs.Directory.GetDirectories(operations, "*-work"))
            {
                Assert.That(fs.Directory.GetDirectories(work), Is.Empty);
                Assert.That(fs.File.Exists(fs.Path.Combine(work, "payload-retirement.complete")), Is.True);
            }
        }
        AssertPayloadsRetired();
        Assert.That(Coordinator().GetPublishedIdentity(entry.Id)!.Channel, Is.EqualTo("beta"));
        var stable = prepared with { Identity = identity with { Channel = "stable", ReleaseId = "owned-linux-stable" } };
        await Coordinator().ApplyAsync(entry.Id, stable, null, false, _ => { }, CancellationToken.None);
        Assert.That(Coordinator().GetPublishedIdentity(entry.Id)!.Channel, Is.EqualTo("stable"));
        fs.File.WriteAllText(fs.Path.Combine(game, "KSP2_x64_Data/StreamingAssets/content.bin"), "observed fixture damage");
        await Coordinator().ApplyAsync(entry.Id, stable, null, true, _ => { }, CancellationToken.None);
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(game, "KSP2_x64_Data/StreamingAssets/content.bin")), Is.EqualTo(targetFiles["KSP2_x64_Data/StreamingAssets/content.bin"]));
        if (missingArchive)
        {
            fs.File.Delete(archive);
            var missing = await Assert.ThrowsAsync<InvalidDataException>(() =>
                Coordinator().UninstallToStockAsync(entry.Id, _ => { }, CancellationToken.None, game));
            Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(entry.Id));
            entry.StockSourceFolder = original;
            string donorExe = fs.Path.Combine(original, Ksp2Install.KSP2_EXE_NAME);
            StockArchive.ApplyUnixPermissions(fs, donorExe, 384);
            StockArchive.ApplyUnixPermissions(fs, fs.Path.Combine(original, "KSP2_x64_Data"), 448);
            string correct = fs.File.ReadAllText(donorExe);
            fs.File.WriteAllText(donorExe, new string('x', correct.Length));
            var wrong = await Assert.ThrowsAsync<InvalidDataException>(() =>
                Coordinator().UninstallToStockAsync(entry.Id, _ => { }, CancellationToken.None, game));
            Assert.That(wrong!.Data["MissingStockSource"], Is.EqualTo(entry.Id));
            fs.File.WriteAllText(donorExe, correct);

            // Repair can also rebuild a manually removed ZIP from this same donor.
            await Coordinator().ApplyAsync(entry.Id, stable, null, true, _ => { }, CancellationToken.None);
            await new StockArchive(fs, new ZipFileService(fs)).VerifyAsync(archive, stock);
            fs.File.Delete(archive);
            await Assert.ThrowsAsync<IOException>(() =>
                Coordinator(InterruptBeforeReady).UninstallToStockAsync(entry.Id, _ => { }, CancellationToken.None, game));
            Assert.That(fs.Directory.GetDirectories(operations, "*-source"), Has.Length.EqualTo(1));
            await Coordinator().UninstallToStockAsync(entry.Id, _ => { }, CancellationToken.None, game);
            Assert.That(Coordinator().HasCatalog(game), Is.False);
            Assert.That(StockArchive.ReadUnixPermissions(fs, donorExe), Is.EqualTo(384));
            Assert.That(StockArchive.ReadUnixPermissions(fs, entry.ExePath), Is.EqualTo(493));
            Assert.That(StockArchive.ReadUnixPermissions(fs, fs.Path.Combine(game, "KSP2_x64_Data")), Is.EqualTo(493));
        }
        else
        {
            await Coordinator().UninstallAsync(entry.Id, _ => { }, CancellationToken.None);
        }
        AssertPayloadsRetired();
        foreach (var file in oldFiles)
        {
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(game, file.Key)), Is.EqualTo(file.Value));
        }
        Assert.That(fs.File.Exists(fs.Path.Combine(game, "Redux", "new.bin")), Is.False);
        if (missingArchive)
            Assert.That(fs.File.Exists(archive), Is.False);
        else
            Assert.That(fs.File.ReadAllBytes(archive), Is.EqualTo(originalArchive));
        Assert.That(fs.File.ReadAllText(user), Is.EqualTo("unknown user bytes"));
        AssertWinePrefix(fs, game, root);
        fs.File.WriteAllText(fs.Path.Combine(root, "result.json"), JsonSerializer.Serialize(new
        {
            Success = true, NativeLinux = true, ProductionCoordinatorSource = true,
            InstallChannelRepairOfflineUninstall = !missingArchive, ExternalStockHandoff = missingArchive, CompleteFixtureArchiveIncludesStreamingAssets = true,
            ArchiveSha256 = Convert.ToHexString(SHA256.HashData(originalArchive)), UnknownUserBytesPreserved = true,
            FullGame = false, RealPublisherAuthentication = false, GameProcessCallsAreDoubles = true,
            Framework = RuntimeInformation.FrameworkDescription
        }));
    }

    private static StockBaselineManifest CoordinatorLinuxTree(RealFileSystem fs, string root, string identity, Dictionary<string, string> files)
    {
        var rows = new List<StockBaselineFile>();
        foreach (var file in files)
        {
            string path = fs.Path.Combine(root, file.Key);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path)!);
            fs.File.WriteAllText(path, file.Value);
            int mode = file.Key == Ksp2Install.KSP2_EXE_NAME ? 493 : 420;
            StockArchive.ApplyUnixPermissions(fs, path, mode);
            rows.Add(new StockBaselineFile(file.Key, Encoding.UTF8.GetByteCount(file.Value),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Value))), mode));
        }
        var paths = new StockBaselineManifest(identity, "Owned native Linux fixture", rows.Select(file => file with { UnixMode = null }));
        foreach (string directory in paths.Directories)
        {
            StockArchive.ApplyUnixPermissions(fs, fs.Path.Combine(root, directory), 493);
        }
        return new StockBaselineManifest(identity, "Owned native Linux fixture", rows,
            unixDirectoryModes: paths.Directories.ToDictionary(path => path, _ => 493, StringComparer.Ordinal));
    }
}
