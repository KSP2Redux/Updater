using System.Security.Cryptography;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Uploader;

namespace Ksp2Redux.Tools.Launcher.Tests.Uploader;

/// <summary>
/// Omni releases join the same feed document as the legacy patches of their channel.
/// </summary>
public class FullSourceUploadTest
{
    private const string RELEASES = "https://github.com/KSP2Redux/ReduxTesting/releases/download/";

    [Test]
    public void FirstOmniRelease_JoinsTheLegacyBetaFeedAndSharesItsRetention()
    {
        var expired = Legacy(1);
        var kept = Legacy(2);
        var delta = Legacy(2) with { Requires = new PatchRequirement { Version = expired.Version } };
        var feed = Feed("beta", 2, kept, delta, expired);
        var release = Omni(3);

        var removed = Upload(release, "beta").AddTo(feed, retainBetaReleases: 2);

        Assert.That(removed, Is.EqualTo(new[] { expired }));
        Assert.That(feed.Patches, Is.EqualTo(new[] { release, kept, delta }));
        var published = Published(feed);
        Assert.That(published.Patches, Has.Count.EqualTo(3));
        Assert.That(published.Patches[0], Is.EqualTo(release));

        // A rerun prepares the same build at a later time. It finds its own entry and keeps the first date.
        var rerun = release with { ReleasedAt = release.ReleasedAt.AddHours(1) };
        Assert.That(Upload(rerun, "beta").AddTo(published, retainBetaReleases: 2), Is.Empty);
        Assert.That(published.Patches, Has.Count.EqualTo(3));
        Assert.That(published.Patches[0], Is.EqualTo(release));

        // The window counts versions of both kinds, and a retired Omni release is reported for R2 cleanup.
        Upload(Omni(4), "beta").AddTo(published, retainBetaReleases: 2);
        Assert.That(Upload(Omni(5), "beta").AddTo(published, retainBetaReleases: 2), Is.EqualTo(new[] { release }));
        Assert.That(published.Patches.Select(patch => patch.Version), Is.EqualTo(new[] { "0.2.9.0.5", "0.2.9.0.4" }));
    }

