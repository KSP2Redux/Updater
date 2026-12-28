using System.Runtime.Versioning;
using System.Security.Cryptography;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.BundleConversion.Tests;

/// <summary>
/// Exercise source protection and live path checks through the native recipe preparation pipeline.
/// </summary>
[Platform("Win,Linux,MacOsX")]
public class ReleaseRecipeSourceProtectionTest
{
    private readonly ReleaseRecipePipeline _pipeline = new(new RealFileSystem());
    private DirectoryInfo _root = null!;
    private string _stock = null!;
    private string _artifact = null!;
    private string _stage = null!;
    private StockBaselineManifest _baseline = null!;
    private ReleaseRecipePublication _publication = null!;

    /// <summary>
    /// Create a native fixture with a canonical root and, on Windows, support for protected reads.
    /// </summary>
    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("ReduxRecipe-");
        if (OperatingSystem.IsMacOS() && _root.FullName.StartsWith("/var/", StringComparison.Ordinal))
            _root = new DirectoryInfo($"/private{_root.FullName}");
        if (OperatingSystem.IsWindows())
        {
            var drive = new DriveInfo(_root.Root.FullName);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
                Assert.Ignore("The test requires a local NTFS or ReFS volume.");
        }

        _stock = _root.CreateSubdirectory("stock").FullName;
        _artifact = Path.Combine(_root.FullName, "artifact");
        _stage = Path.Combine(_root.FullName, "stage");
    }

    /// <summary>
    /// Deleting all fixture files also detects leaked handles on exceptional exits.
    /// </summary>
    [TearDown]
    public void TearDown() => _root.Delete(true);

    /// <summary>
    /// Deny writes during reconstruction and prove that the final verification needs no source data reads.
    /// </summary>
    /// <param name="count">The number of sources, in increasing size order.</param>
    /// <param name="unityFs">True to read decoded bundle data through the protected handle.</param>
    [TestCase(65, false)]
    [TestCase(1, true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void ProtectedSourceDoesNotNeedASecondRead(int count, bool unityFs)
    {
        Publish(count, unityFs);
        string name = _baseline.Files[^1].Path;
        string source = Path.Combine(_stock, name);
        bool locked = false;
        using (FileStream reader = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Prepare(phase =>
            {
                if (phase.StartsWith("Source files verified.", StringComparison.Ordinal))
                {
                    Assert.Throws<IOException>(() =>
                        File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());
                }
                if (!phase.StartsWith("Reconstruction complete.", StringComparison.Ordinal))
                    return;

                // A different handle may still query identity and length, but cannot rehash these bytes.
                reader.Lock(0, reader.Length);
                locked = true;
            });
        }
        Assert.That(locked, Is.True);
        Assert.That(File.ReadAllBytes(Path.Combine(_stage, name)),
            Is.EqualTo(File.ReadAllBytes(Path.Combine(_root.FullName, "target", name))));
        using var exclusive = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// A same-size change to an evicted source still invalidates an otherwise correct stage.
    /// </summary>
    [Test, Platform("Win")]
    public void EvictedSourceStillRequiresItsFullDigest()
    {
        // The first and smallest file falls outside the 64 pins and the 16 cached readers.
        Publish(81);
        var error = Assert.Throws<InvalidDataException>(() => Prepare(phase =>
        {
            if (phase.StartsWith("Reconstruction complete.", StringComparison.Ordinal))
                ChangeFirstSource();
        }));
        Assert.That(error!.Message, Does.Contain("SHA-256 mismatch"));
        Assert.That(Directory.Exists(_stage), Is.False);
    }

    /// <summary>
    /// A later preparation on the same pipeline must independently hash the source again.
    /// </summary>
    /// <param name="count">The number of files to verify before the stage is created.</param>
    [TestCase(1)]
    [TestCase(4)]
    public void ChangedSourceFailsOnNextPreparation(int count)
    {
        Publish(count);
        Prepare(_ => { });
        ChangeFirstSource();
        _stage = Path.Combine(_root.FullName, "second-stage");
        var error = Assert.Throws<InvalidDataException>(() => Prepare(_ => Assert.Fail("The initial verification must fail.")));
        Assert.That(error!.Message, Does.Contain("SHA-256 mismatch"));
        Assert.That(Directory.Exists(_stage), Is.False);
    }

    /// <summary>
    /// Replacing the live path does not change the bytes behind the original Unix file descriptor.
    /// </summary>
    [Test, Platform("Linux,MacOsX")]
    public void CachedSourceRechecksTheReplacementFile()
    {
        Publish(1);
        string source = Path.Combine(_stock, _baseline.Files[0].Path);
        string replacement = Path.Combine(_root.FullName, "replacement");
        byte[] bytes = File.ReadAllBytes(source);
        bytes[^1] ^= 1;
        File.WriteAllBytes(replacement, bytes);

        var error = Assert.Throws<InvalidDataException>(() => Prepare(phase =>
        {
            if (phase.StartsWith("Reconstruction complete.", StringComparison.Ordinal))
                File.Move(replacement, source, overwrite: true);
        }));
        Assert.That(error!.Message, Does.Contain("SHA-256 mismatch"));
        Assert.That(Directory.Exists(_stage), Is.False);
    }

    /// <summary>
    /// Fresh listings must catch case collisions introduced after the initial verification.
    /// </summary>
    [Test, Platform("Linux")]
    public void SourceRecheckRejectsNewCaseCollision()
    {
        Publish(1);
        string alias = Path.Combine(_stock, _baseline.Files[0].Path.ToUpperInvariant());
        if (File.Exists(alias))
            Assert.Ignore("The test needs a case-sensitive directory.");

        var error = Assert.Throws<InvalidDataException>(() => Prepare(phase =>
        {
            if (phase.StartsWith("Reconstruction complete.", StringComparison.Ordinal))
                File.WriteAllText(alias, "unexpected");
        }));
        Assert.That(error!.Message, Does.Contain("Case alias or collision"));
        Assert.That(Directory.Exists(_stage), Is.False);
    }

    /// <summary>
    /// A reader lock must surface as an I/O failure before staging, including on parallel verification.
    /// </summary>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void LockedInputPreventsReconstruction()
    {
        Publish(4);
        string source = Path.Combine(_stock, _baseline.Files[^1].Path);
        using (FileStream reader = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            reader.Lock(0, reader.Length);
            Assert.Throws<IOException>(() => Prepare(_ => Assert.Fail("A locked input cannot be verified.")));
        }
        Assert.That(Directory.Exists(_stage), Is.False);
        using var exclusive = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// Recheck named streams even when the original file is still pinned or cached.
    /// </summary>
    /// <param name="count">One source pins the first file. With 65 it stays in the ordinary reader cache.</param>
    [TestCase(1)]
    [TestCase(65)]
    [Platform("Win")]
    public void NewNamedStreamInvalidatesSource(int count)
    {
        Publish(count);
        string source = Path.Combine(_stock, _baseline.Files[0].Path);
        var error = Assert.Throws<InvalidDataException>(() => Prepare(phase =>
        {
            if (phase.StartsWith("Reconstruction complete.", StringComparison.Ordinal))
                File.WriteAllText(source + ":unexpected", "new stream");
        }));
        Assert.That(error!.Message, Does.Contain("Named file streams"));
        Assert.That(Directory.Exists(_stage), Is.False);
    }

    /// <summary>
    /// Cancellation at the handoff to source verification must stop progress and release all readers.
    /// </summary>
    [Test]
    public void CancellationDuringSourceRecheckCleansUp()
    {
        Publish(1);
        using var cancellation = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Prepare(phase =>
        {
            Assert.That(cancellation.IsCancellationRequested, Is.False);
            if (phase.StartsWith("Reconstruction complete.", StringComparison.Ordinal))
                cancellation.Cancel();
        }, cancellation.Token));
        Assert.That(Directory.Exists(_stage), Is.False);
        string source = Path.Combine(_stock, _baseline.Files[0].Path);
        using var exclusive = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private void ChangeFirstSource()
    {
        using var writer = File.Open(Path.Combine(_stock, _baseline.Files[0].Path), FileMode.Open, FileAccess.ReadWrite);
        int first = writer.ReadByte();
        writer.Position = 0;
        writer.WriteByte((byte)(first ^ 1));
    }

    private void Publish(int count, bool unityFs = false)
    {
        string target = _root.CreateSubdirectory("target").FullName;
        var random = new Random(3195);
        var sources = new List<StockBaselineFile>();
        var outputs = new List<StockBaselineFile>();
        var bindings = new List<ReleaseRecipeSource>();
        for (int index = 0; index < count; index++)
        {
            string name = $"source-{index:D3}.bin";
            var bytes = new byte[unityFs ? 300000 : 16384 + index];
            random.NextBytes(bytes.AsSpan(0, 16384));
            byte[] native = unityFs ? SyntheticBundles.Bundle(true, ("data", bytes, false)) : bytes;
            sources.Add(WriteFile(_stock, name, native));
            outputs.Add(WriteFile(target, name, bytes));
            bindings.Add(new ReleaseRecipeSource(name, unityFs ? BundleRecipeSourceKind.UnityFsData : BundleRecipeSourceKind.RawFile));
        }
        _baseline = new StockBaselineManifest("source", "fixture", sources);
        var expected = new StockBaselineManifest("target", "fixture", outputs);
        var tree = new ReleaseRecipeSourceTree(_stock, _baseline, bindings);
        _publication = _pipeline.Publish(target, expected, new[] { tree }, _artifact);
        Assert.That(_publication.SourceReusedBytes, Is.EqualTo(expected.TotalBytes));
    }

    private static StockBaselineFile WriteFile(string root, string name, byte[] bytes)
    {
        File.WriteAllBytes(Path.Combine(root, name), bytes);
        return new StockBaselineFile(name, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private void Prepare(Action<string> progress, CancellationToken ct = default) =>
        _pipeline.PrepareDownloaded(Path.Combine(_artifact, "release.json"), _publication.ArtifactSha256,
            _publication.TargetManifestSha256, Directory.GetFiles(_artifact, "pack-*.bin").Order().ToArray(),
            _stock, _baseline, _stage, ct, progress: progress);
}
