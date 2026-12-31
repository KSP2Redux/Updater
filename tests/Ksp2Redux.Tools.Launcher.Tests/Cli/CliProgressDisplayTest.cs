using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Cli;

public class CliProgressDisplayTest
{
    private const long ONE_MB = 1024L * 1024;

    private TextWriter _originalError = null!;
    private StringWriter _error = null!;

    [SetUp]
    public void SetUp()
    {
        _originalError = Console.Error;
        _error = new StringWriter();
        Console.SetError(_error);
    }

    [TearDown]
    public void TearDown()
    {
        Console.SetError(_originalError);
        _error.Dispose();
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task Launch_VerificationReportsOnlyToProgressBeforeSteam(bool quiet, bool damaged)
    {
        var source = new Mock<IFullSourceInstallationService>();
        var harness = new CliCommandHarness(source.Object);
        harness.Output = new CliOutput(harness.Results, true, CliCapabilities.Detect(ColorMode.Never, true, false, quiet));
        var profile = harness.Installs.AddInstall(harness.CreateGame(@"C:\Games\KSP2"), "Test");
        profile.LaunchThroughSteam = true;
        source.Setup(s => s.AcquireLaunchLease(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(() =>
        {
            using var files = new FileWorkProgress("Verifying files on disk", 1);
            using var file = files.BeginFile();
            if (damaged)
                throw new InvalidDataException("Damaged game file");
            file.Complete(1024);
            return null;
        });

        int exit = await new LaunchCommand().RunWithContextAsync(harness.Context, new LaunchSettings { NoBanner = true });

        Assert.That(exit, Is.EqualTo(damaged ? ExitCode.LAUNCH_FAILED : ExitCode.SUCCESS));
        Assert.That(harness.Json.GetProperty("ok").GetBoolean(), Is.EqualTo(!damaged));
        if (damaged)
            Assert.That(harness.Json.GetProperty("error").GetString(), Does.Contain("Damaged game file").And.Not.Contain("Steam"));
        string progress = _error.ToString();
        if (quiet)
            Assert.That(progress, Is.Empty);
        else
        {
            Assert.That(progress, Does.Contain("Verifying files on disk (0/1 files)"));
            Assert.That(progress.Contains("1/1 files"), Is.EqualTo(!damaged));
        }
        harness.GameProcesses.Verify(g => g.Start(It.IsAny<System.Diagnostics.ProcessStartInfo>()),
            damaged ? Times.Never() : Times.Once());
    }

    [Test]
    public async Task RunAsync_PlainStream_WritesTheStepAndDownloadLines()
    {
        // Arrange
        CliOutput output = new(new StringWriter(), isJson: false);

        // Act
        await CliProgressDisplay.RunAsync(output, (log, download, steps) =>
        {
            steps(1, 2);
            log("Downloading patch");
            download(64 * ONE_MB, 64 * ONE_MB);
            return Task.CompletedTask;
        });

        // Assert
        Assert.That(_error.ToString(), Does.Contain("step 1 of 2"));
        Assert.That(_error.ToString(), Does.Contain("Downloading patch"));
        Assert.That(_error.ToString(), Does.Contain("downloaded 64 of 64 MB"));
    }

    // Byte level progress arrives every 100ms from the downloader, so only a crossed boundary or
    // the final byte is worth a line.
    [Test]
    public async Task RunAsync_PlainStreamAndSmallSteps_ReportsOnlyTheFinalByte()
    {
        // Arrange
        CliOutput output = new(new StringWriter(), isJson: false);

        // Act
        await CliProgressDisplay.RunAsync(output, (_, download, _) =>
        {
            download(ONE_MB, 100 * ONE_MB);
            download(2 * ONE_MB, 100 * ONE_MB);
            download(100 * ONE_MB, 100 * ONE_MB);
            return Task.CompletedTask;
        });

        // Assert
        string[] lines = _error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(1));
        Assert.That(lines[0].Trim(), Is.EqualTo("downloaded 100 of 100 MB"));
    }

    [Test]
    public async Task RunAsync_PlainPhaseMode_CoalescesAFastPackBatch()
    {
        CliOutput output = new(new StringWriter(), isJson: false);

        await CliProgressDisplay.RunAsync(output, (log, download, steps) =>
        {
            log("Fetching release packs");
            steps(0, 1);
            for (int pack = 1; pack <= 64; pack++)
                download(pack * 64 * ONE_MB, 4096 * ONE_MB);
            download(4096 * ONE_MB, 4096 * ONE_MB);
            log("Release packs ready (64)");
            steps(1, 1);
            return Task.CompletedTask;
        }, showPlainCounters: false);

        string[] lines = _error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.That(lines, Is.EqualTo(new[] { "Fetching release packs", "Release packs ready (64)" }));
    }

    [Test]
    public async Task AnimatedInstallationKeepsAllRecoveryLocationsVisible()
    {
        TestConsole console = new();
        console.Profile.Width = 160;
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        var output = new CliOutput(new StringWriter(), false, CliCapabilities.Detect(ColorMode.Always, false, false), null, console);
        await CliProgressDisplay.RunAsync(output, (log, _, steps) =>
        {
            log("Files were kept in Redux-preserved-first.");
            log("Files were kept in Redux-preserved-second.");
            steps(2, 2);
            return Task.CompletedTask;
        });
        Assert.That(console.Output, Does.Contain("Redux-preserved-first").And.Contain("Redux-preserved-second"));
    }

    // The console is supplied rather than detected, because a build agent has no terminal and a
    // live display resolves to drawing nothing there.
    [Test]
    public async Task RunAsync_AnimatedStream_RunsTheWorkThroughTheLiveDisplay()
    {
        // Arrange
        TestConsole console = new();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.Interactive = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;

        CliOutput output = new(
            new StringWriter(),
            isJson: false,
            CliCapabilities.Detect(ColorMode.Always, isJson: false, isVerbose: false),
            null,
            console);

        var ranToCompletion = false;

        // Act
        await CliProgressDisplay.RunAsync(output, (log, download, steps) =>
        {
            steps(1, 1);
            log("Applying patch");
            download(ONE_MB, 2 * ONE_MB);
            ranToCompletion = true;
            return Task.CompletedTask;
        });

        // Assert

        Assert.That(ranToCompletion, Is.True);

        Assert.That(console.Output, Does.Contain("Applying patch"));
    }
}
