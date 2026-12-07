using System.Diagnostics;
using Ksp2Redux.Tools.Common.Restoration;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Restoration;

/// <summary>
/// The native Unix adapter on real macOS files.
/// </summary>
[Platform("MacOsX"), System.Runtime.Versioning.SupportedOSPlatform("macos")]
public class StockArchiveMacOSTest
{
    private readonly RealFileSystem _fs = new();
    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        // The temp folder sits under /var, a symlink to /private/var, so the canonical root is the resolved one.
        string temp = _fs.Directory.ResolveLinkTarget("/var", true) is { } target
            ? _fs.Path.GetTempPath().Replace("/var/", target.FullName + "/")
            : _fs.Path.GetTempPath();
        _root = _fs.Path.Combine(temp, $"redux-native-macos-{Guid.NewGuid():N}");
        _fs.Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => _fs.Directory.Delete(_root, recursive: true);

    [Test]
    public void ReadUnixPermissions_ReadsOrdinaryFileAndDirectoryModes()
    {
        string file = Put("game/data.bin");

        Assert.That(StockArchive.ReadUnixPermissions(_fs, file), Is.EqualTo(Mode(file)));
        Assert.That(StockArchive.ReadUnixPermissions(_fs, _fs.Path.Combine(_root, "game")), Is.EqualTo(Mode(_fs.Path.Combine(_root, "game"))));
    }

    [Test]
    public void ApplyUnixPermissions_SetsTheExecutableBit()
    {
        string file = Put("KSP2.app/Contents/MacOS/Kerbal Space Program 2");

        StockArchive.ApplyUnixPermissions(_fs, file, 493);

        Assert.That(Mode(file), Is.EqualTo(493));
        Assert.That(StockArchive.UnixPermissionsMatch(_fs, file, 493), Is.True);
        Assert.That(StockArchive.UnixPermissionsMatch(_fs, file, 420), Is.False);
    }

    [Test]
    public void ReadUnixPermissions_RejectsALinkedAncestor()
    {
        string file = Put("game/data.bin");
        string alias = _fs.Path.Combine(_root, "alias");
        _fs.Directory.CreateSymbolicLink(alias, _fs.Path.Combine(_root, "game"));

        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, _fs.Path.Combine(alias, "data.bin")));
        Assert.That(StockArchive.ReadUnixPermissions(_fs, file), Is.Not.Null);
    }

    [Test]
    public void ReadUnixPermissions_RejectsACaseAlias()
    {
        Put("game/data.bin");

        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, _fs.Path.Combine(_root, "GAME/data.bin")));
    }

    [Test]
    public void ReadUnixPermissions_RejectsAFinalSymlinkAndAHardLink()
    {
        string file = Put("game/data.bin");
        string symlink = _fs.Path.Combine(_root, "game/link.bin");
        _fs.File.CreateSymbolicLink(symlink, file);
        Run("ln", file, _fs.Path.Combine(_root, "game/hard.bin"));

        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, symlink));
        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, file));
    }

    [Test]
    public void ReadUnixPermissions_AcceptsSystemAttributesAndRejectsOtherAttributes()
    {
        string system = Put("game/system.bin");
        string foreign = Put("game/foreign.bin");
        foreach (string name in new[] { "com.apple.provenance", "com.apple.quarantine", "com.apple.metadata:kMDItemWhereFroms" })
            Run("xattr", "-w", name, "1", system);
        Run("xattr", "-w", "user.redux.test", "1", foreign);

        Assert.That(StockArchive.ReadUnixPermissions(_fs, system), Is.Not.Null);
        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, foreign));
    }

    [Test]
    public void ReadUnixPermissions_RejectsAnAccessControlList()
    {
        string file = Put("game/data.bin");
        Run("chmod", "+a", "everyone allow read", file);

        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, file));
    }

    [Test]
    public void UnixPermissionsMatch_RejectsAForeignGroupWithAnExplanation()
    {
        string file = Put("game/data.bin");
        Run("chgrp", "everyone", file);

        var failure = Assert.Throws<InvalidDataException>(() => StockArchive.UnixPermissionsMatch(_fs, file, Mode(file)));
        Assert.That(failure!.Message, Does.Contain("own group"));
    }

    [Test]
    public void ReadUnixPermissions_RejectsFileFlags()
    {
        string file = Put("game/hidden.bin");
        Run("chflags", "hidden", file);

        Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, file));
    }

    [Test]
    public void ReadUnixPermissions_AcceptsTheStoredFormOfANonAsciiName()
    {
        string composed = Put("Spill\u00e5/data.bin");

        Assert.That(StockArchive.ReadUnixPermissions(_fs, composed), Is.Not.Null);
        Assert.Throws<InvalidDataException>(() =>
            StockArchive.ReadUnixPermissions(_fs, _fs.Path.Combine(_root, "Spilla\u030a/data.bin")));
    }

    [Test]
    public void FlushPreparedLinuxTree_FlushesEveryEntryAndRejectsALink()
    {
        Put("stage/a/data.bin");
        Put("stage/b/c/data.bin");
        string stage = _fs.Path.Combine(_root, "stage");

        StockArchive.FlushPreparedLinuxTree(_fs, stage);

        _fs.File.CreateSymbolicLink(_fs.Path.Combine(stage, "a/link.bin"), _fs.Path.Combine(stage, "a/data.bin"));
        Assert.Throws<IOException>(() => StockArchive.FlushPreparedLinuxTree(_fs, stage));
    }

    [Test]
    public void PublishLinuxDirectory_MovesOnlyToAnAbsentDestination()
    {
        Put("stage/data.bin");
        Put("taken/data.bin");
        string stage = _fs.Path.Combine(_root, "stage");

        Assert.Throws<IOException>(() => StockArchive.PublishLinuxDirectory(_fs, stage, _fs.Path.Combine(_root, "taken")));
        StockArchive.PublishLinuxDirectory(_fs, stage, _fs.Path.Combine(_root, "published"));

        Assert.That(_fs.File.Exists(_fs.Path.Combine(_root, "published/data.bin")), Is.True);
        Assert.That(_fs.Directory.Exists(stage), Is.False);
    }

    private string Put(string relative)
    {
        string path = _fs.Path.Combine(_root, relative);
        StockArchive.CreateDirectory(_fs, _fs.Path.GetDirectoryName(path)!);
        _fs.File.WriteAllText(path, relative);
        return path;
    }

    private int Mode(string path) => (int)_fs.File.GetUnixFileMode(path);

    private static void Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardError = true })!;
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, process.StandardError.ReadToEnd());
    }
}
