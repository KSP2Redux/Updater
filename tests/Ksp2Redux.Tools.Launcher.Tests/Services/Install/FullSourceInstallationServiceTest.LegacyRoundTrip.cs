using System.Text;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;
using Testably.Abstractions;
using GameDistribution = Ksp2Redux.Tools.Launcher.Models.Distribution;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    [Test]
    public void InstalledStock_OnlyTheSettingsParentIsSharedWithAnOmniRelease()
    {
        var fixture = Create();
        var service = fixture.Service();
        var stock = fixture.Stock with { SourceRoot = fixture.Install, InstallationId = fixture.Entry.Id };
        const string settings = "Redux/config.json";
        Put(fixture.Fs, fixture.Install, settings, USER_BYTES);

        void Check(string path)
        {
            var manifest = Manifest("next release", new Dictionary<string, string> { [path] = "published" });
            service.PreflightInitialInstall(fixture.Entry.Id, fixture.Install, stock, manifest, CancellationToken.None);
        }

        Check("Redux/managed.bin");
        var error = Assert.Throws<InvalidDataException>(() => Check(settings));
        Assert.That(error!.Message, Does.Contain("'Redux/config.json'"));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, settings)), Is.EqualTo(USER_BYTES));
    }

    /// <summary>
    /// Legacy patching can run before and after a full-source round trip in the same folder.
    /// </summary>
    /// <returns>The verification task.</returns>
    [TestCase(false, ReleaseChannels.STABLE)]
    [TestCase(true, ReleaseChannels.STABLE)]
    [TestCase(false, ReleaseChannels.SNAPSHOT)]
    [TestCase(true, ReleaseChannels.SNAPSHOT)]
    [TestCase(false, ReleaseChannels.SNAPSHOT, true)]
    [TestCase(true, ReleaseChannels.SNAPSHOT, true)]
    [Platform("Win,Linux,MacOsX")]
    public async Task NativeLegacyRoundTrip_InstallsBeforeUpgradeAndAfterStockHandoffAsync(bool removeBackup, string channel,
        bool cancelDowngrade = false)
    {
        var fs = new RealFileSystem();
        string temp = fs.Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal))
            temp = "/private" + temp;
        string root = fs.Path.Combine(temp, $"redux-legacy-roundtrip-{Guid.NewGuid():N}");
        try
        {
            await VerifyLegacyRoundTripAsync(Create(fs, root), removeBackup, channel, cancelDowngrade);
        }
        finally
        {
            if (fs.Directory.Exists(root))
                fs.Directory.Delete(root, true);
        }
    }

    private static async Task VerifyLegacyRoundTripAsync(Fixture fixture, bool removeBackup, string channel, bool cancelDowngrade)
    {
        const string mainAssembly = "KSP2_x64_Data/Managed/Assembly-CSharp.dll";
        const string legacyVersion = "0.2.8.5.103184";
        const string legacyExe = "legacy patched executable";
        const string prepatchMarker = "prepatched.nodelete";
        const string legacyFile = "Redux/legacy-patch.bin";
        const string staleFile = "Redux/leftover.bin";
        const string shippedFile = "Redux/shipped.bin";
        const string shippedContents = "v3 published bytes";
        const string userConfig = "Redux/config.json";
        const string disabled = "disabled_plugins.cfg";
        const string features = "feature_defaults.cfg";
        const string configContents = "{\"userPreference\":true}";
        const string userMod = "mods/user.txt";
        var fs = fixture.Fs;

        string original = fixture.Stock.SourceRoot;
        using (var module = TestHelpers.GenerateMockVersionID(("VERSION_TEXT", "0.2.2.0.32914"),
                   ("DEBUG_INFO", "BUILD_INFO")).module)
        {
            WriteModule(original, module);
        }
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(At(fs, fixture.Install, mainAssembly))!);
        fs.File.Copy(At(fs, original, mainAssembly), At(fs, fixture.Install, mainAssembly));
        byte[] stockModule = fs.File.ReadAllBytes(At(fs, original, mainAssembly));
        var originalStock = fixture.Stock.Stock;
        var files = originalStock.Files.Append(new StockBaselineFile(mainAssembly, stockModule.LongLength, Digest(stockModule)));
        bool steam = channel == ReleaseChannels.SNAPSHOT;
        if (steam)
        {
            const string plugin = "KSP2_x64_Data/Plugins/Steamworks.NET.txt";
            Put(fs, original, plugin, "steam");
            Put(fs, fixture.Install, plugin, "steam");
            files = files.Append(new StockBaselineFile(plugin, 5, Digest("steam"u8.ToArray())));
        }
        // The legacy snapshot stores files. The real Windows storefront contract has no required empty directories.
        var stockContract = new StockBaselineManifest(originalStock.BaselineIdentity, originalStock.Provenance, files);
        stockContract = WithNativeModes(stockContract, original);
        var stock = fixture.Stock with
        {
            Stock = stockContract,
            CurrentOwned = stockContract,
            SourceRoot = fixture.Install,
            InstallationId = fixture.Entry.Id,
        };

        Put(fs, fixture.Target2.SourceRoot, shippedFile, shippedContents);
        var originalTarget = fixture.Target2.Manifest;
        byte[] shippedBytes = Encoding.UTF8.GetBytes(shippedContents);
        var targetManifest = new StockBaselineManifest(originalTarget.BaselineIdentity, originalTarget.Provenance,
            originalTarget.Files.Append(new StockBaselineFile(shippedFile, shippedBytes.LongLength, Digest(shippedBytes))),
            originalTarget.Directories);
        targetManifest = WithNativeModes(targetManifest, fixture.Target2.SourceRoot);
        var v3 = fixture.Target2 with
        {
            Identity = fixture.Target2.Identity with { ManifestSha256 = Digest(targetManifest.ToJson()) },
            Manifest = targetManifest
        };

        string overlay = At(fs, fixture.Root, "legacy-overlay");
        Put(fs, overlay, Ksp2Install.KSP2_EXE_NAME, legacyExe);
        Put(fs, overlay, legacyFile, "v2 patch content");
        using (var module = TestHelpers.GenerateMockVersionID(("VERSION_TEXT", legacyVersion),
                   ("DEBUG_INFO", "test-legacy-release"), ("CHANNEL_NAME", channel)).module)
        {
            WriteModule(overlay, module);
        }
        string overlayPatch = At(fs, fixture.Root, "legacy-overlay.patch");
        string prepatch = At(fs, fixture.Root, "legacy-prepatch");
        Put(fs, prepatch, prepatchMarker, "test prepatch content");
        if (steam)
        {
            Put(fs, prepatch, Ksp2Install.KSP2_EXE_NAME, "normalized prepatch executable");
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(At(fs, prepatch, mainAssembly))!);
            fs.File.Copy(At(fs, original, mainAssembly), At(fs, prepatch, mainAssembly));
        }
        using (Ksp2Patch.FromDiff(fs, overlayPatch, steam ? prepatch : original, overlay)) { }
        string prepatchPath = At(fs, fixture.Root, "legacy-prepatch.patch");
        using (Ksp2Patch.FromDiff(fs, prepatchPath, original, prepatch)) { }
        Put(fs, fixture.Install, userMod, USER_BYTES);
        Put(fs, fixture.Install, staleFile, "stale content in the first legacy snapshot");

        var versionPatch = new ReleasePatch
        {
            Version = legacyVersion,
            Requires = new PatchRequirement(),
            Url = "https://fixture.test/legacy-overlay.patch",
            ChecksumSha256 = Digest(fs.File.ReadAllBytes(overlayPatch)),
            Size = fs.FileInfo.New(overlayPatch).Length,
            ReleasedAt = DateTime.UnixEpoch
        };
        var provider = new Mock<IManifestReleasesFeedProviderService>(MockBehavior.Strict);
        provider.Setup(service => service.GetManifest(It.IsAny<FeedInfo>())).ReturnsAsync(new ReleaseManifest
        {
            Channel = channel, SchemaVersion = 2, GeneratedAt = DateTime.UnixEpoch, Patches = [versionPatch]
        });
        var log = Mock.Of<ILogService>();
        var v2Feed = new ManifestReleasesFeed(provider.Object, log, fixture.Storage, new FeedInfo
        {
            Repository = "https://github.com/fixture/releases", Filename = $"manifest-{channel}.json"
        });
        Assert.That(await v2Feed.UpdateManifest(), Is.True);

        const string updatedSettings = "settings changed in Omni";
        bool downloadOffline = false;
        var downloads = new Mock<IPatchDownloadService>(MockBehavior.Strict);
        downloads.Setup(service => service.EnqueueAll(It.IsAny<IReadOnlyList<PatchDownloadRequest>>(),
                It.IsAny<PatchDownloadSource>(), It.IsAny<int>(), It.IsAny<Action<LogMessage>>(),
                It.IsAny<Action<long, long>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<PatchDownloadRequest> requests, PatchDownloadSource _, int _, Action<LogMessage> _,
                Action<long, long> _, CancellationToken _) => requests.Select(request =>
            {
                Assert.That(request.Patch, Is.EqualTo(versionPatch));
                if (downloadOffline)
                    return Task.FromException<string>(new HttpRequestException("Interrupted snapshot download."));
                string staged = At(fs, fixture.Storage, $"{Guid.NewGuid():N}.patch");
                fs.File.Copy(overlayPatch, staged);
                return Task.FromResult(staged);
            }).ToArray());
        var assembly = new Mock<IAssemblyService>(MockBehavior.Strict);
        string distribution = steam ? "steam" : "portable";
        assembly.Setup(service => service.GetManifestResourceStream($"Ksp2Redux.Tools.Launcher.Prepatches.{distribution}-prepatch.patch"))
            .Returns(() => fs.File.OpenRead(prepatchPath));

        var zip = new ZipFileService(fs);
        var modules = new ModuleDefinitionService();
        var boot = new BootConfigSettingsService(fixture.Configuration, fs, log);
        var coordinator = fixture.Service(bootConfig: boot);
        var state = new InstallationStateService(fs, zip, coordinator);
        // The synthetic installer uses Windows-style stock preparation. A second launcher uses the actual host.
        var launcher = fixture with { Os = new OperatingSystemService() };
        var launchState = new InstallationStateService(fs, zip, launcher.Service());
        List<string> backedUpBefore = [];
        var plans = new InstallPlanService(fs, new CacheService(fs, zip, state), SystemEnvironmentProvider.Instance,
            assembly.Object, modules, zip, fixture.Space, downloads.Object, fixture.Configuration, state,
            fullSource: coordinator, preparation: fixture.Preparation.Object, bootConfig: boot,
            saveBackupService: ObserveBackups(fixture, backedUpBefore));

        const string livePreference = "Redux/Config/nested/player.json";
        Put(fs, fixture.Install, livePreference, "older setting in stock snapshot");
        const string deletedPreference = "Redux/Config/nested/deleted.json";
        Put(fs, fixture.Install, deletedPreference, "removed by player after snapshot");
        Put(fs, fixture.Install, userConfig, "{}");
        Put(fs, fixture.Install, features, "removed.feature");
        InstallPlan legacyPlan = await InstallLegacyAsync();
        // These can be installed after the legacy ZIP was written. Linux has distinct mods and Mods.
        string[] imported =
        [
            "Mods/KSP1/rocket.cfg", "GameData/Mods/KSP1/relay.cfg", "KSP2_x64_Data/Mods/KSP1/lander.cfg",
            "scripts/player/tools.lua", "scripts/spacewarp-console-config.json"
        ];
        foreach (string path in imported)
            Put(fs, fixture.Install, path, USER_BYTES);
        if (steam)
            fs.Directory.Delete(At(fs, fixture.Install, "Redux/Config"), true);
        else
        {
            fs.File.Delete(At(fs, fixture.Install, deletedPreference));
            Put(fs, fixture.Install, livePreference, configContents);
        }
        Put(fs, fixture.Install, userConfig, configContents);
        Put(fs, fixture.Install, disabled, "legacy.plugin");
        fs.File.Delete(At(fs, fixture.Install, features));
        AssertLegacySnapshotText(staleFile, "stale content in the first legacy snapshot");

        var upgrade = new InstallPlan
        {
            FullSourceReleaseId = v3.Identity.ReleaseId,
            FullSourceChannel = v3.Identity.Channel,
            FullSourceVersion = v3.Identity.Version,
            FullSourceManifestSha256 = v3.Identity.ManifestSha256,
        };
        const string preparationInterrupted = "Fixture release could not be downloaded.";
        int preparations = 0;
        fixture.Preparation.Setup(service => service.FetchSelectedPlanAsync(upgrade, fixture.Entry.Id, false, null,
                It.IsAny<CancellationToken>(), It.IsAny<Action<long, long>?>(),
                It.IsAny<Action<Ksp2Redux.Tools.Launcher.Localization.LogMessage>?>()))
            .ReturnsAsync(() =>
            {
                AssertStockBytes();
                Assert.That(fs.File.Exists(At(fs, fixture.Install, deletedPreference)), Is.False);
                if (steam && preparations < 2)
                    Assert.That(fs.Directory.Exists(At(fs, fixture.Install, "Redux/Config")), Is.False);
                else
                    Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, livePreference)), Is.EqualTo(preparations < 2 ? configContents : updatedSettings));
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, userConfig)), Is.EqualTo(configContents));
                if (preparations < 2)
                {
                    Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, disabled)), Is.EqualTo("legacy.plugin"));
                    Assert.That(fs.File.Exists(At(fs, fixture.Install, features)), Is.False);
                }
                else
                {
                    Assert.That(fs.File.Exists(At(fs, fixture.Install, disabled)), Is.False);
                    Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, features)), Is.EqualTo("current.feature"));
                }
                Assert.That(fs.File.Exists(fixture.Archive), Is.False);
                preparations++;
                if (preparations is 1 or 3)
                {
                    Assert.Throws<IOException>(() =>
                    {
                        using var lease = launchState.AcquireLaunchLease(fixture.Install);
                    });
                }
                if (preparations == 1)
                    throw new IOException(preparationInterrupted);
                return (v3, stock);
            });
        var target = v3 with { MayConsumeSource = true };
        fixture.Preparation.Setup(service => service.VerifyTargetAsync(target, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        fixture.Preparation.Setup(service => service.VerifyStockAsync(stock, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        backedUpBefore.Clear();
        var failure = await Assert.ThrowsAsync<IOException>(() => ApplyAsync(upgrade));
        Assert.That(failure!.Message, Is.EqualTo(preparationInterrupted));
        Assert.That(backedUpBefore, Is.EqualTo(new[] { legacyExe }));
        await ApplyAsync(upgrade);
        AssertV3Bytes();
        Assert.That(fs.File.Exists(At(fs, fixture.Install, staleFile)), Is.False);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, userConfig)), Is.EqualTo(configContents));
        Put(fs, fixture.Install, disabled, "omni.plugin");
        Put(fs, fixture.Install, features, "omni.feature");
        await new StockArchive(fs, zip).VerifyAsync(fixture.Archive, stockContract);
        byte[] v3Archive = fs.File.ReadAllBytes(fixture.Archive);

        await Assert.ThrowsAsync<IOException>(() => ApplyAsync(legacyPlan));
        Assert.That(coordinator.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(v3.Identity));
        Assert.That(fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo("full source generation two"));
        Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(v3Archive));

        var fromOmni = v2Feed.GetPatchListToVersion(new GameVersion { VersionNumber = new Version(2, 0, 0, 1), BuildNumber = "200" }, v2Feed.GetAllVersions().Single(), true);
        Put(fs, fixture.Install, livePreference, updatedSettings);
        downloadOffline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => ApplyAsync(fromOmni));
        downloadOffline = false;
        AssertV3Bytes();
        Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(v3Archive));
        Put(fs, fixture.Install, "player-notes.txt", new string('x', 64 * 1024));
        var disk = Mock.Get(fixture.Space);
        string temp = fs.Path.GetTempPath();
        disk.Setup(service => service.GetAvailableFreeSpace(temp)).Returns(512L * 1024 * 1024 + versionPatch.Size + 1);
        await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => ApplyAsync(fromOmni));
        AssertV3Bytes();
        Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(v3Archive));
        if (removeBackup)
        {
            disk.Setup(service => service.GetAvailableFreeSpace(temp)).Returns((long?)null);
            await Assert.ThrowsAsync<IOException>(() => ApplyAsync(fromOmni));
            AssertV3Bytes();
            Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(v3Archive));
        }
        disk.Setup(service => service.GetAvailableFreeSpace(temp)).Returns(long.MaxValue);
        if (removeBackup)
        {
            fs.File.Delete(fixture.Archive);
            var missing = await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(fromOmni));
            Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
            AssertV3Bytes();
            fixture.Entry.StockSourceFolder = original;
        }
        // Store verification restores the executable, but can leave old launcher markers behind.
        Put(fs, fixture.Install, prepatchMarker, "stale marker");
        const string nestedMarker = "Redux/Config/prepatched.nodelete";
        Put(fs, fixture.Install, nestedMarker, USER_BYTES);
        // After the catalog is retired a second launcher must still wait for the old patch.
        int reservedSteps = 0;
        // Stop just before snapshot creation or just after the prepatch has been applied.
        int cancelAfterStep = removeBackup ? 1 : 2;
        using var cancellation = new CancellationTokenSource();
        var messages = new List<string>();
        backedUpBefore.Clear();
        Task Downgrade() => plans.ApplyToFolder(fromOmni, fixture.Install, message => messages.Add(message.English), (_, _) => { }, (step, _) =>
        {
            Assert.Throws<IOException>(() =>
            {
                using var lease = launchState.AcquireLaunchLease(fixture.Install);
            });
            reservedSteps++;
            if (cancelDowngrade && step == cancelAfterStep)
                cancellation.Cancel();
        }, cancellation.Token);
        if (cancelDowngrade)
        {
            Assert.That(async () => await Downgrade(), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(reservedSteps, Is.EqualTo(cancelAfterStep));
            Assert.That(coordinator.HasCatalog(fixture.Install), Is.False);
            Assert.That(fs.File.ReadAllBytes(fixture.Entry.ExePath), Is.EqualTo(fs.File.ReadAllBytes(At(fs, original, Ksp2Install.KSP2_EXE_NAME))));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, livePreference)), Is.EqualTo(updatedSettings));
            if (cancelAfterStep == 2)
                Assert.That(fs.File.Exists(At(fs, fixture.Install, prepatchMarker)), Is.False);
            else
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, prepatchMarker)), Is.EqualTo("stale marker"));
            await InstallLegacyAsync();
            Assert.That(messages, Has.Some.Contains("original game"));
        }
        else
        {
            await Downgrade();
            Assert.That(reservedSteps, Is.EqualTo(fromOmni.Steps.Count));
            Assert.That(backedUpBefore, Is.EqualTo(new[] { "full source generation two" }));
        }
        using (launchState.AcquireLaunchLease(fixture.Install)) { }
        Assert.That(coordinator.HasCatalog(fixture.Install), Is.False);
        Assert.That(new Ksp2Install(fs, modules, fixture.Entry.ExePath).GameVersion?.BuildNumber, Is.EqualTo("103184"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, prepatchMarker)), Is.EqualTo("test prepatch content"));
        Assert.That(fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo(legacyExe));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, shippedFile)), Is.False);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, "added.bin")), Is.False);
        AssertMods();
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, livePreference)), Is.EqualTo(updatedSettings));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, deletedPreference)), Is.False);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, userConfig)), Is.EqualTo(configContents));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, disabled)), Is.EqualTo("omni.plugin"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, features)), Is.EqualTo("omni.feature"));
        AssertLegacySnapshotText(userConfig, configContents);
        AssertLegacySnapshotText(nestedMarker, USER_BYTES);
        using (var snapshot = zip.OpenRead(fixture.Archive))
        {
            Assert.That(snapshot.Entries.Select(entry => entry.FullName.Replace('\\', '/')).Intersect(imported), Is.Empty);
            Assert.That(snapshot.GetEntry(prepatchMarker), Is.Null);
        }
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        if (removeBackup)
        {
            var uninstall = new InstallPlan();
            uninstall.Uninstall();
            await ApplyAsync(uninstall);
            var restored = new Ksp2Install(fs, modules, fixture.Entry.ExePath);
            Assert.That(restored.Distribution, Is.EqualTo(steam ? GameDistribution.Steam : GameDistribution.Portable));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, nestedMarker)), Is.EqualTo(USER_BYTES));
            if (!steam)
            {
                // A portable baseline can itself be prepatched. Preserve its verified marker on uninstall.
                const string marker = "original prepatch marker";
                Put(fs, fixture.Install, prepatchMarker, marker);
                var marked = new StockBaselineManifest(originalStock.BaselineIdentity, originalStock.Provenance,
                    files.Append(new StockBaselineFile(prepatchMarker, marker.Length, Digest(Encoding.UTF8.GetBytes(marker)))));
                marked = WithNativeModes(marked, fixture.Install);
                var normalized = stock with { Stock = marked, CurrentOwned = marked };
                fixture.Preparation.Setup(service => service.VerifyStockAsync(normalized, It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);
                await coordinator.ApplyAsync(fixture.Entry.Id, target, normalized, false, _ => { }, CancellationToken.None);
                await ApplyAsync(fromOmni);
                AssertLegacySnapshotText(prepatchMarker, marker);
                await ApplyAsync(uninstall);
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, prepatchMarker)), Is.EqualTo(marker));
            }
            return;
        }
        string retained = fs.Directory.EnumerateFiles(storage, "*-released-stock.zip").Single();
        Assert.That(fs.File.ReadAllBytes(retained), Is.EqualTo(v3Archive));

        fs.File.Delete(At(fs, fixture.Install, disabled));
        Put(fs, fixture.Install, features, "current.feature");
        await ApplyAsync(upgrade);
        Assert.That(preparations, Is.EqualTo(3));
        AssertV3Bytes();
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, userConfig)), Is.EqualTo(configContents));
        Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(v3Archive));
        Assert.That(fs.File.Exists(retained), Is.False);

        Task ApplyAsync(InstallPlan plan) => plans.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        async Task<InstallPlan> InstallLegacyAsync()
        {
            var current = new Ksp2Install(fs, modules, fixture.Entry.ExePath);
            Assert.That(current.GameVersion?.BuildNumber, Is.EqualTo("32914"));
            InstallPlan plan = v2Feed.GetPatchListToVersion(current.GameVersion!, v2Feed.GetAllVersions().Single());
            await ApplyAsync(plan);
            var installed = new Ksp2Install(fs, modules, fixture.Entry.ExePath);
            Assert.That(installed.GameVersion?.BuildNumber, Is.EqualTo("103184"));
            Assert.That(installed.Distribution, Is.EqualTo(GameDistribution.Redux));
            Assert.That(fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo(legacyExe));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, prepatchMarker)), Is.EqualTo("test prepatch content"));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, legacyFile)), Is.EqualTo("v2 patch content"));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, userMod)), Is.EqualTo(USER_BYTES));
            Assert.That(coordinator.HasCatalog(fixture.Install), Is.False);
            using var legacyArchive = zip.OpenRead(fixture.Archive);
            Assert.That(legacyArchive.GetEntry(Ksp2Install.KSP2_EXE_NAME), Is.Not.Null);
            Assert.That(legacyArchive.GetEntry(StockBaselineManifest.MANIFEST_PATH), Is.Null);
            return plan;
        }

        void AssertMods()
        {
            foreach (string path in imported.Prepend(userMod))
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, path)), Is.EqualTo(USER_BYTES), path);
        }

        void AssertStockBytes()
        {
            foreach (var file in stockContract.Files)
            {
                Assert.That(fs.File.ReadAllBytes(At(fs, fixture.Install, file.Path)),
                    Is.EqualTo(fs.File.ReadAllBytes(At(fs, original, file.Path))), file.Path);
            }
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));
            AssertMods();
            Assert.That(fs.File.Exists(At(fs, fixture.Install, prepatchMarker)), Is.False);
            Assert.That(fs.File.Exists(At(fs, fixture.Install, legacyFile)), Is.False);
            Assert.That(fs.File.Exists(At(fs, fixture.Install, shippedFile)), Is.False);
            Assert.That(fs.File.Exists(At(fs, fixture.Install, "added.bin")), Is.False);
        }

        void AssertV3Bytes()
        {
            Assert.That(coordinator.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(v3.Identity));
            Assert.That(fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo("full source generation two"));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, BUNDLE)), Is.EqualTo("full source streaming generation two"));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, shippedFile)), Is.EqualTo(shippedContents));
            Assert.That(fs.File.Exists(At(fs, fixture.Install, legacyFile)), Is.False);
            AssertMods();
        }

        void AssertLegacySnapshotText(string path, string expected)
        {
            using var legacyArchive = zip.OpenRead(fixture.Archive);
            var entry = legacyArchive.Entries.Single(item => item.FullName.Replace('\\', '/') == path);
            using var reader = new StreamReader(entry.Open());
            Assert.That(reader.ReadToEnd(), Is.EqualTo(expected));
        }

        StockBaselineManifest WithNativeModes(StockBaselineManifest manifest, string root)
        {
            if (OperatingSystem.IsWindows())
                return manifest;
            var files = new List<StockBaselineFile>();
            foreach (var file in manifest.Files)
                files.Add(file with { UnixMode = (int)File.GetUnixFileMode(At(fs, root, file.Path)) });
            var modes = new Dictionary<string, int>();
            foreach (string path in manifest.Directories)
                modes.Add(path, (int)File.GetUnixFileMode(At(fs, root, path)));
            return new StockBaselineManifest(manifest.BaselineIdentity, manifest.Provenance, files, manifest.Directories, modes);
        }

        void WriteModule(string folder, Mono.Cecil.ModuleDefinition module)
        {
            string path = At(fs, folder, mainAssembly);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path)!);
            using var destination = fs.File.Create(path);
            module.Write(destination);
        }
    }
}
