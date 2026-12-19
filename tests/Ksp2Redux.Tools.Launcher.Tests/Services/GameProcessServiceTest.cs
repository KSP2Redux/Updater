using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Tests.Models;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services;

public class GameProcessServiceTest
{
    [Test, Platform("MacOsX")]
    public async Task NativeMacPlayerIsRecognisedByPsAndStoppedWithoutWine()
    {
        using var temp = new NativeLinuxFixture("-mac-player");
        var fs = temp.FileSystem;
        var exe = fs.Path.Combine(temp.Root, Ksp2Install.KSP2_EXE_NAME);
        fs.File.WriteAllText(exe, "fixture");
        var binary = Ksp2InstallTest.PutMacLayer(fs, temp.Root);
        foreach (var (relative, bytes) in TestHelpers.MacPlayerFiles())
            fs.File.WriteAllBytes(fs.Path.Combine(temp.Root, relative), bytes);
        var install = new Ksp2Install(fs, Mock.Of<IModuleDefinitionService>(), exe);
        StockArchive.ApplyUnixPermissions(fs, binary, 420);
        Assert.That(install.FindNativeMacExecutable(), Is.Null);
        StockArchive.ApplyUnixPermissions(fs, binary, 493);
        Assert.That(install.FindNativeMacExecutable(), Is.EqualTo(binary));

        var wine = new Mock<IWineRuntimeService>(MockBehavior.Strict);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var player = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(binary, "wait-for-stop")
        {
            RedirectStandardOutput = true
        })!;
        try
        {
            Assert.That(await player.StandardOutput.ReadLineAsync(timeout.Token), Is.EqualTo("Mock application for KSP2 Redux"));
            Assert.That(player.HasExited, Is.False);
            var ownPlayer = (player.Id, UnderWine: false);
            Assert.That(GameProcessFinder.FindOnMacOS(), Does.Contain(ownPlayer));
            var errors = await GameProcessService.StopMacGamesAsync([ownPlayer], wine.Object, _ => { }, timeout.Token);
            Assert.That(errors, Is.Empty);
            await player.WaitForExitAsync(timeout.Token);
            Assert.That(GameProcessFinder.FindOnMacOS(), Does.Not.Contain(ownPlayer));
            wine.VerifyNoOtherCalls();
        }
        finally
        {
            if (!player.HasExited) player.Kill();
            player.WaitForExit(5000);
        }
    }

    [Test]
    public async Task ProtonGameIsDetectedAfterUnityRenamesTheMainThread()
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Linux));
        fs.Directory.CreateDirectory("/proc/101");
        fs.Directory.CreateDirectory("/proc/102");
        fs.File.WriteAllText("/proc/101/comm", "Unity Main Thre\n");
        fs.File.WriteAllBytes("/proc/101/cmdline", Encoding.UTF8.GetBytes("X:\\Games\\KSP2-working\\KSP2_x64.exe\0"));
        fs.File.WriteAllBytes("/proc/102/cmdline", Encoding.UTF8.GetBytes("/usr/bin/python3\0KSP2_x64.exe\0"));
        var service = new GameProcessService(Mock.Of<IOperatingSystemService>(os => os.IsLinux()),
            Mock.Of<IWineRuntimeService>(), Mock.Of<ILogService>(), fs);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Assert.That(await service.WaitForStartAsync("/games/working", TimeSpan.Zero, cancellation.Token), Is.True);
        fs.File.Delete("/proc/101/cmdline");
        await service.WaitForExitAsync(cancellation.Token);
        Assert.That(service.IsRunning(), Is.False);
    }

    [Test]
    public void ParseWineListing_FindsTheNativeMacAppAndWineGameOnly()
    {
        const string listing = """
            101 /Users/eivind/Games/KSP2/KSP2.app/Contents/MacOS/Kerbal Space Program 2
            102 C:\Games\KSP2\KSP2_x64.exe
            103 /Applications/KSP2 Redux.app/Contents/MacOS/KSP2 Redux
            104 /Users/eivind/Games/KSP2.app.bak/Contents/MacOS/Kerbal Space Program 2
            105 /Users/eivind/Games/KSP2.app/Contents/MacOS/UnityCrashHandler
            106 /Users/eivind/Games/KSP2.app/Contents/MacOS/Other/Kerbal Space Program 2
            107 /Users/eivind/Games/KSP2.app/Contents/MacOS/Kerbal Space Program 2.bak
              0 KSP2_x64.exe
             -1 KSP2_x64.exe
            """;

        Assert.That(GameProcessFinder.ParseWineListing(listing), Is.EqualTo(new[] { 101, 102 }));
        Assert.That(GameProcessFinder.ParseMacListing(listing), Is.EqualTo(new[] { (101, false), (102, true) }));
    }

    [Test]
    public void StoppingOnlyANativePlayerDoesNotSelectTheWinePrefix()
    {
        const string listing = """
            201 /Users/eivind/Games/KSP2/KSP2.app/Contents/MacOS/KSP2
            202 /Users/eivind/Games/KSP2/KSP2.app/Contents/MacOS/UnityCrashHandler
            203 /Users/eivind/Library/Wine/wineserver
            """;
        var native = GameProcessFinder.ParseMacListing(listing);
        Assert.That(native, Is.EqualTo(new[] { (201, false) }));
        Assert.That(GameProcessService.CanEndWineSession(native, native), Is.False);
        var mixed = GameProcessFinder.ParseMacListing(listing + "\n204 KSP2_x64.exe");
        Assert.That(GameProcessService.CanEndWineSession(mixed, mixed), Is.True);
        Assert.That(GameProcessService.CanEndWineSession(mixed, native), Is.False);
        Assert.That(GameProcessService.CanEndWineSession(native, mixed), Is.False);
        Assert.That(GameProcessService.CanEndWineSession(mixed, [.. mixed, (205, true)]), Is.False);
    }
}
