using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    private const string REMOVED_ORIGINAL = "obsolete.bin";

    private async Task<Fixture> InstallWithLargeRemovalAsync(Action<Fixture> beforeCleanup, InstallCleanupQueue? queue = null)
    {
        Fixture fixture = NativeFixture();
        var fs = fixture.Fs;
        var drive = fs.DriveInfo.New(fs.Path.GetPathRoot(fixture.Root)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
            Assert.Ignore("This volume does not support native read pins.");
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.FullSourceRetainedUnownedFiles.AddRange(fixture.Stock.RetainedUnownedFiles);
        fixture.Entry.FullSourceUnownedDirectories.AddRange(fixture.Stock.UnownedDirectories);
        var bytes = new byte[8 * 1024 * 1024];
        bytes[^1] = 1;
        fs.File.WriteAllBytes(At(fs, fixture.Install, REMOVED_ORIGINAL), bytes);
        var original = new StockBaselineFile(REMOVED_ORIGINAL, bytes.Length, Digest(bytes));
        var old = fixture.Stock.Stock;
        var stock = new StockBaselineManifest(old.BaselineIdentity, old.Provenance,
            old.Files.Select(file => file.Path == REMOVED_ORIGINAL ? original : file), old.Directories);

        // Only the real preparation service admits the installed stock tree as freshly verified.
        var feed = new FeedInfo { Repository = "https://github.com/fixture/release-authority", Filename = "manifest-beta.json" };
        fixture.Configuration.Config.Feeds = [feed];
        var id = fixture.Target2.Identity;
        var patch = new ReleasePatch
        {
            Version = id.Version, Requires = new PatchRequirement(), Size = 1,
            ChecksumSha256 = id.ManifestSha256, ReleasedAt = DateTime.UtcNow,
            FullSource = new FullSourceReleaseDescriptor(id.ReleaseId, id.Channel, id.Version, fixture.Target2.Manifest.ToJson(),
                id.ManifestSha256, "https://fixture.test/release.json", "https://fixture-backup.test/release.json",
                [new FullSourceBaselineDefinition(stock.ToJson(), [])], 1)
        };
        var manifest = new ReleaseManifest
        {
            SchemaVersion = 3, Channel = id.Channel, GeneratedAt = DateTime.UtcNow, Patches = [patch]
        };
        var provider = new Mock<IManifestReleasesFeedProviderService>(MockBehavior.Strict);
        provider.Setup(service => service.GetTrustedManifestAsync(feed, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrustedReleaseManifest(manifest, id.Authentication));
        var zip = new ZipFileService(fs);
        var preparation = new FullSourcePreparationService(fs, fixture.Configuration, provider.Object, Mock.Of<IPatchDownloadService>(),
            () => throw new InvalidOperationException(), zip, fixture.Space, fixture.Os);
        string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
        fs.Directory.CreateDirectory(stages);
        string stage = At(fs, stages, Guid.NewGuid().ToString("N"));
        fs.Directory.Move(fixture.Target2.SourceRoot, stage);
        var target = fixture.Target2 with { SourceRoot = stage, AuthorityFeed = feed };
        var prepared = await preparation.FetchStockAsync(fixture.Entry.Id, target, CancellationToken.None);
        fixture = fixture with { Target2 = target, Stock = prepared };
        var engine = new InstallTransactionEngine(fs, fixture.Space.GetAvailableFreeSpace, (step, after) =>
        {
            if (step == "retirement-intent:publish" && !after)
                beforeCleanup(fixture);
        });
        var coordinator = new FullSourceInstallationService(fs, fixture.Configuration, zip, fixture.Space, preparation,
            fixture.Os, Mock.Of<ILogService>(), fixture.GameProcesses.Object, new InstallFileLockService(fs, fixture.Os),
            engine: engine, cleanup: queue);
        Generation(fixture, await Apply(fixture, coordinator));
        Assert.That(fs.File.Exists(fixture.Archive), Is.False);
        return fixture;
    }

    private static string AssertRemovalProtected(Fixture fixture)
    {
        var files = fixture.Stock.Stock.Files;
        int index = files.ToList().FindIndex(file => file.Path == REMOVED_ORIGINAL);
        string removed = At(fixture.Fs, LastWork(fixture), $"removed/{index:D8}");
        Assert.That(Digest(fixture.Fs.File.ReadAllBytes(removed)), Is.EqualTo(files[index].Sha256));
        Assert.Throws<IOException>(() => fixture.Fs.File.Open(removed, FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete).Dispose(), "The verified original admitted a writer before retirement.");
        return removed;
    }

    /// <summary>Inline retirement receives the still-protected original before its own content checks.</summary>
    /// <returns>The installation task.</returns>
    [Test, Platform("Win")]
    public async Task RemovalPins_InlineCleanupKeepsTheMovedOriginalProtected()
    {
        string? removed = null;
        var fixture = await InstallWithLargeRemovalAsync(current => removed = AssertRemovalProtected(current));
        Assert.That(removed, Is.Not.Null);
        Assert.That(fixture.Fs.File.Exists(removed!), Is.False);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, LastWork(fixture), "payload-retirement.complete")), Is.True);
    }

    /// <summary>Queued originals deny writers until cleanup fails, then release all handles for retry.</summary>
    /// <param name="failedPredecessor">Whether an earlier job fails and its error log is unwritable.</param>
    /// <returns>The installation and cleanup task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public async Task RemovalPins_QueuedCleanupProtectsTheOriginalAndReleasesItOnFailure(bool failedPredecessor)
    {
        var log = new Mock<ILogService>();
        var queue = new InstallCleanupQueue(log.Object);
        var previous = new IOException("The previous installation failed cleanup.");
        log.Setup(service => service.Error(It.IsAny<string>(), previous, It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new IOException("Cannot write to the log."));
        var interruption = new IOException("Stop before retirement can consume the original.");
        using var gate = new ManualResetEventSlim();
        queue.Enqueue(Guid.NewGuid(), () =>
        {
            if (!gate.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Cleanup was never released.");
            if (failedPredecessor)
                throw previous;
        });
        Fixture fixture;
        string removed;
        try
        {
            fixture = await InstallWithLargeRemovalAsync(_ => throw interruption, queue);
            Assert.That(queue.ForInstallation(fixture.Entry.Id).IsCompleted, Is.False);
            removed = AssertRemovalProtected(fixture);
        }
        finally
        {
            gate.Set();
            await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        log.Verify(service => service.Error(It.IsAny<string>(), previous, It.IsAny<string>(), It.IsAny<string>()),
            failedPredecessor ? Times.Once() : Times.Never());
        log.Verify(service => service.Error(It.IsAny<string>(), interruption, It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        fixture.Fs.File.Open(removed, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Assert.That(fixture.Fs.File.Exists(removed), Is.False);
        Preserved(fixture);
    }
}
