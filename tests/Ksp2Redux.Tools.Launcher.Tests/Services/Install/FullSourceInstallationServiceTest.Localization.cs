using System.Globalization;
using Avalonia.Headless.NUnit;
using Ksp2Redux.Tools.Launcher.Localization;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    // The shared localizer also notifies bindings from the headless UI tests.
    [AvaloniaTest, NonParallelizable]
    public async Task DiskEstimateUsesLauncherLanguageOnScreenAndEnglishInDiagnostics()
    {
        var localization = LocalizationService.Default;
        string originalLanguage = localization.Culture.Name;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            localization.SetDownloadedTexts(new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["de"] = new Dictionary<string, string>
                {
                    ["Install.Disk.Estimate"] = "Speicherplatz bei {0}: Etwa {1} nötig, {2} verfügbar."
                }
            });
            localization.SetLanguage("de");

            var launcher = Create();
            var launcherMessages = new List<LogMessage>();
            await launcher.Service().ApplyWithMessagesAsync(launcher.Entry.Id, launcher.Target2, launcher.Stock, false,
                launcherMessages.Add, CancellationToken.None);

            var diagnostic = Create();
            var diagnosticMessages = new List<string>();
            await diagnostic.Service().ApplyAsync(diagnostic.Entry.Id, diagnostic.Target2, diagnostic.Stock, false,
                diagnosticMessages.Add, CancellationToken.None);

            const string english = "Disk space at ";
            const string german = "Speicherplatz bei ";
            var estimate = launcherMessages.Single(message => message.English.StartsWith(english, StringComparison.Ordinal));
            Assert.That(estimate.Localized, Does.StartWith(german));
            Assert.That(diagnosticMessages, Has.Some.StartsWith(english));
            Assert.That(diagnosticMessages, Has.None.StartsWith(german));
        }
        finally
        {
            localization.SetDownloadedTexts(new Dictionary<string, IReadOnlyDictionary<string, string>>());
            localization.SetLanguage(originalLanguage);
            CultureInfo.CurrentUICulture = originalUiCulture;
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUiCulture;
        }
    }
}
