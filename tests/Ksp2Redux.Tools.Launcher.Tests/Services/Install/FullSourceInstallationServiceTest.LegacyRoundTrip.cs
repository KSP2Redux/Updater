using System.IO.Abstractions;
using System.IO.Compression;
using System.Text;
using Ksp2Redux.Tools.BundleConversion;
using Ksp2Redux.Tools.Cli.Infrastructure;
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
    /// A file arriving during release checks must not be cleared without a rollback copy.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Win")]
    public async Task LegacyUpgrade_FileAddedDuringPreflightStopsBeforeUninstallAsync()
    {
        var fixture = NativeFixture();
        var fs = fixture.Fs;
        var coordinator = fixture.Service();
        var zip = new ZipFileService(fs);
        var cache = new CacheService(fs, zip, new InstallationStateService(fs, zip, coordinator));
        cache.RecursivelyCreateCache(fixture.Install);
        const string late = "shared/late-notes.txt";
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.UpgradeLegacyWithMessagesAsync(
            fixture.Entry.Id, () => throw new AssertionException("Unsafe uninstall."),
            () => throw new AssertionException("Unexpected preparation."), _ => { }, CancellationToken.None,
            fixture.Install, _ =>
            {
                Put(fs, fixture.Install, late, USER_BYTES);
                return Task.CompletedTask;
            }));
        Assert.That(error!.Message, Does.Contain("changed").And.Contain("retry"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, late)), Is.EqualTo(USER_BYTES));
        Assert.That(fs.File.Exists(fixture.Archive), Is.True);
        Assert.That(fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*"), Is.Empty);
    }

    /// <summary>
    /// Older archives can restore a known bundle and recreate deleted preferences or mod files.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Win")]
    public async Task LegacyUpgrade_OldArchiveRestoresKnownBundleAndKeepsLiveModsAsync()
    {
        var fixture = NativeFixture(legacyGame: true);
        var fs = fixture.Fs;
        var coordinator = fixture.Service();
        var zip = new ZipFileService(fs);
        var cache = new CacheService(fs, zip, new InstallationStateService(fs, zip, coordinator));
        const string mod = "mods/player.txt";
        const string deleted = "Redux/Config/removed.json";
        const string stale = "Redux/obsolete/settings.txt";
        cache.RecursivelyCreateCache(fixture.Install);
        using (var stream = fs.File.Open(fixture.Archive, FileMode.Open, FileAccess.ReadWrite))
        using (var archive = zip.NewArchive(stream, ZipArchiveMode.Update, false))
        {
            foreach (string path in new[] { BUNDLE, mod, deleted, stale })
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write("archived");
            }
        }
        Put(fs, fixture.Install, BUNDLE, "converted");
        Put(fs, fixture.Install, mod, USER_BYTES);
        byte[] archiveBytes = fs.File.ReadAllBytes(fixture.Archive);

        var error = await Assert.ThrowsAsync<IOException>(() => coordinator.UpgradeLegacyAsync(fixture.Entry.Id, () =>
        {
            cache.RecursivelyRestoreCache(fixture.Install, keepConfig: true);
            return Task.CompletedTask;
        }, () =>
        {
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, BUNDLE)), Is.EqualTo("archived"));
            Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, mod)), Is.EqualTo(USER_BYTES));
            Assert.That(fs.File.Exists(At(fs, fixture.Install, deleted)), Is.False);
            Assert.That(fs.File.Exists(At(fs, fixture.Install, stale)), Is.False);
            throw new IOException("Stop after successful restore.");
        }, _ => { }, CancellationToken.None, fixture.Install));

        Assert.That(error!.Message, Is.EqualTo("Stop after successful restore."));
        Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(archiveBytes));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, BUNDLE)), Is.EqualTo("converted"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, mod)), Is.EqualTo(USER_BYTES));
    }

    /// <summary>
    /// A committed upgrade keeps unmatched bytes beside the game, including changes at a reused path.
    /// </summary>
    /// <param name="changed">True if player files differ from the old ZIP and new release.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false), TestCase(true), Platform("Win")]
    public async Task LegacyUpgrade_RetiresOnlyGameFilesAndDuplicateBytesAsync(bool changed)
    {
        var fixture = NativeFixture(legacyGame: true);
        var fs = fixture.Fs;
        var coordinator = fixture.Service();
        var zip = new ZipFileService(fs);
        var cache = new CacheService(fs, zip, new InstallationStateService(fs, zip, coordinator));
        const string bundle = "stock.bundle";
        const string source = BundleConversionLayout.BUNDLE_ROOT + "/" + bundle;
        const string claimed = "added.bin";
        const string nested = "Redux/BundleConversion/StandaloneWindows64/player.bundle";
        Put(fs, fixture.Install, source, "stock");
        Put(fs, fixture.Install, "empty/unchanged.txt", USER_BYTES);
        var original = fixture.Stock.Stock;
        var contract = new StockBaselineManifest(original.BaselineIdentity, original.Provenance,
            original.Files.Append(new StockBaselineFile(source, 5, Digest("stock"u8.ToArray()))), original.Directories);
        var stock = fixture.Stock with
        {
            Stock = contract, CurrentOwned = contract, SourceRoot = fixture.Install, InstallationId = fixture.Entry.Id
        };
        fixture.Preparation.Setup(service => service.VerifyStockAsync(stock, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        cache.RecursivelyCreateCache(fixture.Install);
        Put(fs, fixture.Install, Ksp2Install.KSP2_EXE_NAME, "legacy executable");
        // Copying a read-only executable must not strand the game and ZIP during cleanup.
        fs.File.SetAttributes(fixture.Entry.ExePath, FileAttributes.ReadOnly);
        Put(fs, fixture.Install, Ksp2Install.PrepatchMarker, "legacy marker");
        Put(fs, fixture.Install, BundleConversionLayout.RelativeOutput(bundle), "converted");
        Put(fs, fixture.Install, BundleConversionLayout.RelativeOverlay(bundle), "overlay");
        Put(fs, fixture.Install, claimed, changed ? USER_BYTES : fs.File.ReadAllText(At(fs, fixture.Target2.SourceRoot, claimed)));
        if (changed)
        {
            Put(fs, fixture.Install, UNKNOWN, "changed since backup");
            Put(fs, fixture.Install, nested, USER_BYTES);
        }

        var messages = new List<string>();
        await coordinator.UpgradeLegacyAsync(fixture.Entry.Id, () =>
        {
            cache.RecursivelyRestoreCache(fixture.Install, keepConfig: true);
            return Task.CompletedTask;
        }, () => Task.FromResult<(FullSourcePreparedTarget, FullSourceStockPreparation?)>((fixture.Target2, stock)),
            messages.Add, CancellationToken.None, fixture.Install);

        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, claimed)), Is.EqualTo("generation two addition"));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, UNKNOWN)), Is.EqualTo(USER_BYTES));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, nested)), Is.False);
        Assert.That(fs.Directory.GetDirectories(fixture.Root, ".redux-rollback-*"), Is.Empty);
        string[] preserved = fs.Directory.GetDirectories(fixture.Root, "Redux-preserved-*");
        foreach (string folder in preserved)
        {
            string path = At(fs, folder, Ksp2Install.KSP2_EXE_NAME);
            if (fs.File.Exists(path))
                fs.File.SetAttributes(path, FileAttributes.Normal);
        }
        if (!changed)
        {
            Assert.That(preserved, Is.Empty);
            return;
        }
        string saved = preserved.Single();
        Assert.That(messages, Has.Some.Contains(saved));
        Assert.That(fs.Directory.GetFiles(saved, "*", SearchOption.AllDirectories),
            Is.EquivalentTo(new[] { At(fs, saved, UNKNOWN), At(fs, saved, claimed), At(fs, saved, nested) }));
        Assert.That(fs.File.ReadAllText(At(fs, saved, UNKNOWN)), Is.EqualTo("changed since backup"));
        Assert.That(fs.File.ReadAllText(At(fs, saved, claimed)), Is.EqualTo(USER_BYTES));
        Assert.That(fs.File.ReadAllText(At(fs, saved, nested)), Is.EqualTo(USER_BYTES));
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

    // A real prefix links a drive to the whole disk and leaves some profile links dangling.
    private static void AddWinePrefix(IFileSystem fs, string install, string outside)
    {
        Put(fs, install, "pfx/system.reg", USER_BYTES);
        fs.Directory.CreateDirectory(At(fs, install, "pfx/dosdevices"));
        fs.Directory.CreateDirectory(At(fs, install, "pfx/drive_c/users/player"));
        fs.Directory.CreateSymbolicLink(At(fs, install, "pfx/dosdevices/disk"), outside);
        fs.File.CreateSymbolicLink(At(fs, install, "pfx/drive_c/users/player/Application Data"), At(fs, outside, "missing"));
    }

    private static void AssertWinePrefix(IFileSystem fs, string install, string outside)
    {
        Assert.That(fs.File.ReadAllText(At(fs, install, "pfx/system.reg")), Is.EqualTo(USER_BYTES));
        Assert.That(fs.DirectoryInfo.New(At(fs, install, "pfx/dosdevices/disk")).LinkTarget, Is.EqualTo(outside));
        Assert.That(fs.FileInfo.New(At(fs, install, "pfx/drive_c/users/player/Application Data")).LinkTarget,
            Is.EqualTo(At(fs, outside, "missing")));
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
        AddWinePrefix(fs, fixture.Install, fixture.Root);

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
        int requestedPatches = 0;
        var downloads = new Mock<IPatchDownloadService>(MockBehavior.Strict);
        downloads.Setup(service => service.EnqueueAll(It.IsAny<IReadOnlyList<PatchDownloadRequest>>(),
                It.IsAny<PatchDownloadSource>(), It.IsAny<int>(), It.IsAny<Action<LogMessage>>(),
                It.IsAny<Action<long, long>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<PatchDownloadRequest> requests, PatchDownloadSource _, int _, Action<LogMessage> _,
                Action<long, long> _, CancellationToken _) => requests.Select(request =>
            {
                Assert.That(request.Patch, Is.EqualTo(versionPatch));
                requestedPatches++;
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
        const string notes = "player-notes.txt";
        const string blueprint = "KSP2_x64_Data/Player/blueprint.bin";
        Put(fs, fixture.Install, notes, USER_BYTES);
        Put(fs, fixture.Install, blueprint, USER_BYTES);
        // These can be installed after the legacy ZIP was written. Linux has distinct mods and Mods.
        string[] imported =
        [
            "Mods/KSP1/rocket.cfg", "GameData/Mods/KSP1/relay.cfg", "KSP2_x64_Data/Mods/KSP1/lander.cfg",
            "scripts/player/tools.lua", "scripts/spacewarp-console-config.json",
            "BepInEx/plugins/player.dll", "BepInEx/config/player.cfg"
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
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, notes)), Is.EqualTo(USER_BYTES));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, blueprint)), Is.EqualTo(USER_BYTES));
        AssertWinePrefix(fs, fixture.Install, fixture.Root);
        var upgradeMessages = new List<string>();
        await plans.ApplyToFolder(upgrade, fixture.Install, message => upgradeMessages.Add(message.English),
            (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertV3Bytes();
        string recovered = fs.Directory.GetDirectories(fixture.Root, "Redux-preserved-*").Single();
        Assert.That(upgradeMessages, Has.Some.Contains(recovered));
        Assert.That(fs.File.ReadAllText(At(fs, recovered, notes)), Is.EqualTo(USER_BYTES));
        Assert.That(fs.File.ReadAllText(At(fs, recovered, blueprint)), Is.EqualTo(USER_BYTES));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, notes)), Is.False);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, blueprint)), Is.False);
        Assert.That(fs.File.Exists(At(fs, recovered, "uninstall.zip")), Is.False);
        Assert.That(fs.File.Exists(At(fs, recovered, BUNDLE)), Is.False);
        Assert.That(fs.File.Exists(At(fs, recovered, mainAssembly)), Is.False);
        Assert.That(fs.File.Exists(At(fs, recovered, userConfig)), Is.False);
        Assert.That(fs.File.Exists(At(fs, recovered, userMod)), Is.False);
        Assert.That(fs.Directory.Exists(At(fs, recovered, "pfx")), Is.False);
        AssertWinePrefix(fs, fixture.Install, fixture.Root);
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
        Assert.That(coordinator.DescribeStockBackup(fixture.Entry.Id), Does.Contain("last checksum matched"));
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
            int before = requestedPatches;
            byte[] damaged = v3Archive.ToArray();
            damaged[damaged.Length / 2] ^= 1;
            fs.File.WriteAllBytes(fixture.Archive, damaged);
            var corrupt = await Assert.ThrowsAsync<IOException>(() => ApplyAsync(fromOmni));
            Assert.That(FullSourceInstallationService.HasRecoveryGuidance(corrupt!), Is.True);
            Assert.That(InstallWorkflow.RecoveryMessage(corrupt!), Does.Contain("uninstall.zip").And.Contain("outside the game folder"));
            Assert.That(requestedPatches, Is.EqualTo(before), "A damaged backup must stop the download.");
            Assert.That(coordinator.DescribeStockBackup(fixture.Entry.Id), Does.Contain("last checksum failed"),
                "A same-size corruption found during the attempted rollback must be reported.");
            AssertV3Bytes();
            fs.File.Delete(fixture.Archive);
            var missing = await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(fromOmni));
            Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
            Assert.That(requestedPatches, Is.EqualTo(before), "Ask for the original game before downloading patches.");
            fixture.Entry.StockSourceFolder = fs.Path.Combine(fixture.Root, "wrong-original");
            fs.Directory.CreateDirectory(fixture.Entry.StockSourceFolder);
            var wrong = await Assert.ThrowsAsync<InvalidDataException>(() => ApplyAsync(fromOmni));
            Assert.That(wrong!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
            Assert.That(requestedPatches, Is.EqualTo(before), "Reject an unusable folder before downloading patches.");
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
            AssertWinePrefix(fs, fixture.Install, fixture.Root);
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
