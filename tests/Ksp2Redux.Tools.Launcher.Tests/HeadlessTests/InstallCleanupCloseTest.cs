using Avalonia.Headless.NUnit;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Views;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.HeadlessTests;

public class InstallCleanupCloseTest
{
    [AvaloniaTest]
    public async Task NormalCloseWaitsForCommittedCleanupAndClosesAutomatically()
    {
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        using var release = new ManualResetEventSlim();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new MainWindow { InstallCleanup = queue };
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        queue.Enqueue(Guid.NewGuid(), () =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The test did not release window cleanup.");
        });
        try
        {
            window.Close();
            Assert.That(window.IsVisible, Is.True);
            Assert.That(closed.Task.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
        }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(queue.Completion.IsCompletedSuccessfully, Is.True);
    }
}
