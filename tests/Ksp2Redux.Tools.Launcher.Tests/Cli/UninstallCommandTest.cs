using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Cli;

public class UninstallCommandTest
{
    private const string GAME = @"C:\Games\Kerbal Space Program 2";

    private static CliCommandHarness WithReduxGame(bool withSnapshot)
    {
        var harness = new CliCommandHarness();
        harness.Installs.AddInstall(harness.CreateGame(GAME), "Testing");
        harness.FileSystem.Directory.CreateDirectory($@"{GAME}\Redux\Assets");
        if (withSnapshot)
        {
            harness.FileSystem.File.WriteAllBytes($@"{GAME}\uninstall.zip", [0x00]);
        }

        return harness;
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task InterruptedLegacyRestore_RecoversTheNamedProfileAndPreservesConfig(bool reset)
    {
        var zip = new Mock<IZipFileService>();
        var harness = new CliCommandHarness { LegacyArchive = zip.Object };
        harness.Environment.ProcessPath = @"C:\Tools\redux-launcher-cli.exe";
        var active = harness.Installs.AddInstall(harness.CreateGame(@"C:\Games\Other"), "Active");
        var target = harness.Installs.AddInstall(harness.CreateGame(GAME), "Interrupted");
        var fs = harness.FileSystem;
        TestHelpers.InterruptLegacyRestore(fs, zip, GAME, reset);

        var result = await new UninstallCommand().RunWithContextAsync(harness.Context,
            new UninstallSettings { Install = target.Id.ToString(), AssumeYes = true });

        Assert.That(result, Is.EqualTo(ExitCode.SUCCESS), harness.Results.ToString());
        Assert.That(fs.File.ReadAllText(target.ExePath), Is.EqualTo("original"));
        Assert.That(fs.File.ReadAllText(active.ExePath), Is.EqualTo("exe"));
        Assert.That(fs.File.Exists($@"{GAME}\uninstall.zip"), Is.False);
        Assert.That(fs.Directory.Exists($@"{GAME}\UninstallTemp"), Is.False);
        Assert.That(fs.Directory.Exists($@"{GAME}\Redux\Config"), Is.EqualTo(!reset));
        if (!reset)
            Assert.That(fs.File.ReadAllText($@"{GAME}\Redux\Config\settings.json"), Is.EqualTo("current"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task InterruptedLegacyRestore_InstallAndUpdateGiveTheRecoveryCommandWithoutApplyingPatches(bool update)
    {
        var harness = new CliCommandHarness();
        var target = harness.Installs.AddInstall(harness.CreateGame(GAME));
        TestHelpers.InterruptLegacyRestore(harness.FileSystem, new Mock<IZipFileService>(), GAME);

        int result = update
            ? await new UpdateCommand().RunWithContextAsync(harness.Context, new UpdateSettings())
            : await new InstallCommand().RunWithContextAsync(harness.Context, new InstallSettings { Version = "latest" });

        Assert.That(result, Is.EqualTo(ExitCode.INSTALL_NOT_FOUND));
        Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain($"uninstall --install {target.Id}"));
        harness.InstallPlan.VerifyNoOtherCalls();
        Assert.That(harness.FileSystem.File.Exists($@"{GAME}\uninstall.zip"), Is.True);
    }

    [TestCase("no-settings")]
    [TestCase("linked-settings")]
    [TestCase("launcher-inside")]
    [TestCase("no-archived-game")]
    [TestCase("overlap")]
    [TestCase("wrong-name")]
    [TestCase("unrelated-files")]
    [TestCase("unrelated-staging")]
    [TestCase("pending")]
    public async Task InterruptedLegacyRestore_RejectsUnrelatedOrUnsafeRoots(string reason)
    {
        var zip = new Mock<IZipFileService>();
        var harness = new CliCommandHarness { LegacyArchive = zip.Object };
        harness.Environment.ProcessPath = reason == "launcher-inside"
            ? $@"{GAME}\Redux\redux-launcher-cli.exe" : @"C:\Tools\redux-launcher-cli.exe";
        var target = harness.Installs.AddInstall(harness.CreateGame(GAME));
        var fs = harness.FileSystem;
        TestHelpers.InterruptLegacyRestore(fs, zip, GAME, includeExe: reason != "no-archived-game");
        if (reason == "linked-settings")
        {
            string parked = $@"{GAME}\UninstallTemp\Redux\Config";
            string outside = $@"{CliCommandHarness.HOME}\Private";
            fs.Directory.Move(parked, outside);
            fs.Directory.CreateSymbolicLink(parked, outside);
        }
        if (reason == "no-settings") fs.Directory.Delete($@"{GAME}\UninstallTemp", true);
        if (reason == "overlap") harness.Installs.AddInstall(harness.CreateGame($@"{GAME}\Redux\Nested"));
        if (reason == "wrong-name") target.ExePath = $@"{GAME}\other.exe";
        if (reason == "unrelated-files") fs.File.WriteAllText($@"{GAME}\notes.txt", "unrelated files");
        if (reason == "unrelated-staging") fs.File.WriteAllText($@"{GAME}\UninstallTemp\private.txt", "unrelated files");
        if (reason == "pending") fs.File.WriteAllText($@"{GAME}\.redux-transaction.active", "pending");
        Dictionary<string, byte[]> Snapshot() => fs.Directory.EnumerateFiles(GAME, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, fs.File.ReadAllBytes);
        var before = Snapshot();

        var result = await new UninstallCommand().RunWithContextAsync(harness.Context, new UninstallSettings { AssumeYes = true });
        Assert.That(result, Is.Not.EqualTo(ExitCode.SUCCESS));
        Assert.That(Snapshot(), Is.EqualTo(before));
        if (reason == "linked-settings")
            Assert.That(fs.File.ReadAllText($@"{CliCommandHarness.HOME}\Private\settings.json"), Is.EqualTo("current"));
    }

    [Test]
    public async Task Uninstall_ReduxWithoutSnapshot_FailsWithoutTouchingTheGame()
    {
        var harness = WithReduxGame(withSnapshot: false);

        var exit = await new UninstallCommand().RunWithContextAsync(harness.Context, new UninstallSettings { AssumeYes = true });

        Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_FAILED));
        Assert.That(harness.Results.ToString(), Does.Contain("uninstall.zip"));
    }

    [Test]
    public async Task Uninstall_ReduxWithSnapshot_RestoresStock()
    {
        var harness = WithReduxGame(withSnapshot: true);

        var exit = await new UninstallCommand().RunWithContextAsync(harness.Context, new UninstallSettings { AssumeYes = true });

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("removed").GetBoolean(), Is.True);
    }

