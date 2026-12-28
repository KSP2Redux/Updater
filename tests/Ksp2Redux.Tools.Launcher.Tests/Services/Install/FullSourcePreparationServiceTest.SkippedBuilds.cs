using System.Net;
using System.Text.RegularExpressions;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    // Every build publishes a stock artifact, and an update from the build it follows, like the internal channel.
    private sealed class BuildChain(Fixture fixture)
    {
        private readonly Dictionary<string, (string Artifact, string? Update)> _hosted = [];
        private readonly List<ReleasePatch> _patches = [fixture.Patch];
        private string _root = At(fixture.Fs, fixture.Root, "frozen-target");
        private StockBaselineManifest _target = fixture.Target;

        internal StockBaselineManifest Newest => _target;
        internal Func<string, HttpResponseMessage?>? Fault { get; set; }

        // Adds a build. A dead end publishes its files, but the next build starts from the one before it.
        internal void Add(string build, Action<Dictionary<string, byte[]>> change, bool hasUpdate = true, bool isDeadEnd = false)
        {
            var fs = fixture.Fs;
            var pipeline = new ReleaseRecipePipeline(fs, _ => { });
            var files = _target.Files.ToDictionary(file => file.Path, file => fs.File.ReadAllBytes(At(fs, _root, file.Path)), StringComparer.Ordinal);
            change(files);
            string root = At(fs, fixture.Root, "target-" + build);
            string artifact = At(fs, fixture.Root, "artifact-" + build);
            string url = "https://fixture.test/build-" + build + "/";
            var target = PutManifest(fs, root, "release-" + build, files);
            var publication = pipeline.PublishHosted(root, target, [Source(fixture.StockRoot, fixture.Stock)], artifact);
            var patch = pipeline.CreateFeedEntry(artifact, publication, target.BaselineIdentity, CHANNEL, "2.0.0.1." + build,
                url + "release.json", url + "release.json", [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow);
            string? update = null;
            if (hasUpdate)
            {
                update = At(fs, fixture.Root, "update-" + build);
                var published = pipeline.PublishHosted(root, target, [Source(_root, _target)], update);
                long markerSize = fs.FileInfo.New(At(fs, update, "release.json")).Length;
                string digest = Digest(_target.ToJson());
                string marker = $"{url}update-{digest.ToLowerInvariant()}-release.json";
                patch = patch with { FullSource = patch.FullSource! with { UpdateArtifacts =
                    [new FullSourceUpdateArtifact(digest, published.ArtifactSha256, markerSize, markerSize + published.StoredPackBytes, marker, marker)] } };
            }
            _hosted.Add("build-" + build, (artifact, update));
            _patches.Add(patch);
            if (!isDeadEnd)
                (_root, _target) = (root, target);
        }

        private static ReleaseRecipeSourceTree Source(string root, StockBaselineManifest contract) => new(root, contract,
            contract.Files.Select(file => new ReleaseRecipeSource(file.Path, BundleRecipeSourceKind.RawFile)).ToArray());

        internal void Serve(params string[] withoutBuilds)
        {
            fixture.SuppliedFeed = new ReleaseManifest
            {
                SchemaVersion = 4, Channel = CHANNEL, GeneratedAt = DateTime.UtcNow,
                Patches = _patches.Where(patch => !withoutBuilds.Contains(patch.Version.Split('.').Last())).Select(fixture.Host).ToList()
            };
            fixture.ResponseOverride = (url, offset, _) =>
            {
                if (Fault?.Invoke(url) is { } failure)
                    return failure;
                var uri = new Uri(url);
                if (!_hosted.TryGetValue(uri.Segments[1].TrimEnd('/'), out var build))
                    return fixture.Response(url, offset);
                string name = uri.Segments[^1];
                return name.StartsWith("update-", StringComparison.Ordinal)
                    ? fixture.Response(url, offset, build.Update, Regex.Replace(name, "^update-[0-9a-f]{64}-", ""))
                    : fixture.Response(url, offset, build.Artifact, name);
            };
        }
    }

    private static async Task<InstallPlan> SelectedPlan(Fixture fixture, string build)
    {
        var feed = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(), fixture.Storage, fixture.Config.Feeds.Single());
        Assert.That(await feed.UpdateManifest(), Is.True);
        return feed.GetPatchListToVersion(new GameVersion { VersionNumber = new Version(0, 2, 2, 0), BuildNumber = "32914" },
            feed.GetAllVersions().Single(version => version.BuildNumber == build));
    }

    private static async Task ApplyAsync(Fixture fixture, IInstallPlanService service, string build, List<string>? log = null,
        List<(long Bytes, long Total)>? progress = null) =>
        await service.ApplyToFolder(await SelectedPlan(fixture, build), fixture.Install, message => log?.Add(message.English),
            (bytes, total) => progress?.Add((bytes, total)), (_, _) => { }, CancellationToken.None);

    // Install the first release and drop everything that could supply original files afterwards.
    private static async Task InstallWithoutStockAsync(Fixture fixture, IInstallPlanService service)
    {
        fixture.Entry.KeepStockBackup = false;
        await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        string cache = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1");
        if (fixture.Fs.Directory.Exists(cache))
            fixture.Fs.Directory.Delete(cache, true);
        fixture.Entry.StockSourceFolder = null;
        fixture.Requests.Clear();
        fixture.DescriptorReads.Clear();
    }

    // The first half of the bundle never changes, so the recipe from the original game always reads the original bundle.
    private static void AddTypicalBuilds(BuildChain chain)
    {
        chain.Add("201", files =>
        {
            files[BUNDLE][150000] ^= 1;
            files[NEW_FILE] = Enumerable.Range(0, 60000).Select(index => (byte)(index * index / 7)).ToArray();
        });
        chain.Add("202", files => files["Redux/dead-end.bin"] = [1, 2, 3], isDeadEnd: true);
        chain.Add("203", files =>
        {
            files[BUNDLE][200000] ^= 1;
            files["Redux/moved.bin"] = files[NEW_FILE];
            files.Remove(NEW_FILE);
            files[SHARED] = "changed and changed back"u8.ToArray();
        });
        chain.Add("204", files =>
        {
            files[SHARED] = "fixture shared plugin"u8.ToArray();
            files["Redux/moved.bin"] = [.. files["Redux/moved.bin"], .. "a last change"u8];
        });
    }

    private static string[] RequestedFiles(Fixture fixture) => fixture.Requests
        .Select(request => string.Join('/', new Uri(request.Url).Segments[1..]).Replace("//", "/")).Distinct().ToArray();

    /// <summary>
    /// Update past several builds with only the installed game, although each build only publishes an update from the
    /// one before it.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task SkippedBuilds_UpdateTheInstalledGameWithoutOriginalFiles()
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await InstallWithoutStockAsync(fixture, service);
        var chain = new BuildChain(fixture);
        AddTypicalBuilds(chain);
        chain.Serve();
        var log = new List<string>();
        var progress = new List<(long Bytes, long Total)>();

        await ApplyAsync(fixture, service, "204", log, progress);

        AssertTree(fixture.Fs, fixture.Install, chain.Newest);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, NEW_FILE)), Is.False);
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.ReleaseId, Is.EqualTo("release-204"));
        Assert.That(log, Does.Contain("Combining the updates of 3 builds into one..."));
        string[] requested = RequestedFiles(fixture);
        Assert.That(requested.Where(name => name.EndsWith("release.json")).Select(name => name.Split('/')[0]),
            Is.EquivalentTo(new[] { "build-201", "build-203", "build-204" }));
        Assert.That(requested, Is.All.Contain("/update-"), "The original game's artifact is not needed");
        Assert.That(requested.Where(name => name.Contains("pack-")).Select(name => name.Split('/')[0]).Distinct().Count(), Is.GreaterThan(1));
        Assert.That(progress.Last().Bytes, Is.EqualTo(progress.Last().Total).And.Positive);
        string downloads = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/downloads/patches");
        Assert.That(fixture.Fs.Directory.EnumerateFiles(downloads), Is.Empty, "Used downloads are removed after the update");
        fixture.Steam.VerifyNoOtherCalls();
    }

    /// <summary>Continue with the original files when the builds between offer no complete chain of updates.</summary>
    /// <param name="gap">What is missing between the installed build and the selected one.</param>
    /// <returns>The verification task.</returns>
    [TestCase("no-update")]
    [TestCase("missing-marker")]
    [TestCase("missing-descriptor")]
    [TestCase("unlisted-build")]
    [TestCase("unlisted-installed-build")]
    public async Task SkippedBuilds_UseOriginalFilesWhenTheUpdatesHaveAGap(string gap)
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await InstallWithoutStockAsync(fixture, service);
        var chain = new BuildChain(fixture);
        chain.Add("201", files => files[BUNDLE][150000] ^= 1);
        chain.Add("202", files => files[BUNDLE][200000] ^= 1, hasUpdate: gap != "no-update");
        chain.Add("203", files => files[NEW_FILE] = [1, 2, 3]);
        chain.Serve(gap switch { "unlisted-build" => ["202"], "unlisted-installed-build" => ["200"], _ => [] });
        if (gap == "missing-marker")
            chain.Fault = url => url.Contains("build-202/update-") ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;
        if (gap == "missing-descriptor")
        {
            fixture.Transport.Setup(provider => provider.GetDescriptorAsync(It.IsAny<FeedInfo>(),
                    It.Is<FullSourceReleaseReference>(reference => reference.ReleaseId == "release-202"), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("Not found", null, HttpStatusCode.NotFound));
        }
        var log = new List<string>();

        var failure = await Assert.CatchAsync(() => ApplyAsync(fixture, service, "203", log));
        Assert.That(failure!.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id), failure.ToString());
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        await ApplyAsync(fixture, service, "203", log);

        AssertTree(fixture.Fs, fixture.Install, chain.Newest);
        Assert.That(log.Any(line => line.StartsWith("The updates between your build and this one could not be combined.")),
            Is.EqualTo(gap == "missing-marker"));
        Assert.That(RequestedFiles(fixture), Does.Contain("build-203/release.json"));
        if (gap != "missing-marker")
            Assert.That(RequestedFiles(fixture), Has.None.Contain("/update-"));
    }

    /// <summary>
    /// Report a lost connection as such. The original files would be asked for in vain, because they need downloads too.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task SkippedBuilds_ReportALostConnectionInsteadOfAskingForOriginalFiles()
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await InstallWithoutStockAsync(fixture, service);
        var chain = new BuildChain(fixture);
        AddTypicalBuilds(chain);
        chain.Serve();
        chain.Fault = url => url.Contains("/update-") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;

        var failure = await Assert.CatchAsync(() => ApplyAsync(fixture, service, "204"));

        Assert.That(failure, Is.TypeOf<PatchDownloadException>());
        Assert.That(RequestedFiles(fixture), Has.None.EqualTo("build-204/release.json"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    /// <summary>Going back to an older build cannot use updates, so it does not read the other builds' details.</summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task SkippedBuilds_AreNotReadWhenGoingBackToAnOlderBuild()
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await InstallWithoutStockAsync(fixture, service);
        var chain = new BuildChain(fixture);
        AddTypicalBuilds(chain);
        chain.Serve();
        await ApplyAsync(fixture, service, "204");
        fixture.Requests.Clear();
        fixture.DescriptorReads.Clear();
        fixture.Entry.StockSourceFolder = fixture.StockRoot;

        await ApplyAsync(fixture, service, "200");

        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(fixture.DescriptorReads, Is.All.EqualTo(RELEASE_ID));
        Assert.That(RequestedFiles(fixture), Has.None.Contain("update-"));
    }

    /// <summary>
    /// The apply step looks up the updates again. It refuses the prepared files if the feed no longer lists a build
    /// that they were combined from.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task SkippedBuilds_AreConfirmedAgainBeforeTheGameChanges()
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await InstallWithoutStockAsync(fixture, service);
        var chain = new BuildChain(fixture);
        AddTypicalBuilds(chain);
        chain.Serve();
        var plan = await SelectedPlan(fixture, "204");

        var failure = await Assert.CatchAsync(() => service.ApplyToFolder(plan, fixture.Install, message =>
        {
            if (message.English == "Verifying and applying the prepared release...")
                chain.Serve(withoutBuilds: "203");
        }, (_, _) => { }, (_, _) => { }, CancellationToken.None));

        Assert.That(failure!.Message, Does.Contain("no matching authenticated installed baseline"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    /// <summary>A changed game file is reported for repair and never used to build the new files.</summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task SkippedBuilds_OfferRepairForAChangedGameFile()
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await InstallWithoutStockAsync(fixture, service);
        var chain = new BuildChain(fixture);
        AddTypicalBuilds(chain);
        chain.Serve();
        Put(fixture.Fs, fixture.Install, WEM, "changed by something else"u8.ToArray());

        var failure = await Assert.CatchAsync(() => ApplyAsync(fixture, service, "204"));

        Assert.That(FullSourceInstallationService.IsManagedFileMismatch(failure!), Is.True, failure!.ToString());
        Assert.That(RequestedFiles(fixture), Has.None.Contain("pack-"));
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.ReleaseId, Is.EqualTo(RELEASE_ID));
    }
}
