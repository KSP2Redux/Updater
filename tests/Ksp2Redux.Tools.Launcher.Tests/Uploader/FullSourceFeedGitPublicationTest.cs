using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Ksp2Redux.Tools.Common.Models;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Uploader;

namespace Ksp2Redux.Tools.Launcher.Tests.Uploader;

/// <summary>
/// The rolling internal feed is bounded by oldest-first eviction and published by a real non-forced Git push.
/// Git runs against a disposable local bare remote; nothing touches a live feed.
/// </summary>
[NonParallelizable]
public class FullSourceFeedGitPublicationTest
{
    private const string FEED = "Manifest.Develop.v3.json";
    private const string BRANCH = "main";
    private string _root = "";
    private string _remote = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"feed-git-test-{Guid.NewGuid():N}");
        _remote = Path.Combine(_root, "remote.git");
        Directory.CreateDirectory(_root);
        Git(_root, "init", "--quiet", "--bare", "--initial-branch=" + BRANCH, _remote);
        Git(_remote, "config", "uploadpack.allowFilter", "true");
        Git(_remote, "config", "uploadpack.allowAnySHA1InWant", "true");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private static string Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = "Fixture";
        start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = "fixture@example.test";
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, $"git {string.Join(' ', arguments)}: {error}");
        return output.Trim();
    }

    /// <summary>Commit the given files on the remote branch through a throwaway clone.</summary>
    private void Commit(string message, params (string Path, string Content)[] files)
    {
        string work = Path.Combine(_root, $"work-{Guid.NewGuid():N}");
        Git(_root, "init", "--quiet", "--initial-branch=" + BRANCH, work);
        if (Git(_remote, "for-each-ref", "refs/heads").Length != 0)
            Git(work, "pull", "--quiet", _remote, BRANCH);
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, path))!);
            File.WriteAllBytes(Path.Combine(work, path), Encoding.UTF8.GetBytes(content));
        }
        Git(work, "add", "-A");
        Git(work, "commit", "--quiet", "-m", message);
        Git(work, "push", "--quiet", _remote, $"HEAD:refs/heads/{BRANCH}");
    }

    private string Tip => Git(_remote, "rev-parse", $"refs/heads/{BRANCH}");
    private string BlobAt(string path) => Git(_remote, "rev-parse", $"refs/heads/{BRANCH}:{path}");
    private GitFeedPublisher Publisher(string? token = null) => new(new Uri(_remote).AbsoluteUri, BRANCH, token);

    private static int ResidueCount() =>
        Directory.EnumerateDirectories(Path.GetTempPath(), "ksp2redux-feed-*").Count();

    [Test]
    public async Task OversizedFeed_IsPushedAsOneFastForwardCommitThatChangesOnlyTheFeed()
    {
        string old = "{\"old\":true}";
        Commit("seed", (FEED, old), ("README.md", "keep"), ("other/swinfo.json", "{\"version\":\"1\"}"));
        string baseTip = Tip;
        string expected = BlobAt(FEED);
        // Larger than the 40 MB payload GitHub rejected through its Contents and Blob APIs.
        var content = new byte[46 * 1024 * 1024];
        new Random(7).NextBytes(content);
        for (int i = 0; i < content.Length; i++)
            content[i] = (byte)('a' + content[i] % 26);
        int residue = ResidueCount();

        string commit = await Publisher("test-secret-token").PublishAsync(FEED, content, expected, "Update for release 9");

        Assert.Multiple(() =>
        {
            Assert.That(Tip, Is.EqualTo(commit));
            Assert.That(Git(_remote, "rev-list", "--parents", "-n1", commit), Is.EqualTo($"{commit} {baseTip}"));
            Assert.That(Git(_remote, "diff", "--name-only", baseTip, commit), Is.EqualTo(FEED));
            Assert.That(Git(_remote, "merge-base", "--is-ancestor", baseTip, commit), Is.Empty);
            Assert.That(Git(_remote, "cat-file", "-s", $"{commit}:{FEED}"), Is.EqualTo(content.Length.ToString()));
            Assert.That(Git(_remote, "show", $"{commit}:README.md"), Is.EqualTo("keep"));
            Assert.That(ResidueCount(), Is.EqualTo(residue));
        });
    }

    [Test]
    public async Task MissingFeed_IsCreatedAndAFeedThatAppearedMeanwhileIsNotOverwritten()
    {
        Commit("seed", ("README.md", "keep"));
        byte[] content = Encoding.UTF8.GetBytes("{\"new\":true}");

        await Publisher().PublishAsync(FEED, content, null, "create");
        Assert.That(Git(_remote, "show", $"{BRANCH}:{FEED}"), Is.EqualTo("{\"new\":true}"));

        Commit("someone else", (FEED, "{\"theirs\":true}"));
        string tip = Tip;
        Assert.That(async () => await Publisher().PublishAsync(FEED, content, null, "create again"),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contain("changed"));
        Assert.That(Tip, Is.EqualTo(tip));
    }

    [Test]
    public void StaleFeed_IsRejectedAndLeavesTheBranchUntouched()
    {
        Commit("seed", (FEED, "{\"v\":1}"));
        string read = BlobAt(FEED);
        Commit("concurrent publisher", (FEED, "{\"v\":2}"));
        string tip = Tip;

        Assert.That(async () => await Publisher().PublishAsync(FEED, "{\"v\":3}"u8.ToArray(), read, "late"),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contain("changed after it was read"));

        Assert.That(Tip, Is.EqualTo(tip));
    }

    [Test]
    public async Task AlreadyPublishedBytes_ReuseTheBranchTipAfterALostPushReply()
    {
        Commit("seed", (FEED, "{\"v\":1}"));
        string read = BlobAt(FEED);
        Commit("previous publication", (FEED, "{\"v\":2}"));
        string tip = Tip;

        string commit = await Publisher().PublishAsync(FEED, "{\"v\":2}"u8.ToArray(), read, "retry");

        Assert.That(commit, Is.EqualTo(tip));
        Assert.That(Tip, Is.EqualTo(tip));
    }

    [Test]
    public async Task UnrelatedBranchChange_IsKeptWhenTheFeedItselfIsUnchanged()
    {
        Commit("seed", (FEED, "{\"v\":1}"), ("README.md", "one"));
        string read = BlobAt(FEED);
        Commit("unrelated", ("README.md", "two"));
        string unrelatedTip = Tip;

        string commit = await Publisher().PublishAsync(FEED, "{\"v\":2}"u8.ToArray(), read, "publish");

        Assert.That(Git(_remote, "rev-list", "--parents", "-n1", commit), Is.EqualTo($"{commit} {unrelatedTip}"));
        Assert.That(Git(_remote, "show", $"{commit}:README.md"), Is.EqualTo("two"));
        Assert.That(Git(_remote, "show", $"{commit}:{FEED}"), Is.EqualTo("{\"v\":2}"));
    }

    [Test]
    public async Task BranchMovingDuringThePush_IsRetriedOnTheNewTipWithoutForce()
    {
        Commit("seed", (FEED, "{\"v\":1}"), ("README.md", "one"));
        string read = BlobAt(FEED);
        // The first push is overtaken: the hook advances the branch by an unrelated commit before the update lands.
        string hook = Path.Combine(_remote, "hooks", "pre-receive");
        File.WriteAllText(hook, """
            #!/bin/sh
            if [ ! -f "$GIT_DIR/raced" ]; then
              : > "$GIT_DIR/raced"
              unset GIT_QUARANTINE_PATH GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES
              export GIT_AUTHOR_NAME=r GIT_AUTHOR_EMAIL=r@e.test GIT_COMMITTER_NAME=r GIT_COMMITTER_EMAIL=r@e.test
              tip=$(git rev-parse refs/heads/main)
              blob=$(echo raced | git hash-object -w --stdin)
              export GIT_INDEX_FILE="$GIT_DIR/raced.index"
              git read-tree "$tip"
              git update-index --add --cacheinfo 100644,$blob,RACE.txt
              tree=$(git write-tree)
              new=$(git commit-tree "$tree" -p "$tip" -m raced)
              git update-ref refs/heads/main "$new"
            fi
            exit 0
            """.Replace("\r\n", "\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string commit = await Publisher().PublishAsync(FEED, "{\"v\":2}"u8.ToArray(), read, "publish");

        Assert.That(File.Exists(Path.Combine(_remote, "raced")), "the hook did not run");
        Assert.That(Tip, Is.EqualTo(commit));
        Assert.That(Git(_remote, "show", $"{commit}:RACE.txt"), Is.EqualTo("raced"));
        Assert.That(Git(_remote, "show", $"{commit}:{FEED}"), Is.EqualTo("{\"v\":2}"));
    }

    [Test]
    public void FailureMessages_NeverContainTheCredential()
    {
        const string token = "ghp_ExampleSecretValue123";
        var missing = new GitFeedPublisher(Path.Combine(_root, "absent.git"), BRANCH, token);

        var failure = Assert.ThrowsAsync<InvalidOperationException>(() => missing.PublishAsync(FEED, [1], null, "m"));

        Assert.That(failure!.ToString(), Does.Not.Contain(token));
        Assert.That(failure.ToString(), Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{token}"))));
    }

    [Test]
    public void Preflight_RejectsAMissingBranch()
    {
        Commit("seed", ("README.md", "x"));
        var other = new GitFeedPublisher(_remote, "nope", null);

        Assert.That(other.PreflightAsync, Throws.TypeOf<InvalidOperationException>());
        Assert.That(Publisher().PreflightAsync, Throws.Nothing);
    }

    private static ReleasePatch Entry(int number, int files, DateTime releasedAt, string channel = "internal")
    {
        byte[] target = new StockBaselineManifest($"target-{number}", "fixture", Enumerable.Range(0, files)
            .Select(i => new StockBaselineFile($"KSP2_x64_Data/StreamingAssets/f{number}-{i}", 1, new string('A', 64)))
            .Append(new StockBaselineFile("KSP2_x64.exe", 1, new string('B', 64))).ToList()).ToJson();
        string digest = Convert.ToHexString(SHA256.HashData(target));
        return new ReleasePatch
        {
            Version = $"1.2.3.4.{number}", Requires = new PatchRequirement(), ChecksumSha256 = digest, Size = 1,
            ReleasedAt = releasedAt,
            FullSource = new FullSourceReleaseDescriptor($"r{number}", channel, $"1.2.3.4.{number}", target, digest,
                $"https://fixture.test/{number}/release.json", $"https://fixture.test/{number}/release.json",
                [new FullSourceBaselineDefinition(target, [])], 1)
        };
    }

    private static ReleaseManifest Feed(params ReleasePatch[] newestFirst) => new()
    {
        SchemaVersion = 3, Channel = "internal", GeneratedAt = DateTime.UnixEpoch, Patches = [.. newestFirst]
    };

    private static int Bytes(ReleaseManifest feed) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(feed,
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }).Length;

    [Test]
    public void Eviction_DropsOldestEntriesOnlyAsNeededAndKeepsTheNewestTwo()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        ReleasePatch e1 = Entry(1, 40, at), e2 = Entry(2, 40, at.AddDays(1)), e3 = Entry(3, 40, at.AddDays(2)),
            e4 = Entry(4, 40, at.AddDays(3)), e5 = Entry(5, 40, at.AddDays(4));
        var feed = Feed(e5, e4, e3, e2, e1);
        int budget = Bytes(Feed(e5, e4, e3, e2)) + 50; // exactly one entry must go

        string content = FullSourceUpload.EvictOldestToFit(feed, "r5", budget);

        Assert.Multiple(() =>
        {
            Assert.That(feed.Patches, Is.EqualTo(new[] { e5, e4, e3, e2 }));
            Assert.That(System.Text.Encoding.UTF8.GetByteCount(content), Is.LessThanOrEqualTo(budget));
            Assert.That(feed.Patches[0].FullSource!.TargetManifest, Is.EqualTo(e5.FullSource!.TargetManifest));
        });

        // A tighter budget removes more, oldest first, and stops at the newest two when they fit.
        feed = Feed(e5, e4, e3, e2, e1);
        FullSourceUpload.EvictOldestToFit(feed, "r5", Bytes(Feed(e5, e4)) + 50);
        Assert.That(feed.Patches, Is.EqualTo(new[] { e5, e4 }));
    }

    [Test]
    public void Eviction_FitsWithoutChangesAndSpendsThePrecedingReleaseOnlyLast()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        ReleasePatch e1 = Entry(1, 40, at), e2 = Entry(2, 40, at.AddDays(1)), e3 = Entry(3, 40, at.AddDays(2));
        var feed = Feed(e3, e2, e1);

        FullSourceUpload.EvictOldestToFit(feed, "r3", int.MaxValue);
        Assert.That(feed.Patches, Is.EqualTo(new[] { e3, e2, e1 }));

        FullSourceUpload.EvictOldestToFit(feed, "r3", Bytes(Feed(e3)) + 50);
        Assert.That(feed.Patches, Is.EqualTo(new[] { e3 }));
    }

    [Test]
    public void Eviction_FailsWhenThePublishedEntryAloneCannotFit()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var feed = Feed(Entry(2, 40, at.AddDays(1)), Entry(1, 40, at));

        Assert.That(() => FullSourceUpload.EvictOldestToFit(feed, "r2", 1000),
            Throws.TypeOf<InvalidDataException>().With.Message.Contain("alone"));
    }

    [TestCase("internal", "Manifest.Develop.v3.json", true)]
    [TestCase("internal", "manifest.develop.v3.json", true)]
    [TestCase("internal", "Manifest.Next.v3.json", false)]
    [TestCase("beta", "Manifest.Develop.v3.json", false)]
    [TestCase("stable", "Manifest.v3.json", false)]
    [TestCase("review", "manifest-mr.v3.json", false)]
    public void OnlyTheRollingInternalFeedUsesGitAndEviction(string channel, string path, bool expected) =>
        Assert.That(FullSourceUpload.UsesGitFeedPublication(channel, path), Is.EqualTo(expected));
}
