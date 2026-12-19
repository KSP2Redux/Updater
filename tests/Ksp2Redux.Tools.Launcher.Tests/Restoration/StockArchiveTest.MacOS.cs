using System.Diagnostics;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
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
        string temp = StockArchiveTest.ResolvedTemporaryDirectory(_fs);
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
        string alias = _fs.Path.Combine(_root, "GAME/data.bin");
        if (_fs.File.Exists(alias))
            Assert.Throws<InvalidDataException>(() => StockArchive.ReadUnixPermissions(_fs, alias));
        else
        {
            // On case-sensitive APFS these are two distinct paths.
            Put("GAME/data.bin");
            Assert.That(StockArchive.ReadUnixPermissions(_fs, alias), Is.EqualTo(Mode(alias)));
        }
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
    public void ApplyUnixPermissions_AcceptsAnInheritedSupplementaryGroup()
    {
        // APFS inherits the containing folder's group, even when it differs from the user's primary group.
        Run("chgrp", "everyone", _root);
        string file = Put("game/data.bin");
        string game = _fs.Path.GetDirectoryName(file)!;

        Assert.That(StockArchive.ReadUnixPermissions(_fs, game), Is.EqualTo(Mode(game)));
        StockArchive.ApplyUnixPermissions(_fs, file, 448);

        Assert.That(StockArchive.ReadUnixPermissions(_fs, file), Is.EqualTo(448));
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
    public async Task CreateAsync_RejectsANormalizationAliasOfTheSourceBeforeStaging()
    {
        const string name = "Spill\u00e5.bin";
        string source = Put(name);
        string alias = _fs.Path.Combine(_root, "Spilla\u030a.bin");
        byte[] original = _fs.File.ReadAllBytes(source);
        var manifest = new StockBaselineManifest("stock", "owned APFS source",
            [new StockBaselineFile(name, original.Length, Convert.ToHexString(SHA256.HashData(original)))]);
        var archive = new StockArchive(_fs, new ZipFileService(_fs),
            availableSpace: _ => throw new AssertionException("A destination alias must fail before archive creation."));

        await Assert.ThrowsAsync<InvalidDataException>(() => archive.CreateAsync(_root, alias, manifest));
        Assert.That(_fs.File.ReadAllBytes(source), Is.EqualTo(original));
    }

    [Test]
    public void PublishFile_RejectsALinkedDestinationParentBeforeMoving()
    {
        string candidate = Put("stage/data.bin");
        string destination = _fs.Path.Combine(_root, "game");
        string alias = _fs.Path.Combine(_root, "alias");
        _fs.Directory.CreateDirectory(destination);
        _fs.Directory.CreateSymbolicLink(alias, destination);

        Assert.Throws<InvalidDataException>(() =>
            StockArchive.PublishFile(_fs, candidate, _fs.Path.Combine(alias, "data.bin"), overwrite: false));
        Assert.That(_fs.File.ReadAllText(candidate), Is.EqualTo("stage/data.bin"));
        Assert.That(_fs.File.Exists(_fs.Path.Combine(destination, "data.bin")), Is.False);
    }

    [Test]
    public void PublishFile_RejectsANormalizationAliasBeforeReplacing()
    {
        string candidate = Put("candidate.bin");
        string existing = Put("Spill\u00e5.bin");
        string alias = _fs.Path.Combine(_root, "Spilla\u030a.bin");

        Assert.Throws<InvalidDataException>(() => StockArchive.PublishFile(_fs, candidate, alias, overwrite: true));
        Assert.That(_fs.File.ReadAllText(candidate), Is.EqualTo("candidate.bin"));
        Assert.That(_fs.File.ReadAllText(existing), Is.EqualTo("Spill\u00e5.bin"));
    }

    [Test]
    public void PublishFile_RejectsAChangeOfGroupBeforeReplacing()
    {
        string candidate = Put("stage/data.bin");
        string game = _fs.Path.Combine(_root, "game");
        _fs.Directory.CreateDirectory(game);
        Run("chgrp", "everyone", game);
        string existing = Put("game/data.bin");

        Assert.Throws<InvalidDataException>(() => StockArchive.PublishFile(_fs, candidate, existing, overwrite: true));
        Assert.That(_fs.File.ReadAllText(candidate), Is.EqualTo("stage/data.bin"));
        Assert.That(_fs.File.ReadAllText(existing), Is.EqualTo("game/data.bin"));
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
