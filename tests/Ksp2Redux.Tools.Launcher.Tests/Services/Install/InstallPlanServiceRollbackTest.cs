using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class InstallPlanServiceRollbackTest
{
    private const string InstallDir = @"C:\Games\Ksp2";
    private const string PatchPath = @"C:\downloads\corrupt.patch";

    private static (InstallPlanService Service, Mock<ICacheRestore> Snapshot, MockFileSystem Fs)
        MakeService(Mock<IZipFileService> zipFileService, IReadOnlyList<Task<string>>? downloads = null, IInstallFileLockService? fileLock = null)
    {
        var fs = new MockFileSystem(o => o.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.Directory.CreateDirectory(InstallDir);
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(PatchPath)!);
        fs.File.WriteAllBytes(PatchPath, [0x01]);

        var cacheService = new Mock<ICacheService>();
        var snapshot = new Mock<ICacheRestore>();
        cacheService.Setup(c => c.OpenRestore(InstallDir, It.IsAny<CancellationToken>(), It.IsAny<Action<LogMessage>>())).Returns(snapshot.Object);
        var environmentProvider = new MockEnvironmentProvider();
        var assemblyService = new Mock<IAssemblyService>();
        var moduleDefinitionService = new Mock<IModuleDefinitionService>();
        var diskSpace = new Mock<IDiskSpaceService>();
        diskSpace.Setup(d => d.GetAvailableFreeSpace(It.IsAny<string>())).Returns(long.MaxValue);
        var patchDownloadService = new Mock<IPatchDownloadService>();
        patchDownloadService.Setup(service => service.EnqueueAll(
                It.IsAny<IReadOnlyList<PatchDownloadRequest>>(), It.IsAny<PatchDownloadSource>(),
                It.IsAny<int>(), It.IsAny<Action<LogMessage>>(), It.IsAny<Action<long, long>>(), It.IsAny<CancellationToken>()))
            .Returns(downloads ?? []);
        var configService = new Mock<ILauncherConfigService>();
        configService.SetupGet(service => service.Config).Returns(new LauncherConfig("config.json"));

        var service = new InstallPlanService(fs, cacheService.Object, environmentProvider, assemblyService.Object,
            moduleDefinitionService.Object, zipFileService.Object, diskSpace.Object,
            patchDownloadService.Object, configService.Object, Mock.Of<IInstallationStateService>(), installFileLockService: fileLock);
        return (service, snapshot, fs);
    }

    private static InstallPlan MakeCorruptPatchPlan()
    {
        var plan = new InstallPlan();
        plan.ApplyPatchFile((_, _, _) => Task.FromResult(PatchPath), LogMessage.Literal("corrupt patch"));
        return plan;
    }

    [Test]
    public async Task ApplyToFolder_PatchApplyFailsWithSnapshotAvailable_RollsBackAndThrowsInstallFailedException()
    {
        var zipFileService = new Mock<IZipFileService>();
        zipFileService.Setup(z => z.OpenRead(PatchPath)).Throws(new IOException("archive is corrupt"));

        var (service, cacheService, fs) = MakeService(zipFileService);
        fs.File.WriteAllBytes(fs.Path.Combine(InstallDir, "uninstall.zip"), [0x00]); // a snapshot exists

        var ex = await Assert.ThrowsAsync<InstallFailedException>(async () =>
            await service.ApplyToFolder(MakeCorruptPatchPlan(), InstallDir, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(ex!.RolledBack, Is.True);
        Assert.That(ex.Message, Does.Contain("rolled back"));
        Assert.That(ex.InnerException, Is.InstanceOf<IOException>());
        cacheService.Verify(c => c.Restore(true), Times.Once);
    }

    [Test]
    public async Task ApplyToFolder_PatchApplyFailsAndRollbackAlsoFails_ThrowsWithBothFailuresDescribed()
    {
        var zipFileService = new Mock<IZipFileService>();
        zipFileService.Setup(z => z.OpenRead(PatchPath)).Throws(new IOException("archive is corrupt"));

        var (service, cacheService, fs) = MakeService(zipFileService);
        fs.File.WriteAllBytes(fs.Path.Combine(InstallDir, "uninstall.zip"), [0x00]);
        cacheService.Setup(c => c.Restore(true))
            .Throws(new IOException("disk full while restoring"));

        var ex = await Assert.ThrowsAsync<InstallFailedException>(async () =>
            await service.ApplyToFolder(MakeCorruptPatchPlan(), InstallDir, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(ex!.RolledBack, Is.False);
        Assert.That(ex.Message, Does.Contain("archive is corrupt"));
        Assert.That(ex.Message, Does.Contain("disk full while restoring"));
    }

    [Test]
    public async Task ApplyToFolder_PatchApplyFailsWithNoSnapshot_RethrowsOriginalExceptionUnwrapped()
    {
        var zipFileService = new Mock<IZipFileService>();
        zipFileService.Setup(z => z.OpenRead(PatchPath)).Throws(new IOException("archive is corrupt"));

        var (service, cacheService, _) = MakeService(zipFileService);
        // No uninstall.zip created - nothing to roll back to yet.

        var ex = await Assert.ThrowsAsync<IOException>(async () =>
            await service.ApplyToFolder(MakeCorruptPatchPlan(), InstallDir, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(ex!.Message, Is.EqualTo("archive is corrupt"));
        cacheService.Verify(c => c.Restore(It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task ApplyToFolder_DownloadFailsBeforeRevert_LeavesTheInstallUntouched()
    {
        var download = Task.FromException<string>(new IOException("connection dropped"));
        var (service, cacheService, fs) = MakeService(new Mock<IZipFileService>(), [download]);
        fs.File.WriteAllBytes(fs.Path.Combine(InstallDir, "uninstall.zip"), [0x00]);

        var ex = await Assert.ThrowsAsync<IOException>(async () =>
            await service.ApplyToFolder(MakeDownloadingReinstallPlan(), InstallDir, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(ex!.Message, Is.EqualTo("connection dropped"));
        cacheService.Verify(c => c.Restore(It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task ApplyToFolder_GameStartedDuringDownload_StopsBeforeTouchingTheInstall()
    {
        var fileLock = new Mock<IInstallFileLockService>();
        fileLock.SetupSequence(l => l.EnsureNoFilesInUse(InstallDir))
            .Pass()
            .Throws(new FilesInUseException("KSP2 is running", [], ["KSP2"]));
        var (service, cacheService, fs) = MakeService(new Mock<IZipFileService>(), [Task.FromResult(PatchPath)], fileLock.Object);
        fs.File.WriteAllBytes(fs.Path.Combine(InstallDir, "uninstall.zip"), [0x00]);

        await Assert.ThrowsAsync<FilesInUseException>(async () =>
            await service.ApplyToFolder(MakeDownloadingReinstallPlan(), InstallDir, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        fileLock.Verify(l => l.EnsureNoFilesInUse(InstallDir), Times.Exactly(2));
        cacheService.Verify(c => c.Restore(It.IsAny<bool>()), Times.Never);
    }

    private static InstallPlan MakeDownloadingReinstallPlan()
    {
        var request = new PatchDownloadRequest(new FeedInfo(), new ReleasePatch
        {
            Version = "1.0.0.1",
            Requires = new PatchRequirement(),
            ChecksumSha256 = "00",
            Size = 1,
            ReleasedAt = DateTime.UtcNow
        }, @"C:\downloads");
        var plan = new InstallPlan();
        plan.Steps.Add(new InstallPlan.ApplyPatchStep(null, LogMessage.Literal("download"), DownloadRequest: request));
        plan.Prepatch();
        plan.RevertToStock();
        return plan;
    }
}
