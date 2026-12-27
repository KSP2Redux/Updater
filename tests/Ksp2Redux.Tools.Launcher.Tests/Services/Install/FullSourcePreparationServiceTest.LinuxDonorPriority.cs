using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    /// <summary>
    /// Prefer the local archive, then an independent verified folder, then another profile's archive.
    /// </summary>
    /// <param name="scenario">The available stock sources and requested operation.</param>
    /// <returns>The verification task.</returns>
    [TestCase("repair"), TestCase("update"), TestCase("local")]
    [TestCase("missing"), TestCase("incomplete"), TestCase("incomplete-update"), TestCase("overlap")]
    [TestCase("missing-input"), TestCase("missing-directory"), TestCase("wrong-store")]
    [Platform("Linux")]
    public async Task LinuxDonorPriority_UsesSelectedFolderBeforeAnotherProfilesArchive(string scenario)
    {
        using var native = new NativeLinuxFixture($"-donor-priority-{scenario}");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native, liveBundle: true);
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = scenario == "local";
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        string archive = BackupPath(fixture);
        if (scenario != "local")
        {
            string other = At(fs, native.Root, "other");
            fs.Directory.CreateDirectory(other);
            fixture.Config.Ksp2Installs.Insert(0, new Ksp2InstallEntry { ExePath = At(fs, other, Ksp2Install.KSP2_EXE_NAME) });
            archive = At(fs, other, "uninstall.zip");
            var stock = FullSourceInstallationService.ObserveLinuxStockPermissions(fs, new InstallTransactionEngine(fs),
                fixture.Stock, fixture.StockRoot, CancellationToken.None);
            await new StockArchive(fs, new ZipFileService(fs)).CreateAsync(fixture.StockRoot, archive, stock);
        }
        byte[] before = fs.File.ReadAllBytes(archive);

        string cache = At(fs, fixture.Storage, "full-source-preparation-v1");
        string selected = fixture.StockRoot;
        if (scenario == "missing")
            selected = At(fs, native.Root, "missing");
        // Repair only needs the bundle and patch inputs. An update still checks the full donor.
        if (scenario is "incomplete" or "incomplete-update")
            fs.File.Delete(At(fs, selected, WEM));
        if (scenario == "missing-input")
            fs.File.Delete(At(fs, selected, BUNDLE));
        if (scenario == "missing-directory")
            fs.Directory.Delete(At(fs, selected, "empty"));
        if (scenario == "wrong-store")
            fs.File.WriteAllText(At(fs, selected, Ksp2Install.KSP2_EXE_NAME), "wrong executable");
        if (scenario == "overlap")
        {
            selected = At(fs, cache, "donor");
            CopyTree(fs, fixture.StockRoot, selected, fixture.Stock);
        }
        fixture.Entry.StockSourceFolder = selected;
        bool repair = scenario is not ("update" or "incomplete-update");
        var target = repair ? fixture.Target : PublishLinuxBundleUpdate(fixture);
        if (repair)
            fs.File.Delete(At(fs, fixture.Install, BUNDLE));

        bool overlay = scenario is "repair" or "update" or "incomplete";
        int restores = 0;
        bool inspected = false;
        await service.ApplyToFolder(await SelectedPlan(fixture, repair), fixture.Install, message =>
        {
            if (message == LocalizationService.Default.Message("Install.Preparation.RestoringPrepatchCopy"))
                ++restores;
            if (message != LocalizationService.Default.Message("Install.Preparation.ReleasePacks"))
                return;
            if (overlay)
                Assert.That(fs.Directory.GetFiles(cache, fs.Path.GetFileName(BUNDLE), SearchOption.AllDirectories), Is.Empty);
            inspected = true;
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(inspected, Is.True);
        Assert.That(restores, Is.EqualTo(overlay ? 0 : 1));
        Assert.That(fs.File.ReadAllBytes(archive), Is.EqualTo(before));
        Assert.That(fs.File.Exists(At(fs, selected, Ksp2Install.PrepatchMarker)), Is.False);
        AssertTree(fs, fixture.Install, target);
    }

    /// <summary>
    /// A repair can consume a subset of an independent donor. It never makes that donor a recovery source.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Linux")]
    public async Task LinuxDonorPriority_PartialSourceCanRepairButCannotReplaceStockOrCreateABackup()
    {
        using var native = new NativeLinuxFixture("-partial-repair-donor");
        var fixture = await CreateLinuxPrepatchFixtureAsync(native, liveBundle: true);
        fixture.Entry.KeepStockBackup = false;
        var fs = fixture.Fs;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        string unused = At(fs, fixture.StockRoot, WEM);
        fs.File.Delete(unused);
        fs.File.Delete(At(fs, fixture.Install, BUNDLE));
        var repair = await SelectedPlan(fixture, repair: true);
        await service.ApplyToFolder(repair, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(fs.File.Exists(unused), Is.False);
        var restore = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Coordinator()
            .UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
        Assert.That(restore!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));

        fixture.Entry.KeepStockBackup = true;
        fixture.Requests.Clear();
        var backup = await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyToFolder(repair,
            fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(backup!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(fixture.Requests, Is.Empty);
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.False);
        AssertTree(fs, fixture.Install, fixture.Target);
    }
}
