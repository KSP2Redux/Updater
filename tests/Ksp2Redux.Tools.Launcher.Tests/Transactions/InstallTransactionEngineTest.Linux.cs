using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Transactions;

public partial class InstallTransactionEngineTest
{
    private const int LinuxStreamingAssetsMode = 493;

    [TestCase(true), TestCase(false), Platform("Linux,MacOsX")]
    public void NativeCleanupReportsOneBatchAcrossWorkersEvenWhenLoggingFails(bool logUnavailable)
    {
        using var fixture = new NativeLinuxFixture();
        var fs = fixture.FileSystem;
        string source = fs.Path.Combine(fixture.Root, "source");
        var files = Enumerable.Range(0, 96).ToDictionary(index => $"StreamingAssets/{index}.bin", index => $"file {index}");
        foreach (var file in files)
            LinuxPut(fs, source, file.Key, file.Value);
        var manifest = LinuxManifest("cleanup", files);
        var messages = new List<string>();
        var engine = new InstallTransactionEngine(fs)
        {
            CleanupLog = message =>
            {
                if (messages.Count == 0)
                    Assert.That(fs.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Count(), Is.EqualTo(files.Count));
                messages.Add(message);
                if (logUnavailable)
                    throw new IOException("Diagnostic stream closed.");
            }
        };

        engine.DiscardVerifiedSourceTree(source, manifest, CancellationToken.None);
        engine.DiscardVerifiedSourceTree(source, manifest, CancellationToken.None);

        Assert.That(fs.Directory.Exists(source), Is.False);
        Assert.That(messages, Has.Count.EqualTo(2));
        Assert.That(messages[0], Does.StartWith("Starting cleanup").And.Contain(source));
        Assert.That(messages[1], Does.EndWith($"removedFiles={files.Count} removedBytes={manifest.TotalBytes} complete=True"));
    }

    [TestCase("Game", "GAME/cache", true)]
    [TestCase("Spill\u00e5", "Spilla\u030a", true)]
    [TestCase("Game", "GameBackups", false)]
    [Platform("MacOsX")]
    public void NativeMac_PathsOverlapAccountsForMissingAliases(string first, string second, bool overlap)
    {
        using var fixture = new NativeLinuxFixture();
        var engine = new InstallTransactionEngine(fixture.FileSystem);
        string left = fixture.FileSystem.Path.Combine(fixture.Root, first);
        string right = fixture.FileSystem.Path.Combine(fixture.Root, second);

        Assert.That(engine.PathsOverlap(left, right), Is.EqualTo(overlap));
        Assert.That(engine.PathsOverlap(right, left), Is.EqualTo(overlap));
    }

