using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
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
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None));
        Assert.That(fixture.Fs.File.ReadAllBytes(path), Is.EqualTo(changed));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ".redux-transaction.active")), Is.False);

        fixture.Fs.File.WriteAllBytes(path, original);
        fixture.Coordinator().Reconcile(fixture.Entry.Id);
        using var services = (ServiceProvider)Services(fixture);
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FreshWindowsInstall_ReusesStockScanButDetectsChangesBeforePublication(bool keepBackup)
    {
        Fixture fixture = Create();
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

    [Test]
    public async Task WindowsCrossDriveInstall_RemovesItsPreparedRelease()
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
                prepared = fs.Directory.EnumerateDirectories(stages).Single();
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(prepared, Is.Not.Null);
        Assert.That(fs.Path.GetPathRoot(prepared!), Is.Not.EqualTo(fs.Path.GetPathRoot(fixture.Install)));
        Assert.That(fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, "uninstall.zip")), Is.True);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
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
