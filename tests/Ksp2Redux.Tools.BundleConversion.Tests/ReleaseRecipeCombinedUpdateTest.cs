using System.Security.Cryptography;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Testably.Abstractions.Testing;

namespace Ksp2Redux.Tools.BundleConversion.Tests;

/// <summary>
/// Verifies that the updates of skipped builds combine into one update that reads only the installed build.
/// </summary>
public class ReleaseRecipeCombinedUpdateTest
{
    private const string ROOT = @"C:\Combined";
    private const string STAGE = ROOT + @"\stage";

    private MockFileSystem _fileSystem = null!;
    private ReleaseRecipePipeline _pipeline = null!;

    private sealed record Build(string Root, StockBaselineManifest Contract, Dictionary<string, byte[]> Files);
    private sealed record Update(string Root, ReleaseRecipeManifest Manifest);

    /// <summary>Create an isolated Windows filesystem before each test.</summary>
    [SetUp]
    public void SetUp()
    {
        _fileSystem = new MockFileSystem(options => options.SimulatingOperatingSystem(SimulationMode.Windows));
        _fileSystem.Directory.CreateDirectory(ROOT);
        _pipeline = new ReleaseRecipePipeline(_fileSystem, _ => { });
    }

    /// <summary>
    /// Follow every way a file can reach the newest build. It can stay the same, change more than once, move, change
    /// back, disappear, or first appear in a build that was skipped.
    /// </summary>
    [Test]
    public void FilesChangedInSkippedBuildsAreBuiltFromTheInstalledBuild()
    {
        byte[] first = RandomBytes(400000, 1);
        byte[] second = RandomBytes(300000, 2);
        byte[] added = RandomBytes(200000, 3);
        byte[] late = RandomBytes(90000, 4);
        byte[] edited = [.. first[..150000], .. added[..70000], .. first[150000..]];
        var builds = new[]
        {
            WriteBuild(("same.bin", second), ("edited.bin", first), ("back.bin", second[..200000]), ("old-name.bin", late), ("gone.bin", [1])),
            WriteBuild(("same.bin", second), ("edited.bin", edited), ("back.bin", added), ("old-name.bin", late), ("added.bin", added)),
            WriteBuild(("same.bin", second), ("edited.bin", [.. edited, .. late]), ("back.bin", [2]), ("new-name.bin", late), ("moved.bin", added)),
            WriteBuild(("same.bin", second), ("edited.bin", [.. edited[100000..], .. second[..50000]]), ("back.bin", second[..200000]),
                ("new-name.bin", late), ("moved.bin", added), ("again.bin", [.. added[50000..], .. first[..60000]]), ("empty.bin", []))
        };

        var manifest = AssertCombines(builds);

        var copies = manifest.Variants[0].ExactCopies!;
        Assert.That(copies["same.bin"], Is.EqualTo("same.bin"));
        Assert.That(copies["back.bin"], Is.EqualTo("back.bin"));
        Assert.That(copies["new-name.bin"], Is.EqualTo("old-name.bin"));
        Assert.That(copies, Does.Not.ContainKey("moved.bin"));
    }

    /// <summary>Rebuild repacked bundles whose decompressed data changed in more than one skipped build.</summary>
    [Test]
    public void BundlesChangedInSkippedBuildsAreBuiltFromTheInstalledBuild()
    {
        byte[] data = RandomBytes(600000, 5);
        byte[] more = RandomBytes(150000, 6);
        byte[] changed = [.. data[..200000], .. more, .. data[260000..]];
        byte[] last = [.. changed[..500000], .. RandomBytes(40000, 7), .. changed[500000..]];

        var manifest = AssertCombines(
            WriteBuild(("game.bundle", Canonical(("data", data), ("other", more[..60000]))), ("raw.bin", data[..100000])),
            WriteBuild(("game.bundle", Canonical(("data", changed), ("other", more[..60000]))), ("raw.bin", data[..100000])),
            WriteBuild(("game.bundle", Canonical(("data", last), ("extra", changed[150000..300000]), ("other", more[..60000]))),
                ("raw.bin", [.. data[..90000], .. more[..20000]])));

        var bundle = manifest.Variants[0].Files.Single(file => file.Path == "game.bundle").Recipe;
        Assert.That(bundle.Sources.Single().Kind, Is.EqualTo(BundleRecipeSourceKind.UnityFsData));
        long reused = bundle.Entries.SelectMany(entry => entry.Segments)
            .Where(segment => segment.Kind == BundleRecipeSegmentKind.Source).Sum(segment => segment.Length);
        Assert.That(reused, Is.GreaterThan(data.Length / 2), "Unchanged data has to come from the installed bundle");
    }

