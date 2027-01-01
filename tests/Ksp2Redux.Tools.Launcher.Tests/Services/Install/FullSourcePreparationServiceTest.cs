using System.IO.Abstractions;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Game;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Steam;
using Ksp2Redux.Tools.Launcher.Tests.Transactions;
using Ksp2Redux.Tools.Tests;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Testably.Abstractions;
using Testably.Abstractions.Testing;
using Storefront = Ksp2Redux.Tools.Launcher.Models.Distribution;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

/// <summary>
/// Configured-authority release preparation, exact reconstruction and coordinator behavior on disposable roots.
/// </summary>
public partial class FullSourcePreparationServiceTest
{
    private class InterruptedDownload(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        private bool _readOnce;

        /// <inheritdoc />
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_readOnce)
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
            _readOnce = true;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 100)], cancellationToken);
        }
    }

    private const string BUNDLE = "KSP2_x64_Data/StreamingAssets/aa/content.bundle";
    private const string WEM = "KSP2_x64_Data/StreamingAssets/Audio/GeneratedSoundBanks/Windows/media.wem";
    private const string SHARED = "KSP2_x64_Data/Plugins/shared.bin";
    private const string RELEASE_ID = "fixture-release-two";
    private const string CHANNEL = "beta";
    private const string VERSION = "2.0.0.1.200";
    private const string AUTHORITY = "fixture:explicitly-injected-trusted-test-authority";

    private class Fixture
    {
        internal readonly IFileSystem Fs;
        internal readonly string Root;
        internal readonly string Install;
        internal readonly string Storage;
        internal string Artifact;
        internal FullPlayerProbeBinding? FullPlayer;
        internal readonly string StockRoot;
        internal readonly StockBaselineManifest Stock;
        internal readonly StockBaselineManifest Target;
        internal readonly Ksp2InstallEntry Entry;
        internal readonly LauncherConfig Config;
        internal readonly Mock<ILauncherConfigService> Configuration = new();
        internal readonly Mock<IManifestReleasesFeedProviderService> Transport = new();
        internal readonly Mock<ISteamDepotDownloader> Steam = new();
        internal readonly Mock<IOperatingSystemService> Os = new();
        internal readonly Mock<IDiskSpaceService> Space = new();
        internal readonly FullSourcePreparationService Preparation;
        internal readonly PatchDownloadService Downloads;
        internal readonly IManifestReleasesFeedProviderService Provider;
        internal ReleasePatch Patch;
        internal bool Offline;
        internal string FeedChannel = CHANNEL;
        internal ReleaseManifest? SuppliedFeed;
        internal bool DescriptorsOffline;
        internal readonly Dictionary<string, byte[]> Descriptors = [];
        internal readonly List<string> DescriptorReads = [];
        internal Func<string, long, CancellationToken, HttpResponseMessage>? ResponseOverride;
        internal readonly List<(string Url, long Offset)> Requests = [];

        internal Fixture(IFileSystem fs, string root, string stockRoot, StockBaselineManifest stock,
            StockBaselineManifest target, string artifact, ReleaseRecipePublication publication,
            Func<ILauncherConfigService, IManifestReleasesFeedProviderService>? providerFactory = null,
            FullPlayerProbeBinding? fullPlayer = null, bool initializeStock = true,
            ReleaseManifest? suppliedFeed = null, ReleasePatch? suppliedPatch = null, bool seedUserFile = true,
            string? storage = null)
        {
            if (fullPlayer is not null && suppliedFeed is not null)
                throw new ArgumentException("Select diagnostic binding or supplied production publisher metadata.");
            Fs = fs;
            Root = root;
            Stock = stock;
            Target = target;
            Artifact = artifact;
            FullPlayer = fullPlayer;
            StockRoot = stockRoot;
            Install = At(fs, root, "game");
            Storage = storage ?? At(fs, root, "launcher");
            fs.Directory.CreateDirectory(Storage);
            if (initializeStock)
                CopyTree(fs, stockRoot, Install, stock);
            if (fullPlayer is not null)
                fs.File.Copy(fullPlayer.ArchivePath, At(fs, Install, "uninstall.zip"), false);
            if (seedUserFile)
                Put(fs, Install, "mods/user.txt", Encoding.UTF8.GetBytes("unknown user bytes retained"));
            Entry = new Ksp2InstallEntry { ExePath = At(fs, Install, Ksp2Install.KSP2_EXE_NAME), Name = "Fixture", KeepStockBackup = true };
            var feed = new FeedInfo { Repository = "https://github.com/fixture/release-authority", Filename = "manifest-beta.json" };
            Config = new LauncherConfig { Ksp2Installs = [Entry], Feeds = [feed], ActiveKsp2InstallId = Entry.Id };
            Configuration.SetupGet(service => service.Config).Returns(Config);
            Configuration.Setup(service => service.GetLocalStorageDirectory()).Returns(Storage);
            Configuration.Setup(service => service.TrySave()).Returns(true);
            Os.Setup(service => service.IsWindows()).Returns(true);
            Space.Setup(service => service.GetAvailableFreeSpace(It.IsAny<string>())).Returns((string path) =>
                fullPlayer is null ? long.MaxValue : fs.DriveInfo.New(fs.Path.GetPathRoot(path)!).AvailableFreeSpace);
            var pipeline = new ReleaseRecipePipeline(fs, fs is MockFileSystem ? _ => { } : null);
            SuppliedFeed = suppliedFeed;
            Patch = suppliedFeed is not null ? suppliedPatch ?? throw new ArgumentException("A supplied feed requires its selected patch.") :
                pipeline.CreateFeedEntry(artifact, publication, fullPlayer?.ReleaseId ?? RELEASE_ID,
                fullPlayer?.Channel ?? CHANNEL, fullPlayer?.Version ?? VERSION,
                "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
                [new FullSourceBaselineDefinition(stock.ToJson(), [])], DateTime.UtcNow);
            Transport.Setup(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()))
                .Returns((FeedInfo _, CancellationToken ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (Offline)
                        throw new HttpRequestException("Injected fixture authority is offline.");
                    // Clone each fetch so mutations cannot turn a prior local object into authority.
                    return Task.FromResult(new TrustedReleaseManifest(JsonSerializer.Deserialize<ReleaseManifest>(
                        JsonSerializer.SerializeToUtf8Bytes(Published()))!, AUTHORITY));
                });
            Transport.Setup(service => service.GetDescriptorAsync(It.IsAny<FeedInfo>(), It.IsAny<FullSourceReleaseReference>(), It.IsAny<CancellationToken>()))
                .Returns((FeedInfo _, FullSourceReleaseReference reference, CancellationToken ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (Offline || DescriptorsOffline)
                        throw new HttpRequestException("Injected fixture descriptor is offline.");
                    DescriptorReads.Add(reference.ReleaseId);
                    return Task.FromResult(reference.Read(Descriptors[reference.DescriptorSha256]));
                });
            Transport.Setup(service => service.GetManifest(It.IsAny<FeedInfo>())).ReturnsAsync(() => Published());
            Transport.Setup(service => service.DownloadFileAsync(It.IsAny<FeedInfo>(), It.IsAny<string>(),
                    It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns((FeedInfo _, string url, long offset, CancellationToken ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    lock (Requests)
                    {
                        Requests.Add((url, offset));
                    }
                    return Task.FromResult(ResponseOverride?.Invoke(url, offset, ct) ?? Response(url, offset));
                });
            Provider = providerFactory?.Invoke(Configuration.Object) ?? Transport.Object;
            Downloads = new PatchDownloadService(fs, Provider, Mock.Of<ILogService>(), Space.Object);
            Preparation = new FullSourcePreparationService(fs, Configuration.Object, Provider, Downloads,
                () => Steam.Object, new ZipFileService(fs), Space.Object, Os.Object, fs is MockFileSystem ? _ => { } : null);
        }

        internal ReleaseManifest Feed() => SuppliedFeed ?? new() { SchemaVersion = 3, Channel = FullPlayer?.Channel ?? FeedChannel, GeneratedAt = DateTime.UtcNow, Patches = [Patch] };

        // Serve releases the way the uploader publishes them. A supplied feed stays as given, which covers
        // the inline descriptors of older feeds.
        internal ReleaseManifest Published() => SuppliedFeed ?? Feed() with { SchemaVersion = 4, Patches = [Host(Patch)] };

        internal ReleasePatch Host(ReleasePatch patch)
        {
            if (patch.FullSource is null)
                return patch;
            var (entry, json) = FullSourceReleaseReference.Create(patch, "https://fixture.test/build/descriptor.json",
                "https://fixture-backup.test/build/descriptor.json");
            Descriptors[entry.Omni!.DescriptorSha256] = json;
            return entry;
        }

        internal FullSourceInstallationService Coordinator(Action<string, bool>? fault = null,
            Action<string, bool>? engineFault = null, IBootConfigSettingsService? bootConfig = null,
            IGameProcessService? gameProcesses = null) => new(Fs,
            Configuration.Object, new ZipFileService(Fs), Space.Object, Preparation, Os.Object, Mock.Of<ILogService>(),
            gameProcesses ?? Mock.Of<IGameProcessService>(), new InstallFileLockService(Fs, Os.Object), fault,
            new InstallTransactionEngine(Fs, Space.Object.GetAvailableFreeSpace, engineFault,
                validateFileStreams: Fs is MockFileSystem ? _ => { } : null), bootConfig);

        internal HttpResponseMessage Response(string url, long offset, string? artifactRoot = null, string? filename = null)
        {
            filename ??= new Uri(url).Segments.Last();
            Stream input = Fs.File.OpenRead(At(Fs, artifactRoot ?? Artifact, filename));
            long length = input.Length;
            input.Position = offset;
            var response = new HttpResponseMessage(offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(input)
            };
            response.Content.Headers.ContentLength = length - offset;
            if (offset > 0)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, length - 1, length);
            return response;
        }
    }

    [TestCase(null)]
    [TestCase(@"C:\")]
    [TestCase(@"\\server\share\original")]
    [TestCase(@"Z:\disconnected\stock")]
    public async Task MissingRepairInputsRequestStockAndRetryVerifiesSelectedFolder(string? invalidSource)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var definition = new FullSourceBaselineDefinition(fixture.Stock.ToJson(), []);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        fixture.Entry.StockSourceFolder = invalidSource ?? fixture.Install;
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.SelectBaselineAsync([definition], CancellationToken.None, installationId: fixture.Entry.Id));
        Assert.That(failure.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        fixture.Entry.StockSourceFolder = fixture.StockRoot;
        var source = await fixture.Preparation.SelectBaselineAsync([definition], CancellationToken.None, installationId: fixture.Entry.Id);
        Assert.That(source.Root, Is.EqualTo(fixture.StockRoot));
        fixture.Steam.VerifyNoOtherCalls();
    }

    [Test]
    public async Task InvalidSavedFolderDoesNotBlockACompleteVerifiedCache()
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        var definition = new FullSourceBaselineDefinition(fixture.Stock.ToJson(), []);
        var cached = await fixture.Preparation.SelectBaselineAsync([definition], CancellationToken.None, installationId: fixture.Entry.Id);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        fixture.Entry.StockSourceFolder = @"C:\";

        var recovered = await fixture.Preparation.SelectBaselineAsync([definition], CancellationToken.None, installationId: fixture.Entry.Id);
        Assert.That(recovered.Root, Is.EqualTo(cached.Root));
        fixture.Steam.VerifyNoOtherCalls();
    }

    [TestCase(Storefront.Epic)]
    [TestCase(Storefront.Portable)]
    [TestCase(Storefront.Steam)]
    public async Task MissingOriginalStockOnlyOffersACompatibleDownload(Storefront storefront)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = false;
        using var input = InstallPlanService.OpenEmbeddedPrepatch(storefront == Storefront.Epic ? "Epic" : "Steam");
        using var zip = new ZipFileService(fixture.Fs).NewArchive(input, ZipArchiveMode.Read, true);
        using var metadata = zip.GetEntry("manifest.json")!.Open();
        var executable = JsonSerializer.Deserialize<PatchManifest>(metadata)!.Operations
            .Single(operation => operation.FileName == Ksp2Install.KSP2_EXE_NAME);
        var hash = storefront == Storefront.Portable ? executable.FinalHash : executable.OriginalHash;
        var contract = new StockBaselineManifest("fixture", "original",
            [new StockBaselineFile(Ksp2Install.KSP2_EXE_NAME, 10, Convert.ToHexString(hash!))]);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await fixture.Preparation.SelectBaselineAsync(
            [new FullSourceBaselineDefinition(contract.ToJson(), [])], CancellationToken.None, installationId: fixture.Entry.Id));
        Assert.That(failure.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        Assert.That(failure.Message, Does.Contain(storefront.ToString()).IgnoreCase);
        Assert.That(failure.Message.Contains("Steam"), Is.EqualTo(storefront == Storefront.Steam));
        Assert.That(failure.Data["StockFolderOnly"] is true, Is.EqualTo(storefront != Storefront.Steam));
        fixture.Steam.VerifyNoOtherCalls();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ColdRepair_UsesChosenStorefrontWhenTheInstalledExecutableCannotSupplyItsLength(bool pending)
    {
        var fixture = Create();
        var fs = fixture.Fs;
        var profile = fixture.Entry;
        profile.KeepStockBackup = false;
        if (pending)
            fs.File.Delete(profile.ExePath);
        else
            fs.File.WriteAllText(profile.ExePath, "different Omni executable");

        // The publisher lists Steam. Only the separate Epic folder has the original Epic length.
        const string exe = Ksp2Install.KSP2_EXE_NAME;
        byte[] epic = "epic original"u8.ToArray();
        byte[] epicPlugin = "epic plugin"u8.ToArray();
        byte[] portable = "normalized"u8.ToArray();
        byte[] steam = fs.File.ReadAllBytes(At(fs, fixture.StockRoot, exe));
        var prepatch = new StockBaselineManifest("common", "fixture", fixture.Stock.Files.Select(file =>
            file.Path == exe ? file with { Sha256 = Digest(portable), Length = portable.Length } : file), fixture.Stock.Directories);
        var resources = new Dictionary<string, string>();
        foreach (string store in new[] { "Steam", "Epic", "Portable" })
        {
            using Stream package = InstallPlanService.OpenEmbeddedPrepatch(store);
            resources[store] = Convert.ToHexString(SHA256.HashData(package));
        }
        var descriptor = fixture.Patch.FullSource! with
        {
            PrepatchResources = resources, PrepatchManifest = prepatch.ToJson(), PrepatchManifestSha256 = Digest(prepatch.ToJson())
        };

        // Supply small test file hashes for the two embedded storefront packages.
        var zip = new Mock<IZipFileService>();
        zip.Setup(service => service.NewArchive(It.IsAny<Stream>(), ZipArchiveMode.Read, true)).Returns(
            (Stream input, ZipArchiveMode _, bool _) =>
            {
                string digest = Convert.ToHexString(SHA256.HashData(input));
                var manifest = new PatchManifest();
                if (digest != resources["Portable"])
                    manifest.Operations.Add(new PatchOperation
                    {
                        Action = PatchOperation.PatchAction.Patch, FileName = exe,
                        OriginalHash = SHA256.HashData(digest == resources["Steam"] ? steam : epic),
                        FinalHash = SHA256.HashData(portable)
                    });
                if (digest == resources["Epic"])
                    manifest.Operations.Add(new PatchOperation
                    {
                        Action = PatchOperation.PatchAction.Patch, FileName = SHARED,
                        OriginalHash = SHA256.HashData(epicPlugin)
                    });
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(manifest);
                var metadata = new Mock<IZipArchiveEntry>();
                metadata.SetupGet(entry => entry.Length).Returns(json.Length);
                metadata.Setup(entry => entry.Open()).Returns(() => new MemoryStream(json));
                return Mock.Of<IZipArchive>(archive => archive.GetEntry("manifest.json") == metadata.Object);
            });
        var preparation = new FullSourcePreparationService(fs, fixture.Configuration.Object, fixture.Provider,
            fixture.Downloads, () => fixture.Steam.Object, zip.Object, fixture.Space.Object, fixture.Os.Object, _ => { });
        Task<(FullSourcePreparationService.RecipeSource Source, string Distribution)> SelectAsync() =>
            preparation.SelectPrepatchOriginalAsync(descriptor, prepatch, null, CancellationToken.None, installationId: profile.Id);
        void Choose(string path)
        {
            if (pending)
                profile.PendingStockSourceFolder = path;
            else
                profile.StockSourceFolder = path;
        }

        string linked = At(fs, fixture.Root, "linked");
        fs.Directory.CreateSymbolicLink(linked, fixture.StockRoot);
        fs.File.WriteAllBytes(At(fs, fixture.StockRoot, exe), epic);
        fs.File.WriteAllBytes(At(fs, fixture.StockRoot, SHARED), epicPlugin);
        Choose(linked);
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => SelectAsync());
        Assert.That(refused.Data["MissingStockSource"], Is.EqualTo(profile.Id));
        Choose(fixture.StockRoot);
        fs.File.WriteAllBytes(At(fs, fixture.StockRoot, exe), new byte[epic.Length]);
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => SelectAsync());
        Assert.That(mismatch.Data["MissingStockSource"], Is.EqualTo(profile.Id));
        fs.File.WriteAllBytes(At(fs, fixture.StockRoot, exe), epic);
        var (source, distribution) = await SelectAsync();
        Assert.That(distribution, Is.EqualTo("Epic"));
        Assert.That(source.Root, Is.EqualTo(fixture.StockRoot));
        Assert.That(source.Contract.Files.Single(file => file.Path == exe).Sha256, Is.EqualTo(Digest(epic)));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, "uninstall.zip")), Is.False);

        // A linked directory in another profile must not prevent recovery from a healthy donor.
        profile.PendingStockSourceFolder = null;
        profile.StockSourceFolder = null;
        fs.File.WriteAllBytes(profile.ExePath, steam);
        string donor = At(fs, fixture.Root, "other");
        Put(fs, donor, exe, epic);
        fs.Directory.CreateSymbolicLink(At(fs, donor, "KSP2_x64_Data"), At(fs, fixture.StockRoot, "KSP2_x64_Data"));
        fixture.Config.Ksp2Installs.Add(new Ksp2InstallEntry { ExePath = At(fs, donor, exe) });
        var (_, recovered) = await SelectAsync();
        Assert.That(recovered, Is.EqualTo("Steam"));
    }

    private static Fixture Create(IFileSystem? fileSystem = null, string root = @"C:\preparation-fixture", string? storage = null,
        bool legacyGame = false, params string[] targetAdditions)
    {
        IFileSystem fs = fileSystem ?? new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        string stockRoot = At(fs, root, "frozen-stock");
        string targetRoot = At(fs, root, "frozen-target");
        var stockFiles = new Dictionary<string, byte[]>
        {
            [Ksp2Install.KSP2_EXE_NAME] = Encoding.UTF8.GetBytes("fixture original executable"),
            ["KSP2_x64_Data/boot.config"] = Encoding.UTF8.GetBytes("fixture=stock\r\n"),
            [BUNDLE] = Enumerable.Range(0, 262144).Select(index => (byte)(index * 13)).ToArray(),
            [WEM] = Encoding.UTF8.GetBytes("fixture-original-encoded-media"),
            [SHARED] = Encoding.UTF8.GetBytes("fixture shared plugin")
        };
        if (legacyGame)
            stockFiles.Add("KSP2_x64_Data/Managed/Assembly-CSharp.dll", "stock assembly"u8.ToArray());
        var targetFiles = stockFiles.ToDictionary(pair => pair.Key, pair => (byte[])pair.Value.Clone());
        foreach (string path in targetAdditions)
            targetFiles.Add(path, "published bytes"u8.ToArray());
        targetFiles[BUNDLE][131072] ^= 63;
        targetFiles[WEM] = Encoding.UTF8.GetBytes("fixture-new-encoded-media");
        StockBaselineManifest stock = PutManifest(fs, stockRoot, "fixture-original-storefront", stockFiles);
        StockBaselineManifest target = PutManifest(fs, targetRoot, RELEASE_ID, targetFiles);
        string artifact = At(fs, root, "artifact");
        var pipeline = new ReleaseRecipePipeline(fs, fs is MockFileSystem ? _ => { } : null);
        ReleaseRecipePublication publication = pipeline.Publish(targetRoot, target,
            [new ReleaseRecipeSourceTree(stockRoot, stock, stock.Files.Select(file =>
                new ReleaseRecipeSource(file.Path, BundleRecipeSourceKind.RawFile)).ToArray())], artifact);
        return new Fixture(fs, root, stockRoot, stock, target, artifact, publication, storage: storage);
    }

    private static StockBaselineManifest PutManifest(IFileSystem fs, string root, string identity, Dictionary<string, byte[]> files)
    {
        foreach (var file in files)
        {
            Put(fs, root, file.Key, file.Value);
        }
        fs.Directory.CreateDirectory(At(fs, root, "empty"));
        return new StockBaselineManifest(identity, "explicit disposable fixture, not production authentication",
            files.Select(file => new StockBaselineFile(file.Key, file.Value.Length, Digest(file.Value))), ["empty"]);
    }

    private static void Put(IFileSystem fs, string root, string path, byte[] bytes)
    {
        string destination = At(fs, root, path);
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(destination)!);
        fs.File.WriteAllBytes(destination, bytes);
    }

    private static void CopyTree(IFileSystem fs, string source, string destination, StockBaselineManifest manifest)
    {
        foreach (var directory in manifest.Directories)
        {
            fs.Directory.CreateDirectory(At(fs, destination, directory));
        }
        foreach (var file in manifest.Files)
        {
            string path = At(fs, destination, file.Path);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path)!);
            fs.File.Copy(At(fs, source, file.Path), path, true);
        }
    }

    private static void AssertTree(IFileSystem fs, string root, StockBaselineManifest expected)
    {
        foreach (var file in expected.Files)
        {
            byte[] bytes = fs.File.ReadAllBytes(At(fs, root, file.Path));
            Assert.That(bytes.LongLength, Is.EqualTo(file.Length), file.Path);
            Assert.That(Digest(bytes), Is.EqualTo(file.Sha256), file.Path);
        }
    }

    private static string At(IFileSystem fs, string root, string path) => fs.Path.Combine(root, path.Replace('/', fs.Path.DirectorySeparatorChar));
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static (Fixture Fixture, StockBaselineManifest Target) CreatePackFixture()
    {
        Fixture fixture = Create();
        fixture.Config.MaxConcurrentChunkDownloads = 2;
        var fs = fixture.Fs;
        string root = At(fs, fixture.Root, "pack-target");
        var target = PutManifest(fs, root, RELEASE_ID, new Dictionary<string, byte[]>
        {
            [Ksp2Install.KSP2_EXE_NAME] = [1], ["a.bin"] = [2], ["b.bin"] = [3], ["both.bin"] = [2, 3], ["last.bin"] = [4]
        });
        string artifact = At(fs, fixture.Root, "multiple-packs");
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        var publication = pipeline.Publish(root, target, [new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, [])], artifact);
        var manifest = pipeline.Inspect(artifact, publication.ArtifactSha256, publication.TargetManifestSha256);
        // Packs 1 and 2 have identical bytes with different chunk boundaries.
        byte[][] bodies = [[1], [2, 3], [2, 3], [4]];
        manifest.Packs.Clear();
        for (int i = 0; i < bodies.Length; i++)
        {
            Put(fs, artifact, $"pack-{i:D6}.bin", bodies[i]);
            manifest.Packs.Add(new ReleaseRecipePack(bodies[i].Length, Digest(bodies[i])));
        }
        void Locate(string path, int pack, int offset = 0)
        {
            int index = manifest.Variants.Single().Files.Single(file => file.Path == path).PayloadChunks.Single();
            manifest.Chunks[index] = manifest.Chunks[index] with { PackIndex = pack, Offset = offset };
        }
        Locate(Ksp2Install.KSP2_EXE_NAME, 0);
        Locate("a.bin", 1);
        Locate("b.bin", 1, 1);
        Locate("both.bin", 2);
        Locate("last.bin", 3);
        byte[] marker = JsonSerializer.SerializeToUtf8Bytes(manifest);
        Put(fs, artifact, "release.json", marker);
        fixture.Artifact = artifact;
        fixture.Patch = pipeline.CreateFeedEntry(artifact, publication with { ArtifactSha256 = Digest(marker) }, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow);
        return (fixture, target);
    }

    [Test]
    public async Task PackDownloads_RefillTheFreeSlotWhileAnotherTransferWaits()
    {
        var (fixture, target) = CreatePackFixture();
        var fs = fixture.Fs;
        string second = At(fs, fixture.Storage, $"full-source-preparation-v1/downloads/patches/{Digest([2, 3])}.patch");
        bool secondFinished = false;
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new List<(long Bytes, long Total)>();
        fixture.Transport.Setup(service => service.DownloadFileAsync(It.IsAny<FeedInfo>(),
                It.Is<string>(url => url.EndsWith(".bin")), 0, It.IsAny<CancellationToken>()))
            .Returns(async (FeedInfo _, string url, long offset, CancellationToken ct) =>
            {
                if (url.EndsWith("pack-000003.bin", StringComparison.Ordinal))
                {
                    secondFinished = fs.File.Exists(second);
                    third.TrySetResult();
                }
                if (url.EndsWith("pack-000000.bin", StringComparison.Ordinal))
                    await third.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return fixture.Response(url, offset);
            });
        var plan = await SelectedPlan(fixture);
        var (prepared, _) = await fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null,
            CancellationToken.None, (bytes, total) => progress.Add((bytes, total)));
        AssertTree(fs, prepared.SourceRoot, target);
        Assert.That(secondFinished, Is.True, "The first pack was still blocked. Only one other transfer was allowed.");
        fixture.Transport.Verify(service => service.DownloadFileAsync(It.IsAny<FeedInfo>(),
            It.Is<string>(url => url.EndsWith(".bin")), 0, It.IsAny<CancellationToken>()), Times.Exactly(3));
        Assert.That(progress.Select(item => item.Bytes), Is.Ordered);
        Assert.That(progress[^1], Is.EqualTo((fixture.Patch.Size + 4, fixture.Patch.Size + 4)));
    }

    [TestCase("success")]
    [TestCase("failure")]
    [TestCase("cancel")]
    public async Task PackDownloads_BuildPrivateFilesBeforeTheLastTransferFinishes(string outcome)
    {
        var (fixture, target) = CreatePackFixture();
        fixture.Entry.KeepStockBackup = false;
        var fs = fixture.Fs;
        string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fail = outcome == "failure";
        fixture.Transport.Setup(service => service.DownloadFileAsync(It.IsAny<FeedInfo>(),
                It.Is<string>(url => url.EndsWith("pack-000003.bin")), 0, It.IsAny<CancellationToken>()))
            .Returns(async (FeedInfo _, string url, long offset, CancellationToken ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                if (fail)
                    throw new HttpRequestException("Missing pack", null, HttpStatusCode.NotFound);
                return fixture.Response(url, offset);
            });
        var plan = await SelectedPlan(fixture);
        async Task<FullSourcePreparedTarget> PrepareAsync(CancellationToken ct) =>
            (await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id, false, null,
                ct, (_, _) => { }, _ => { }, applyImmediately: true)).Target;

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new InstallProgressClock(_ => { }, sample =>
        {
            if (sample.Total == target.Files.Count && sample.Completed == target.Files.Count - 1 &&
                sample.Caption.StartsWith("Building game files", StringComparison.Ordinal))
                built.TrySetResult();
        });
        using var context = clock.Enter();
        Task<FullSourcePreparedTarget> preparation = PrepareAsync(stop.Token);
        try
        {
            // The blocked pack supplies last.bin. Wait for the preceding files to finish writing.
            await Task.WhenAny(Task.WhenAll(started.Task, built.Task), preparation).WaitAsync(TimeSpan.FromSeconds(8), stop.Token);
            if (preparation.IsCompleted)
                await preparation;
            string both = fs.Directory.EnumerateFiles(stages, "both.bin", SearchOption.AllDirectories).Single();
            Assert.That(fs.File.ReadAllBytes(both), Is.EqualTo(new byte[] { 2, 3 }));
            AssertTree(fs, fixture.Install, fixture.Stock);
            Assert.That(fs.Directory.EnumerateFiles(stages, "last.bin", SearchOption.AllDirectories), Is.Empty);
        }
        finally
        {
            if (outcome == "cancel")
                await stop.CancelAsync();
            release.TrySetResult();
        }
        if (outcome == "failure")
            await Assert.ThrowsAsync<PatchDownloadException>(async () => await preparation);
        if (outcome == "cancel")
            await Assert.CatchAsync<OperationCanceledException>(async () => await preparation);
        if (outcome != "success")
        {
            AssertTree(fs, fixture.Install, fixture.Stock);
            Assert.That(fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
            fail = false;
            preparation = PrepareAsync(CancellationToken.None);
        }
        var prepared = await preparation;
        try
        {
            AssertTree(fs, prepared.SourceRoot, target);
        }
        finally
        {
            await fixture.Preparation.ReleaseStageAsync(prepared);
        }
    }

    [Test]
    public async Task PackDownloads_CancelDuringPrivateWriteRetiresOnlyTheOwnedFiles()
    {
        var (fixture, target) = CreatePackFixture();
        fixture.Entry.KeepStockBackup = false;
        var fs = (MockFileSystem)fixture.Fs;
        string stages = At(fs, fixture.Storage, "full-source-preparation-v1/stages");
        var plan = await SelectedPlan(fixture);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        bool opened = false;
        bool startedNext = false;
        async Task<FullSourcePreparedTarget> PrepareAsync(CancellationToken ct) =>
            (await fixture.Preparation.FetchOwnedSelectedPlanAsync(plan, fixture.Entry.Id, false, null,
                ct, (_, _) => { }, _ => { }, applyImmediately: true)).Target;

        using (fs.Intercept.Creating(FileSystemTypes.File, _ =>
        {
            opened = true;
            stop.Cancel();
        }, "a.bin"))
        using (fs.Intercept.Creating(FileSystemTypes.File, _ => startedNext = true, "b.bin"))
            await Assert.CatchAsync<OperationCanceledException>(async () => await PrepareAsync(stop.Token));

        Assert.That(opened, Is.True);
        Assert.That(startedNext, Is.False);
        AssertTree(fs, fixture.Install, fixture.Stock);
        Assert.That(fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
        var retry = await PrepareAsync(CancellationToken.None);
        try
        {
            AssertTree(fs, retry.SourceRoot, target);
        }
        finally
        {
            await fixture.Preparation.ReleaseStageAsync(retry);
        }
    }

    [Test]
    public async Task PackDownloads_FailureCancelsTheOtherTransferBeforeRetry()
    {
        var (fixture, target) = CreatePackFixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fail = true;
        bool canceled = false;
        fixture.Transport.Setup(service => service.DownloadFileAsync(It.IsAny<FeedInfo>(),
                It.Is<string>(url => url.EndsWith(".bin")), 0, It.IsAny<CancellationToken>()))
            .Returns(async (FeedInfo _, string url, long offset, CancellationToken ct) =>
            {
                if (fail && url.EndsWith("pack-000000.bin", StringComparison.Ordinal))
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    }
                    finally
                    {
                        canceled = ct.IsCancellationRequested;
                    }
                }
                if (fail && url.EndsWith("pack-000001.bin", StringComparison.Ordinal))
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    throw new HttpRequestException("Missing pack", null, HttpStatusCode.NotFound);
                }
                return fixture.Response(url, offset);
            });
        var plan = await SelectedPlan(fixture);
        await Assert.ThrowsAsync<PatchDownloadException>(async () => await fixture.Preparation.FetchSelectedPlanAsync(
            plan, fixture.Entry.Id, false, null, CancellationToken.None));
        Assert.That(canceled, Is.True);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        fail = false;
        var (prepared, _) = await fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null, CancellationToken.None);
        AssertTree(fixture.Fs, prepared.SourceRoot, target);
    }

    /// <summary>Explain the backup choice before checking stock, then distinguish preparation from downloads and reconstruction.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task FreshInstallReportsBackupChoiceAndPreparationBeforePacks(bool keepBackup)
    {
        Fixture fixture = Create();
        fixture.Entry.KeepStockBackup = keepBackup;
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        fixture.ResponseOverride = (url, offset, _) =>
        {
            string name = new Uri(url).Segments.Last();
            events.Enqueue(name.StartsWith("pack-", StringComparison.Ordinal) ? "pack" : name);
            return fixture.Response(url, offset);
        };
        InstallPlan plan = await fixture.Preparation.ResolveInstallPlanAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        var (target, _) = await fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null,
            CancellationToken.None, reportPreparation: message => events.Enqueue(message.English));

        string[] order = events.ToArray();
        string notice = keepBackup ? "Install.FirstConversion.WithBackup" : "Install.FirstConversion.WithoutBackup";
        int checking = Array.IndexOf(order, LocalizationService.Default.Message("Install.Preparation.CheckingStock").English);
        int manifest = Array.IndexOf(order, "release.json");
        int stock = Array.IndexOf(order, LocalizationService.Default.Message("Install.Preparation.PreparingStock").English);
        int fetching = Array.IndexOf(order, "Downloading only the packs you don’t have...");
        int firstPack = Array.IndexOf(order, "pack");
        int reconstruction = Array.FindIndex(order, line => line.Contains("packs are ready", StringComparison.Ordinal));
        Assert.Multiple(() =>
        {
            Assert.That(plan.UpdateRoute, Is.EqualTo(FullSourceUpdateRoute.Stock));
            Assert.That(order[0], Is.EqualTo(LocalizationService.Default.Message(notice).English));
            Assert.That(checking, Is.GreaterThan(0));
            Assert.That(manifest, Is.GreaterThan(checking));
            Assert.That(stock, Is.GreaterThan(manifest));
            Assert.That(fetching, Is.GreaterThan(stock));
            Assert.That(firstPack, Is.GreaterThan(fetching));
            Assert.That(reconstruction, Is.GreaterThanOrEqualTo(firstPack + 1));
            Assert.That(reconstruction, Is.GreaterThan(Array.LastIndexOf(order, "pack")));
            Assert.That(order.Count(line => line.Contains("packs are ready", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(order[reconstruction], Does.EndWith("Building the new game files..."));
        });
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
    }

    /// <summary>
    /// Fresh authority metadata drives exact staged files and real coordinator update, repair and uninstall.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task FeedToPreparationToCoordinator_ExactGenerationsAndImmutableStock()
    {
        Fixture fixture = Create();
        FullSourcePreparedTarget target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        FullSourceStockPreparation stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
        Assert.That(stock.SourceRoot, Is.EqualTo(fixture.Install));
        Assert.That(fixture.Fs.Directory.Exists(At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/baselines")), Is.False);
        string originalFile = At(fixture.Fs, fixture.Install, WEM);
        byte[] originalBytes = fixture.Fs.File.ReadAllBytes(originalFile);
        string archivePath = At(fixture.Fs, fixture.Install, "uninstall.zip");
        var streamStatistics = ((MockFileSystem)fixture.Fs).Statistics.FileStream;
        string preparedMedia = At(fixture.Fs, target.SourceRoot, WEM);
        int readsBeforeApply = 0;
        bool sawVerifiedArchiveBeforeMutation = false;
        FullSourceInstallationService coordinator = fixture.Coordinator((boundary, after) =>
        {
            if (boundary != "archive-create" || !after)
                return;
            AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
            Assert.That(fixture.Fs.File.Exists(archivePath), Is.True);
            Assert.That(streamStatistics[preparedMedia].Methods.Count(method => method.Name is "Read" or "ReadAsync") - readsBeforeApply,
                Is.EqualTo(2), "The small staged file should be read to EOF once before the stock backup.");
            sawVerifiedArchiveBeforeMutation = true;
        });
        Put(fixture.Fs, fixture.Install, WEM, Encoding.UTF8.GetBytes("changed after stock preparation"));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None));
        Assert.That(fixture.Fs.File.Exists(archivePath), Is.False);
        Assert.That(coordinator.HasCatalog(fixture.Install), Is.False);
        fixture.Fs.File.WriteAllBytes(originalFile, originalBytes);
        readsBeforeApply = streamStatistics[preparedMedia].Methods.Count(method => method.Name is "Read" or "ReadAsync");
        await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None);
        Assert.That(sawVerifiedArchiveBeforeMutation, Is.True);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        byte[] archive = fixture.Fs.File.ReadAllBytes(archivePath);
        await coordinator.ApplyAsync(fixture.Entry.Id,
            await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None), null, false, _ => { }, CancellationToken.None);
        Put(fixture.Fs, fixture.Install, WEM, Encoding.UTF8.GetBytes("observed damage"));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, target, null, false, _ => { }, CancellationToken.None));
        await coordinator.ApplyAsync(fixture.Entry.Id, target, null, true, _ => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        fixture.Offline = true;
        await fixture.Coordinator().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        Assert.That(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, "uninstall.zip")), Is.EqualTo(archive));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        fixture.Steam.Verify(service => service.DownloadDepotsAsync(It.IsAny<uint>(), It.IsAny<IReadOnlyList<SteamDepot>>(),
            It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task PreparationIgnoresUnrelatedInvalidSourceProfile()
    {
        var fixture = Create();
        fixture.Config.Ksp2Installs.Insert(0, new Ksp2InstallEntry { ExePath = @"C:\Elsewhere\Other.exe" });
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
    }

    /// <summary>
    /// A cached stage never authorizes an operation when the configured online authority is unavailable.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task OfflineCache_DoesNotSelfAuthorize()
    {
        Fixture fixture = Create();
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        fixture.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(async () => await fixture.Preparation.VerifyTargetAsync(target, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(async () => await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Identity, permission, target contract and baseline mutations cannot cross the authority boundary.
    /// </summary>
    /// <param name="field">The independently bound field to change.</param>
    /// <returns>The verification task.</returns>
    [TestCase("channel"), TestCase("version"), TestCase("manifest"), TestCase("authentication")]
    public async Task ChangedPreparedClaims_AreRejected(string field)
    {
        Fixture fixture = Create();
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        target = field switch
        {
            "channel" => target with { Identity = target.Identity with { Channel = "internal" } },
            "version" => target with { Identity = target.Identity with { Version = "3.0.0.1.300" } },
            "manifest" => target with { Manifest = fixture.Stock },
            _ => target with { Identity = target.Identity with { Authentication = "local-sha256" } }
        };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await fixture.Preparation.VerifyTargetAsync(target, CancellationToken.None));
    }

    [Test]
    public async Task ChangedPublisherBootSettings_RejectThePreparedInstall()
    {
        Fixture fixture = Create();
        fixture.Patch = fixture.Patch with
        {
            FullSource = fixture.Patch.FullSource! with { BootConfigSettings = new() { ["gfx-threading-mode"] = "6" } }
        };
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, target, CancellationToken.None);
        fixture.Patch = fixture.Patch with
        {
            FullSource = fixture.Patch.FullSource! with { BootConfigSettings = new() { ["gfx-threading-mode"] = "2" } }
        };

        var coordinator = fixture.Coordinator();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None));

        Assert.That(failure!.Message, Does.Contain("boot settings"));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Wrong metadata is rejected before target staging or live-file mutation.
    /// </summary>
    /// <param name="field">The authority or artifact inconsistency to inject.</param>
    /// <returns>The verification task.</returns>
    [TestCase("channel"), TestCase("version"), TestCase("manifest"), TestCase("baseline")]
    public async Task WrongAuthorityMetadata_IsRejectedBeforeStaging(string field)
    {
        Fixture fixture = Create();
        FullSourceReleaseDescriptor descriptor = fixture.Patch.FullSource!;
        descriptor = field switch
        {
            "channel" => descriptor with { Channel = "internal" },
            "version" => descriptor with { Version = "3.0.0.1.300" },
            "manifest" => descriptor with { TargetManifestSha256 = new string('0', 64) },
            _ => descriptor with { Baselines = [new FullSourceBaselineDefinition(fixture.Target.ToJson(), [])] }
        };
        fixture.Patch = fixture.Patch with { FullSource = descriptor };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Corrupt or truncated pack bodies cannot produce a prepared stage.
    /// </summary>
    /// <param name="truncate">True to truncate, false to corrupt the pack.</param>
    /// <returns>The verification task.</returns>
    [TestCase(true), TestCase(false)]
    public async Task InvalidPacks_FailWithoutChangingInstallation(bool truncate)
    {
        Fixture fixture = Create();
        fixture.ResponseOverride = (url, offset, _) =>
        {
            if (url.EndsWith("release.json", StringComparison.Ordinal))
                return fixture.Response(url, offset);
            byte[] bytes = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Artifact, new Uri(url).Segments.Last()));
            if (truncate)
                bytes = bytes[..^1];
            else
                bytes[0] ^= 255;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        };
        await Assert.ThrowsAsync<PatchDownloadException>(async () => await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Stop pack transfers if the stage cannot fit, and recheck after downloading.
    /// </summary>
    /// <param name="spaceLostDuringDownload">True if the stage initially fits.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false), TestCase(true)]
    public async Task PreparationChecksStageSpaceBeforeAndAfterPackDownloads(bool spaceLostDuringDownload)
    {
        Fixture fixture = Create();
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        bool RequestedPack() => fixture.Requests.Any(request =>
            new Uri(request.Url).Segments.Last().StartsWith("pack-", StringComparison.Ordinal));
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(stages)).Returns(() =>
            spaceLostDuringDownload && !RequestedPack() ? long.MaxValue : 0L);

        var error = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(async () =>
            await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));

        Assert.That(error!.Path, Is.EqualTo(stages));
        Assert.That(error.AvailableBytes, Is.Zero);
        Assert.That(error.RequiredBytes, Is.GreaterThan(fixture.Target.TotalBytes));
        Assert.That(error.Message, Does.Contain("MiB").And.Contain("0 B"));
        Assert.That(RequestedPack(), Is.EqualTo(spaceLostDuringDownload));
        Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    [Test]
    public async Task ColdInstallBudgetIncludesRecoveryZipBeforeDownloadingPacks()
    {
        Fixture fixture = Create();
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        long packBytes = fixture.Fs.Directory.EnumerateFiles(fixture.Artifact, "pack-*.bin")
            .Sum(path => fixture.Fs.FileInfo.New(path).Length);
        long available = fixture.Target.TotalBytes + packBytes + 512L * 1024 * 1024;
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(stages)).Returns(available);
        var plan = await fixture.Preparation.ResolveInstallPlanAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var messages = new List<string>();

        var failure = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(async () =>
            await fixture.Preparation.FetchSelectedPlanWithBackupAsync(plan, fixture.Entry.Id, CancellationToken.None,
                (_, _) => { }, message => messages.Add(message.English)));

        Assert.That(failure!.AvailableBytes, Is.EqualTo(available));
        Assert.That(failure.RequiredBytes, Is.GreaterThanOrEqualTo(available + fixture.Stock.TotalBytes));
        Assert.That(messages, Has.Some.Contains("MiB is available."));
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()), Is.EqualTo(new[] { "release.json" }));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);

        fixture.Entry.KeepStockBackup = false;
        var prepared = await fixture.Preparation.FetchSelectedPlanWithBackupAsync(plan, fixture.Entry.Id, CancellationToken.None,
            (_, _) => { }, message => messages.Add(message.English));
        Assert.That(prepared.Target.PreparedArchive, Is.Null);
        AssertTree(fixture.Fs, prepared.Target.SourceRoot, fixture.Target);
    }

    /// <summary>
    /// Admit Windows preparation against the combined stage and additional pack cache footprint.
    /// </summary>
    /// <param name="cache">The initial pack cache state.</param>
    /// <returns>The verification task.</returns>
    [TestCase("cold")]
    [TestCase("partial")]
    [TestCase("warm")]
    public async Task PreparationAccountsForPackCacheGrowthBeforeTransfer(string cache)
    {
        Fixture fixture = Create();
        string packPath = fixture.Fs.Directory.EnumerateFiles(fixture.Artifact, "pack-*.bin").Single();
        byte[] pack = fixture.Fs.File.ReadAllBytes(packPath);
        string filename = fixture.Fs.Path.GetFileName(packPath);
        string completed = $"full-source-preparation-v1/downloads/patches/{Digest(pack)}.patch";
        int partialLength = cache == "partial" ? pack.Length / 2 : 0;
        if (cache == "warm")
            Put(fixture.Fs, fixture.Storage, completed, pack);
        else if (cache == "partial")
            Put(fixture.Fs, fixture.Storage, completed + ".partial", pack[..partialLength]);

        long additionalBytes = cache == "warm" ? 0 : pack.Length - partialLength;
        long available = fixture.Target.TotalBytes + 512L * 1024 * 1024 + additionalBytes;
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(stages))
            .Returns(cache == "cold" ? available - 1 : available);

        if (cache == "cold")
        {
            var error = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(async () =>
                await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));
            Assert.That(error!.RequiredBytes, Is.EqualTo(available));
            Assert.That(error.AvailableBytes, Is.EqualTo(available - 1));
            Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()), Is.EqualTo(new[] { "release.json" }));
            Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.Empty);
            AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
            return;
        }

        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        AssertTree(fixture.Fs, prepared.SourceRoot, fixture.Target);
        var offsets = fixture.Requests.Where(request => new Uri(request.Url).Segments.Last() == filename)
            .Select(request => request.Offset);
        Assert.That(offsets, Is.EqualTo(cache == "partial" ? new long[] { partialLength } : Array.Empty<long>()));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }

    /// <summary>
    /// Skip the packs belonging only to an unselected, independently pinned baseline.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task PreparationDownloadsOnlyPacksForTheSelectedBaseline()
    {
        var fs = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        const string root = @"C:\preparation-exact-copy-fixture";
        string stockRoot = At(fs, root, "stock");
        string alternateRoot = At(fs, root, "alternate");
        string targetRoot = At(fs, root, "target");
        string artifact = At(fs, root, "artifact");
        var files = new Dictionary<string, byte[]>
        {
            [Ksp2Install.KSP2_EXE_NAME] = Encoding.UTF8.GetBytes("fixture original executable"),
        };
        var stock = PutManifest(fs, stockRoot, "selected", files);
        var alternate = PutManifest(fs, alternateRoot, "alternate", new Dictionary<string, byte[]>
        {
            [Ksp2Install.KSP2_EXE_NAME] = Encoding.UTF8.GetBytes("different fixture executable"),
        });
        var target = PutManifest(fs, targetRoot, RELEASE_ID, files);
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        var publication = pipeline.PublishHosted(targetRoot, target,
            [new ReleaseRecipeSourceTree(stockRoot, stock, []), new ReleaseRecipeSourceTree(alternateRoot, alternate, [])],
            artifact);
        var patch = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(stock.ToJson(), []), new FullSourceBaselineDefinition(alternate.ToJson(), [])],
            DateTime.UtcNow);
        var feed = new ReleaseManifest { SchemaVersion = 3, Channel = CHANNEL, GeneratedAt = DateTime.UtcNow, Patches = [patch] };
        var fixture = new Fixture(fs, root, stockRoot, stock, target, artifact, publication,
            suppliedFeed: feed, suppliedPatch: patch);

        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);

        Assert.That(publication.StoredPackBytes, Is.Positive);
        Assert.That(fixture.Requests, Is.EqualTo(new[] { ("https://fixture.test/build/release.json", 0L) }));
        AssertTree(fixture.Fs, prepared.SourceRoot, target);
    }

    /// <summary>
    /// Apply a normal update from an authenticated generation or repair through the stock recipe.
    /// </summary>
    /// <param name="scenario">The supported update, unsupported generation, damaged source, or explicit repair path.</param>
    /// <param name="separate">True for an independently downloaded update artifact.</param>
    /// <returns>The verification task.</returns>
    [TestCase("update", false)]
    [TestCase("drift-during-download", false)]
    [TestCase("legacy", false)]
    [TestCase("legacy-missing-journal", false)]
    [TestCase("unsupported", false)]
    [TestCase("damaged", false)]
    [TestCase("repair", false)]
    [TestCase("update", true)]
    [TestCase("drift-during-download", true)]
    [TestCase("legacy", true)]
    [TestCase("legacy-missing-journal", true)]
    [TestCase("unsupported", true)]
    [TestCase("damaged", true)]
    [TestCase("repair", true)]
    public async Task InstallPlanSelectsVerifiedReduxSourceOrStock(string scenario, bool separate)
    {
        Fixture fixture = Create();
        bool missingJournal = scenario == "legacy-missing-journal";
        bool legacy = scenario == "legacy" || missingJournal;
        if (legacy)
            PublishInOlderForm(fixture);
        var service = Services(fixture).GetRequiredService<IInstallPlanService>();
        await service.ApplyToFolder(new InstallPlan
        {
            FullSourceReleaseId = RELEASE_ID,
            FullSourceChannel = CHANNEL,
            FullSourceVersion = VERSION,
        }, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        string backupPath = At(fixture.Fs, fixture.Install, "uninstall.zip");
        string backupHash = Digest(fixture.Fs.File.ReadAllBytes(backupPath));
        string previousRoot = At(fixture.Fs, fixture.Root, "frozen-target");
        string updateRoot = At(fixture.Fs, fixture.Root, "frozen-update");
        string artifact = At(fixture.Fs, fixture.Root, "update-artifact");
        var updateFiles = fixture.Target.Files.ToDictionary(file => file.Path,
            file => fixture.Fs.File.ReadAllBytes(At(fixture.Fs, previousRoot, file.Path)), StringComparer.Ordinal);
        updateFiles["Redux/delta.txt"] = Encoding.UTF8.GetBytes("small release delta");
        var target = PutManifest(fixture.Fs, updateRoot, "fixture-release-four", updateFiles);
        var prior = scenario == "unsupported"
            ? new StockBaselineManifest("other-prior-release", fixture.Target.Provenance, fixture.Target.Files, fixture.Target.Directories)
            : fixture.Target;
        var pipeline = new ReleaseRecipePipeline(fixture.Fs, _ => { });
        var stockSource = new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, []);
        var updateSource = new ReleaseRecipeSourceTree(previousRoot, prior, []);
        var publication = pipeline.PublishHosted(updateRoot, target, separate ? [stockSource] : [updateSource, stockSource], artifact);
        byte[] priorManifest = legacy ? fixture.Patch.FullSource!.TargetManifest : prior.ToJson();
        string priorDigest = Digest(priorManifest);
        if (missingJournal)
            WriteCatalogWithIncompleteLegacyIdentityMigration(fixture, priorDigest);
        if (legacy && !separate)
            publication = UseLegacyUpdateSource(fixture, artifact, publication, prior, priorManifest);
        var patch = pipeline.CreateFeedEntry(artifact, publication, "fixture-release-four", CHANNEL, "2.0.0.1.202",
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow, separate ? null : [priorDigest]);
        var manifest = pipeline.Inspect(artifact, publication.ArtifactSha256, publication.TargetManifestSha256);
        int[] updatePacks;
        int[] stockPacks = ReleaseRecipePipeline.GetRequiredPackIndices(manifest, fixture.Stock);
        string updatePrefix = "";
        string updateArtifactRoot = artifact;
        if (separate)
        {
            string separateRoot = At(fixture.Fs, fixture.Root, "separate-update-artifact");
            updateArtifactRoot = separateRoot;
            var update = pipeline.PublishHosted(updateRoot, target, [updateSource], separateRoot);
            if (legacy)
                update = UseLegacyUpdateSource(fixture, separateRoot, update, prior, priorManifest);
            var updateManifest = pipeline.Inspect(separateRoot, update.ArtifactSha256, update.TargetManifestSha256);
            long markerSize = fixture.Fs.FileInfo.New(At(fixture.Fs, separateRoot, "release.json")).Length;
            updatePrefix = $"update-{priorDigest.ToLowerInvariant()}-";
            var updateArtifact = new FullSourceUpdateArtifact(priorDigest, update.ArtifactSha256, markerSize,
                markerSize + update.StoredPackBytes, $"https://fixture.test/build/{updatePrefix}release.json",
                $"https://fixture-backup.test/build/{updatePrefix}release.json");
            patch = patch with { FullSource = patch.FullSource! with { UpdateArtifacts = [updateArtifact] } };
            updatePacks = ReleaseRecipePipeline.GetRequiredPackIndices(updateManifest, prior);
            Assert.That(updateArtifact.DownloadBytes, Is.LessThan(patch.FullSource.DownloadBytes));
            fixture.ResponseOverride = (url, offset, _) =>
            {
                string name = new Uri(url).Segments.Last();
                return name.StartsWith(updatePrefix, StringComparison.Ordinal)
                    ? fixture.Response(url, offset, separateRoot, name[updatePrefix.Length..])
                    : fixture.Response(url, offset);
            };
        }
        else
        {
            updatePacks = ReleaseRecipePipeline.GetRequiredPackIndices(manifest, prior);
            Assert.That(updatePacks.Length, Is.LessThan(stockPacks.Length));
        }
        fixture.Patch = patch;
        fixture.Artifact = artifact;
        if (scenario == "repair")
        {
            await service.ApplyToFolder(await SelectedPlan(fixture), fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
            fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "Redux/delta.txt"));
            fixture.Fs.Directory.Delete(At(fixture.Fs, fixture.Storage, "full-source-preparation-v1"), true);
        }
        fixture.Requests.Clear();
        string stages = At(fixture.Fs, fixture.Storage, "full-source-preparation-v1/stages");
        fixture.Fs.Directory.CreateDirectory(stages);
        var beforeStages = fixture.Fs.Directory.EnumerateDirectories(stages).ToHashSet(StringComparer.Ordinal);
        if (scenario is "damaged" or "repair")
            Put(fixture.Fs, fixture.Install, BUNDLE, Encoding.UTF8.GetBytes("damaged managed bytes"));

        var plan = await SelectedPlan(fixture, repair: scenario == "repair");
        var progress = new List<(long Bytes, long Total)>();
        bool changedDuringDownload = false;
        string[]? preparedFiles = null;
        StockBaselineManifest? preparedLayout = null;
        long updateMarkerBytes = fixture.Fs.FileInfo.New(At(fixture.Fs, updateArtifactRoot, "release.json")).Length;
        var messages = new List<LogMessage>();
        void ObservePreparedStage(LogMessage message)
        {
            messages.Add(message);
            if (message.English != "Verifying and applying the prepared release...")
                return;
            string stage = fixture.Fs.Directory.EnumerateDirectories(stages).Single(path => !beforeStages.Contains(path));
            string Relative(string path) => fixture.Fs.Path.GetRelativePath(stage, path).Replace('\\', '/');
            preparedFiles = fixture.Fs.Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
                .Select(Relative).ToArray();
            var stagedFiles = preparedFiles.ToHashSet(StringComparer.Ordinal);
            preparedLayout = new StockBaselineManifest(target.BaselineIdentity, target.Provenance,
                target.Files.Where(file => stagedFiles.Contains(file.Path)),
                fixture.Fs.Directory.EnumerateDirectories(stage, "*", SearchOption.AllDirectories).Select(Relative));
            AssertTree(fixture.Fs, stage, preparedLayout);
        }
        string CopyPreparedStage()
        {
            string stage = At(fixture.Fs, stages, Guid.NewGuid().ToString("N"));
            CopyTree(fixture.Fs, updateRoot, stage, preparedLayout!);
            return stage;
        }
        void RecordProgress(long bytes, long total)
        {
            progress.Add((bytes, total));
            if (scenario == "drift-during-download" && !changedDuringDownload && bytes > updateMarkerBytes)
            {
                Put(fixture.Fs, fixture.Install, BUNDLE, Encoding.UTF8.GetBytes("changed while downloading"));
                changedDuringDownload = true;
            }
        }
        if (scenario == "damaged")
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await service.ApplyToFolder(plan, fixture.Install, _ => { }, RecordProgress, (_, _) => { }, CancellationToken.None));
            Assert.That(failure!.Message, Does.Contain("Repair the installation before updating."));
            Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
                Is.EqualTo(new[] { updatePrefix + "release.json" }));
            Assert.That(progress.Last().Bytes, Is.EqualTo(fixture.Fs.FileInfo.New(At(fixture.Fs, updateArtifactRoot, "release.json")).Length));
            Assert.That(fixture.Fs.Directory.EnumerateDirectories(stages), Is.EquivalentTo(beforeStages));
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BUNDLE)), Is.EqualTo("damaged managed bytes"));
            Assert.That(Digest(fixture.Fs.File.ReadAllBytes(backupPath)), Is.EqualTo(backupHash));
            Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")),
                Is.EqualTo("unknown user bytes retained"));
            return;
        }
        if (scenario == "drift-during-download")
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await service.ApplyToFolder(plan, fixture.Install, ObservePreparedStage, RecordProgress, (_, _) => { }, CancellationToken.None));
            Assert.That(failure!.Message, Does.Contain("Generation bytes differ"));
            Assert.That(changedDuringDownload, Is.True);
            Assert.That(preparedFiles, Does.Contain("Redux/delta.txt"));
            Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.EquivalentTo(beforeStages));
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, "Redux/delta.txt")), Is.False);
            Assert.That(Digest(fixture.Fs.File.ReadAllBytes(backupPath)), Is.EqualTo(backupHash));
            return;
        }
        await service.ApplyToFolder(plan, fixture.Install, ObservePreparedStage, RecordProgress, (_, _) => { }, CancellationToken.None);
        AssertTree(fixture.Fs, fixture.Install, target);
        Assert.That(fixture.Fs.Directory.EnumerateFileSystemEntries(stages), Is.EquivalentTo(beforeStages));

        bool usesInstalledSource = scenario is "update" or "legacy";
        var loc = LocalizationService.Default;
        Assert.That(plan.UpdateRoute, Is.EqualTo(usesInstalledSource ? FullSourceUpdateRoute.Direct : FullSourceUpdateRoute.Stock));
        Assert.That(messages, Has.Exactly(usesInstalledSource ? 1 : 0).EqualTo(loc.Message("Install.Preparation.DirectUpdate")));
        Assert.That(messages, Has.Exactly(usesInstalledSource ? 0 : 1).EqualTo(loc.Message("Install.Preparation.PreparingStock")));
        Assert.That(messages, Has.Exactly(missingJournal ? 1 : 0).EqualTo(loc.Message("Install.Preparation.IncompatibleUpdateSource")));
        Assert.That(messages, Does.Not.Contain(loc.Message("Install.Preparation.CombinedUpdate")));
        int[] expectedPacks = usesInstalledSource ? updatePacks : stockPacks;
        if (scenario is "repair" or "unsupported" or "legacy-missing-journal")
        {
            string[] changedFiles = scenario == "repair" ? [BUNDLE, "Redux/delta.txt"] : ["Redux/delta.txt"];
            var retained = target.Files.Select(file => file.Path).Except(changedFiles, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            expectedPacks = ReleaseRecipePipeline.GetRequiredPackIndices(manifest, fixture.Stock, retained);
        }
        string prefix = usesInstalledSource ? updatePrefix : "";
        var requests = expectedPacks.Select(index => $"{prefix}pack-{index:D6}.bin").Append(prefix + "release.json");
        bool inspectedSeparateUpdate = missingJournal && separate;
        if (inspectedSeparateUpdate)
            requests = requests.Append(updatePrefix + "release.json");
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
            Is.EquivalentTo(requests));
        string selectedArtifact = usesInstalledSource ? updateArtifactRoot : artifact;
        long expectedBytes = expectedPacks.Select(index => $"pack-{index:D6}.bin").Append("release.json")
            .Sum(name => fixture.Fs.FileInfo.New(At(fixture.Fs, selectedArtifact, name)).Length);
        if (inspectedSeparateUpdate)
            expectedBytes += fixture.Fs.FileInfo.New(At(fixture.Fs, updateArtifactRoot, "release.json")).Length;
        Assert.That(progress.Select(report => report.Bytes), Is.Ordered);
        Assert.That(progress.All(report => report.Bytes <= report.Total), Is.True);
        Assert.That(progress.Last(), Is.EqualTo((expectedBytes, expectedBytes)));
        if (usesInstalledSource)
        {
            Assert.That(preparedFiles, Is.EqualTo(new[] { "Redux/delta.txt" }));
            var coordinator = fixture.Coordinator();
            var published = coordinator.GetPublishedIdentity(fixture.Entry.Id)!;
            var stale = new FullSourcePreparedTarget(published, target, CopyPreparedStage(), fixture.Config.Feeds[0].SnapshotAuthority())
            {
                InstalledBaseline = new FullSourceInstalledBaseline(fixture.Entry.Id, prior)
                {
                    PublishedSourceSha256 = legacy ? priorDigest : null
                }
            };
            var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await coordinator.ApplyAsync(fixture.Entry.Id, stale, null, false, _ => { }, CancellationToken.None));
            Assert.That(error!.Message, Does.StartWith("The installed generation changed after update preparation."));
        }
        else if (scenario == "repair")
        {
            Assert.That(preparedFiles, Is.EquivalentTo(new[] { BUNDLE, "Redux/delta.txt" }));
        }
        else if (scenario == "unsupported" || missingJournal)
        {
            Assert.That(preparedFiles, Is.EqualTo(new[] { "Redux/delta.txt" }));
            var coordinator = fixture.Coordinator();
            var published = coordinator.GetPublishedIdentity(fixture.Entry.Id)!;
            var stale = new FullSourcePreparedTarget(published, target, CopyPreparedStage(), fixture.Config.Feeds[0].SnapshotAuthority())
            {
                TargetRetention = new FullSourceTargetRetention(fixture.Entry.Id,
                    fixture.Target.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal), Digest(fixture.Target.ToJson())),
            };
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await coordinator.ApplyAsync(fixture.Entry.Id, stale, null, false, _ => { }, CancellationToken.None));
            Assert.That(failure!.Message, Does.StartWith("Prepared target retention does not belong"));
        }
        else
        {
            Assert.That(preparedFiles, Is.EquivalentTo(target.Files.Select(file => file.Path)));
        }
        Assert.That(Digest(fixture.Fs.File.ReadAllBytes(backupPath)), Is.EqualTo(backupHash));
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, "mods/user.txt")),
            Is.EqualTo("unknown user bytes retained"));
    }

    /// <summary>
    /// A Windows repair requests no pack whose literals are used only by exact installed target files.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task RepairPreparation_DoesNotDownloadPackForRetainedFile()
    {
        const string retainedPath = "A-retained.bin";
        Fixture fixture = Create();
        await PutCanonicalBackup(fixture);
        byte[] retained = new byte[9 * 1024 * 1024];
        new Random(4186).NextBytes(retained);
        string targetRoot = At(fixture.Fs, fixture.Root, "frozen-target");
        var files = fixture.Target.Files.ToDictionary(file => file.Path,
            file => fixture.Fs.File.ReadAllBytes(At(fixture.Fs, targetRoot, file.Path)), StringComparer.Ordinal);
        files.Add(retainedPath, retained);
        var target = PutManifest(fixture.Fs, targetRoot, RELEASE_ID, files);
        Put(fixture.Fs, fixture.Install, retainedPath, retained);
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        string artifact = At(fixture.Fs, fixture.Root, "repair-pack-artifact");
        var pipeline = new ReleaseRecipePipeline(fixture.Fs, _ => { });
        var publication = pipeline.Publish(targetRoot, target, [new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, [])], artifact);
        fixture.Artifact = artifact;
        fixture.Patch = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow);
        fixture.ResponseOverride = (url, offset, _) => new Uri(url).Segments.Last() == "pack-000000.bin"
            ? throw new InvalidOperationException("Only retained content uses this pack.")
            : fixture.Response(url, offset);

        var prepared = await fixture.Preparation.FetchRepairTargetAsync(RELEASE_ID, CHANNEL, null, fixture.Entry.Id, CancellationToken.None);
        await fixture.Preparation.VerifyTargetAsync(prepared, CancellationToken.None);
        Assert.That(prepared.TargetRetention!.Paths, Does.Contain(retainedPath));
        Assert.That(fixture.Fs.Directory.EnumerateFiles(prepared.SourceRoot, "*", SearchOption.AllDirectories), Is.EquivalentTo(
            new[] { At(fixture.Fs, prepared.SourceRoot, BUNDLE), At(fixture.Fs, prepared.SourceRoot, WEM) }));
        Assert.That(fixture.Requests.Select(request => new Uri(request.Url).Segments.Last()),
            Is.EquivalentTo(new[] { "release.json", "pack-000001.bin" }));
    }

    /// <summary>
    /// Repair rejects a retained file that changes between preparation and acquiring the installation lock.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task RepairPreparation_RejectsChangedRetentionBeforeMutation()
    {
        Fixture fixture = Create();
        var coordinator = fixture.Coordinator();
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, target, CancellationToken.None);
        await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None);
        string backup = BackupHash(fixture);
        byte[] damagedBundle = Encoding.UTF8.GetBytes("initial damage");
        Put(fixture.Fs, fixture.Install, BUNDLE, damagedBundle);
        var repair = await fixture.Preparation.FetchRepairTargetAsync(RELEASE_ID, CHANNEL, null, fixture.Entry.Id, CancellationToken.None);
        Assert.That(repair.TargetRetention!.Paths, Does.Contain(Ksp2Install.KSP2_EXE_NAME));
        Put(fixture.Fs, fixture.Install, Ksp2Install.KSP2_EXE_NAME, Encoding.UTF8.GetBytes("later damage"));

        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, repair, null, true, _ => { }, CancellationToken.None));
        Assert.That(failure!.Message, Does.StartWith("An installed file selected for reuse changed"));
        Assert.That(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, BUNDLE)), Is.EqualTo(damagedBundle));
        Assert.That(BackupHash(fixture), Is.EqualTo(backup));
        Assert.That(coordinator.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(target.Identity));
    }

    /// <summary>
    /// The existing downloader resumes a partial authority-bound artifact without treating it as authenticated metadata.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task PartialArtifact_ResumesAndVerifiesBeforeUse()
    {
        Fixture fixture = Create();
        byte[] bytes = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Artifact, "release.json"));
        Put(fixture.Fs, fixture.Storage, $"full-source-preparation-v1/downloads/patches/{fixture.Patch.ChecksumSha256}.patch.partial", bytes[..100]);
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        Assert.That(fixture.Requests, Does.Contain(("https://fixture.test/build/release.json", 100L)));
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
    }

    /// <summary>
    /// Cancellation preserves the live stock tree and a subsequent attempt reconstructs normally.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task CancelledPreparation_CanRetryWithoutLiveMutation()
    {
        Fixture fixture = Create();
        using var cancellation = new CancellationTokenSource();
        fixture.ResponseOverride = (url, _, _) =>
        {
            byte[] bytes = fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Artifact, new Uri(url).Segments.Last()));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new InterruptedDownload(bytes, cancellation))
            };
            response.Content.Headers.ContentLength = bytes.Length;
            return response;
        };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, cancellation.Token));
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
        string partial = At(fixture.Fs, fixture.Storage, $"full-source-preparation-v1/downloads/patches/{fixture.Patch.ChecksumSha256}.patch.partial");
        Assert.That(fixture.Fs.FileInfo.New(partial).Length, Is.EqualTo(100));
        fixture.ResponseOverride = null;
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
        Assert.That(fixture.Requests, Does.Contain(("https://fixture.test/build/release.json", 100L)));
    }

    /// <summary>
    /// A committed transaction resumes from validated local evidence after the authority goes offline.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task RestartRecovery_DoesNotFetchAuthority()
    {
        Fixture fixture = Create();
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
        var coordinator = fixture.Coordinator((name, after) =>
        {
            if (name == "engine-apply" && after)
                throw new IOException("Injected process loss after engine commit.");
        });
        await Assert.ThrowsAsync<IOException>(async () =>
            await coordinator.ApplyAsync(fixture.Entry.Id, target, stock, false, _ => { }, CancellationToken.None));
        fixture.Offline = true;
        fixture.Transport.Invocations.Clear();
        FullSourceInstallationStatus status = fixture.Coordinator().Reconcile(fixture.Entry.Id)!;
        Assert.That(status.Release, Is.EqualTo(target.Identity));
        AssertTree(fixture.Fs, fixture.Install, fixture.Target);
        fixture.Transport.Verify(service => service.GetTrustedManifestAsync(It.IsAny<FeedInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Publisher-curated stock definitions reject arbitrary observed bytes and retain partial legacy backups.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task ChangedOriginalAndPartialBackup_AreNotPromotedToPristineStock()
    {
        Fixture fixture = Create();
        Put(fixture.Fs, fixture.Install, BUNDLE, Encoding.UTF8.GetBytes("arbitrary installation bytes"));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None));
        byte[] partial = Encoding.UTF8.GetBytes("legacy partial archive fixture");
        Put(fixture.Fs, fixture.Install, "uninstall.zip", partial);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None));
        Assert.That(fixture.Fs.File.ReadAllBytes(At(fixture.Fs, fixture.Install, "uninstall.zip")), Is.EqualTo(partial));
    }

    [Test]
    public async Task StockMatching_ReportsDamageAgainstTheMatchingStorefront()
    {
        Fixture fixture = Create();
        var other = new StockBaselineManifest("other-storefront", fixture.Stock.Provenance,
            fixture.Stock.Files.Select(file => file.Path == Ksp2Install.KSP2_EXE_NAME
                ? file with { Sha256 = Digest("other executable"u8.ToArray()) } : file),
            fixture.Stock.Directories);
        fixture.Patch.FullSource!.Baselines.Insert(0, new(other.ToJson(), []));
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, WEM));
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None));
        Assert.That(failure!.Message, Does.Contain(WEM).And.Not.Contain(Ksp2Install.KSP2_EXE_NAME));
        Assert.That(fixture.Requests, Is.Empty);
    }

    /// <summary>
    /// A stock installation matches with any boot.config or none, and any other changed file still fails.
    /// </summary>
    /// <param name="bootState">The installation's boot.config.</param>
    /// <returns>The verification task.</returns>
    [TestCase("edited")]
    [TestCase("absent")]
    public async Task StockMatching_AcceptsAnyBootConfigButNotAChangedFile(string bootState)
    {
        Fixture fixture = Create();
        string boot = At(fixture.Fs, fixture.Install, "KSP2_x64_Data/boot.config");
        if (bootState == "absent")
            fixture.Fs.File.Delete(boot);
        else
            fixture.Fs.File.WriteAllBytes(boot, Encoding.UTF8.GetBytes("\uFEFFgfx-enable-gfx-jobs=0\r\nhdr-display-enabled=1\r\n"));

        FullSourceStockPreparation stock = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
        Assert.That(stock.Stock.ToJson(), Is.EqualTo(fixture.Stock.ToJson()));

        Put(fixture.Fs, fixture.Install, WEM, Encoding.UTF8.GetBytes("changed encoded media"));
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None));
        Assert.That(failure!.Data.Contains("FullSourceStockMismatch"), Is.True);
        Assert.That(failure.Message, Does.Contain(WEM).And.Contain(fixture.Install));
    }

    /// <summary>
    /// Stage using verified stock inputs without treating the projected files as a complete stock backup.
    /// </summary>
    /// <param name="splitInputs">Require verified inputs from two configured installations.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StockRecipeUsesOnlyVerifiedInputsBeforeBackupPreparation(bool splitInputs)
    {
        Fixture input = Create();
        var fs = input.Fs;
        const string unused = "KSP2_x64_Data/StreamingAssets/stock-only.bin";
        byte[] unusedBytes = new byte[2 * 1024 * 1024];
        Put(fs, input.StockRoot, unused, unusedBytes);
        var stock = new StockBaselineManifest(input.Stock.BaselineIdentity, input.Stock.Provenance,
            input.Stock.Files.Append(new StockBaselineFile(unused, unusedBytes.Length, Digest(unusedBytes))), input.Stock.Directories);
        string root = At(fs, input.Root, "projected-local-stock");
        fs.Directory.CreateDirectory(root);
        string artifact = At(fs, root, "artifact");
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        var publication = pipeline.PublishHosted(At(fs, input.Root, "frozen-target"), input.Target,
            [new ReleaseRecipeSourceTree(input.StockRoot, stock, [])], artifact);
        var recipe = pipeline.Inspect(artifact, publication.ArtifactSha256, publication.TargetManifestSha256);
        var required = ReleaseRecipePipeline.GetRecipeInputContract(recipe, stock);
        Assert.That(required.Files.Select(file => file.Path), Is.EquivalentTo(new[] { Ksp2Install.KSP2_EXE_NAME, SHARED }));

        var fixture = new Fixture(fs, root, input.StockRoot, stock, input.Target, artifact, publication);
        fs.File.Delete(At(fs, fixture.Install, unused));
        if (splitInputs)
        {
            fs.File.Delete(At(fs, fixture.Install, SHARED));
            string other = At(fs, root, "other-install");
            Put(fs, other, SHARED, fs.File.ReadAllBytes(At(fs, input.StockRoot, SHARED)));
            fixture.Config.Ksp2Installs.Add(new Ksp2InstallEntry { ExePath = At(fs, other, Ksp2Install.KSP2_EXE_NAME), Name = "Second fixture" });
        }
        string cache = At(fs, fixture.Storage, "full-source-preparation-v1/baselines/" + Digest(stock.ToJson()));
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(cache)).Returns(512L * 1024 * 1024 + required.TotalBytes);

        var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        AssertTree(fs, prepared.SourceRoot, input.Target);
        if (splitInputs)
        {
            Assert.That(fs.Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories),
                Is.EquivalentTo(required.Files.Select(file => At(fs, cache, file.Path))));
        }
        else
        {
            Assert.That(fs.Directory.Exists(cache), Is.False);
        }
        Assert.That(fs.File.Exists(At(fs, fixture.Install, unused)), Is.False);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, "uninstall.zip")), Is.False);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, prepared, CancellationToken.None));
        fixture.Steam.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Admit a resumed recipe when verified cache files leave room for the remaining input.
    /// </summary>
    /// <param name="archiveSource">Use a verified stock archive for the missing input.</param>
    /// <param name="corruptCache">Use a same-size cached file with a different hash.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task StockRecipeResumeBudgetsOnlyUnverifiedCacheInputs(bool archiveSource, bool corruptCache)
    {
        Fixture fixture = Create();
        var fs = fixture.Fs;
        const string executable = Ksp2Install.KSP2_EXE_NAME;
        string artifact = At(fs, fixture.Root, "cache-resume-artifact");
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        var publication = pipeline.PublishHosted(At(fs, fixture.Root, "frozen-target"), fixture.Target,
            [new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, [])], artifact);
        fixture.Artifact = artifact;
        fixture.Patch = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), [])], DateTime.UtcNow);
        var recipe = pipeline.Inspect(artifact, publication.ArtifactSha256, publication.TargetManifestSha256);
        var required = ReleaseRecipePipeline.GetRecipeInputContract(recipe, fixture.Stock);
        Assert.That(required.Files.Select(file => file.Path), Is.EquivalentTo(new[] { executable, SHARED }));

        string cache = At(fs, fixture.Storage, "full-source-preparation-v1/baselines/" + Digest(fixture.Stock.ToJson()));
        byte[] cachedBytes = fs.File.ReadAllBytes(At(fs, fixture.StockRoot, executable));
        if (corruptCache)
            cachedBytes[0] ^= 0xff;
        Put(fs, cache, executable, cachedBytes);
        if (archiveSource)
            await PutCanonicalBackup(fixture);
        string? archiveHash = archiveSource ? BackupHash(fixture) : null;
        fs.File.Delete(At(fs, fixture.Install, executable));
        byte[] sharedBytes = fs.File.ReadAllBytes(At(fs, fixture.StockRoot, SHARED));
        if (archiveSource)
            fs.File.Delete(At(fs, fixture.Install, SHARED));
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(cache)).Returns(512L * 1024 * 1024 + sharedBytes.LongLength);

        if (corruptCache)
        {
            var error = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(async () =>
                await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));
            Assert.That(error!.RequiredBytes, Is.EqualTo(512L * 1024 * 1024 + required.TotalBytes));
            Assert.That(fs.File.Exists(At(fs, cache, SHARED)), Is.False);
        }
        else
        {
            var prepared = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
            AssertTree(fs, prepared.SourceRoot, fixture.Target);
            Assert.That(fs.File.ReadAllBytes(At(fs, cache, SHARED)), Is.EqualTo(sharedBytes));
        }
        Assert.That(fs.File.ReadAllBytes(At(fs, cache, executable)), Is.EqualTo(cachedBytes));
        Assert.That(fs.File.Exists(At(fs, fixture.Install, executable)), Is.False);
        if (archiveSource)
            Assert.That(BackupHash(fixture), Is.EqualTo(archiveHash));
        fixture.Steam.VerifyNoOtherCalls();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FirstInstallUsesTheChosenPolicyWhenMissingStockRequiresAnotherSource(bool keep)
    {
        var fixture = Create();
        fixture.Entry.KeepStockBackup = !keep;
        fixture.Entry.FullSourceRetainedUnownedFiles.Add(BUNDLE);
        Put(fixture.Fs, fixture.Install, BUNDLE, Encoding.UTF8.GetBytes("user-owned replacement"));
        var baseline = fixture.Patch.FullSource!.Baselines[0] with { SteamDepots = [new FullSourceSteamDepot(954851, 123456)] };
        fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource with { Baselines = [baseline] } };
        fixture.Steam.Setup(service => service.DownloadDepotsAsync(954850, It.IsAny<IReadOnlyList<SteamDepot>>(),
                It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((uint _, IReadOnlyList<SteamDepot> _, string root, IProgress<SteamDownloadProgress> _, CancellationToken _) =>
            {
                CopyTree(fixture.Fs, fixture.StockRoot, root, fixture.Stock);
                return Task.CompletedTask;
            });
        var plan = await SelectedPlan(fixture);
        plan.ConfirmConversionAsync = _ => Task.FromResult<bool?>(keep);

        var preparing = fixture.Preparation.FetchSelectedPlanAsync(plan, fixture.Entry.Id, false, null, CancellationToken.None);
        if (keep)
            await preparing;
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await preparing);
            Assert.That(failure.Data["MissingStockSource"], Is.EqualTo(fixture.Entry.Id));
        }
        fixture.Steam.Verify(service => service.DownloadDepotsAsync(954850, It.IsAny<IReadOnlyList<SteamDepot>>(),
            It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()), keep ? Times.Once() : Times.Never());
        Assert.That(fixture.Entry.KeepStockBackup, Is.EqualTo(!keep));
    }

    /// <summary>
    /// Resume a complete stock backup source when the installation retains a user-owned replacement.
    /// </summary>
    /// <param name="corruptCache">True if a same-size cache file has the wrong contents.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CompleteStockResumeBudgetsOnlyUnverifiedCacheFiles(bool corruptCache)
    {
        Fixture fixture = Create();
        var fs = fixture.Fs;
        fixture.Entry.FullSourceRetainedUnownedFiles.Add(BUNDLE);
        byte[] userBundle = Encoding.UTF8.GetBytes("user-owned replacement");
        Put(fs, fixture.Install, BUNDLE, userBundle);

        string cache = At(fs, fixture.Storage, "full-source-preparation-v1/baselines/" + Digest(fixture.Stock.ToJson()));
        foreach (var file in fixture.Stock.Files.Where(file => file.Path != WEM))
        {
            byte[] bytes = fs.File.ReadAllBytes(At(fs, fixture.StockRoot, file.Path));
            if (corruptCache && file.Path == BUNDLE)
                bytes[0] ^= 0xff;
            Put(fs, cache, file.Path, bytes);
        }
        long missingBytes = fixture.Stock.Files.Single(file => file.Path == WEM).Length;
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(cache))
            .Returns(512L * 1024 * 1024 + missingBytes);
        // The tree an earlier build kept for this contract, named by the digest of the form that listed boot.config.
        byte[] olderBoot = Encoding.UTF8.GetBytes("wait-for-native-debugger=0\r\n");
        string older = At(fs, fixture.Storage, "full-source-preparation-v1/baselines/" +
            Digest(fixture.Stock.ToJsonWithBootConfig(olderBoot.Length, Digest(olderBoot))));
        Put(fs, older, "KSP2_x64_Data/boot.config", olderBoot);

        if (corruptCache)
        {
            long corruptBytes = fixture.Stock.Files.Single(file => file.Path == BUNDLE).Length;
            var error = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(async () =>
                await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None));
            Assert.That(error!.RequiredBytes, Is.EqualTo(512L * 1024 * 1024 + missingBytes + corruptBytes));
            Assert.That(fs.File.Exists(At(fs, cache, WEM)), Is.False);
            Assert.That(fs.Directory.Exists(older), Is.True, "Nothing is superseded before the new cache verified.");
        }
        else
        {
            var prepared = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
            Assert.That(prepared.SourceRoot, Is.EqualTo(cache));
            AssertTree(fs, cache, fixture.Stock);
            await fixture.Preparation.VerifyStockAsync(prepared, CancellationToken.None);
            Assert.That(fs.Directory.Exists(older), Is.False, "The verified cache supersedes the older tree.");
        }
        Assert.That(fs.File.ReadAllBytes(At(fs, fixture.Install, BUNDLE)), Is.EqualTo(userBundle));
        fixture.Steam.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Explicit pinned depot acquisition fills missing source bytes and still verifies the complete publisher contract.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task MissingBaseline_UsesExactSteamSelectorsAndVerifiesReturnedBytes()
    {
        Fixture fixture = Create();
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        var baseline = fixture.Patch.FullSource!.Baselines[0] with { SteamDepots = [new FullSourceSteamDepot(954851, 123456)] };
        fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource with { Baselines = [baseline] } };
        fixture.Steam.Setup(service => service.DownloadDepotsAsync(954850, It.IsAny<IReadOnlyList<SteamDepot>>(),
                It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((uint _, IReadOnlyList<SteamDepot> depots, string root, IProgress<SteamDownloadProgress> _, CancellationToken _) =>
            {
                Assert.That(depots, Is.EqualTo(new[] { new SteamDepot(954851, 123456, 0) }));
                CopyTree(fixture.Fs, fixture.StockRoot, root, fixture.Stock);
                return Task.CompletedTask;
            });
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        AssertTree(fixture.Fs, target.SourceRoot, fixture.Target);
        fixture.Steam.VerifyAll();
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, fixture.Install, BUNDLE)), Is.False);
    }

    /// <summary>
    /// A storefront response with bytes outside its complete independent baseline contract cannot stage a release.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task WrongStorefrontBytes_AreRejected()
    {
        Fixture fixture = Create();
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, BUNDLE));
        var baseline = fixture.Patch.FullSource!.Baselines[0] with { SteamDepots = [new FullSourceSteamDepot(954851, 123456)] };
        fixture.Patch = fixture.Patch with { FullSource = fixture.Patch.FullSource with { Baselines = [baseline] } };
        fixture.Steam.Setup(service => service.DownloadDepotsAsync(It.IsAny<uint>(), It.IsAny<IReadOnlyList<SteamDepot>>(),
                It.IsAny<string>(), It.IsAny<IProgress<SteamDownloadProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((uint _, IReadOnlyList<SteamDepot> _, string root, IProgress<SteamDownloadProgress> _, CancellationToken _) =>
            {
                Put(fixture.Fs, root, BUNDLE, [1, 2, 3]);
                return Task.CompletedTask;
            });
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None));
    }

    [TestCase(true)]
    [TestCase(false)]
    [Platform("Linux")]
    public async Task LegacyUpgradeCountsTheRetainedLinuxBackupOnlyAtItsOriginalRoot(bool originalRoot)
    {
        using var native = new NativeLinuxFixture("-retained-backup");
        var fixture = Create(native.FileSystem, native.Root, legacyGame: true);
        fixture.Os.Setup(os => os.IsWindows()).Returns(false);
        fixture.Os.Setup(os => os.IsLinux()).Returns(true);
        var fs = fixture.Fs;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        var cache = new CacheService(fs, new ZipFileService(fs), services.GetRequiredService<IInstallationStateService>());
        Mock.Get(services.GetRequiredService<ICacheService>())
            .Setup(c => c.OpenRestore(fixture.Install, It.IsAny<CancellationToken>(), It.IsAny<Action<LogMessage>>(), false, null))
            .Returns(() => cache.OpenRestore(fixture.Install, CancellationToken.None));
        Task Run(InstallPlan plan) => service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        await Run(await SelectedPlan(fixture));
        string digest = BackupHash(fixture);
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        await Run(uninstall);
        string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        string retained = fs.Directory.GetFiles(storage, "*-released-stock.zip").Single();
        if (!originalRoot)
        {
            byte[] manifest = new StockArchive(fs, new ZipFileService(fs)).ReadEmbeddedManifest(retained)!;
            string file = FullSourceInstallationService.ReleasedStockArchiveName(At(fs, fixture.Root, "other"), manifest, false);
            fs.File.Move(retained, At(fs, storage, file));
        }
        Put(fs, fixture.Install, "empty/notes.txt", "player note"u8.ToArray());
        cache.RecursivelyCreateCache(fixture.Install);
        Put(fs, fixture.Install, "KSP2_x64_Data/Managed/Assembly-CSharp.dll", "legacy overlay"u8.ToArray());
        var next = await SelectedPlan(fixture);
        fixture.Entry.KeepStockBackup = false;
        long minimum = 0;
        next.ConfirmConversionAsync = estimate =>
        {
            minimum = estimate.InstallBytes;
            return Task.FromResult<bool?>(null);
        };
        await Assert.CatchAsync<OperationCanceledException>(() => Run(next));
        Assert.That(minimum, Is.Positive);
        fixture.Entry.KeepStockBackup = true;
        fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(minimum + 8192);
        next.ConfirmConversionAsync = estimate =>
        {
            Assert.That(estimate.InstallBytes == minimum, Is.EqualTo(originalRoot));
            return Task.FromResult<bool?>(true);
        };
        if (!originalRoot)
        {
            await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => Run(next));
            Assert.That(fs.File.Exists(BackupPath(fixture)), Is.True);
            return;
        }
        await Run(next);
        Assert.That(BackupHash(fixture), Is.EqualTo(digest));
        Assert.That(fs.File.Exists(retained), Is.False);
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LegacyUpgradeUsesOnlyTheRetainedBackupForTheOriginalStorefront(bool matchingStore)
    {
        var fixture = Create(legacyGame: true);
        var fs = fixture.Fs;
        string otherRoot = At(fs, fixture.Root, "other-stock");
        var originals = fixture.Stock.Files.ToDictionary(file => file.Path,
            file => fs.File.ReadAllBytes(At(fs, fixture.StockRoot, file.Path)));
        originals[Ksp2Install.KSP2_EXE_NAME][0] ^= 1;
        var other = PutManifest(fs, otherRoot, "other-storefront", originals);
        string artifact = At(fs, fixture.Root, "two-stores");
        var pipeline = new ReleaseRecipePipeline(fs, _ => { });
        var publication = pipeline.PublishHosted(At(fs, fixture.Root, "frozen-target"), fixture.Target,
            [new ReleaseRecipeSourceTree(fixture.StockRoot, fixture.Stock, []), new ReleaseRecipeSourceTree(otherRoot, other, [])], artifact);
        fixture.Artifact = artifact;
        fixture.Patch = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            "https://fixture.test/build/release.json", "https://fixture-backup.test/build/release.json",
            [new FullSourceBaselineDefinition(fixture.Stock.ToJson(), []), new FullSourceBaselineDefinition(other.ToJson(), [])], DateTime.UtcNow);
        fixture.Entry.KeepStockBackup = true;
        using var services = (ServiceProvider)Services(fixture);
        var service = services.GetRequiredService<IInstallPlanService>();
        Task Run(InstallPlan plan) => service.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);
        await Run(await SelectedPlan(fixture));
        string digest = BackupHash(fixture);
        var uninstall = new InstallPlan();
        uninstall.Uninstall();
        await Run(uninstall);
        if (!matchingStore)
        {
            string storage = At(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
            string file = fs.Directory.GetFiles(storage, "*-released-stock.zip").Single();
            fs.File.Move(file, At(fs, storage, FullSourceInstallationService.ReleasedStockArchiveName(
                fixture.Install, other.ToJson(), true)));
        }
        PutLegacyBackup(fixture);
        Mock.Get(services.GetRequiredService<ICacheRestore>()).Setup(cache => cache.Restore(false, true))
            .Callback(() => fs.File.Delete(BackupPath(fixture)));
        var next = await SelectedPlan(fixture);
        long minimum = 0;
        fixture.Entry.KeepStockBackup = false;
        next.ConfirmConversionAsync = estimate =>
        {
            minimum = estimate.InstallBytes;
            return Task.FromResult<bool?>(null);
        };
        await Assert.CatchAsync<OperationCanceledException>(() => Run(next));
        Assert.That(minimum, Is.Positive);
        fixture.Entry.KeepStockBackup = true;
        fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(minimum + 8192);
        next.ConfirmConversionAsync = estimate =>
        {
            Assert.That(estimate.InstallBytes == minimum, Is.EqualTo(matchingStore));
            return Task.FromResult<bool?>(true);
        };
        if (!matchingStore)
        {
            await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => Run(next));
            Assert.That(fs.File.Exists(BackupPath(fixture)), Is.True);
            return;
        }
        await Run(next);
        Assert.That(BackupHash(fixture), Is.EqualTo(digest));
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FirstConversionBudgetsForANewBackupWhenTheProfileHasMoved(bool oldBackup)
    {
        var fixture = Create();
        var fs = fixture.Fs;
        fixture.Entry.KeepStockBackup = true;
        if (oldBackup)
        {
            string previous = FullSourceInstallationService.ReleasedStockArchiveName(
                At(fs, fixture.Root, "previous-game"), fixture.Stock.ToJson(), true);
            Put(fs, fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}/{previous}", "other folder"u8.ToArray());
        }
        using var services = (ServiceProvider)Services(fixture);
        var installer = services.GetRequiredService<IInstallPlanService>();
        var plan = await SelectedPlan(fixture);
        long shown = 0;
        plan.ConfirmConversionAsync = estimate =>
        {
            shown = estimate.InstallBytes;
            fixture.Space.Setup(space => space.GetAvailableFreeSpace(It.IsAny<string>())).Returns(shown);
            return Task.FromResult<bool?>(true);
        };

        await installer.ApplyToFolder(plan, fixture.Install, _ => { }, (_, _) => { }, (_, _) => { }, CancellationToken.None);

        Assert.That(shown, Is.Positive);
        AssertTree(fs, fixture.Install, fixture.Target);
    }

    /// <summary>
    /// Stock ownership prepared for one configured installation cannot initialize another installation's catalog.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StockPreparationFromAnotherInstall_IsRejectedBeforeCatalogPublication()
    {
        Fixture fixture = Create();
        string otherRoot = At(fixture.Fs, fixture.Root, "other-game");
        CopyTree(fixture.Fs, fixture.StockRoot, otherRoot, fixture.Stock);
        var other = new Ksp2InstallEntry { ExePath = At(fixture.Fs, otherRoot, Ksp2Install.KSP2_EXE_NAME), Name = "Other fixture" };
        fixture.Config.Ksp2Installs.Add(other);
        var target = await fixture.Preparation.FetchTargetAsync(RELEASE_ID, CHANNEL, CancellationToken.None);
        var original = await fixture.Preparation.FetchStockAsync(fixture.Entry.Id, CancellationToken.None);
        var coordinator = fixture.Coordinator();
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await coordinator.ApplyAsync(other.Id, target, original, false, _ => { }, CancellationToken.None));
        Assert.That(coordinator.HasCatalog(otherRoot), Is.False);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, otherRoot, "uninstall.zip")), Is.False);
        AssertTree(fixture.Fs, otherRoot, fixture.Stock);
        AssertTree(fixture.Fs, fixture.Install, fixture.Stock);
    }
}
