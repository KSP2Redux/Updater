using System.Diagnostics;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    /// <summary>
    /// Publish the native macOS layer as a recipe over a real Windows install and apply it with the native coordinator.
    /// </summary>
    /// <remarks>
    /// Opt-in. KSP2REDUX_MAC_LAYER_REHEARSAL names a folder on the home volume with three APFS clones:
    /// baseline (the Windows install), target (the same tree plus KSP2.app and the StandaloneOSX content)
    /// and game (a copy of baseline that is upgraded in place and left installed for a native launch).
    /// </remarks>
    /// <returns>The verification task.</returns>
    [Test, Platform("MacOsX")]
    public async Task MacLayerRehearsal_PublishesAndInstallsTheNativeAppOverARealInstall()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException();
        string? root = SystemEnvironmentProvider.Instance.GetEnvironmentVariable("KSP2REDUX_MAC_LAYER_REHEARSAL");
        if (string.IsNullOrWhiteSpace(root))
        {
            Assert.Ignore("Set KSP2REDUX_MAC_LAYER_REHEARSAL to a folder with baseline, target and game clones.");
            return;
        }
        var fs = new RealFileSystem();
        string baselineRoot = At(fs, root, "baseline");
        string targetRoot = At(fs, root, "target");
        string artifact = At(fs, root, "artifact");
        if (fs.Directory.Exists(artifact) || fs.Directory.Exists(At(fs, root, "launcher")))
            throw new IOException("Remove the artifact and launcher folders of the previous rehearsal first.");
        var timer = Stopwatch.StartNew();
        void Report(string message) => TestContext.Progress.WriteLine($"[{timer.Elapsed:hh\\:mm\\:ss}] {message}");

        StockBaselineManifest baseline = CaptureNativeTree(fs, baselineRoot, "mac-layer-rehearsal-baseline");
        StockBaselineManifest target = CaptureNativeTree(fs, targetRoot, RELEASE_ID);
        Report($"Captured {baseline.Files.Count} baseline and {target.Files.Count} target files.");
        var publication = new ReleaseRecipePipeline(fs).PublishHosted(targetRoot, target,
            [new ReleaseRecipeSourceTree(baselineRoot, baseline, [])], artifact);
        Report($"Published {publication.StoredPackBytes} pack bytes.");

        var fixture = new Fixture(fs, root, baselineRoot, baseline, target, artifact, publication,
            initializeStock: false, seedUserFile: false);
        fixture.Entry.KeepStockBackup = false;
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(It.IsAny<string>()))
            .Returns((string path) => fs.DriveInfo.New(fs.Path.GetPathRoot(path)!).AvailableFreeSpace);
        fixture.Os.Setup(service => service.IsWindows()).Returns(false);
        fixture.Os.Setup(service => service.IsMacOS()).Returns(true);
        fixture.Os.Setup(service => service.IsNativeMacOS()).Returns(true);
        using var services = (ServiceProvider)Services(fixture);
        var consumer = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(), fixture.Storage,
            fixture.Config.Feeds.Single());
        Assert.That(await consumer.UpdateManifest(), Is.True);
        var plan = consumer.GetFullSourcePlan(consumer.GetAllVersions().Single())!;
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
            line => Report(line.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);
        Report("Applied. Verifying the installed tree.");

        AssertTreeStreaming(fs, fixture.Install, target);
        Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, NATIVE_MAC_EXECUTABLE)) & UnixFileMode.UserExecute,
            Is.EqualTo(UnixFileMode.UserExecute));
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.MatchesManifestDigest(plan.FullSourceManifestSha256),
            Is.True);
        Report("Done.");
    }

    // The bulk content stays outside both contracts, so the install keeps it in place and the stock cache and stage stay small.
    private static readonly string[] UNOWNED_REHEARSAL_CONTENT =
        ["Redux/Addressables/StandaloneWindows64", "KSP2_x64_Data/StreamingAssets/aa"];

    private static StockBaselineManifest CaptureNativeTree(RealFileSystem fs, string root, string identity)
    {
        var files = new List<StockBaselineFile>();
        var directories = new List<string>();
        foreach (string entry in fs.Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            string relative = fs.Path.GetRelativePath(root, entry).Replace(fs.Path.DirectorySeparatorChar, '/');
            if (UNOWNED_REHEARSAL_CONTENT.Any(prefix => relative == prefix || relative.StartsWith(prefix + "/", StringComparison.Ordinal)))
                continue;
            if (fs.Directory.Exists(entry))
                directories.Add(relative);
            else
                files.Add(new StockBaselineFile(relative, fs.FileInfo.New(entry).Length, HashFile(fs, entry)));
        }
        var bytesOnly = new StockBaselineManifest(identity, "local macOS layer rehearsal, not production authentication",
            files, directories);
        return FullSourceInstallationService.ObserveLinuxStockPermissions(fs, new InstallTransactionEngine(fs), bytesOnly, root,
            CancellationToken.None);
    }
}