    /// <summary>Combine chains of random edits, moves, copies and reversions, for plain files and bundles.</summary>
    /// <param name="seed">The seed of the generated builds.</param>
    [Test]
    public void RandomChainsBuildTheNewestBuildExactly([Range(1, 12)] int seed)
    {
        var random = new Random(seed);
        var data = Enumerable.Range(0, 5).ToDictionary(index => $"file-{index}{(index < 2 ? ".bundle" : ".bin")}",
            index => RandomBytes(random.Next(50000, 300000), seed * 100 + index));
        var history = new List<Dictionary<string, byte[]>> { data };
        for (int build = 1; build < 6; build++)
        {
            data = new Dictionary<string, byte[]>(data);
            for (int edit = 0; edit < 4; edit++)
            {
                var names = data.Keys.Order(StringComparer.Ordinal).ToArray();
                string name = names[random.Next(names.Length)];
                byte[] bytes = data[name];
                byte[] other = data[names[random.Next(names.Length)]];
                int start = random.Next(bytes.Length);
                int end = random.Next(start, bytes.Length);
                int otherStart = random.Next(other.Length);
                data[name] = random.Next(6) switch
                {
                    0 => [.. bytes[..start], .. RandomBytes(random.Next(1, 60000), random.Next()), .. bytes[end..]],
                    1 => [.. bytes[..start], .. bytes[end..], 1],
                    2 => [.. bytes, .. other[otherStart..]],
                    3 => history[random.Next(history.Count)].GetValueOrDefault(name, bytes),
                    4 => other,
                    _ => [.. bytes[start..], .. other[..otherStart], .. bytes[..start], 2]
                };
                if (random.Next(5) == 0)
                    data[$"added-{build}-{edit}.bin"] = data[name];
                if (random.Next(8) == 0)
                    data.Remove(name);
            }
            history.Add(data);
        }

        AssertCombines(history.Select(files => WriteBuild(files.Select(file =>
            (file.Key, file.Key.EndsWith(".bundle") ? Canonical(("data", file.Value)) : file.Value)).ToArray())).ToArray());
    }

    /// <summary>Refuse updates that belong to different chains, whichever way round they are given.</summary>
    [Test]
    public void UpdatesThatDoNotFollowEachOtherAreRefused()
    {
        var builds = Enumerable.Range(0, 4).Select(index => WriteBuild(("a.bin", RandomBytes(50000, index)))).ToArray();
        var first = PublishUpdate(builds[0], builds[1]).Manifest;
        var last = PublishUpdate(builds[2], builds[3]).Manifest;

        Assert.Throws<InvalidDataException>(() => ReleaseRecipePipeline.CombineUpdates(first, last));
        Assert.Throws<InvalidDataException>(() => ReleaseRecipePipeline.CombineUpdates(last, first));
    }

    /// <summary>
    /// Refuse a bundle that one build stored as a plain file and the next one read as decompressed data, because the
    /// first recipe does not say where that data is.
    /// </summary>
    [Test]
    public void BundleReadInAnotherFormThanItWasBuiltInIsRefused()
    {
        byte[] data = RandomBytes(300000, 8);
        var installed = WriteBuild(("game.bundle", Canonical(("data", data))));
        var skipped = WriteBuild(("game.bundle", SyntheticBundles.Bundle(true, ("data", [.. data[..200000], 1], false))));
        var newest = WriteBuild(("game.bundle", Canonical(("data", [.. data[..200000], 1, 2]))));
        var first = PublishUpdate(installed, skipped, canonical: false).Manifest;
        var last = PublishUpdate(skipped, newest).Manifest;

        var failure = Assert.Throws<InvalidDataException>(() => ReleaseRecipePipeline.CombineUpdates(first, last));
        Assert.That(failure!.Message, Does.Contain("game.bundle"));
    }

