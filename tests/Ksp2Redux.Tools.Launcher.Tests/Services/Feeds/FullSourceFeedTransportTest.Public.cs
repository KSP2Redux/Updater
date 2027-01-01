using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Feeds;

public partial class FullSourceFeedTransportTest
{
    private const string LEGACY_VERSION = "0.2.9.0.109473";

    /// <summary>One channel document with an Omni release and the legacy base and delta patches of an older build.</summary>
    private static (ReleaseManifest Feed, byte[] Descriptor) PublicFeed(string channel)
    {
        var published = DateTime.UnixEpoch;
        var legacy = new ReleasePatch
        {
            Version = LEGACY_VERSION, Label = "26w47a", Requires = new PatchRequirement(),
            Url = "https://fixture.test/base.patch", Size = 25, ChecksumSha256 = new string('1', 64),
            ReleasedAt = published
        };
        var files = new[]
        {
            new StockBaselineFile("KSP2_x64.exe", 10, new string('2', 64)),
            new StockBaselineFile("KSP2_x64_Data/StreamingAssets/file.bin", 20, new string('3', 64))
        };
        byte[] stock = new StockBaselineManifest("stock", "test", files).ToJson();
        byte[] target = new StockBaselineManifest("target", "test", files).ToJson();
        const string version = "0.2.9.0.110201";
        var (omni, descriptor) = FullSourceReleaseReference.Create(legacy with
        {
            Version = version, Label = "26w50a", Url = null, ReleasedAt = published.AddDays(1),
            FullSource = new FullSourceReleaseDescriptor("omni", channel, version, target,
                Convert.ToHexString(SHA256.HashData(target)), "https://fixture.test/release.json",
                "https://mirror.test/release.json", [new FullSourceBaselineDefinition(stock, [])], 100)
        }, "https://fixture.test/descriptor.json", "https://mirror.test/descriptor.json");
        return (new ReleaseManifest
        {
            SchemaVersion = 4, Channel = channel, GeneratedAt = omni.ReleasedAt,
            Patches = [omni, legacy, legacy with { Size = 3, Requires = new PatchRequirement { Version = "0.2.9.0.109196" } }]
        }, descriptor);
    }

