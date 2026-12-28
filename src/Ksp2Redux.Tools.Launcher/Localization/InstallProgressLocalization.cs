using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Launcher.Localization;

internal static class InstallProgressLocalization
{
    internal static InstallProgressClock CreateClock(Action<LogMessage> writeEvent,
        Action<InstallPhaseProgress>? progress, ILocalizationService? localization = null, TimeProvider? time = null)
    {
        var loc = localization ?? LocalizationService.Default;
        return new InstallProgressClock((phase, finished, english) => writeEvent(FormatActivity(loc, phase, finished, english)),
            progress, (phase, completed, total, unit) => FormatCaption(loc, phase, completed, total, unit), time);
    }

    // The public progress callbacks in Common carry English. External and diagnostic text stays literal.
    internal static LogMessage KnownMessage(string english)
    {
        var message = InstallProgressMessages.FromEnglish(english);
        return new LogMessage(english, Translate(LocalizationService.Default, message));
    }

    private static LogMessage FormatActivity(ILocalizationService loc, InstallProgressMessage phase, bool finished, string english)
    {
        if (phase.ResourceKey is null || loc.Culture.TwoLetterISOLanguageName == "en")
            return LogMessage.Literal(english);
        if (phase.Arguments is not null)
            return new LogMessage(english, Translate(loc, phase));
        string key = finished ? "Install.Progress.Finished" : "Install.Progress.Started";
        return new LogMessage(english, loc.Format(key, Translate(loc, phase)));
    }

    private static string FormatCaption(ILocalizationService loc, InstallProgressMessage phase,
        int? completed, int? total, InstallProgressMessage? unit)
    {
        string title = Translate(loc, phase);
        if (completed is null || total is null)
            return title;
        return unit is { English.Length: > 0 } item
            ? loc.Format("Install.Progress.CaptionCountWithUnit", title, completed.Value, total.Value, Translate(loc, item))
            : loc.Format("Install.Progress.CaptionCount", title, completed.Value, total.Value);
    }

    private static string Translate(ILocalizationService loc, InstallProgressMessage message)
    {
        if (message.ResourceKey is not { } key)
            return message.English;
        return message.Arguments is { } args ? loc.Format(key, args) : loc[key];
    }
}
