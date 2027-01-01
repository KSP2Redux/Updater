using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Ksp2Redux.Tools.Launcher.Views.Home;

/// <summary>Lets the player compare both disk estimates before an installation changes the game.</summary>
public partial class StockBackupWindow : Window
{
    public StockBackupWindow() => InitializeComponent();

    internal StockBackupWindow(bool keep, string withoutBackup, string withBackup) : this()
    {
        var selected = keep ? KeepBackup : SkipBackup;
        selected.IsChecked = true;
        SpaceEstimate.Text = keep ? withBackup : withoutBackup;
        KeepBackup.IsCheckedChanged += (_, _) => SpaceEstimate.Text = KeepBackup.IsChecked == true ? withBackup : withoutBackup;
        Opened += (_, _) => selected.Focus();
        // A focused radio button consumes Enter before the default button can see it.
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Enter || args.Source is not RadioButton)
                return;
            args.Handled = true;
            Close(KeepBackup.IsChecked == true);
        }, RoutingStrategies.Tunnel);
    }

    internal async Task<bool?> ShowChoiceAsync(Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                Close();
        }));
        return await ShowDialog<bool?>(owner);
    }

    private void Continue(object? sender, RoutedEventArgs args) => Close(KeepBackup.IsChecked == true);

    private void Cancel(object? sender, RoutedEventArgs args) => Close();
}
