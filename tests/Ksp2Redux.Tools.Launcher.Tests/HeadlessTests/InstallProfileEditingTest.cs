using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CodeHollow.FeedReader;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.ViewModels;
using Ksp2Redux.Tools.Launcher.ViewModels.Settings;
using Ksp2Redux.Tools.Launcher.Views;
using Ksp2Redux.Tools.Launcher.Views.Home;
using Ksp2Redux.Tools.Launcher.Views.Settings;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

public class InstallProfileEditingTest
{
    private static (MainWindow Window, SettingsTabViewModel Settings) Start(bool isMacOS = true)
    {
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsMacOS()).Returns(isMacOS);
        TestAppBuilder.OperatingSystemService.Setup(o => o.IsLinux()).Returns(false);
        TestAppBuilder.UpdateService.Setup(u => u.CheckAndPerformUpdateAsync()).Returns(Task.FromResult(true));
        TestAppBuilder.NewsProviderService.Setup(n => n.GetSyndicationFeed()).ReturnsAsync(new Feed { Items = [] });
        TestHelpers.MockKsp2StockSteamInstall();
        TestHelpers.MockMessageBoxAcceptAll();

        var main = TestAppBuilder.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow { DataContext = main };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        main.CurrentTab = MainWindowViewModel.SettingsTabId;
        RunJobs();
        return (window, TestAppBuilder.ServiceProvider.GetRequiredService<SettingsTabViewModel>());
    }

    private static void RunJobs()
    {
        for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    private static string ActiveEntryName() =>
        TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>().ActiveEntry!.Name;

    private static SettingsTabView SettingsView(MainWindow window) =>
        window.GetVisualDescendants().OfType<SettingsTabView>().Single();

    [AvaloniaTest]
    [TestCase(false, "continue", true)]
    [TestCase(true, "enter", false)]
    [TestCase(false, "cancel", null)]
    [TestCase(true, "escape", null)]
    [TestCase(false, "close", null)]
    [TestCase(true, "cancel-install", null)]
    public async Task StockBackupWindowUpdatesSpaceAndOnlyContinuesOnConfirmation(bool keep, string action, bool? expected)
    {
        var owner = new Window();
        owner.Show();
        var dialog = new StockBackupWindow(keep, "12 GB", "30 GB");
        try
        {
            using var cancellation = new CancellationTokenSource();
            Task<bool?> choice = dialog.ShowChoiceAsync(owner, cancellation.Token);
            RunJobs();
            var estimate = dialog.FindControl<TextBlock>("SpaceEstimate")!;
            var yes = dialog.FindControl<RadioButton>("KeepBackup")!;
            var no = dialog.FindControl<RadioButton>("SkipBackup")!;
            Assert.That(estimate.Text, Is.EqualTo(keep ? "30 GB" : "12 GB"));
            Assert.That(yes.IsChecked == true, Is.EqualTo(keep));
            Assert.That(no.IsChecked == true, Is.EqualTo(!keep));
            (keep ? no : yes).IsChecked = true;
            RunJobs();
            Assert.That(estimate.Text, Is.EqualTo(keep ? "12 GB" : "30 GB"));
            switch (action)
            {
                case "enter":
                    dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                    break;
                case "escape":
                    dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    break;
                case "close":
                    dialog.Close();
                    break;
                case "cancel-install":
                    await Task.Run(cancellation.Cancel);
                    break;
                default:
                    dialog.FindControl<Button>(action == "continue" ? "ContinueButton" : "CancelButton")!
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    break;
            }
            RunJobs();
            Assert.That(await choice.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(expected));
            Assert.That(dialog.IsVisible, Is.False);
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
            owner.Close();
        }
    }

    [AvaloniaTest]
    public async Task ExistingBackupChoice_DefaultsToKeepingTheArchiveAndShowsTheSpaceRemovalWouldFree()
    {
        var owner = new Window();
        owner.Show();
        var dialog = new StockBackupWindow(LocalizationService.Default, 12L << 30);
        try
        {
            var choice = dialog.ShowChoiceAsync(owner, CancellationToken.None);
            RunJobs();
            var estimate = dialog.FindControl<TextBlock>("SpaceEstimate")!;
            Assert.That(dialog.FindControl<RadioButton>("KeepBackup")!.IsChecked, Is.True);
            Assert.That(estimate.Text, Does.Contain("12").And.Contain("GiB"));
            string? initial = estimate.Text;
            dialog.FindControl<RadioButton>("SkipBackup")!.IsChecked = true;
            RunJobs();
            Assert.That(estimate.Text, Is.Not.EqualTo(initial).And.Contains("12").And.Contains("GiB"));
            dialog.FindControl<Button>("ContinueButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(await choice.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            owner.Close();
        }
    }

    [AvaloniaTest]
    public void ACommittedBackupChoiceRefreshesTheExistingSettingsRow()
    {
        var (window, settings) = Start();
        var config = TestAppBuilder.ServiceProvider.GetRequiredService<ILauncherConfigService>();
        var entry = TestAppBuilder.ServiceProvider.GetRequiredService<IKsp2InstallService>().ActiveEntry!;
        var row = settings.SelectedInstall!;
        bool selected = !row.KeepStockBackup;
        int saves = 0;
        config.ConfigSaved += () => saves++;

        entry.KeepStockBackup = selected;
        config.Save();
        RunJobs();

        Assert.That(row.KeepStockBackup, Is.EqualTo(selected));
        Assert.That(saves, Is.EqualTo(1));
        Assert.That(entry.StockBackupChoiceMade, Is.False);
        row.KeepStockBackup = !selected;
        Assert.That(entry.StockBackupChoiceMade, Is.True);
        window.Close();
    }

    [AvaloniaTest]
    public void BackupChoiceCannotChangeWhileAnInstallIsRunning()
    {
        var (window, settings) = Start();
        string label = LocalizationService.Default["Settings.StockBackup.Label"];
        var option = SettingsView(window).GetVisualDescendants().OfType<CheckBox>().Single(box => label.Equals(box.Content));
        Assert.That(option.IsEffectivelyEnabled, Is.True);
        settings.InstallActions.IsProgressVisible = true;
        RunJobs();
        Assert.That(option.IsEffectivelyEnabled, Is.False);
        settings.InstallActions.IsProgressVisible = false;
        RunJobs();
        Assert.That(option.IsEffectivelyEnabled, Is.True);
    }

    [AvaloniaTest]
    public void Rename_Committed_SavesTrimmedName()
    {
        // Arrange
        var (_, settings) = Start();
        settings.BeginRenameInstall();

        // Act
        settings.RenameText = "  Mac install  ";
        settings.CommitRenameInstall();

        // Assert
        Assert.That(settings.IsRenamingInstall, Is.False);
        Assert.That(settings.SelectedInstall!.Name, Is.EqualTo("Mac install"));
        Assert.That(ActiveEntryName(), Is.EqualTo("Mac install"));
    }

    [AvaloniaTest]
    public void Rename_WhileTyping_DoesNotSaveYet()
    {
        // Arrange
        var (_, settings) = Start();
        var original = ActiveEntryName();
        settings.BeginRenameInstall();

        // Act
        settings.RenameText = "Half typed";

        // Assert
        Assert.That(ActiveEntryName(), Is.EqualTo(original));
    }

    [AvaloniaTest]
    public void Rename_Blank_KeepsTheOldName()
    {
        // Arrange
        var (_, settings) = Start();
        var original = ActiveEntryName();
        settings.BeginRenameInstall();

        // Act
        settings.RenameText = "   ";
        settings.CommitRenameInstall();

        // Assert
        Assert.That(ActiveEntryName(), Is.EqualTo(original));
    }

    [AvaloniaTest]
    public void Rename_Cancelled_KeepsTheOldName()
    {
        // Arrange
        var (_, settings) = Start();
        var original = ActiveEntryName();
        settings.BeginRenameInstall();
        settings.RenameText = "Discarded";

        // Act
        settings.CancelRenameInstall();

        // Assert
        Assert.That(settings.IsRenamingInstall, Is.False);
        Assert.That(ActiveEntryName(), Is.EqualTo(original));
    }

    [AvaloniaTest]
    public void Rename_EnterInTheNameBox_Saves()
    {
        // Arrange
        var (window, settings) = Start();
        settings.BeginRenameInstall();
        RunJobs();
        var box = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "RenameBox");
        Assert.That(box.IsFocused, Is.True);
        box.Text = "Typed name";

        // Act
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        RunJobs();

        // Assert
        Assert.That(settings.IsRenamingInstall, Is.False);
        Assert.That(ActiveEntryName(), Is.EqualTo("Typed name"));
    }

    [AvaloniaTest]
    public void Rename_EscapeInTheNameBox_CancelsAndStaysOnSettings()
    {
        // Arrange
        var (window, settings) = Start();
        var original = ActiveEntryName();
        settings.BeginRenameInstall();
        RunJobs();
        window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "RenameBox").Text = "Discarded";

        // Act
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        RunJobs();

        // Assert
        Assert.That(settings.IsRenamingInstall, Is.False);
        Assert.That(ActiveEntryName(), Is.EqualTo(original));
        Assert.That(((MainWindowViewModel)window.DataContext!).CurrentTab, Is.EqualTo(MainWindowViewModel.SettingsTabId));
    }

    [AvaloniaTest]
    public void LaunchArguments_CommitOnEnterNotOnEveryKeystroke()
    {
        // Arrange
        var (window, settings) = Start();
        settings.SelectedInstall!.LaunchArguments = "-popupwindow";
        RunJobs();
        var box = window.GetVisualDescendants().OfType<TextBox>()
            .Single(t => t.Text == settings.SelectedInstall!.LaunchArguments && t.IsVisible && t.Name != "RenameBox" && t.PlaceholderText is null);
        box.Focus();
        RunJobs();

        // Act
        box.Text = "-popupwindow -force-d3d11";
        var beforeEnter = settings.SelectedInstall!.LaunchArguments;
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        RunJobs();

        // Assert
        Assert.That(beforeEnter, Is.EqualTo("-popupwindow"));
        Assert.That(box.IsFocused, Is.False);
        Assert.That(settings.SelectedInstall.LaunchArguments, Is.EqualTo("-popupwindow -force-d3d11"));
    }

    [AvaloniaTest]
    public void FieldRows_WithHiddenRowsBetween_AreEvenlySpaced()
    {
        // Arrange
        var (window, _) = Start(isMacOS: true);

        // Act
        var rows = SettingsView(window).GetVisualDescendants().OfType<Grid>()
            .Where(g => g.Classes.Contains("field") && g.IsEffectivelyVisible && g.GetVisualParent() is StackPanel { Classes: var c } && c.Contains("form"))
            .Where(g => g.FindAncestorOfType<Border>() is { } border && border.Child is StackPanel panel && panel.Children.Contains(g))
            .ToList();
        Assert.That(rows, Has.Count.GreaterThanOrEqualTo(4));
        var panel = (StackPanel)rows[0].GetVisualParent()!;
        var gaps = new List<double>();
        for (var i = 1; i < rows.Count; i++)
        {
            var visibleBetween = panel.Children.SkipWhile(c => c != rows[i - 1]).Skip(1).TakeWhile(c => c != rows[i]).Any(c => c.IsVisible);
            if (visibleBetween) continue;
            gaps.Add(rows[i].Bounds.Top - rows[i - 1].Bounds.Bottom);
        }

        // Assert
        Assert.That(gaps, Is.Not.Empty);
        Assert.That(gaps, Is.All.EqualTo(panel.Spacing).Within(0.01));
    }

    // The label column is as wide as the longest label.
    [AvaloniaTest]
    public void ProfileButtons_AtMinimumWindowWidth_FitOnOneLine([Values(true, false)] bool isMacOS)
    {
        // Arrange
        var (window, _) = Start(isMacOS);

        // Act
        window.Width = window.MinWidth;
        RunJobs();

        // Assert
        var buttons = SettingsView(window).GetVisualDescendants().OfType<WrapPanel>().First().Children.OfType<Button>().ToList();
        Assert.That(buttons, Has.Count.EqualTo(4));
        Assert.That(buttons.Select(b => b.Bounds.Top).Distinct().Count(), Is.EqualTo(1));
    }
}
