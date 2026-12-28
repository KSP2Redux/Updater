using System.ComponentModel;
using System.Runtime.InteropServices;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    [Test]
    [Platform("Win")]
    [NonParallelizable]
    public async Task ApplyToFolder_KeepsHighQoSUntilCommittedCleanupFinishes()
    {
        const uint executionSpeed = 1;
        const uint ignoreTimerResolution = 4;
        var original = ReadWindowsPowerPolicy();
        // Begin with explicit EcoQoS and an independent timer-resolution policy.
        var idle = new WindowsPowerPolicy(1, executionSpeed | ignoreTimerResolution, executionSpeed | ignoreTimerResolution);
        var high = idle with { StateMask = ignoreTimerResolution };
        var fixture = Create();
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var continueCleanup = new ManualResetEventSlim();
        var coordinator = fixture.Service(engineFault: (step, after) =>
        {
            if (step == "retirement-delete-file" && !after && deleting.TrySetResult())
                continueCleanup.Wait(TimeSpan.FromSeconds(15));
        }, cleanup: queue);
        var service = PlanService(fixture, coordinator);
        var plan = new InstallPlan
        {
            FullSourceInstallationId = fixture.Entry.Id,
            FullSourceTarget = fixture.Target2,
            FullSourceStock = fixture.Stock,
        };

        WriteWindowsPowerPolicy(idle);
        try
        {
            await service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            await deleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(queue.Completion.IsCompleted, Is.False);
            Assert.That(ReadWindowsPowerPolicy(), Is.EqualTo(high), "The plan has returned while cleanup is still active.");

            using (var concurrent = InstallQualityOfService.Acquire(null))
            {
                continueCleanup.Set();
                await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.That(ReadWindowsPowerPolicy(), Is.EqualTo(high), "An overlapping scope still needs High QoS.");
            }
            Assert.That(ReadWindowsPowerPolicy(), Is.EqualTo(idle));
        }
        finally
        {
            try
            {
                continueCleanup.Set();
                await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally
            {
                WriteWindowsPowerPolicy(original);
            }
        }
    }

    [Test]
    [Platform("Win")]
    [NonParallelizable]
    public async Task ApplyToFolder_RequestsHighQoSBeforePreparationAndRestoresItOnCancellation()
    {
        var original = ReadWindowsPowerPolicy();
        var automatic = new WindowsPowerPolicy(1, 0, 0);
        var fixture = Create();
        var service = PlanService(fixture, fixture.Service());
        var identity = fixture.Target2.Identity;
        var plan = new InstallPlan
        {
            FullSourceReleaseId = identity.ReleaseId,
            FullSourceChannel = identity.Channel,
            FullSourceVersion = identity.Version,
        };
        using var cancellation = new CancellationTokenSource();
        fixture.Preparation.Setup(prep => prep.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null,
                cancellation.Token, It.IsAny<Action<long, long>>(), It.IsAny<Action<LogMessage>>()))
            .Returns(() =>
            {
                Assert.That(ReadWindowsPowerPolicy(), Is.EqualTo(new WindowsPowerPolicy(1, 1, 0)));
                cancellation.Cancel();
                return Task.FromCanceled<(FullSourcePreparedTarget, FullSourceStockPreparation?)>(cancellation.Token);
            });

        WriteWindowsPowerPolicy(automatic);
        try
        {
            await Assert.CatchAsync<OperationCanceledException>(() => service.ApplyToFolder(plan, fixture.Install, _ => { },
                (_, _) => { }, (_, _) => { }, cancellation.Token));
            Assert.That(ReadWindowsPowerPolicy(), Is.EqualTo(automatic));
        }
        finally
        {
            WriteWindowsPowerPolicy(original);
        }
    }

    private static InstallPlanService PlanService(Fixture fixture, IFullSourceInstallationService coordinator) =>
        new(fixture.Fs, Mock.Of<ICacheService>(), new MockEnvironmentProvider(), Mock.Of<IAssemblyService>(),
            Mock.Of<IModuleDefinitionService>(), new ZipFileService(fixture.Fs), fixture.Space,
            Mock.Of<IPatchDownloadService>(), fixture.Configuration, Mock.Of<IInstallationStateService>(),
            fullSource: coordinator, preparation: fixture.Preparation.Object);

    private static WindowsPowerPolicy ReadWindowsPowerPolicy()
    {
        var policy = new WindowsPowerPolicy(1, 0, 0);
        if (!GetProcessInformation(GetCurrentProcess(), 4, ref policy, 12))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return policy;
    }

    private static void WriteWindowsPowerPolicy(WindowsPowerPolicy policy)
    {
        if (!SetProcessInformation(GetCurrentProcess(), 4, in policy, 12))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowsPowerPolicy(uint Version, uint ControlMask, uint StateMask);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern safe nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern safe bool GetProcessInformation(nint process, int informationClass,
        ref WindowsPowerPolicy information, uint informationSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern safe bool SetProcessInformation(nint process, int informationClass,
        in WindowsPowerPolicy information, uint informationSize);
}
