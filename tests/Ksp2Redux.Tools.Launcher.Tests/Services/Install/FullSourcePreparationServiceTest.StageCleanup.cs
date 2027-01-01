using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Testably.Abstractions;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [Test, Platform("Linux")]
    public async Task MissingVerifiedBundleStopsBeforeApplyAndReportsCleanup()
    {
        using var native = new NativeLinuxFixture("-missing-source");
        var fs = native.FileSystem;
        string stockRoot = At(fs, native.Root, "stock");
        string next = At(fs, native.Root, "next");
        string artifact = At(fs, native.Root, "artifact");
        var data = new Dictionary<string, byte[]> { ["KSP2_x64.exe"] = "original"u8.ToArray() };
        // Exceed the reader cache so reconstruction has to reopen the first verified bundle.
        var random = new Random(3195);
        for (int index = 0; index < 20; index++)
        {
            var bytes = new byte[262144];
            random.NextBytes(bytes);
            data[index == 0 ? BUNDLE : $"{BUNDLE}.{index:D2}"] = bytes;
        }
        var stock = PutManifest(fs, stockRoot, "original", data);
        foreach (byte[] bytes in data.Values.Skip(1))
            bytes[131072] ^= 1;
        var target = PutManifest(fs, next, RELEASE_ID, data);
        var baseline = new ReleaseRecipeSourceTree(stockRoot, stock, data.Keys.Skip(1)
            .Select(path => new ReleaseRecipeSource(path, BundleRecipeSourceKind.RawFile)).ToArray());
        var publication = new ReleaseRecipePipeline(fs).Publish(next, target, [baseline], artifact);
        var fixture = new Fixture(fs, native.Root, stockRoot, stock, target, artifact, publication);
        fixture.Os.Setup(os => os.IsWindows()).Returns(false);
        fixture.Os.Setup(os => os.IsLinux()).Returns(true);
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockSourceFolder = stockRoot;
        string source = At(fs, stockRoot, BUNDLE);
        string moved = At(fs, native.Root, "outside-stage");
        var plan = await SelectedPlan(fixture);
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var failure = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            service.ApplyToFolder(plan, fixture.Install, message =>
            {
                if (message == LocalizationService.Default.Message("Install.Progress.SourceFilesVerified"))
                    fs.File.Move(source, moved);
                Assert.That(message, Is.Not.EqualTo(LocalizationService.Default.Message("Install.Preparation.ApplyingRelease")));
            }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(failure!.FileName, Is.EqualTo(source));
        Assert.That(FullSourcePreparationService.FailureGuidance(failure)?.English,
            Does.Contain("before the release was applied").And.Contain("reinstall").And.Not.Contain("unrelated"));
        Assert.That(FullSourcePreparationService.FailureGuidance(new FileNotFoundException()), Is.Null);
        string[] stageLog = fixture.CleanupMessages.Where(message => message.Contains("operation=tracked-stage")).ToArray();
        Assert.That(stageLog, Has.Length.EqualTo(2));
        Assert.That(stageLog[0], Does.StartWith("Starting cleanup").And.Contain("stages"));
        string summary = stageLog[1];
        Assert.That(summary, Does.Contain(At(fs, fixture.Storage, "full-source-preparation-v1/stages")));
        Assert.That(summary, Does.EndWith("removedFiles=1 removedBytes=8 complete=False"));
        TestContext.Out.WriteLine(failure);
        TestContext.Out.WriteLine(summary);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        fs.File.Move(moved, source);
        AssertTree(fs, stockRoot, stock);
        AssertTree(fs, fixture.Install, stock);
    }

    [TestCase("cancel")]
    [TestCase("fresh")]
    [TestCase("retry")]
    [TestCase("truncated")]
    [TestCase("inline-update")]
    [TestCase("separate-update")]
    [TestCase("apply")]
    [TestCase("reuse-at-apply")]
    [TestCase("cancel-apply")]
    [TestCase("changed-before-apply")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsRecipeInputs_StayProtectedThroughVerificationHandoff(string scenario)
    {
        var fs = new RealFileSystem();
        string root = fs.Path.Combine(fs.Path.GetTempPath(), $"redux-input-pins-{Guid.NewGuid():N}");
        var drive = fs.DriveInfo.New(fs.Path.GetPathRoot(root)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
            Assert.Ignore("This volume does not support native read pins.");
        fs.Directory.CreateDirectory(root);
        try
        {
            var content = new byte[8 * 1024 * 1024];
            new Random(178).NextBytes(content);
            string original = At(fs, root, "stock");
            string next = At(fs, root, "next");
            string artifact = At(fs, root, "artifact");
            var data = new Dictionary<string, byte[]> { ["KSP2_x64.exe"] = "original"u8.ToArray(), [BUNDLE] = content };
            var stock = PutManifest(fs, original, "original", data);
            content[0] ^= 1;
            var target = PutManifest(fs, next, RELEASE_ID, data);
            var pipeline = new ReleaseRecipePipeline(fs);
            var baseline = new ReleaseRecipeSourceTree(original, stock, [new(BUNDLE, BundleRecipeSourceKind.RawFile)]);
            var publication = pipeline.Publish(next, target, [baseline], artifact);
            var fixture = new Fixture(fs, root, original, stock, target, artifact, publication);
            fixture.Entry.KeepStockBackup = false;
            bool update = scenario is "inline-update" or "separate-update";
            var current = update ? new StockBaselineManifest("previous", stock.Provenance, stock.Files, stock.Directories) : stock;
            var release = update ? PublishPinnedUpdate(fixture, pipeline, baseline, next, current, scenario == "separate-update") : null;
            string source = At(fs, fixture.Install, BUNDLE);
            using var cancellation = new CancellationTokenSource();
            if (scenario is "apply" or "cancel-apply" or "changed-before-apply")
            {
                using var services = (ServiceProvider)Services(fixture);
                var service = services.GetRequiredService<IInstallPlanService>();
                var plan = await SelectedPlan(fixture);
                bool observed = false;
                async Task InstallAsync() => await service.ApplyToFolder(plan, fixture.Install, message =>
                {
                    if (message != LocalizationService.Default.Message("Install.Preparation.ApplyingRelease"))
                        return;
                    observed = true;
                    Assert.Throws<IOException>(() => fs.File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
                    if (scenario == "cancel-apply")
                        cancellation.Cancel();
                    else if (scenario == "changed-before-apply")
                        fs.File.WriteAllBytes(fixture.Entry.ExePath, "originaL"u8.ToArray());
                }, (_, _) => { }, (_, _) => { }, cancellation.Token);
                if (scenario == "cancel-apply")
                    await Assert.CatchAsync<OperationCanceledException>(InstallAsync);
                else if (scenario == "changed-before-apply")
                {
                    var error = await Assert.ThrowsAsync<InvalidDataException>(InstallAsync);
                    Assert.That(error!.Message, Does.Contain("KSP2_x64.exe"));
                }
                else
                {
                    await InstallAsync();
                    AssertTree(fs, fixture.Install, target);
                }
                Assert.That(observed, Is.True);
                fs.File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
                return;
            }
            bool locked = false;
            bool verified = false;
            if (scenario == "truncated")
                using (var writer = fs.File.OpenWrite(source))
                    writer.SetLength(content.Length - 1);
            using var reader = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            async Task PrepareAsync()
            {
                var result = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture), fixture.Entry.Id,
                    scenario == "retry" || update, release, cancellation.Token, (_, _) => { }, message =>
                    {
                        if (message == LocalizationService.Default.Message("Install.Progress.SourceFilesVerified"))
                        {
                            reader.Unlock(0, reader.Length);
                            verified = true;
                        }
                        if (message != LocalizationService.Default.Message("Install.Preparation.ReleasePacks"))
                            return;
                        Assert.Throws<IOException>(() => fs.File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
                        // Other handles can still check the file identity, but a second hash would fail.
                        reader.Lock(0, reader.Length);
                        locked = true;
                        if (scenario == "cancel")
                            cancellation.Cancel();
                    }, preflightUpdate: _ => new ManagedInstallBudget(fixture.Entry.Id, current), applyImmediately: scenario == "reuse-at-apply");
                using var lease = result.Target.StageLease;
                using var stockInputs = result.Target.StockInputs;
                Assert.That(result.Target.InstalledBaseline is not null, Is.EqualTo(update));
                AssertTree(fs, result.Target.SourceRoot, update ? ReleaseRecipePipeline.UpdateStageContract(target, current) : target);
                if (scenario == "reuse-at-apply")
                {
                    reader.Lock(0, reader.Length);
                    var singleUse = result.Target with { MayConsumeSource = true };
                    // Reopening by name is possible. Reading the locked bytes again is not.
                    await fixture.Preparation.VerifyPreparedStageAsync(singleUse, cancellation.Token, fixture.Entry.Id,
                        result.Stock, stockInputs);
                    await Assert.CatchAsync<IOException>(() => fixture.Preparation.VerifyStockAsync(result.Stock!, cancellation.Token));
                    reader.Unlock(0, reader.Length);
                }
            }
            if (scenario == "truncated")
            {
                reader.Lock(0, reader.Length);
                var failure = await Assert.ThrowsAsync<InvalidDataException>(PrepareAsync);
                Assert.That(failure!.Message, Does.Contain(BUNDLE));
                Assert.That(fixture.Requests, Is.Empty);
                return;
            }
            if (scenario == "cancel")
                await Assert.CatchAsync<OperationCanceledException>(PrepareAsync);
            else
                await PrepareAsync();
            Assert.That(locked, Is.True);
            Assert.That(verified, Is.EqualTo(scenario != "cancel"));
            reader.Dispose();
            fs.File.Open(source, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
        }
        finally
        {
            fs.Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task InlineUpdateReportsPreparationFailureBeforeReconstructingFiles()
    {
        var fixture = Create();
        var pipeline = new ReleaseRecipePipeline(fixture.Fs, _ => { });
        var baseline = new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, [new(BUNDLE, BundleRecipeSourceKind.RawFile)]);
        var current = new StockBaselineManifest("previous", fixture.Stock.Provenance, fixture.Stock.Files, fixture.Stock.Directories);
        var installed = PublishPinnedUpdate(fixture, pipeline, baseline, At(fixture.Fs, fixture.Root, "frozen-target"), current, false);
        var plan = await SelectedPlan(fixture);
        var failure = await Assert.ThrowsAsync<IOException>(async () =>
            await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id, true, installed,
                CancellationToken.None, (_, _) => { }, message =>
                {
                    if (message == LocalizationService.Default.Message("Install.Preparation.DirectUpdate"))
                        throw new IOException("Could not start staging.");
                }));

        Assert.That(plan.UpdateRoute, Is.EqualTo(FullSourceUpdateRoute.Direct));
        Assert.That(FullSourcePreparationService.FailureGuidance(failure!)?.English, Does.Contain("before the release was applied"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    private static FullSourceReleaseIdentity PublishPinnedUpdate(Fixture fixture, ReleaseRecipePipeline pipeline,
        ReleaseRecipeSourceTree baseline, string next, StockBaselineManifest current, bool separate)
    {
        var fs = fixture.Fs;
        string root = At(fs, fixture.Root, "update");
        var prior = new ReleaseRecipeSourceTree(fixture.Install, current, [new(BUNDLE, BundleRecipeSourceKind.RawFile)]);
        var artifact = pipeline.Publish(next, fixture.Target, separate ? [prior] : [baseline, prior], root);
        string digest = Digest(current.ToJson());
        if (separate)
        {
            long size = fs.FileInfo.New(At(fs, root, "release.json")).Length;
            string marker = $"update-{digest.ToLowerInvariant()}-release.json";
            var update = new FullSourceUpdateArtifact(digest, artifact.ArtifactSha256, size, size + artifact.StoredPackBytes,
                "https://fixture.test/build/" + marker, "https://fixture-backup.test/build/" + marker);
            fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource! with { UpdateArtifacts = [update] } };
            fixture.ResponseOverride = (url, offset, _) =>
                fixture.Response(url, offset, root, new Uri(url).Segments.Last()[update.AssetPrefix.Length..]);
        }
        else
        {
            fixture.Artifact = root;
            fixture.Patch = pipeline.CreateFeedEntry(root, artifact, RELEASE_ID, CHANNEL, VERSION,
                "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
                [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow, [digest]);
        }
        return new FullSourceReleaseIdentity(current.BaselineIdentity, CHANNEL, "2.0.0.1.199", digest, AUTHORITY);
    }

    [TestCase(false), TestCase(true), Platform("Win")]
    public async Task RepairInventory_ReportsProgressAndStagesOnlyDamagedFiles(bool cancel)
    {
        using var native = new NativeLinuxFixture("-repair-inventory");
        var names = Enumerable.Range(0, 96).Select(index => $"Redux/content-{index:D2}.dat").ToArray();
        var fs = native.FileSystem;
        var fixture = Create(fs, native.Root, targetAdditions: names);
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        CopyTree(fs, At(fs, native.Root, "frozen-target"), fixture.Install, fixture.Target);
        fs.File.Delete(At(fs, fixture.Install, names[0]));
        using (var changed = fs.File.OpenWrite(At(fs, fixture.Install, names[^1])))
            changed.WriteByte(0);

        using var cancellation = new CancellationTokenSource();
        var samples = new ConcurrentQueue<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(_ => { }, sample =>
        {
            samples.Enqueue(sample);
            if (cancel && sample.Total == fixture.Target.Files.Count && sample.Completed == 0)
                cancellation.Cancel();
        });
        using var context = clock.Enter();
        Task<FullSourcePreparedTarget> PrepareAsync() => fixture.Preparation.FetchRepairTargetAsync(
            RELEASE_ID, CHANNEL, null, fixture.Entry.Id, cancellation.Token);
        if (cancel)
        {
            await Assert.CatchAsync<OperationCanceledException>(PrepareAsync);
            Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()), Is.EqualTo(new[] { "release.json" }));
            return;
        }

        var prepared = await PrepareAsync();
        Assert.That(samples.Any(sample => sample.Total == fixture.Target.Files.Count && sample.Completed == sample.Total), Is.True);
        var damaged = new[] { names[0], names[^1] };
        Assert.That(prepared.TargetRetention!.Paths, Is.EquivalentTo(fixture.Target.Files.Select(file => file.Path).Except(damaged)));
        Assert.That(fs.Directory.EnumerateFiles(prepared.SourceRoot, "*", SearchOption.AllDirectories),
            Is.EquivalentTo(damaged.Select(name => At(fs, prepared.SourceRoot, name))));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OwnedStage_AuthenticatesOnceAndChecksTransferredBytes(bool corrupt)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var (target, stock) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var lease = target.StageLease;
        fixture.Transport.Invocations.Clear();
        string media = At(fixture.Fs, target.SourceRoot, WEM);
        var stats = ((MockFileSystem)fixture.Fs).Statistics.FileStream;
        int Reads() => stats[media].Methods.Count(call => call.Name is "Read" or "ReadAsync");
        int reads = Reads();
        var coordinator = fixture.Coordinator((boundary, after) =>
        {
            if (boundary == "stage-create" && !after)
            {
                Assert.That(Reads(), Is.EqualTo(reads), "The recipe already verified the closed stage.");
                if (corrupt)
                {
                    byte[] data = fixture.Fs.File.ReadAllBytes(media);
                    data[0] ^= 1;
                    fixture.Fs.File.WriteAllBytes(media, data);
                }
            }
        });
        Task ApplyOwned() => coordinator.ApplyAsync(fixture.Entry.Id, target with { MayConsumeSource = true },
            stock, false, _ => { }, CancellationToken.None);
        if (corrupt)
            await Assert.ThrowsAsync<InvalidDataException>(ApplyOwned);
        else
            await ApplyOwned();
        fixture.Transport.Verify(service => service.GetTrustedManifestAsync(It.IsAny<Ksp2Redux.Tools.Launcher.Models.FeedInfo>(),
            It.IsAny<CancellationToken>()), Times.Once);
        AssertTree(fixture.Fs, fixture.Install, corrupt ? fixture.Stock : fixture.Target);
    }

    [Test]
    public async Task ManagedUpdate_RejectsNewUnownedFilesBeforeRequestingReleasePacks()
    {
        const string extra = "KSP2_x64_Data/Plugins/extra.dll";
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        var next = Create(fixture.Fs, @"C:\next-generation", targetAdditions: [extra]);
        fixture.Patch = next.Patch;
        fixture.Artifact = next.Artifact;
        fixture.Requests.Clear();
        Put(fixture.Fs, fixture.Install, extra, "player file"u8.ToArray());
        var plan = await SelectedPlan(fixture);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure.Message, Does.Contain(extra));
        Assert.That(fixture.Requests, Is.Empty);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, extra)), Is.EqualTo("player file"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ManagedUpdate_RejectsMissingOrTruncatedBackupBeforeDownloads(bool truncated)
    {
        Fixture fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Requests.Clear();
        if (truncated)
            fixture.Fs.File.WriteAllText(BackupPath(fixture), "truncated");
        else
            fixture.Fs.File.Delete(BackupPath(fixture));

        var failure = await Assert.ThrowsAsync<IOException>(() => service.ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure.Data[FullSourceInstallationService.RECOVERY_GUIDANCE], Is.True);
        Assert.That(failure.Message, Does.Contain(BackupPath(fixture)).And.Contain("Repair"));
        Assert.That(fixture.Requests, Is.Empty);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [Test]
    public async Task ReenabledBackup_RequiresOriginalsBeforePreparingTheNextRelease()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Entry.KeepStockBackup = true;
        fixture.Entry.StockSourceFolder = null;
        fixture.Requests.Clear();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(fixture.Requests, Is.Empty);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);

        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RepairInventory_RejectsConflictingPathTypesBeforeDownloading(bool folder)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        string relative = folder ? BUNDLE : BUNDLE[..BUNDLE.LastIndexOf('/')];
        string path = At(fixture.Fs, fixture.Install, relative);
        if (folder)
            fixture.Fs.File.Delete(path);
        else
            fixture.Fs.Directory.Delete(path, true);
        string playerFile = folder ? relative + "/player.txt" : relative;
        Put(fixture.Fs, fixture.Install, playerFile, "keep"u8.ToArray());
        fixture.Requests.Clear();

        var plan = await SelectedPlan(fixture, repair: true);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure.Message, Does.Contain(relative));
        Assert.That(fixture.Requests, Is.Empty);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, playerFile)), Is.EqualTo("keep"));
    }

    [Test]
    public async Task ExplicitRepair_UsesOneObservationAndRechecksBeforePublishing()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        Put(fixture.Fs, fixture.Install, WEM, "damaged"u8.ToArray());
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await service.ApplyToFolder(await SelectedPlan(fixture, repair: true),
            fixture.Install, message => messages.Enqueue(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(messages.Count(message => message == "Verifying the current installation..."), Is.EqualTo(1));
        Assert.That(messages, Does.Contain("Checking installed file paths and sizes..."));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }

    [Test]
    public async Task FreshProfile_InstallsReleaseWithoutCreatingRecoveryZip()
    {
        Fixture fixture = Create();
        fixture.Config.Ksp2Installs[0] = new Ksp2Redux.Tools.Launcher.Models.Ksp2InstallEntry
        {
            Id = fixture.Entry.Id,
            ExePath = fixture.Entry.ExePath,
            Name = fixture.Entry.Name
        };
        using var services = (ServiceProvider)Services(fixture);
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FreshWindowsInstall_RejectsChangedUndoInputBeforeCreatingWork(bool keepBackup)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = keepBackup;
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
        string path = At(fixture.Fs, fixture.Install, BUNDLE);
        byte[] original = fixture.Fs.File.ReadAllBytes(path);
        byte[] changed = (byte[])original.Clone();
        changed[0] ^= 1;
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name == "engine-apply" && !after)
                fixture.Fs.File.WriteAllBytes(path, changed);
        });
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None));
        Assert.That(FullSourcePreparationService.FailureGuidance(failure!), Is.Null);
        Assert.That(fixture.Fs.File.ReadAllBytes(path), Is.EqualTo(changed));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ".redux-transaction.active")), Is.False);

        fixture.Fs.File.WriteAllBytes(path, original);
        fixture.Coordinator().Reconcile(fixture.Entry.Id);
        using var services = (ServiceProvider)Services(fixture);
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, message => messages.Enqueue(message.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(messages.Count(message => message == "Verifying the current installation..."), Is.EqualTo(1));
        Assert.That(messages, Does.Contain("Checking installed file paths and sizes..."));
    }

    [TestCase(true)]
    [TestCase(false)]
    public Task FreshWindowsInstall_ReusesStockScanButDetectsChangesBeforePublication(bool keepBackup) =>
        VerifyStockScanAsync(Create(), keepBackup);

    private static async Task VerifyStockScanAsync(Fixture fixture, bool keepBackup)
    {
        fixture.Entry.KeepStockBackup = keepBackup;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        string path = At(fixture.Fs, fixture.Install, SHARED);
        byte[] changed = fixture.Fs.File.ReadAllBytes(path);
        changed[0] ^= 1;

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await service.ApplyToFolder(plan, fixture.Install, message =>
            {
                messages.Enqueue(message.English);
                if (message.English == "Transaction staging complete. Rechecking the current game files...")
                    fixture.Fs.File.WriteAllBytes(path, changed);
            }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(fixture.Fs.File.ReadAllBytes(path), Is.EqualTo(changed));
        Assert.That(messages.Count(message => message == "Verifying the current installation..."), Is.EqualTo(1));
        Assert.That(messages, Does.Contain("Checking installed file paths and sizes..."));
        Assert.That(messages, Does.Not.Contain("Writing game files..."));
    }

    [TestCase(true), TestCase(false)]
    public async Task PublicPreparation_CancellationKeepsChangesOutsideTheCompletedRelease(bool foreign)
    {
        Fixture fixture = Create();
        using var cancel = new CancellationTokenSource();
        string? stage = null;
        string? changed = null;
        var plan = await SelectedPlan(fixture);
        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null, cancel.Token,
                reportPreparation: message =>
                {
                    if (message != LocalizationService.Default.Message("Install.Progress.ReconstructionComplete"))
                        return;
                    var fs = fixture.Fs;
                    stage = fs.Directory.EnumerateDirectories(At(fs, fixture.Storage, "full-source-preparation-v1/stages")).Single();
                    changed = At(fs, stage, foreign ? "unknown.bin" : WEM);
                    fs.File.WriteAllText(changed, "keep me");
                    cancel.Cancel();
                }));

        Assert.That(stage, Is.Not.Null);
        Assert.That(fixture.Fs.File.ReadAllText(changed!), Is.EqualTo("keep me"));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, stage!, BUNDLE)), Is.EqualTo(foreign));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [TestCase("empty"), TestCase("unknown"), TestCase("changed")]
    public async Task WindowsCrossDriveInstall_CanceledReconstructionPreservesUnexpectedFiles(string state)
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        Fixture fixture = Create(fs, @"D:\preparation-fixture", @"C:\launcher");
        fixture.Entry.KeepStockBackup = false;
        using var cancel = new CancellationTokenSource();
        string? stage = null;
        string? changed = null;
        var plan = await SelectedPlan(fixture);

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id, false, null,
                cancel.Token, (_, _) => { }, message =>
                {
                    if (message != LocalizationService.Default.Message(state == "changed"
                            ? "Install.Progress.ReconstructionComplete" : "Install.Progress.SourceFilesVerified"))
                        return;
                    stage = fs.Directory.EnumerateDirectories(At(fs, fixture.Root, $".redux-stages-{fixture.Entry.Id:N}")).Single();
                    if (state != "empty")
                    {
                        changed = At(fs, stage, state == "changed" ? WEM : "unknown.bin");
                        fs.File.WriteAllText(changed, "keep me");
                    }
                    cancel.Cancel();
                }));

        Assert.That(stage, Is.Not.Null);
        var removed = fixture.Target.Files.Where(file => state == "changed" && file.Path != WEM).ToArray();
        if (state == "empty")
        {
            Assert.That(fs.Directory.Exists(stage!), Is.False);
            Assert.That(fixture.CleanupMessages.Where(message => message.Contains(stage!)), Is.Empty);
        }
        else
        {
            Assert.That(fixture.CleanupMessages, Does.Contain(
                $"Cleanup operation=tracked-stage root=\"{stage}\" removedFiles={removed.Length} removedBytes={removed.Sum(file => file.Length)} complete=False"));
            Assert.That(fs.File.ReadAllText(changed!), Is.EqualTo("keep me"));
        }
        if (state == "changed")
            Assert.That(fs.File.Exists(At(fs, stage!, BUNDLE)), Is.False);
        AssertTree(fs, fixture.Install, fixture.Stock);
    }

    [Test]
    public async Task WindowsCrossDriveInstall_BuildsOnTheGameDriveAndRemovesItsPreparedRelease()
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        Fixture fixture = Create(fs, @"D:\preparation-fixture", @"C:\launcher");
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
        string? prepared = null;

        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install, message =>
        {
            if (message.English == "Verifying and applying the prepared release...")
                prepared = fs.Directory.EnumerateDirectories(At(fs, fixture.Root, $".redux-stages-{fixture.Entry.Id:N}")).Single();
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(prepared, Is.Not.Null);
        Assert.That(fs.Path.GetPathRoot(prepared!), Is.EqualTo(fs.Path.GetPathRoot(fixture.Install)));
        Assert.That(fs.Directory.Exists(prepared!), Is.False);
        Assert.That(fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, "uninstall.zip")), Is.True);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WindowsCrossDriveInstall_ChecksStagingReserveBeforeDownloadingPacks(bool repair)
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        Fixture fixture = Create(fs, @"D:\preparation-fixture", @"C:\launcher");
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        if (repair)
        {
            await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
                _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            fs.File.Delete(At(fs, fixture.Install, BUNDLE));
            fixture.Entry.StockSourceFolder = fixture.StockRoot;
        }
        fixture.Requests.Clear();
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(It.IsAny<string>())).Returns((string path) =>
            fs.Path.GetPathRoot(path) == @"D:\" ? 512L * 1024 * 1024 : long.MaxValue);
        var plan = await SelectedPlan(fixture, repair);
        var failure = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => service.ApplyToFolder(plan,
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure.Path, Is.EqualTo(fixture.Install));
        Assert.That(fixture.Requests.Any(request => new Uri(request.Url).Segments.Last().StartsWith("pack-", StringComparison.Ordinal)),
            Is.False);
    }

    [TestCase("active")]
    [TestCase("abandoned")]
    [TestCase("changed")]
    [TestCase("moved-profile")]
    [TestCase("same-parent")]
    [TestCase("overlap")]
    public async Task WindowsCrossDriveCleanup_IsBoundToTheOriginalProfileAndStage(string state)
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        Fixture fixture = Create(fs, @"D:\preparation-fixture", @"C:\launcher");
        fixture.Entry.KeepStockBackup = false;
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var lease = target.StageLease;
        Assert.That(fs.Path.GetPathRoot(target.SourceRoot), Is.EqualTo(@"D:\"));
        string receipt = fs.Directory.EnumerateFiles(At(fs, fixture.Storage, "full-source-preparation-v1/stages")).Single();
        string file = At(fs, target.SourceRoot, WEM);
        if (state != "active")
            lease!.Dispose();
        if (state == "changed")
            fs.File.WriteAllText(file, "unrecognized file");
        if (state == "moved-profile")
            fixture.Entry.ExePath = At(fs, @"D:\elsewhere\game", fs.Path.GetFileName(fixture.Entry.ExePath));
        if (state == "same-parent")
            fixture.Entry.ExePath = At(fs, fixture.Root, "another-game/KSP2_x64.exe");
        if (state == "overlap")
            fixture.Config.Ksp2Installs.Add(new Ksp2Redux.Tools.Launcher.Models.Ksp2InstallEntry
            {
                Name = "Other", ExePath = At(fs, target.SourceRoot, fs.Path.GetFileName(fixture.Entry.ExePath))
            });

        await fixture.Preparation.SweepAbandonedStagesAsync();

        Assert.That(fs.File.Exists(file), Is.EqualTo(state != "abandoned"));
        Assert.That(fs.File.Exists(receipt), Is.EqualTo(state != "abandoned"));
        AssertTree(fs, fixture.Install, fixture.Stock);
    }

    [Test]
    public async Task WindowsCrossDriveLease_CannotConsumeACacheStageWithTheSameName()
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        fs.WithDrive(@"D:\", _ => { });
        Fixture fixture = Create(fs, @"D:\preparation-fixture", @"C:\launcher");
        fixture.Entry.KeepStockBackup = false;
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var lease = target.StageLease;
        string other = At(fs, fixture.Storage, $"full-source-preparation-v1/stages/{fs.Path.GetFileName(target.SourceRoot)}");
        fs.Directory.CreateDirectory(other);
        var redirected = target with { MayConsumeSource = true, SourceRoot = other };
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.VerifyPreparedStageAsync(redirected, CancellationToken.None, fixture.Entry.Id));
        AssertTree(fs, target.SourceRoot, fixture.Target);
    }

    [Test]
    public async Task WindowsLateSpaceFailure_RemovesItsPreparedReleaseOnEveryAttempt()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        bool prepared = false;
        fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns((string path) =>
            prepared && fixture.Fs.Path.GetFileName(path).StartsWith(".redux-fullsource-", StringComparison.Ordinal)
                ? 0L : long.MaxValue);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            prepared = false;
            var plan = await SelectedPlan(fixture);
            var error = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(async () =>
                await service.ApplyToFolder(plan, fixture.Install, message =>
                {
                    if (message.English != "Verifying and applying the prepared release...")
                        return;
                    AssertTree(fixture.Fs, fixture.Fs.Directory.EnumerateDirectories(stages).Single(), fixture.Target);
                    prepared = true;
                }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

            Assert.That(error!.AvailableBytes, Is.Zero);
            Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
            AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        }
    }

    [Test]
    public async Task WindowsCancellationBeforeApply_RemovesItsPreparedRelease()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        using var cancellation = new CancellationTokenSource();
        var plan = await SelectedPlan(fixture);

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await service.ApplyToFolder(plan, fixture.Install, message =>
            {
                if (message.English != "Verifying and applying the prepared release...")
                    return;
                AssertTree(fixture.Fs, fixture.Fs.Directory.EnumerateDirectories(stages).Single(), fixture.Target);
                cancellation.Cancel();
            }, (_, _) => { }, (_, _) => { }, cancellation.Token));

        Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [Test]
    public async Task WindowsCleanup_PreservesAFreshUnmarkedStageWithExactReleaseBytes()
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        string unmarked = At(fixture.Fs, stages, Guid.NewGuid().ToString("N"));
        CopyTree(fixture.Fs, At(fixture.Fs, fixture.Root, "frozen-target"), unmarked, fixture.Target);

        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.EquivalentTo(new[] { unmarked }));
        AssertTree(fixture.Fs, unmarked, fixture.Target);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase("verified", true)]
    [TestCase("unsupported", false)]
    [TestCase("changed", false)]
    [TestCase("untracked", false)]
    [TestCase("missing-stock-modes", false)]
    public async Task MacCleanup_RetiresOnlyVerifiedOwnedStages(string state, bool retire)
    {
        Fixture fixture = Create();
        fixture.Os.Setup(os => os.IsWindows()).Returns(false);
        fixture.Os.Setup(os => os.IsMacOS()).Returns(true);
        fixture.Os.Setup(os => os.IsNativeMacOS()).Returns(state != "unsupported");
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        string stage = At(fixture.Fs, stages, Guid.NewGuid().ToString("N"));
        string receipt = stage + ".stage-v1";
        CopyTree(fixture.Fs, At(fixture.Fs, fixture.Root, "frozen-target"), stage, fixture.Target);
        if (state != "untracked")
            WriteStageReceipt(fixture, receipt, fixture.Target.ToJson(), state == "missing-stock-modes" ? fixture.Stock.ToJson() : null);
        if (state == "changed")
            fixture.Fs.File.WriteAllText(At(fixture.Fs, stage, WEM), "changed");

        await fixture.Preparation.SweepAbandonedStagesAsync();

        Assert.That(fixture.Fs.Directory.Exists(stage), Is.EqualTo(!retire));
        Assert.That(fixture.Fs.File.Exists(receipt), Is.EqualTo(!retire && state != "untracked"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [TestCase("active")]
    [TestCase("abandoned")]
    [TestCase("partial")]
    [TestCase("modified")]
    [TestCase("foreign")]
    public async Task WindowsCleanup_RequiresAnAbandonedStageWithVerifiedContents(string state)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var stageLease = target.StageLease;
        Assert.That(stageLease, Is.Not.Null);
        string stages = fixture.Fs.Path.GetDirectoryName(target.SourceRoot)!;
        string receipt = fixture.Fs.Directory.EnumerateFiles(stages).Single();
        string file = At(fixture.Fs, target.SourceRoot, state == "foreign" ? "unknown.txt" : WEM);
        if (state == "partial")
            fixture.Fs.File.Delete(At(fixture.Fs, target.SourceRoot, BUNDLE));
        if (state is "modified" or "foreign")
        {
            byte[] changed = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, target.SourceRoot, WEM));
            changed[0] ^= 1;
            fixture.Fs.File.WriteAllBytes(file, changed);
        }
        if (state != "active")
            stageLease!.Dispose();

        await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        bool expectedRetained = state is not ("abandoned" or "partial");
        Assert.That(fixture.Fs.Directory.Exists(target.SourceRoot), Is.EqualTo(expectedRetained));
        Assert.That(fixture.Fs.File.Exists(receipt), Is.EqualTo(expectedRetained));
        Assert.That(fixture.Fs.File.Exists(file), Is.EqualTo(expectedRetained));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, target.SourceRoot, BUNDLE)), Is.EqualTo(state is "active" or "foreign"));
        if (state == "modified")
        {
            fixture.Fs.File.Delete(file);
            await fixture.Preparation.SweepAbandonedStagesAsync();
            Assert.That(fixture.Fs.Directory.Exists(target.SourceRoot), Is.False);
            Assert.That(fixture.Fs.File.Exists(receipt), Is.False);
        }
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [TestCase("{}")]
    [TestCase("[]")]
    [TestCase("{\"formatVersion\":\"unexpected\"}")]
    public async Task WindowsCleanup_MalformedReceiptDoesNotBlockPreparation(string malformedReceipt)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        target.StageLease!.Dispose();
        string stages = fixture.Fs.Path.GetDirectoryName(target.SourceRoot)!;
        string receipt = fixture.Fs.Directory.EnumerateFiles(stages).Single();
        byte[] written = WriteStageReceipt(fixture, receipt, Encoding.UTF8.GetBytes(malformedReceipt));

        var next = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        Assert.That(fixture.Fs.File.ReadAllBytes(receipt), Is.EqualTo(written));
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
        AssertTree(fixture.Fs, next.SourceRoot, fixture.Target);
    }

    [TestCase("exact")]
    [TestCase("different")]
    [TestCase("malformed")]
    [TestCase("malformed-manifest")]
    public async Task WindowsCleanup_AbandonedRecoveryArchiveRequiresStockMatch(string state)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var (target, _) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        target.StageLease!.Dispose();
        string stages = fixture.Fs.Path.GetDirectoryName(target.SourceRoot)!;
        string receipt = fixture.Fs.Directory.EnumerateFiles(stages).Single();
        WriteStageReceipt(fixture, receipt, fixture.Target.ToJson(), fixture.Stock.ToJson());
        string zip = target.SourceRoot + ".zip";
        if (state == "malformed")
        {
            fixture.Fs.File.WriteAllText(zip, "invalid ZIP contents");
        }
        else
        {
            var archive = new StockArchive(fixture.Fs, new ZipFileService(fixture.Fs), availableSpace: _ => long.MaxValue);
            if (state == "different")
                await archive.CreateAsync(At(fixture.Fs, fixture.Root, "frozen-target"), zip, fixture.Target);
            else
                await archive.CreateAsync(fixture.StockRoot, zip, fixture.Stock);
            if (state == "malformed-manifest")
            {
                using var input = fixture.Fs.File.Open(zip, FileMode.Open, FileAccess.ReadWrite);
                using var corrupted = new ZipArchive(input, ZipArchiveMode.Update);
                corrupted.GetEntry(StockBaselineManifest.MANIFEST_PATH)!.Delete();
                using var body = corrupted.CreateEntry(StockBaselineManifest.MANIFEST_PATH).Open();
                body.Write("{}"u8);
            }
        }
        byte[] archiveBytes = fixture.Fs.File.ReadAllBytes(zip);

        await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        Assert.That(fixture.Fs.Directory.Exists(target.SourceRoot), Is.False);
        Assert.That(fixture.Fs.File.Exists(zip), Is.EqualTo(state != "exact"));
        int removed = state == "exact" ? 1 : 0;
        Assert.That(fixture.CleanupMessages, Does.Contain(
            $"Cleanup operation=stage-archive root=\"{zip}\" removedFiles={removed} removedBytes={removed * archiveBytes.Length} complete={state == "exact"}"));
        if (state != "exact")
            Assert.That(fixture.Fs.File.ReadAllBytes(zip), Is.EqualTo(archiveBytes));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    private static byte[] WriteStageReceipt(Fixture fixture, string receipt, byte[] stage, byte[]? stock = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { Stage = stage, Stock = stock });
        fixture.Fs.File.WriteAllBytes(receipt, bytes);
        return bytes;
    }
}
