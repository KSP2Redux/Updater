using System.IO.Compression;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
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
    private const string NATIVE_MAC_EXECUTABLE = "KSP2.app/Contents/MacOS/Kerbal Space Program 2";
    private const string INIT_BANK = "KSP2_x64_Data/StreamingAssets/Audio/GeneratedSoundBanks/Windows/Init.bnk";

    private static async Task<Fixture> CreateLinuxPrepatchFixtureAsync(NativeLinuxFixture native, bool runnableMacPlayer = false)
    {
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
            ["Redux/marker.bin"] = marker,
            [NATIVE_MAC_EXECUTABLE] = "native macOS player"u8.ToArray(),
            ["KSP2.app/Contents/Info.plist"] = "<plist><dict><key>CFBundleExecutable</key><string>Kerbal Space Program 2</string></dict></plist>"u8.ToArray(),
            ["KSP2.app/Contents/Resources/Data/Managed/Ksp2Redux.dll"] = "native game"u8.ToArray(),
            ["KSP2.app/Contents/Resources/Data/StreamingAssets/aa/catalog.json"] = "{}"u8.ToArray(),
            ["KSP2.app/Contents/Resources/Data/StreamingAssets/aa/settings.json"] = "{}"u8.ToArray(),
            [INIT_BANK] = "sound bank"u8.ToArray(),
            ["Redux/Addressables/StandaloneOSX/shaders.bundle"] = "mac shaders"u8.ToArray(),
            ["Redux/Addressables/StandaloneWindows64/common.bundle"] = "shared content"u8.ToArray()
        };
        if (runnableMacPlayer)
        {
            foreach (var (path, bytes) in TestHelpers.MacPlayerFiles())
                targetFiles[path] = bytes;
        }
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
        fixture.Os.Setup(service => service.IsWindows()).Returns(OperatingSystem.IsWindows());
        fixture.Os.Setup(service => service.IsLinux()).Returns(OperatingSystem.IsLinux());
        fixture.Os.Setup(service => service.IsMacOS()).Returns(OperatingSystem.IsMacOS());
        fixture.Os.Setup(service => service.IsNativeMacOS()).Returns(OperatingSystem.IsMacOS());
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new TrustedReleaseManifest(fixture.Feed(), "online-https:https://fixture.test/manifest-beta.json"));
        return fixture;
    }

    [Test, Platform("Win")]
    public async Task WindowsPrepatchBudgetIgnoresUnchangedBundlesAndCountsPrivatePatchInputs()
    {
        using var native = new NativeLinuxFixture("-space-estimate");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var descriptor = fixture.Patch.FullSource!;
        var common = ReleaseManifestValidator.GetPrepatchBaseline(descriptor)!;
        long Budget(StockBaselineManifest source, StockBaselineManifest target) =>
            fixture.Preparation.PrepatchWorkingBytes(descriptor, target, [source], "Steam");
        var extra = new StockBaselineFile("StreamingAssets/untouched.bundle", 30L << 30, Digest([0]));
        StockBaselineManifest Expand(StockBaselineManifest original) =>
            new(original.BaselineIdentity, original.Provenance, original.Files.Append(extra), original.Directories);
        long required = Budget(fixture.Stock, common);
        Assert.That(Budget(Expand(fixture.Stock), Expand(common)), Is.EqualTo(required));
        var resized = new StockBaselineManifest("resized", "larger executable",
            fixture.Stock.Files.Select(file => file.Path == Ksp2Install.KSP2_EXE_NAME
                ? file with { Length = file.Length + 1024 } : file), fixture.Stock.Directories);
        Assert.That(Budget(resized, common), Is.EqualTo(required + 1024));
    }

    [TestCase(true), TestCase(false), Platform("Win")]
    public async Task WindowsPrepatchOverlayUsesVerifiedStockAndReleasesDownloads(bool keepBackup)
    {
        using var native = new NativeLinuxFixture("-windows-overlay");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native);
        fixture.Entry.KeepStockBackup = keepBackup;
        var fs = fixture.Fs;
        using var services = (ServiceProvider)Services(fixture);
        var plan = await SelectedPlan(fixture);
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        string downloads = At(fs, cache, "downloads/patches");
        Put(fs, downloads, "unrelated.keep", [1]);
        var messages = new ConcurrentQueue<string>();
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
            message => messages.Enqueue(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(messages, Does.Contain("Checked 1 prepared file. The remaining files can be used directly."));
        if (keepBackup)
            Assert.That(messages, Does.Contain("Checking and publishing the recovery ZIP prepared during reconstruction..."));
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.EqualTo(keepBackup));
        if (keepBackup)
        {
            fs.File.Delete(At(fs, fixture.Install, WEM));
            await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture, repair: true),
                fixture.Install, message => messages.Enqueue(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);
            AssertTree(fs, fixture.Install, fixture.Target);
        }
        Assert.That(fs.Directory.GetFiles(downloads), Is.EqualTo(new[] { At(fs, downloads, "unrelated.keep") }));
        Assert.That(fs.Directory.GetDirectories(cache, "prepatch-*"), Is.Empty);
        Assert.That(fs.Directory.Exists(At(fs, cache, "baselines")) &&
            fs.Directory.EnumerateDirectories(At(fs, cache, "baselines")).Any(), Is.False);
    }

    [TestCase(true), TestCase(false), Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_OtherLibraryLinkDoesNotBlockLaunchOrUpgradeAsync(bool movedGame)
    {
        using var native = new NativeLinuxFixture("-other-library");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        string library = At(fs, native.Root, "External Library");
        string alias = At(fs, native.Root, "linked");
        string other = At(fs, library, "steamapps/common/Other");
        fs.Directory.CreateDirectory(movedGame ? library : other);
        fs.Directory.CreateSymbolicLink(alias, library);
        string original = At(fs, other, Ksp2Install.KSP2_EXE_NAME);
        if (!movedGame) fs.File.WriteAllText(original, "another legacy game");
        string linked = At(fs, alias, "steamapps/common/Other");
        var sibling = new Ksp2InstallEntry { ExePath = At(fs, linked, Ksp2Install.KSP2_EXE_NAME) };
        fixture.Config.Ksp2Installs.Insert(0, sibling);
        using var services = (ServiceProvider)Services(fixture);
        var state = services.GetRequiredService<IInstallationStateService>();
        using (var lease = state.AcquireLaunchLease(fixture.Install))
        {
            Assert.That(lease, Is.Not.Null);
            Assert.Catch<IOException>(() => state.AcquireLaunchLease(fixture.Install));
        }
        var plan = await SelectedPlan(fixture);
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fs, fixture.Install, fixture.Target);
        using (state.AcquireLaunchLease(fixture.Install)) { }
        if (movedGame) Assert.That(fs.Directory.Exists(other), Is.False);
        else Assert.That(fs.File.ReadAllText(original), Is.EqualTo("another legacy game"));
        Assert.That(sibling.ExePath, Is.EqualTo(At(fs, linked, Ksp2Install.KSP2_EXE_NAME)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Coordinator().UpgradeLegacyAsync(sibling.Id,
            () => throw new AssertionException("The linked game must never be uninstalled."),
            () => throw new AssertionException("The link is not a preparation source."),
            _ => { }, CancellationToken.None, linked));

        // A real overlap through the same link must still block launch and writes.
        string redirect = At(fs, library, "same");
        fs.Directory.CreateSymbolicLink(redirect, fixture.Install);
        sibling.ExePath = At(fs, alias, "same/" + Ksp2Install.KSP2_EXE_NAME);
        Assert.Throws<InvalidDataException>(() => state.AcquireLaunchLease(fixture.Install));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Coordinator().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    [TestCase(false), TestCase(true), Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_InstallsRepairsAndRestoresPublishedWindowsRecipeAsync(bool migrateLegacy)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        using var native = new NativeLinuxFixture("-portable-prepatch");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var stock = fixture.Stock;
        var target = fixture.Target;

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
        Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, NATIVE_MAC_EXECUTABLE)),
            Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, "KSP2.app/Contents/Info.plist")),
            Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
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
            fs.File.Delete(At(fs, fixture.Install, INIT_BANK));
            fs.Directory.Delete(audioDirectory);
        }
        await Apply(consumer.GetFullSourcePlan(consumer.GetAllVersions().Single(), repair: true)!);
        AssertTree(fs, fixture.Install, target);
        Assert.That(fs.File.GetUnixFileMode(audioDirectory), Is.EqualTo(sharedMode));
        Assert.That(fs.File.GetUnixFileMode(At(fs, fixture.Install, WEM)), Is.EqualTo(modes[WEM]));
        AssertNoFullPreparationCopies();

        var pipeline = new ReleaseRecipePipeline(fs);
        var descriptor = fixture.Patch.FullSource!;
        var common = ReleaseManifestValidator.GetPrepatchBaseline(descriptor)!;
        const string markerPath = "prepatched.nodelete";
        string commonRoot = At(fs, native.Root, "normalized");
        string targetRoot = At(fs, native.Root, "published");
        var targetFiles = target.Files.ToDictionary(file => file.Path, file => fs.File.ReadAllBytes(At(fs, targetRoot, file.Path)));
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
            prepatchManifest: common.ToJson(), prepatchResources: descriptor.PrepatchResources);
        update = update with
        {
            FullSource = update.FullSource! with
            {
                UpdateArtifacts = [new FullSourceUpdateArtifact(prior, deltaUpdate.ArtifactSha256, markerSize,
                    markerSize + deltaUpdate.StoredPackBytes, $"https://fixture.test/build/{prefix}release.json",
                    $"https://fixture-backup.test/build/{prefix}release.json")]
            }
        };
        fixture.SuppliedFeed = fixture.Feed() with { Patches = [update] };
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

    [TestCase(false), TestCase(true), Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_InterruptedStageMoveRetiresOnlyUnchangedPayloadsAsync(bool changed)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        using var native = new NativeLinuxFixture($"-stage-move-{changed}");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        fixture.Entry.KeepStockBackup = false;
        fs.File.SetUnixFileMode(fixture.Entry.ExePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var (target, stock) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var lease = target.StageLease!;
        string storage = At(fs, native.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        using var cancellation = new CancellationTokenSource();
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name != "stage-create" || !after)
                return;
            Assert.That(fs.Directory.Exists(target.SourceRoot), Is.False);
            if (changed)
            {
                string source = fs.Directory.GetDirectories(storage, "*-source").Single();
                fs.File.WriteAllText(At(fs, source, Ksp2Install.KSP2_EXE_NAME), "changed after move");
            }
            cancellation.Cancel();
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            coordinator.ApplyAsync(fixture.Entry.Id, target with { MayConsumeSource = true }, stock, false,
                _ => { }, cancellation.Token));
        Assert.That(fixture.Coordinator().Reconcile(fixture.Entry.Id)!.Release, Is.Null);
        AssertTree(fs, fixture.Install, fixture.Stock);
        string[] retained = fs.Directory.GetDirectories(storage, "*-source");
        if (changed)
        {
            Assert.That(fs.File.ReadAllText(At(fs, retained.Single(), Ksp2Install.KSP2_EXE_NAME)), Is.EqualTo("changed after move"));
        }
        else
        {
            Assert.That(retained, Is.Empty);
        }
    }

    [TestCase(false, false), TestCase(true, false), TestCase(false, true), Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_InterruptedSourceCopyPreservesReplacementAsync(bool cancel, bool replace)
    {
        using var native = new NativeLinuxFixture($"-stage-copy-{cancel}-{replace}");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        fixture.Entry.KeepStockBackup = false;
        var (target, stock) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var lease = target.StageLease!;
        string storage = At(fs, native.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        using var cancellation = new CancellationTokenSource();
        string? opened = null;
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name != "stage-source-open" || !after)
                return;
            string source = fs.Directory.GetDirectories(storage, "*-source").Single();
            opened = fs.Directory.GetFiles(source, "*", SearchOption.AllDirectories).Single();
            if (replace)
            {
                fs.File.Move(opened, At(fs, native.Root, "original-output"));
                fs.File.WriteAllText(opened, "unrelated file");
            }
            if (!cancel)
                throw new IOException("Interrupted the copy after creating its output.");
            cancellation.Cancel();
        });

        Task CopyAsync() => coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, cancellation.Token);
        Exception? failure = cancel
            ? await Assert.ThrowsAsync<OperationCanceledException>(CopyAsync)
            : await Assert.ThrowsAsync<IOException>(CopyAsync);
        if (replace)
            Assert.That(failure!.Data["PartialSourceCleanupFailure"], Is.TypeOf<InvalidDataException>());
        else
            Assert.That(failure!.Data["PartialSourceCleanupFailure"], Is.Null);
        Assert.That(opened, Is.Not.Null);
        Assert.That(fixture.Coordinator().Reconcile(fixture.Entry.Id)!.Release, Is.Null);
        AssertTree(fs, fixture.Install, fixture.Stock);
        if (replace)
            Assert.That(fs.File.ReadAllText(opened!), Is.EqualTo("unrelated file"));
        else
            Assert.That(fs.Directory.GetDirectories(storage, "*-source"), Is.Empty);
    }

    [TestCase(false, false), TestCase(true, false), TestCase(false, true), Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_RestartRetiresOnlyVerifiedAbandonedBackupsAsync(bool changed, bool interruptedTarget)
    {
        using var native = new NativeLinuxFixture($"-backup-restart-{changed}-{interruptedTarget}");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { }, prepareBackup: true);
        using var lease = target.StageLease!;
        string archive = target.PreparedArchive!.Pin.Path;
        string stages = fs.Path.GetDirectoryName(archive)!;
        string receipt = fs.Directory.GetFiles(stages, "*.stage-v1").Single();
        var restart = new FullSourcePreparationService(fs, fixture.Configuration.Object, fixture.Provider,
            fixture.Downloads, () => fixture.Steam.Object, new ZipFileService(fs), fixture.Space.Object, fixture.Os.Object);
        await restart.SweepAbandonedStagesAsync();
        Assert.That(fs.File.Exists(archive), Is.True);
        AssertTree(fs, target.SourceRoot, fixture.Target);

        // Simulate losing the process after backup verification and before catalog publication.
        lease.Dispose();
        string unfinished = At(fs, target.SourceRoot, WEM);
        if (interruptedTarget)
            fs.File.WriteAllText(unfinished, "unfinished");
        if (changed)
            ChangeStockPayload(fixture, archive);
        else
        {
            using var held = fs.File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
            await restart.SweepAbandonedStagesAsync();
            Assert.That(fs.File.Exists(archive), Is.True);
            Assert.That(fs.File.Exists(receipt), Is.True);
        }
        byte[] before = fs.File.ReadAllBytes(archive);
        await restart.SweepAbandonedStagesAsync();
        Assert.That(fs.Directory.Exists(target.SourceRoot), Is.EqualTo(interruptedTarget));
        Assert.That(fs.File.Exists(archive), Is.EqualTo(changed));
        Assert.That(fs.File.Exists(receipt), Is.EqualTo(changed || interruptedTarget));
        if (interruptedTarget)
            Assert.That(fs.File.ReadAllText(unfinished), Is.EqualTo("unfinished"));
        if (changed)
            Assert.That(fs.File.ReadAllBytes(archive), Is.EqualTo(before));
        AssertTree(fs, fixture.Install, fixture.Stock);
    }

    [TestCase(true), TestCase(false), Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_RepairUsesSelectedArchiveOrNextValidDonorAsync(bool localBackup)
    {
        using var native = new NativeLinuxFixture($"-backup-donor-{localBackup}");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        using var services = (ServiceProvider)Services(fixture);
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        string AddDonor(string name, int index)
        {
            string root = At(fs, native.Root, name);
            fs.Directory.CreateDirectory(root);
            fixture.Config.Ksp2Installs.Insert(index, new Ksp2InstallEntry { ExePath = At(fs, root, Ksp2Install.KSP2_EXE_NAME) });
            return At(fs, root, "uninstall.zip");
        }

        string damaged = AddDonor("damaged", 0);
        fs.File.Copy(BackupPath(fixture), damaged);
        ChangeStockPayload(fixture, damaged);
        byte[] before = fs.File.ReadAllBytes(damaged);
        string malformed = AddDonor("malformed", 1);
        fs.File.Copy(BackupPath(fixture), malformed);
        using (var zip = new ZipArchive(fs.File.Open(malformed, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
        {
            using var manifest = zip.GetEntry(StockBaselineManifest.MANIFEST_PATH)!.Open();
            manifest.SetLength(0);
            manifest.Write("{}"u8);
        }
        string locked = AddDonor("locked", 2);
        fs.File.Copy(BackupPath(fixture), locked);
        using var held = fs.File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        if (!localBackup)
            fs.File.Move(BackupPath(fixture), AddDonor("healthy", 4));
        var restoring = LocalizationService.Default.Message("Install.Preparation.RestoringPrepatchCopy");
        int attempts = 0;
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture, repair: true),
            fixture.Entry.Id, true, null, CancellationToken.None, (_, _) => { }, line =>
            {
                if (line == restoring)
                    ++attempts;
            });
        using var lease = target.StageLease;
        Assert.That(attempts, Is.EqualTo(localBackup ? 1 : 2), "A valid local ZIP should be tried first.");
        AssertTree(fs, target.SourceRoot, fixture.Target);
        Assert.That(fs.File.ReadAllBytes(damaged), Is.EqualTo(before));
    }

    [Test, Platform("Linux,MacOsX")]
    public async Task LinuxPrepatch_UnreadableDonorCannotBlockVerifiedStockFolderAsync()
    {
        using var native = new NativeLinuxFixture("-backup-donor-external");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        fixture.Entry.KeepStockBackup = false;
        fs.File.WriteAllText(At(fs, fixture.Install, WEM), "damaged installed copy");
        string donor = At(fs, native.Root, "damaged");
        fs.Directory.CreateDirectory(donor);
        fixture.Config.Ksp2Installs.Add(new Ksp2InstallEntry { ExePath = At(fs, donor, Ksp2Install.KSP2_EXE_NAME) });
        string archive = At(fs, donor, "uninstall.zip");
        fs.File.WriteAllText(archive, "truncated");
        var descriptor = fixture.Patch.FullSource!;
        var prepatch = ReleaseManifestValidator.GetPrepatchBaseline(descriptor)!;
        using (fs.File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await fixture.Preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, null,
                    CancellationToken.None, installationId: fixture.Entry.Id));
            Assert.That(failure.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        }
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        var (source, _) = await fixture.Preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, null,
            CancellationToken.None, installationId: fixture.Entry.Id);
        Assert.That(source.Root, Is.EqualTo(fixture.StockRoot));
        Assert.That(fs.File.ReadAllText(archive), Is.EqualTo("truncated"));
    }

    private static void ChangeStockPayload(Fixture fixture, string archive)
    {
        using var zip = new ZipArchive(fixture.Fs.File.Open(archive, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update);
        using var stream = zip.GetEntry(WEM)!.Open();
        stream.WriteByte(0);
    }
}
