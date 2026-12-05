using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using System.Text;
using Ksp2Redux.Tools.Common.Services;
using Testably.Abstractions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase(false), TestCase(true), Platform("Win")]
    public async Task InitialInstall_ReportsAllUnownedPathsBeforeRequestingReleaseFiles(bool restoreSnapshot)
    {
        const string harmony = "KSP2_x64_Data/Managed/0Harmony.dll";
        const string plugin = "KSP2_x64_Data/Plugins/extra.dll";
        var fs = new RealFileSystem();
        string root = fs.Path.Combine(fs.Path.GetTempPath(), $"redux-collision-{Guid.NewGuid():N}");
        try
        {
            Fixture fixture = Create(fs, root, targetAdditions: [harmony, plugin]);
            using var services = (ServiceProvider)Services(fixture);
            Put(fs, fixture.Install, harmony, "published bytes"u8.ToArray());
            Put(fs, fixture.Install, plugin, "older bytes"u8.ToArray());
            if (!restoreSnapshot)
                fixture.Entry.FullSourceUnownedDirectories.Add("KSP2_x64_Data/Managed");
            if (restoreSnapshot)
            {
                // The legacy ZIP stores files only. Preserve the fixture's required empty directory.
                Put(fs, fixture.Install, "empty/player.txt", "user bytes"u8.ToArray());
                var cache = new CacheService(fs, services.GetRequiredService<IZipFileService>(),
                    services.GetRequiredService<IInstallationStateService>());
                cache.RecursivelyCreateCache(fixture.Install);
                Put(fs, fixture.Install, plugin, "snapshot bytes"u8.ToArray());
                Mock.Get(services.GetRequiredService<ICacheService>())
                    .Setup(c => c.RecursivelyRestoreCache(fixture.Install, false, true))
                    .Callback(() => cache.RecursivelyRestoreCache(fixture.Install, keepConfig: true));
            }

            var plan = await SelectedPlan(fixture);
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => services.GetRequiredService<IInstallPlanService>()
                .ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

            Assert.Multiple(() =>
            {
                Assert.That(failure!.Message, Does.Contain(harmony).And.Contain(plugin));
                Assert.That(failure.Message, Does.Contain(fixture.Install).And.Contain("stock KSP2")
                    .And.Contain("refused to overwrite").And.Contain("manually delete"));
                if (restoreSnapshot)
                    Assert.That(failure.Message, Does.Contain("'KSP2_x64_Data/Managed'"));
                Assert.That(fixture.Requests, Is.Empty);
                Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, harmony)), Is.EqualTo("published bytes"));
                Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, plugin)), Is.EqualTo("older bytes"));
            });

            fs.File.Delete(At(fs, fixture.Install, harmony));
            fs.File.Delete(At(fs, fixture.Install, plugin));
            if (restoreSnapshot)
                fs.Directory.Delete(At(fs, fixture.Install, "KSP2_x64_Data/Managed"));
            await services.GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
                _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            AssertTree(fs, fixture.Install, fixture.Target);
        }
        finally
        {
            if (fs.Directory.Exists(root))
                fs.Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task InitialInstall_FileCreatedAfterPreflightIsPreserved()
    {
        const string plugin = "KSP2_x64_Data/Plugins/extra.dll";
        Fixture fixture = Create(targetAdditions: [plugin]);
        fixture.ResponseOverride = (url, offset, _) =>
        {
            Put(fixture.Fs, fixture.Install, plugin, "new user file"u8.ToArray());
            return fixture.Response(url, offset);
        };
        using var services = (ServiceProvider)Services(fixture);
        var plan = await SelectedPlan(fixture);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => services.GetRequiredService<IInstallPlanService>()
            .ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(failure!.Message, Does.Contain(plugin));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, plugin)), Is.EqualTo("new user file"));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
    }

    [Test]
    public async Task LegacyUpgrade_RejectsInvalidReleaseBeforeRemovingInstalledBuild()
    {
        Fixture fixture = Create();
        PutLegacyBackup(fixture);
        string legacyFile = At(fixture.Fs, fixture.Install, "Redux/legacy.bin");
        Put(fixture.Fs, fixture.Install, "Redux/legacy.bin", "legacy addition"u8.ToArray());
        byte[] originalBackup = fixture.Fs.File.ReadAllBytes(BackupPath(fixture));
        fixture.Transport.Setup(t => t.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidDataException("Publisher contract invalid."));
        using var services = (ServiceProvider)Services(fixture);
        var cache = Mock.Get(services.GetRequiredService<ICacheService>());
        cache.Setup(c => c.RecursivelyRestoreCache(fixture.Install, false, true)).Callback(() =>
        {
            fixture.Fs.File.Delete(legacyFile);
            fixture.Fs.File.Delete(BackupPath(fixture));
        });
        var plan = new InstallPlan { FullSourceReleaseId = RELEASE_ID, FullSourceChannel = CHANNEL, FullSourceVersion = VERSION };
        var service = services.GetRequiredService<IInstallPlanService>();

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(failure!.Message, Is.EqualTo("Publisher contract invalid."));
        Assert.That(fixture.Fs.File.ReadAllText(legacyFile), Is.EqualTo("legacy addition"));
        Assert.That(fixture.Fs.File.ReadAllBytes(BackupPath(fixture)), Is.EqualTo(originalBackup));
        Assert.That(fixture.Requests, Is.Empty);
    }

    [TestCase(false, false, false), TestCase(true, false, false), TestCase(false, true, false), TestCase(true, true, false), TestCase(false, false, true)]
    public async Task LegacyUpgrade_SelectedPlanUninstallsBeforeStockVerification(bool damageStock, bool viaCli, bool badAuthority)
    {
        Fixture fixture = Create();
        PutLegacyBackup(fixture);
        Put(fixture.Fs, fixture.Install, "Redux/legacy.bin", "legacy addition"u8.ToArray());
        Put(fixture.Fs, fixture.Install, BUNDLE, "legacy converted bytes"u8.ToArray());
        using var services = (ServiceProvider)Services(fixture);
        var cache = Mock.Get(services.GetRequiredService<ICacheService>());
        bool uninstalled = false;
        cache.Setup(c => c.RecursivelyRestoreCache(fixture.Install, false, true)).Callback(() =>
        {
            uninstalled = true;
            foreach (var file in fixture.Stock.Files)
                Put(fixture.Fs, fixture.Install, file.Path, fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.StockRoot, file.Path)));
            fixture.Fs.Directory.Delete(At(fixture.Fs, fixture.Install, "Redux"), true);
            fixture.Fs.File.Delete(BackupPath(fixture));
            if (damageStock) Put(fixture.Fs, fixture.Install, BUNDLE, "unrestored bytes"u8.ToArray());
            if (badAuthority)
                fixture.Transport.Setup(t => t.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidDataException("Publisher contract invalid."));
        });
        var plan = new InstallPlan { FullSourceReleaseId = RELEASE_ID, FullSourceChannel = CHANNEL, FullSourceVersion = VERSION };
        var service = services.GetRequiredService<IInstallPlanService>();
        async Task Run()
        {
            if (viaCli)
            {
                using var output = new StringWriter();
                var context = new CliContext(services, new CliOutput(output, isJson: true));
                Assert.That(await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
                    { Operation = "apply", Release = RELEASE_ID, Channel = CHANNEL, Install = fixture.Entry.Id.ToString(), NoUpdateCheck = true }, CancellationToken.None), Is.Zero);
            }
            else
                await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        }
        if (damageStock || badAuthority)
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await Run());
            if (badAuthority) Assert.That(failure!.Message, Is.EqualTo("Publisher contract invalid."));
            else Assert.That(failure!.Message, Does.Contain("Verify integrity"));
            Assert.That(fixture.Requests, Is.Empty, "No recipe download follows failed stock verification.");
            Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
        }
        else
        {
            await Run();
            AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        }
        Assert.That(uninstalled, Is.True);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }
}
