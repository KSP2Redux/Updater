using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Infrastructure;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class LauncherInstanceTest
{
    private readonly string _name = $"Ksp2Redux.Launcher.Test.{Guid.NewGuid():N}";

    private Task<int> Run<T>(ReduxCommand<T> command, T settings, Func<Task<int>>? action = null) where T : BaseSettings =>
        command.RunGuardedAsync(settings, new CliOutput(new StringWriter(), isJson: true),
            () => LauncherInstance.TryReserve(_name), _ => action?.Invoke() ?? Task.FromResult(ExitCode.SUCCESS));

    [Test]
    public async Task InstallHoldsTheMarkerAcrossAwaitButAllowsReaders()
    {
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var install = Run(new InstallCommand(), new InstallSettings(), () => finish.Task);
        try
        {
            using var gui = LauncherInstance.TryReserve(_name);
            Assert.That(gui, Is.Null);
            Assert.That(await Run(new UninstallCommand(), new UninstallSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new UpdateCommand(), new UpdateSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new SelfUpdateCommand(), new SelfUpdateSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new SelfUninstallCommand(), new SelfUninstallSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new SelfUpdateCommand(), new SelfUpdateSettings { CheckOnly = true }), Is.EqualTo(ExitCode.SUCCESS));
            Assert.That(await Run(new BundlesConvertCommand(), new BundlesConvertSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new BundlesRevertCommand(), new BundlesRevertSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new CacheClearCommand(), new CacheClearSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
            Assert.That(await Run(new BundlesVerifyCommand(), new BundlesVerifySettings()), Is.EqualTo(ExitCode.SUCCESS));
            Assert.That(await Run(new BundlesConvertCommand(), new BundlesConvertSettings { IsDryRun = true }), Is.EqualTo(ExitCode.SUCCESS));
            Assert.That(await Run(new CurrentCommand(), new CurrentSettings()), Is.EqualTo(ExitCode.SUCCESS));
        }
        finally
        {
            finish.SetResult(ExitCode.SUCCESS);
            await install;
        }

        Assert.That(await Run(new UninstallCommand(), new UninstallSettings()), Is.EqualTo(ExitCode.SUCCESS));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FailedOrCancelledUpdateReleasesTheMarker(bool cancelled)
    {
        async Task<int> FailAsync()
        {
            await Task.Yield();
            using var gui = LauncherInstance.TryReserve(_name);
            Assert.That(gui, Is.Null);
            if (cancelled) throw new OperationCanceledException();
            throw new IOException("Interrupted update.");
        }

        Task UpdateAsync() => Run(new UpdateCommand(), new UpdateSettings(), FailAsync);
        if (cancelled)
            await Assert.ThrowsAsync<OperationCanceledException>(UpdateAsync);
        else
            await Assert.ThrowsAsync<IOException>(UpdateAsync);
        Assert.That(await Run(new InstallCommand(), new InstallSettings()), Is.EqualTo(ExitCode.SUCCESS));
    }

    [Test]
    public async Task GuiSelfUpdateRetainsTheMarkerAcrossHandoff()
    {
        IDisposable? successor;
        using (var original = LauncherInstance.TryReserve(_name))
        {
            Assert.That(original, Is.Not.Null);
            var environment = SystemEnvironmentProvider.Instance;
            successor = LauncherInstance.TryReserve(_name, environment.ProcessId, environment.ProcessPath);
        }
        using (successor)
        {
            Assert.That(successor, Is.Not.Null);
            Assert.That(await Run(new InstallCommand(), new InstallSettings()), Is.EqualTo(ExitCode.CONFIG_WRITE_FAILED));
        }
        Assert.That(await Run(new InstallCommand(), new InstallSettings()), Is.EqualTo(ExitCode.SUCCESS));
    }

    [Test]
    public void BlockedUpdateCannotOpenASecondDesktopWhileItsParentIsRunning()
    {
        var environment = SystemEnvironmentProvider.Instance;
        using (var original = LauncherInstance.TryReserve(_name))
        {
            Assert.That(original, Is.Not.Null);
            var handoff = LauncherInstance.TryReserve(_name, environment.ProcessId, environment.ProcessPath);
            Assert.That(handoff, Is.Not.Null);
            using var secondWindow = LauncherInstance.TryReserveAfterFailedUpdate(handoff!, _name);
            Assert.That(secondWindow, Is.Null);
        }

        var incoming = LauncherInstance.TryReserve(_name, int.MaxValue, environment.ProcessPath);
        Assert.That(incoming, Is.Not.Null);
        using var recoveryWindow = LauncherInstance.TryReserveAfterFailedUpdate(incoming!, _name);
        Assert.That(recoveryWindow, Is.Not.Null);
        using var writer = LauncherInstance.TryReserve(_name);
        Assert.That(writer, Is.Null);
    }

    [Test]
    public void InvalidUpdateParentDoesNotBypassAnotherWriter()
    {
        var environment = SystemEnvironmentProvider.Instance;
        using (var writer = LauncherInstance.TryReserve(_name))
        {
            Assert.That(writer, Is.Not.Null);
            using var stale = LauncherInstance.TryReserve(_name, int.MaxValue, environment.ProcessPath);
            using var unrelated = LauncherInstance.TryReserve(_name, environment.ProcessId, "unrelated");
            using var pidOnly = LauncherInstance.TryReserve(_name, environment.ProcessId);
            Assert.That(stale, Is.Null);
            Assert.That(unrelated, Is.Null);
            Assert.That(pidOnly, Is.Null);
        }
        using var replacement = LauncherInstance.TryReserve(_name, int.MaxValue, environment.ProcessPath);
        Assert.That(replacement, Is.Not.Null);
    }
}
