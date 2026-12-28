using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    private const string REMOVED_FILE = "KSP2_x64_Data/Plugins/removed.bin";
    private const string NEW_FILE = "Redux/added.bin";

    private static async Task<StockBaselineManifest> SelectFallbackUpdateAsync(Fixture fixture, IInstallPlanService service)
    {
        fixture.Entry.KeepStockBackup = false;
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        // Only the stock recipe is published. The update changes one file, adds one and drops one.
        var fs = fixture.Fs;
        string root = At(fs, fixture.Root, "next-target");
        var files = fixture.Target.Files.Where(file => file.Path != REMOVED_FILE).ToDictionary(file => file.Path,
            file => fs.File.ReadAllBytes(At(fs, fixture.Install, file.Path)), StringComparer.Ordinal);
        files[WEM][0] ^= 1;
        files.Add(NEW_FILE, "new release payload"u8.ToArray());
        var target = PutManifest(fs, root, "next-release", files);
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        fixture.Artifact = At(fs, fixture.Root, "next-artifact");
        var source = new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, Array.Empty<ReleaseRecipeSource>());
        var publication = pipeline.PublishHosted(root, target, new[] { source }, fixture.Artifact);
        fixture.Patch = pipeline.CreateFeedEntry(fixture.Artifact, publication, target.BaselineIdentity, CHANNEL, "2.0.0.1.201",
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            new List<FullSourceBaselineDefinition> { new(fixture.Stock.ToJson(), new()) }, DateTime.UtcNow);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        fixture.Requests.Clear();
        return target;
    }

    /// <summary>
    /// Reject a damaged installed release before fetching stock recipe packs.
    /// </summary>
    /// <param name="path">The managed file or directory to change or remove.</param>
    /// <returns>The verification task.</returns>
    [TestCase(SHARED)]
    [TestCase(REMOVED_FILE)]
    [TestCase(WEM)]
    [TestCase("empty")]
    public async Task FallbackUpdate_OffersRepairBeforeDownloadingPacksForDamagedGeneration(string path)
    {
        var fixture = Create(targetAdditions: new[] { REMOVED_FILE });
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var target = await SelectFallbackUpdateAsync(fixture, service);
        var fs = fixture.Fs;
        string live = At(fs, fixture.Install, path);
        if (path == REMOVED_FILE)
        {
            fs.File.Delete(live);
        }
        else if (path == "empty")
        {
            fs.Directory.Delete(live);
        }
        else
        {
            byte[] bytes = fs.File.ReadAllBytes(live);
            bytes[0] ^= 1;
            if (path == WEM)
                Assert.That(Digest(bytes), Is.EqualTo(target.Files.Single(file => file.Path == path).Sha256));
            fs.File.WriteAllBytes(live, bytes);
        }

        var plan = await SelectedPlan(fixture);
        var failure = await Assert.CatchAsync(() => service.ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
            Is.EqualTo(new[] { "release.json" }));
        Assert.That(FullSourceInstallationService.IsManagedFileMismatch(failure!), Is.True);
        Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(path).And.Contain("Repair the installation before updating."));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, NEW_FILE)), Is.False);
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.ReleaseId, Is.EqualTo(RELEASE_ID));
    }

    /// <summary>
    /// Stage only additions and replacements after a single read of each previous owned file.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task FallbackUpdate_VerifiesOwnedFilesOnceAndRetainsMatchingUnownedFile()
    {
        var fixture = Create(targetAdditions: new[] { REMOVED_FILE });
        fixture.Entry.FullSourceRetainedUnownedFiles.Add(SHARED);
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var target = await SelectFallbackUpdateAsync(fixture, service);
        var fs = fixture.Fs;
        var streams = ((MockFileSystem)fs).Statistics.FileStream;
        int Reads(string path) => streams[At(fs, fixture.Install, path)].Methods.Count(call => call.Name is "Read" or "ReadAsync");
        var before = new[] { Ksp2Install.KSP2_EXE_NAME, WEM, REMOVED_FILE }.ToDictionary(path => path, Reads);
        bool inspected = false;
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install, message =>
        {
            if (message.English != "Verifying and applying the prepared release...")
                return;
            foreach (var (path, reads) in before)
            {
                Assert.That(Reads(path) - reads, Is.EqualTo(2), $"Expected one read to EOF for {path}.");
            }
            string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
            string stage = fs.Directory.EnumerateDirectories(stages).Single();
            Assert.That(fs.Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories),
                Is.EquivalentTo(new[] { At(fs, stage, WEM), At(fs, stage, NEW_FILE) }));
            inspected = true;
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        Assert.That(inspected, Is.True);
        AssertTree(fs, fixture.Install, target);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, REMOVED_FILE)), Is.False);
    }

    /// <summary>
    /// A rolled-back first install has a stock contract but no published release to repair.
    /// </summary>
    /// <param name="damaged">True to remove a file and offer an intact stock donor.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FallbackUpdate_VerifiesStockOnceAfterFirstInstallRollback(bool damaged)
    {
        var fixture = Create();
        var plan = await SelectedPlan(fixture);
        var (initial, stock) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id,
            false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using (initial.StageLease)
        {
            var interrupted = fixture.Coordinator((operation, after) =>
            {
                if (operation == "operation-ready:publish" && after)
                    throw new IOException("Interrupted before entering the engine.");
            });
            await Assert.ThrowsAsync<IOException>(() => interrupted.ApplyAsync(fixture.Entry.Id, initial,
                stock, false, _ => { }, CancellationToken.None));
        }
        var status = fixture.Coordinator().Reconcile(fixture.Entry.Id)!;
        Assert.That(status.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(status.Release, Is.Null);
        fixture.Requests.Clear();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        if (!damaged)
        {
            var streams = ((MockFileSystem)fixture.Fs).Statistics.FileStream;
            string path = At(fixture.Fs, fixture.Install, SHARED);
            int Reads() => streams[path].Methods.Count(call => call.Name is "Read" or "ReadAsync");
            int before = Reads();
            int beforePacks = 0;
            fixture.ResponseOverride = (url, offset, _) =>
            {
                if (url.EndsWith(".bin", StringComparison.Ordinal))
                    beforePacks = Reads() - before;
                return fixture.Response(url, offset);
            };
            await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            Assert.That(beforePacks, Is.EqualTo(2), "The verified live stock file should only be read to EOF once.");
            AssertTree(fixture.Fs, fixture.Install, fixture.Target);
            return;
        }

        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, WEM));
        var failure = await Assert.CatchAsync(() => service.ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
            Is.EqualTo(new[] { "release.json" }));
        Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(WEM).And.Contain("Verify the original game"));
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id), Is.Null);
    }

    /// <summary>
    /// Check the Linux installation independently of a valid stock donor, keeping a full stage for repair.
    /// </summary>
    /// <param name="damaged">True to remove an installed file.</param>
    /// <param name="repair">True to prepare an explicit repair.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task FallbackUpdate_LinuxVerifiesCurrentBeforePreparingTheCompleteTarget(bool damaged, bool repair)
    {
        var fixture = HistoricalStageFixture(SimulationMode.Linux);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        CopyTree(fixture.Fs, At(fixture.Fs, fixture.Root, "frozen-target"), fixture.Install, fixture.Target);
        const int fileMode = (int)(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        const int directoryMode = fileMode | (int)UnixFileMode.UserExecute;
        var current = new StockBaselineManifest(RELEASE_ID, fixture.Target.Provenance,
            fixture.Target.Files.Select(file => file with { UnixMode = fileMode }), fixture.Target.Directories,
            fixture.Target.Directories.ToDictionary(path => path, _ => directoryMode, StringComparer.Ordinal));
        var previous = new FullSourceReleaseIdentity(RELEASE_ID, CHANNEL, VERSION, Digest(current.ToJson()), AUTHORITY)
        {
            PublishedManifestSha256 = Digest(fixture.Target.ToJson())
        };
        if (damaged)
            fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, WEM));
        var plan = await SelectedPlan(fixture, repair);
        Task<(FullSourcePreparedTarget Target, FullSourceStockPreparation? Stock)> PrepareAsync() =>
            fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id, true, previous, CancellationToken.None,
                (_, _) => { }, _ => { }, preflightUpdate: _ => new ManagedInstallBudget(fixture.Entry.Id, current, Repair: repair));
        if (damaged && !repair)
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => PrepareAsync());
            Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
                Is.EqualTo(new[] { "release.json" }));
            Assert.That(FullSourceInstallationService.IsManagedFileMismatch(failure!), Is.True);
            Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(WEM).And.Contain("Repair"));
            return;
        }
        var (target, _) = await PrepareAsync();
        using var lease = target.StageLease;
        Assert.That(target.TargetRetention, Is.Null);
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
    }

    private static StockBaselineManifest PublishLinuxBundleUpdate(Fixture fixture)
    {
        var fs = fixture.Fs;
        string root = At(fs, fixture.Root, "next-target");
        var files = fixture.Target.Files.ToDictionary(file => file.Path, file => fs.File.ReadAllBytes(At(fs, fixture.Install, file.Path)));
        files[BUNDLE][1] ^= 1;
        var target = PutManifest(fs, root, "next-release", files);
        var descriptor = fixture.Patch.FullSource!;
        var common = ReleaseManifestValidator.GetPrepatchBaseline(descriptor)!;
        var original = new ReleaseRecipeSourceTree(At(fs, fixture.Root, "normalized"), common,
            [new ReleaseRecipeSource(BUNDLE, BundleRecipeSourceKind.RawFile)]);
        var pipeline = new ReleaseRecipePipeline(fs);
        fixture.Artifact = At(fs, fixture.Root, "next-artifact");
        var publication = pipeline.PublishHosted(root, target, [original], fixture.Artifact);
        fixture.Patch = pipeline.CreateFeedEntry(fixture.Artifact, publication, target.BaselineIdentity, CHANNEL, "2.0.0.1.201",
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow,
            prepatchManifest: common.ToJson(), prepatchResources: descriptor.PrepatchResources);
        fixture.SuppliedFeed = fixture.Feed() with { Patches = [fixture.Patch] };
        return target;
    }

    /// <summary>
    /// Stage one Linux bundle with only the portable prepatch marker in the private overlay.
    /// </summary>
    /// <param name="repair">True to reconstruct a missing installed bundle.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false), TestCase(true), Platform("Linux")]
    public async Task FallbackUpdate_LinuxUsesSelectedDonorWithoutCopyingStock(bool repair)
    {
        using var native = new NativeLinuxFixture($"-external-donor-{repair}");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native, liveBundle: true);
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        string donor = At(fs, fixture.StockRoot, BUNDLE);
        string live = At(fs, fixture.Install, BUNDLE);
        int mode = StockArchive.ReadUnixPermissions(fs, live)!.Value;
        StockArchive.ApplyUnixPermissions(fs, donor, (int)UnixFileMode.UserRead);
        var target = repair ? fixture.Target : PublishLinuxBundleUpdate(fixture);
        if (repair)
            fs.File.Delete(live);
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        bool inspected = false;
        bool staged = false;
        await service.ApplyToFolder(await SelectedPlan(fixture, repair), fixture.Install, message =>
        {
            if (message == LocalizationService.Default.Message("Install.Progress.StagedGameFilesVerified"))
            {
                string stage = fs.Directory.GetDirectories(At(fs, cache, "stages")).Single();
                Assert.That(fs.Directory.GetFiles(stage, "*", SearchOption.AllDirectories),
                    Is.EqualTo(new[] { At(fs, stage, BUNDLE) }));
                staged = true;
            }
            if (message != LocalizationService.Default.Message("Install.Preparation.ReleasePacks"))
                return;
            Assert.That(fs.Directory.GetFiles(cache, fs.Path.GetFileName(BUNDLE), SearchOption.AllDirectories), Is.Empty);
            string overlay = fs.Directory.GetDirectories(cache, "prepatch-*").Single();
            Assert.That(fs.Directory.GetFiles(overlay, "*", SearchOption.AllDirectories),
                Is.EqualTo(new[] { At(fs, overlay, Ksp2Install.PrepatchMarker) }));
            inspected = true;
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(inspected, Is.True);
        Assert.That(staged, Is.True);
        Assert.That(fs.Directory.GetDirectories(cache, "prepatch-*"), Is.Empty);
        Assert.That(fs.File.Exists(At(fs, fixture.StockRoot, Ksp2Install.PrepatchMarker)), Is.False);
        Assert.That(StockArchive.ReadUnixPermissions(fs, donor), Is.EqualTo((int)UnixFileMode.UserRead));
        Assert.That(StockArchive.ReadUnixPermissions(fs, live), Is.EqualTo(mode));
        AssertTree(fs, fixture.StockRoot, fixture.Stock);
        AssertTree(fs, fixture.Install, target);
    }

    /// <summary>
    /// A stock donor proves the inputs but cannot authorize replacing a newer installed generation.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Linux")]
    public async Task FallbackUpdate_RejectsStaleDonorStageAfterAnotherInstallCommits()
    {
        using var native = new NativeLinuxFixture("-stale-donor-stage");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native, liveBundle: true);
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        var original = fixture.Patch;
        string originalArtifact = fixture.Artifact;
        PublishLinuxBundleUpdate(fixture);
        var plan = await SelectedPlan(fixture);
        var coordinator = fixture.Coordinator();
        var id = fixture.Entry.Id;
        var previous = coordinator.GetPublishedIdentity(id)!;
        var (pending, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, id, true, previous,
            CancellationToken.None, (_, _) => { }, _ => { },
            preflightUpdate: manifest => coordinator.PreflightManagedInstall(id, fixture.Install, previous,
                manifest, false, CancellationToken.None), applyImmediately: true);
        try
        {
            // Another selection can change the release while keeping identical files and permissions.
            // A digest-only retention check would let the pending update overwrite that selection.
            var pendingFeed = fixture.SuppliedFeed!;
            string pendingArtifact = fixture.Artifact;
            var otherRelease = original with { FullSource = original.FullSource! with { ReleaseId = "reissued-release" } };
            fixture.SuppliedFeed = pendingFeed with { Patches = [otherRelease] };
            fixture.Artifact = originalArtifact;
            await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
                _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            fixture.SuppliedFeed = pendingFeed;
            fixture.Artifact = pendingArtifact;
            var published = coordinator.GetPublishedIdentity(id);
            Assert.That(published!.ReleaseId, Is.EqualTo("reissued-release"));
            Assert.That(published.ManifestSha256, Is.EqualTo(previous.ManifestSha256));
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.ApplyAsync(id,
                pending with { MayConsumeSource = true }, null, false, _ => { }, CancellationToken.None));
            Assert.That(failure!.Message, Does.StartWith("The installed generation changed after update preparation."));
            Assert.That(coordinator.GetPublishedIdentity(id), Is.EqualTo(published));
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, pending.SourceRoot, BUNDLE)), Is.True);
            AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        }
        finally
        {
            await fixture.Preparation.ReleaseStageAsync(pending);
        }
    }

    /// <summary>
    /// Repair a literal without requesting a stock donor and detect a late edit before publication.
    /// </summary>
    /// <param name="scenario">The initial or late change to the installation.</param>
    /// <returns>The verification task.</returns>
    [TestCase("bytes"), TestCase("permissions"), TestCase("healthy"), TestCase("late"), Platform("Linux")]
    public async Task FallbackUpdate_LinuxRepairOfLiteralFileNeedsNoDonor(string scenario)
    {
        using var native = new NativeLinuxFixture($"-literal-{scenario}");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native, liveBundle: true, obsoleteFiles: 1);
        fixture.Entry.KeepStockBackup = false;
        var fs = fixture.Fs;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Requests.Clear();
        string file = At(fs, fixture.Install, WEM);
        int mode = StockArchive.ReadUnixPermissions(fs, file)!.Value;
        if (scenario == "permissions")
            StockArchive.ApplyUnixPermissions(fs, file, mode ^ (int)UnixFileMode.UserExecute);
        else if (scenario != "healthy")
            fs.File.Delete(file);
        string unchanged = At(fs, fixture.Install, BUNDLE);
        byte[] original = fs.File.ReadAllBytes(unchanged);
        byte[] changed = original.ToArray();
        changed[^1] ^= 1;
        var plan = await SelectedPlan(fixture, repair: true);
        bool inspected = false;
        Task RepairAsync() => service.ApplyToFolder(plan, fixture.Install, message =>
        {
            if (message != LocalizationService.Default.Message("Install.Progress.StagedGameFilesVerified"))
                return;
            string stage = fs.Directory.GetDirectories(At(fs, fixture.Storage, "full-source-preparation-v1/stages")).Single();
            Assert.That(fs.Directory.GetFiles(stage, "*", SearchOption.AllDirectories),
                Is.EqualTo(scenario == "healthy" ? Array.Empty<string>() : new[] { At(fs, stage, WEM) }));
            if (scenario == "late" && !inspected)
                fs.File.WriteAllBytes(unchanged, changed);
            inspected = true;
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        if (scenario == "late")
        {
            await Assert.ThrowsAsync<InvalidDataException>(RepairAsync);
            Assert.That(fs.File.ReadAllBytes(unchanged), Is.EqualTo(changed));
            Assert.That(fs.File.Exists(file), Is.False);
            fs.File.WriteAllBytes(unchanged, original);
        }
        await RepairAsync();
        Assert.That(inspected, Is.True);
        Assert.That(fixture.Requests.Any(request => request.Url.EndsWith(".bin", StringComparison.Ordinal)), Is.EqualTo(scenario != "healthy"));
        Assert.That(StockArchive.ReadUnixPermissions(fs, file), Is.EqualTo(mode));
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// Reject an incomplete donor before downloads and recheck separate recipe inputs on both sides of reconstruction.
    /// </summary>
    /// <param name="change">The point at which a file is damaged.</param>
    /// <returns>The verification task.</returns>
    [TestCase("unused"), TestCase("before"), TestCase("after"), TestCase("stage"), Platform("Linux")]
    public async Task FallbackUpdate_LinuxRejectsDamagedDonorOrStage(string change)
    {
        using var native = new NativeLinuxFixture($"-external-change-{change}");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native, liveBundle: true);
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        PublishLinuxBundleUpdate(fixture);
        plan = await SelectedPlan(fixture);
        fixture.Requests.Clear();
        string donor = At(fs, fixture.StockRoot, change == "unused" ? WEM : BUNDLE);
        byte[] changed = fs.File.ReadAllBytes(donor);
        changed[^1] ^= 1;
        if (change == "unused")
            fs.File.WriteAllBytes(donor, changed);
        bool building = false;
        bool verified = false;
        var loc = LocalizationService.Default;
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyToFolder(plan, fixture.Install, message =>
        {
            if (change == "before" && message == loc.Message("Install.Preparation.ReleasePacks") ||
                change == "after" && message == loc.Message("Install.Progress.ReconstructionComplete"))
                fs.File.WriteAllBytes(donor, changed);
            if (change == "stage" && message == loc.Message("Install.Progress.NewGameFilesBuilt"))
            {
                string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
                fs.File.WriteAllBytes(At(fs, fs.Directory.GetDirectories(stages).Single(), BUNDLE), changed);
            }
            building |= message == loc.Message("Install.Progress.SourceFilesVerified");
            verified |= message == loc.Message("Install.Progress.StagedGameFilesVerified");
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        if (change == "unused")
        {
            Assert.That(failure.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
            Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
                Is.EqualTo(new[] { "release.json" }));
        }
        if (change == "stage")
            AssertTree(fs, fixture.StockRoot, fixture.Stock);
        else
            Assert.That(fs.File.ReadAllBytes(donor), Is.EqualTo(changed));
        Assert.That(building, Is.EqualTo(change is "after" or "stage"));
        Assert.That(verified, Is.False);
        Assert.That(fs.File.Exists(At(fs, fixture.StockRoot, Ksp2Install.PrepatchMarker)), Is.False);
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// Detect permission changes even when all installed bytes match the published release.
    /// </summary>
    /// <param name="path">A managed file or directory whose permission bits change.</param>
    /// <param name="repair">Whether to request an explicit repair.</param>
    /// <returns>The verification task.</returns>
    [TestCase(WEM, false), TestCase("empty", false), TestCase("empty", true), Platform("Linux,MacOsX")]
    public async Task FallbackUpdate_RejectsChangedUnixPermissionsBeforePacks(string path, bool repair)
    {
        using var native = new NativeLinuxFixture(path == WEM ? "-fallback-file-mode" : "-fallback-directory-mode");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native);
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        string live = At(fixture.Fs, fixture.Install, path);
        int mode = StockArchive.ReadUnixPermissions(fixture.Fs, live)!.Value;
        StockArchive.ApplyUnixPermissions(fixture.Fs, live, mode ^ (int)UnixFileMode.GroupRead);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        fixture.Requests.Clear();

        if (repair)
            plan = await SelectedPlan(fixture, repair: true);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyToFolder(plan,
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(fixture.Requests.Any(request => request.Url.EndsWith(".bin", StringComparison.Ordinal)), Is.False);
        Assert.That(FullSourceInstallationService.IsManagedFileMismatch(failure!), Is.EqualTo(path == WEM));
        Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(path));
        if (path == "empty")
        {
            Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain(Convert.ToString(mode, 8)).And.Not.Contain("Repair"));
            Assert.That(StockArchive.ReadUnixPermissions(fixture.Fs, live), Is.EqualTo(mode ^ (int)UnixFileMode.GroupRead));
        }
    }
}
