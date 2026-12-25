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
    private static (ReleaseManifest Legacy, ReleaseManifest Recipes) PublicManifests(string channel)
    {
        var published = DateTime.UnixEpoch;
        var legacy = new ReleasePatch
        {
            Version = "0.2.9.0.109473", Label = "26w47a", Requires = new PatchRequirement(),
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
        var recipe = legacy with
        {
            Version = version, Label = "26w50a", Url = null, ReleasedAt = published.AddDays(1),
            FullSource = new FullSourceReleaseDescriptor("omni", channel, version, target,
                Convert.ToHexString(SHA256.HashData(target)), "https://fixture.test/release.json",
                "https://mirror.test/release.json", [new FullSourceBaselineDefinition(stock, [])], 100)
        };
        var manifest = new ReleaseManifest
        {
            SchemaVersion = 2, Channel = channel, GeneratedAt = published,
            Patches = [legacy, legacy with { Size = 3, Requires = new PatchRequirement { Version = "0.2.9.0.109196" } }]
        };
        return (manifest, manifest with { SchemaVersion = 3, GeneratedAt = recipe.ReleasedAt, Patches = [recipe] });
    }

    private static HttpResponseMessage JsonFeed(ReleaseManifest manifest) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(manifest)) };

    [TestCase("beta", PatchDownloadSource.R2, true)]
    [TestCase("stable", PatchDownloadSource.GitHub, true)]
    [TestCase("beta", PatchDownloadSource.GitHub, false)]
    [TestCase("stable", PatchDownloadSource.R2, false)]
    public async Task PublicChannel_MacOffersOnlyReleasesItCanInstall(string channel, PatchDownloadSource source, bool nativeAdapter)
    {
        var (legacy, recipes) = PublicManifests(channel);
        var os = new Mock<IOperatingSystemService>();
        os.Setup(host => host.IsMacOS()).Returns(true);
        os.Setup(host => host.IsNativeMacOS()).Returns(nativeAdapter);
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == $"manifest-{channel}.json");
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var provider = Service(new Handler
        {
            Respond = request =>
            {
                string path = request.RequestUri!.AbsolutePath;
                requests.Enqueue(path);
                return JsonFeed(path.EndsWith(".v3.json", StringComparison.Ordinal) ? recipes : legacy);
            }
        }, source: source, os: os.Object);
        var feed = new ManifestReleasesFeed(provider, Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True);
        GameVersion latest = feed.GetLatestVersion()!;
        if (!nativeAdapter)
        {
            Assert.That(latest.Label, Is.EqualTo("26w47a"));
            Assert.That(requests.Count, Is.EqualTo(1));
            return;
        }

        GameVersion old = legacy.Patches[0].ParseVersion();
        Assert.That(latest.Label, Is.EqualTo("26w50a"));
        Assert.That(feed.GetPatchListToVersion(old, latest).FullSourceReleaseId, Is.EqualTo("omni"));
        Assert.That(feed.GetFullSourcePlan(latest, repair: true)!.IsFullSourceRepair, Is.True);
        Assert.That(feed.GetPatchListToVersion(latest, old, fromManagedInstall: true).RestoreManagedStock, Is.True);
        var fresh = await provider.GetTrustedManifestAsync(configured, CancellationToken.None);
        Assert.That(fresh.Authority, Does.EndWith($"/manifest-{channel}.v3.json"));
        Assert.That(requests.Count(path => path.EndsWith(".v3.json", StringComparison.Ordinal)), Is.EqualTo(2));
    }

    [TestCase("beta", PatchDownloadSource.R2)]
    [TestCase("beta", PatchDownloadSource.GitHub)]
    [TestCase("stable", PatchDownloadSource.R2)]
    [TestCase("stable", PatchDownloadSource.GitHub)]
    [Platform("Win,Linux")]
    public async Task PublicChannel_ListsBothFormatsAndRechecksOnlyTheRecipeAuthority(string channel, PatchDownloadSource source)
    {
        var (legacy, recipes) = PublicManifests(channel);
        string origin = source == PatchDownloadSource.R2 ? LauncherConfig.R2_MANIFEST_BASE_URL : LauncherConfig.GITHUB_MANIFEST_BASE_URL;
        string originalUrl = $"{origin}/manifest-{channel}.json";
        string recipeUrl = $"{origin}/manifest-{channel}.v3.json";
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == $"manifest-{channel}.json");
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var handler = new Handler
        {
            Respond = request =>
            {
                string url = request.RequestUri!.AbsoluteUri;
                requests.Enqueue(url);
                Assert.That(request.Headers.Authorization, Is.Null);
                if (url == originalUrl) return JsonFeed(legacy);
                Assert.That(url, Is.EqualTo(recipeUrl));
                return JsonFeed(recipes);
            }
        };
        var provider = Service(handler, source: source);
        var feed = new ManifestReleasesFeed(provider, Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True, feed.LastUpdateException?.Message);
        Assert.That(feed.GetAllVersions().Select(v => v.Label), Is.EquivalentTo(new[] { "26w47a", "26w50a" }));
        GameVersion old = legacy.Patches[0].ParseVersion();
        GameVersion latest = feed.GetLatestVersion()!;
        Assert.That(latest.Label, Is.EqualTo("26w50a"));
        InstallPlan upgrade = feed.GetPatchListToVersion(old, latest);
        Assert.That(upgrade.FullSourceReleaseId, Is.EqualTo("omni"));
        Assert.That(upgrade.FullSourceFeed!.HasSameAuthority(configured), Is.True);
        Assert.That(feed.GetFullSourcePlan(latest, repair: true)!.IsFullSourceRepair, Is.True);
        var downgrade = feed.GetPatchListToVersion(latest, old, fromManagedInstall: true);
        Assert.That(downgrade.RestoreManagedStock, Is.True);
        Assert.That(downgrade.DownloadRequests.Single().Patch.Size, Is.EqualTo(25));
        var earlier = legacy.Patches[0].ParseVersion();
        earlier.BuildNumber = "109196";
        var delta = feed.GetPatchListToVersion(earlier, old);
        Assert.That(delta.DownloadRequests.Single().Patch.Size, Is.EqualTo(3));

        recipes.Patches.Clear();
        var fresh = await provider.GetTrustedManifestAsync(configured, CancellationToken.None);
        Assert.That(fresh.Authority, Is.EqualTo($"online-https:{recipeUrl}"));
        Assert.That(fresh.Manifest.Patches, Is.Empty);
        Assert.That(requests, Is.EquivalentTo(new[] { originalUrl, recipeUrl, recipeUrl }));
        Assert.That(configured.GetManifestUrl(source), Is.EqualTo(originalUrl));
    }

    [Test]
    [Platform("Win,Linux")]
    public async Task PublicChannel_RecipeWinsForSameBuildAndMalformedRefreshPreservesTheWorkingList()
    {
        var (legacy, recipes) = PublicManifests("beta");
        var original = legacy.Patches[0];
        var recipe = recipes.Patches.Single();
        legacy.Patches.Insert(0, original with { Version = recipe.Version, Label = "duplicate" });
        var handler = new Handler
        {
            Respond = request => JsonFeed(request.RequestUri!.AbsolutePath.EndsWith(".v3.json", StringComparison.Ordinal)
                ? recipes : legacy)
        };
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == "manifest-beta.json");
        var feed = new ManifestReleasesFeed(Service(handler), Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True);
        Assert.That(feed.GetVersionsByReleaseDate().Select(v => v.Label), Is.EqualTo(new[] { original.Label, recipe.Label }));
        Assert.That(feed.GetFullSourcePlan(feed.GetLatestVersion()!)?.FullSourceReleaseId, Is.EqualTo("omni"));

        legacy.Patches.Add(original with { Version = "incomplete" });
        Assert.That(await feed.UpdateManifest(), Is.False);
        Assert.That(feed.GetLatestVersion()?.Label, Is.EqualTo(recipe.Label));
    }

    [TestCase("missing")]
    [TestCase("server error")]
    [TestCase("wrong channel")]
    [TestCase("wrong schema")]
    [TestCase("invalid build")]
    [TestCase("duplicate release")]
    [TestCase("duplicate version")]
    [TestCase("legacy in recipes")]
    [Platform("Win,Linux")]
    public async Task PublicChannel_OnlyAnUnpublishedRecipeListFallsBackToLegacy(string scenario)
    {
        var (legacy, recipes) = PublicManifests("beta");
        var recipe = recipes.Patches.Single();
        var handler = new Handler
        {
            Respond = request =>
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith(".v3.json", StringComparison.Ordinal))
                    return JsonFeed(legacy);
                return scenario switch
                {
                    "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    "server error" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    "wrong channel" => JsonFeed(recipes with { Channel = "stable", Patches = [] }),
                    "wrong schema" => JsonFeed(legacy),
                    "invalid build" => JsonFeed(recipes with { Patches = [recipe with
                    {
                        Version = "1.0.0.0.-0", FullSource = recipe.FullSource! with { Version = "1.0.0.0.-0" }
                    }] }),
                    "duplicate release" => JsonFeed(recipes with { Patches = [recipe, recipe with
                    {
                        Version = "1.0.0.0.1", FullSource = recipe.FullSource! with { Version = "1.0.0.0.1" }
                    }] }),
                    "duplicate version" => JsonFeed(recipes with { Patches = [recipe, recipe with
                    {
                        FullSource = recipe.FullSource! with { ReleaseId = "other" }
                    }] }),
                    _ => JsonFeed(recipes with { Patches = [legacy.Patches[0]] })
                };
            }
        };
        var provider = Service(handler);
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == "manifest-beta.json");
        var feed = new ManifestReleasesFeed(provider, Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.EqualTo(scenario == "missing"));
        if (scenario == "missing")
            Assert.That(feed.GetLatestVersion()!.Label, Is.EqualTo("26w47a"));
        else
            Assert.That(feed.GetAllVersions(), Is.Empty);
        Assert.That(async () => await provider.GetTrustedManifestAsync(configured, CancellationToken.None), Throws.Exception);
    }

    [TestCase("duplicate version")]
    [TestCase("duplicate release")]
    [TestCase("noncanonical")]
    public async Task CustomMirror_BadRecipeCannotReplaceTheLastUsableFeed(string problem)
    {
        var (_, recipes) = PublicManifests("beta");
        var original = recipes.Patches.Single();
        var configured = new FeedInfo { R2ManifestUrl = "https://custom.test/recipes.json" };
        var handler = new Handler { Respond = _ => JsonFeed(recipes) };
        var feed = new ManifestReleasesFeed(Service(handler), Mock.Of<ILogService>(), "downloads", configured);
        Assert.That(await feed.UpdateManifest(), Is.True);

        string newVersion = problem switch
        {
            "duplicate version" => original.Version,
            "noncanonical" => "0.2.09.0.110202",
            _ => "0.2.9.0.110202"
        };
        recipes.Patches.Add(original with
        {
            Version = newVersion, ReleasedAt = original.ReleasedAt.AddDays(1),
            FullSource = original.FullSource! with
            {
                Version = newVersion, ReleaseId = problem == "duplicate release" ? original.FullSource!.ReleaseId : "next"
            }
        });
        Assert.That(await feed.UpdateManifest(), Is.False);
        Assert.That(feed.GetFullSourcePlan(feed.GetLatestVersion()!)?.FullSourceReleaseId, Is.EqualTo(original.FullSource!.ReleaseId));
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
        var (legacy, _) = PublicManifests("beta");
        var configured = new LauncherConfig().Feeds.Single(feed => feed.Filename == "manifest-beta.json");
        configured.R2ManifestUrl = "https://custom.test/manifest-beta.json";
        var handler = new Handler
        {
            Respond = request =>
            {
                Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo(configured.R2ManifestUrl));
                return JsonFeed(legacy);
            }
        };
        var provider = Service(handler);
        Assert.That((await provider.GetManifest(configured))!.SchemaVersion, Is.EqualTo(2));
        Assert.That((await provider.GetTrustedManifestAsync(configured, CancellationToken.None)).Manifest.SchemaVersion, Is.EqualTo(2));
    }
}
