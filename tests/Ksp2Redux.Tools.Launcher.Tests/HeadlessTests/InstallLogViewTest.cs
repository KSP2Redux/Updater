using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Ksp2Redux.Tools.Launcher.Views;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

public class InstallLogViewTest
{
    private static (MainWindow Window, HomeTabViewModel Home) Start()
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestHelpers.MockKsp2StockSteamInstall();
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).ReturnsAsync(true);
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockMessageBoxAcceptAll();
        var viewModel = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        Pump();
        viewModel.HomeTab.IsInstallLogVisible = true;
        return (window, viewModel.HomeTab);
    }

    private static void Pump()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    private static ListBox LogList(MainWindow window) =>
        window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "InstallLogList");

    [AvaloniaTest]
    public void DownloadBarAppearsOnlyOnceTheDownloadSizeIsKnown()
    {
        var (window, home) = Start();
        home.IsProgressVisible = true;
        home.InstallPhase = new("Verifying files", 5, 10);
        home.DownloadProgressMb = 0;
        home.DownloadProgressTotalMb = 0;
        Pump();

        ProgressBar[] VisibleBars() => window.GetVisualDescendants().OfType<ProgressBar>()
            .Where(bar => bar.IsEffectivelyVisible).ToArray();
        Assert.That(VisibleBars().Select(bar => bar.Maximum), Is.EqualTo(new[] { 10d }));
        home.DownloadProgressTotalMb = 200;
        home.DownloadProgressMb = 40;
        Pump();
        var bars = VisibleBars();
        Assert.That(bars, Has.Length.EqualTo(2));
        Assert.That(bars.Single(bar => bar.Maximum == 200).Value, Is.EqualTo(40));
        home.DownloadProgressMb = home.DownloadProgressTotalMb;
        Pump();
        Assert.That(VisibleBars().Single(bar => bar.Maximum == 200).Value, Is.EqualTo(200));
    }

    [AvaloniaTest]
    public void ReportIssueAppearsWhenTheInstallLogReceivesAnError()
    {
        var (window, home) = Start();
        home.Log(LogMessage.Literal("Preparing files"));
        Pump();
        var report = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ReportInstallIssue");
        Assert.That(report.IsEffectivelyVisible, Is.False);

        home.LogError(LogMessage.Literal("Missing bundle"));
        Pump();
        Assert.That(report.IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    [TestCase("opened", ButtonResult.Yes)]
    [TestCase("declined", ButtonResult.Yes)]
    [TestCase("exception", ButtonResult.Yes)]
    [TestCase("declined", ButtonResult.No)]
    public async Task ReportIssueOpensAnEnglishDraftAndOffersToCopyOnlyOnFailure(string outcome, ButtonResult answer)
    {
        var (window, home) = Start();
        home.LogError(LogMessage.Literal("private log from my-secret-folder"));
        Pump();
        var clipboard = window.Clipboard!;
        await clipboard.SetTextAsync("existing clipboard");
        var launcher = new Mock<ILauncher>();
        Uri? opened = null;
        launcher.Setup(service => service.LaunchUriAsync(It.IsAny<Uri>())).Returns((Uri uri) =>
        {
            opened = uri;
            return outcome == "exception" ? Task.FromException<bool>(new IOException("Browser unavailable"))
                : Task.FromResult(outcome == "opened");
        });
        var messages = TestAppBuilder.MessageBoxService;
        messages.Setup(service => service.ShowScrollableMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<double>(), ButtonEnum.YesNo, WindowStartupLocation.CenterOwner)).ReturnsAsync(answer);

        await home.ReportInstallIssueAsync(launcher.Object, clipboard);

        Assert.That(opened, Is.Not.Null);
        Assert.That(opened!.GetLeftPart(UriPartial.Path), Is.EqualTo("https://github.com/KSP2Redux/Updater/issues/new"));
        Assert.That(Uri.UnescapeDataString(opened.Query), Does.StartWith("?body=What were you installing")
            .And.Contain("Copy Diagnostic Info").And.Contain("private information").And.Not.Contain("my-secret-folder"));
        messages.Verify(service => service.ShowScrollableMessageBoxAsOwnedAsync(It.IsAny<string>(),
            It.Is<string>(text => text.Contains(opened.AbsoluteUri)), It.IsAny<double>(), ButtonEnum.YesNo,
            WindowStartupLocation.CenterOwner), outcome == "opened" ? Times.Never() : Times.Once());
        bool copy = outcome != "opened" && answer == ButtonResult.Yes;
        Assert.That(await clipboard.TryGetTextAsync(), Is.EqualTo(copy ? opened.AbsoluteUri : "existing clipboard"));
    }

    [AvaloniaTest]
    public void Log_ShowsEachKindOfLineInItsOwnColour()
    {
        var (window, home) = Start();

        home.Log(LogMessage.Literal("Creating an install plan"));
        home.LogError(LogMessage.Literal("Patch failed"));
        home.LogOutcome(LogMessage.Literal("Installed"), InstallLogKind.Success);
        Pump();

        Assert.That(home.InstallLogEntries.Select(e => e.Kind),
            Is.EqualTo(new[] { InstallLogKind.Info, InstallLogKind.Error, InstallLogKind.Success }));
        Assert.That(home.InstallLogEntries.Select(e => e.Text), Is.EqualTo(new[] { "Creating an install plan", "Patch failed", "Installed" }));
        var lines = LogList(window).GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("log-line")).ToList();
        Assert.That(lines.Single(t => t.Text == "Patch failed").Foreground, Is.SameAs(window.FindResource("ErrorBrush")));
        Assert.That(lines.Single(t => t.Text == "✓ Installed").Foreground, Is.SameAs(window.FindResource("SuccessHoverBrush")));
    }

    [AvaloniaTest]
    public async Task PhaseFillMovesThroughIntermediateWidthsWhileTheCountIsAlreadyCurrent()
    {
        MainWindow.AnimationsSupported = true;
        try
        {
            var (window, home) = Start();
            home.IsProgressVisible = true;
            home.InstallPhase = new("Checking files", 0, 10);
            Pump();
            var bar = window.GetVisualDescendants().OfType<ProgressBar>().Single(b => b.Name == "InstallPhaseBar");
            var fill = bar.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Indicator");
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Pump();
            home.InstallPhase = new("Checking files (10/10)", 10, 10);
            var widths = new List<double>();
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(1))
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Pump();
                widths.Add(fill.Bounds.Width);
                await Task.Delay(20);
            }
            Assert.That(bar.Value, Is.EqualTo(10));
            Assert.That(widths.Any(width => width > 0 && width < widths[^1] - 1), Is.True, string.Join(", ", widths));
        }
        finally
        {
            MainWindow.AnimationsSupported = false;
        }
    }

    [AvaloniaTest]
    public async Task StalledHighlightMovesInsideTheConfirmedFillAndStopsWhenWorkResumes()
    {
        MainWindow.AnimationsSupported = true;
        try
        {
            var (window, home) = Start();
            home.IsProgressVisible = true;
            home.InstallPhase = new("Checking files (4/10)", 4, 10, IsStalled: true);
            Pump();
            var bar = window.GetVisualDescendants().OfType<ProgressBar>().Single(b => b.Name == "InstallPhaseBar");
            var fill = bar.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Indicator");
            async Task ObserveSweep()
            {
                // A busy runner can spend the entire sampling window rendering the first frame.
                // Give the animation a full sweep of samples and stop as soon as it moves.
                var positions = new HashSet<double>();
                for (var frame = 0; frame < 80; frame++)
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Pump();
                    if (fill.OpacityMask is ILinearGradientBrush highlight)
                        positions.Add(highlight.StartPoint.Point.X);
                    if (positions.Count > 1) break;
                    await Task.Delay(20);
                }
                Assert.That(positions.Count, Is.GreaterThan(1), "The highlight should sweep across the fill.");
            }

            await ObserveSweep();
            Assert.That(bar.Value, Is.EqualTo(4));
            window.Classes.Remove("motion");
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Pump();
            Assert.That(fill.OpacityMask, Is.Null);

            window.Classes.Add("motion");
            await ObserveSweep();
            home.InstallPhase = new("Checking files (5/10)", 5, 10);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Pump();
            Assert.That(bar.Value, Is.EqualTo(5));
            Assert.That(fill.OpacityMask, Is.Null);
        }
        finally
        {
            MainWindow.AnimationsSupported = false;
        }
    }

    [AvaloniaTest]
    public void PhaseBarShowsCountsAndKeepsLongTaskNamesOnOneLine()
    {
        var (window, home) = Start();
        home.IsProgressVisible = true;
        var bar = window.GetVisualDescendants().OfType<ProgressBar>().Single(b => b.Name == "InstallPhaseBar");
        var caption = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "InstallPhaseCaption");
        home.InstallPhase = new("Reconstructing (2/3 files)", 2, 3, TimeSpan.FromSeconds(40));
        Pump();
        Assert.That(bar.Value, Is.EqualTo(2));
        Assert.That(bar.Maximum, Is.EqualTo(3));
        Assert.That(caption.Text, Does.Contain("2/3 files").And.Contain("40"));
        home.InstallPhase = new("Checking ZIP");
        Pump();
        Assert.That(bar.IsIndeterminate, Is.True);
        Assert.That(caption.Text, Is.EqualTo("Checking ZIP"));
        double singleLineHeight = caption.Bounds.Height;
        Assert.That(singleLineHeight, Is.Positive);
        string longCaption = string.Join(" ", Enumerable.Repeat("Preparing local game files", 16));
        home.InstallPhase = new(longCaption);
        foreach (double width in new[] { window.Width, window.MinWidth })
        {
            window.Width = width;
            Pump();
            Assert.That(ToolTip.GetTip(caption), Is.EqualTo(longCaption));
            Assert.That(caption.Bounds.Height, Is.EqualTo(singleLineHeight));
            Assert.That(caption.Bounds.Width, Is.LessThanOrEqualTo(bar.Bounds.Width + 1));
        }
        home.InstallPhase = null;
        Pump();
        Assert.That(bar.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public void NewOperation_ClearsTheLog()
    {
        var (window, home) = Start();
        home.Log(LogMessage.Literal("old line"));
        Pump();

        home.InstallLogEntries.Clear();
        Pump();

        Assert.That(LogList(window).ItemCount, Is.Zero);
    }

    // An install logs every file it touches, so a real log runs to tens of thousands of lines.
    [AvaloniaTest]
    public void TwentyThousandLines_OnlyTheLinesOnScreenAreBuilt()
    {
        var (window, home) = Start();
        for (var batch = 0; batch < 100; batch++)
        {
            for (var line = 0; line < 200; line++) home.Log(LogMessage.Literal($"Applying binary patch to KSP2_x64_Data/file{batch * 200 + line}.bundle"));
            Pump();
        }

        // A list that builds every line, or one text block holding the whole log, slows down as the log grows.
        // Counting built rows catches that without a timing bound, which shared CI runners miss at random.
        Assert.That(LogList(window).ItemCount, Is.EqualTo(20000));
        Assert.That(LogList(window).GetVisualDescendants().OfType<ListBoxItem>().Count(), Is.LessThan(200), "Only the lines on screen should exist.");
    }

    [AvaloniaTest]
    public async Task CtrlC_CopiesTheSelectedLinesInOrder()
    {
        var (window, home) = Start();
        home.Log(LogMessage.Literal("first"));
        home.Log(LogMessage.Literal("second"));
        home.Log(LogMessage.Literal("third"));
        Pump();
        var list = LogList(window);
        list.SelectedItems!.Add(home.InstallLogEntries[2]);
        list.SelectedItems.Add(home.InstallLogEntries[0]);
        // Keyboard focus in a list sits on an item, not on the list itself.
        list.ContainerFromIndex(0)!.Focus();

        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        Pump();

        var copied = await window.Clipboard!.TryGetTextAsync();
        Assert.That(copied, Does.Match(@"^\d\d:\d\d:\d\d  first\n\d\d:\d\d:\d\d  third$"));
    }

    [AvaloniaTest]
    public async Task CtrlC_AfterSelectingAWholeLongLog_CopiesItQuickly()
    {
        var (window, home) = Start();
        for (var line = 0; line < 20000; line++) home.Log(LogMessage.Literal($"Applying binary patch to file{line}.bundle"));
        Pump();
        var list = LogList(window);
        list.SelectAll();
        list.ScrollIntoView(0);
        Pump();
        list.ContainerFromIndex(0)!.Focus();

        var stopwatch = Stopwatch.StartNew();
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        stopwatch.Stop();
        Pump();
        TestContext.Out.WriteLine($"Copying 20000 selected lines took {stopwatch.ElapsedMilliseconds}ms");

        var copied = await window.Clipboard!.TryGetTextAsync();
        Assert.That(copied!.Split('\n'), Has.Length.EqualTo(20000));
        Assert.That(copied, Does.EndWith("file19999.bundle"));
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
    }

    // A list lets its items be as wide as they like unless horizontal scrolling is off, and then long
    // file paths are cut at the edge instead of wrapping.
    [AvaloniaTest]
    public void LongLine_AtMinimumWidth_Wraps()
    {
        var (window, home) = Start();
        window.Width = window.MinWidth;
        home.Log(LogMessage.Literal("Applying binary patch to KSP2_x64_Data/StreamingAssets/aa/StandaloneWindows64/a_very_long_bundle_name_that_cannot_fit_on_one_line_of_the_log.bundle"));
        Pump();

        var line = LogList(window).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("log-line"));
        Assert.That(line.Bounds.Height, Is.GreaterThan(30), "The line should wrap onto a second row.");
        Assert.That(line.Bounds.Width, Is.LessThanOrEqualTo(LogList(window).Bounds.Width));
    }
}