    /// <summary>Keep the ordinary checks of the downloaded packs, the installed files and the release contract.</summary>
    /// <param name="damage">The input that differs from its published identity.</param>
    [TestCase("pack")]
    [TestCase("source")]
    [TestCase("target")]
    public void DamagedInputsAreRefusedBeforeAnythingIsStaged(string damage)
    {
        byte[] data = RandomBytes(200000, 9);
        var builds = new[]
        {
            WriteBuild(("a.bin", data)),
            WriteBuild(("a.bin", [.. data, .. RandomBytes(50000, 10)])),
            WriteBuild(("a.bin", [.. data, .. RandomBytes(50000, 10), 3]))
        };
        var updates = Updates(builds);
        var combined = ReleaseRecipePipeline.CombineUpdates(updates[0].Manifest, updates[1].Manifest);
        if (damage != "target")
        {
            string path = damage == "pack" ? Packs(updates)[0] : builds[0].Root + @"\a.bin";
            byte[] bytes = _fileSystem.File.ReadAllBytes(path);
            bytes[1000] ^= 1;
            _fileSystem.File.WriteAllBytes(path, bytes);
        }

        string target = Digest(builds[damage == "target" ? 1 : 2].Contract.ToJson());
        Assert.Throws<InvalidDataException>(() =>
            _pipeline.PrepareCombined(combined, target, Packs(updates), builds[0].Root, builds[0].Contract, STAGE));
        Assert.That(_fileSystem.Directory.Exists(STAGE), Is.False);
    }

    // Combines the updates between these builds, applies the result to the first one and compares every file.
    private ReleaseRecipeManifest AssertCombines(params Build[] builds)
    {
        var updates = Updates(builds);
        var combined = updates[^1].Manifest;
        for (int index = updates.Length - 2; index >= 0; index--)
            combined = ReleaseRecipePipeline.CombineUpdates(updates[index].Manifest, combined);

        // Only the installed build may be read, so the ones between have to be gone.
        foreach (var skipped in builds.Skip(1))
            _fileSystem.Directory.Delete(skipped.Root, true);
        string[] packs = Packs(updates);
        var needed = ReleaseRecipePipeline.GetRequiredPackIndices(combined, builds[0].Contract).ToHashSet();
        _pipeline.PrepareCombined(combined, Digest(builds[^1].Contract.ToJson()),
            packs.Select((path, index) => needed.Contains(index) ? path : null).ToArray(), builds[0].Root, builds[0].Contract, STAGE);

        Assert.That(_fileSystem.Directory.GetFiles(STAGE).Select(path => _fileSystem.Path.GetFileName(path)),
            Is.EquivalentTo(builds[^1].Files.Keys));
        Assert.Multiple(() =>
        {
            foreach (var (path, bytes) in builds[^1].Files)
                Assert.That(_fileSystem.File.ReadAllBytes(STAGE + @"\" + path).AsSpan().SequenceEqual(bytes), Is.True, path);
        });
        return combined;
    }

    private Update[] Updates(Build[] builds) => builds.Zip(builds.Skip(1), (from, to) => PublishUpdate(from, to)).ToArray();

    private static string[] Packs(Update[] updates) => updates.SelectMany(update =>
        Enumerable.Range(0, update.Manifest.Packs.Count).Select(index => update.Root + $@"\pack-{index:D6}.bin")).ToArray();

    private Update PublishUpdate(Build from, Build to, bool canonical = true)
    {
        string root = ROOT + @"\update-" + _fileSystem.Directory.GetDirectories(ROOT).Length;
        var sources = from.Files.Keys.Order(StringComparer.Ordinal).Select(path => new ReleaseRecipeSource(path,
            path.EndsWith(".bundle") ? BundleRecipeSourceKind.UnityFsData : BundleRecipeSourceKind.RawFile)).ToArray();
        var bundles = to.Files.Keys.Where(path => canonical && path.EndsWith(".bundle")).ToHashSet(StringComparer.Ordinal);
        var published = _pipeline.PublishHosted(to.Root, to.Contract, [new ReleaseRecipeSourceTree(from.Root, from.Contract, sources)],
            root, canonicalPaths: bundles);
        return new Update(root, _pipeline.Inspect(root, published.ArtifactSha256, published.TargetManifestSha256));
    }

    private Build WriteBuild(params (string Path, byte[] Bytes)[] files)
    {
        string root = ROOT + @"\build-" + _fileSystem.Directory.GetDirectories(ROOT).Length;
        _fileSystem.Directory.CreateDirectory(root);
        foreach (var (path, bytes) in files)
            _fileSystem.File.WriteAllBytes(root + @"\" + path, bytes);
        var contract = new StockBaselineManifest("Combined test", "Independent test fixture contract",
            files.Select(file => new StockBaselineFile(file.Path, file.Bytes.Length, Digest(file.Bytes))));
        return new Build(root, contract, files.ToDictionary(file => file.Path, file => file.Bytes));
    }

    private static byte[] Canonical(params (string Name, byte[] Data)[] entries)
    {
        using var native = new MemoryStream(SyntheticBundles.Bundle(false, entries.Select(entry => (entry.Name, entry.Data, false)).ToArray()));
        using var output = new MemoryStream();
        BundleRecipe.Canonicalize(native, output);
        return output.ToArray();
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] RandomBytes(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
