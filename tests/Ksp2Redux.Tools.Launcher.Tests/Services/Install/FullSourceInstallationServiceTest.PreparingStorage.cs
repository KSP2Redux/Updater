using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    /// <summary>A missing historical ZIP does not own the private stock copy used for a later restore.</summary>
    /// <param name="usePrivateCopy">Whether the player selects the old temporary folder as the new source.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExternalStockRestore_MissingOldBackupRetriesWithoutLeakingOrConsumingDonor(bool usePrivateCopy)
    {
        Fixture fixture = Create();
        await Apply(fixture);
        fixture.Fs.File.Delete(fixture.Archive);
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        var interrupted = fixture.Service(usePrivateCopy ? InterruptBeforeReady : InterruptAfterReady);
        await Assert.ThrowsAsync<IOException>(() => interrupted.UninstallToStockAsync(
            fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        string storage = At(fixture.Fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string staged = fixture.Fs.Directory.EnumerateDirectories(storage, "*-source").Single();
        var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(recovered.ArchiveFailure, Is.Not.Null);
        Generation(fixture, recovered);
        if (usePrivateCopy)
        {
            fixture.Entry.StockSourceFolder = staged;
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service().UninstallToStockAsync(
                fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
            Assert.That(failure!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
            foreach (var file in fixture.Stock.Stock.Files)
                Assert.That(Digest(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, staged, file.Path))), Is.EqualTo(file.Sha256));
            fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        }
        var restored = await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Generation(fixture, restored);
        Assert.That(fixture.Fs.Directory.Exists(staged), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
    }

    /// <summary>An interrupted external restore retires only independently verified original game files.</summary>
    /// <param name="changed">Whether a staged file was replaced after the interruption.</param>
    /// <param name="committed">Whether the original game was already published.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task InterruptedExternalRestore_RetiresOnlyVerifiedStock(bool changed, bool committed)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        await Apply(fixture);
        var interrupted = fixture.Service(committed ? (step, after) =>
        {
            if (step == "catalog-ownership:publish" && after)
                throw new IOException("Interrupted after stock publication.");
        } : InterruptBeforeReady);
        await Assert.ThrowsAsync<IOException>(() =>
            interrupted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        string storage = At(fixture.Fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string staged = fixture.Fs.Directory.EnumerateDirectories(storage, "*-source").Single();
        if (changed)
            Put(fixture.Fs, staged, BUNDLE, USER_BYTES);

        var restarted = fixture.Service();
        Generation(fixture, await restarted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(restarted.HasCatalog(fixture.Install), Is.False);
        Assert.That(fixture.Fs.Directory.Exists(staged), Is.EqualTo(changed));
        if (changed)
        {
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, staged, BUNDLE)), Is.EqualTo(USER_BYTES));
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, staged, Ksp2Install.KSP2_EXE_NAME)), Is.True);
        }
    }

    [Test, Platform("Win")]
    public async Task WindowsPreparationRollbackRetiresItsVerifiedSource()
    {
        Fixture fixture = NativeFixture();
        await Apply(fixture);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        string storage = At(fixture.Fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        var interrupted = fixture.Service(InterruptBeforeReady);

        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, interrupted, fixture.Target3, initial: false));
        string source = fixture.Fs.Directory.EnumerateDirectories(storage, "*-source").Single();
        string file = fixture.Fs.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).First();
        byte[] contents = fixture.Fs.File.ReadAllBytes(file);

        FullSourceInstallationStatus recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(recovered.Release, Is.EqualTo(fixture.Target2.Identity));
        Assert.That(fixture.Fs.Directory.Exists(source), Is.False);
        Preserved(fixture, archive);
        Generation(fixture, await Apply(fixture, target: fixture.Target3, initial: false));
        Assert.That(fixture.Fs.Directory.EnumerateDirectories(storage, "*-source"), Is.Empty);

        fixture.Fs.Directory.CreateDirectory(fixture.Fs.Path.GetDirectoryName(file)!);
        fixture.Fs.File.WriteAllBytes(file, contents);
        await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None);
        Assert.That(fixture.Fs.File.ReadAllBytes(file), Is.EqualTo(contents));
    }

    [Test]
    public async Task WindowsStartupRetiresEarlierPreparingSourcesWithVerifiableContents()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        string storage = At(fixture.Fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        var engineFault = (string name, bool after) =>
        {
            if (name == "retirement-delete-file" && !after)
                throw new IOException("Interruption before deleting a source file.");
        };
        var interrupted = fixture.Service(InterruptBeforeReady, engineFault);
        var retained = new List<string>();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, interrupted, fixture.Target3, initial: false));
            Assert.That(interrupted.Reconcile(fixture.Entry.Id)!.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
            string source = fixture.Fs.Directory.EnumerateDirectories(storage, "*-source").Single(path => !retained.Contains(path));
            retained.Add(source);
        }

        string changed = retained[0];
        Put(fixture.Fs, changed, "foreign.bin", USER_BYTES);
        string malformed = retained[1];
        string operation = At(fixture.Fs, fixture.Fs.Path.GetDirectoryName(fixture.Head)!,
            fixture.Fs.Path.GetFileName(malformed)[..32] + ".json");
        byte[] invalidManifest = "{}"u8.ToArray();
        Rewrite(fixture, operation, journal =>
        {
            journal["Target"] = Convert.ToBase64String(invalidManifest);
            journal["ReleaseManifest"] = Convert.ToBase64String(invalidManifest);
            journal["Release"]!["ManifestSha256"] = Digest(invalidManifest);
        });
        string unowned = At(fixture.Fs, storage, $"{Guid.NewGuid():N}-source");
        fixture.Fs.Directory.CreateDirectory(unowned);
        Put(fixture.Fs, unowned, "foreign.bin", USER_BYTES);
        var overlap = new Ksp2InstallEntry
        {
            Name = "Overlapping profile", ExePath = At(fixture.Fs, retained[2], Ksp2Install.KSP2_EXE_NAME)
        };
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        var restarted = fixture.Service(cleanup: queue);

        fixture.Configuration.Config.Ksp2Installs.Add(overlap);
        await restarted.QueueStartupPayloadRetirementAsync(Task.CompletedTask);
        await queue.ForInstallation(fixture.Entry.Id);
        Assert.That(fixture.Fs.Directory.EnumerateDirectories(storage, "*-source"), Is.EquivalentTo(retained.Append(unowned)));

        fixture.Configuration.Config.Ksp2Installs.Remove(overlap);
        await restarted.QueueStartupPayloadRetirementAsync(Task.CompletedTask);
        await queue.ForInstallation(fixture.Entry.Id);

        Assert.That(fixture.Fs.Directory.EnumerateDirectories(storage, "*-source"), Is.EquivalentTo(new[] { changed, malformed, unowned }));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, changed, "foreign.bin")), Is.EqualTo(USER_BYTES));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, unowned, "foreign.bin")), Is.EqualTo(USER_BYTES));
        Preserved(fixture, archive);
    }

    private static void InterruptBeforeReady(string boundary, bool after)
    {
        if (boundary == "operation-ready:publish" && !after)
            throw new IOException("Interruption after source staging.");
    }
}
