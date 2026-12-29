using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Installs the newest version published to a KSP2 install's channel.
/// </summary>
public sealed class UpdateCommand : ReduxCommand<UpdateSettings>
{
    protected override bool ChangesConfig => true;

    /// <inheritdoc />
    protected override async Task<int> RunAsync(
        CliContext context,
        UpdateSettings settings,
        CancellationToken cancellationToken)
    {
        var entry = context.ResolveInstallEntry(settings.Install);
        if (entry is null)
        {
            return context.FailInstallNotFound(settings.Install);
        }

        var install = context.InstallService.Ksp2;
        if (install is not { IsValid: true })
        {
            return context.FailInvalidInstall(entry);
        }

        if (install.GameVersion is null)
        {
            return context.Output.Fail(
                ExitCode.INSTALL_NOT_FOUND,
                $"Could not read the installed version out of {entry.ExePath}: {install.VersionDetectionException?.Message ?? "unknown reason"}");
        }

        var channel = CliContext.ResolveChannel(settings.Channel, entry);
        if (channel is null)
        {
            return context.Output.Fail(
                ExitCode.USAGE_ERROR,
                "No channel to update from. Name a channel, or configure one on the install.");
        }

        var loaded = await context.LoadFeedsAsync();
        if (!context.FeedService.ReleasesFeed.TryGetValue(channel, out var feed))
        {
            return context.FailFeedNotConfigured(channel, loaded);
        }

        var newest = feed.GetLatestVersion();

        if (newest is null)
        {
            return context.Output.Fail(ExitCode.VERSION_NOT_FOUND, $"Channel '{ReleaseChannels.DisplayName(channel)}' has published no versions.");
        }

        var installed = CliContext.FormatVersion(install.GameVersion);
        var latest = CliContext.FormatVersion(newest);
        var plan = feed.GetFullSourcePlan(newest);

        if (install.RequiresExplicitSelection(newest, plan))
        {
            if (!install.HasManagedCatalog)
                return context.Output.Fail(ExitCode.FEED_UNAVAILABLE,
                    $"The latest {ReleaseChannels.DisplayName(channel)} release ({latest}) is older than the installed version ({installed}). " +
                    "Use 'install' to select an older version explicitly.");

            return context.Output.Fail(ExitCode.FEED_UNAVAILABLE,
                $"The {ReleaseChannels.DisplayName(channel)} feed has no current Omni update for {installed}. " +
                "Retry later or use install to select a specific version.");
        }

        if (install.IsInstalledVersion(newest, plan))
        {
            context.Output.Heading($"'{entry.Name}' is already on {latest}, the newest build in {channel}.");
            context.Output.Payload(
                new { ok = true, updated = false, installed, latest, channel },
                () => context.Output.Result(installed));

            return ExitCode.SUCCESS;
        }

        plan ??= feed.GetPatchListToVersion(install.GameVersion, newest, install.HasManagedCatalog);

        if (settings.IsDryRun)
        {
            context.Output.Heading($"{installed} -> {latest} on channel {channel}.");
            return InstallWorkflow.Describe(context, plan, install.GameVersion, newest);
        }

        if (plan.Steps.Count == 0 && !plan.IsFullSource)
        {
            return context.Output.Fail(ExitCode.INSTALL_FAILED, $"No route from {installed} to {latest}.");
        }

        context.Output.Heading($"Updating {installed} -> {latest} on channel {channel}.");
        return await InstallWorkflow.ApplyAsync(context, plan, install, newest, cancellationToken);
    }
}
