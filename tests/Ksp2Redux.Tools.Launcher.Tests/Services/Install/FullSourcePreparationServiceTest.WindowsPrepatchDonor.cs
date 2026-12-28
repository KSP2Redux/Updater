using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [Test, Platform("Win")]
    public async Task WindowsPrepatchDonor_SkipsLockedUnusedFileOnlyForOverlayInputs()
    {
        using var native = new NativeLinuxFixture("-selected-prepatch-inputs");
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        var descriptor = fixture.Patch.FullSource!;
        var prepatch = ReleaseManifestValidator.GetPrepatchBaseline(descriptor)!;
        var recipe = new StockBaselineManifest(prepatch.BaselineIdentity, prepatch.Provenance,
            prepatch.Files.Where(file => file.Path == SHARED), prepatch.Directories);
        var (complete, _) = await fixture.Preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, null,
            CancellationToken.None, installationId: fixture.Entry.Id);
        Assert.That(complete.Projected, Is.False);

        // No other copy can supply the missing stock file. Falling back to the publisher's
        // stock definition would also lose the identity derived from the chosen folder.
        fs.File.Delete(At(fs, fixture.Install, WEM));
        using var held = fs.File.Open(At(fs, fixture.StockRoot, WEM), FileMode.Open, FileAccess.Read, FileShare.None);
        var (source, distribution) = await fixture.Preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, null,
            CancellationToken.None, installationId: fixture.Entry.Id, recipeInputs: recipe);
        Assert.That(source.Root, Is.EqualTo(fixture.StockRoot));
        Assert.That(source.Projected, Is.True);
        Assert.That(source.Contract.BaselineIdentity, Is.EqualTo(complete.Contract.BaselineIdentity));
        Assert.That(source.Contract.Files, Is.EqualTo(complete.Contract.Files));
        Assert.That(distribution, Is.EqualTo("Portable"));

        // Carrying the complete contract cannot turn an overlay input into a full stock admission.
        var missing = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, source,
                CancellationToken.None, installationId: fixture.Entry.Id));
        Assert.That(missing.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
    }

    [TestCase(SHARED)]
    [TestCase(Ksp2Install.KSP2_EXE_NAME)]
    [TestCase("KSP2_x64_Data/globalgamemanagers")]
    [Platform("Win")]
    public async Task WindowsPrepatchDonor_RejectsChangedRequiredOriginal(string path)
    {
        using var native = new NativeLinuxFixture("-selected-prepatch-mismatch");
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        var descriptor = fixture.Patch.FullSource!;
        var prepatch = ReleaseManifestValidator.GetPrepatchBaseline(descriptor)!;
        var recipe = new StockBaselineManifest(prepatch.BaselineIdentity, prepatch.Provenance,
            prepatch.Files.Where(file => file.Path == SHARED), prepatch.Directories);
        fs.File.Delete(At(fs, fixture.Install, path));
        string donorFile = At(fs, fixture.StockRoot, path);
        byte[] changed = fs.File.ReadAllBytes(donorFile);
        changed[0] ^= 0xff;
        fs.File.WriteAllBytes(donorFile, changed);

        var missing = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, null,
                CancellationToken.None, installationId: fixture.Entry.Id, recipeInputs: recipe));
        Assert.That(missing.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(fs.File.ReadAllBytes(donorFile), Is.EqualTo(changed));
    }

    [Test, Platform("Win")]
    public async Task WindowsPrepatchDonor_RepairLeavesUnrelatedBytesAndCannotBackUpOrRestoreIncompleteStock()
    {
        using var native = new NativeLinuxFixture("-selected-prepatch-repair");
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = false;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        async Task Apply(bool repair) => await service.ApplyToFolder(await SelectedPlan(fixture, repair),
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        await Apply(false);

        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        fs.File.Delete(At(fs, fixture.Install, SHARED));
        string unused = At(fs, fixture.StockRoot, WEM);
        byte[] changed = fs.File.ReadAllBytes(unused);
        changed[0] ^= 0xff;
        fs.File.WriteAllBytes(unused, changed);
        using (fs.File.Open(unused, FileMode.Open, FileAccess.Read, FileShare.None))
            await Apply(true);
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.False);

        var uninstall = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Coordinator().UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(uninstall.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        fixture.Entry.KeepStockBackup = true;
        var backup = await Assert.ThrowsAsync<InvalidDataException>(() => Apply(true));
        Assert.That(backup.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.False);
        foreach (var file in fixture.Stock.Files)
        {
            string expected = file.Path == WEM ? Digest(changed) : file.Sha256;
            Assert.That(Digest(fs.File.ReadAllBytes(At(fs, fixture.StockRoot, file.Path))), Is.EqualTo(expected), file.Path);
        }
        Assert.That(fs.File.Exists(At(fs, fixture.StockRoot, Ksp2Install.PrepatchMarker)), Is.False);
        AssertTree(fs, fixture.Install, fixture.Target);
    }
}
