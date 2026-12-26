using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;

namespace Ksp2Redux.Tools.Launcher.Tests.Transactions;

public partial class InstallTransactionEngineTest
{
    /// <summary>Retirement checks all source bytes after publishing intent and releases pins on interruption.</summary>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void Retirement_SourceChangesAndInterruptedDeletesPreserveRollback(bool corrupt)
    {
        var (fs, fixture, root) = NativeFixture();
        try
        {
            var drive = fs.DriveInfo.New(fs.Path.GetPathRoot(root)!);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
                Assert.Ignore("This volume does not support native read pins.");
            const string name = "large-source.bin";
            var bytes = new byte[8 * 1024 * 1024];
            Put(fs, fixture.SourceRoot, name, bytes);
            string source = fs.Path.Combine(fixture.SourceRoot, name);
            var target = new StockBaselineManifest("next", "copied target", fixture.Target.Files.Append(
                new StockBaselineFile(name, bytes.Length, Digest(bytes))));
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fixture.TransactionRoot, fixture.Current, target, fixture.Stock, fixture.Archive);
            Assert.That(Engine(fs).Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            bool attempted = false;
            var engine = Engine(fs, (phase, after) =>
            {
                if (corrupt && phase == "retirement-intent:publish" && after)
                {
                    using var output = fs.File.OpenWrite(source);
                    output.WriteByte(1);
                }
                if (phase == "retirement-delete-file" && !after)
                {
                    attempted = true;
                    Assert.Throws<IOException>(() => fs.File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
                    throw new IOException("Stop before deletion.");
                }
            });
            string authority = new string('A', 64);
            void Retire() => engine.RetireTerminalPayloads(plan, InstallTransactionResult.Committed, target, authority);
            if (corrupt)
                Assert.Throws<InvalidDataException>(Retire);
            else
                Assert.Throws<IOException>(Retire);
            Assert.That(attempted, Is.EqualTo(!corrupt));
            Assert.That(fs.File.Exists(fs.Path.Combine(fixture.SourceRoot, "game.exe")), Is.True);
            Assert.That(fs.Directory.EnumerateFiles(fs.Path.Combine(plan.TransactionRoot, "undo")), Is.Not.Empty);
            fs.File.WriteAllBytes(source, bytes);
            Engine(fs).RetireTerminalPayloads(plan, InstallTransactionResult.Committed, target, authority);
            Assert.That(fs.Directory.Exists(plan.SourceRoot), Is.False);
            AssertGeneration(fs, plan, true);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>One read handle must not prevent another name for the same file from being moved or retired.</summary>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void LinkedOriginals_ApplyAndRetireWithoutBlockingEachOther()
    {
        var (fs, fixture, root) = NativeFixture();
        try
        {
            if (fs.DriveInfo.New(fs.Path.GetPathRoot(root)!).DriveFormat != "NTFS")
                Assert.Ignore("This test needs an NTFS volume for hard links.");
            const string first = "original.bin";
            const string second = "linked.bin";
            var bytes = new byte[8 * 1024 * 1024];
            Put(fs, fixture.InstallRoot, first, bytes);
            string path = fs.Path.Combine(fixture.InstallRoot, first);
            fs.File.CreateHardLink(fs.Path.Combine(fixture.InstallRoot, second), path);
            string external = fs.Path.Combine(root, "outside.bin");
            fs.File.CreateHardLink(external, path);
            var original = new StockBaselineFile(first, bytes.Length, Digest(bytes));
            var originals = new List<StockBaselineFile>(fixture.Current.Files) { original, original with { Path = second } };
            for (int index = 0; index < 64; index++)
            {
                string other = $"obsolete-{index:D3}.bin";
                Put(fs, fixture.InstallRoot, other, USER_BYTES);
                originals.Add(new StockBaselineFile(other, USER_BYTES.Length, Digest(USER_BYTES)));
            }
            var old = new StockBaselineManifest("old", "linked originals", originals);
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fixture.TransactionRoot, old, fixture.Target, old, fixture.Archive,
                useChangedFileStaging: true, useMovedFileUndo: true);
            bool checkedLinks = false;
            var engine = Engine(fs, (name, after) =>
            {
                if (name != "journal-prepared:open" || after)
                    return;
                // A handle pinned through either name could deny delete access on older Windows versions.
                using var check = fs.File.Open(external, FileMode.Open, FileAccess.Read, FileShare.None);
                checkedLinks = true;
            });
            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            Assert.That(checkedLinks, Is.True);
            engine.RetireTerminalPayloads(plan, InstallTransactionResult.Committed, plan.Target, new string('A', 64));
            AssertGeneration(fs, plan, true);
            Assert.That(fs.Directory.Exists(fs.Path.Combine(plan.TransactionRoot, "removed")), Is.False);
            Assert.That(Digest(fs.File.ReadAllBytes(external)), Is.EqualTo(original.Sha256));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Large originals cannot change between verification and the corresponding move or deletion.</summary>
    [TestCase("move")]
    [TestCase("delete")]
    [TestCase("abort")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void LargeOriginal_ProtectedThroughMutationAndReleasedOnFailure(string phase)
    {
        var (fs, fixture, root) = NativeFixture();
        try
        {
            var drive = fs.DriveInfo.New(fs.Path.GetPathRoot(root)!);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
                Assert.Ignore("This volume does not support native read pins.");
            const string original = "large-stock.bin";
            var bytes = new byte[8 * 1024 * 1024];
            Put(fs, fixture.InstallRoot, original, bytes);
            var old = new StockBaselineManifest("old", "moved originals", fixture.Current.Files.Append(
                new StockBaselineFile(original, bytes.Length, Digest(bytes))));
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fixture.TransactionRoot, old, fixture.Target, old, fixture.Archive,
                useChangedFileStaging: true, useMovedFileUndo: true);
            string live = fs.Path.Combine(plan.InstallRoot, original);
            bool checkedSharing = false;
            var engine = Engine(fs, (name, after) =>
            {
                if (after || checkedSharing || name != (phase == "delete" ? "retirement-delete-file" : "journal-prepared:open"))
                    return;
                string path = phase == "delete"
                    ? fs.Directory.EnumerateFiles(fs.Path.Combine(plan.TransactionRoot, "removed")).Single()
                    : live;
                Assert.Throws<IOException>(() => fs.File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
                checkedSharing = true;
                if (phase == "abort")
                    throw new IOException("Interrupted after original verification.");
            });
            if (phase == "abort")
            {
                Assert.Throws<IOException>(() => engine.Apply(plan));
                fs.File.Open(live, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
                Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
                AssertGeneration(fs, plan, false);
            }
            else
            {
                Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
                engine.RetireTerminalPayloads(plan, InstallTransactionResult.Committed, plan.Target, new string('A', 64));
                AssertGeneration(fs, plan, true);
            }
            Assert.That(checkedSharing, Is.True);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>A moved original stays protected through the first cleanup, with independent checks after restart.</summary>
    /// <param name="scenario">A live cleanup, interruption, hard link or change to the private copy.</param>
    [TestCase("commit")]
    [TestCase("cancel")]
    [TestCase("failed-move")]
    [TestCase("hard-link")]
    [TestCase("range-lock")]
    [TestCase("stream")]
    [TestCase("restart")]
    [TestCase("retry-delete")]
    [Platform("Win")]
    [NonParallelizable]
    [SupportedOSPlatform("windows")]
    public void Retirement_ProtectsOnlyTheMovedOriginalUntilCleanup(string scenario)
    {
        var (fs, fixture, root) = NativeFixture();
        try
        {
            var drive = fs.DriveInfo.New(fs.Path.GetPathRoot(root)!);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
                Assert.Ignore("This fixture needs a local NTFS volume.");
            const string original = "large-stock.bin";
            byte[] bytes = new byte[8 * 1024 * 1024];
            Put(fs, fixture.InstallRoot, original, bytes);
            fs.File.Delete(fixture.Archive.Path);
            string live = fs.Path.Combine(fixture.InstallRoot, original);
            string external = fs.Path.Combine(root, "external.bin");
            if (scenario == "hard-link")
                fs.File.CreateHardLink(external, live);
            var old = new StockBaselineManifest("old", "stock", fixture.Current.Files.Append(
                new StockBaselineFile(original, bytes.Length, Digest(bytes))));
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fixture.TransactionRoot, old, fixture.Target, old, null, useChangedFileStaging: true,
                useMovedFileUndo: true, useOwnedSourceStaging: true, omitStockArchive: true, useDirectPublication: true);
            string slot = fs.Path.Combine(plan.TransactionRoot, "removed", "00000001");
            using var cancellation = new CancellationTokenSource();
            using var pins = new InstallTransactionEngine.ReadPins([]);
            var engine = Engine(fs, (name, after) =>
            {
                if (after && name == "remove-1")
                {
                    if (scenario == "cancel")
                        cancellation.Cancel();
                    if (scenario == "failed-move")
                        throw new IOException("interrupted removal");
                }
                if (scenario == "retry-delete" && name == "retirement-delete-file" && !after)
                    throw new IOException("interrupted deletion");
            });
            InstallTransactionResult Apply() => engine.Apply(plan, cancellation.Token, null, null, freshStock: true, removalPins: pins);
            void TestExclusive(string path) => fs.File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
            if (scenario is "cancel" or "failed-move")
            {
                if (scenario == "cancel")
                    Assert.Throws<OperationCanceledException>(() => Apply());
                else
                {
                    Assert.That(Assert.Throws<IOException>(() => Apply())!.Message, Is.EqualTo("interrupted removal"));
                    TestExclusive(slot);
                    Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
                }
                TestExclusive(live);
                Assert.That(Digest(fs.File.ReadAllBytes(live)), Is.EqualTo(Digest(bytes)));
                return;
            }

            Assert.That(Apply(), Is.EqualTo(InstallTransactionResult.Committed));
            if (scenario == "hard-link")
                TestExclusive(external);
            else
                Assert.Throws<IOException>(() => TestExclusive(slot));
            string authority = new('A', 64);
            bool Retire() => engine.TryRetireTerminalPayloads(plan, InstallTransactionResult.Committed, plan.Target,
                authority, CancellationToken.None, false, null, false, generationJustVerified: true, removalPins: pins);
            if (scenario == "range-lock")
            {
                using var reader = File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                reader.Lock(0, 1);
                Assert.Throws<IOException>(() => Retire());
            }
            else if (scenario == "stream")
            {
                fs.File.WriteAllText(slot + ":user", "preserve");
                Assert.Throws<InvalidDataException>(() => Retire());
                Assert.That(fs.File.ReadAllText(slot + ":user"), Is.EqualTo("preserve"));
                return;
            }
            else if (scenario == "restart")
                pins.Dispose();
            else if (scenario == "retry-delete")
                Assert.That(Assert.Throws<IOException>(() => Retire())!.Message, Is.EqualTo("interrupted deletion"));
            else
            {
                ulong before = ProcessReadBytes();
                Assert.That(Retire(), Is.True);
                ulong read = ProcessReadBytes() - before;
                Assert.That(fs.File.Exists(slot), Is.False);
                if (scenario == "hard-link")
                {
                    Assert.That(read, Is.GreaterThanOrEqualTo((ulong)bytes.Length), "A hard link needs a fresh verification.");
                    Assert.That(Digest(fs.File.ReadAllBytes(external)), Is.EqualTo(Digest(bytes)));
                }
                else
                    Assert.That(read, Is.LessThan((ulong)bytes.Length), "Cleanup reread an already verified original.");
                return;
            }
            TestExclusive(slot);
            bytes[0] = 42;
            fs.File.WriteAllBytes(slot, bytes);
            Assert.Throws<InvalidDataException>(() => Engine(fs).RetireTerminalPayloads(plan,
                InstallTransactionResult.Committed, plan.Target, authority));
            Assert.That(Digest(fs.File.ReadAllBytes(slot)), Is.EqualTo(Digest(bytes)));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    // The fixture runs alone. Its other files and journals are much smaller than the original.
    [SupportedOSPlatform("windows")]
    private static ulong ProcessReadBytes()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        // IO_COUNTERS stores three operation counts followed by three byte counts, starting with reads.
        var counters = new ulong[6];
        if (!GetProcessIoCounters(process.Handle, counters))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return counters[3];
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern safe bool GetProcessIoCounters(nint process, [Out] ulong[] counters);

    /// <summary>Concurrent rollback cleanup rechecks each blob and leaves an interrupted inventory retryable.</summary>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void Retirement_ParallelDeletesKeepChangedBytesAndResume()
    {
        var (fs, fixture, root) = NativeFixture();
        try
        {
            var originals = new List<StockBaselineFile>(fixture.Current.Files);
            for (int index = 0; index < 64; index++)
            {
                string path = $"obsolete-{index:D3}.bin";
                byte[] bytes = Encoding.UTF8.GetBytes($"stock-{index}");
                Put(fs, fixture.InstallRoot, path, bytes);
                originals.Add(new StockBaselineFile(path, bytes.Length, Digest(bytes)));
            }
            var old = new StockBaselineManifest("old", "moved originals", originals);
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fixture.TransactionRoot, old, fixture.Target, old, fixture.Archive,
                useChangedFileStaging: true, useMovedFileUndo: true);
            Assert.That(Engine(fs).Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));

            string removed = fs.Path.Combine(plan.TransactionRoot, "removed");
            string changed = fs.Directory.EnumerateFiles(removed).First();
            byte[] originalBytes = fs.File.ReadAllBytes(changed);
            string undo = fs.Path.Combine(plan.TransactionRoot, "undo");
            string complete = fs.Path.Combine(plan.TransactionRoot, "payload-retirement.complete");
            string authority = new string('A', 64);
            using var rendezvous = new Barrier(2);
            int started = 0;
            var engine = Engine(fs, (name, after) =>
            {
                if (name != "retirement-delete-file" || after)
                    return;
                // The source goes first, after all rollback bytes have passed preflight.
                if (fs.Directory.Exists(plan.SourceRoot))
                    fs.File.WriteAllBytes(changed, USER_BYTES);
                if (fs.Directory.Exists(undo))
                    return;
                if (Interlocked.Increment(ref started) <= 2 && !rendezvous.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Independent rollback files were not retired concurrently.");
            });
            Assert.Throws<InvalidDataException>(() =>
                engine.RetireTerminalPayloads(plan, InstallTransactionResult.Committed, plan.Target, authority));
            Assert.That(started, Is.GreaterThanOrEqualTo(2));
            Assert.That(fs.File.ReadAllBytes(changed), Is.EqualTo(USER_BYTES));
            Assert.That(fs.File.Exists(complete), Is.False);

            fs.File.WriteAllBytes(changed, originalBytes);
            Engine(fs).RetireTerminalPayloads(plan, InstallTransactionResult.Committed, plan.Target, authority);
            Assert.That(fs.Directory.Exists(removed), Is.False);
            Assert.That(fs.File.Exists(complete), Is.True);
            Assert.That(fs.File.ReadAllBytes(fs.Path.Combine(plan.InstallRoot, USER)), Is.EqualTo(USER_BYTES));
            Assert.That(fs.File.ReadAllBytes(plan.Archive.Path), Is.EqualTo(ARCHIVE_BYTES));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>A moved source recreated after preflight cannot become a new deletion target in that pass.</summary>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void Retirement_RecreatedMovedSourceBlocksDirectoryRemoval()
    {
        var (fs, fixture, root) = NativeFixture();
        try
        {
            const string ADDED = "new.bin";
            Put(fs, fixture.SourceRoot, ADDED, USER_BYTES);
            var target = new StockBaselineManifest("new", "owned source", fixture.Target.Files.Append(
                new StockBaselineFile(ADDED, USER_BYTES.Length, Digest(USER_BYTES))));
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fixture.TransactionRoot, fixture.Current, target, fixture.Stock, fixture.Archive,
                useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: true);
            Assert.That(Engine(fs).Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            string moved = fs.Path.Combine(plan.SourceRoot, ADDED);
            Assert.That(fs.File.Exists(moved), Is.False);
            var engine = Engine(fs, (name, after) =>
            {
                if (name == "retirement-delete-file" && !after && fs.Directory.Exists(plan.SourceRoot) && !fs.File.Exists(moved))
                    Put(fs, plan.SourceRoot, ADDED, USER_BYTES);
            });
            Assert.Throws<IOException>(() => engine.RetireTerminalPayloads(plan, InstallTransactionResult.Committed,
                target, new string('A', 64)));
            Assert.That(fs.File.ReadAllBytes(moved), Is.EqualTo(USER_BYTES));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "payload-retirement.complete")), Is.False);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }
}
