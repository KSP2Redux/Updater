using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase("cancel"), TestCase("failure"), TestCase("exists"), TestCase("replaced"), TestCase("link"), TestCase("unexpected")]
    [Platform("Linux,MacOsX")]
    public async Task PrepatchCopy_OnlyTheDirectoryCreatedByThisJobCanBeRemoved(string fault)
    {
        using var native = new NativeLinuxFixture("-cancel-copy");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var fs = native.FileSystem;
        var source = new FullSourcePreparationService.RecipeSource(fixture.Stock, fixture.StockRoot);
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        string stage = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        string stale = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        string file = fixture.Stock.Files.First().Path;
        Put(fs, stale, file, [11]);
        if (fault == "exists")
            Put(fs, stage, file, [12]);
        using var stop = new CancellationTokenSource();
        Task Prepare() => fixture.Preparation.PreparePrepatchWorkingCopyAsync(source, stage, stop.Token, _ =>
        {
            if (fault == "replaced")
                fs.Directory.Move(stage, stage + "-moved");
            if (fault == "link")
            {
                fs.Directory.Move(stage, stage + "-moved");
                fs.Directory.CreateSymbolicLink(stage, stale);
            }
            else
                Put(fs, stage, file, [12]);
            if (fault == "unexpected")
                Put(fs, stage, "unrelated.txt", [13]);
            if (fault == "failure")
                throw new IOException("Copy failed");
            stop.Cancel();
        });
        if (fault is "failure" or "exists")
            await Assert.ThrowsAsync<IOException>(Prepare);
        else
            await Assert.CatchAsync<OperationCanceledException>(Prepare);
        Assert.That(fs.File.ReadAllBytes(At(fs, stale, file)), Is.EqualTo(new byte[] { 11 }));
        if (fault is "cancel" or "failure")
            Assert.That(fs.Directory.Exists(stage), Is.False);
        if (fault == "unexpected")
            Assert.That(fs.File.ReadAllBytes(At(fs, stage, "unrelated.txt")), Is.EqualTo(new byte[] { 13 }));
        if (fault is "exists" or "replaced" or "unexpected")
            Assert.That(fs.File.ReadAllBytes(At(fs, stage, file)), Is.EqualTo(new byte[] { 12 }));
        AssertTree(fs, fixture.StockRoot, fixture.Stock);
    }

    [TestCase(false), TestCase(true), Platform("Linux,MacOsX")]
    public async Task PrepatchCopy_InterruptedRepairImmediatelyDiscardsItsUnpackedArchive(bool cancel)
    {
        using var native = new NativeLinuxFixture("-cancel-repair");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var fs = native.FileSystem;
        using var services = (ServiceProvider)Services(fixture);
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        byte[] backup = fs.File.ReadAllBytes(BackupPath(fixture));
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        using var stop = new CancellationTokenSource();
        var plan = await SelectedPlan(fixture, repair: true);
        string? stage = null;
        Task Prepare() => fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id, true,
            null, stop.Token, (_, _) => { }, line =>
            {
                if (line != LocalizationService.Default.Message("Install.Preparation.VerifyingPrepatch"))
                    return;
                stage = fs.Directory.GetDirectories(cache, "prepatch-*").Single();
                fs.File.WriteAllText(At(fs, stage, WEM), "partial output");
                if (!cancel)
                    throw new IOException("Interrupted before publication");
                stop.Cancel();
            });
        if (cancel)
            await Assert.CatchAsync<OperationCanceledException>(Prepare);
        else
            await Assert.ThrowsAsync<IOException>(Prepare);
        Assert.That(stage, Is.Not.Null);
        Assert.That(fs.Directory.Exists(stage!), Is.False);
        Assert.That(fs.File.ReadAllBytes(BackupPath(fixture)), Is.EqualTo(backup));
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    [Test]
    public async Task WindowsPrepatchCopyFailureRemovesTheVerifiedWorkingCopy()
    {
        Fixture fixture = Create();
        var fs = fixture.Fs;
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        string stage = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        var first = fixture.Stock.Files.First();
        var changed = fixture.Stock.Files.Last();
        byte[] original = fs.File.ReadAllBytes(At(fs, fixture.StockRoot, first.Path));
        Put(fs, fixture.StockRoot, changed.Path, []);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.PreparePrepatchWorkingCopyAsync(
                new FullSourcePreparationService.RecipeSource(fixture.Stock, fixture.StockRoot), stage, CancellationToken.None));

        Assert.That(fs.Directory.Exists(stage), Is.False);
        Assert.That(fs.File.ReadAllBytes(At(fs, fixture.StockRoot, first.Path)), Is.EqualTo(original));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidPrepatchIsReplacedOnlyAfterRebuildingAndUnknownFilesSurvive(bool corrupt)
    {
        var fixture = Create();
        var fs = fixture.Fs;
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        string published = At(fs, cache, $"baselines/{Digest(fixture.Stock.ToJson())}");
        string staging = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        CopyTree(fs, fixture.StockRoot, published, fixture.Stock);
        var file = fixture.Stock.Files.First(f => f.Length > 0);
        string path = At(fs, published, file.Path);
        var log = new List<string>();
        Task<bool> Reusable() => fixture.Preparation.CanReusePrepatchAsync(fixture.Stock, fixture.Stock,
            message => log.Add(message.English), CancellationToken.None);

        Assert.That(await Reusable(), Is.True);
        if (corrupt)
        {
            var bytes = fs.File.ReadAllBytes(path);
            bytes[0] ^= 1;
            fs.File.WriteAllBytes(path, bytes);
            Put(fs, published, "unknown.bin", [42]);
        }
        else
            fs.File.Delete(path);
        Assert.That(await Reusable(), Is.False);
        Assert.That(log, Has.Some.Contains(file.Path));
        Assert.That(fs.Directory.Exists(published), Is.True);

        CopyTree(fs, fixture.StockRoot, staging, fixture.Stock);
        Task Publish() => fixture.Preparation.PublishPrepatchAsync(staging, fixture.Stock,
            message => log.Add(message.English), CancellationToken.None);
        fs.File.Delete(At(fs, staging, file.Path));
        await Assert.ThrowsAsync<InvalidDataException>(Publish);
        Assert.That(fs.Directory.Exists(published), Is.True);
        Assert.That(fs.File.Exists(path), Is.EqualTo(corrupt));
        fs.File.Copy(At(fs, fixture.StockRoot, file.Path), At(fs, staging, file.Path));
        await Publish();
        Assert.That(await Reusable(), Is.True);
        AssertTree(fs, published, fixture.Stock);
        var leftovers = fs.Directory.GetDirectories(cache, "prepatch-*");
        if (corrupt)
            Assert.That(fs.File.ReadAllBytes(At(fs, leftovers.Single(), "unknown.bin")), Is.EqualTo(new byte[] { 42 }));
        else
            Assert.That(leftovers, Is.Empty);
    }

    [Test]
    public async Task RetiringAnOlderCacheReclaimsVerifiedFilesBesideUnknownOrChangedFiles()
    {
        var fixture = Create();
        var fs = fixture.Fs;
        string cache = At(fs, fixture.Storage, $"full-source-preparation-v1/baselines/{Digest(fixture.Stock.ToJson())}");
        CopyTree(fs, fixture.StockRoot, cache, fixture.Stock);
        string changed = fixture.Stock.Files.First().Path;
        Put(fs, cache, changed, [123]);
        Put(fs, cache, "private.txt", [12]);
        await fixture.Preparation.RetireCachedInputsAsync(fixture.Stock, null);
        Assert.That(fs.File.ReadAllBytes(At(fs, cache, changed)), Is.EqualTo(new byte[] { 123 }));
        Assert.That(fs.File.ReadAllBytes(At(fs, cache, "private.txt")), Is.EqualTo(new byte[] { 12 }));
        Assert.That(fs.Directory.GetFiles(cache, "*", SearchOption.AllDirectories), Has.Length.EqualTo(2));
    }

    [Test]
    public void WindowsPrepatchSweepRetiresOnlyByteVerifiedOrphans()
    {
        Fixture fixture = Create();
        var fs = fixture.Fs;
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        string orphan = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        string mixed = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        string changed = At(fs, cache, $"prepatch-{Guid.NewGuid():N}");
        string unknown = At(fs, cache, "prepatch-manual-copy");
        string published = At(fs, cache, $"baselines/{Digest(fixture.Stock.ToJson())}");
        var file = fixture.Stock.Files.First();
        byte[] original = fs.File.ReadAllBytes(At(fs, fixture.StockRoot, file.Path));
        foreach (string path in new[] { orphan, mixed, unknown, published })
            Put(fs, path, file.Path, original);
        Put(fs, mixed, "unrecognized.bin", [1]);
        Put(fs, changed, file.Path, new byte[original.Length]);

        fixture.Preparation.DiscardVerifiedPrepatchCopies(fixture.Stock, CancellationToken.None);

        Assert.That(fs.Directory.Exists(orphan), Is.False);
        Assert.That(fs.File.Exists(At(fs, mixed, file.Path)), Is.True);
        Assert.That(fs.File.Exists(At(fs, mixed, "unrecognized.bin")), Is.True);
        Assert.That(fs.File.Exists(At(fs, changed, file.Path)), Is.True);
        Assert.That(fs.File.Exists(At(fs, unknown, file.Path)), Is.True);
        Assert.That(fs.File.Exists(At(fs, published, file.Path)), Is.True);
    }
}
