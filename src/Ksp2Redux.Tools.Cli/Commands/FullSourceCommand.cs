using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Drives the production full-source coordinator without a local-file authentication bypass.
/// </summary>
public class FullSourceCommand : ReduxCommand<FullSourceSettings>
{
    private const string NO_CATALOG = "The installation has no full-source catalog.";

    protected override bool ChangesConfig => true;

    /// <inheritdoc />
    protected override async Task<int> RunAsync(CliContext context, FullSourceSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            return await RunOperationAsync(context, settings, cancellationToken);
        }
        catch (Exception e) when (InstallWorkflow.RecoveryMessage(e) is { } message)
        {
            return context.Output.Fail(ExitCode.INSTALL_FAILED, message);
        }
    }

    private static async Task<int> RunOperationAsync(CliContext context, FullSourceSettings settings, CancellationToken cancellationToken)
    {
        var entry = settings.Operation == "recover"
            ? context.FindInstallEntry(settings.Install) : context.ResolveInstallEntry(settings.Install);
        if (entry is null)
            return context.FailInstallNotFound(settings.Install);
        IFullSourceInstallationService coordinator = context.FullSourceInstallationService
            ?? throw new InvalidOperationException("The full-source coordinator is not registered.");
        string installRoot = context.FileSystem.Path.GetDirectoryName(entry.ExePath)!;
        FullSourceInstallationStatus? status;
        switch (settings.Operation)
        {
            case "recover":
                bool hadCatalog = coordinator.HasCatalog(installRoot);
                using (InstallQualityOfService.Acquire(context.LogService))
                    status = await Task.Run(() => coordinator.Reconcile(entry.Id, installRoot), cancellationToken);
                if (hadCatalog && status is null && !coordinator.HasCatalog(installRoot))
                {
                    context.Output.Payload(new { ok = true, installationId = entry.Id, result = "Released" },
                        () => context.Output.Result("The previous installation record was released. No recovery is pending."));
                    return ExitCode.SUCCESS;
                }
                break;
            case "uninstall":
                if (!coordinator.HasCatalog(installRoot))
                    return context.Output.Fail(ExitCode.INSTALL_NOT_FOUND, NO_CATALOG);
                if (CliConfirm.Ask(context.Output, settings.AssumeYes,
                        $"Return '{entry.Name}' to its original stock generation?", requireAnswer: false) == ConfirmAnswer.Declined)
                    return context.Output.Fail(ExitCode.CANCELLED, "Nothing was removed.");
                status = await Task.Run(() => context.InstallPlanService.UninstallToStockAsync(entry.Id,
                    installRoot, line => context.Output.Progress(line.English), cancellationToken), cancellationToken);
                break;
            case "apply":
            case "repair":
            {
                if (string.IsNullOrWhiteSpace(settings.Release))
                    return context.Output.Fail(ExitCode.USAGE_ERROR, "An independently authenticated release identity is required.");
                using var qos = InstallQualityOfService.Acquire(context.LogService);
                string channel = settings.Channel ?? entry.ReleaseChannel;
                bool repair = settings.Operation == "repair";
                if (repair && !coordinator.HasCatalog(installRoot))
                    throw new InvalidDataException("Initial full-source conversion requires independently verified stock and ownership.");
                var plan = await context.FullSourcePreparationService.ResolveInstallPlanAsync(settings.Release, channel,
                    cancellationToken, repair);
                await context.InstallPlanService.ApplyToFolder(plan, installRoot,
                    line => context.Output.Progress(line.English), (_, _) => { }, (_, _) => { }, cancellationToken);
                status = coordinator.Reconcile(entry.Id, installRoot);
                break;
            }
            default:
                return context.Output.Fail(ExitCode.USAGE_ERROR, "Choose apply, repair, uninstall or recover.");
        }
        if (status is null)
            return context.Output.Fail(ExitCode.INSTALL_NOT_FOUND, NO_CATALOG);
        context.Output.Payload(new
        {
            ok = status.ArchiveFailure is null, installationId = status.InstallationId,
            generation = status.Generation.BaselineIdentity, release = status.Release,
            result = status.TransactionResult?.ToString(), archiveFailure = status.ArchiveFailure?.Message
        }, () => context.Output.Result(status.Generation.BaselineIdentity));
        return status.ArchiveFailure is null ? ExitCode.SUCCESS : ExitCode.INSTALL_FAILED;
    }
}
