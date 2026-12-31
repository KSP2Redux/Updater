using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Models;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Cli;

public class CurrentCommandTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task PromotedBuild_DistinguishesTheBuildTagFromTheUpdateChannelOffline(bool json)
    {
        var harness = new CliCommandHarness();
        using var details = new StringWriter();
        var console = CliConsole.Create(details, isFancy: false, isInteractive: false);
        console.Profile.Width = 500;
        harness.Output = new CliOutput(harness.Results, json,
            CliCapabilities.Detect(ColorMode.Always, json, isVerbose: false), null, console);
        harness.Modules.Setup(m => m.ReadModule(It.IsAny<string>()))
            .Returns(() => TestHelpers.GenerateMockVersionID(("VERSION_TEXT", "0.2.8.5.103184"),
                ("CHANNEL_NAME", "beta"), ("DEBUG_INFO", "ffc94930")).module);
        var entry = harness.Installs.AddInstall(harness.CreateGame(@"C:\Games\Redux"), "Daily");
        entry.ReleaseChannel = "stable";

        var exit = await new CurrentCommand().RunWithContextAsync(harness.Context, new CurrentSettings());

        Assert.That(exit, Is.EqualTo(ExitCode.SUCCESS));
        harness.FeedProvider.Verify(p => p.GetManifest(It.IsAny<FeedInfo>()), Times.Never);
        if (json)
        {
            Assert.That(harness.Json.GetProperty("channel").GetString(), Is.EqualTo("beta"));
            Assert.That(harness.Json.GetProperty("selectedChannel").GetString(), Is.EqualTo("stable"));
        }
        else
        {
            Assert.That(harness.Results.ToString().Trim(), Is.EqualTo("0.2.8.5.103184"));
            Assert.That(details.ToString(), Does.Contain("build channel:").And.Contain("snapshot")
                .And.Contain("update channel:").And.Contain("stable"));
        }
    }
}
