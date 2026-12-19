using System.Collections.Concurrent;
using System.Diagnostics;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase("cancel"), TestCase("write-error"), TestCase("replaced"), Platform("MacOsX")]
    public async Task NativeMac_InterruptedSourceCopyRemovesOnlyItsOwnFile(string fault)
    {
        using var native = new NativeLinuxFixture("-mac-partial-source");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        fixture.Entry.KeepStockBackup = false;
        var (target, stock) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(await SelectedPlan(fixture),
            fixture.Entry.Id, false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using var lease = target.StageLease;
        using var cancel = new CancellationTokenSource();
        string storage = At(fs, native.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string? output = null;
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name != "stage-source-open" || !after)
                return;
            string source = fs.Directory.GetDirectories(storage, "*-source").Single();
            output = fs.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Single();
            if (fault == "replaced")
            {
                fs.File.Move(output, At(fs, native.Root, "displaced"));
                fs.File.WriteAllText(output, "replacement bytes");
            }
            if (fault == "cancel")
                cancel.Cancel();
            else
                throw new IOException("Interrupted private source copy.");
        });

        var failure = await Assert.CatchAsync(() => coordinator.ApplyAsync(fixture.Entry.Id, target, stock,
            false, _ => { }, cancel.Token));
        Assert.That(output, Is.Not.Null);
        Assert.That(failure, Is.InstanceOf(fault == "cancel" ? typeof(OperationCanceledException) : typeof(IOException)));
        fixture.Coordinator().Reconcile(fixture.Entry.Id);
        AssertTree(fs, fixture.Install, fixture.Stock);
        if (fault == "replaced")
        {
            Assert.That(failure!.Data["PartialSourceCleanupFailure"], Is.TypeOf<InvalidDataException>());
            Assert.That(fs.File.ReadAllText(output!), Is.EqualTo("replacement bytes"));
            return;
        }
        Assert.That(failure!.Data["PartialSourceCleanupFailure"], Is.Null);
        Assert.That(fs.Directory.GetDirectories(storage, "*-source"), Is.Empty);
    }

    [Test, Platform("MacOsX")]
    public async Task NativeMac_DifferentCacheGroupBudgetsACopyAndRestoresStock()
    {
        using var native = new NativeLinuxFixture("-mac-cache-group");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
        fs.Directory.CreateDirectory(stages);

        // Exercise both peak phases without allocating gigabytes in this disposable fixture.
        const long gib = 1024L * 1024 * 1024;
        long Peak(long cache) => fixture.Preparation.EstimateSharedPeak(stages, fixture.Install, 2 * gib, gib, cache, 2 * gib);
        long direct = Peak(gib);
        long download = Peak(6 * gib);
        using var change = Process.Start(new ProcessStartInfo("chgrp", ["everyone", stages]))!;
        await change.WaitForExitAsync();
        Assert.That(change.ExitCode, Is.Zero);
        Assert.That(StockArchive.CanRenameOnLinux(stages, fixture.Install), Is.True);
        Assert.That(StockArchive.CanRenameOnLinux(stages, fixture.Install, requireSameGroup: true), Is.False);
        Assert.That(Peak(gib), Is.EqualTo(direct + 2 * gib));
        Assert.That(Peak(6 * gib), Is.EqualTo(download));

        using var services = (ServiceProvider)Services(fixture);
        var messages = new ConcurrentQueue<string>();
        await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
            fixture.Install, line => messages.Enqueue(line.English), (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(messages, Does.Not.Contain("Checking and publishing the recovery ZIP prepared during reconstruction..."));
        AssertTree(fs, fixture.Install, fixture.Target);
        Assert.That(fs.File.Exists(BackupPath(fixture)), Is.True);
        Assert.That(fs.Directory.GetDirectories(stages), Is.Empty);
        await fixture.Coordinator().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None);
        AssertTree(fs, fixture.Install, fixture.Stock);
    }
}
