using System.IO.Compression;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase(false), TestCase(true), Platform("Linux")]
    public async Task LinuxPrepatch_InstallsRepairsAndRestoresPublishedWindowsRecipeAsync(bool migrateLegacy)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            throw new PlatformNotSupportedException();
        using var native = new NativeLinuxFixture("-portable-prepatch");
        var fs = native.FileSystem;
        string stockRoot = At(fs, native.Root, "original");
        string commonRoot = At(fs, native.Root, "normalized");
        string targetRoot = At(fs, native.Root, "published");
        string artifact = At(fs, native.Root, "artifact");
        var stockFiles = new Dictionary<string, byte[]>
        {
            [Ksp2Install.KSP2_EXE_NAME] = "original executable"u8.ToArray(),
            [WEM] = "original sound bank"u8.ToArray(),
            [SHARED] = "original plugin"u8.ToArray()
        };
        var resources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string distribution in new[] { "Steam", "Epic", "Portable" })
        {
            using Stream resource = InstallPlanService.OpenEmbeddedPrepatch(distribution);
            resources[distribution] = Convert.ToHexString(SHA256.HashData(resource));
            resource.Position = 0;
            using var zip = new ZipArchive(resource, ZipArchiveMode.Read, leaveOpen: true);
            using Stream metadata = zip.GetEntry("manifest.json")!.Open();
            var package = JsonSerializer.Deserialize<PatchManifest>(metadata)!;
            foreach (PatchOperation operation in package.Operations.Where(operation => operation.Action == PatchOperation.PatchAction.Patch))
            {
                string path = operation.FileName.Replace('\\', '/');
                stockFiles.TryAdd(path, Encoding.UTF8.GetBytes($"portable fixture {path}"));
            }
        }

        StockBaselineManifest stock = PutManifest(fs, stockRoot, "original-portable", stockFiles);
        CopyTree(fs, stockRoot, commonRoot, stock);
        using (var patch = new Ksp2Patch(fs, new ZipFileService(fs).NewArchive(
                   InstallPlanService.OpenEmbeddedPrepatch("Portable"), ZipArchiveMode.Read, leaveOpen: false)))
        {
            await patch.AsyncApply(SystemEnvironmentProvider.Instance, commonRoot,
                error: message => throw new InvalidDataException(message));
        }
        const string markerPath = "prepatched.nodelete";
        byte[] marker = fs.File.ReadAllBytes(At(fs, commonRoot, markerPath));
        var common = new StockBaselineManifest("normalized-portable", stock.Provenance,
            stock.Files.Append(new StockBaselineFile(markerPath, marker.Length, Digest(marker))), stock.Directories);
        var targetFiles = new Dictionary<string, byte[]>(stockFiles)
        {
            [Ksp2Install.KSP2_EXE_NAME] = "released executable"u8.ToArray(),
            [WEM] = "released sound bank"u8.ToArray(),
            ["Redux/marker.bin"] = marker
        };
        StockBaselineManifest target = PutManifest(fs, targetRoot, RELEASE_ID, targetFiles);
        var pipeline = new ReleaseRecipePipeline(fs);
        var publication = pipeline.PublishHosted(targetRoot, target,
            [new ReleaseRecipeSourceTree(commonRoot, common, [new(markerPath, BundleRecipeSourceKind.RawFile)])], artifact);
        var release = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(stock.ToJson(), [])], DateTime.UtcNow,
            prepatchManifest: common.ToJson(), prepatchResources: resources);
        var feed = new ReleaseManifest { SchemaVersion = 3, Channel = CHANNEL, GeneratedAt = DateTime.UtcNow, Patches = [release] };
        var fixture = new Fixture(fs, native.Root, stockRoot, stock, target, artifact, publication, suppliedFeed: feed, suppliedPatch: release);
        fixture.Os.Setup(service => service.IsWindows()).Returns(false);
        fixture.Os.Setup(service => service.IsLinux()).Returns(true);
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new TrustedReleaseManifest(fixture.Feed(), "online-https:https://fixture.test/manifest-beta.json"));

        var modes = new Dictionary<string, UnixFileMode>
        {
            [Ksp2Install.KSP2_EXE_NAME] = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            ["KSP2_x64_Data"] = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            [WEM] = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
        };
        foreach (var (path, mode) in modes)
            fs.File.SetUnixFileMode(At(fs, fixture.Install, path), mode);
        string audioDirectory = fs.Path.GetDirectoryName(At(fs, fixture.Install, WEM))!;
        const UnixFileMode sharedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        fs.File.SetUnixFileMode(audioDirectory, sharedMode);
        using var services = (ServiceProvider)Services(fixture);
        string redux = At(fs, fixture.Install, "Redux");
        string preference = At(fs, fixture.Install, "Redux/Config/Player.cfg");
        const UnixFileMode retainedMode = sharedMode | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        if (migrateLegacy)
        {
            var state = services.GetRequiredService<IInstallationStateService>();
            var cache = new CacheService(fs, new ZipFileService(fs), state);
            // Legacy ZIPs store files only. Keep the fixture's required empty directory through extraction.
            Put(fs, fixture.Install, "empty/player.txt", "user bytes"u8.ToArray());
            cache.RecursivelyCreateCache(fixture.Install);
            Put(fs, fixture.Install, "Redux/Config/Player.cfg", "keep"u8.ToArray());
            fs.File.WriteAllText(fixture.Entry.ExePath, "legacy executable");
            Mock.Get(services.GetRequiredService<ICacheService>()).Setup(service => service.RecursivelyRestoreCache(fixture.Install, false, true))
                .Callback(() =>
                {
                    Assert.Throws<IOException>(() =>
                    {
                        using var lease = state.AcquireLaunchLease(fixture.Install);
                    });
                    cache.RecursivelyRestoreCache(fixture.Install, keepConfig: true);
                    // Exercise a retained 0755 directory even on hosts with a restrictive umask.
                    StockArchive.ApplyUnixPermissions(fs, redux, (int)retainedMode);
                });
        }
        var consumer = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(), fixture.Storage,
            fixture.Config.Feeds.Single());
        Assert.That(await consumer.UpdateManifest(), Is.True);
        var plan = consumer.GetFullSourcePlan(consumer.GetAllVersions().Single())!;
        var progress = new ConcurrentQueue<string>();
        async Task Apply(InstallPlan selected) => await services.GetRequiredService<IInstallPlanService>()
            .ApplyToFolder(selected, fixture.Install, line => progress.Enqueue(line.English), (_, _) => { }, (_, _) => { },
                CancellationToken.None);

        string preparationRoot = At(fs, fixture.Storage, "full-source-preparation-v1");
        string downloads = At(fs, preparationRoot, "downloads/patches");
        fs.Directory.CreateDirectory(downloads);
        string unrelatedDownload = At(fs, downloads, "unrelated.keep");
        fs.File.WriteAllText(unrelatedDownload, "outside the selected release");
        await Apply(plan);
        Assert.That(progress, Does.Contain("Checked 1 prepared file. The remaining files can be used directly."));
        if (!migrateLegacy)
            Assert.That(progress, Does.Contain("Checking and publishing the recovery ZIP prepared during reconstruction..."));
        AssertTree(fs, fixture.Install, target);
        foreach (var (path, mode) in modes)
            Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, path)), Is.EqualTo(mode), path);
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.MatchesManifestDigest(plan.FullSourceManifestSha256), Is.True);

        void AssertNoFullPreparationCopies()
        {
            Assert.That(fs.Directory.GetDirectories(At(fs, preparationRoot, "stages")), Is.Empty);
            string baselines = At(fs, preparationRoot, "baselines");
            if (fs.Directory.Exists(baselines))
                Assert.That(fs.Directory.GetDirectories(baselines), Is.Empty);
            Assert.That(fs.Directory.GetDirectories(preparationRoot, "prepatch-*"), Is.Empty);
            Assert.That(fs.Directory.GetFiles(downloads), Is.EqualTo(new[] { unrelatedDownload }));
        }

        AssertNoFullPreparationCopies();
        if (migrateLegacy)
        {
            Assert.That(fs.File.GetUnixFileMode(redux), Is.EqualTo(retainedMode));
            fs.File.WriteAllText(At(fs, fixture.Install, WEM), "locally damaged sound bank");
        }
        else
        {
            fs.File.Delete(At(fs, fixture.Install, WEM));
            fs.Directory.Delete(audioDirectory);
        }
        await Apply(consumer.GetFullSourcePlan(consumer.GetAllVersions().Single(), repair: true)!);
        AssertTree(fs, fixture.Install, target);
        Assert.That(fs.File.GetUnixFileMode(audioDirectory), Is.EqualTo(sharedMode));
        Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, WEM)), Is.EqualTo(modes[WEM]));
        AssertNoFullPreparationCopies();

        string updateRoot = At(fs, native.Root, "update");
        targetFiles["Redux/new.bin"] = "incremental release data"u8.ToArray();
        var updated = PutManifest(fs, updateRoot, "fixture-linux-update", targetFiles);
        string updateStockArtifact = At(fs, native.Root, "update-stock-artifact");
        string updateDeltaArtifact = At(fs, native.Root, "update-delta-artifact");
        var stockUpdate = pipeline.PublishHosted(updateRoot, updated,
            [new ReleaseRecipeSourceTree(commonRoot, common, [new(markerPath, BundleRecipeSourceKind.RawFile)])], updateStockArtifact);
        var deltaUpdate = pipeline.PublishHosted(updateRoot, updated, [new ReleaseRecipeSourceTree(targetRoot, target, [])], updateDeltaArtifact);
        string prior = Digest(target.ToJson());
        string prefix = $"update-{prior.ToLowerInvariant()}-";
        long markerSize = fs.FileInfo.New(At(fs, updateDeltaArtifact, "release.json")).Length;
        var update = pipeline.CreateFeedEntry(updateStockArtifact, stockUpdate, "fixture-linux-update", CHANNEL, "2.0.0.1.201",
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(stock.ToJson(), [])], DateTime.UtcNow,
            prepatchManifest: common.ToJson(), prepatchResources: resources);
        update = update with
        {
            FullSource = update.FullSource! with
            {
                UpdateArtifacts = [new FullSourceUpdateArtifact(prior, deltaUpdate.ArtifactSha256, markerSize,
                    markerSize + deltaUpdate.StoredPackBytes, $"https://fixture.test/build/{prefix}release.json",
                    $"https://fixture-backup.test/build/{prefix}release.json")]
            }
        };
        fixture.SuppliedFeed = feed with { Patches = [update] };
        fixture.Artifact = updateStockArtifact;
        fixture.ResponseOverride = (url, offset, _) =>
        {
            string name = new Uri(url).Segments.Last();
            return name.StartsWith(prefix, StringComparison.Ordinal)
                ? fixture.Response(url, offset, updateDeltaArtifact, name[prefix.Length..])
                : fixture.Response(url, offset);
        };
        fixture.Requests.Clear();
        Assert.That(await consumer.UpdateManifest(), Is.True);
        await Apply(consumer.GetFullSourcePlan(consumer.GetAllVersions().Single())!);
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
            Does.Contain(prefix + "release.json").And.All.StartsWith(prefix));
        AssertTree(fs, fixture.Install, updated);
        AssertNoFullPreparationCopies();

        await fixture.Coordinator().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None);
        AssertTree(fs, fixture.Install, stock);
        foreach (var (path, mode) in modes)
            Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, path)), Is.EqualTo(mode), path);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, "Redux/new.bin")), Is.False);
        if (migrateLegacy)
        {
            Assert.That(fs.File.GetUnixFileMode(redux), Is.EqualTo(retainedMode));
            Assert.That(fs.File.ReadAllText(preference), Is.EqualTo("keep"));
        }
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }
}