    /// <summary>
    /// Native Linux installation and full fixture archive restoration use the canonical transaction engine.
    /// </summary>
    /// <returns>The fixture task.</returns>
    [Test, Platform("Linux,MacOsX")]
    public async Task NativeLinux_ApplyAndRestoreAsync()
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        using var fixture = new NativeLinuxFixture();
        string root = fixture.Root;
        var fs = fixture.FileSystem;
        string install = fs.Path.Combine(root, "game");
        string source = fs.Path.Combine(root, "source");
        string stockRoot = fs.Path.Combine(root, "stock");
        var original = new Dictionary<string, string> { ["game.exe"] = "owned stock", ["StreamingAssets/content.bin"] = "owned stock asset" };
        var changed = new Dictionary<string, string> { ["game.exe"] = "owned target", ["StreamingAssets/content.bin"] = "owned rebuilt asset" };
        foreach (var file in original)
        {
            LinuxPut(fs, stockRoot, file.Key, file.Value);
            LinuxPut(fs, install, file.Key, file.Value);
        }
        foreach (var file in changed)
        {
            LinuxPut(fs, source, file.Key, file.Value);
        }
        LinuxPut(fs, install, "mods/user.txt", "unknown user bytes");
        LinuxPut(fs, install, "StreamingAssets/StandaloneOSX/layer.bin", "unknown layer bytes");
        StockBaselineManifest stock = LinuxManifest("linux-owned-stock", original);
        StockBaselineManifest target = LinuxManifest("linux-owned-target", changed);
        string archivePath = fs.Path.Combine(install, "uninstall.zip");
        var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue);
        bool success = false;
        string? failureText = null;
        try
        {
            await archive.CreateAsync(stockRoot, archivePath, stock);
            byte[] archiveBytes = fs.File.ReadAllBytes(archivePath);
            var reference = new StockBaselineFile(archivePath, archiveBytes.Length, LinuxHash(archiveBytes));
            var plan = new InstallTransactionPlan(Guid.NewGuid(), install, source, fs.Path.Combine(root, "work"), stock, target, stock,
                reference, useChangedFileStaging: true);
            var engine = new InstallTransactionEngine(fs, _ => long.MaxValue);
            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            Assert.That(new InstallTransactionEngine(fs, _ => long.MaxValue).Recover(plan), Is.EqualTo(InstallTransactionResult.Committed));
            foreach (var file in changed)
            {
                Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, file.Key)), Is.EqualTo(file.Value));
                Assert.That((int)fs.File.GetUnixFileMode(fs.Path.Combine(install, file.Key)), Is.EqualTo(file.Key == "game.exe" ? 493 : 420));
            }
            string restoreRoot = fs.Path.Combine(root, "restored");
            await archive.RestoreToNewDirectoryAsync(archivePath, stock, restoreRoot);
            var restore = new InstallTransactionPlan(Guid.NewGuid(), install, restoreRoot, fs.Path.Combine(root, "restore-work"),
                target, stock, stock, reference, useChangedFileStaging: true);
            Assert.That(engine.Apply(restore), Is.EqualTo(InstallTransactionResult.Committed));
            foreach (var file in original)
            {
                Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, file.Key)), Is.EqualTo(file.Value));
                Assert.That((int)fs.File.GetUnixFileMode(fs.Path.Combine(install, file.Key)), Is.EqualTo(file.Key == "game.exe" ? 448 : 420));
            }
            Assert.That(fs.File.ReadAllBytes(archivePath), Is.EqualTo(archiveBytes));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, "mods/user.txt")), Is.EqualTo("unknown user bytes"));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, "StreamingAssets/StandaloneOSX/layer.bin")),
                Is.EqualTo("unknown layer bytes"));
            success = true;
        }
        catch (Exception failure)
        {
            failureText = failure.ToString();
            throw;
        }
        finally
        {
            fs.File.WriteAllText(fs.Path.Combine(root, "result.json"), JsonSerializer.Serialize(new
                { Success = success, Failure = failureText, NativeLinux = true, Root = root, FullGame = false }));
        }
    }

    /// <summary>An interrupted private stage restores all source files before any game change.</summary>
    /// <param name="keepBackup">Whether a verified stock archive is available.</param>
    /// <param name="interrupt">The point at which staging is interrupted.</param>
    /// <returns>The recovery and retry check.</returns>
    [TestCase(true, "move"), TestCase(false, "move"), Platform("Linux,MacOsX")]
    [TestCase(true, "source", IncludePlatform = "Linux")]
    [TestCase(false, "target", IncludePlatform = "Linux")]
    [TestCase(false, "cancel", IncludePlatform = "Linux")]
    public async Task NativeLinux_InterruptedParallelStagingRestoresOwnedSourceAsync(bool keepBackup, string interrupt)
    {
        using var fixture = new NativeLinuxFixture();
        var fs = fixture.FileSystem;
        string install = fs.Path.Combine(fixture.Root, "game");
        string source = fs.Path.Combine(fixture.Root, "source");
        string work = fs.Path.Combine(fixture.Root, "work");
        var originals = new Dictionary<string, string>
        {
            ["game.exe"] = "owned stock",
            ["StreamingAssets/content.bin"] = "owned stock asset"
        };
        var additions = Enumerable.Range(0, 80).ToDictionary(index => $"StreamingAssets/add-{index:D3}.bin",
            index => $"new file {index}");
        foreach (var file in originals)
        {
            LinuxPut(fs, install, file.Key, file.Value);
        }
        foreach (var file in additions)
        {
            LinuxPut(fs, source, file.Key, file.Value);
        }
        StockBaselineManifest stock = LinuxManifest("stock", originals);
        StockBaselineManifest target = LinuxManifest("release", originals.Concat(additions).ToDictionary());
        string archivePath = fs.Path.Combine(install, "uninstall.zip");
        var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue);
        StockBaselineFile? pin = null;
        if (keepBackup)
        {
            await archive.CreateAsync(install, archivePath, stock);
            pin = await archive.VerifyAndPinAsync(archivePath, stock);
        }
        var plan = new InstallTransactionPlan(Guid.NewGuid(), install, source, work, stock, target, stock, pin,
            useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: true, omitStockArchive: !keepBackup);
        using var cancel = new CancellationTokenSource();
        int moves = 0;
        bool prepared = false;
        string parent = interrupt == "source" ? fs.Path.Combine(source, "StreamingAssets") : fs.Path.Combine(work, "target");
        string detached = fs.Path.Combine(fixture.Root, "detached");
        LinuxPut(fs, install, "mods/player.txt", "personal");
        var interrupted = new InstallTransactionEngine(fs, _ => long.MaxValue, (boundary, done) =>
        {
            if (boundary == "journal-prepared:open")
                prepared = true;
            if (!done || !boundary.EndsWith(":move", StringComparison.Ordinal))
                return;
            if (boundary == "stage-35:move")
            {
                if (interrupt == "move")
                    throw new IOException("Interrupted after a private file moved.");
                if (interrupt == "cancel")
                    cancel.Cancel();
            }
            if (interrupt is "source" or "target" && Interlocked.Increment(ref moves) == additions.Count)
                fs.Directory.Move(parent, detached);
        });

        var failure = Assert.Catch(() => interrupted.Apply(plan, cancel.Token));
        Assert.That(prepared, Is.False);
        var engine = new InstallTransactionEngine(fs, _ => long.MaxValue);
        if (interrupt == "cancel")
            Assert.That(failure, Is.InstanceOf<OperationCanceledException>());
        else
        {
            if (interrupt == "move")
                Assert.That(failure!.Message, Is.EqualTo("Interrupted after a private file moved."));
            else
            {
                Assert.That(failure, Is.InstanceOf<IOException>().Or.InstanceOf<InvalidDataException>());
                fs.Directory.Move(detached, parent);
            }
            Assert.That(fs.File.Exists(fs.Path.Combine(source, target.Files[35].Path)), Is.False);
            Assert.That(engine.Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
        }
        Assert.That(engine.Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, "mods/player.txt")), Is.EqualTo("personal"));
        foreach (var file in additions)
        {
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(source, file.Key)), Is.EqualTo(file.Value));
            Assert.That(fs.File.Exists(fs.Path.Combine(install, file.Key)), Is.False);
        }
        foreach (var file in originals)
        {
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, file.Key)), Is.EqualTo(file.Value));
        }
        var retry = new InstallTransactionPlan(Guid.NewGuid(), install, source, fs.Path.Combine(fixture.Root, "retry"),
            stock, target, stock, pin, useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: true,
            omitStockArchive: !keepBackup);
        Assert.That(new InstallTransactionEngine(fs, _ => long.MaxValue).Apply(retry), Is.EqualTo(InstallTransactionResult.Committed));
        foreach (var file in additions)
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, file.Key)), Is.EqualTo(file.Value));
        Assert.That(fs.File.Exists(archivePath), Is.EqualTo(keepBackup));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(install, "mods/player.txt")), Is.EqualTo("personal"));
    }

    [Test, Platform("Linux")]
    public void NativeLinux_FreshNameChecksFindHiddenUnicodeAndDanglingAliasesInLargeDirectories()
    {
        using var fixture = new NativeLinuxFixture("-names");
        var fs = fixture.FileSystem;
        var engine = new InstallTransactionEngine(fs);
        // Force multiple directory reads and vary record lengths and UTF-8 widths.
        for (int index = 0; index < 1024; index++)
            fs.File.WriteAllText(fs.Path.Combine(fixture.Root, $".asset-{index:D4}-{new string('a', index % 71)}.bin"), "");
        string exact = fs.Path.Combine(fixture.Root, ".Spill\u00e5.bin");
        string alias = fs.Path.Combine(fixture.Root, ".SPILL\u00c5.bin");
        fs.File.WriteAllText(exact, "owned");
        engine.ValidateControlledPath(exact);
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(alias));
        fs.File.CreateSymbolicLink(alias, fs.Path.Combine(fixture.Root, "missing"));
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(exact));
        fs.File.Delete(alias);
        engine.ValidateControlledPath(exact);
        Assert.That(fs.File.ReadAllText(exact), Is.EqualTo("owned"));
    }

    private static InstallTransactionPlan LinuxPublicationPlan(NativeLinuxFixture fixture)
    {
        var fs = fixture.FileSystem;
        string game = fs.Path.Combine(fixture.Root, "game");
        string source = fs.Path.Combine(fixture.Root, "source");
        var old = new Dictionary<string, string> { ["game.exe"] = "stock", ["StreamingAssets/removed.bin"] = "original" };
        var files = new Dictionary<string, string>
        {
            ["StreamingAssets/first.bin"] = "first",
            ["StreamingAssets/second.bin"] = "second",
            ["game.exe"] = "target",
            ["retained.bin"] = "unowned",
            ["root.bin"] = "root"
        };
        foreach (var file in old)
            LinuxPut(fs, game, file.Key, file.Value);
        foreach (var file in files)
            LinuxPut(fs, file.Key == "retained.bin" ? game : source, file.Key, file.Value);
        LinuxPut(fs, game, "mods/user.txt", "personal");
        StockBaselineManifest stock = LinuxManifest("stock", old);
        return new InstallTransactionPlan(Guid.NewGuid(), game, source, fs.Path.Combine(fixture.Root, "work"),
            stock, LinuxManifest("target", files), stock, null, retainedUnownedFiles: ["retained.bin"],
            useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: true, omitStockArchive: true);
    }

    /// <summary>Stock extraction follows the original archive and skips retained files in the target index.</summary>
    /// <param name="cancel">Cancel after the first write to a large entry.</param>
    [TestCase(false), TestCase(true), Platform("Linux")]
    public async Task NativeLinux_LargeArchiveRestoresFromPinnedObjectAfterRenameAsync(bool cancel)
    {
        using var fixture = new NativeLinuxFixture($"-archive-readers-{cancel}");
        var fs = fixture.FileSystem;
        var original = LinuxPublicationPlan(fixture);
        LinuxPut(fs, original.SourceRoot, "retained.bin", "unowned");
        var files = original.Target.Files.ToList();
        byte[] bytes = new byte[32 * 1024 * 1024];
        for (int index = 0; index < 4; index++)
        {
            string name = $"z-{index}.bin";
            bytes[0] = (byte)index;
            string path = fs.Path.Combine(original.SourceRoot, name);
            fs.File.WriteAllBytes(path, bytes);
            StockArchive.ApplyUnixPermissions(fs, path, 420);
            files.Add(new StockBaselineFile(name, bytes.Length, LinuxHash(bytes), 420));
        }
        var stock = new StockBaselineManifest("stock", "parallel restore", files,
            unixDirectoryModes: original.Target.UnixDirectoryModes);
        string backup = fs.Path.Combine(original.InstallRoot, "uninstall.zip");
        var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue, compressEntries: true);
        await archive.CreateAsync(original.SourceRoot, backup, stock);
        string empty = fs.Path.Combine(fixture.Root, "empty");
        fs.Directory.CreateDirectory(empty);
        var plan = new InstallTransactionPlan(Guid.NewGuid(), original.InstallRoot, empty, original.TransactionRoot,
            original.Current, stock, stock, await archive.VerifyAndPinAsync(backup, stock),
            retainedUnownedFiles: original.RetainedUnownedFiles, useChangedFileStaging: true, useStockArchiveSource: true);
        string moved = fs.Path.Combine(fixture.Root, "moved.zip");
        using var cancellation = new CancellationTokenSource();
        int firstLargeFile = stock.Files.ToList().FindIndex(file => file.Path == "z-0.bin");
        var engine = Engine(fs, (name, after) =>
        {
            if (name == "create-work" && after)
            {
                fs.File.Move(backup, moved);
                fs.File.WriteAllText(backup, "replacement");
            }
            if (cancel && name == $"stage-{firstLargeFile}:write" && after)
                cancellation.Cancel();
        });
        if (cancel)
        {
            var failure = Assert.Throws<OperationCanceledException>(() => engine.Apply(plan, cancellation.Token))!;
            Assert.That(failure.Data["TransactionRecoveryFailure"], Is.Null);
            Assert.That(failure.Data["TransactionRecoveryResult"], Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, ".redux-transaction.active")), Is.False);
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "z-0.bin")), Is.False);
        }
        else
            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
        Assert.That(fs.File.ReadAllText(backup), Is.EqualTo("replacement"));
        Assert.That(LinuxHash(fs.File.ReadAllBytes(moved)), Is.EqualTo(plan.Archive.Sha256));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "retained.bin")), Is.EqualTo("unowned"));
        foreach (var file in (cancel ? plan.Current : stock).Files)
        {
            string path = fs.Path.Combine(plan.InstallRoot, file.Path);
            Assert.That(LinuxHash(fs.File.ReadAllBytes(path)), Is.EqualTo(file.Sha256));
            Assert.That(StockArchive.ReadUnixPermissions(fs, path), Is.EqualTo(file.UnixMode));
        }
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "mods/user.txt")), Is.EqualTo("personal"));
    }

    [TestCase("same"), TestCase("alias"), TestCase("detached"), TestCase("archive"), Platform("Linux")]
    public async Task NativeLinux_LateAdditionConflictSurvivesRecoveryEvenWithIdenticalBytes(string scenario)
    {
        using var fixture = new NativeLinuxFixture($"-late-{scenario}");
        var fs = fixture.FileSystem;
        InstallTransactionPlan plan = LinuxPublicationPlan(fixture);
        if (scenario == "archive")
        {
            LinuxPut(fs, plan.SourceRoot, "retained.bin", "unowned");
            string backup = fs.Path.Combine(plan.InstallRoot, "uninstall.zip");
            var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue);
            await archive.CreateAsync(plan.SourceRoot, backup, plan.Target);
            string empty = fs.Path.Combine(fixture.Root, "empty");
            fs.Directory.CreateDirectory(empty);
            plan = new InstallTransactionPlan(Guid.NewGuid(), plan.InstallRoot, empty, plan.TransactionRoot,
                plan.Current, plan.Target, plan.Target, await archive.VerifyAndPinAsync(backup, plan.Target),
                retainedUnownedFiles: plan.RetainedUnownedFiles, useChangedFileStaging: true, useStockArchiveSource: true);
        }
        string conflict = scenario == "alias" ? "StreamingAssets/SECOND.bin" : "StreamingAssets/second.bin";
        var engine = new InstallTransactionEngine(fs, _ => long.MaxValue, (name, after) =>
        {
            if (name == "install-1" && !after)
                LinuxPut(fs, plan.InstallRoot, conflict, "second");
        });
        Assert.Throws<InvalidDataException>(() => engine.Apply(plan));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.TransactionRoot, "target/00000001")), Is.EqualTo("second"));
        string target = fs.Path.Combine(plan.TransactionRoot, "target");
        string detached = fs.Path.Combine(fixture.Root, "detached");
        if (scenario == "detached")
            fs.Directory.Move(target, detached);
        var recovery = new InstallTransactionEngine(fs);
        Assert.Throws<InvalidDataException>(() => recovery.Recover(plan));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, conflict)), Is.EqualTo("second"));
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/removed.bin")), Is.False);
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin")), Is.EqualTo("first"));
        if (scenario == "detached")
            fs.Directory.Move(detached, target);
        fs.File.Delete(fs.Path.Combine(plan.InstallRoot, conflict));
        Assert.That(recovery.Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
        if (scenario == "archive")
            Assert.That(LinuxHash(fs.File.ReadAllBytes(plan.Archive.Path)), Is.EqualTo(plan.Archive.Sha256));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/removed.bin")), Is.EqualTo("original"));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "mods/user.txt")), Is.EqualTo("personal"));
    }

    [TestCase("work"), TestCase("destination"), TestCase("cancel"), TestCase("interrupt"), Platform("Linux")]
    public void NativeLinux_UnfinishedAdditionBatchRollsBackBeforeCommit(string interrupt)
    {
        using var fixture = new NativeLinuxFixture($"-publish-{interrupt}");
        var fs = fixture.FileSystem;
        InstallTransactionPlan plan = LinuxPublicationPlan(fixture);
        string parent = interrupt == "work" ? fs.Path.Combine(plan.TransactionRoot, "target") :
            fs.Path.Combine(plan.InstallRoot, "StreamingAssets");
        string detached = fs.Path.Combine(fixture.Root, "detached");
        using var cancel = new CancellationTokenSource();
        bool disconnected = false;
        bool reportedAfterDisconnect = false;
        var engine = new InstallTransactionEngine(fs, _ => long.MaxValue, (name, after) =>
        {
            if (!after)
                return;
            if (name == "install-0" && interrupt == "cancel")
                cancel.Cancel();
            if (name == "install-2" && interrupt == "interrupt")
                throw new IOException("Interrupted after replacement.");
            if (name == "install-4")
            {
                fs.Directory.Move(parent, detached);
                disconnected = true;
            }
        });
        var failure = Assert.Catch(() => engine.Apply(plan, cancel.Token, _ => reportedAfterDisconnect |= disconnected));
        Assert.That(reportedAfterDisconnect, Is.False);
        if (interrupt == "cancel")
            Assert.That(failure, Is.InstanceOf<OperationCanceledException>());
        else if (interrupt == "interrupt")
            Assert.That(failure!.Message, Is.EqualTo("Interrupted after replacement."));
        else
        {
            Assert.That(failure, Is.InstanceOf<InvalidDataException>().Or.InstanceOf<IOException>());
            fs.Directory.Move(detached, parent);
        }
        if (interrupt == "interrupt")
        {
            var retry = new InstallTransactionEngine(fs, _ => long.MaxValue, (name, after) =>
            {
                if (name == "rollback-add:StreamingAssets/first.bin" && after)
                    throw new IOException("Interrupted after removing the first addition.");
            });
            Assert.Throws<IOException>(() => retry.Recover(plan));
            LinuxPut(fs, plan.InstallRoot, "StreamingAssets/first.bin", "first");
            Assert.Throws<InvalidDataException>(() => new InstallTransactionEngine(fs).Recover(plan));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin")), Is.EqualTo("first"));
            fs.File.Delete(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin"));
        }
        for (int attempt = 0; attempt < 2; attempt++)
            Assert.That(new InstallTransactionEngine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo("stock"));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/removed.bin")), Is.EqualTo("original"));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "retained.bin")), Is.EqualTo("unowned"));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "mods/user.txt")), Is.EqualTo("personal"));
        foreach (string path in new[] { "StreamingAssets/first.bin", "StreamingAssets/second.bin", "root.bin" })
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, path)), Is.False);
    }

    /// <summary>Loss of an unpublished target cannot authorize rollback of a later identical file.</summary>
    /// <param name="record">The state of the rollback addition record at restart.</param>
    [TestCase("complete")]
    [TestCase("empty")]
    [TestCase("partial")]
    [TestCase("missing-intent")]
    [TestCase("missing-bitmap")]
    [TestCase("empty-recovery")]
    [TestCase("replaced-before-journal")]
    [TestCase("deleted")]
    [TestCase("corrupt")]
    [TestCase("foreign")]
    [TestCase("replaced")]
    [Platform("Linux")]
    public void NativeLinux_RecoveryDoesNotClaimALateArrivalAfterTheUnpublishedSlotWasLost(string record)
    {
        using var fixture = new NativeLinuxFixture($"-lost-private-slot-{record}");
        var fs = fixture.FileSystem;
        InstallTransactionPlan plan = InterruptLinuxAddition(fixture, published: true);
        string missing = fs.Path.Combine(plan.TransactionRoot, "target/00000001");
        Assert.That(fs.File.ReadAllText(missing), Is.EqualTo("second"));
        fs.File.Delete(missing);
        InterruptRollbackAdditions(fs, plan, record);
        string active = fs.Path.Combine(plan.InstallRoot, "StreamingAssets/second.bin");
        Assert.That(fs.File.Exists(active), Is.False);
        LinuxPut(fs, plan.InstallRoot, "StreamingAssets/second.bin", "second");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => new InstallTransactionEngine(fs).Recover(plan), Throws.TypeOf<InvalidDataException>());
                Assert.That(fs.File.Exists(active), Is.True, active);
                Assert.That(fs.File.Exists(missing), Is.False, missing);
            }
            Assert.That(fs.File.ReadAllText(active), Is.EqualTo("second"));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin")), Is.EqualTo("first"));
        }
        if (record is not ("complete" or "empty" or "partial" or "missing-bitmap"))
            return;
        fs.File.Delete(active);
        Assert.That(new InstallTransactionEngine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
    }

    /// <summary>Only the trusted plan can exclude possible additions when the v1 recovery journal is empty.</summary>
    /// <param name="unpublished">Whether an owned addition is still waiting to be published.</param>
    [TestCase(false), TestCase(true), Platform("Linux")]
    public void NativeLinux_EmptyLegacyRecoveryRequiresNoPossibleOwnedAdditions(bool unpublished)
    {
        using var fixture = new NativeLinuxFixture($"-empty-legacy-{unpublished}");
        var fs = fixture.FileSystem;
        var original = LinuxPublicationPlan(fixture);
        var target = new StockBaselineManifest("target", "replacement and retained file",
            original.Target.Files.Where(file => file.Path is "game.exe" or "retained.bin" || (unpublished && file.Path == "root.bin")),
            original.Target.Directories, original.Target.UnixDirectoryModes);
        var plan = new InstallTransactionPlan(original.TransactionId, original.InstallRoot, original.SourceRoot,
            original.TransactionRoot, original.Current, target, original.Stock, null,
            retainedUnownedFiles: original.RetainedUnownedFiles, useChangedFileStaging: true, omitStockArchive: true);
        InterruptWithEmptyRecovery(fs, plan);
        string game = fs.Path.Combine(plan.InstallRoot, "game.exe");
        Assert.That(fs.File.ReadAllText(game), Is.EqualTo("target"));
        if (unpublished)
        {
            Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
            Assert.That(fs.File.ReadAllText(game), Is.EqualTo("target"));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "root.bin")), Is.False);
        }
        else
        {
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(fs.File.ReadAllText(game), Is.EqualTo("stock"));
        }
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "retained.bin")), Is.EqualTo("unowned"));
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "rollback-additions")), Is.False);
    }

    private static InstallTransactionPlan InterruptLinuxAddition(NativeLinuxFixture fixture, bool published)
    {
        InstallTransactionPlan plan = LinuxPublicationPlan(fixture);
        var engine = Engine(fixture.FileSystem, (name, after) =>
        {
            if (after == published && name == "install-0")
                throw new IOException(name);
        });
        Assert.That(Assert.Throws<IOException>(() => engine.Apply(plan))!.Message, Is.EqualTo("install-0"));
        return plan;
    }

    /// <summary>The same published files alone cannot justify repairing damaged rollback evidence.</summary>
    /// <param name="damage">The change to the interrupted bitmap or its reservation.</param>
    [TestCase("prefix"), TestCase("reservation"), TestCase("duplicate"), Platform("Linux")]
    public void NativeLinux_DamagedRollbackEvidenceStopsBeforeMutation(string damage)
    {
        using var fixture = new NativeLinuxFixture($"-rollback-evidence-{damage}");
        var fs = fixture.FileSystem;
        InstallTransactionPlan plan = InterruptLinuxAddition(fixture, published: true);
        InterruptRollbackAdditions(fs, plan, "partial");
        string bitmap = fs.Path.Combine(plan.TransactionRoot, "rollback-additions");
        string reservation = fs.Directory.EnumerateFiles(plan.TransactionRoot)
            .Single(file => file.StartsWith(bitmap + ".", StringComparison.Ordinal));
        string damaged = damage switch
        {
            "prefix" => bitmap,
            "reservation" => reservation,
            _ => bitmap + "." + new string('0', 64)
        };
        byte[]? previous = fs.File.Exists(damaged) ? fs.File.ReadAllBytes(damaged) : null;
        byte[] changed = damage == "duplicate" ? [] : USER_BYTES;
        fs.File.WriteAllBytes(damaged, changed);
        Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
        Assert.That(fs.File.ReadAllBytes(damaged), Is.EqualTo(changed));
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "recovery")), Is.False);
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/removed.bin")), Is.False);
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin")), Is.EqualTo("first"));
        if (previous is null)
            fs.File.Delete(damaged);
        else
            fs.File.WriteAllBytes(damaged, previous);
        Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
    }

    /// <summary>An interrupted rollback can resume with the original set of published additions.</summary>
    /// <param name="record">The incomplete rollback addition record at restart.</param>
    /// <param name="published">True to stop after publishing the first addition.</param>
    [TestCase("empty", false)]
    [TestCase("partial", false)]
    [TestCase("empty", true)]
    [TestCase("partial", true)]
    [TestCase("intent-only", true)]
    [TestCase("flushed", true)]
    [TestCase("journal-open", true)]
    [TestCase("finish-before", true)]
    [TestCase("finish-after", true)]
    [TestCase("legacy", true)]
    [TestCase("legacy-prefix", true)]
    [Platform("Linux")]
    public void NativeLinux_InterruptedRollbackWithOriginalAdditionsResumes(string record, bool published)
    {
        using var fixture = new NativeLinuxFixture($"-published-{published}-{record}");
        var fs = fixture.FileSystem;
        InstallTransactionPlan plan = InterruptLinuxAddition(fixture, published);
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/removed.bin")), Is.False);
        InterruptRollbackAdditions(fs, plan, record);
        string active = fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin");
        Assert.That(fs.File.Exists(active), Is.EqualTo(published));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(fs.File.Exists(active), Is.False);
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "mods/user.txt")), Is.EqualTo("personal"));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/removed.bin")), Is.EqualTo("original"));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.TransactionRoot, "target/00000000")), Is.EqualTo("first"));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "rollback-additions")),
                Is.EqualTo(record is not ("legacy" or "legacy-prefix")));
        }
    }

    [TestCase(false), TestCase(true), Platform("Linux")]
    public void NativeLinux_RollbackRechecksThePrivateSlotImmediatelyBeforeDeletion(bool detach)
    {
        using var fixture = new NativeLinuxFixture($"-rollback-slot-{detach}");
        var fs = fixture.FileSystem;
        InstallTransactionPlan plan = LinuxPublicationPlan(fixture);
        var engine = new InstallTransactionEngine(fs, _ => long.MaxValue, (name, after) =>
        {
            if (name == "install-0" && after)
                throw new IOException("Stop after the first addition.");
        });
        Assert.Throws<IOException>(() => engine.Apply(plan));
        string target = fs.Path.Combine(plan.TransactionRoot, "target");
        string detached = fs.Path.Combine(fixture.Root, "detached");
        var conflict = new InstallTransactionEngine(fs, _ => long.MaxValue, (name, after) =>
        {
            if (name != "rollback-add:StreamingAssets/first.bin" || after)
                return;
            if (detach)
                fs.Directory.Move(target, detached);
            else
                LinuxPut(fs, target, "00000000", "first");
        });
        Assert.Throws<InvalidDataException>(() => conflict.Recover(plan));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "StreamingAssets/first.bin")), Is.EqualTo("first"));
        if (detach)
            fs.Directory.Move(detached, target);
        else
            fs.File.Delete(fs.Path.Combine(target, "00000000"));
        Assert.That(new InstallTransactionEngine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
    }

    private static void LinuxPut(RealFileSystem fs, string root, string relative, string text)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        string path = fs.Path.Combine(root, relative);
        string directory = fs.Path.GetDirectoryName(path)!;
        fs.Directory.CreateDirectory(directory);
        if (directory == fs.Path.Combine(root, "StreamingAssets"))
            StockArchive.ApplyUnixPermissions(fs, directory, LinuxStreamingAssetsMode);
        fs.File.WriteAllText(path, text);
        fs.File.SetUnixFileMode(path, (UnixFileMode)(relative == "game.exe" ? (text.Contains("target", StringComparison.Ordinal) ? 493 : 448) : 420));
    }

    private static StockBaselineManifest LinuxManifest(string identity, Dictionary<string, string> files)
    {
        var baseline = new StockBaselineManifest(identity, "Owned synthetic native Linux fixture", files.Select(file => new StockBaselineFile(file.Key,
            Encoding.UTF8.GetByteCount(file.Value), LinuxHash(Encoding.UTF8.GetBytes(file.Value)),
            file.Key == "game.exe" ? (identity.Contains("target", StringComparison.Ordinal) ? 493 : 448) : 420)),
            unixDirectoryModes: new Dictionary<string, int> { ["StreamingAssets"] = LinuxStreamingAssetsMode });
        Assert.That(StockBaselineManifest.FromJson(baseline.ToJson()).ToJson(), Is.EqualTo(baseline.ToJson()));
        return baseline;
    }

    private static string LinuxHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>
    /// Applying ordinary permissions rejects existing special bits without changing the owned witness.
    /// </summary>
    /// <param name="specialBit">The existing setuid, setgid or sticky permission bit.</param>
    [TestCase(2048), TestCase(1024), TestCase(512), Platform("Linux,MacOsX")]
    public void NativeLinux_ExistingSpecialPermissionsRemainUnchanged(int specialBit)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        using var fixture = new NativeLinuxFixture($"-special-{specialBit}");
        string root = fixture.Root;
        var fs = fixture.FileSystem;
        string path = fs.Path.Combine(root, "unexecuted-witness.bin");
        byte[] original = Encoding.UTF8.GetBytes("owned special-permission witness, never executed");
        fs.File.WriteAllBytes(path, original);
        int mode = 493 | specialBit;
        fs.File.SetUnixFileMode(path, (UnixFileMode)mode);
        Assert.That((int)fs.File.GetUnixFileMode(path), Is.EqualTo(mode));
        bool rejected = false;
        try
        {
            Assert.Throws<InvalidDataException>(() => StockArchive.ApplyUnixPermissions(fs, path, 493));
            rejected = true;
            Assert.That((int)fs.File.GetUnixFileMode(path), Is.EqualTo(mode));
            Assert.That(fs.File.ReadAllBytes(path), Is.EqualTo(original));
        }
        finally
        {
            int actualMode = (int)fs.File.GetUnixFileMode(path);
            string actualHash = LinuxHash(fs.File.ReadAllBytes(path));
            fs.File.WriteAllText(fs.Path.Combine(root, "result.json"), JsonSerializer.Serialize(new
            {
                Success = rejected && actualMode == mode && actualHash == LinuxHash(original),
                NativeLinux = true, ExistingMode = mode, ActualMode = actualMode, Rejected = rejected,
                ExpectedSha256 = LinuxHash(original), ActualSha256 = actualHash,
                Witness = path, WitnessNeverExecuted = true, FullGame = false
            }));
        }
    }

    /// <summary>
    /// Native Linux guards reject aliases and unsafe filesystem objects before active mutation.
    /// </summary>
    /// <returns>The fixture task.</returns>
    [Test, Platform("Linux")]
    public async Task NativeLinux_GuardsAndAtomicPublicationAsync()
    {
        using var fixture = new NativeLinuxFixture("-guards");
        string root = fixture.Root;
        var fs = fixture.FileSystem;
        var engine = new InstallTransactionEngine(fs, _ => long.MaxValue);
        LinuxPut(fs, root, "ordinary.bin", "original");
        Assert.Throws<InvalidDataException>(() => StockArchive.ApplyUnixPermissions(fs, fs.Path.Combine(root, "ordinary.bin"), 0));
        Assert.That(StockArchive.ReadUnixPermissions(fs, fs.Path.Combine(root, "ordinary.bin")), Is.EqualTo(420));
        fs.File.CreateSymbolicLink(fs.Path.Combine(root, "symlink.bin"), fs.Path.Combine(root, "ordinary.bin"));
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(fs.Path.Combine(root, "symlink.bin")));
        string numberedLink = fs.Path.Combine(root, "00000000");
        fs.File.CreateSymbolicLink(numberedLink, fs.Path.Combine(root, "missing-target.bin"));
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(numberedLink));
        string hardOriginal = fs.Path.Combine(root, "hard-original.bin");
        LinuxPut(fs, root, "hard-original.bin", "hard-link witness");
        Assert.That(LinuxFixtureLink(hardOriginal, fs.Path.Combine(root, "hard-alias.bin")), Is.Zero);
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(hardOriginal));
        LinuxPut(fs, root, "case/Name.bin", "one");
        LinuxPut(fs, root, "case/name.bin", "two");
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(fs.Path.Combine(root, "case/name.bin")));
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(fs.Path.Combine(root, "not-created/../ordinary.bin")));
        string fifo = fs.Path.Combine(root, "fifo");
        Assert.That(LinuxFixtureFifo(fifo, 384), Is.Zero);
        Assert.Throws<InvalidDataException>(() => engine.ValidateControlledPath(fifo));
        LinuxPut(fs, root, "candidate.bin", "candidate");
        LinuxPut(fs, root, "destination.bin", "foreign destination");
        string candidate = fs.Path.Combine(root, "candidate.bin");
        string destination = fs.Path.Combine(root, "destination.bin");
        IOException collision = Assert.Throws<IOException>(() => StockArchive.PublishFile(fs, candidate, destination, false))!;
        Assert.That(((Win32Exception)collision.InnerException!).NativeErrorCode, Is.EqualTo(17));
        Assert.That(fs.File.ReadAllText(candidate), Is.EqualTo("candidate"));
        Assert.That(fs.File.ReadAllText(destination), Is.EqualTo("foreign destination"));
        using var sharedMemory = new NativeLinuxFixture("-cross-mount", temporaryParent: "/dev/shm");
        string otherMount = sharedMemory.Root;
        LinuxPut(fs, otherMount, "candidate.bin", "cross-mount candidate");
        string crossCandidate = fs.Path.Combine(otherMount, "candidate.bin");
        IOException crossMount = Assert.Throws<IOException>(() => StockArchive.PublishFile(fs, crossCandidate,
            fs.Path.Combine(root, "cross-mount.bin"), false))!;
        Assert.That(((Win32Exception)crossMount.InnerException!).NativeErrorCode, Is.EqualTo(18));
        Assert.That(fs.File.ReadAllText(crossCandidate), Is.EqualTo("cross-mount candidate"));
        Assert.That(fs.File.Exists(fs.Path.Combine(root, "cross-mount.bin")), Is.False);
        string game = fs.Path.Combine(root, "game");
        string source = fs.Path.Combine(root, "source");
        var files = new Dictionary<string, string> { ["game.exe"] = "owned stock", ["StreamingAssets/content.bin"] = "owned stock asset" };
        foreach (var file in files)
        {
            LinuxPut(fs, game, file.Key, file.Value);
            LinuxPut(fs, source, file.Key, file.Value);
        }
        StockBaselineManifest stock = LinuxManifest("linux-owned-stock", files);
        string backup = fs.Path.Combine(game, "uninstall.zip");
        var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue);
        await archive.CreateAsync(source, backup, stock);
        byte[] bytes = fs.File.ReadAllBytes(backup);
        var plan = new InstallTransactionPlan(Guid.NewGuid(), game, source, fs.Path.Combine(otherMount, "work"), stock, stock, stock,
            new StockBaselineFile(backup, bytes.Length, LinuxHash(bytes)), useChangedFileStaging: true);
        int mutations = 0;
        var observed = new InstallTransactionEngine(fs, _ => long.MaxValue, (_, _) => mutations++);
        Assert.Throws<InvalidDataException>(() => observed.Apply(plan));
        Assert.That(mutations, Is.Zero);
        Assert.That(fs.File.ReadAllBytes(backup), Is.EqualTo(bytes));
        var changedModes = stock.UnixDirectoryModes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        changedModes["StreamingAssets"] = 504;
        var directoryChange = new StockBaselineManifest(stock.BaselineIdentity, stock.Provenance, stock.Files, stock.Directories, changedModes);
        var metadataPlan = new InstallTransactionPlan(Guid.NewGuid(), game, source, fs.Path.Combine(root, "mode-work"), stock,
            directoryChange, stock, new StockBaselineFile(backup, bytes.Length, LinuxHash(bytes)), useChangedFileStaging: true);
        Assert.Throws<NotSupportedException>(() => observed.Apply(metadataPlan));
        Assert.That(mutations, Is.Zero);
        string extended = fs.Path.Combine(game, "StreamingAssets/content.bin");
        byte[] attribute = Encoding.ASCII.GetBytes("owned metadata witness");
        Assert.That(LinuxFixtureAttribute(extended, "user.omnipatching-fixture", attribute, (nuint)attribute.Length, 0), Is.Zero);
        var extendedPlan = new InstallTransactionPlan(Guid.NewGuid(), game, source, fs.Path.Combine(root, "attribute-work"), stock,
            stock, stock, new StockBaselineFile(backup, bytes.Length, LinuxHash(bytes)), useChangedFileStaging: true);
        Assert.Throws<InvalidDataException>(() => observed.Apply(extendedPlan));
        Assert.That(mutations, Is.Zero);
        fs.File.WriteAllText(fs.Path.Combine(root, "result.json"), JsonSerializer.Serialize(new
        {
            Success = true, NativeLinux = true, SymlinkRejected = true, HardLinkRejected = true,
            UnsupportedPermissionsRejectedBeforeChange = true,
            CaseCollisionRejected = true, TraversalRejected = true, FifoRejectedWithoutBlocking = true,
            ExistingDestinationPreserved = true, AtomicNoReplaceError = 17, CrossMountPublicationError = 18,
            CrossMountTransactionRejectedBeforeMutation = true, ExtendedMetadataRejectedBeforeMutation = true,
            UnsupportedDirectoryModeChangeRejectedBeforeMutation = true, OtherMountRoot = otherMount, FullGame = false
        }));
    }

    /// <summary>
    /// Native post-publication interruption and cancellation restore exact bytes and executable permissions.
    /// </summary>
    /// <param name="cancel">True to cancel after publication, false to inject interruption.</param>
    /// <returns>The fixture task.</returns>
    [TestCase(false), TestCase(true), Platform("Linux,MacOsX")]
    public async Task NativeLinux_PostPublicationRecoveryAsync(bool cancel)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        using var fixture = new NativeLinuxFixture(cancel ? "-cancel" : "-interrupt");
        string root = fixture.Root;
        var fs = fixture.FileSystem;
        string game = fs.Path.Combine(root, "game");
        string source = fs.Path.Combine(root, "source");
        string pristine = fs.Path.Combine(root, "stock");
        var oldFiles = new Dictionary<string, string>
        {
            ["game.exe"] = "owned stock",
            ["StreamingAssets/content.bin"] = "owned stock asset",
            ["StreamingAssets/removed.bin"] = "old asset for rename-only rollback"
        };
        var targetFiles = new Dictionary<string, string>
        {
            ["game.exe"] = "owned target",
            ["StreamingAssets/content.bin"] = "owned rebuilt asset",
            ["StreamingAssets/added.bin"] = "new source for rename-only staging"
        };
        foreach (var file in oldFiles)
        {
            LinuxPut(fs, game, file.Key, file.Value);
            LinuxPut(fs, pristine, file.Key, file.Value);
        }
        foreach (var file in targetFiles)
        {
            LinuxPut(fs, source, file.Key, file.Value);
        }
        LinuxPut(fs, game, "mods/user.txt", "unknown user bytes");
        var old = LinuxManifest("linux-owned-stock", oldFiles);
        var target = LinuxManifest("linux-owned-target", targetFiles);
        string backup = fs.Path.Combine(game, "uninstall.zip");
        await new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue).CreateAsync(pristine, backup, old);
        byte[] archiveBytes = fs.File.ReadAllBytes(backup);
        var plan = new InstallTransactionPlan(Guid.NewGuid(), game, source, fs.Path.Combine(root, "work"), old, target, old,
            new StockBaselineFile(backup, archiveBytes.Length, LinuxHash(archiveBytes)), useChangedFileStaging: true,
            useMovedFileUndo: true, useOwnedSourceStaging: true);
        using var cancellation = new CancellationTokenSource();
        bool published = false;
        var engine = new InstallTransactionEngine(fs, _ => long.MaxValue, (name, after) =>
        {
            if (name != "install-0" || !after)
                return;
            published = true;
            if (cancel)
                cancellation.Cancel();
            else
                throw new IOException("Owned post-publication native Linux interruption.");
        });
        if (cancel)
            Assert.Throws<OperationCanceledException>(() => engine.Apply(plan, cancellation.Token));
        else
            Assert.Throws<IOException>(() => engine.Apply(plan));
        Assert.That(published, Is.True);
        Assert.That(new InstallTransactionEngine(fs, _ => long.MaxValue).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
        Assert.That(new InstallTransactionEngine(fs, _ => long.MaxValue).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
        foreach (var file in oldFiles)
        {
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(game, file.Key)), Is.EqualTo(file.Value));
        }
        Assert.That((int)fs.File.GetUnixFileMode(fs.Path.Combine(game, "game.exe")), Is.EqualTo(448));
        Assert.That(fs.File.Exists(fs.Path.Combine(game, "StreamingAssets/added.bin")), Is.False);
        Assert.That(fs.File.ReadAllBytes(backup), Is.EqualTo(archiveBytes));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(game, "mods/user.txt")), Is.EqualTo("unknown user bytes"));
        fs.File.WriteAllText(fs.Path.Combine(root, "result.json"), JsonSerializer.Serialize(new
            { Success = true, NativeLinux = true, Cancelled = cancel, PublicationObserved = published,
                RepeatedFreshRecoveryRolledBack = true, ExecutablePermissionsRestored = true,
                ArchiveUnchanged = true, UnknownUserBytesPreserved = true, FullGame = false }));
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static safe extern int LinuxFixtureLink([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static safe extern int LinuxFixtureFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static safe extern int LinuxFixtureAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint length, int flags);
}
