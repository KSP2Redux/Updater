using System.Net;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Microsoft.Extensions.DependencyInjection;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    /// <summary>
    /// A channel can list many releases, so another release's missing file list must not block this one.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task HostedDescriptor_IsReadOnlyForTheSelectedRelease()
    {
        Fixture fixture = Create();
        var selected = fixture.Host(fixture.Patch);
        var other = selected with { Version = "2.0.0.1.199", Omni = selected.Omni! with { ReleaseId = "other", DescriptorSha256 = new string('0', 64) } };
        fixture.SuppliedFeed = fixture.Feed() with { SchemaVersion = 4, Patches = [other, selected] };
        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        await fixture.Coordinator().ApplyAsync(fixture.Entry.Id, prepared,
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, prepared, CancellationToken.None), false, _ => { }, CancellationToken.None);
        Assert.That(fixture.DescriptorReads, Is.Not.Empty.And.All.EqualTo(RELEASE_ID));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    private static Fixture PublicRecipe(PatchDownloadSource source, string channel = CHANNEL, Fixture? fixture = null)
    {
        fixture ??= Create();
        fixture.SuppliedFeed = null;
        fixture.Config.Feeds = [new LauncherConfig().Feeds.Single(feed => feed.Filename == $"manifest-{channel}.json")];
        fixture.FeedChannel = channel;
        fixture.Config.PatchDownloadSource = source;
        fixture.Patch = fixture.Patch with
        {
            FullSource = fixture.Patch.FullSource! with
            {
                Channel = channel,
                R2ArtifactUrl = $"{LauncherConfig.R2_MANIFEST_BASE_URL}/full-source/{channel}/{VERSION}/{fixture.Patch.ChecksumSha256.ToLowerInvariant()}/release.json",
                GitHubArtifactUrl = $"{LauncherConfig.PUBLIC_REPOSITORY}/releases/download/recipe-v{VERSION}/release.json"
            }
        };
        return fixture;
    }

    /// <summary>
    /// Retry a marker or pack through the other public mirror only after checking the selected release there.
    /// </summary>
    /// <param name="source">The mirror that fails.</param>
    /// <param name="filename">The unavailable asset.</param>
    /// <param name="channel">The public release channel.</param>
    /// <returns>The verification task.</returns>
    [TestCase(PatchDownloadSource.R2, "release.json", "beta")]
    [TestCase(PatchDownloadSource.R2, "manifest", "stable")]
    [TestCase(PatchDownloadSource.GitHub, "manifest", "beta")]
    [TestCase(PatchDownloadSource.R2, "descriptor.json", "beta")]
    [TestCase(PatchDownloadSource.GitHub, "descriptor.json", "stable")]
    [TestCase(PatchDownloadSource.R2, "pack-000000.bin", "stable")]
    [TestCase(PatchDownloadSource.GitHub, "release.json", "stable")]
    [TestCase(PatchDownloadSource.GitHub, "pack-000000.bin", "beta")]
    public async Task PublicRecipeMirror_RequiresFreshAuthorityBeforeRetry(PatchDownloadSource source, string filename, string channel)
    {
        Fixture fixture = PublicRecipe(source, channel);
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        InstallPlan plan = await SelectedPlan(fixture);
        Task InstallAsync() => service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        fixture.Offline = filename == "manifest";
        fixture.DescriptorsOffline = filename == "descriptor.json";
        fixture.ResponseOverride = (url, offset, _) => new Uri(url).Segments.Last() == filename
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : fixture.Response(url, offset);

        var failure = await Assert.ThrowsAsync<PatchDownloadException>(InstallAsync);
        Assert.That(failure.DownloadSource, Is.EqualTo(source));
        Assert.That(failure.CanSwitchSource, Is.True);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);

        fixture.Config.PatchDownloadSource = source.GetAlternate();
        fixture.Offline = fixture.DescriptorsOffline = false;
        fixture.Requests.Clear();
        fixture.ResponseOverride = null;
        var selected = fixture.Patch;
        fixture.Patch = selected with { FullSource = selected.FullSource! with { ReleaseId = "replacement" } };
        await Assert.ThrowsAsync<InvalidDataException>(InstallAsync);
        Assert.That(fixture.Requests, Is.Empty);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);

        fixture.Patch = selected;
        await InstallAsync();
        string alternate = source == PatchDownloadSource.R2 ? selected.FullSource!.GitHubArtifactUrl : selected.FullSource!.R2ArtifactUrl;
        string expectedFile = filename is "manifest" or "descriptor.json" ? "release.json" : filename;
        Assert.That(fixture.Requests.Select(request => request.Url), Does.Contain(new Uri(new Uri(alternate), expectedFile).AbsoluteUri));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// A single location or a custom authority must never invite changing the global public mirror.
    /// </summary>
    /// <param name="scenario">The feed or asset constraint.</param>
    /// <returns>The verification task.</returns>
    [TestCase("r2-only")]
    [TestCase("github-only")]
    [TestCase("custom-feed")]
    [TestCase("custom-asset")]
    [TestCase("lookalike-r2")]
    [TestCase("missing-tag")]
    [TestCase("internal")]
    public async Task PublicRecipeMirror_RequiresTwoPublicLocations(string scenario)
    {
        Fixture fixture = PublicRecipe(PatchDownloadSource.R2);
        var descriptor = fixture.Patch.FullSource!;
        if (scenario == "custom-feed")
            fixture.Config.Feeds.Single().Repository = "https://github.com/fixture/custom";
        if (scenario == "internal")
        {
            fixture.Config.Feeds.Single().Filename = "Manifest.Develop.json";
            fixture.FeedChannel = "internal";
        }
        fixture.Patch = fixture.Patch with
        {
            FullSource = descriptor with
            {
                Channel = fixture.FeedChannel,
                R2ArtifactUrl = scenario switch
                {
                    "github-only" => descriptor.GitHubArtifactUrl,
                    "lookalike-r2" => "https://download.ksp2redux.org.example.test/release.json",
                    _ => descriptor.R2ArtifactUrl
                },
                GitHubArtifactUrl = scenario switch
                {
                    "r2-only" => descriptor.R2ArtifactUrl,
                    "custom-asset" => "https://github.com/fixture/custom/releases/download/tag/release.json",
                    "missing-tag" => $"{LauncherConfig.PUBLIC_REPOSITORY}/releases/download//release.json",
                    _ => descriptor.GitHubArtifactUrl
                }
            }
        };
        fixture.ResponseOverride = (_, _, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

        var failure = await Assert.ThrowsAsync<PatchDownloadException>(async () =>
            await fixture.Preparation.FetchTargetAsync(RELEASE_ID, fixture.FeedChannel, CancellationToken.None));
        Assert.That(failure.CanSwitchSource, Is.False);
        Assert.That(fixture.Requests.Select(request => request.Url), Is.EqualTo(new[] { fixture.Patch.FullSource.R2ArtifactUrl }));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }
}
