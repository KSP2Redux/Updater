using System.Collections.Concurrent;
using System.Diagnostics;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    // Point KSP2REDUX_MAC_LEGACY_VOLUME at a writable folder on an exFAT volume.
    // The test owns only a new, randomly named directory inside that folder.
    [TestCase(true), TestCase(false), Platform("MacOsX")]
    public async Task NativeMac_LegacyVolumeKeepsItsLaunchLeaseAndCannotBlockAnApfsInstall(bool legacy)
    {
        string? external = SystemEnvironmentProvider.Instance.GetEnvironmentVariable("KSP2REDUX_MAC_LEGACY_VOLUME");
        if (string.IsNullOrWhiteSpace(external))
        {
            Assert.Ignore("Set KSP2REDUX_MAC_LEGACY_VOLUME to a disposable folder on a non-APFS volume.");
            return;
        }
        using var native = new NativeLinuxFixture("-healthy");
        using var other = new NativeLinuxFixture("-legacy", temporaryParent: external);
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native);
        string executable = At(fs, other.Root, Ksp2Install.KSP2_EXE_NAME);
        fs.File.WriteAllText(executable, "legacy game");
        var externalEntry = new Ksp2InstallEntry { ExePath = executable };
        fixture.Config.Ksp2Installs.Add(externalEntry);
        var incompatible = Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(fs, executable));
        Assert.That(incompatible!.Message, Does.Contain("APFS"));
        var coordinator = fixture.Coordinator();
        var state = new InstallationStateService(fs, new ZipFileService(fs), coordinator);
        string root = legacy ? other.Root : fixture.Install;
        using (var lease = state.AcquireLaunchLease(root))
        {
            Assert.That(lease, Is.Not.Null);
            Assert.Throws<IOException>(() => { using var conflict = state.AcquireLaunchLease(root); });
        }
        if (legacy)
        {
            bool removed = false;
            await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.UpgradeLegacyAsync(externalEntry.Id, () =>
            {
                removed = true;
                return Task.CompletedTask;
            }, () => throw new InvalidDataException("Unsupported upgrade reached preparation."),
                _ => { }, CancellationToken.None, other.Root));
            Assert.That(removed, Is.False);
            string marker = At(fs, other.Root, ".redux-transaction.active");
            fs.File.WriteAllText(marker, "pending");
            Assert.Throws<IOException>(() => { using var blocked = state.AcquireLaunchLease(other.Root); });
            Assert.That(fs.File.ReadAllText(marker), Is.EqualTo("pending"));
        }
        else
        {
            using var services = (ServiceProvider)Services(fixture);
            await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(await SelectedPlan(fixture),
                fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            AssertTree(fs, fixture.Install, fixture.Target);
            using (var lease = state.AcquireLaunchLease(root))
                Assert.That(lease, Is.Not.Null);
            await coordinator.UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None);
            AssertTree(fs, fixture.Install, fixture.Stock);
        }
        Assert.That(fs.File.ReadAllText(executable), Is.EqualTo("legacy game"));
    }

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
