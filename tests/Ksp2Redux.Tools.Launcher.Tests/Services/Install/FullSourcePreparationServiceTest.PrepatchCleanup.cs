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
        Assert.That(fs.File.ReadAllBytes(At(fs, fixture.StockRoot, first.Path)), Is.EqualTo(original));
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