    private static HttpResponseMessage JsonFeed(ReleaseManifest manifest) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(manifest)) };

    [TestCase(3, true)]
    [TestCase(3, false)]
    [TestCase(4, true)]
    [TestCase(4, false)]
    public void AVersionCanHaveSeveralLegacyRoutesButCannotAlsoBeOmni(int schema, bool legacyFirst)
    {
        var (manifest, descriptor) = PublicFeed("beta");
        var omni = manifest.Patches[0];
        if (schema == 3)
            omni = omni with { FullSource = omni.Omni!.Read(descriptor), Omni = null };
        var legacy = manifest.Patches.Skip(1).ToList();
        if (legacyFirst)
            legacy.Reverse();
        var feed = manifest with { SchemaVersion = schema, Patches = legacy };
        legacy.Insert(legacyFirst ? legacy.Count : 0, omni);
        ReleaseManifestValidator.Validate(feed);

        var collision = legacy.Select(patch => patch.ReleaseId is null ? patch with { Version = omni.Version } : patch).ToList();
        Assert.Throws<InvalidDataException>(() => ReleaseManifestValidator.Validate(feed with { Patches = collision }));
    }

    [TestCase("beta", PatchDownloadSource.R2, true)]
    [TestCase("stable", PatchDownloadSource.GitHub, true)]
    [TestCase("beta", PatchDownloadSource.GitHub, false)]
    [TestCase("stable", PatchDownloadSource.R2, false)]
    public async Task PublicChannel_MacOffersOnlyReleasesItCanInstall(string channel, PatchDownloadSource source, bool nativeAdapter)
    {
        var (published, _) = PublicFeed(channel);
        var os = new Mock<IOperatingSystemService>();
        os.Setup(host => host.IsMacOS()).Returns(true);
        os.Setup(host => host.IsNativeMacOS()).Returns(nativeAdapter);
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == $"manifest-{channel}.json");
        var provider = Service(new Handler { Respond = _ => JsonFeed(published) }, source: source, os: os.Object);
        var feed = new ManifestReleasesFeed(provider, Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True);
        Assert.That(feed.GetVersionsByReleaseDate().Select(version => version.Label),
            Is.EqualTo(nativeAdapter ? new[] { "26w47a", "26w50a" } : new[] { "26w47a" }));
    }

    [TestCase("beta", PatchDownloadSource.R2)]
    [TestCase("beta", PatchDownloadSource.GitHub)]
    [TestCase("stable", PatchDownloadSource.R2)]
    [TestCase("stable", PatchDownloadSource.GitHub)]
    [Platform("Win,Linux")]
    public async Task PublicChannel_PlansBothFormatsFromOneFile(string channel, PatchDownloadSource source)
    {
        var (published, _) = PublicFeed(channel);
        string origin = source == PatchDownloadSource.R2 ? LauncherConfig.R2_MANIFEST_BASE_URL : LauncherConfig.GITHUB_MANIFEST_BASE_URL;
        string url = $"{origin}/manifest-{channel}.json";
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == $"manifest-{channel}.json");
        var requests = new List<string>();
        var provider = Service(new Handler
        {
            Respond = request =>
            {
                requests.Add(request.RequestUri!.AbsoluteUri);
                Assert.That(request.Headers.Authorization, Is.Null);
                return JsonFeed(published);
            }
        }, source: source);
        var feed = new ManifestReleasesFeed(provider, Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True, feed.LastUpdateException?.Message);
        GameVersion old = published.Patches[1].ParseVersion();
        GameVersion latest = feed.GetLatestVersion()!;
        Assert.That(latest.Label, Is.EqualTo("26w50a"));
        InstallPlan upgrade = feed.GetPatchListToVersion(old, latest);
        Assert.That(upgrade.FullSourceReleaseId, Is.EqualTo("omni"));
        Assert.That(upgrade.FullSourceDownloadBytes, Is.EqualTo(100));
        Assert.That(upgrade.FullSourceManifestSha256, Is.EqualTo(published.Patches[0].Omni!.NormalizedTargetManifestSha256));
        Assert.That(upgrade.FullSourceFeed!.HasSameAuthority(configured), Is.True);
        Assert.That(feed.GetFullSourcePlan(latest, repair: true)!.IsFullSourceRepair, Is.True);
        var downgrade = feed.GetPatchListToVersion(latest, old, fromManagedInstall: true);
        Assert.That(downgrade.RestoreManagedStock, Is.True);
        Assert.That(downgrade.DownloadRequests.Single().Patch.Size, Is.EqualTo(25));
        var earlier = published.Patches[1].ParseVersion();
        earlier.BuildNumber = "109196";
        var delta = feed.GetPatchListToVersion(earlier, old);
        Assert.That(delta.DownloadRequests.Single().Patch.Size, Is.EqualTo(3));

        published.Patches.Clear();
        var fresh = await provider.GetTrustedManifestAsync(configured, CancellationToken.None);
        Assert.That(fresh.Authority, Is.EqualTo($"online-https:{url}"));
        Assert.That(fresh.Manifest.Patches, Is.Empty);
        Assert.That(requests, Is.EqualTo(new[] { url, url }));
    }

    [TestCase("missing")]
    [TestCase("server error")]
    [TestCase("wrong channel")]
    [TestCase("newer schema")]
    [TestCase("invalid legacy build")]
    [TestCase("invalid build")]
    [TestCase("duplicate release")]
    [TestCase("duplicate version")]
    [Platform("Win,Linux")]
    public async Task PublicChannel_InvalidRefreshKeepsTheWorkingList(string scenario)
    {
        var (published, _) = PublicFeed("beta");
        var omni = published.Patches[0];
        ReleaseManifest With(ReleasePatch extra) => published with { Patches = [.. published.Patches, extra] };
        HttpResponseMessage current = JsonFeed(published);
        var provider = Service(new Handler { Respond = _ => current });
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == "manifest-beta.json");
        var feed = new ManifestReleasesFeed(provider, Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True);

        HttpResponseMessage Broken() => scenario switch
        {
            "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "server error" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "wrong channel" => JsonFeed(published with { Channel = "stable" }),
            "newer schema" => JsonFeed(published with { SchemaVersion = 5 }),
            "invalid legacy build" => JsonFeed(With(published.Patches[1] with { Version = "incomplete" })),
            "invalid build" => JsonFeed(With(omni with { Version = "1.0.0.0.-0", Omni = omni.Omni! with { ReleaseId = "other" } })),
            "duplicate release" => JsonFeed(With(omni with { Version = "1.0.0.0.1" })),
            _ => JsonFeed(With(omni with { Omni = omni.Omni! with { ReleaseId = "other" } }))
        };
        current = Broken();
        Assert.That(await feed.UpdateManifest(), Is.False);
        Assert.That(feed.GetFullSourcePlan(feed.GetLatestVersion()!)?.FullSourceReleaseId, Is.EqualTo("omni"));
        current = Broken();
        Assert.That(async () => await provider.GetTrustedManifestAsync(configured, CancellationToken.None), Throws.Exception);
    }

    [TestCase("public")]
    [TestCase("private")]
    [TestCase("custom repository")]
    [TestCase("custom address")]
    public async Task NewerFeedFormat_AsksForANewerLauncherInsteadOfReportingABrokenList(string kind)
    {
        var configured = kind switch
        {
            "public" => new LauncherConfig().Feeds.Single(feed => feed.Filename == "manifest-beta.json"),
            "private" => new FeedInfo { Repository = "https://github.com/example/review", Filename = "Manifest.Develop.json", Token = "fixture-token" },
            "custom repository" => new FeedInfo { Repository = "https://github.com/example/review", Filename = "feed.json" },
            _ => new FeedInfo { R2ManifestUrl = "https://publisher.test/feed.json", GitHubManifestUrl = "https://mirror.test/feed.json" }
        };
        string body = "";
        var feed = new ManifestReleasesFeed(Service(new Handler { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) } }),
            Mock.Of<ILogService>(), "downloads", configured);

        // Nothing but the version has to stay readable in a later format.
        body = "{\"schemaVersion\":5,\"channel\":{\"name\":\"beta\"},\"releases\":[]}";
        Assert.That(await feed.UpdateManifest(), Is.False);
        Assert.That(feed.NeedsNewerLauncher, Is.True);
        Assert.That(feed.LastUpdateException, Is.TypeOf<InvalidDataException>().With.Message.Contains("newer KSP2 Redux launcher"));

        body = "{\"schemaVersion\":4}";
        Assert.That(await feed.UpdateManifest(), Is.False);
        Assert.That(feed.NeedsNewerLauncher, Is.False);

        body = "{\"schemaVersion\":4,\"channel\":\"beta\",\"generatedAt\":\"2026-10-14T00:00:00Z\",\"patches\":[]}";
        Assert.That(await feed.UpdateManifest(), Is.True);
        Assert.That(feed.NeedsNewerLauncher, Is.False);
    }

    [TestCase(PatchDownloadSource.R2, "https://fixture.test/descriptor.json")]
    [TestCase(PatchDownloadSource.GitHub, "https://mirror.test/descriptor.json")]
    public async Task HostedDescriptor_IsReadOnceFromTheSelectedMirrorAndVerified(PatchDownloadSource source, string url)
    {
        var (published, json) = PublicFeed("beta");
        var reference = published.Patches[0].Omni!;
        byte[] body = [.. json];
        body[^2] ^= 1;
        var requests = new List<string>();
        var provider = Service(new Handler
        {
            Respond = request =>
            {
                requests.Add(request.RequestUri!.AbsoluteUri);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            }
        }, source: source);
        Assert.That(async () => await provider.GetDescriptorAsync(new FeedInfo(), reference, CancellationToken.None), Throws.Exception);

        body = json;
        var first = await provider.GetDescriptorAsync(new FeedInfo(), reference, CancellationToken.None);
        Assert.That(first.ReleaseId, Is.EqualTo("omni"));
        Assert.That(await provider.GetDescriptorAsync(new FeedInfo(), reference with { }, CancellationToken.None), Is.SameAs(first));
        Assert.That(requests, Is.EqualTo(new[] { url, url }));

        // The feed decides what a descriptor must be, so a changed entry never reuses the last one.
        Assert.That(async () => await provider.GetDescriptorAsync(new FeedInfo(), reference with { ReleaseId = "other" }, CancellationToken.None),
            Throws.TypeOf<InvalidDataException>());
        Assert.That(requests, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task HostedDescriptor_InAPrivateRepositoryUsesItsToken()
    {
        var (published, json) = PublicFeed("internal");
        const string release = "https://github.com/fixture/authority/releases/download/recipe-v1/descriptor.json";
        var reference = published.Patches[0].Omni! with { R2DescriptorUrl = release, GitHubDescriptorUrl = release };
        const string asset = "https://api.github.com/repos/fixture/authority/releases/assets/1";
        var provider = Service(new Handler
        {
            Respond = request =>
            {
                Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo(LoopbackReleaseServer.TEST_TOKEN));
                byte[] body = request.RequestUri!.AbsoluteUri == asset ? json
                    : JsonSerializer.SerializeToUtf8Bytes(new { assets = new[] { new { name = "descriptor.json", url = asset } } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            }
        });
        var descriptor = await provider.GetDescriptorAsync(LoopbackFeed(), reference, CancellationToken.None);
        Assert.That(descriptor.ReleaseId, Is.EqualTo("omni"));
    }

    /// <summary>
    /// Updating past skipped builds downloads from several releases at once, so one release's file list must not push
    /// out another one's.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task PrivateReleases_ListTheirFilesOnceWhenDownloadsAlternate()
    {
        const string api = "https://api.github.com/repos/fixture/authority/releases";
        var lists = new ConcurrentQueue<string>();
        var provider = Service(new Handler
        {
            Respond = request =>
            {
                string url = request.RequestUri!.AbsoluteUri;
                if (!url.StartsWith(api + "/tags/", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(url) };
                lists.Enqueue(url);
                int first = 10 * (url[^1] - '0');
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        assets = Enumerable.Range(0, 3).Select(file => new { name = $"pack-{file}.bin", url = $"{api}/assets/{first + file}" })
                    }))
                };
            }
        });

        await Parallel.ForEachAsync(Enumerable.Range(0, 12), async (index, ct) =>
        {
            int release = 1 + index % 4;
            int file = index / 4;
            using var response = await provider.DownloadFileAsync(LoopbackFeed(),
                $"https://github.com/fixture/authority/releases/download/build-{release}/pack-{file}.bin", 0, ct);
            Assert.That(await response.Content.ReadAsStringAsync(ct), Is.EqualTo($"{api}/assets/{10 * release + file}"));
        });

        Assert.That(lists, Is.EquivalentTo(Enumerable.Range(1, 4).Select(release => $"{api}/tags/build-{release}")));
    }

    [TestCase(null, false)]
    [TestCase("https://custom.test/manifest-beta.json", false)]
    [TestCase("https://other.test/manifest-beta.json", true)]
    public async Task CustomMirror_OffersOnlyADistinctConfiguredAlternative(string? alternative, bool canSwitch)
    {
        var configured = new FeedInfo
        {
            Filename = "manifest-beta.json", Repository = LauncherConfig.PUBLIC_REPOSITORY,
            R2ManifestUrl = "https://custom.test/manifest-beta.json", GitHubManifestUrl = alternative
        };
        var provider = Service(new Handler { Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) });
        var failure = await Assert.ThrowsAsync<PatchDownloadException>(() => provider.GetManifest(configured));
        Assert.That(failure.CanSwitchSource, Is.EqualTo(canSwitch));
    }

    [Test]
    public async Task CustomMirror_DoesNotProbeAnUnconfiguredSibling()
    {
        var (published, _) = PublicFeed("beta");
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == "manifest-beta.json");
        configured.R2ManifestUrl = "https://custom.test/manifest-beta.json";
        var handler = new Handler
        {
            Respond = request =>
            {
                Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo(configured.R2ManifestUrl));
                return JsonFeed(published);
            }
        };
        var provider = Service(handler);
        Assert.That((await provider.GetManifest(configured))!.SchemaVersion, Is.EqualTo(4));
        Assert.That((await provider.GetTrustedManifestAsync(configured, CancellationToken.None)).Manifest.SchemaVersion, Is.EqualTo(4));
    }
}