    [Test]
    public async Task CliMissingStock_PrintsStorefrontAndRecoveryCommandOnTheErrorStream()
    {
        var harness = new CliCommandHarness(Mock.Of<IFullSourceInstallationService>(service => service.HasCatalog(GAME)));
        using var errors = new StringWriter();
        var console = CliConsole.Create(errors, isFancy: false, isInteractive: false);
        console.Profile.Width = 500;
        harness.Output = new CliOutput(harness.Results, isJson: false,
            CliCapabilities.Detect(ColorMode.Always, isJson: false, isVerbose: false), null, console);
        var profile = harness.Installs.AddInstall(harness.CreateGame(GAME));
        harness.InstallPlan.Setup(InstallCommandTest.Apply).ThrowsAsync(
            FullSourcePreparationService.MissingStockSource(profile.Id, Launcher.Models.Distribution.Epic));

        int result = await new UninstallCommand().RunWithContextAsync(harness.Context, new UninstallSettings { AssumeYes = true });

        Assert.That(result, Is.EqualTo(ExitCode.INSTALL_FAILED));
        Assert.That(harness.Results.ToString(), Is.Empty);
        Assert.That(errors.ToString(), Does.Contain("Epic").And.Contain($"installs set {profile.Id} --stock-source <FOLDER>"));
    }

    [Test]
    public async Task Uninstall_ManagedStockWithoutLiveArchive_RunsUninstallPlan()
    {
        var fullSource = new Mock<IFullSourceInstallationService>();
        fullSource.Setup(service => service.HasCatalog(GAME)).Returns(true);
        var harness = new CliCommandHarness(fullSource.Object);
        harness.Installs.AddInstall(harness.CreateGame(GAME), "Testing");

        var exit = await new UninstallCommand().RunWithContextAsync(harness.Context, new UninstallSettings { AssumeYes = true });

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("removed").GetBoolean(), Is.True);
        var apply = harness.InstallPlan.Invocations.Single(call => call.Method.Name == nameof(IInstallPlanService.ApplyToFolder));
        Assert.That(apply.Arguments[1], Is.EqualTo(GAME));
        Assert.That(apply.Arguments[0], Is.TypeOf<InstallPlan>());
        Assert.That(((InstallPlan)apply.Arguments[0]!).Steps.Single() is InstallPlan.UninstallStep, Is.True);
    }
}
