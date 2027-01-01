using System.Net;
using System.Reflection;
using System.Text;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Tests.Services.Install;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Feeds;

/// <summary>
/// Production online authority transport and credential boundaries using injected HTTP responses.
/// </summary>
public partial class FullSourceFeedTransportTest
{
    /// <summary>
    /// HTTPS artifact transport rejects a final redirect to plaintext before accepting its body.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task Review_HttpsArtifactRedirectToHttp_IsRejected()
    {
        var handler = new Handler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1]),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://publisher.test/pack.bin")
            }
        };
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            using var response = await Service(handler).DownloadFileAsync(new FeedInfo(),
                "https://publisher.test/pack.bin", 0, CancellationToken.None);
        });
    }

    /// <summary>
    /// Branch launchers read the separate internal recipe file while retaining the configured legacy path.
    /// </summary>
    /// <param name="legacy">The configured legacy filename.</param>
    /// <param name="recipe">The effective recipe filename.</param>
    /// <returns>The transport verification task.</returns>
    [TestCase("Manifest.Develop.json", "Manifest.Develop.v3.json")]
    [TestCase("Manifest.Next.json", "Manifest.Next.v3.json")]
    [TestCase("manifest-mr.json", "manifest-mr.v3.json")]
    [TestCase("manifest-beta.json", "manifest-beta.json")]
    public async Task InternalRecipeFeed_UsesSeparateFileWithoutChangingConfiguration(string legacy, string recipe)
    {
        var configured = new FeedInfo { Repository = "https://github.com/example/review", Filename = legacy, Token = "fixture-token" };
        var handler = new Handler();
        var respond = handler.Respond;
        handler.Respond = request =>
        {
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo($"/repos/example/review/contents/{recipe}"));
            return respond(request);
        };
        await Service(handler).GetTrustedManifestAsync(configured, CancellationToken.None);
        Assert.That(configured.Filename, Is.EqualTo(legacy));
        Assert.That(configured.SnapshotAuthority().Filename, Is.EqualTo(recipe));
        Assert.That(configured.HasSameAuthority(configured.SnapshotAuthority()), Is.True);
    }

    [Test]
    public async Task LegacyPrivateFeed_AddsInternalToTheGuiChannelList()
    {
        var configured = new FeedInfo { Repository = "example/testing", Filename = "Manifest.Develop.json", Token = "fixture-token" };
        var handler = new Handler
        {
            Respond = request =>
            {
                Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo("/repos/example/testing/contents/Manifest.Develop.v3.json"));
                Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo("fixture-token"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"schemaVersion":3,"channel":"internal","generatedAt":"2026-10-14T00:00:00Z","patches":[]}""")
                };
            }
        };
        var feed = new ManifestReleasesFeed(Service(handler), Mock.Of<ILogService>(), "downloads", configured);
        var channels = new ReleasesFeedService();
        Assert.That(await feed.UpdateManifest(), Is.True, feed.LastUpdateException?.Message);
        channels.Add(feed);
        Assert.That(channels.ReleasesFeed.Keys, Does.Contain("internal"));
        Assert.That(configured.Repository, Is.EqualTo("example/testing"));
    }

    private class Handler : HttpMessageHandler
    {
        internal Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"schemaVersion\":3,\"channel\":\"beta\",\"generatedAt\":\"2026-10-14T00:00:00Z\",\"patches\":[]}")
        };

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Respond(request));
        }
    }

    private static ManifestReleasesFeedProviderService Service(HttpMessageHandler handler,
        Func<TimeSpan, CancellationToken, Task>? delay = null, PatchDownloadSource source = PatchDownloadSource.R2,
        TimeSpan? idleTimeout = null, IOperatingSystemService? os = null)
    {
        var assembly = new Mock<IAssemblyService>();
        assembly.Setup(service => service.GetName()).Returns(new AssemblyName("Fixture") { Version = new Version(1, 0) });
        var configuration = new Mock<ILauncherConfigService>();
        configuration.SetupGet(service => service.Config).Returns(new LauncherConfig { PatchDownloadSource = source });
        return new ManifestReleasesFeedProviderService(assembly.Object, configuration.Object, Mock.Of<ILogService>(), handler, operatingSystem: os)
        {
            RetryDelayAsync = delay ?? Task.Delay,
            MetadataIdleTimeout = idleTimeout
        };
    }

    [Test]
    public async Task ExhaustedMetadataTimeoutOffersDownloadRetryInsteadOfReportingCancellation()
    {
        int attempts = 0;
        var handler = new Handler
        {
            Respond = _ =>
            {
                attempts++;
                throw new TaskCanceledException("Timed out waiting for the release feed.", new TimeoutException());
            }
        };
        var provider = Service(handler, (_, _) => Task.CompletedTask);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.GetTrustedManifestAsync(LoopbackFeed(), CancellationToken.None));
        Assert.That(attempts, Is.EqualTo(7));
        Assert.That(InstallWorkflow.RecoveryMessage(failure!), Does.Contain("retry").And.Not.Contain("reinstall"));
    }

    [Test]
    public async Task StalledMetadataBody_RetriesWithoutWaitingForCallerCancellation()
    {
        var stream = new Mock<Stream>();
        stream.SetupGet(s => s.CanRead).Returns(true);
        stream.Setup(s => s.ReadAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Memory<byte> _, CancellationToken token) =>
            {
                await Task.Delay(Timeout.Infinite, token).WaitAsync(TimeSpan.FromSeconds(3));
                return 0;
            });
        int attempts = 0;
        var handler = new Handler();
        var valid = handler.Respond;
        handler.Respond = request => ++attempts == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream.Object) }
            : valid(request);
        var provider = Service(handler, (_, _) => Task.CompletedTask, idleTimeout: TimeSpan.FromMilliseconds(100));
        await provider.GetTrustedManifestAsync(LoopbackFeed(), CancellationToken.None);
        Assert.That(attempts, Is.EqualTo(2));
    }

    /// <summary>
    /// Exhaust the retry budget even when a truncated response already contains a complete JSON object.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task TruncatedManifest_StopsAfterSixScheduledRetries()
    {
        var delays = new List<TimeSpan>();
        int attempts = 0;
        var handler = new Handler();
        var valid = handler.Respond;
        handler.Respond = request =>
        {
            attempts++;
            var response = valid(request);
            response.Content.Headers.ContentLength += 1;
            return response;
        };
        var provider = Service(handler, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var failure = await Assert.ThrowsAsync<HttpIOException>(() =>
            provider.GetTrustedManifestAsync(LoopbackFeed(), CancellationToken.None));
        Assert.That(failure!.HttpRequestError, Is.EqualTo(HttpRequestError.ResponseEnded));
        Assert.That(attempts, Is.EqualTo(7));
        Assert.That(delays.Select(delay => delay.TotalSeconds), Is.EqualTo(new[] { 1, 5, 10, 30, 60, 120 }));
    }

    /// <summary>
    /// The install bar counts down each retry while keeping its file counter and restoring the active phase.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task InterruptedManifest_ShowsCountdownThenRestoresProgress()
    {
        var time = new InstallProgressClockTest.ManualTime();
        var events = new List<LogMessage>();
        var samples = new List<InstallPhaseProgress>();
        var language = new Mock<ILocalizationService>();
        language.SetupGet(loc => loc.Culture).Returns(System.Globalization.CultureInfo.GetCultureInfo("de"));
        language.Setup(loc => loc.Format("Install.Progress.ManifestRetry", It.IsAny<object[]>()))
            .Returns((string _, object[] values) => $"In {values[2]}s erneut versuchen ({values[0]}/{values[1]})");
        using var clock = InstallProgressLocalization.CreateClock(events.Add, samples.Add, language.Object, time);
        using var context = clock.Enter();
        language.Setup(loc => loc.Format("Install.Progress.CaptionCountWithUnit", It.IsAny<object[]>()))
            .Returns("Prüfung (7/12 Dateien)");
        using var activity = clock.TrackCount("Checking", 12, "files", () => 7);
        var original = samples[^1];
        int attempts = 0;
        var handler = new Handler();
        var valid = handler.Respond;
        handler.Respond = request => ++attempts <= 2
            ? throw new HttpRequestException(HttpRequestError.ConnectionError)
            : valid(request);
        var provider = Service(handler, (delay, _) =>
        {
            Assert.That(samples[^1].Caption, Does.Contain($"{attempts}/6").And.Contain($"{delay.TotalSeconds}s"));
            if (attempts == 2)
            {
                time.AdvanceMilliseconds(2400);
                Assert.That(samples[^1].Caption, Does.Contain("2/6").And.Contain("3s"));
                Assert.That(samples[^1].Completed, Is.EqualTo(7));
                Assert.That(samples[^1].Total, Is.EqualTo(12));
                Assert.That(samples[^1].IsStalled, Is.False);
            }
            return Task.CompletedTask;
        });

        await provider.GetTrustedManifestAsync(LoopbackFeed(), CancellationToken.None);
        Assert.That(samples[^1], Is.EqualTo(original));
        Assert.That(events, Has.Count.EqualTo(3));
        Assert.That(events[^1].English, Does.Contain("2/6 in 5s"));
        Assert.That(events[^1].Localized, Is.EqualTo("In 5s erneut versuchen (2/6)"));
    }

    /// <summary>
    /// Cancellation while waiting for a retry must not issue another GET.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task InterruptedManifest_CancelDuringBackoff_StopsImmediately()
    {
        int attempts = 0;
        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(_ => { }, samples.Add, new InstallProgressClockTest.ManualTime());
        using var context = clock.Enter();
        clock.Milestone("Verifying", () => { });
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler
        {
            Respond = _ =>
            {
                attempts++;
                throw new HttpRequestException(HttpRequestError.ConnectionError);
            }
        };
        var provider = Service(handler, (_, ct) =>
        {
            Assert.That(samples[^1].Caption, Does.Contain("1/6"));
            Assert.That(ct, Is.EqualTo(cancellation.Token));
            cancellation.Cancel();
            return Task.Delay(Timeout.Infinite, ct);
        });
        Assert.That(async () => await provider.GetTrustedManifestAsync(LoopbackFeed(), cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(attempts, Is.EqualTo(1));
        Assert.That(samples[^1].Caption, Is.EqualTo("Verifying"));
    }

    /// <summary>
    /// Never retry validation failures or downgrade to stale data after an interrupted request.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task InterruptedManifest_RejectsInvalidRetryWithoutFurtherRequests()
    {
        int attempts = 0;
        var handler = new Handler
        {
            Respond = _ => ++attempts == 1
                ? throw new HttpRequestException(HttpRequestError.ResponseEnded)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"schemaVersion":3,"schemaVersion":3}""")
                }
        };
        var provider = Service(handler, (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.GetTrustedManifestAsync(LoopbackFeed(), CancellationToken.None));
        Assert.That(attempts, Is.EqualTo(2));
    }

    /// <summary>
    /// A configured HTTPS authority supplies provenance independently of cached artifact digests.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task HttpsConfiguredAuthority_ReturnsFreshNonsecretProvenance()
    {
        int calls = 0;
        var handler = new Handler();
        var original = handler.Respond;
        handler.Respond = request =>
        {
            calls++;
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo("https://publisher.test/manifest-beta.json"));
            Assert.That(request.Headers.Authorization, Is.Null);
            return original(request);
        };
        var service = Service(handler);
        var feed = new FeedInfo { R2ManifestUrl = "https://publisher.test/manifest-beta.json", Token = "fixture-secret" };
        TrustedReleaseManifest first = await service.GetTrustedManifestAsync(feed, CancellationToken.None);
        await service.GetTrustedManifestAsync(feed, CancellationToken.None);
        Assert.That(first.Authority, Is.EqualTo("online-https:https://publisher.test/manifest-beta.json"));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// HTTP and embedded-credential configuration cannot authorize full-source releases.
    /// </summary>
    /// <param name="url">The insecure configured authority.</param>
    /// <returns>The verification task.</returns>
    [TestCase("http://publisher.test/feed.json"), TestCase("https://user:password@publisher.test/feed.json")]
    public async Task InsecureAuthority_IsRejectedBeforeTransport(string url)
    {
        var handler = new Handler { Respond = _ => throw new AssertionException("Transport must not run.") };
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Service(handler).GetTrustedManifestAsync(new FeedInfo { R2ManifestUrl = url }, CancellationToken.None));
    }

    /// <summary>
    /// Metadata redirects leaving HTTPS do not retain release authority.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task HttpRedirect_IsRejected()
    {
        var handler = new Handler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}"),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://publisher.test/feed.json")
            }
        };
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Service(handler).GetTrustedManifestAsync(new FeedInfo { R2ManifestUrl = "https://publisher.test/feed.json" }, CancellationToken.None));
    }

    /// <summary>
    /// Duplicate metadata fields and excessive declared lengths are rejected.
    /// </summary>
    /// <param name="oversized">True to inject an excessive length, false to inject repeated fields.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false), TestCase(true)]
    public async Task MalformedOrOversizedFeed_IsRejected(bool oversized)
    {
        var handler = new Handler
        {
            Respond = _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"schemaVersion\":3,\"schemaVersion\":3}", Encoding.UTF8)
                };
                if (oversized)
                    response.Content.Headers.ContentLength = 64 * 1024 * 1024 + 1;
                return response;
            }
        };
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Service(handler).GetTrustedManifestAsync(new FeedInfo { R2ManifestUrl = "https://publisher.test/feed.json" }, CancellationToken.None));
    }

    /// <summary>
    /// A GitHub token goes only to the configured repository's asset API, never arbitrary publisher URLs.
    /// </summary>
    /// <param name="url">The requested download location.</param>
    /// <param name="authenticated">True only for the configured GitHub asset API.</param>
    /// <param name="repository">The configured GitHub repository.</param>
    /// <returns>The verification task.</returns>
    [TestCase("https://publisher.test/pack.bin", false, "fixture/authority")]
    [TestCase("https://api.github.com/repos/another/repository/releases/assets/1", false, "fixture/authority")]
    [TestCase("http://api.github.com/repos/fixture/authority/releases/assets/1", false, "fixture/authority")]
    [TestCase("https://api.github.com/repos/fixture/authority/releases/assets/1", true, "https://github.com/fixture/authority")]
    [TestCase("https://api.github.com/repos/fixture/authority/releases/assets/1", true, "fixture/authority")]
    public async Task AssetDownload_RestrictsAuthorizationHeader(string url, bool authenticated, string repository)
    {
        var handler = new Handler
        {
            Respond = request =>
            {
                Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo(authenticated ? "fixture-secret" : null));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
            }
        };
        using var response = await Service(handler).DownloadFileAsync(new FeedInfo
        {
            Repository = repository, Token = "fixture-secret"
        }, url, 0, CancellationToken.None);
        Assert.That(response.IsSuccessStatusCode, Is.True);
    }

    /// <summary>
    /// The configured GitHub content authority uses its token only on the API request.
    /// </summary>
    /// <param name="repository">The configured GitHub repository.</param>
    /// <returns>The verification task.</returns>
    [TestCase("https://github.com/fixture/authority")]
    [TestCase("fixture/authority")]
    public async Task ConfiguredGitHubAuthority_UsesExpectedRepositoryContentApi(string repository)
    {
        var handler = new Handler();
        var original = handler.Respond;
        handler.Respond = request =>
        {
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo("https://api.github.com/repos/fixture/authority/contents/manifest-beta.json?ref=main"));
            Assert.That(request.Headers.Authorization!.Parameter, Is.EqualTo("fixture-secret"));
            return original(request);
        };
        var trusted = await Service(handler).GetTrustedManifestAsync(new FeedInfo
        {
            Repository = repository, Filename = "manifest-beta.json", Token = "fixture-secret"
        }, CancellationToken.None);
        Assert.That(trusted.Authority, Does.Not.Contain("fixture-secret").And.StartWith("online-https:"));
    }
}
