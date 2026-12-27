using Amazon.S3;
using Amazon.S3.Model;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Uploader;
using Moq;
using Octokit;

namespace Ksp2Redux.Tools.Launcher.Tests.Uploader;

/// <summary>
/// A publication cleans up after itself and after an earlier one that was interrupted.
/// </summary>
public class UploadCleanupTest
{
    [Test]
    public async Task BetaCleanup_AlsoDeletesWhatAnInterruptedCleanupLeft()
    {
        string[] kept =
        [
            "manifest-beta.json",
            "patches/beta/0.2.9.0.100/base/aa/part-0001-of-0001.bin",
            "full-source/beta/0.2.9.0.102/bb/release.json",
            // Another publication can still be uploading a build the feed does not list yet.
            "full-source/beta/0.2.9.0.103/cc/pack-000000.bin",
            "full-source/beta/unknown/dd/release.json",
            "patches/stable/0.2.8.0.50/base/ee/part-0001-of-0001.bin",
            "full-source/stable/0.2.8.0.50/ff/release.json"
        ];
        string[] retired =
        [
            // Older than every listed build, so an earlier publication should have deleted these.
            "patches/beta/0.2.9.0.9/base/aa/part-0001-of-0001.bin",
            "full-source/beta/0.2.9.0.98/bb/pack-000000.bin",
            "full-source/beta/0.2.9.0.98/bb/release.json",
            "patches/beta/0.2.8.0.900/base/cc/part-0001-of-0001.bin",
            // Removed by this publication.
            "full-source/beta/0.2.9.0.101/dd/release.json"
        ];
        var objects = kept.Concat(retired).ToHashSet();
        using var publisher = new R2Publisher(Bucket(objects), "bucket");

        await publisher.DeleteRetiredBetaVersionsAsync(Feed("0.2.9.0.102", "0.2.9.0.100"), Feed("0.2.9.0.101").Patches, CancellationToken.None);

        Assert.That(objects, Is.EquivalentTo(kept));
    }

    [Test]
    public async Task BetaCleanup_WithoutListedBuildsDeletesOnlyWhatWasRemoved()
    {
        var objects = new HashSet<string> { "patches/beta/0.2.9.0.1/base/aa/part.bin", "patches/beta/0.2.9.0.2/base/aa/part.bin" };
        using var publisher = new R2Publisher(Bucket(objects), "bucket");

        await publisher.DeleteRetiredBetaVersionsAsync(Feed(), Feed("0.2.9.0.2").Patches, CancellationToken.None);

        Assert.That(objects, Is.EqualTo(new[] { "patches/beta/0.2.9.0.1/base/aa/part.bin" }));
    }

    [Test]
    public async Task InterruptedGitHubUpload_IsClearedSoARetryCanUploadIt()
    {
        var releases = new Mock<IReleasesClient>(MockBehavior.Strict);
        releases.Setup(client => client.GetAllAssets("owner", "repo", 7L))
            .ReturnsAsync([Asset(1, "pack-000000.bin", "uploaded", 64), Asset(2, "pack-000001.bin", "starter", 0)]);
        releases.Setup(client => client.DeleteAsset("owner", "repo", 2)).Returns(Task.CompletedTask);

        var assets = await GitHubReleaseAssets.ReadAsync(releases.Object, "owner", "repo", 7);

        Assert.That(assets.Select(asset => asset.Name), Is.EqualTo(new[] { "pack-000000.bin" }));
        releases.Verify(client => client.DeleteAsset("owner", "repo", 2), Times.Once);
    }

    // Lists one object per page, so the cleanup must follow continuation tokens.
    private static IAmazonS3 Bucket(HashSet<string> objects)
    {
        var client = new Mock<IAmazonS3>(MockBehavior.Strict);
        client.Setup(s3 => s3.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ListObjectsV2Request request, CancellationToken _) =>
            {
                var remaining = objects.Where(key => key.StartsWith(request.Prefix, StringComparison.Ordinal) &&
                    string.CompareOrdinal(key, request.ContinuationToken) > 0).Order(StringComparer.Ordinal).ToList();
                return new ListObjectsV2Response
                {
                    S3Objects = remaining.Count == 0 ? null : [new S3Object { Key = remaining[0] }],
                    IsTruncated = remaining.Count > 1, NextContinuationToken = remaining.FirstOrDefault()
                };
            });
        client.Setup(s3 => s3.DeleteObjectAsync("bucket", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string key, CancellationToken _) =>
            {
                Assert.That(objects.Remove(key), Is.True);
                return new DeleteObjectResponse();
            });
        client.Setup(s3 => s3.Dispose());
        return client.Object;
    }

    private static ReleaseManifest Feed(params string[] versions) => new()
    {
        SchemaVersion = 4, Channel = "beta", GeneratedAt = DateTime.UnixEpoch,
        Patches = versions.Select(version => new ReleasePatch
        {
            Version = version, Requires = new PatchRequirement(), Size = 1, ChecksumSha256 = new string('1', 64), ReleasedAt = DateTime.UnixEpoch
        }).ToList()
    };

    private static ReleaseAsset Asset(int id, string name, string state, int size) => new($"https://api.github.com/assets/{id}", id, "", name, "",
        state, "application/octet-stream", size, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, $"https://github.test/{name}", null);
}
