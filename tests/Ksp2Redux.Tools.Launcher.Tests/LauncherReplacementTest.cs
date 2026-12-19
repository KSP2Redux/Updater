using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class LauncherReplacementTest
{
    private readonly RealFileSystem _fs = new();
    private readonly string _root;
    private readonly string _installed;
    private readonly string _incoming;

    public LauncherReplacementTest()
    {
        _root = _fs.Path.Combine(_fs.Path.GetTempPath(), $"redux-update-{Guid.NewGuid():N}");
        _installed = _fs.Path.Combine(_root, "KSP2 Redux.exe");
        _incoming = _fs.Path.Combine(_root, "incoming.exe");
    }

    [SetUp]
    public void SetUp()
    {
        _fs.Directory.CreateDirectory(_root);
        _fs.File.WriteAllText(_installed, "previous build");
        _fs.File.WriteAllText(_incoming, "verified replacement");
    }

    [TearDown]
    public void TearDown() => _fs.Directory.Delete(_root, true);

    [Test]
    [Platform("Win")]
    public async Task ReleasedAfterExit_InstallsOnceWindowsUnlocksTheOldLauncher()
    {
        using var held = _fs.File.Open(_installed, FileMode.Open, FileAccess.Read, FileShare.Read);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = Task.Run(() =>
        {
            started.SetResult();
            Program.ReplaceLauncherExecutable(_incoming, _installed);
        });
        await started.Task;
        await Task.Delay(350);
        held.Dispose();
        await update;

        Assert.That(_fs.File.ReadAllText(_installed), Is.EqualTo("verified replacement"));
        AssertNoTemporaryFiles();
    }

    [Test]
    [Platform("Win")]
    public void PersistentLock_PreservesThePreviousLauncherAndDownloadedFile()
    {
        using var held = _fs.File.Open(_installed, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.That(() => Program.ReplaceLauncherExecutable(_incoming, _installed),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
        Assert.That(_fs.File.ReadAllText(_installed), Is.EqualTo("previous build"));
        AssertNoTemporaryFiles();
    }

    [Test]
    [Platform("Linux")]
    public void UnixReplacement_RemainsExecutable()
    {
        if (!OperatingSystem.IsLinux()) return;
        _fs.File.SetUnixFileMode(_incoming, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Program.ReplaceLauncherExecutable(_incoming, _installed);
        Assert.That(_fs.File.GetUnixFileMode(_installed).HasFlag(UnixFileMode.UserExecute), Is.True);
        Assert.That(_fs.File.ReadAllText(_installed), Is.EqualTo("verified replacement"));
        AssertNoTemporaryFiles();
    }

    private void AssertNoTemporaryFiles()
    {
        Assert.That(_fs.File.ReadAllText(_incoming), Is.EqualTo("verified replacement"));
        Assert.That(_fs.Directory.GetFiles(_root), Is.EquivalentTo(new[] { _installed, _incoming }));
    }
}
