using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Mac;
using Ksp2Redux.Tools.Launcher.Services.News;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.ViewModels.Home;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MsBox.Avalonia.Enums;
using Spectre.Console.Testing;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task FirstOmniInstallStillAsksAfterAnInterruptedConversionWasRolledBack(bool keep)
    {
        var fixture = Create();
        var plan = await SelectedPlan(fixture);
        var (initial, stock) = await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id,
            false, null, CancellationToken.None, (_, _) => { }, _ => { });
        using (initial.StageLease)
        {
            var interrupted = fixture.Coordinator((operation, after) =>
            {
                if (operation == "operation-ready:publish" && after)
                    throw new IOException("Interrupted before applying the new files.");
            });
            await Assert.ThrowsAsync<IOException>(() => interrupted.ApplyAsync(fixture.Entry.Id, initial,
                stock, false, _ => { }, CancellationToken.None));
        }
        var status = fixture.Coordinator().Reconcile(fixture.Entry.Id)!;
        Assert.That(status.Release, Is.Null);
        fixture.Entry.KeepStockBackup = keep;
        var retry = await SelectedPlan(fixture);
        int prompts = 0;
        retry.ConfirmConversionAsync = estimate =>
        {
            Assert.That(estimate.KeepStockBackup, Is.EqualTo(keep));
            prompts++;
            return Task.FromResult(false);
        };
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        await Assert.CatchAsync<OperationCanceledException>(() => service.ApplyToFolder(retry, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(prompts, Is.EqualTo(1));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    private static FeedInfo AddUnavailableFeed(Fixture fixture)
    {
        var unrelated = new FeedInfo { Repository = "https://github.com/fixture/unavailable", Filename = "stable.json" };
        fixture.Config.Feeds.Insert(0, unrelated);
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(unrelated, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Unrelated channel is unavailable."));
        fixture.Transport.Setup(service => service.GetManifest(unrelated))
            .ThrowsAsync(new HttpRequestException("Unrelated channel is unavailable."));
        return unrelated;
    }

    private static async Task<InstallPlan> SelectedPlan(Fixture fixture, bool repair = false)
    {
        var feed = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(),
            fixture.Storage, fixture.Config.Feeds.Single());
        Assert.That(await feed.UpdateManifest(), Is.True);
        var selected = feed.GetAllVersions().Single();
        if (repair)
            return feed.GetFullSourcePlan(selected, repair: true)!;
        return feed.GetPatchListToVersion(new GameVersion { VersionNumber = new Version(0, 2, 2, 0), BuildNumber = "32914" },
            selected);
    }

    /// <summary>
    /// An unavailable unrelated channel cannot block execution or fresh verification of the selected authority.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task Review_SelectedReleaseWithUnrelatedOfflineFeed_InstallsAndVerifies()
    {
        Fixture fixture = Create();
        InstallPlan plan = await SelectedPlan(fixture);
        AddUnavailableFeed(fixture);
        await Services(fixture).GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// Removing a list-time authority cannot redirect its selection to another configured feed with matching claims.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task Review_SelectedFeedRemoved_CannotRebindToAnotherPublisher()
    {
        Fixture fixture = Create();
        InstallPlan plan = await SelectedPlan(fixture);
        fixture.Config.Feeds.Clear();
        fixture.Config.Feeds.Add(new FeedInfo { Repository = "https://github.com/fixture/other-publisher", Filename = "beta.json" });
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Services(fixture).GetRequiredService<IInstallPlanService>().ApplyToFolder(plan, fixture.Install,
                _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        Assert.That(fixture.Requests, Is.Empty);
    }

    /// <summary>
    /// Republishing different target bytes under the same selector and version cannot change a list-time target contract.
    /// </summary>
    /// <param name="repair">Null for initial install, false for a managed update, or true for repair.</param>
    /// <returns>The verification task.</returns>
    [TestCase(null)]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Review_SelectedTargetDigestChanged_IsRejected(bool? repair)
    {
        Fixture fixture = Create();
        var installPlans = Services(fixture).GetRequiredService<IInstallPlanService>();
        if (repair is not null)
        {
            var initial = await SelectedPlan(fixture);
            await installPlans.ApplyToFolder(initial, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            fixture.Requests.Clear();
        }
        InstallPlan plan = await SelectedPlan(fixture, repair == true);
        string changedRoot = At(fixture.Fs, fixture.Root, "changed-target");
        CopyTree(fixture.Fs, At(fixture.Fs, fixture.Root, "frozen-target"), changedRoot, fixture.Target);
        byte[] media = [1, 2, 3, 4, 5];
        Put(fixture.Fs, changedRoot, WEM, media);
        var changed = new StockBaselineManifest(fixture.Target.BaselineIdentity,
            fixture.Target.Provenance, fixture.Target.Files.Select(file => file.Path == WEM
                ? new StockBaselineFile(WEM, media.Length, Digest(media)) : file), fixture.Target.Directories);
        string artifact = At(fixture.Fs, fixture.Root, "changed-artifact");
        var pipeline = new ReleaseRecipePipeline(fixture.Fs, _ => { });
        var publication = pipeline.Publish(changedRoot, changed, [new ReleaseRecipeSourceTree(
            fixture.StockRoot, fixture.Stock, [])], artifact);
        fixture.Patch = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow);
        fixture.ResponseOverride = (url, _, _) => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StreamContent(fixture.Fs.File.OpenRead(At(fixture.Fs, artifact, new Uri(url).Segments.Last())))
        };
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await installPlans.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(fixture.Requests, Is.Empty, "Changed release selections must stop before artifact requests.");
        AssertTree(fixture.Fs, fixture.Install, repair is null ? fixture.Stock : fixture.Target);
    }

    /// <summary>
    /// A prepared selection keeps fresh verification bound to its publisher even when another feed supplies matching claims.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task Review_SelectedAuthorityOffline_VerificationCannotUseOtherFeed()
    {
        Fixture fixture = Create();
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, target, CancellationToken.None);
        FeedInfo selected = fixture.Config.Feeds.Single();
        fixture.Config.Feeds.Add(new FeedInfo { Repository = "https://github.com/fixture/other-publisher", Filename = "beta.json" });
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(selected, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Selected authority is unavailable."));
        fixture.Transport.Invocations.Clear();
        await Assert.ThrowsAsync<HttpRequestException>(async () => await fixture.Preparation.VerifyTargetAsync(target, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(async () => await fixture.Preparation.VerifyStockAsync(stock, CancellationToken.None));
        fixture.Transport.Verify(service => service.GetTrustedManifestAsync(fixture.Config.Feeds[1], It.IsAny<CancellationToken>()), Times.Never);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Selector-only CLI acquisition tolerates an unrelated unavailable channel and binds later verification to the successful authority.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task Review_ExplicitCliApplyWithUnrelatedOfflineFeed_Succeeds()
    {
        Fixture fixture = Create();
        AddUnavailableFeed(fixture);
        using var output = new StringWriter();
        var progress = new TestConsole();
        var context = new CliContext(Services(fixture),
            new CliOutput(output, true, CliCapabilities.Detect(ColorMode.Always, isJson: true, isVerbose: false), null, progress));
        Assert.That(await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
        {
            Operation = "apply", Release = RELEASE_ID, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        int stock = progress.Output.IndexOf(LocalizationService.Default.Message("Install.Preparation.PreparingStock").English,
            StringComparison.Ordinal);
        Assert.That(stock, Is.GreaterThanOrEqualTo(0));
        Assert.That(progress.Output.IndexOf("packs are ready", StringComparison.Ordinal), Is.GreaterThan(stock));
    }

    /// <summary>
    /// Refuse an invalid initial operation before requesting patch artifacts.
    /// </summary>
    /// <param name="explicitCli">Use the explicit full-source CLI entry point.</param>
    /// <param name="repair">Request repair for an unmanaged installation.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task InitialInstallVerifiesSelectedStockBeforeDownloading(bool explicitCli, bool repair)
    {
        Fixture fixture = Create();
        if (!repair)
        {
            string other = At(fixture.Fs, fixture.Root, "verified-alternate");
            CopyTree(fixture.Fs, fixture.StockRoot, other, fixture.Stock);
            fixture.Config.Ksp2Installs.Add(new Ksp2InstallEntry
            {
                ExePath = At(fixture.Fs, other, Ksp2Install.KSP2_EXE_NAME), Name = "Verified alternate fixture"
            });
            Put(fixture.Fs, fixture.Install, WEM, [3, 2, 1]);
        }

        using var output = new StringWriter();
        var services = Services(fixture);
        string error;
        if (explicitCli)
        {
            var context = new CliContext(services, new CliOutput(output, isJson: true));
            var settings = new FullSourceSettings
            {
                Operation = repair ? "repair" : "apply", Release = RELEASE_ID, Channel = CHANNEL,
                Install = fixture.Entry.Id.ToString()
            };
            if (repair)
            {
                var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    new FullSourceCommand().RunWithContextAsync(context, settings));
                error = failure.Message;
            }
            else
            {
                int exit = await new FullSourceCommand().RunWithContextAsync(context, settings);
                Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_FAILED));
                using var result = System.Text.Json.JsonDocument.Parse(output.ToString());
                error = result.RootElement.GetProperty("error").GetString()!;
                Assert.That(error, Does.Contain(WEM).And.Contain(fixture.Install).And.Contain("Steam"));
            }
        }
        else
        {
            var plan = new InstallPlan
            {
                FullSourceReleaseId = RELEASE_ID, FullSourceVersion = VERSION, FullSourceChannel = CHANNEL,
                FullSourceFeed = fixture.Config.Feeds.Single().SnapshotAuthority(), IsFullSourceRepair = repair
            };
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await services.GetRequiredService<IInstallPlanService>()
                .ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
            error = failure.Message;
        }

        Assert.That(error, Does.Contain(repair ? "requires independently verified stock and ownership" : "Verify the original game"));
        Assert.That(fixture.Requests, Is.Empty, "Initial stock verification must precede any artifact request.");
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "uninstall.zip")), Is.False);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
    }

    /// <summary>
    /// Ordinary CLI selection continues through an unrelated failed channel into authenticated preparation.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task Review_CliInstallWithUnrelatedOfflineFeed_Succeeds()
    {
        Fixture fixture = Create();
        AddUnavailableFeed(fixture);
        using var output = new StringWriter();
        var context = new CliContext(Services(fixture), new CliOutput(output, isJson: true));
        Assert.That(await new InstallCommand().RunWithContextAsync(context, new InstallSettings
        {
            Version = VERSION, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("release.json")]
    [TestCase("pack-000000.bin")]
    public async Task DecliningAnotherMirrorSuggestsRetryWithoutReinstalling(string? legacyFailure)
    {
        var fixture = PublicRecipe(PatchDownloadSource.GitHub);
        using var services = (ServiceProvider)Services(fixture);
        if (legacyFailure is not null)
        {
            fixture.Entry.KeepStockBackup = false;
            PutLegacyBackup(fixture);
            Mock.Get(services.GetRequiredService<ICacheRestore>()).Setup(cache => cache.Restore(false, true))
                .Callback(() => fixture.Fs.File.Delete(BackupPath(fixture)));
        }
        var messages = new Mock<IMessageBoxService>();
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            ButtonEnum.YesNo, Icon.Question, null, Avalonia.Controls.WindowStartupLocation.CenterOwner)).ReturnsAsync(ButtonResult.Yes);
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            ButtonEnum.YesNo, Icon.None, null, Avalonia.Controls.WindowStartupLocation.CenterOwner)).ReturnsAsync(ButtonResult.No);
        var home = await OpenHomeAsync(fixture, services, messages.Object);
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        fixture.ResponseOverride = (url, offset, _) => legacyFailure is null || new Uri(url).Segments.Last() == legacyFailure
            ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) : fixture.Response(url, offset);
        await home.UpdateRedux();

        messages.Verify(m => m.ShowMessageBoxAsOwnedAsync(It.Is<string>(title => title.Contains("Download Failed")),
            It.IsAny<string>(), ButtonEnum.YesNo, Icon.None, null, Avalonia.Controls.WindowStartupLocation.CenterOwner), Times.Once);
        Assert.That(home.InstallLogEntries.Last().Text, Does.Contain("retry").And.Not.Contain("reinstall"));
        Assert.That(home.InstallLogEntries.Last().Kind, Is.EqualTo(InstallLogKind.Notice));
        Assert.That(home.HasInstallError, Is.True);
        if (legacyFailure is not null)
        {
            string status = legacyFailure == "release.json" ? "current installation is unchanged" : "Restored your previous Redux installation";
            Assert.That(home.InstallLogEntries.Select(entry => entry.Text), Has.Some.Contains(status));
            Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True);
        }
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);

        fixture.ResponseOverride = null;
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        await home.UpdateRedux();
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(home.HasInstallError, Is.False);
    }

    [AvaloniaTest]
    public async Task ReadOnlyDownloadCacheReportsLocalFailureWithoutOfferingAnotherMirror()
    {
        var fixture = PublicRecipe(PatchDownloadSource.GitHub);
        string relative = $"full-source-preparation-v1/downloads/patches/{fixture.Patch.ChecksumSha256.ToUpperInvariant()}.patch.partial";
        Put(fixture.Fs, fixture.Storage, relative, []);
        var partial = fixture.Fs.FileInfo.New(At(fixture.Fs, fixture.Storage, relative));
        partial.IsReadOnly = true;
        var messages = new Mock<IMessageBoxService>();
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            ButtonEnum.YesNo, Icon.Question, null, Avalonia.Controls.WindowStartupLocation.CenterOwner)).ReturnsAsync(ButtonResult.Yes);
        using var services = (ServiceProvider)Services(fixture);
        var home = await OpenHomeAsync(fixture, services, messages.Object);
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        await home.UpdateRedux();

        Assert.That(fixture.Requests, Has.Count.EqualTo(1));
        messages.Verify(m => m.ShowMessageBoxAsOwnedAsync(It.Is<string>(title => title.Contains("Download Failed")), It.IsAny<string>(),
            ButtonEnum.YesNo, Icon.None, null, Avalonia.Controls.WindowStartupLocation.CenterOwner), Times.Never);
        Assert.That(home.InstallLogEntries.Last().Text, Does.Contain("download cache").And.Contain(fixture.Storage));
        Assert.That(home.HasInstallError, Is.True);

        using var output = new StringWriter();
        var context = new CliContext(services, new CliOutput(output, isJson: true));
        int exit = await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
        {
            Operation = "apply", Release = RELEASE_ID, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        });
        Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_FAILED));
        using var result = System.Text.Json.JsonDocument.Parse(output.ToString());
        Assert.That(result.RootElement.GetProperty("error").GetString(), Does.Contain("download cache")
            .And.Contain(fixture.Storage).And.Not.Contain("connection").And.Not.Contain("reinstall"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);

        partial.IsReadOnly = false;
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        await home.UpdateRedux();
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    private static void WithdrawRelease(Fixture fixture, int missingAt)
    {
        int reads = 0;
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads == missingAt)
                    fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource! with { ReleaseId = "replacement" } };
                return new TrustedReleaseManifest(fixture.Published(), AUTHORITY);
            });
    }

    [TestCase("apply", 1), TestCase("apply", 2), TestCase("apply", 3)]
    [TestCase("repair", 1), TestCase("repair", 2), TestCase("repair", 3)]
    [TestCase("legacy", 2), TestCase("legacy", 3), TestCase("legacy", 4)]
    [TestCase("install", 2)]
    public async Task CliWithdrawnReleaseAlwaysSuggestsRefresh(string operation, int missingAt)
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        if (operation == "repair")
            await InstallWithoutStockAsync(fixture, services.GetRequiredService<IInstallPlanService>());
        if (operation == "legacy")
        {
            PutLegacyBackup(fixture);
            Mock.Get(services.GetRequiredService<ICacheRestore>()).Setup(cache => cache.Restore(false, true))
                .Callback(() => fixture.Fs.File.Delete(BackupPath(fixture)));
        }
        WithdrawRelease(fixture, missingAt);
        using var output = new StringWriter();
        var context = new CliContext(services, new CliOutput(output, isJson: true));
        int exit = operation == "install"
            ? await new InstallCommand().RunWithContextAsync(context, new InstallSettings
            {
                Version = VERSION, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
            })
            : await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
            {
                Operation = operation == "legacy" ? "apply" : operation,
                Release = RELEASE_ID, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
            });

        Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_FAILED), output.ToString());
        using var result = System.Text.Json.JsonDocument.Parse(output.ToString());
        Assert.That(result.RootElement.GetProperty("error").GetString(),
            Does.Contain(RELEASE_ID).And.Contain("Refresh").And.Not.Contain("invalid state").And.Not.Contain("reinstall"));
        if (operation == "legacy")
            Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.True);
        AssertTree(fixture.Fs, fixture.Install, operation == "repair" ? fixture.Target : fixture.Stock);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task HomeReleaseChangesGiveOnlyTheRelevantNextStep(bool newerSchema)
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        var messages = new Mock<IMessageBoxService>();
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            ButtonEnum.YesNo, Icon.Question, null, Avalonia.Controls.WindowStartupLocation.CenterOwner)).ReturnsAsync(ButtonResult.Yes);
        var home = await OpenHomeAsync(fixture, services, messages.Object);
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        if (newerSchema)
        {
            var newer = Assert.Throws<InvalidDataException>(() => ReleaseManifestValidator.Read("""{"schemaVersion":99}"""u8.ToArray()));
            fixture.Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(newer!);
        }
        else
        {
            // Home selected the build from its displayed feed. The second trusted read verifies the prepared files.
            WithdrawRelease(fixture, 2);
        }
        await home.UpdateRedux();
        string last = home.InstallLogEntries.Last().Text;
        Assert.That(last, Does.Contain(newerSchema ? "Update the launcher" : "Refresh"));
        Assert.That(last, Does.Not.Contain(newerSchema ? "Refresh" : "Update the launcher").And.Not.Contain("reinstall"));
        Assert.That(home.HasInstallError, Is.True);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [TestCase("apply")]
    [TestCase("repair")]
    public async Task ExplicitCliDownloadFailureOffersRetryAndReturnsInstallFailed(string operation)
    {
        var fixture = Create();
        using var services = (ServiceProvider)Services(fixture);
        if (operation == "repair")
            await InstallWithoutStockAsync(fixture, services.GetRequiredService<IInstallPlanService>());
        fixture.Offline = true;
        using var output = new StringWriter();
        var context = new CliContext(services, new CliOutput(output, isJson: true));
        int exit = await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
        {
            Operation = operation, Release = RELEASE_ID, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        });
        Assert.That(exit, Is.EqualTo(ExitCode.INSTALL_FAILED));
        using var result = System.Text.Json.JsonDocument.Parse(output.ToString());
        Assert.That(result.RootElement.GetProperty("error").GetString(),
            Does.Contain("retry").And.Not.Contain("reinstall").And.Not.Contain("invalid state"));
        AssertTree(fixture.Fs, fixture.Install, operation == "repair" ? fixture.Target : fixture.Stock);
    }

    [TestCase("signed-out")]
    [TestCase("no-servers")]
    [TestCase("timed-out")]
    [TestCase("cancelled")]
    public async Task PinnedDepotFailureKeepsSteamInstructionsAndUserCancellation(string scenario)
    {
        var fixture = Create();
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        var baseline = fixture.Patch.FullSource!.Baselines[0] with { SteamDepots = [new FullSourceSteamDepot(954851, 123456)] };
        fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource with { Baselines = [baseline] } };
        using var cancellation = new CancellationTokenSource();
        var downloader = new SteamDepotDownloader(Mock.Of<ISteamSessionService>(), fixture.Fs,
            Mock.Of<ILogService>(), Mock.Of<IInstallationStateService>());
        fixture.Steam.Setup(service => service.DownloadDepotsAsync(It.IsAny<uint>(), It.IsAny<IReadOnlyList<SteamDepot>>(),
                It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((uint app, IReadOnlyList<SteamDepot> depots, string root, IProgress<SteamDownloadProgress> progress, CancellationToken ct) =>
            {
                if (scenario == "cancelled")
                {
                    cancellation.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                if (scenario == "no-servers")
                    throw new SteamSignInException(LocalizationService.Default.Message("Steam.Depot.NoServers"));
                if (scenario == "timed-out")
                    throw SteamDepotDownloader.ContentServersFailed(new TaskCanceledException("Timed out."));
                return downloader.DownloadDepotsAsync(app, depots, root, progress, ct);
            });
        var plan = await SelectedPlan(fixture, repair: true);
        var error = await Assert.CatchAsync(() => fixture.Preparation.FetchSelectedPlanAsync(
            plan, fixture.Entry.Id, true, null, cancellation.Token));
        fixture.Steam.VerifyAll();
        if (scenario == "cancelled")
        {
            Assert.That(error, Is.InstanceOf<OperationCanceledException>());
            Assert.That(InstallWorkflow.RecoveryMessage(error), Is.Null);
            return;
        }
        Assert.That(error!.Message, Does.Contain("Steam"));
        Assert.That(InstallWorkflow.RecoveryMessage(error), Is.EqualTo(error.Message));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, BUNDLE)), Is.False);
    }

    [TestCase("manifest"), TestCase("wrapped"), TestCase("mirror")]
    public async Task NewerFeedRequiresOnlyALauncherUpdate(string source)
    {
        var fixture = Create();
        var plan = await SelectedPlan(fixture);
        var newer = Assert.Throws<InvalidDataException>(() => ReleaseManifestValidator.Read("""{"schemaVersion":99}"""u8.ToArray()))!;
        Exception failure = source switch
        {
            "wrapped" => new InvalidDataException("Could not read the release list.", newer),
            "mirror" => new PatchDownloadException(PatchDownloadSource.R2, "Could not read the R2 release list.", newer),
            _ => newer
        };
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var error = await Assert.CatchAsync(() => fixture.Preparation.FetchSelectedPlanAsync(
            plan, fixture.Entry.Id, false, null, CancellationToken.None));
        Assert.That(InstallWorkflow.RecoveryMessage(error!),
            Does.Contain("Update the launcher").And.Not.Contain("Refresh").And.Not.Contain("reinstall").And.Not.Contain("--patch-source"));
        Assert.That(fixture.Requests, Is.Empty);
    }

    private static IServiceProvider Services(Fixture fixture, IBootConfigSettingsService? bootConfig = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(fixture.Configuration.Object);
        services.AddSingleton(fixture.Fs);
        services.AddSingleton<IZipFileService>(new ZipFileService(fixture.Fs));
        services.AddSingleton(fixture.Space.Object);
        services.AddSingleton(fixture.Os.Object);
        services.AddSingleton<IFullSourcePreparationService>(fixture.Preparation);
        services.AddSingleton<IFullSourceInstallationService>(fixture.Coordinator(bootConfig: bootConfig));
        services.AddSingleton<IInstallationStateService, InstallationStateService>();
        services.AddSingleton<IKsp2InstallService, Ksp2InstallService>();
        services.AddSingleton<IInstallPlanService, InstallPlanService>();
        var cache = new Mock<ICacheService>(MockBehavior.Strict);
        var snapshot = new Mock<ICacheRestore>(MockBehavior.Strict);
        snapshot.Setup(restore => restore.Dispose());
        cache.Setup(service => service.OpenRestore(fixture.Install, It.IsAny<CancellationToken>(), It.IsAny<Action<LogMessage>>())).Returns(snapshot.Object);
        services.AddSingleton(snapshot.Object);
        cache.SetupGet(service => service.IgnoredDirectories).Returns(new CacheService(fixture.Fs,
            new ZipFileService(fixture.Fs), Mock.Of<IInstallationStateService>()).IgnoredDirectories);
        services.AddSingleton(cache.Object);
        services.AddSingleton<IPatchDownloadService>(fixture.Downloads);
        services.AddSingleton<IGameProcessService>(Mock.Of<IGameProcessService>());
        var modules = new Mock<IModuleDefinitionService>();
        modules.Setup(service => service.ReadModule(It.IsAny<string>())).Returns(() =>
            TestHelpers.GenerateMockVersionID(("VERSION_TEXT", "0.2.2.0.32914"), ("DEBUG_INFO", "fixture-stock")).module);
        services.AddSingleton<IModuleDefinitionService>(fixture.FullPlayer is null ? modules.Object : new ModuleDefinitionService());
        services.AddSingleton(Mock.Of<ILogService>());
        services.AddSingleton(Mock.Of<IEnvironmentProvider>());
        services.AddSingleton(Mock.Of<IEnvironmentVariableProvider>());
        services.AddSingleton(Mock.Of<IAssemblyService>());
        services.AddSingleton<IReleasesFeedService, ReleasesFeedService>();
        services.AddSingleton(Mock.Of<IKsp2DetectorService>());
        services.AddSingleton(Mock.Of<IGameDataFolderService>());
        services.AddSingleton<IKsp2GameUninstallService, Ksp2GameUninstallService>();
        services.AddSingleton(Mock.Of<IWineRuntimeService>());
        services.AddSingleton(Mock.Of<ISteamSessionService>());
        services.AddSingleton(fixture.Steam.Object);
        services.AddSingleton(Mock.Of<INewsProviderService>());
        services.AddSingleton(fixture.Provider);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Ordinary feed-selected CLI install and update consume real preparation instead of treating recipes as legacy patches.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task CliInstallUpdateAndExplicitRepair_UseRealPreparationAndCoordinator()
    {
        Fixture fixture = Create();
        using var output = new StringWriter();
        var context = new CliContext(Services(fixture), new CliOutput(output, isJson: true));
        Assert.That(await new InstallCommand().RunWithContextAsync(context, new InstallSettings
        {
            Version = VERSION, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        var descriptor = fixture.Patch.FullSource! with { ReleaseId = "fixture-release-three", Version = "2.0.0.1.201" };
        fixture.Patch = fixture.Patch with { Version = descriptor.Version, FullSource = descriptor };
        fixture.Requests.Clear();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
            {
                Operation = "repair", Release = descriptor.ReleaseId, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
            }));
        Assert.That(failure!.Message, Does.Contain("exact installed release"));
        Assert.That(fixture.Requests, Is.Empty);
        Assert.That(await new UpdateCommand().RunWithContextAsync(context, new UpdateSettings
        {
            Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        Assert.That(fixture.Entry.LastInstalledVersion!.BuildNumber, Is.EqualTo("201"));
        Put(fixture.Fs, fixture.Install, WEM, [7, 8, 9]);
        Assert.That(await new FullSourceCommand().RunWithContextAsync(context, new FullSourceSettings
        {
            Operation = "repair", Release = descriptor.ReleaseId, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        fixture.Offline = true;
        Assert.That(await new UninstallCommand().RunWithContextAsync(context, new UninstallSettings
        {
            AssumeYes = true, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.False);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "uninstall.zip")), Is.False);
    }

    /// <summary>
    /// A same-version release on another channel or with another release identity still publishes its generation.
    /// </summary>
    /// <param name="channel">The newly selected release channel.</param>
    /// <returns>The verification task.</returns>
    [TestCase("stable"), TestCase(CHANNEL)]
    public async Task Delivery_CliSameVersionTransition_PublishesSelectedIdentity(string channel)
    {
        Fixture fixture = Create();
        using var output = new StringWriter();
        var context = new CliContext(Services(fixture), new CliOutput(output, isJson: true));
        Assert.That(await new InstallCommand().RunWithContextAsync(context, new InstallSettings
        {
            Version = VERSION, Channel = CHANNEL, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        byte[] archive = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, "uninstall.zip"));
        fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource! with
            { Channel = channel, ReleaseId = "fixture-same-version-transition" } };
        fixture.Transport.Setup(service => service.GetManifest(It.IsAny<FeedInfo>())).ReturnsAsync(() =>
            fixture.Feed() with { Channel = channel });
        fixture.Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new TrustedReleaseManifest(fixture.Feed() with { Channel = channel }, AUTHORITY));
        Assert.That(await new UpdateCommand().RunWithContextAsync(context, new UpdateSettings
        {
            Channel = channel, Install = fixture.Entry.Id.ToString()
        }), Is.Zero, output.ToString());
        FullSourceReleaseIdentity identity = fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!;
        Assert.That(identity.ReleaseId, Is.EqualTo("fixture-same-version-transition"), output.ToString());
        Assert.That(identity.Channel, Is.EqualTo(channel));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        Assert.That(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, "uninstall.zip")), Is.EqualTo(archive));
    }

    [Test]
    public async Task PublicChannel_StartingTheGuiAfterCliInstallPreservesTheChosenSnapshot()
    {
        Fixture fixture = Create();
        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        await fixture.Coordinator().ApplyAsync(fixture.Entry.Id, prepared,
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, prepared, CancellationToken.None), false, _ => { }, CancellationToken.None);
        var installs = Services(fixture).GetRequiredService<IKsp2InstallService>();
        installs.TryLoadKsp2Install();
        Assert.That(installs.ActiveEntry!.ReleaseChannel, Is.EqualTo(CHANNEL));
    }

    private static async Task<HomeTabViewModel> OpenHomeAsync(Fixture fixture, IServiceProvider? services = null,
        IMessageBoxService? messages = null)
    {
        services ??= Services(fixture);
        var installs = services.GetRequiredService<IKsp2InstallService>();
        installs.TryLoadKsp2Install();
        var feed = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(), fixture.Storage, fixture.Config.Feeds[0]);
        await feed.UpdateManifest();
        services.GetRequiredService<IReleasesFeedService>().Add(feed);
        return new HomeTabViewModel(installs, fixture.Configuration.Object, services.GetRequiredService<IReleasesFeedService>(),
            services.GetRequiredService<IInstallPlanService>(), Mock.Of<IUpdateService>(), fixture.Os.Object,
            messages ?? Mock.Of<IMessageBoxService>(), services.GetRequiredService<IEnvironmentProvider>(), fixture.Fs,
            Mock.Of<ILogService>(), Mock.Of<IWineRuntimeService>(), services.GetRequiredService<IGameProcessService>(),
            services.GetRequiredService<IInstallationStateService>());
    }

    [AvaloniaTest]
    [TestCase(false, ButtonResult.No)]
    [TestCase(true, ButtonResult.Cancel)]
    [TestCase(false, ButtonResult.Yes)]
    [TestCase(true, ButtonResult.Yes)]
    public async Task FirstOmniInstall_HomeExplainsRecoveryAndRespectsTheAnswer(bool keep, ButtonResult answer)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = keep;
        var messages = new Mock<IMessageBoxService>();
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(), It.IsAny<string>(),
            ButtonEnum.YesNo, Icon.Question, null, Avalonia.Controls.WindowStartupLocation.CenterOwner)).ReturnsAsync(answer);
        var home = await OpenHomeAsync(fixture, messages: messages.Object);
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        await home.UpdateRedux();

        messages.Verify(m => m.ShowMessageBoxAsOwnedAsync(It.Is<string>(title => title.Contains("Omni")),
            It.Is<string>(text => text.Contains(VERSION) && text.Contains("game drive") && text.Contains("MiB") &&
                text.Contains("saves") && text.Contains(keep ? "will keep" : "won't keep") && text.Contains("Settings") == !keep),
            ButtonEnum.YesNo, Icon.Question, null, Avalonia.Controls.WindowStartupLocation.CenterOwner), Times.Once);
        bool installed = answer == ButtonResult.Yes;
        Assert.That(home.LastInstallAttempt.InstallId, Is.EqualTo(fixture.Entry.Id));
        Assert.That(home.LastInstallAttempt.Description, Does.Contain($"stock to Omni {VERSION}"));
        if (installed)
            Assert.That(home.LastInstallAttempt.Description, Does.Contain("route=Stock"));
        Assert.That(fixture.Coordinator().HasCatalog(fixture.Install), Is.EqualTo(installed));
        Assert.That(fixture.Fs.File.Exists(BackupPath(fixture)), Is.EqualTo(installed && keep));
        AssertTree(fixture.Fs, fixture.Install, installed ? fixture.Target : fixture.Stock);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task PublicChannel_OfflineStartOrChangingProfilesKeepsTheInstalledBuild(bool offline)
    {
        Fixture fixture = Create();
        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        await fixture.Coordinator().ApplyAsync(fixture.Entry.Id, prepared,
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, prepared, CancellationToken.None), false, _ => { }, CancellationToken.None);
        var services = Services(fixture);
        var installs = services.GetRequiredService<IKsp2InstallService>();
        if (offline)
        {
            fixture.Transport.Setup(provider => provider.GetManifest(It.IsAny<FeedInfo>()))
                .ThrowsAsync(new HttpRequestException("No route to the mirror."));
        }
        else
        {
            var other = installs.AddInstall(At(fixture.Fs, fixture.StockRoot, Ksp2Install.KSP2_EXE_NAME), "Other");
            installs.SetActiveInstall(other.Id);
            fixture.Patch = fixture.Patch with { Version = "2.0.0.1.199", FullSource = null, Url = "https://fixture.test/old.patch" };
        }

        var home = await OpenHomeAsync(fixture, services);
        if (!offline)
        {
            home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
            installs.SetActiveInstall(fixture.Entry.Id);
            Dispatcher.UIThread.RunJobs();
        }
        home.RefreshMainButtonState();
        Assert.That(home.SelectedVersion?.Channel, Is.EqualTo("installed"));
        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Launch));
        Assert.That(home.MainButtonEnabled, Is.True);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task PublicChannel_HomeKeepsTheInstalledSnapshotUntilDowngradeIsSelected(bool staleRecipe)
    {
        Fixture fixture = Create();
        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        await fixture.Coordinator().ApplyAsync(fixture.Entry.Id, prepared,
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, prepared, CancellationToken.None), false, _ => { }, CancellationToken.None);
        string previous = staleRecipe ? "2.0.0.1.199" : "2.0.0.0.999";
        fixture.Patch = fixture.Patch with
        {
            Version = previous,
            Url = staleRecipe ? null : "https://fixture.test/previous.patch",
            FullSource = staleRecipe ? fixture.Patch.FullSource! with { ReleaseId = "previous", Version = previous } : null
        };

        var messages = new Mock<IMessageBoxService>();
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.IsAny<string>(),
            It.Is<string>(text => text.Contains(VERSION) && text.Contains(previous)),
            ButtonEnum.YesNo, Icon.Warning, null, Avalonia.Controls.WindowStartupLocation.CenterOwner))
            .ReturnsAsync(ButtonResult.No);
        var home = await OpenHomeAsync(fixture, messages: messages.Object);
        home.RefreshMainButtonState();
        Assert.That(home.SelectedVersion?.Channel, Is.EqualTo("installed"));
        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Launch));
        home.SelectedVersion = home.Versions.Single(version => version.Channel == CHANNEL);
        home.RefreshMainButtonState();
        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Downgrade));
        await home.UpdateRedux();
        messages.VerifyAll();
        Assert.That(home.InstallLogEntries, Is.Empty);
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.ReleaseId, Is.EqualTo(RELEASE_ID));
    }

    /// <summary>
    /// Home offers Update for another full-source identity sharing the installed version.
    /// </summary>
    /// <returns>The verification task.</returns>
    [AvaloniaTest]
    public async Task Delivery_GuiSameVersionTransition_OffersAndPublishesUpdate()
    {
        Fixture fixture = Create();
        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        await fixture.Coordinator().ApplyAsync(fixture.Entry.Id, prepared,
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, prepared, CancellationToken.None), false, _ => { }, CancellationToken.None);
        fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource! with { ReleaseId = "fixture-same-version-transition" } };
        var home = await OpenHomeAsync(fixture);
        Assert.That(home.SelectedVersion?.Channel, Is.EqualTo(CHANNEL));
        home.RefreshMainButtonState();
        Assert.That(home.MainButtonShown, Is.EqualTo(HomeTabViewModel.MainButtonState.Update));
        Assert.That(home.MainButtonEnabled, Is.True);
        await home.InstallRedux();
        Dispatcher.UIThread.RunJobs();
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.ReleaseId,
            Is.EqualTo("fixture-same-version-transition"), string.Join("\n", home.InstallLogEntries.Select(entry => entry.Text)));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// The actual Home install action uses recipe-aware feed planning and the production generation coordinator.
    /// </summary>
    /// <returns>The verification task.</returns>
    [AvaloniaTest]
    public async Task GuiHomeInstall_ConsumesFeedDescriptorThroughRealPreparation()
    {
        Fixture fixture = Create();
        IServiceProvider services = Services(fixture);
        var installs = services.GetRequiredService<IKsp2InstallService>();
        installs.TryLoadKsp2Install();
        var feed = new ManifestReleasesFeed(fixture.Transport.Object, Mock.Of<ILogService>(),
            At(fixture.Fs, fixture.Storage, "legacy-downloads"), fixture.Config.Feeds[0]);
        await feed.UpdateManifest();
        var feeds = services.GetRequiredService<IReleasesFeedService>();
        feeds.Add(feed);
        var messages = new Mock<IMessageBoxService>();
        messages.Setup(m => m.ShowMessageBoxAsOwnedAsync(It.Is<string>(title => title.Contains("Omni")),
            It.Is<string>(text => text.Contains(VERSION)), ButtonEnum.YesNo, Icon.Question, null,
            Avalonia.Controls.WindowStartupLocation.CenterOwner)).ReturnsAsync(ButtonResult.Yes);
        var home = new HomeTabViewModel(installs, fixture.Configuration.Object, feeds,
            services.GetRequiredService<IInstallPlanService>(), Mock.Of<IUpdateService>(), fixture.Os.Object,
            messages.Object, services.GetRequiredService<IEnvironmentProvider>(), fixture.Fs,
            Mock.Of<ILogService>(), Mock.Of<IWineRuntimeService>(), services.GetRequiredService<IGameProcessService>(),
            services.GetRequiredService<IInstallationStateService>());
        home.SelectedVersion = new GameVersionViewModel(feed.GetAllVersions().Single());
        var phases = new List<InstallPhaseProgress>();
        home.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(home.InstallPhase) && home.InstallPhase is { } phase)
                phases.Add(phase);
        };
        await home.InstallRedux();
        Dispatcher.UIThread.RunJobs();
        Assert.That(fixture.Coordinator().GetPublishedIdentity(fixture.Entry.Id)!.Version, Is.EqualTo(VERSION), string.Join("\n", home.InstallLogEntries.Select(entry => entry.Text)));
        int targetFiles = fixture.Target.Files.Count;
        Assert.That(phases.Any(phase => phase.Caption.StartsWith("Building game files", StringComparison.Ordinal) &&
            phase.Completed == targetFiles && phase.Total == targetFiles), Is.True);
        Assert.That(home.HasInstallPhase, Is.False);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// A list-time selected version cannot silently become a different version under the same release selector.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task FeedSelectionVersionChangedDuringPreparation_IsRejected()
    {
        Fixture fixture = Create();
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        var plan = new InstallPlan { FullSourceReleaseId = RELEASE_ID, FullSourceChannel = CHANNEL, FullSourceVersion = "2.0.0.1.199" };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await service.ApplyToFolder(plan, fixture.Install,
            _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None));
        Assert.That(fixture.Requests, Is.Empty, "Changed release selections must stop before artifact requests.");
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Schema-three full-source metadata cannot be consumed as a schema-one or schema-two legacy patch.
    /// </summary>
    /// <param name="schema">The older feed schema.</param>
    [TestCase(1), TestCase(2)]
    public void FullSourceDescriptorInLegacySchema_IsRejected(int schema)
    {
        Fixture fixture = Create();
        var manifest = fixture.Feed();
        manifest.SchemaVersion = schema;
        Assert.Throws<InvalidDataException>(() => ReleaseManifestValidator.Validate(manifest));
    }
}
