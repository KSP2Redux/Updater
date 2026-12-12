using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [Test, Platform("Win,Linux")]
    public Task NativeHistoricalStageCleanup_PreservesWholeStageWithLockedFile() =>
        AssertHistoricalStageLockAsync((fixture, stage) =>
            fixture.Fs.FileStream.New(At(fixture.Fs, stage, WEM), FileMode.Open, FileAccess.Read, FileShare.Read));

    [Test, Platform("Linux")]
    public Task NativeHistoricalStageCleanup_PreservesWholeStageWithLockedDirectory() =>
        AssertHistoricalStageLockAsync((fixture, stage) => LockLegacyStageDirectory(At(fixture.Fs, stage, "empty")));

    [Test, Platform("Linux")]
    public Task NativeHistoricalStageCleanup_PreservesWholeStageWithRecordLock() =>
        AssertHistoricalStageLockAsync((fixture, stage) => LockLegacyStageFileRange(At(fixture.Fs, stage, WEM)));

    private static async Task AssertHistoricalStageLockAsync(Func<Fixture, string, IDisposable> acquireLock)
    {
        var fs = new RealFileSystem();
        string temp = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(fs.Path.GetTempPath()));
        string root = fs.Path.GetFullPath(fs.Path.Combine(temp, $"redux-historical-stage-{Guid.NewGuid():N}"));
        if (fs.Path.GetDirectoryName(root) != temp || fs.Path.Exists(root))
            throw new InvalidDataException("The historical stage fixture requires a fresh temporary root.");
        fs.Directory.CreateDirectory(root);
        try
        {
            Fixture fixture = Create(fs, root);
            fixture.Os.Setup(service => service.IsWindows()).Returns(OperatingSystem.IsWindows());
            fixture.Os.Setup(service => service.IsLinux()).Returns(OperatingSystem.IsLinux());
            string oldStage = PutHistoricalStage(fixture, hoursOld: 13);

            using (acquireLock(fixture, oldStage))
            {
                await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
                AssertTree(fs, oldStage, fixture.Target);
                Assert.That(fs.Directory.Exists(At(fs, oldStage, "empty")), Is.True);
            }

            var current = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
            Assert.That(fs.Directory.Exists(oldStage), Is.False);
            AssertTree(fs, current.SourceRoot, fixture.Target);
            AssertTree(fs, fixture.Install, fixture.Stock);
        }
        finally
        {
            fs.Directory.Delete(root, recursive: true);
        }
    }

    private static SafeFileHandle LockLegacyStageDirectory(string path)
    {
        const int exclusiveNonBlocking = 2 | 4;
        SafeFileHandle handle = OpenLegacyStageLockHandle(path);
        if (LockLegacyStageFixture(handle.DangerousGetHandle().ToInt32(), exclusiveNonBlocking) == 0)
            return handle;

        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException($"Unable to lock a test stage directory. errno {error}.");
    }

    private static SafeFileHandle LockLegacyStageFileRange(string path)
    {
        const int setOpenFileDescriptionLock = 37;
        SafeFileHandle handle = OpenLegacyStageLockHandle(path);
        // The read lock extends from the beginning of the file through its current and future end.
        var range = new LegacyStageFixtureFileLock { Type = 0, Whence = 0, Start = 0, Length = 0, Pid = 0 };
        if (LockLegacyStageFixtureRange(handle.DangerousGetHandle().ToInt32(), setOpenFileDescriptionLock, ref range) == 0)
            return handle;

        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException($"Unable to lock a test stage file range. errno {error}.");
    }

    private static SafeFileHandle OpenLegacyStageLockHandle(string path)
    {
        const int readOnly = 0;
        int fd = OpenLegacyStageFixture(path, readOnly);
        if (fd < 0)
            throw new IOException($"Unable to open a test stage path. errno {Marshal.GetLastPInvokeError()}.");
        return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyStageFixtureFileLock
    {
        internal short Type;
        internal short Whence;
        internal long Start;
        internal long Length;
        internal int Pid;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static safe extern int OpenLegacyStageFixture([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static safe extern int LockLegacyStageFixture(int fd, int operation);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static safe extern int LockLegacyStageFixtureRange(int fd, int operation, ref LegacyStageFixtureFileLock range);
}
