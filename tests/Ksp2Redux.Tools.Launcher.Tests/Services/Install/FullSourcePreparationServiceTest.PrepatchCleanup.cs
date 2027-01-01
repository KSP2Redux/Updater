using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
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
        var copied = fixture.Stock.Files.TakeWhile(file => file != changed).ToArray();
        string summary = $"Cleanup operation=source-tree root=\"{stage}\" removedFiles={copied.Length} removedBytes={copied.Sum(file => file.Length)} complete=True";
        Assert.That(fixture.CleanupMessages, Does.Contain(summary));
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
        var removed = fixture.Stock.Files.Where(file => file.Path != changed).ToArray();
        Assert.That(fixture.CleanupMessages, Does.Contain(
            $"Cleanup operation=baseline-cache root=\"{cache}\" removedFiles={removed.Length} removedBytes={removed.Sum(file => file.Length)} complete=False"));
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
