using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;

namespace Ksp2Redux.Tools.Cli.Commands;

/// <summary>
/// Removes Redux from a KSP2 install, returning it to stock.
/// </summary>
public sealed class UninstallCommand : ReduxCommand<UninstallSettings>
{
    protected override bool ChangesConfig => true;

    /// <inheritdoc />
    protected override async Task<int> RunAsync(
        CliContext context,
        UninstallSettings settings,
        CancellationToken cancellationToken)
    {
        var entry = context.ResolveInstallEntry(settings.Install);
        if (entry is null)
        {
            return context.FailInstallNotFound(settings.Install);
        }

        var install = context.InstallService.Ksp2;
        string? interrupted = install?.InterruptedLegacyRestoreRoot;
        if (install is null || (!install.IsValid && (interrupted is null || install.ExePath != entry.ExePath)))
        {
            return context.Output.Fail(
                ExitCode.INSTALL_NOT_FOUND,
                $"'{entry.Name}' does not point at a valid KSP2 install: {entry.ExePath}");
        }

        string root = interrupted ?? install.InstallDir;
        bool hasUninstallState;
        try
        {
            hasUninstallState = context.FileSystem.File.Exists(context.FileSystem.Path.Combine(root, "uninstall.zip")) ||
                context.FullSourceInstallationService?.HasCatalog(root) == true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return context.Output.Fail(ExitCode.INSTALL_FAILED, e.Message);
        }
        if (!hasUninstallState && (install.Distribution == Distribution.Redux || interrupted is not null))
        {
            return context.Output.Fail(
                ExitCode.INSTALL_FAILED,
                $"'{entry.Name}' has no uninstall.zip to restore the stock files from. Verify the game files in Steam or Epic to return it to stock.");
        }

        if (!hasUninstallState)
        {
            context.Output.Heading($"{entry.Name} is already {install.Distribution}, nothing to remove.");
            context.Output.Payload(new { ok = true, removed = false, distribution = install.Distribution.ToString() },
                () => context.Output.Result("stock"));
            return ExitCode.SUCCESS;
        }

        // A script that never had a terminal to answer on keeps running unattended, because this
        // command has always done that.
        var answer = CliConfirm.Ask(
            context.Output,
            settings.AssumeYes,
            $"Remove Redux from '{entry.Name}' and return it to stock?",
            requireAnswer: false);

        if (answer == ConfirmAnswer.Declined)
        {
            return context.Output.Fail(ExitCode.CANCELLED, "Nothing was removed.");
        }

        var plan = new InstallPlan();
        plan.Uninstall(interruptedInstallationId: interrupted is null ? null : entry.Id);
        context.InstallPlanService.Describe(plan, line => context.Output.Detail(line.English));

        try
        {
            await CliProgressDisplay.RunAsync(
                context.Output,
                (log, _, steps) => context.InstallPlanService.ApplyToFolder(
                    plan,
                    root,
                    line => log(line.English),
                    (_, _) => { },
                    steps,
                    cancellationToken));
        }
        catch (OperationCanceledException)
        {
            return context.Output.Fail(ExitCode.CANCELLED, "Uninstall cancelled. The install may be in a partial state.");
        }
        catch (InstallFailedException e)
        {
            return context.Output.Fail(ExitCode.INSTALL_FAILED, e.Message);
        }
        catch (Exception e)
        {
            return context.Output.Fail(ExitCode.INSTALL_FAILED, e.Message);
        }

        context.InstallService.TryLoadKsp2Install();
        context.Output.Payload(
            new
            {
                ok = true,
                removed = true,
                distribution = context.InstallService.Ksp2?.Distribution.ToString(),
            },
            () => context.Output.Result("stock"));

        return ExitCode.SUCCESS;
    }
}
