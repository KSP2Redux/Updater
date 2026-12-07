using System.Text;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services;

public class GameProcessServiceTest
{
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
            """;

        Assert.That(GameProcessFinder.ParseWineListing(listing), Is.EqualTo(new[] { 101, 102 }));
    }
}
