using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Ksp2Redux.Tools.Launcher.Localization;
using MsBox.Avalonia.Enums;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

/// <summary>
/// Shared behavior for opening a link in the default browser from a view model - validates the URL,
/// awaits the launch, and reports a failure instead of letting a malformed feed link or a missing
/// default browser throw from a click handler with nothing shown to the user.
/// </summary>
internal static class ExternalLinkLauncher
{
    public static Task LaunchAsync(TopLevel? topLevel, string? url, IMessageBoxService messageBoxService, ILogService log) =>
        topLevel is null ? Task.CompletedTask : LaunchAsync(topLevel.Launcher, topLevel.Clipboard, url, messageBoxService, log);

    internal static async Task LaunchAsync(ILauncher launcher, IClipboard? clipboard, string? url,
        IMessageBoxService messageBoxService, ILogService log)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            log.Warn($"Ignored invalid link: {url}");
            await messageBoxService.ShowMessageBoxAsOwnedAsync(Loc["Link.Failed.Title"],
                Loc["Link.Invalid.Message"], windowStartupLocation: WindowStartupLocation.CenterOwner);
            return;
        }

        try
        {
            if (await launcher.LaunchUriAsync(uri))
                return;
            log.Warn($"The browser declined to open {uri.Host}.");
        }
        catch (Exception ex)
        {
            log.Error($"Failed to open {uri.Host}.", ex);
        }

        string address = uri.AbsoluteUri;
        string message = Loc.Format(clipboard is null ? "Link.Failed.Message" : "Link.Failed.Copy", address);
        var answer = await messageBoxService.ShowScrollableMessageBoxAsOwnedAsync(Loc["Link.Failed.Title"],
            message, 400, clipboard is null ? ButtonEnum.Ok : ButtonEnum.YesNo, WindowStartupLocation.CenterOwner);
        if (clipboard is null || answer != ButtonResult.Yes)
            return;
        try
        {
            await clipboard.SetTextAsync(address);
        }
        catch (Exception ex)
        {
            log.Error("Failed to copy a link to the clipboard.", ex);
            messageBoxService.ShowSnackbar(Loc["Clipboard.CopyFailed"]);
        }
    }

    // A static helper without a constructor, so it reads the shared service.
    private static ILocalizationService Loc => LocalizationService.Default;
}
