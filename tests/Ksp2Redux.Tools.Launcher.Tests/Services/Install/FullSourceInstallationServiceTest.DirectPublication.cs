using System.Runtime.Versioning;
using System.Security.AccessControl;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    private const string ADDITION = "added.bin";

    /// <summary>A small addition needs one content check before mutation, on the engine's rename probe.</summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task ExternalStockRestore_OnlyReadsUnpinnedAdditionsDuringEngineStaging()
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        var fs = fixture.Fs;
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        FileStream? reader = null;
        var service = fixture.Service((step, after) =>
        {
            if (step == "operation-ready:open" && !after)
                reader?.Dispose();
            if (step != "stage-source-open" || reader is not null)
                return;
            string path = At(fs, fs.Directory.EnumerateDirectories(storage, "*-source").Single(), "obsolete.bin");
            if (fs.File.Exists(path) && fs.FileInfo.New(path).Length != 0)
            {
                reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                reader.Lock(0, 1);
            }
        });
        try
        {
            var restored = await service.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
            Assert.That(reader, Is.Not.Null);
            Generation(fixture, restored);
        }
        finally
        {
            reader?.Dispose();
        }
    }

    /// <summary>A damaged private stock addition must not prevent retry with an intact external copy.</summary>
    /// <param name="early">Whether the addition changes before staging or during publication.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public async Task ExternalStockRestore_DamagedPrivateAdditionCanRetryAfterRollback(bool early)
    {
        Fixture fixture = NativeFixture();
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        const string name = "obsolete.bin";
        var fs = fixture.Fs;
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        int index = fixture.Stock.Stock.Files.ToList().FindIndex(file => file.Path == name);
        byte[] damaged = fs.File.ReadAllBytes(At(fs, fixture.Stock.SourceRoot, name));
        damaged[0] ^= 1;
        string? privatePath = null;
        bool prepared = false;
        var interrupted = fixture.Service(engineFault: (step, after) =>
        {
            if (step == "journal-prepared:open")
                prepared = true;
            if (step == (early ? "create-work" : $"install-{index}:publish") && !after)
            {
                privatePath = At(fs, fs.Directory.EnumerateDirectories(storage, "*-source").Single(), name);
                fs.File.WriteAllBytes(privatePath, damaged);
            }
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => interrupted.UninstallToStockAsync(
            fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(privatePath, Is.Not.Null);
        Assert.That(prepared, Is.EqualTo(!early));
        var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Generation(fixture, recovered);
        var result = await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Assert.That(result.Generation.ToJson(), Is.EqualTo(fixture.Stock.Stock.ToJson()));
        Generation(fixture, result);
        Assert.That(fs.File.ReadAllBytes(privatePath!), Is.EqualTo(damaged));
    }

    /// <summary>External restore needs room for one private stock copy and one publication candidate.</summary>
    /// <param name="interrupt">Where to stop the first attempt before recovering and retrying.</param>
    /// <returns>The verification task.</returns>
    [TestCase(null)]
    [TestCase("copy")]
    [TestCase("publish")]
    [Platform("Win")]
    public async Task ExternalStockRestore_UsesOnePrivateCopyAndLeavesDonorIntact(string? interrupt)
    {
        var fixture = NativeFixture();
        var fs = fixture.Fs;
        var original = fixture.Stock.Stock;
        var files = original.Files.ToList();
        foreach (string name in new[] { "obsolete.bin", "retired/tree/owned.bin" })
        {
            var bytes = new byte[8 * 1024 * 1024];
            bytes[0] = (byte)name[0];
            fs.File.WriteAllBytes(At(fs, fixture.Stock.SourceRoot, name), bytes);
            fs.File.WriteAllBytes(At(fs, fixture.Install, name), bytes);
            files[files.FindIndex(file => file.Path == name)] = new StockBaselineFile(name, bytes.Length, Digest(bytes));
        }
        var stock = new StockBaselineManifest(original.BaselineIdentity, original.Provenance, files, original.Directories);
        fixture = fixture with { Stock = fixture.Stock with { Stock = stock, CurrentOwned = stock } };
        fixture.Preparation.Setup(service => service.VerifyStockAsync(fixture.Stock, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        fixture.Entry.KeepStockBackup = false;
        await Apply(fixture);
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;

        // Allow the journal reserve, 16 MiB of original files and one 8 MiB sibling.
        Mock.Get(fixture.Space).Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(94L * 1024 * 1024);
        if (interrupt is not null)
        {
            int first = files.FindIndex(file => file.Path == "obsolete.bin");
            string boundary = interrupt == "copy" ? "stage-source-open" : $"install-{first}:publish";
            void Stop(string step, bool after)
            {
                if (after && step == boundary)
                    throw new IOException(boundary);
            }
            var interrupted = fixture.Service(Stop, Stop);
            var failure = await Assert.ThrowsAsync<IOException>(() => interrupted.UninstallToStockAsync(
                fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
            Assert.That(failure!.Message, Is.EqualTo(boundary));
            var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
            Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(recovered.Release, Is.EqualTo(fixture.Target2.Identity));
            Assert.That(fs.File.Exists(At(fs, fixture.Install, "obsolete.bin")), Is.False);
            Generation(fixture, recovered);
        }

        var restored = await fixture.Service().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install);
        Assert.That(restored.Generation.ToJson(), Is.EqualTo(stock.ToJson()));
        Generation(fixture, restored);
        foreach (var file in stock.Files)
            Assert.That(Digest(fs.File.ReadAllBytes(At(fs, fixture.Stock.SourceRoot, file.Path))), Is.EqualTo(file.Sha256));
        Assert.That(fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fs.Directory.EnumerateDirectories(fixture.Root, "*-source", SearchOption.AllDirectories), Is.Empty);
    }

    private (Fixture Fixture, int Index) LargeAdditionFixture()
    {
        Fixture fixture = NativeFixture();
        var drive = fixture.Fs.DriveInfo.New(fixture.Fs.Path.GetPathRoot(fixture.Root)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
            Assert.Ignore("This volume does not support native read pins.");
        fixture.Entry.KeepStockBackup = false;
        var bytes = new byte[8 * 1024 * 1024];
        var release = fixture.Target2;
        fixture.Fs.File.WriteAllBytes(At(fixture.Fs, release.SourceRoot, ADDITION), bytes);
        var files = release.Manifest.Files.ToList();
        int index = files.FindIndex(file => file.Path == ADDITION);
        files[index] = new StockBaselineFile(ADDITION, bytes.Length, Digest(bytes));
        var manifest = new StockBaselineManifest(release.Manifest.BaselineIdentity, release.Manifest.Provenance,
            files, release.Manifest.Directories);
        release = release with { Manifest = manifest, Identity = release.Identity with { ManifestSha256 = Digest(manifest.ToJson()) } };
        fixture.Preparation.Setup(service => service.VerifyTargetAsync(release, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return (fixture with { Target2 = release }, index);
    }

    private static string PrivateAddition(Fixture fixture)
    {
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        return At(fixture.Fs, fixture.Fs.Directory.EnumerateDirectories(storage, "*-source").Single(), ADDITION);
    }

    private static void AssertAdditionRolledBack(Fixture fixture)
    {
        var recovered = fixture.Service().Reconcile(fixture.Entry.Id)!;
        Assert.That(recovered.TransactionResult, Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, ADDITION)), Is.False);
        Generation(fixture, recovered);
    }

    /// <summary>A verified addition can keep its read handle across a rename but a replacement gets no credit.</summary>
    /// <param name="change">A change or read conflict introduced after publication.</param>
    /// <returns>The installation task.</returns>
    [TestCase(null)]
    [TestCase("locked")]
    [TestCase("exchanged")]
    [TestCase("identical")]
    [TestCase("stream")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task DirectPublication_RechecksTheVerifiedFileIdentityAfterRename(string? change)
    {
        var (fixture, index) = LargeAdditionFixture();
        string active = At(fixture.Fs, fixture.Install, ADDITION);
        FileStream? reader = null;
        bool published = false;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "create-work" && !after)
            {
                reader = File.Open(PrivateAddition(fixture), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                reader.Lock(0, 1);
            }
            if (name == $"install-{index}:publish" && after)
            {
                using (var check = fixture.Fs.File.OpenRead(active))
                    Assert.Throws<IOException>(() => check.ReadByte());
                if (change is "exchanged" or "identical")
                {
                    fixture.Fs.File.Move(active, At(fixture.Fs, fixture.Root, "published.bin"));
                    using var replacement = fixture.Fs.File.Open(active, FileMode.CreateNew, FileAccess.Write);
                    replacement.SetLength(reader!.Length);
                    if (change == "exchanged")
                        replacement.WriteByte(42);
                }
                else
                {
                    Assert.Throws<IOException>(() => fixture.Fs.File.Open(active, FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete).Dispose());
                    if (change == "stream")
                        fixture.Fs.File.WriteAllText(active + ":late", "player");
                }
                if (change != "locked")
                    reader!.Dispose();
                published = true;
            }
            if (name == "journal-committed:open" && !after)
                Assert.Throws<IOException>(() => fixture.Fs.File.Open(active, FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete).Dispose());
        });
        try
        {
            if (change == "locked")
                await Assert.ThrowsAsync<IOException>(() => Apply(fixture, service));
            else if (change is "exchanged" or "stream")
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, service));
                if (change == "exchanged")
                    Assert.That(fixture.Fs.File.ReadAllBytes(active)[0], Is.EqualTo(42));
                else
                    Assert.That(fixture.Fs.File.ReadAllText(active + ":late"), Is.EqualTo("player"));
            }
            else
            {
                var installed = await Apply(fixture, service);
                fixture.Fs.File.Open(active, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
                Generation(fixture, installed);
            }
            Assert.That(published, Is.True);
        }
        finally
        {
            reader?.Dispose();
        }
        if (change == "locked")
            AssertAdditionRolledBack(fixture);
    }

    /// <summary>A verified large source still needs delete access before any change to the live installation.</summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task DirectPublication_StillRequiresDeleteAccessDuringStaging()
    {
        var (fixture, _) = LargeAdditionFixture();
        FileStream? reader = null;
        bool prepared = false;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "create-work" && !after)
                reader = File.Open(PrivateAddition(fixture), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (name == "journal-prepared:open")
                prepared = true;
        });
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => Apply(fixture, service));
            Assert.That(failure!.Message, Does.Contain(PrivateAddition(fixture)));
            Assert.That(prepared, Is.False);
        }
        finally
        {
            reader?.Dispose();
        }
        fixture.Fs.File.Open(PrivateAddition(fixture), FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
        AssertAdditionRolledBack(fixture);
    }

    /// <summary>Even a verified source with different access rules must be copied beside the destination.</summary>
    /// <param name="exchange">True to replace the private source before the copy is retired.</param>
    /// <returns>The installation task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task DirectPublication_StillCopiesToInheritDestinationPermissions(bool exchange)
    {
        var (fixture, index) = LargeAdditionFixture();
        bool copied = false;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "create-work" && !after)
            {
                var source = new FileInfo(PrivateAddition(fixture));
                FileSecurity access = source.GetAccessControl();
                access.SetAccessRuleProtection(true, true);
                source.SetAccessControl(access);
            }
            if (name == $"windows-candidate-{index}:write" && after)
                copied = true;
            if (exchange && name == $"install-{index}:release-stage" && !after)
                ExchangeAddition(fixture);
        });
        if (exchange)
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, service));
            Assert.That(failure!.Message, Does.Contain(PrivateAddition(fixture)));
            Assert.That(fixture.Fs.File.Exists(PrivateAddition(fixture)), Is.True);
            AssertAdditionRolledBack(fixture);
        }
        else
        {
            Generation(fixture, await Apply(fixture, service));
            var active = new FileInfo(At(fixture.Fs, fixture.Install, ADDITION));
            Assert.That(active.GetAccessControl().AreAccessRulesProtected, Is.False);
        }
        Assert.That(copied, Is.True);
    }

    /// <summary>A removed file and a new name for its bytes must not block each other's rename.</summary>
    /// <returns>The installation task.</returns>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task DirectPublication_ExcludesDuplicateDigestsAcrossRemovalAndAddition()
    {
        var (fixture, index) = LargeAdditionFixture();
        const string removed = "obsolete.bin";
        string original = At(fixture.Fs, fixture.Install, removed);
        string input = At(fixture.Fs, fixture.Target2.SourceRoot, ADDITION);
        fixture.Fs.File.Copy(input, original, true);
        fixture.Fs.File.Copy(input, At(fixture.Fs, fixture.Stock.SourceRoot, removed), true);
        var old = fixture.Stock.Stock;
        var linked = fixture.Target2.Manifest.Files[index] with { Path = removed };
        var manifest = new StockBaselineManifest(old.BaselineIdentity, old.Provenance,
            old.Files.Select(file => file.Path == removed ? linked : file), old.Directories);
        var stock = fixture.Stock with { Stock = manifest, CurrentOwned = manifest };
        fixture.Preparation.Setup(service => service.VerifyStockAsync(stock, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        fixture = fixture with { Stock = stock };
        bool checkedLinks = false;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "create-work" && !after)
            {
                string source = PrivateAddition(fixture);
                fixture.Fs.File.Delete(source);
                fixture.Fs.File.CreateHardLink(source, original);
            }
            if (name == "journal-prepared:open" && !after)
            {
                fixture.Fs.File.Open(original, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
                checkedLinks = true;
            }
        });
        Generation(fixture, await Apply(fixture, service));
        Assert.That(checkedLinks, Is.True);
        Assert.That(fixture.Fs.File.Exists(original), Is.False);
    }

    private static void ExchangeAddition(Fixture fixture)
    {
        string source = PrivateAddition(fixture);
        fixture.Fs.File.Move(source, At(fixture.Fs, fixture.Root, "original.bin"));
        fixture.Fs.File.Move(At(fixture.Fs, fixture.Target2.SourceRoot, ADDITION), source);
    }

    /// <summary>Even a byte-identical replacement has lost the verified file identity.</summary>
    /// <param name="beforeStaging">True to replace the name before staging, false to replace it just before publication.</param>
    /// <returns>The verification task.</returns>
    [TestCase(true)]
    [TestCase(false)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task DirectPublication_RejectsAnExchangedSource(bool beforeStaging)
    {
        var (fixture, index) = LargeAdditionFixture();
        bool prepared = false;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "journal-prepared:open")
                prepared = true;
            if (!after && name == (beforeStaging ? "create-work" : $"install-{index}:publish"))
                ExchangeAddition(fixture);
        });
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, service));
        Assert.That(failure!.Message, Does.Contain(PrivateAddition(fixture)));
        Assert.That(prepared, Is.EqualTo(!beforeStaging));
        AssertAdditionRolledBack(fixture);
    }

    /// <summary>Unconsumed additions deny writers until cancellation and are closed before undo begins.</summary>
    /// <returns>The rollback task.</returns>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task DirectPublication_ReleasesTheVerifiedSourceBeforeCancellationUndo()
    {
        var (fixture, _) = LargeAdditionFixture();
        using var cancellation = new CancellationTokenSource();
        bool recovered = false;
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "install-0:publish" && after)
            {
                string source = PrivateAddition(fixture);
                Assert.Throws<IOException>(() => fixture.Fs.File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
                cancellation.Cancel();
            }
            if (name == "recovery-rollingback:open" && !after)
            {
                fixture.Fs.File.Open(PrivateAddition(fixture), FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
                recovered = true;
            }
        });
        var failure = await Assert.CatchAsync<OperationCanceledException>(() => Apply(fixture, service, ct: cancellation.Token));
        Assert.That(failure!.Data["TransactionRecoveryResult"], Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(recovered, Is.True);
        AssertAdditionRolledBack(fixture);
    }
}