    [TestCase("same version")]
    [TestCase("same version as a legacy patch")]
    [TestCase("same release id")]
    [TestCase("whole-file patch")]
    [TestCase("older than the retained versions")]
    [TestCase("other channel")]
    public void ReleaseTheFeedCannotTake_IsRejected(string problem)
    {
        var release = Omni(3);
        var feed = problem switch
        {
            "same version" => Feed("beta", 4, release with { ChecksumSha256 = new string('9', 64) }),
            "same version as a legacy patch" => Feed("beta", 2, Legacy(3)),
            "same release id" => Feed("beta", 4, release with { Version = "0.2.9.0.2" }),
            "whole-file patch" => Feed("beta", 2, Legacy(2) with { Chunks = null, Url = "https://github.test/2.patch" }),
            "older than the retained versions" => Feed("beta", 2, Legacy(4), Legacy(5)),
            _ => Feed("stable", 2)
        };
        Assert.That(() => Upload(release, "beta").AddTo(feed, retainBetaReleases: 2), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void ReviewBuild_ReplacesTheEarlierBuildWithItsLabel()
    {
        var earlier = Omni(1) with { Label = "MR #7" };
        var other = Omni(2) with { Label = "MR #8" };
        var release = Omni(3) with { Label = "MR #7" };
        var feed = Feed("mr", 4, other, earlier);

        var removed = Upload(release, "mr").AddTo(feed, retainBetaReleases: 1);

        Assert.That(removed, Is.EqualTo(new[] { earlier }));
        Assert.That(feed.Patches, Is.EqualTo(new[] { release, other }));
    }

    [TestCase("internal")]
    [TestCase("beta")]
    public void RetryingAnInlineReleaseWithTheSameHostedDescriptorKeepsTheOriginalDate(string channel)
    {
        const string prefix = RELEASES + "recipe-v0.2.9.0.3/";
        string primary = channel == "beta" ? "https://r2.test/beta/3/" : prefix;
        var inline = Inline(3, channel, prefix + "release.json");
        inline = inline with { FullSource = inline.FullSource! with { R2ArtifactUrl = primary + "release.json" } };
        var original = Feed(channel, 3, inline);
        var feed = JsonSerializer.Deserialize<ReleaseManifest>(JsonSerializer.Serialize(original))!;
        var hosted = FullSourceReleaseReference.Create(inline, primary + "descriptor.json", prefix + "descriptor.json").Entry;
        var retry = Upload(hosted with { ReleasedAt = hosted.ReleasedAt.AddDays(1) }, channel);

        Assert.That(retry.AddTo(feed, 2), Is.Empty);
        var published = Published(feed);
        Assert.That(published.Patches, Is.EqualTo(new[] { hosted }));
        Assert.That(retry.AddTo(published, 2), Is.Empty);
        Assert.That(published.Patches, Is.EqualTo(new[] { hosted }));

        var changed = inline with { FullSource = inline.FullSource! with { BootConfigSettings = null } };
        foreach (var conflict in new[]
        {
            FullSourceReleaseReference.Create(changed, primary + "descriptor.json", prefix + "descriptor.json").Entry,
            hosted with { Label = "different" }, hosted with { ChecksumSha256 = new string('9', 64) },
            hosted with { Omni = hosted.Omni! with { GitHubDescriptorUrl = RELEASES + "another/descriptor.json" } },
            hosted with { Omni = hosted.Omni! with { R2DescriptorUrl = "https://elsewhere.test/descriptor.json" } }
        })
        {
            Assert.Throws<InvalidDataException>(() => Upload(conflict, channel).AddTo(original, 2));
            Assert.That(original.Patches.Single(), Is.SameAs(inline));
        }
    }

    [Test]
    public void InlineDescriptor_MovesToItsOwnReleaseWithoutLosingAnything()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"redux-descriptor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var inline = Inline(3, "internal", RELEASES + "recipe-v0.2.9.0.3/release.json");
            var (entry, asset, tag, prefix) = FullSourceUpload.HostInlineDescriptor(inline, "KSP2Redux", "ReduxTesting", directory);

            Assert.That(tag, Is.EqualTo("recipe-v0.2.9.0.3"));
            Assert.That(prefix, Is.EqualTo(RELEASES + "recipe-v0.2.9.0.3/"));
            Assert.That(entry.Omni!.GitHubDescriptorUrl, Is.EqualTo(prefix + asset.Name));
            Published(Feed("internal", 4, entry));
            using var file = asset.OpenVerified();
            byte[] json = File.ReadAllBytes(asset.Path);
            var restored = entry with { Omni = null, FullSource = entry.Omni.Read(json) };
            Assert.That(JsonSerializer.Serialize(restored), Is.EqualTo(JsonSerializer.Serialize(inline)));

            var foreign = Inline(3, "internal", "https://github.com/KSP2Redux/Redux/releases/download/recipe-v0.2.9.0.3/release.json");
            Assert.That(() => FullSourceUpload.HostInlineDescriptor(foreign, "KSP2Redux", "ReduxTesting", directory),
                Throws.TypeOf<InvalidDataException>());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static FullSourceUpload Upload(ReleasePatch entry, string channel) => new(entry, channel, [], "", "");

    private static ReleaseManifest Feed(string channel, int schema, params ReleasePatch[] patches) => new()
    {
        SchemaVersion = schema, Channel = channel, GeneratedAt = DateTime.UnixEpoch, Patches = patches.ToList()
    };

    // The document a launcher reads after the uploader writes it.
    private static ReleaseManifest Published(ReleaseManifest feed)
    {
        feed.SchemaVersion = ReleaseManifestValidator.OMNI_SCHEMA;
        var published = JsonSerializer.Deserialize<ReleaseManifest>(JsonSerializer.Serialize(feed))!;
        ReleaseManifestValidator.ValidateHosted(published);
        return published;
    }

    private static ReleasePatch Legacy(int build) => new()
    {
        Version = $"0.2.9.0.{build}", Requires = new PatchRequirement(), Size = 10, ChecksumSha256 = new string('1', 64),
        ReleasedAt = DateTime.UnixEpoch.AddDays(build),
        Chunks =
        [
            new ReleasePatchChunk
            {
                Index = 0, Size = 10, ChecksumSha256 = new string('1', 64),
                R2Url = $"https://r2.test/{build}.bin", GitHubUrl = $"https://github.test/{build}.bin"
            }
        ]
    };

    private static ReleasePatch Omni(int build) => FullSourceReleaseReference.Create(
        Inline(build, "beta", $"{RELEASES}recipe-v0.2.9.0.{build}/release.json"),
        $"https://r2.test/{build}/descriptor.json", $"https://github.test/{build}/descriptor.json").Entry;

    private static ReleasePatch Inline(int build, string channel, string url)
    {
        var files = new[]
        {
            new StockBaselineFile("KSP2_x64.exe", 10, new string('2', 64)),
            new StockBaselineFile("KSP2_x64_Data/StreamingAssets/file.bin", 20, new string('3', 64))
        };
        byte[] target = new StockBaselineManifest($"target-{build}", "test", files).ToJson();
        return new ReleasePatch
        {
            Version = $"0.2.9.0.{build}", Requires = new PatchRequirement(), Size = 25, ChecksumSha256 = new string('4', 64),
            ReleasedAt = DateTime.UnixEpoch.AddDays(build),
            FullSource = new FullSourceReleaseDescriptor($"{channel}-0.2.9.0.{build}", channel, $"0.2.9.0.{build}", target,
                Convert.ToHexString(SHA256.HashData(target)), url, url,
                [new FullSourceBaselineDefinition(new StockBaselineManifest("stock", "test", files).ToJson(), [])], 100)
            {
                BootConfigSettings = new Dictionary<string, string> { ["gfx-enable-gfx-jobs"] = "1", ["hdr-display-enabled"] = "1" }
            }
        };
    }
}
