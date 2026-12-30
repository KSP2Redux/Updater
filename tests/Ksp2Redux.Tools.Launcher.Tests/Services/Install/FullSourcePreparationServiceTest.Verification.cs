using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Testably.Abstractions;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [Test]
    public void LargeStage_ReportsWrittenAndVerifiedBytesAsSeparatePhases()
    {
        const string source = @"C:\fixture\source";
        const string target = @"C:\fixture\target";
        const string artifact = @"C:\fixture\artifact";
        const string stage = @"C:\fixture\stage";
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        byte[] content = new byte[4 * 1024 * 1024];
        var baseline = PutManifest(fs, source, "source", new() { ["original.bin"] = content });
        var manifest = PutManifest(fs, target, "target",
            Enumerable.Range(0, 16).ToDictionary(index => $"{index:D2}.bin", _ => content));
        var published = pipeline.PublishHosted(target, manifest, [new ReleaseRecipeSourceTree(source, baseline, [])], artifact);

        var time = new InstallProgressClockTest.ManualTime();
        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(_ => { }, samples.Add, time);
        using var context = clock.Enter();
        using (fs.Intercept.Creating(FileSystemTypes.File, _ => time.AdvanceMilliseconds(330), "01.bin"))
            pipeline.Prepare(artifact, published.ArtifactSha256, published.TargetManifestSha256, source, baseline, stage);

        var captions = samples.Select(sample => sample.Caption).ToList();
        Assert.That(captions, Does.Contain("Building game files (4/64 MiB)"));
        Assert.That(captions, Does.Contain("Building game files (64/64 MiB)"));
        Assert.That(captions, Does.Contain("Verifying the staged game files (0/64 MiB)"));
        Assert.That(captions, Does.Contain("Verifying the staged game files (64/64 MiB)"));
    }

    private sealed class FragmentedRead(byte[] content, Action beforeRead) : MemoryStream(content)
    {
        internal int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            beforeRead();
            Reads++;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 512 * 1024)], cancellationToken);
        }
    }

    [Test]
    public async Task LargeFileVerification_UsesOnePassAndReportsBeforeTheFileCompletes()
    {
        const int preceding = 62 * 1024 * 1024;
        byte[] content = new byte[2 * 1024 * 1024 + 7];
        new Random(42).NextBytes(content);
        var time = new InstallProgressClockTest.ManualTime();
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(events.Add, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress(new InstallProgressMessage("Checking"), 2,
            preceding + content.Length, showByteProgress: true);
        files.BeginFile().Complete(preceding);
        using var item = files.BeginFile();
        using var input = new FragmentedRead(content, () => time.AdvanceMilliseconds(330));
        byte[] digest = await FullSourcePreparationService.HashWithProgressAsync(input, item, CancellationToken.None);
        Assert.That(digest, Is.EqualTo(SHA256.HashData(content)));
        Assert.That(input.Reads, Is.EqualTo(6)); // Four half-MiB reads, a short tail, and EOF.
        Assert.That(samples.Select(sample => sample.Completed), Is.EqualTo(new[] { 0, 62, 62, 63, 63, 64, 64 }));
        Assert.That(events, Has.Count.EqualTo(1));
        item.Complete(content.Length);
        Assert.That(samples[^1].Caption, Is.EqualTo("Checking (65/65 MiB)"));
        Assert.That(events, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task LargeFileVerification_CancellationStopsReadsAndDoesNotReportSuccess()
    {
        var events = new List<string>();
        using var cancellation = new CancellationTokenSource();
        using var clock = new InstallProgressClock(events.Add, _ => { }, new InstallProgressClockTest.ManualTime());
        using var context = clock.Enter();
        using (var files = new FileWorkProgress(new InstallProgressMessage("Checking"), 1, 64 * 1024 * 1024, showByteProgress: true))
        using (var item = files.BeginFile())
        using (var input = new InterruptedDownload(new byte[2048], cancellation))
        {
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await FullSourcePreparationService.HashWithProgressAsync(input, item, cancellation.Token));
            Assert.That(input.Position, Is.EqualTo(100));
        }
        Assert.That(events, Is.EqualTo(new[] { "Checking..." }));
    }
}
