using System.IO.Compression;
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
        using var services = (ServiceProvider)Services(fixture);
        if (migrateLegacy)
        {
            PutLegacyBackup(fixture);
            fs.File.WriteAllText(At(fs, fixture.Install, WEM), "legacy sound bank");
            Mock.Get(services.GetRequiredService<ICacheService>()).Setup(cache => cache.RecursivelyRestoreCache(fixture.Install, false))
                .Callback(() =>
                {
                    Put(fs, fixture.Install, WEM, stockFiles[WEM]);
                    fs.File.Delete(BackupPath(fixture));
                });
        }
        var consumer = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(), fixture.Storage,
            fixture.Config.Feeds.Single());
        Assert.That(await consumer.UpdateManifest(), Is.True);
        var plan = consumer.GetFullSourcePlan(consumer.GetAllVersions().Single())!;
        async Task Apply(InstallPlan selected) => await services.GetRequiredService<IInstallPlanService>()
            .ApplyToFolder(selected, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        await Apply(plan);
        AssertTree(fs, fixture.Install, target);
        foreach (var (path, mode) in modes)
            Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, path)), Is.EqualTo(mode), path);
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.MatchesManifestDigest(plan.FullSourceManifestSha256), Is.True);

        string preparationRoot = At(fs, fixture.Storage, "full-source-preparation-v1");
        string stage = fs.Directory.GetDirectories(At(fs, preparationRoot, "stages")).Single();
        fs.Directory.Delete(At(fs, preparationRoot, "baselines"), recursive: true);
        fs.File.WriteAllText(At(fs, fixture.Install, WEM), "locally damaged sound bank");
        await Apply(consumer.GetFullSourcePlan(consumer.GetAllVersions().Single(), repair: true)!);
        AssertTree(fs, fixture.Install, target);
        Assert.That(fs.Directory.GetDirectories(At(fs, preparationRoot, "stages")), Is.EqualTo(new[] { stage }));

        await fixture.Coordinator().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None);
        AssertTree(fs, fixture.Install, stock);
        foreach (var (path, mode) in modes)
            Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, path)), Is.EqualTo(mode), path);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }
}
