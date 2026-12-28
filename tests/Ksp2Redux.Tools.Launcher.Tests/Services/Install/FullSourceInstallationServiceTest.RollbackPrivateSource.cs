using Ksp2Redux.Tools.Common.Transactions;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    private static async Task<byte[]> CorruptPrivateAdditionAsync(Fixture fixture)
    {
        int index = fixture.Target2.Manifest.Files.ToList().FindIndex(file => file.Path == ADDITION);
        byte[] damaged = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Target2.SourceRoot, ADDITION));
        damaged[0] ^= 1;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == $"install-{index}:publish" && !after)
                fixture.Fs.File.WriteAllBytes(PrivateAddition(fixture), damaged);
        });

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, service));
        Assert.That(failure!.Message, Does.Contain(PrivateAddition(fixture)));
        Assert.That(fixture.Fs.File.ReadAllBytes(PrivateAddition(fixture)), Is.EqualTo(damaged));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ADDITION)), Is.False);
        return damaged;
    }

    [Test, Platform("Win")]
    public async Task DirectPublication_CancellingAfterPreparationAllowsRetryWithADamagedPrivateFile()
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        using var cancellation = new CancellationTokenSource();
        string? source = null;
        byte[] damaged = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Target2.SourceRoot, ADDITION));
        damaged[0] ^= 1;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name != "journal-prepared:flush" || !after)
                return;
            source = PrivateAddition(fixture);
            fixture.Fs.File.WriteAllBytes(source, damaged);
            cancellation.Cancel();
        });
        await Assert.CatchAsync<OperationCanceledException>(() => Apply(fixture, service, ct: cancellation.Token));
        Assert.That(source, Is.Not.Null);
        var restored = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(restored.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Generation(fixture, restored);
        var installed = await Apply(fixture, initial: false);
        Assert.That(installed.TransactionResult, Is.EqualTo(InstallTransactionResult.Committed));
        Generation(fixture, installed);
        Assert.That(fixture.Fs.File.ReadAllBytes(source!), Is.EqualTo(damaged));
    }

    /// <summary>
    /// A failed first conversion has no release to repair. A fresh download can replace the restored stock game.
    /// </summary>
    /// <param name="interrupt">True to stop after publishing rollback and before the first cleanup attempt.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public async Task DirectPublication_DamagedPrivateAdditionAllowsFreshRetryAsync(bool interrupt)
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        byte[] damaged = await CorruptPrivateAdditionAsync(fixture);
        string source = PrivateAddition(fixture);
        if (interrupt)
        {
            var recovering = fixture.Service((name, after) =>
            {
                if (name == "catalog-ownership:publish" && after)
                    throw new IOException("Interrupted just after publishing rollback.");
            });
            Assert.Throws<IOException>(() => recovering.Reconcile(fixture.Entry.Id));
        }

        var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(recovered.Release, Is.Null);
        Assert.That(recovered.ArchiveFailure, Is.Null);
        Assert.That(recovered.Generation.ToJson(), Is.EqualTo(fixture.Stock.Stock.ToJson()));
        Generation(fixture, recovered);
        string work = LastWork(fixture);
        Dictionary<string, string> evidence = PreviousPayloads(fixture, work);
        Assert.That(evidence, Does.ContainKey(At(fixture.Fs, work, "recovery")));
        if (!interrupt)
        {
            // Explicit cleanup must still report why the original payloads cannot be retired.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None));
        }

        var fresh = fixture.Target2 with { SourceRoot = At(fixture.Fs, fixture.Root, "redownload") };
        foreach (string directory in fresh.Manifest.Directories)
        {
            fixture.Fs.Directory.CreateDirectory(At(fixture.Fs, fresh.SourceRoot, directory));
        }
        foreach (var file in fresh.Manifest.Files)
        {
            fixture.Fs.File.Copy(At(fixture.Fs, fixture.Target2.SourceRoot, file.Path), At(fixture.Fs, fresh.SourceRoot, file.Path));
        }
        fixture.Preparation.Setup(service => service.VerifyTargetAsync(fresh, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        if (!interrupt)
        {
            string downloaded = At(fixture.Fs, fresh.SourceRoot, ADDITION);
            fixture.Fs.File.WriteAllBytes(downloaded, damaged);
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, target: fresh, initial: false));
            Assert.That(LastWork(fixture), Is.EqualTo(work));
            fixture.Fs.File.Copy(At(fixture.Fs, fixture.Target2.SourceRoot, ADDITION), downloaded, true);
        }
        var installed = await Apply(fixture, target: fresh, initial: false);
        Assert.That(installed.TransactionResult, Is.EqualTo(InstallTransactionResult.Committed));
        Assert.That(installed.Release, Is.EqualTo(fresh.Identity));
        Assert.That(LastWork(fixture), Is.Not.EqualTo(work));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fixture.Fs.File.ReadAllBytes(source), Is.EqualTo(damaged));
        foreach ((string path, string digest) in evidence)
        {
            Assert.That(Digest(fixture.Fs.File.ReadAllBytes(path)), Is.EqualTo(digest), path);
        }
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, work, "payload-retirement.complete")), Is.False);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, LastWork(fixture), "payload-retirement.complete")), Is.True);
        Generation(fixture, installed);
    }

    /// <summary>
    /// A separate conflict introduced after recovery must still block the next transaction.
    /// </summary>
    /// <param name="conflict">The path changed after the rollback was published.</param>
    /// <returns>The verification task.</returns>
    [TestCase("original")]
    [TestCase("addition")]
    [TestCase("retained")]
    [TestCase("replacement")]
    [TestCase("foreign")]
    [TestCase("stream")]
    [TestCase("undo")]
    [TestCase("journal")]
    [TestCase("completion")]
    [TestCase("active")]
    [TestCase("archive")]
    [Platform("Win")]
    public async Task DirectPublication_DamagedPrivateAdditionRejectsOtherConflictsAsync(string conflict)
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = conflict == "archive";
        byte[] damaged = await CorruptPrivateAdditionAsync(fixture);
        string source = PrivateAddition(fixture);
        string? changed = null;
        var recovering = fixture.Service(engineFault: (name, after) =>
        {
            if (!after || name != "retirement-intent:publish")
                return;
            string work = LastWork(fixture);
            string stage = fixture.Fs.Path.GetDirectoryName(source)!;
            changed = conflict switch
            {
                "original" => At(fixture.Fs, fixture.Install, BUNDLE),
                "addition" => At(fixture.Fs, fixture.Install, ADDITION),
                "retained" => At(fixture.Fs, fixture.Install, RETAINED),
                "replacement" => At(fixture.Fs, stage, BUNDLE),
                "foreign" => At(fixture.Fs, stage, "unknown.bin"),
                "stream" => $"{source}:player-data",
                "undo" => fixture.Fs.Directory.EnumerateFiles(At(fixture.Fs, work, "undo")).First(),
                "journal" => At(fixture.Fs, work, "recovery"),
                "completion" => At(fixture.Fs, work, "payload-retirement.complete"),
                "active" => At(fixture.Fs, fixture.Install, ".redux-transaction.active"),
                "archive" => fixture.Archive,
                _ => throw new ArgumentOutOfRangeException(nameof(conflict))
            };
            fixture.Fs.File.WriteAllText(changed, USER_BYTES);
        });

        Assert.Throws<InvalidDataException>(() => recovering.Reconcile(fixture.Entry.Id));
        Assert.That(changed, Is.Not.Null);
        byte[] head = fixture.Fs.File.ReadAllBytes(fixture.Head);
        if (conflict is "archive" or "active")
            await Assert.ThrowsAsync<IOException>(() => Apply(fixture, initial: false));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, initial: false));
        Assert.That(fixture.Fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
        Assert.That(fixture.Fs.File.ReadAllBytes(source), Is.EqualTo(damaged));
        Assert.That(fixture.Fs.File.ReadAllText(changed!), Is.EqualTo(USER_BYTES));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, UNKNOWN)), Is.EqualTo(USER_BYTES));
    }
}
