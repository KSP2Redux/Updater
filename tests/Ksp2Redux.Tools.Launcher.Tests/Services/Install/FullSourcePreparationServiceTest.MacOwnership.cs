using System.Collections.Concurrent;
using System.Diagnostics;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [Test, Platform("MacOsX")]
    public async Task NativeMac_MovedGameWithMismatchedGroupIsRejectedBeforeLegacyRemoval()
    {
        using var native = new NativeLinuxFixture("-mac-moved-game");
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        using var change = Process.Start(new ProcessStartInfo("chgrp", ["everyone", fixture.Install]))!;
        await change.WaitForExitAsync();
        Assert.That(change.ExitCode, Is.Zero);
        Assert.That(StockArchive.CanRenameOnLinux(fixture.Install, native.Root, requireSameGroup: true), Is.False);
        bool removed = false;

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Coordinator().UpgradeLegacyAsync(
            fixture.Entry.Id, () =>
            {
                removed = true;
                return Task.CompletedTask;
            }, () => throw new InvalidDataException("Attempted to prepare after removing the legacy snapshot."),
            _ => { }, CancellationToken.None, fixture.Install));

        Assert.That(removed, Is.False);
        Assert.That(failure!.Message, Does.Contain("group"));
        AssertTree(native.FileSystem, fixture.Install, fixture.Stock);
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
