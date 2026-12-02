using System.Diagnostics;
using System.Text.Json;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.BundleConversion.Tests;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Cli.Infrastructure;
using Ksp2Redux.Tools.Cli.Settings;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Feeds;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Ksp2Redux.Tools.Launcher.Tests.Services.Feeds;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourcePreparationServiceTest
{
    private const string BENCHMARK_HOST = "https://publisher.fixture.test";
    private const string REMOVED_FILE = "KSP2_x64_Data/StreamingAssets/obsolete.bin";

    // Only compiled when the benchmark driver explicitly imports Benchmark.targets.
    [Test, NonParallelizable]
    public async Task BenchmarkSyntheticColdInstallAsync()
    {
        var fs = new RealFileSystem();
        var os = new OperatingSystemService();
        if (!os.IsWindows() && !os.IsLinux())
            throw new PlatformNotSupportedException("The launcher requires a Windows or Linux transaction adapter.");
        string root = SystemEnvironmentProvider.Instance.GetEnvironmentVariable("OMNI_BENCHMARK_ROOT")
            ?? throw new InvalidOperationException("Run the cold install benchmark driver.");
        string stockRoot = At(fs, root, "stock");
        string artifact = At(fs, root, "artifacts");
        string manifestPath = At(fs, root, "feed.json");
        if (SystemEnvironmentProvider.Instance.GetEnvironmentVariable("OMNI_BENCHMARK_PUBLISH") == "1")
        {
            PublishColdFixture(fs, os, root, stockRoot, artifact, manifestPath);
            return;
        }
        byte[] metadata = fs.File.ReadAllBytes(manifestPath);
        var feed = JsonSerializer.Deserialize<ReleaseManifest>(metadata)!;
        var patch = feed.Patches.Single();
        var stock = StockBaselineManifest.FromJson(patch.FullSource!.Baselines.Single().Manifest);
        var target = StockBaselineManifest.FromJson(patch.FullSource.TargetManifest);
        string run = At(fs, root, "run");
        Assert.That(fs.Directory.Exists(run), Is.False, "Each sample requires a fresh game and launcher storage.");

        await using var server = new LoopbackReleaseServer();
        using var handler = server.Handler();
        var assets = fs.Directory.GetFiles(artifact).ToDictionary(path => "/" + fs.Path.GetFileName(path), fs.File.ReadAllBytes);
        assets.Add("/feed.json", metadata);
        server.Respond = (request, stream, ct) => assets.TryGetValue(request.Path, out byte[]? body)
            ? LoopbackReleaseServer.ReplyAsync(stream, body, 200, ct)
            : LoopbackReleaseServer.ReplyAsync(stream, Array.Empty<byte>(), 404, ct);
        var fixture = new Fixture(fs, run, stockRoot, stock, target, artifact, null!,
            configuration => new ManifestReleasesFeedProviderService(new ExecutingAssemblyService(), configuration,
                Mock.Of<ILogService>(), handler), suppliedFeed: feed, suppliedPatch: patch);
        fixture.Config.Feeds.Single().R2ManifestUrl = fixture.Config.Feeds.Single().GitHubManifestUrl = BENCHMARK_HOST + "/feed.json";
        fixture.Os.Setup(service => service.IsWindows()).Returns(os.IsWindows());
        fixture.Os.Setup(service => service.IsLinux()).Returns(os.IsLinux());
        fixture.Space.Setup(service => service.GetAvailableFreeSpace(It.IsAny<string>())).Returns((string path) =>
            fs.DriveInfo.New(fs.Path.GetPathRoot(path)!).AvailableFreeSpace);
        using var services = (ServiceProvider)Services(fixture);
        using var log = new StringWriter();
        var context = new CliContext(services, new CliOutput(log, isJson: true));
        var settings = new InstallSettings { Channel = CHANNEL, Version = VERSION, Install = fixture.Entry.Id.ToString() };
        var before = RecipePerformance.Snapshot();
        var timer = new Stopwatch();
        using var progress = new InstallProgressWriter(timer);
        TextWriter original = Console.Error;
        int code;
        try
        {
            Console.SetError(progress);
            timer.Start();
            code = await new InstallCommand().RunWithContextAsync(context, settings);
        }
        finally
        {
            timer.Stop();
            Console.SetError(original);
        }
        var phases = RecipePerformance.Snapshot().ToDictionary(pair => pair.Key,
            pair => pair.Value - before.GetValueOrDefault(pair.Key));
        Assert.That(code, Is.Zero, log.ToString() + string.Join("\n", progress.Events.Select(item => item.Message)));
        var installed = fixture.Coordinator().Reconcile(fixture.Entry.Id);
        Assert.That(installed?.TransactionResult, Is.EqualTo(InstallTransactionResult.Committed));
        Assert.That(installed?.Release?.ReleaseId, Is.EqualTo(RELEASE_ID));
        AssertTree(fs, fixture.Install, target);
        Assert.That(fs.File.Exists(At(fs, fixture.Install, REMOVED_FILE)), Is.False);
        Assert.That(fs.File.ReadAllText(At(fs, fixture.Install, "mods/user.txt")), Is.EqualTo("unknown user bytes retained"));
        string archive = At(fs, fixture.Install, "uninstall.zip");
        await new StockArchive(fs, new ZipFileService(fs)).VerifyAsync(archive, stock);
        Assert.That(server.Requests.Select(request => request.Path).Distinct(), Is.EquivalentTo(assets.Keys));
        fs.File.WriteAllText(At(fs, run, "sample.json"), JsonSerializer.Serialize(new
        {
            seconds = timer.Elapsed.TotalSeconds, phases,
            progress = progress.Events.Select(item => new { seconds = item.Seconds, message = item.Message }),
            target_sha256 = patch.FullSource.TargetManifestSha256,
            stock_bytes = stock.TotalBytes, installed_bytes = target.TotalBytes, installed_files = target.Files.Count,
            download_bytes = patch.FullSource.DownloadBytes, recovery_zip_bytes = fs.FileInfo.New(archive).Length
        }));
    }

    // The CLI emits progress to stderr. Keep the source revision's own phase boundaries and wording.
    private sealed class InstallProgressWriter(Stopwatch timer) : StringWriter
    {
        internal List<(double Seconds, string Message)> Events { get; } = new();

        public override void WriteLine(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                Events.Add((timer.Elapsed.TotalSeconds, value));
        }
    }

    private static void PublishColdFixture(RealFileSystem fs, OperatingSystemService os, string root,
        string stockRoot, string artifact, string manifestPath)
    {
        const int kib = 1024;
        const int mib = 1024 * kib;
        var random = new Random(178);
        var edits = new Random(179);
        string targetRoot = At(fs, root, "target");
        var stockFiles = new List<StockBaselineFile>();
        var targetFiles = new List<StockBaselineFile>();
        var sources = new List<ReleaseRecipeSource>();
        var canonicalPaths = new HashSet<string>();
        WritePair(Ksp2Install.KSP2_EXE_NAME, "synthetic executable"u8.ToArray());

        // Stock has many small bundles, while a few large ones account for most bytes.
        int bundle = 0;
        foreach (var (count, size) in new[] { (64, 64 * kib), (32, 512 * kib), (16, 4 * mib), (8, 16 * mib), (2, 64 * mib) })
        {
            for (int index = 0; index < count; index++, bundle++)
            {
                string path = $"KSP2_x64_Data/StreamingAssets/aa/StandaloneWindows64/content-{bundle:D3}.bundle";
                byte[] data = new byte[size];
                for (int offset = 0; offset < data.Length; offset += 32 * kib)
                {
                    random.NextBytes(data.AsSpan(offset, 16 * kib));
                    Array.Copy(data, offset, data, offset + 16 * kib, 16 * kib);
                }
                byte[] original = CanonicalBundle(data);
                if (bundle % 4 == 0)
                {
                    WritePair(path, original);
                    continue;
                }
                edits.NextBytes(data.AsSpan(size / 4, size / 12));
                WritePair(path, original, CanonicalBundle(data));
                sources.Add(new(path, BundleRecipeSourceKind.UnityFsData));
                canonicalPaths.Add(path);
            }
        }
        for (int index = 0; index < 44; index++)
        {
            string path = $"KSP2_x64_Data/StreamingAssets/Audio/GeneratedSoundBanks/Windows/media-{index:D2}.wem";
            byte[] data = new byte[index % 8 == 0 ? mib : 128 * kib];
            random.NextBytes(data);
            if (index % 4 != 0)
            {
                WritePair(path, data);
                continue;
            }
            byte[] changed = (byte[])data.Clone();
            edits.NextBytes(changed.AsSpan(0, changed.Length / 4));
            WritePair(path, data, changed);
            sources.Add(new(path, BundleRecipeSourceKind.RawFile));
        }
        for (int index = 0; index < 16; index++)
        {
            byte[] data = new byte[32 * kib];
            random.NextBytes(data);
            WritePair($"KSP2_x64_Data/Plugins/shared-{index:D2}.bin", data);
        }
        byte[] removed = new byte[512 * kib];
        random.NextBytes(removed);
        Write(stockRoot, stockFiles, REMOVED_FILE, removed);
        byte[] added = new byte[2 * mib];
        edits.NextBytes(added);
        Write(targetRoot, targetFiles, "Redux/new.bin", added);

        var stock = Manifest(stockRoot, "benchmark-stock", stockFiles);
        var target = Manifest(targetRoot, RELEASE_ID, targetFiles);
        var pipeline = new ReleaseRecipePipeline(fs);
        var sourceTree = new ReleaseRecipeSourceTree(stockRoot, stock, sources);
        var publication = pipeline.PublishHosted(targetRoot, target, new[] { sourceTree }, artifact,
            canonicalPaths: canonicalPaths);
        var patch = pipeline.CreateFeedEntry(artifact, publication, RELEASE_ID, CHANNEL, VERSION,
            BENCHMARK_HOST + "/release.json", BENCHMARK_HOST + "/release.json",
            new() { new FullSourceBaselineDefinition(stock.ToJson(), new()) }, DateTime.UnixEpoch);
        var feed = new ReleaseManifest { Channel = CHANNEL, SchemaVersion = 3, GeneratedAt = DateTime.UnixEpoch, Patches = new() { patch } };
        fs.File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(feed));

        void WritePair(string path, byte[] original, byte[]? changed = null)
        {
            Write(stockRoot, stockFiles, path, original);
            Write(targetRoot, targetFiles, path, changed ?? original);
        }

        void Write(string tree, List<StockBaselineFile> files, string path, byte[] data)
        {
            Put(fs, tree, path, data);
            files.Add(new StockBaselineFile(path, data.Length, Digest(data)));
        }

        StockBaselineManifest Manifest(string tree, string identity, List<StockBaselineFile> files)
        {
            fs.Directory.CreateDirectory(At(fs, tree, "empty"));
            var manifest = new StockBaselineManifest(identity, "Synthetic cold install benchmark", files, new[] { "empty" });
            if (!os.IsLinux())
                return manifest;
            return new StockBaselineManifest(identity, manifest.Provenance, manifest.Files.Select(file => file with
                { UnixMode = StockArchive.ReadUnixPermissions(fs, At(fs, tree, file.Path)) }), manifest.Directories,
                manifest.Directories.ToDictionary(dir => dir, dir => StockArchive.ReadUnixPermissions(fs, At(fs, tree, dir))!.Value));
        }

        static byte[] CanonicalBundle(byte[] bytes)
        {
            using var input = new MemoryStream(SyntheticBundles.Bundle(false, ("fixture.resS", bytes, false)));
            using var output = new MemoryStream();
            BundleRecipe.Canonicalize(input, output);
            return output.ToArray();
        }
    }
}
