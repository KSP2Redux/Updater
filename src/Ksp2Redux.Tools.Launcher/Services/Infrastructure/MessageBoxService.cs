using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using MsBox.Avalonia;
using MsBox.Avalonia.Base;
using MsBox.Avalonia.Dto;
using MsBox.Avalonia.Enums;
using MsBox.Avalonia.Models;

using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Views;
using Ksp2Redux.Tools.Launcher.Views.Home;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

public interface IMessageBoxService
{
    Task<ButtonResult> ShowMessageBoxAsOwnedAsync(
        string title,
        string text,
        ButtonEnum @enum = ButtonEnum.Ok,
        Icon icon = Icon.None,
        object? context = null,
        WindowStartupLocation windowStartupLocation = WindowStartupLocation.CenterScreen);

    Task<ButtonResult> ShowScrollableMessageBoxAsOwnedAsync(
        string title,
        string text,
        double maxHeight,
        ButtonEnum @enum = ButtonEnum.Ok,
        WindowStartupLocation windowStartupLocation = WindowStartupLocation.CenterScreen);

    /// <summary>
    /// Asks how to obtain the original game files. Yes chooses a folder, No downloads from Steam,
    /// and Cancel leaves the install alone.
    /// </summary>
    /// <param name="folderOnlyMessage">The required original edition when Steam cannot supply it, or null to offer both options.</param>
    Task<ButtonResult> ShowStockSourceChoiceAsOwnedAsync(string? folderOnlyMessage = null);

    /// <summary>Returns the selected stock backup policy, or null if the player cancels.</summary>
    Task<bool?> ShowStockBackupChoiceAsOwnedAsync(bool keep, string withoutBackup, string withBackup, CancellationToken ct);

    /// <summary>Ask before retiring an existing stock backup whose owner has no recorded choice.</summary>
    Task<bool?> ShowExistingStockBackupChoiceAsOwnedAsync(long bytes, CancellationToken ct);

    /// <summary>
    /// Confirms something that already happened with a short message at the bottom of the main window,
    /// instead of a dialog the player has to dismiss.
    /// </summary>
    void ShowSnackbar(string message);
}

public class MessageBoxService(ILocalizationService localization) : IMessageBoxService
{
#pragma warning disable RS0030
    private static Window? OwnerWindow =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public void ShowSnackbar(string message) => (OwnerWindow as MainWindow)?.ShowSnackbar(message);

    public async Task<ButtonResult> ShowMessageBoxAsOwnedAsync(
        string title,
        string text,
        ButtonEnum @enum = ButtonEnum.Ok,
        Icon icon = Icon.None,
        object? context = null,
        WindowStartupLocation windowStartupLocation = WindowStartupLocation.CenterScreen)
    {
        var box = CreateMessageBox(new MessageBoxStandardParams
        {
            ContentTitle = title,
            ContentMessage = text,
            ButtonDefinitions = @enum,
            Icon = icon,
            Context = context,
            WindowStartupLocation = windowStartupLocation
        });
        return await ShowAsOwnedAsync(box, OwnerWindow);
    }

    public async Task<ButtonResult> ShowScrollableMessageBoxAsOwnedAsync(
        string title,
        string text,
        double maxHeight,
        ButtonEnum @enum = ButtonEnum.Ok,
        WindowStartupLocation windowStartupLocation = WindowStartupLocation.CenterScreen)
    {
        var box = CreateMessageBox(
            ScrollableParams(title, text, maxHeight, @enum, windowStartupLocation));
        return await ShowAsOwnedAsync(box, OwnerWindow);
    }

    public Task<ButtonResult> ShowStockSourceChoiceAsOwnedAsync(string? folderOnlyMessage = null) =>
        ShowStockSourceChoiceAsync(OwnerWindow, folderOnlyMessage);

    public Task<bool?> ShowStockBackupChoiceAsOwnedAsync(bool keep, string withoutBackup, string withBackup, CancellationToken ct) =>
        OwnerWindow is { } owner
            ? new StockBackupWindow(keep, withoutBackup, withBackup).ShowChoiceAsync(owner, ct)
            : Task.FromResult<bool?>(null);

    public Task<bool?> ShowExistingStockBackupChoiceAsOwnedAsync(long bytes, CancellationToken ct) =>
        OwnerWindow is { } owner
            ? new StockBackupWindow(localization, bytes).ShowChoiceAsync(owner, ct)
            : Task.FromResult<bool?>(null);

    internal async Task<ButtonResult> ShowStockSourceChoiceAsync(Window? owner, string? folderOnlyMessage = null)
    {
        var labels = new List<LogMessage> { localization.Message("Install.StockSource.ChooseFolder") };
        if (folderOnlyMessage is null)
            labels.Add(localization.Message("Install.StockSource.Download"));
        labels.Add(localization.Message("Common.Cancel"));
        var buttonNames = labels.Select(label => label.Localized).ToArray();
        // The message box also uses the labels as result values, so every button needs a distinct name.
        if (buttonNames.Any(string.IsNullOrWhiteSpace) ||
            buttonNames.Distinct(StringComparer.Ordinal).Count() != labels.Count)
        {
            buttonNames = labels.Select(label => label.English).ToArray();
        }

        var parameters = new MessageBoxCustomParams
        {
            ContentTitle = localization["Install.StockSource.Title"],
            ContentMessage = folderOnlyMessage ?? localization["Install.StockSource.Choice"],
            ButtonDefinitions = buttonNames.Select((name, index) => new ButtonDefinition
            {
                Name = name, IsDefault = index == 0, IsCancel = index == buttonNames.Length - 1
            }).ToArray(),
            Icon = Icon.Question,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (LanguageFonts.BodyFontFor(localization.Culture.Name) is { } fontFamily)
        {
            parameters.FontFamily = fontFamily;
        }

        string result = await ShowAsOwnedAsync(MessageBoxManager.GetMessageBoxCustom(parameters), owner);
        if (result == buttonNames[0]) return ButtonResult.Yes;
        if (folderOnlyMessage is null && result == buttonNames[1]) return ButtonResult.No;
        return ButtonResult.Cancel;
    }

    internal static MessageBoxStandardParams ScrollableParams(
        string title,
        string text,
        double maxHeight,
        ButtonEnum @enum,
        WindowStartupLocation windowStartupLocation) => new()
    {
        ContentTitle = title,
        ContentMessage = text,
        ButtonDefinitions = @enum,
        MaxHeight = maxHeight,
        WindowStartupLocation = windowStartupLocation
    };

    internal IMsBox<ButtonResult> CreateMessageBox(MessageBoxStandardParams parameters)
    {
        if (LanguageFonts.BodyFontFor(localization.Culture.Name) is { } fontFamily)
        {
            parameters.FontFamily = fontFamily;
        }

        return MessageBoxManager.GetMessageBoxStandard(parameters);
    }

    private static async Task<T> ShowAsOwnedAsync<T>(IMsBox<T> box, Window? owner)
    {
        return owner is not null
            ? await box.ShowWindowDialogAsync(owner)
            : await box.ShowAsync();
    }
#pragma warning restore RS0030
}
