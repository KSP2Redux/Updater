using System.Diagnostics;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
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
    public void SamePathReplacementCannotLaunchSelfCleanup()
    {
        string alias = _fs.Path.Combine(_root, ".", _fs.Path.GetFileName(_installed));
        Assert.Throws<InvalidDataException>(() => Program.ReplaceLauncherExecutable(_installed, alias));
        Assert.That(_fs.File.ReadAllText(_installed), Is.EqualTo("previous build"));
        AssertNoTemporaryFiles();
    }

    [Test]
    public void CleanupCannotDeleteRunningLauncher()
    {
        string name = _fs.Path.GetFileName(_installed);
        string alias = _fs.Path.Combine(_root, ".", OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name);
        Assert.Throws<InvalidDataException>(() => Program.DeletePreviousLauncher(_installed, alias));
        Assert.That(_fs.File.ReadAllText(_installed), Is.EqualTo("previous build"));
        Program.DeletePreviousLauncher(_installed, _incoming);
        Assert.That(_fs.File.Exists(_incoming), Is.False);
    }

    [Test]
    public void RetryFromUpdateDirectoryKeepsTheRunningDownloadAndSelectsAnotherPath()
    {
        string asset = _fs.Path.GetFileName(_incoming);
        string path = UpdateService.PrepareDownloadPath(_fs, _root, asset, _fs.Path.Combine(_root, ".", asset));
        _fs.File.WriteAllText(path, "next release");
        Assert.That(_fs.File.ReadAllText(_incoming), Is.EqualTo("verified replacement"));
        Assert.That(_fs.File.ReadAllText(path), Is.EqualTo("next release"));
        Assert.That(_fs.File.Exists(_installed), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win,Linux")]
    public async Task ReusedParentIdLeavesAnUnrelatedProcessRunning(bool sameImage)
    {
        // A test-owned reader waits on a private pipe until the test closes it.
        string reader = OperatingSystem.IsWindows()
            ? _fs.Path.Combine(SystemEnvironmentProvider.Instance.GetFolderPath(Environment.SpecialFolder.System), "findstr.exe")
            : "/bin/cat";
        var start = new ProcessStartInfo(reader)
        {
            WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (OperatingSystem.IsWindows()) start.ArgumentList.Add("unused");
        using var child = Process.Start(start) ?? throw new IOException("Could not start the test reader.");
        try
        {
            Assert.That(child.HasExited, Is.False);
            Program.TryKillParent(child.Id, sameImage ? reader : _installed);
            Assert.That(child.HasExited, Is.False);
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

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
