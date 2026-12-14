using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Moq;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [Test]
    public async Task HistoricalStageCleanup_RequiresAnOldVerifiedUnmarkedStage(
        [Values(SimulationMode.Windows, SimulationMode.Linux)] SimulationMode platform,
        [Values("old", "boundary", "sparse", "fresh", "fresh-file", "fresh-directory", "modified", "foreign", "name", "receipt", "archive")] string state)
    {
        Fixture fixture = HistoricalStageFixture(platform);
        int hoursOld = state switch
        {
            "fresh" => 11,
            "boundary" => 12,
            _ => 13
        };
        string stage = PutHistoricalStage(fixture, hoursOld, stageName: state == "name" ? "unrecognized-stage" : null,
            sparse: state == "sparse");
        string file = At(fixture.Fs, stage, WEM);
        if (state == "fresh-file")
            fixture.Fs.File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-11));
        else if (state == "fresh-directory")
            fixture.Fs.Directory.SetLastWriteTimeUtc(At(fixture.Fs, stage, "empty"), DateTime.UtcNow.AddHours(-11));
        else if (state == "modified")
        {
            byte[] changed = fixture.Fs.File.ReadAllBytes(file);
            changed[0] ^= 1;
            fixture.Fs.File.WriteAllBytes(file, changed);
            fixture.Fs.File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-13));
        }
        else if (state == "foreign")
        {
            string foreign = At(fixture.Fs, stage, "foreign.bin");
            fixture.Fs.File.WriteAllBytes(foreign, [0x5a]);
            fixture.Fs.File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddHours(-13));
            fixture.Fs.Directory.SetLastWriteTimeUtc(stage, DateTime.UtcNow.AddHours(-13));
        }

        string? sidecar = state switch
        {
            "receipt" => stage + ".stage-v1",
            "archive" => stage + ".zip",
            _ => null
        };
        byte[] unfamiliar = [0x52, 0x44, 0x58];
        if (state == "archive")
        {
            var archive = new StockArchive(fixture.Fs, new ZipFileService(fixture.Fs), availableSpace: _ => long.MaxValue);
            await archive.CreateAsync(fixture.StockRoot, sidecar!, fixture.Stock);
            unfamiliar = fixture.Fs.File.ReadAllBytes(sidecar!);
        }
        else if (sidecar is not null)
            fixture.Fs.File.WriteAllBytes(sidecar, unfamiliar);
        var filesBefore = fixture.Fs.Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, fixture.Fs.File.ReadAllBytes, StringComparer.Ordinal);
        bool shouldRetire = state is "old" or "boundary" or "sparse" or "archive";
        if (shouldRetire)
            fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(() =>
                fixture.Fs.Directory.Exists(stage) ? 0L : long.MaxValue);

        var current = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        if (shouldRetire)
            Assert.That(fixture.Fs.Directory.Exists(stage), Is.False);
        else
        {
            Assert.That(fixture.Fs.Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories),
                Is.EquivalentTo(filesBefore.Keys));
            foreach (var (path, contents) in filesBefore)
                Assert.That(fixture.Fs.File.ReadAllBytes(path), Is.EqualTo(contents), path);
        }
        if (sidecar is not null)
            Assert.That(fixture.Fs.File.ReadAllBytes(sidecar), Is.EqualTo(unfamiliar));
        AssertTree(fixture.Fs, current.SourceRoot, fixture.Target);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [TestCase(SimulationMode.Windows)]
    [TestCase(SimulationMode.Linux)]
    public async Task HistoricalStageCleanup_MatchesAnEarlierReleaseFromTheSameFreshFeed(SimulationMode platform)
    {
        const string earlierId = "fixture-release-one";
        Fixture fixture = HistoricalStageFixture(platform);
        var fs = fixture.Fs;
        string currentRoot = At(fs, fixture.Root, "frozen-target");
        string earlierRoot = At(fs, fixture.Root, "frozen-earlier");
        string earlierArtifact = At(fs, fixture.Root, "earlier-artifact");
        var files = fixture.Target.Files.ToDictionary(file => file.Path,
            file => fs.File.ReadAllBytes(At(fs, currentRoot, file.Path)), StringComparer.Ordinal);
        files[WEM][0] ^= 1;
        StockBaselineManifest earlier = PutManifest(fs, earlierRoot, earlierId, files);
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        var publication = pipeline.PublishHosted(earlierRoot, earlier, [new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, [])], earlierArtifact);
        var patch = pipeline.CreateFeedEntry(earlierArtifact, publication, earlierId, CHANNEL, "2.0.0.1.199",
            "https://fixture.test/earlier/release.json", "https://fixture-backup.test/earlier/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow.AddDays(-1));
        fixture.SuppliedFeed = fixture.Feed() with { Patches = [fixture.Patch, patch] };
        string oldStage = PutHistoricalStage(fixture, hoursOld: 13, source: earlierRoot, manifest: earlier);

        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        Assert.That(fs.Directory.Exists(oldStage), Is.False);
        AssertTree(fs, target.SourceRoot, fixture.Target);
    }

    [Test]
    public async Task HistoricalStageCleanup_PreservesALinuxFilenameWithLiteralBackslashes()
    {
        Fixture fixture = HistoricalStageFixture(SimulationMode.Linux);
        var fs = fixture.Fs;
        string stage = PutHistoricalStage(fixture, hoursOld: 13);
        string expected = At(fs, stage, BUNDLE);
        string literal = At(fs, stage, BUNDLE.Replace('/', '\\'));
        byte[] original = fs.File.ReadAllBytes(expected);
        fs.File.Move(expected, literal);
        AgeHistoricalStage(fixture, stage, hoursOld: 13);

        await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        Assert.That(fs.File.ReadAllBytes(literal), Is.EqualTo(original));
        Assert.That(fs.File.Exists(At(fs, stage, WEM)), Is.True);
    }

    [TestCase(SimulationMode.Windows)]
    [TestCase(SimulationMode.Linux)]
    public async Task HistoricalStageCleanup_OfflineRetryPreservesAnOldMatchingTree(SimulationMode platform)
    {
        Fixture fixture = HistoricalStageFixture(platform);
        string stage = PutHistoricalStage(fixture, hoursOld: 13);
        fixture.Offline = true;

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));

        AssertTree(fixture.Fs, stage, fixture.Target);
    }

    private static Fixture HistoricalStageFixture(SimulationMode platform)
    {
        bool linux = platform == SimulationMode.Linux;
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(platform));
        Fixture fixture = Create(fs, linux ? "/preparation-fixture" : @"C:\preparation-fixture");
        fixture.Os.Setup(service => service.IsWindows()).Returns(!linux);
        fixture.Os.Setup(service => service.IsLinux()).Returns(linux);
        return fixture;
    }

    private static string PutHistoricalStage(Fixture fixture, int hoursOld, string? stageName = null,
        bool sparse = false, string? source = null, StockBaselineManifest? manifest = null)
    {
        string stage = At(fixture.Fs, fixture.Storage,
            $"full-source-preparation-v1/stages/{stageName ?? Guid.NewGuid().ToString("N")}");
        CopyTree(fixture.Fs, source ?? At(fixture.Fs, fixture.Root, "frozen-target"), stage, manifest ?? fixture.Target);
        if (sparse)
            fixture.Fs.File.Delete(At(fixture.Fs, stage, WEM));
        AgeHistoricalStage(fixture, stage, hoursOld);
        return stage;
    }

    private static void AgeHistoricalStage(Fixture fixture, string stage, int hoursOld)
    {
        DateTime timestamp = DateTime.UtcNow.AddHours(-hoursOld);
        foreach (string file in fixture.Fs.Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
            fixture.Fs.File.SetLastWriteTimeUtc(file, timestamp);
        foreach (string directory in fixture.Fs.Directory.EnumerateDirectories(stage, "*", SearchOption.AllDirectories))
            fixture.Fs.Directory.SetLastWriteTimeUtc(directory, timestamp);
        fixture.Fs.Directory.SetLastWriteTimeUtc(stage, timestamp);
    }
}
