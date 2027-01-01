using System.Text.Json;
using System.Text.Json.Nodes;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    /// <summary>Retry and uninstall can use the verified live stock when the first backup never started.</summary>
    /// <param name="cancel">Whether cancellation or process loss interrupted the backup.</param>
    /// <param name="uninstall">Whether the player goes back to stock instead of retrying the install.</param>
    /// <returns>The verification task.</returns>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task InterruptedFirstBackup_UsesVerifiedStockWithoutSecondCopy(bool cancel, bool uninstall)
    {
        Fixture fixture = Create();
        var interrupted = fixture.Service((step, after) =>
        {
            if (step != "archive-create" || after)
                return;
            if (cancel)
                throw new OperationCanceledException();
            throw new IOException("Stopped before archive creation.");
        });
        if (cancel)
            await Assert.ThrowsAsync<OperationCanceledException>(() => Apply(fixture, interrupted));
        else
            await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted));
        var restarted = fixture.Service();
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        restarted.EnsureReady(fixture.Install);
        Assert.That(restarted.GetPublishedIdentity(fixture.Entry.Id), Is.Null);
        if (uninstall)
        {
            var restored = await restarted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
            Assert.That(restored.Generation.ToJson(), Is.EqualTo(fixture.Stock.Stock.ToJson()));
            Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
            Generation(fixture, restored);
        }
        else
        {
            Generation(fixture, await Apply(fixture, restarted, initial: false));
            await new StockArchive(fixture.Fs, new ZipFileService(fixture.Fs)).VerifyAsync(fixture.Archive, fixture.Stock.Stock);
        }
    }

    /// <summary>Never adopt a changed live file as the original stock on retry.</summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task InterruptedFirstBackup_RejectsChangedLiveStock()
    {
        Fixture fixture = Create();
        var interrupted = fixture.Service((step, after) =>
        {
            if (step == "archive-create" && !after)
                throw new OperationCanceledException();
        });
        await Assert.ThrowsAsync<OperationCanceledException>(() => Apply(fixture, interrupted));
        Put(fixture.Fs, fixture.Install, BUNDLE, USER_BYTES);
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, initial: false));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BUNDLE)), Is.EqualTo(USER_BYTES));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UpdateWithoutPermanentBackupRecoversPreviousGeneration(bool interrupt)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var installed = await Apply(fixture);
        Assert.That(installed.ArchiveFailure, Is.Null);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        if (interrupt)
        {
            var service = fixture.Service(engineFault: (step, after) =>
            {
                if (step == "install-0" && after)
                    throw new IOException("Interrupted after publishing a file.");
            });
            await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, service, fixture.Target3, initial: false));
            fixture.Entry.KeepStockBackup = true;
            var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
            Assert.That(recovered.Release, Is.EqualTo(fixture.Target2.Identity));
            Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(recovered.ArchiveFailure, Is.Null);
            Generation(fixture, recovered);
            fixture.Entry.KeepStockBackup = false;
        }
        var updated = await Apply(fixture, target: fixture.Target3, initial: false);
        Assert.That(updated.Release, Is.EqualTo(fixture.Target3.Identity));
        Generation(fixture, updated);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
    }

    [Test]
    [TestCase(@"C:\")]
    [TestCase(@"\\server\share\original")]
    [TestCase(@"Z:\disconnected\stock")]
    public async Task InvalidSavedStockFolderAllowsReplacementWithoutChangingTheInstalledRelease(string source)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        var service = fixture.Service();
        Task RestoreAsync() => service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);

        fixture.Entry.StockSourceFolder = source;
        var missing = await Assert.ThrowsAsync<InvalidDataException>(RestoreAsync);
        Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(service.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        await RestoreAsync();
        Assert.That(fixture.Fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo("original stock executable"));
    }

    [Test]
    public async Task MissingPinRepairCanRetryAfterArchivePublication()
    {
        var fixture = Create();
        await Apply(fixture);
        fixture.Fs.File.Delete(fixture.Archive);
        var missing = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, initial: false, repair: true));
        Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        var interrupted = fixture.Service((step, after) =>
        {
            if (step == "archive-create" && after)
                throw new IOException("Stopped after publishing the replacement archive.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted, initial: false, repair: true));
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)!.ArchiveFailure, Is.Null);
        await Apply(fixture, initial: false, repair: true);
        fixture.Fs.File.WriteAllText(fixture.Archive, "changed existing archive");
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, initial: false, repair: true));
        Assert.That(fixture.Fs.File.ReadAllText(fixture.Archive), Is.EqualTo("changed existing archive"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReenabledBackup_ReusesOnlyAnIntactReleasedStockArchive(bool truncated)
    {
        var fixture = Create();
        await Apply(fixture);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        string released = fixture.Fs.Directory.EnumerateFiles(fixture.Root, "*-released-stock.zip", SearchOption.AllDirectories).Single();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        fixture.Entry.KeepStockBackup = true;
        fixture.Entry.StockSourceFolder = null;

        var service = fixture.Service();
        ManagedInstallBudget Preflight() => service.PreflightManagedInstall(fixture.Entry.Id, fixture.Install, fixture.Target2.Identity,
            fixture.Target3.Manifest, false, CancellationToken.None);
        if (truncated)
        {
            fixture.Fs.File.WriteAllBytes(released, archive[..^1]);
            Assert.That(() => Preflight(), Throws.TypeOf<IOException>().With.Message.Contains(released));
            Assert.That(fixture.Fs.File.ReadAllBytes(released), Is.EqualTo(archive[..^1]));
            Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
            return;
        }
        Assert.That(Preflight().NewBackup, Is.Null);
        Generation(fixture, await Apply(fixture, service, fixture.Target3, initial: false));
        Assert.That(fixture.Fs.File.Exists(released), Is.False);
        Preserved(fixture, archive);
    }

    [Test]
    public async Task InterruptedOptOut_RollbackReportsDamageToPreviousBackup()
    {
        var fixture = Create();
        await Apply(fixture);
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockBackupChoiceMade = true;
        var interrupted = fixture.Service((step, after) =>
        {
            if (step == "operation-ready:publish" && after)
                throw new IOException("Interrupted before changing the installed game.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, interrupted, fixture.Target3, initial: false));
        byte[] bytes = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        bytes[^1] ^= 1;
        fixture.Fs.File.WriteAllBytes(fixture.Archive, bytes);

        var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(recovered.ArchiveFailure, Is.TypeOf<InvalidDataException>());
        Assert.That(recovered.Release, Is.EqualTo(fixture.Target2.Identity));
        Generation(fixture, recovered);
        Preserved(fixture, bytes);
    }

    [Test]
    public async Task OptOutRetiresExistingArchiveOnlyAfterSuccessfulUpdate()
    {
        var fixture = Create();
        await Apply(fixture);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.True);
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockBackupChoiceMade = true;
        await Apply(fixture, target: fixture.Target3, initial: false);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)!.ArchiveFailure, Is.Null);
        fixture.Entry.KeepStockBackup = true;
        var needsStock = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Apply(fixture, target: fixture.Target2, initial: false));
        Assert.That(needsStock.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        await Apply(fixture, target: fixture.Target2, initial: false);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.True);
    }

    /// <summary>
    /// Existing ready operations without the new storage field reconstruct the original complete-staging plan and recover.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task LegacyReadyOperationWithoutChangedStagingFlag_RecoversOriginalPlan()
    {
        Fixture fixture = Create();
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service((name, after) =>
        {
            if (name == "operation-ready:publish" && after)
                throw new IOException("Interrupt before engine invocation.");
        })));
        JsonNode headEnvelope = JsonNode.Parse(fixture.Fs.File.ReadAllBytes(fixture.Head))!;
        JsonNode head = JsonNode.Parse(Convert.FromBase64String(headEnvelope["Payload"]!.GetValue<string>()))!;
        Guid id = head["Pending"]!.GetValue<Guid>();
        string path = fixture.Fs.Path.Combine(fixture.Fs.Path.GetDirectoryName(fixture.Head)!, $"{id:N}.json");
        JsonNode envelope = JsonNode.Parse(fixture.Fs.File.ReadAllBytes(path))!;
        JsonNode operation = JsonNode.Parse(Convert.FromBase64String(envelope["Payload"]!.GetValue<string>()))!;
        var plan = new InstallTransactionPlan(id, fixture.Install, operation["SourceRoot"]!.GetValue<string>(),
            operation["WorkRoot"]!.GetValue<string>(),
            StockBaselineManifest.FromJson(Convert.FromBase64String(operation["Current"]!.GetValue<string>())),
            StockBaselineManifest.FromJson(Convert.FromBase64String(operation["Target"]!.GetValue<string>())),
            fixture.Stock.Stock, operation["Archive"]!.Deserialize<StockBaselineFile>()!, [RETAINED], ["shared"],
            operation["ProtectedRoots"]!.Deserialize<string[]>()!);
        operation.AsObject().Remove("ChangedFileStaging");
        operation.AsObject().Remove("SparseSourceStaging");
        operation.AsObject().Remove("MovedFileUndo");
        operation.AsObject().Remove("OwnedSourceStaging");
        Put(fixture.Fs, operation["SourceRoot"]!.GetValue<string>(), RETAINED, "explicit retained bytes");
        operation["PlanDigest"] = plan.GetDigest();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(operation);
        envelope["Payload"] = Convert.ToBase64String(payload);
        envelope["Sha256"] = Digest(payload);
        fixture.Fs.File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(envelope));
        var oldOperation = new InstallTransactionEngine(fixture.Fs, _ => long.MaxValue, (name, after) =>
        {
            if (name == "install-0" && after)
                throw new IOException("Legacy complete-staging publication interrupted.");
        }, _ => { });
        Assert.Throws<IOException>(() => oldOperation.Apply(plan));
        var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(recovered.Release, Is.Null);
        Generation(fixture, recovered);
    }
}
