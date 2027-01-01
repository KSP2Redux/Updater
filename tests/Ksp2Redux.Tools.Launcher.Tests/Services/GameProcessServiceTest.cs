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
    [Test]
    public async Task StartupDeadlineIncludesAStalledProcessCheck()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new GameProcessService(Mock.Of<IOperatingSystemService>(os => os.IsMacOS()),
            Mock.Of<IWineRuntimeService>(), Mock.Of<ILogService>(), new MockFileSystem())
        {
            FindMacPlayers = () =>
            {
                release.Task.GetAwaiter().GetResult();
                return [(123, true)];
            }
        };
        try
        {
            var started = service.WaitForStartAsync("/game", TimeSpan.FromMilliseconds(150), CancellationToken.None);
            Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        }
        finally
        {
            release.SetResult();
        }
    }

    [Test]
    public async Task TrackedStartupStopsWaitingForAStalledPollWithoutStoppingThePlayer()
    {
        var games = new Mock<IGameProcessService>();
        var stalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observation = default;
        games.Setup(service => service.WaitForStartAsync("/game", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((string _, TimeSpan _, CancellationToken token) =>
            {
                observation = token;
                return stalled.Task.WaitAsync(token);
            });
        using var player = System.Diagnostics.Process.GetCurrentProcess();
        var result = await GameProcessService.WaitForTrackedStartAsync(games.Object, player, "/game",
            TimeSpan.FromMilliseconds(100), nativeMac: false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Appeared, Is.False);
        Assert.That(result.ExitCode, Is.Null);
        Assert.That(observation.IsCancellationRequested, Is.True);
        Assert.That(player.HasExited, Is.False);
    }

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
    public async Task MacGameTrackingRetriesTransientProcessListErrors()
    {
        int attempt = 0;
        var service = new GameProcessService(Mock.Of<IOperatingSystemService>(os => os.IsMacOS()),
            Mock.Of<IWineRuntimeService>(), Mock.Of<ILogService>(), new MockFileSystem())
        {
            FindMacPlayers = () => ++attempt switch
            {
                1 or 3 or 5 => throw new IOException("ps failed"),
                2 or 4 => [(123, true)],
                _ => []
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.That(await service.WaitForStartAsync("/game", TimeSpan.FromSeconds(5), timeout.Token), Is.True);
        Assert.That(await service.WaitForStartAsync(TimeSpan.FromSeconds(5), timeout.Token), Is.True);
        await service.WaitForExitAsync(timeout.Token);
        Assert.That(attempt, Is.EqualTo(6));
    }

    [Test]
    public async Task FailedMacInspectionCannotSignalExitOrBypassGuards()
    {
        int attempts = 0;
        var service = new GameProcessService(Mock.Of<IOperatingSystemService>(os => os.IsMacOS()),
            Mock.Of<IWineRuntimeService>(), Mock.Of<ILogService>(), new MockFileSystem())
        {
            FindMacPlayers = () => { attempts++; throw new IOException("ps is unavailable"); }
        };
        Assert.That(service.IsRunning(), Is.True);
        Assert.Throws<IOException>(() => service.IsRunning("/game"));
        Assert.That(attempts, Is.EqualTo(2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<IOException>(() => service.WaitForExitAsync(timeout.Token));
        Assert.That(attempts, Is.InRange(4, 6));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.CatchAsync<OperationCanceledException>(() => service.WaitForStartAsync(TimeSpan.FromSeconds(10), cancellation.Token));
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
