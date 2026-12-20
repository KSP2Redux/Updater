using System.Diagnostics;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase(true), TestCase(false), Platform("MacOsX")]
    public async Task NativeMac_DowngradeAppliesAnOlderSnapshotAndKeepsThePlayersProfile(bool keepBackup)
    {
        using var native = new NativeLinuxFixture("-mac-downgrade");
        var fs = native.FileSystem;
        Fixture fixture = await CreateLinuxPrepatchFixtureAsync(native, runnableMacPlayer: true);
        fixture.Entry.KeepStockBackup = keepBackup;
        fixture.Entry.LaunchNatively = false;
        var legacy = CreateLegacySnapshot(fixture);
        fixture.SuppliedFeed = fixture.Feed() with { Patches = [legacy, fixture.Patch] };
        var log = Mock.Of<ILogService>();
        var feed = new ManifestReleasesFeed(fixture.Transport.Object, log, fixture.Storage, fixture.Config.Feeds.Single());
        Assert.That(await feed.UpdateManifest(), Is.True);

        var os = new OperatingSystemService();
        var zip = new ZipFileService(fs);
        var modules = new ModuleDefinitionService();
        var coordinator = fixture.Coordinator();
        var state = new InstallationStateService(fs, zip, coordinator);
        var installs = new Ksp2InstallService(fixture.Configuration.Object, fs, modules, log, state, coordinator);
        string support = At(fs, fixture.Root, "Application Support");
        string wine = At(fs, fixture.Root, "wine");
        string mac = At(fs, support, "unity.Intercept Games.Kerbal Space Program 2");
        const string campaign = "Saves/SinglePlayer/Default/save.json";
        Put(fs, wine, campaign, "wine campaign"u8.ToArray());
        Put(fs, mac, campaign, "native campaign"u8.ToArray());
        var environment = Mock.Of<IEnvironmentProvider>(e =>
            e.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) == support);
        var folders = new GameDataFolderService(fs, environment, os, Mock.Of<IWineRuntimeService>(w => w.GetGameDataFolder() == wine));
        var saves = new SaveBackupService(fs, zip, folders, installs, fixture.Configuration.Object);
        string SavedCampaign(SaveBackup copy)
        {
            using var saved = zip.OpenRead(copy.Path);
            using var reader = new StreamReader(saved.GetEntry(campaign)!.Open());
            return reader.ReadToEnd();
        }
        var plans = new InstallPlanService(fs, new CacheService(fs, zip, state), SystemEnvironmentProvider.Instance,
            new ExecutingAssemblyService(), modules, zip, fixture.Space.Object, fixture.Downloads, fixture.Configuration.Object,
            state, installFileLockService: new InstallFileLockService(fs, os), fullSource: coordinator,
            preparation: fixture.Preparation, saveBackupService: saves, os: os);
        string game = fixture.Install;
        string archive = BackupPath(fixture);
        await plans.ApplyToFolder(feed.GetFullSourcePlan(feed.GetLatestVersion()!)!, game,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        var wineBackup = saves.List().Single();
        Assert.That(SavedCampaign(wineBackup), Is.EqualTo("wine campaign"));
        fixture.Entry.LaunchNatively = true;
        Assert.That(saves.List(), Is.Empty);
        installs.TryLoadKsp2Install();
        var omni = installs.Ksp2!;
        Assert.That(omni.FindNativeMacExecutable(), Is.EqualTo(At(fs, game, NATIVE_MAC_EXECUTABLE)));
        Assert.That(fs.File.Exists(archive), Is.EqualTo(keepBackup));
        byte[]? backup = keepBackup ? fs.File.ReadAllBytes(archive) : null;
        const string config = "Redux/Config/Player.cfg";
        const string mod = "GameData/Mods/KSP1/player.cfg";
        Put(fs, game, config, "modified settings"u8.ToArray());
        Put(fs, game, mod, "imported mod"u8.ToArray());

        async Task AssertStartsAsync()
        {
            var binary = omni.FindNativeMacExecutable();
            Assert.That(binary, Is.EqualTo(At(fs, game, NATIVE_MAC_EXECUTABLE)));
            using var player = Process.Start(new ProcessStartInfo(binary!) { RedirectStandardOutput = true })!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await player.WaitForExitAsync(timeout.Token);
                Assert.That(player.ExitCode, Is.Zero);
                Assert.That(await player.StandardOutput.ReadLineAsync(timeout.Token), Is.EqualTo("Mock application for KSP2 Redux"));
            }
            finally
            {
                if (!player.HasExited) player.Kill();
            }
        }

        await AssertStartsAsync();
        fs.File.Delete(At(fs, game, NATIVE_MAC_EXECUTABLE));
        Assert.That(omni.FindNativeMacExecutable(), Is.Null);
        if (!keepBackup)
            fixture.Entry.StockSourceFolder = fixture.StockRoot;
        await plans.ApplyToFolder(feed.GetFullSourcePlan(feed.GetLatestVersion()!, repair: true)!, game,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Entry.StockSourceFolder = null;
        var nativeBackup = saves.List().Single();
        Assert.That(SavedCampaign(nativeBackup), Is.EqualTo("native campaign"));
        fs.File.SetLastWriteTimeUtc(nativeBackup.Path, DateTime.UtcNow.AddDays(-1));
        Put(fs, mac, campaign, "before downgrade"u8.ToArray());
        await AssertStartsAsync();
        AssertTree(fs, game, fixture.Target);

        var older = feed.GetAllVersions().Single(version => version.BuildNumber == "103184");
        var downgrade = feed.GetPatchListToVersion(omni.GameVersion!, older, omni.HasManagedCatalog);
        Assert.That(omni.RequiresExplicitSelection(older, downgrade), Is.True);
        Task Downgrade() => plans.ApplyToFolder(downgrade, game, _ => { }, (_, _) => { }, (_, _) =>
        {
            Assert.Throws<IOException>(() => { using var lease = state.AcquireLaunchLease(game); });
        }, CancellationToken.None);
        if (!keepBackup)
        {
            var missing = await Assert.ThrowsAsync<InvalidDataException>(Downgrade);
            Assert.That(missing!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
            AssertTree(fs, game, fixture.Target);
            fixture.Entry.StockSourceFolder = fixture.StockRoot;
        }

        await Downgrade();
        Assert.That(saves.List().Select(SavedCampaign), Is.EquivalentTo(new[] { "before downgrade", "native campaign" }));
        Assert.That(SavedCampaign(wineBackup), Is.EqualTo("wine campaign"));
        installs.TryLoadKsp2Install();
        var snapshot = installs.Ksp2!;
        Assert.That(snapshot.HasManagedCatalog, Is.False);
        Assert.That(snapshot.IsInstalledVersion(older), Is.True);
        Assert.That(fs.File.ReadAllText(fixture.Entry.ExePath), Is.EqualTo("legacy executable"));
        Assert.That(fs.File.ReadAllText(At(fs, game, "Redux/legacy.bin")), Is.EqualTo("legacy release"));
        Assert.That(fs.Directory.Exists(At(fs, game, Ksp2Install.MAC_APP_NAME)), Is.False);
        Assert.That(fs.Directory.Exists(At(fs, game, "Redux/Addressables")), Is.False);
        Assert.That(fs.File.Exists(At(fs, game, "Redux/marker.bin")), Is.False);
        Assert.That(fs.File.ReadAllText(At(fs, game, config)), Is.EqualTo("modified settings"));
        Assert.That(fs.File.ReadAllText(At(fs, game, mod)), Is.EqualTo("imported mod"));
        Assert.That(fs.File.ReadAllText(At(fs, game, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        AssertTree(fs, fixture.StockRoot, fixture.Stock);
        using (var saved = zip.OpenRead(archive))
        {
            Assert.That(saved.GetEntry(StockBaselineManifest.MANIFEST_PATH), Is.Null);
            Assert.That(saved.GetEntry(mod), Is.Null);
            using var original = new StreamReader(saved.GetEntry(Ksp2Install.KSP2_EXE_NAME)!.Open());
            Assert.That(original.ReadToEnd(), Is.EqualTo("original executable"));
        }
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        var retained = fs.Directory.GetFiles(storage, "*-released-stock.zip");
        Assert.That(retained, Has.Length.EqualTo(keepBackup ? 1 : 0));
        if (keepBackup)
            Assert.That(fs.File.ReadAllBytes(retained.Single()), Is.EqualTo(backup));

        // A native preference must not start a stale app or silently open the Wine save profile.
        Assert.That(snapshot.FindNativeMacExecutable(), Is.Null);
        using var services = (ServiceProvider)Services(fixture);
        Mock.Get(services.GetRequiredService<IModuleDefinitionService>()).Setup(reader => reader.ReadModule(It.IsAny<string>()))
            .Returns((string path) => modules.ReadModule(path));
        using var output = new StringWriter();
        var context = new CliContext(services, new CliOutput(output, isJson: true));
        int result = await new LaunchCommand().RunWithContextAsync(context, new LaunchSettings { NoBanner = true });
        Assert.That(result, Is.EqualTo(ExitCode.LAUNCH_FAILED));
        Assert.That(output.ToString(), Does.Contain("--native-launch off"));
        Assert.That(fixture.Entry.LaunchNatively, Is.True);
        Mock.Get(context.WineRuntimeService).Verify(runtime => runtime.Detect(), Times.Never);
    }

    private static ReleasePatch CreateLegacySnapshot(Fixture fixture)
    {
        const string version = "0.2.8.5.103184";
        var fs = fixture.Fs;
        string overlay = At(fs, fixture.Root, "legacy");
        Put(fs, overlay, Ksp2Install.KSP2_EXE_NAME, "legacy executable"u8.ToArray());
        Put(fs, overlay, "Redux/legacy.bin", "legacy release"u8.ToArray());
        string assembly = At(fs, overlay, "KSP2_x64_Data/Managed/Assembly-CSharp.dll");
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(assembly)!);
        using (var module = TestHelpers.GenerateMockVersionID(("VERSION_TEXT", version),
                   ("DEBUG_INFO", "legacy snapshot"), ("CHANNEL_NAME", CHANNEL)).module)
        using (var target = fs.File.Create(assembly))
            module.Write(target);

        string patch = At(fs, fixture.Artifact, "legacy.patch");
        using (Ksp2Patch.FromDiff(fs, patch, At(fs, fixture.Root, "normalized"), overlay)) { }
        return new ReleasePatch
        {
            Version = version, Requires = new PatchRequirement(), ReleasedAt = DateTime.UnixEpoch,
            Url = "https://fixture.test/build/legacy.patch", Size = fs.FileInfo.New(patch).Length,
            ChecksumSha256 = Digest(fs.File.ReadAllBytes(patch))
        };
    }
}
