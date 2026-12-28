using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Transactions;

public partial class InstallTransactionEngineTest
{
    [SupportedOSPlatform("windows")]
    private static (RealFileSystem Fs, InstallTransactionPlan Plan, string Root) DirectPublicationFixture()
    {
        var (fs, staged, root) = WindowsPublicationFixture();
        var plan = new InstallTransactionPlan(staged.TransactionId, staged.InstallRoot, staged.SourceRoot,
            staged.TransactionRoot, staged.Current, staged.Target, staged.Stock, staged.Archive,
            existingUnownedDirectories: staged.ExistingUnownedDirectories, useChangedFileStaging: true,
            useMovedFileUndo: true, useOwnedSourceStaging: true, useDirectPublication: true);
        return (fs, plan, root);
    }

    [TestCase("journal-prepared:flush", false)]
    [TestCase("windows-candidate-1:inherit", false)]
    [TestCase("windows-candidate-1:inherit", true)]
    [TestCase("install-1:publish", true)]
    [TestCase("install-1:release-stage", true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_PreservesIdenticalLateAdditions(string boundary, bool direct)
    {
        var (fs, plan, root) = direct ? DirectPublicationFixture() : WindowsPublicationFixture();
        try
        {
            string active = fs.Path.Combine(plan.InstallRoot, "mods", "first.bin");
            string candidate = fs.Path.Combine(plan.InstallRoot, "mods", $".redux-transaction-{plan.TransactionId:N}-00000001.tmp");
            string staged = direct ? fs.Path.Combine(plan.SourceRoot, "mods", "first.bin") :
                fs.Path.Combine(plan.TransactionRoot, "target", "00000001");
            bool copied = boundary == "install-1:release-stage";
            if (copied)
            {
                var source = new FileInfo(staged);
                FileSecurity access = source.GetAccessControl();
                access.SetAccessRuleProtection(true, true);
                source.SetAccessControl(access);
            }
            bool injected = false;
            var engine = Engine(fs, (name, after) =>
            {
                if (name != boundary || after != (boundary != "install-1:publish"))
                    return;
                Assert.That(fs.File.Exists(active), Is.False);
                fs.File.WriteAllText(active, "first");
                injected = true;
                if (after)
                    throw new IOException("Stopped before publishing the addition.");
            });
            var failure = Assert.Catch(() => engine.Apply(plan));
            Assert.That(injected, Is.True, failure?.Message);
            Assert.That(failure, Is.InstanceOf<IOException>().Or.InstanceOf<InvalidDataException>());
            bool sibling = copied || boundary.EndsWith(":inherit", StringComparison.Ordinal);
            Assert.That(fs.File.Exists(candidate), Is.EqualTo(sibling));
            Assert.That(fs.File.Exists(staged), Is.EqualTo(!copied));
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
                Assert.That(fs.File.ReadAllText(active), Is.EqualTo("first"));
                Assert.That(fs.File.Exists(candidate), Is.EqualTo(sibling));
                Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")),
                    Is.EqualTo(boundary == "journal-prepared:flush" ? "old" : "new"));
            }
            fs.File.Delete(active);
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
            Assert.That(fs.File.Exists(candidate), Is.False);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Recovery cannot claim an identical file that arrived after the first rollback attempt.</summary>
    /// <param name="copied">True if the source requires a sibling copy before publication.</param>
    /// <param name="lostSiblingRecord">The record left after losing the sibling, or null for ordinary rollback.</param>
    [TestCase(false, null)]
    [TestCase(true, null)]
    [TestCase(true, "complete")]
    [TestCase(true, "empty")]
    [TestCase(true, "partial")]
    [TestCase(true, "missing-intent")]
    [TestCase(true, "missing-bitmap")]
    [TestCase(true, "empty-recovery")]
    [TestCase(true, "replaced-before-journal")]
    [TestCase(true, "deleted")]
    [TestCase(true, "corrupt")]
    [TestCase(true, "foreign")]
    [TestCase(true, "replaced")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_RepeatedRollbackPreservesAnIdenticalArrival(bool copied, string? lostSiblingRecord)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            string active = fs.Path.Combine(plan.InstallRoot, "mods", "first.bin");
            string staged = fs.Path.Combine(plan.SourceRoot, "mods", "first.bin");
            if (copied)
            {
                var source = new FileInfo(staged);
                FileSecurity access = source.GetAccessControl();
                access.SetAccessRuleProtection(true, true);
                source.SetAccessControl(access);
            }
            string first = copied ? "install-1:release-stage" : "install-1:publish";
            string second = copied ? "cleanup-windows-publication-1" : "rollback-add:mods/first.bin";
            void Interrupt(string name, bool after)
            {
                if (after && (name == first || name == second))
                    throw new IOException(name);
            }
            Assert.That(Assert.Throws<IOException>(() => Engine(fs, Interrupt).Apply(plan))!.Message, Is.EqualTo(first));
            string sibling = fs.Path.Combine(plan.InstallRoot, "mods", $".redux-transaction-{plan.TransactionId:N}-00000001.tmp");
            if (lostSiblingRecord is not null)
            {
                Assert.That(fs.File.ReadAllText(sibling), Is.EqualTo("first"));
                fs.File.Delete(sibling);
                Assert.That(fs.File.Exists(staged), Is.False);
                InterruptRollbackAdditions(fs, plan, lostSiblingRecord);
            }
            else
            {
                Assert.That(Assert.Throws<IOException>(() => Engine(fs, Interrupt).Recover(plan))!.Message, Is.EqualTo(second));
            }
            Assert.That(fs.File.Exists(active), Is.False);
            fs.File.WriteAllText(active, "first");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(() => Engine(fs).Recover(plan), Throws.TypeOf<InvalidDataException>());
                    Assert.That(fs.File.Exists(active), Is.True, active);
                    Assert.That(fs.File.Exists(staged), Is.EqualTo(lostSiblingRecord is null), staged);
                    Assert.That(fs.File.Exists(sibling), Is.False, sibling);
                }
                Assert.That(fs.File.ReadAllText(active), Is.EqualTo("first"));
                if (lostSiblingRecord is null)
                    Assert.That(fs.File.ReadAllText(staged), Is.EqualTo("first"));
            }
            if (lostSiblingRecord is not (null or "complete" or "empty" or "partial" or "missing-bitmap"))
                return;
            fs.File.Delete(active);
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>A torn addition record must allow the original rollback to finish and retire its private files.</summary>
    /// <param name="record">The interruption while recording a published addition.</param>
    [TestCase("empty")]
    [TestCase("partial")]
    [TestCase("journal-open")]
    [TestCase("legacy")]
    [TestCase("legacy-prefix")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_InterruptedRollbackWithPublishedAdditionResumes(string record)
    {
        bool legacy = record is "legacy" or "legacy-prefix";
        var (fs, plan, root) = legacy ? WindowsPublicationFixture() : DirectPublicationFixture();
        try
        {
            var applying = Engine(fs, (name, after) =>
            {
                if (name == "install-1:publish" && after)
                    throw new IOException(name);
            });
            Assert.That(Assert.Throws<IOException>(() => applying.Apply(plan))!.Message, Is.EqualTo("install-1:publish"));
            string active = fs.Path.Combine(plan.InstallRoot, "mods", "first.bin");
            string source = legacy ? fs.Path.Combine(plan.TransactionRoot, "rollback", $"{plan.Current.Files.Count + 1:D8}") :
                fs.Path.Combine(plan.SourceRoot, "mods", "first.bin");
            InterruptRollbackAdditions(fs, plan, record);
            Assert.That(fs.File.ReadAllText(active), Is.EqualTo("first"));
            Assert.That(fs.File.Exists(source), Is.False);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
                AssertGeneration(fs, plan, false);
                Assert.That(fs.File.ReadAllText(source), Is.EqualTo("first"));
            }
            Engine(fs).RetireTerminalPayloads(plan, InstallTransactionResult.RolledBack, plan.Target, new string('A', 64));
            Assert.That(fs.Directory.Exists(plan.SourceRoot), Is.False);
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "rollback-additions")), Is.EqualTo(!legacy));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>A replacement-only v1 transaction may have opened its journal before writing the first byte.</summary>
    /// <param name="direct">Direct publication has always required the bitmap.</param>
    [TestCase(false), TestCase(true), Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_EmptyLegacyRecoveryWithOnlyReplacements(bool direct)
    {
        var (fs, original, root) = NativeFixture();
        try
        {
            var plan = direct ? new InstallTransactionPlan(original.TransactionId, original.InstallRoot, original.SourceRoot,
                original.TransactionRoot, original.Current, original.Target, original.Stock, original.Archive,
                useChangedFileStaging: true, useMovedFileUndo: true, useOwnedSourceStaging: true, useDirectPublication: true) : original;
            InterruptWithEmptyRecovery(fs, plan);
            if (direct)
            {
                Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
                AssertGeneration(fs, plan, true);
                return;
            }
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "rollback-additions")), Is.False);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    private static void InterruptWithEmptyRecovery(RealFileSystem fs, InstallTransactionPlan plan)
    {
        var applying = Engine(fs, (name, after) =>
        {
            if (after && name == "install-0")
                throw new IOException(name);
        });
        Assert.That(Assert.Throws<IOException>(() => applying.Apply(plan))!.Message, Is.EqualTo("install-0"));
        fs.File.WriteAllBytes(fs.Path.Combine(plan.TransactionRoot, "recovery"), []);
    }

    private static void InterruptRollbackAdditions(RealFileSystem fs, InstallTransactionPlan plan, string record)
    {
        string recovery = fs.Path.Combine(plan.TransactionRoot, "recovery");
        if (record is "legacy" or "legacy-prefix")
        {
            byte[] journal = Record(plan, "rollingback");
            fs.File.WriteAllBytes(recovery, record == "legacy" ? journal : journal[..^1]);
            return;
        }
        var (boundary, stopAfter) = record switch
        {
            "intent-only" => ("reserve-rollback-additions:flush", true),
            "empty" or "missing-intent" or "missing-bitmap" => ("rollback-additions:write", false),
            "partial" => ("rollback-additions:write", true),
            "empty-recovery" or "replaced-before-journal" or "journal-open" => ("recovery-rollingback:write", false),
            "corrupt" or "foreign" or "flushed" => ("rollback-additions:flush", true),
            "finish-before" or "finish-after" => ("rollback-additions:finish", record == "finish-after"),
            _ => ("recovery-rollingback:flush", true)
        };
        var engine = Engine(fs, (name, after) =>
        {
            if (name == boundary && after == stopAfter)
                throw new IOException(name);
        });
        Assert.That(Assert.Throws<IOException>(() => engine.Recover(plan))!.Message, Is.EqualTo(boundary));
        string path = fs.Path.Combine(plan.TransactionRoot, "rollback-additions");
        if (record == "intent-only")
        {
            Assert.That(fs.File.Exists(path), Is.False);
            return;
        }
        byte[] bytes = fs.File.ReadAllBytes(path);
        if (record is "missing-intent" or "empty-recovery")
        {
            // Keep the original empty-journal reproduction independent of the new temporary intent.
            string? intent = fs.Directory.EnumerateFiles(plan.TransactionRoot)
                .SingleOrDefault(file => file.StartsWith(path + ".", StringComparison.Ordinal));
            if (record == "missing-intent")
                Assert.That(intent, Is.Not.Null);
            if (intent is not null)
                fs.File.Delete(intent);
        }
        if (record is "empty" or "missing-intent" or "missing-bitmap")
        {
            Assert.That(bytes, Is.Empty);
            if (record == "missing-bitmap")
                fs.File.Delete(path);
            return;
        }
        Assert.That(bytes, Is.Not.Empty);
        switch (record)
        {
            case "complete":
            case "flushed":
            case "finish-before":
            case "finish-after":
                break;
            case "journal-open":
                Assert.That(fs.File.ReadAllBytes(recovery), Is.Empty);
                break;
            case "partial":
                // The write tore before the bitmap. Its prefix also matches a record including the late file.
                int headerLength = Encoding.ASCII.GetByteCount($"1|{plan.GetDigest()}|");
                fs.File.WriteAllBytes(path, bytes[..headerLength]);
                break;
            case "empty-recovery":
            case "deleted":
                if (record == "empty-recovery")
                    Assert.That(fs.File.ReadAllBytes(recovery), Is.Empty);
                fs.File.Delete(path);
                break;
            case "corrupt":
            case "foreign":
            case "replaced":
            case "replaced-before-journal":
                // Both fixtures lose target 1. Set its bit to make the record authorize the late file.
                // A valid checksum must still agree with the original intent or the flushed journal.
                byte[] mask = Convert.FromBase64String(Encoding.ASCII.GetString(bytes).Split('|')[2]);
                mask[0] |= 1 << 1;
                byte[] altered = Record(record == "foreign" ? Fixture().Plan : plan, Convert.ToBase64String(mask));
                if (record == "corrupt")
                    altered[^2] ^= 1;
                fs.File.WriteAllBytes(path, altered);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(record));
        }
    }

    [TestCase("bytes"), TestCase("destination"), Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_RechecksCandidateAtCleanup(string conflict)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            var interrupted = Engine(fs, (name, after) =>
            {
                if (name == "windows-candidate-1:inherit" && after)
                    throw new IOException("Stopped at the permission probe.");
            });
            Assert.Throws<IOException>(() => interrupted.Apply(plan));
            string candidate = fs.Path.Combine(plan.InstallRoot, "mods", $".redux-transaction-{plan.TransactionId:N}-00000001.tmp");
            string active = fs.Path.Combine(plan.InstallRoot, "mods", "first.bin");
            string path = conflict == "bytes" ? candidate : active;
            string contents = conflict == "bytes" ? "other" : "first";
            var recovery = Engine(fs, (name, after) =>
            {
                if (name == "cleanup-windows-publication-1" && !after)
                    fs.File.WriteAllText(path, contents);
            });
            Assert.Throws<InvalidDataException>(() => recovery.Recover(plan));
            Assert.That(fs.File.ReadAllText(path), Is.EqualTo(contents));
            Assert.That(fs.File.Exists(candidate), Is.True);
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo("new"));
            fs.File.Delete(path);
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>A later addition that cannot be published stops the transaction before the first replacement.</summary>
    /// <param name="kind">The fault introduced in the private source.</param>
    [TestCase("locked")]
    [TestCase("missing")]
    [TestCase("truncated")]
    [TestCase("same-length")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_RejectsUnavailableSourcesBeforePrepared(string kind)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            string source = fs.Path.Combine(plan.SourceRoot, "mods", "second.bin");
            if (kind == "missing")
                fs.File.Delete(source);
            if (kind == "truncated")
                fs.File.WriteAllBytes(source, USER_BYTES);
            if (kind == "same-length")
            {
                var bytes = fs.File.ReadAllBytes(source);
                bytes[0] ^= 1;
                fs.File.WriteAllBytes(source, bytes);
            }
            using var reader = kind == "locked" ? fs.File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            if (reader is not null)
                Assert.That(Digest(fs.File.ReadAllBytes(source)),
                    Is.EqualTo(plan.Target.Files.Single(file => file.Path == "mods/second.bin").Sha256));

            bool preparingFinished = false;
            var engine = Engine(fs, (name, _) =>
            {
                if (name == "journal-prepared:open")
                    preparingFinished = true;
            });
            Assert.That(() => engine.Apply(plan), Throws.InstanceOf<IOException>().Or.InstanceOf<InvalidDataException>());
            AssertGeneration(fs, plan, false);
            Assert.That(preparingFinished, Is.False);
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Same-length changes still block qualification, transfer and direct publication.</summary>
    /// <param name="boundary">The operation that must check the changed file.</param>
    [TestCase("stage-0:security")]
    [TestCase("stage-0:transfer")]
    [TestCase("install-2:publish")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_RechecksBytesAtMutation(string boundary)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            bool addition = boundary == "install-2:publish";
            string candidate = addition
                ? fs.Path.Combine(plan.SourceRoot, "mods", "second.bin")
                : fs.Path.Combine(plan.InstallRoot, $".redux-transaction-{plan.TransactionId:N}-security-00000000.tmp");
            var engine = Engine(fs, (name, after) =>
            {
                if (after || name != boundary)
                    return;
                byte[] bytes = fs.File.ReadAllBytes(candidate);
                bytes[0] ^= 1;
                fs.File.WriteAllBytes(candidate, bytes);
            });

            Assert.That(() => engine.Apply(plan), Throws.TypeOf<InvalidDataException>().With.Message.Contains(candidate));
            Assert.That(fs.File.Exists(candidate), Is.True);
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "mods", "second.bin")), Is.False);
            if (addition)
                Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Missing Windows ownership cannot hide changed permissions or release rollback material.</summary>
    /// <param name="retire">True for payload cleanup, false for restart recovery.</param>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_MissingAuthorityRetainsCommittedUndo(bool retire)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            Assert.That(Engine(fs).Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            string undo = fs.Path.Combine(plan.TransactionRoot, "undo", "00000000");
            var active = new FileInfo(fs.Path.Combine(plan.InstallRoot, "game.exe"));
            FileSecurity access = FileSystemAclExtensions.GetAccessControl(active);
            access.SetAccessRuleProtection(true, true);
            FileSystemAclExtensions.SetAccessControl(active, access);
            Assert.That(WindowsDescriptor(active.FullName), Is.Not.EqualTo(WindowsDescriptor(undo)));
            fs.File.Delete(fs.Path.Combine(plan.TransactionRoot, "windows-publication-v2"));

            if (retire)
            {
                Assert.Throws<InvalidDataException>(() => Engine(fs).RetireTerminalPayloads(plan,
                    InstallTransactionResult.Committed, plan.Target, new string('A', 64)));
            }
            else
            {
                Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
            }
            Assert.That(fs.File.ReadAllText(undo), Is.EqualTo("old"));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "payload-retirement.json")), Is.False);
            AssertGeneration(fs, plan, true);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Recovery requires the complete plan-bound v2 marker before changing any prepared transaction.</summary>
    /// <param name="boundary">The last completed operation.</param>
    /// <param name="marker">The marker left behind at restart.</param>
    [TestCase("journal-prepared:flush", "missing")]
    [TestCase("install-0:publish", "missing")]
    [TestCase("install-0:publish", "v1")]
    [TestCase("install-0:publish", "partial")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_RefusesUnqualifiedRollback(string boundary, string marker)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            var engine = Engine(fs, (name, after) =>
            {
                if (after && name == boundary)
                    throw new IOException("Interrupt before commit.");
            });
            Assert.That(() => engine.Apply(plan), Throws.TypeOf<IOException>().With.Message.EqualTo("Interrupt before commit."));
            string v2 = fs.Path.Combine(plan.TransactionRoot, "windows-publication-v2");
            string v1 = fs.Path.Combine(plan.TransactionRoot, "windows-publication-v1");
            byte[] complete = fs.File.ReadAllBytes(v2);
            fs.File.Delete(v2);
            if (marker == "v1")
                fs.File.WriteAllText(v1, $"windows-publication-v1\n{plan.GetDigest()}\n", new UTF8Encoding(false));
            if (marker == "partial")
                fs.File.WriteAllBytes(v2, complete[..^1]);

            Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "recovery")), Is.False);
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")),
                Is.EqualTo(boundary == "install-0:publish" ? "new" : "old"));
            fs.File.Delete(v1);
            fs.File.WriteAllBytes(v2, complete);
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Interruption before the ownership marker is complete still allows preparation cleanup.</summary>
    /// <param name="boundary">The operation that did not start.</param>
    [TestCase("write-plan:open")]
    [TestCase("write-windows-publication-authority:open")]
    [TestCase("write-windows-publication-authority:write")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_AbortedPreparationCanRetire(string boundary)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            var engine = Engine(fs, (name, after) =>
            {
                if (!after && name == boundary)
                    throw new IOException("Interrupt initialization.");
            });
            Assert.That(() => engine.Apply(plan), Throws.TypeOf<IOException>().With.Message.EqualTo("Interrupt initialization."));
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Engine(fs).RetireTerminalPayloads(plan, InstallTransactionResult.RolledBack, plan.Target, new string('A', 64));
            Assert.That(fs.Directory.Exists(plan.SourceRoot), Is.False);
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>An older owned-source plan may legitimately have no Windows ownership marker.</summary>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_UnmarkedVersionSixStillRecovers()
    {
        var (fs, plan, root) = WindowsPublicationFixture();
        try
        {
            Assert.That(Engine(fs).Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            fs.File.Delete(fs.Path.Combine(plan.TransactionRoot, "windows-publication-v2"));
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.Committed));
            Engine(fs).RetireTerminalPayloads(plan, InstallTransactionResult.Committed, plan.Target, new string('A', 64));
            AssertGeneration(fs, plan, true);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Skipping intermediate moves still allows independent replacement copies to overlap.</summary>
    [Test, Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void DirectPublication_MixedPlanStagesReplacementsConcurrently()
    {
        var (fs, fixture, root, _) = WindowsSecurityFixture();
        try
        {
            Put(fs, fixture.InstallRoot, USER, USER_BYTES);
            var originals = new List<StockBaselineFile>(fixture.Current.Files);
            var targets = new List<StockBaselineFile>(fixture.Target.Files);
            byte[] oldBytes = Encoding.UTF8.GetBytes("old");
            byte[] newBytes = Encoding.UTF8.GetBytes("replacement");
            for (int index = 1; index < 20; index++)
            {
                string path = $"replace-{index:D3}.bin";
                Put(fs, fixture.InstallRoot, path, oldBytes);
                Put(fs, fixture.SourceRoot, path, newBytes);
                originals.Add(new StockBaselineFile(path, oldBytes.Length, Digest(oldBytes)));
                targets.Add(new StockBaselineFile(path, newBytes.Length, Digest(newBytes)));
            }
            for (int index = 1; index < 100; index++)
            {
                string path = $"new-{index:D3}.bin";
                Put(fs, fixture.SourceRoot, path, newBytes);
                targets.Add(new StockBaselineFile(path, newBytes.Length, Digest(newBytes)));
            }
            var old = new StockBaselineManifest("old", "original files", originals);
            var target = new StockBaselineManifest("new", "mixed update", targets);
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
                fs.Path.Combine(root, "owned-work"), old, target, old, fixture.Archive, useChangedFileStaging: true,
                useMovedFileUndo: true, useOwnedSourceStaging: true, useDirectPublication: true);
            using var rendezvous = new Barrier(2);
            int copies = 0;
            var engine = Engine(fs, (name, after) =>
            {
                if (!after && name.StartsWith("stage-", StringComparison.Ordinal) &&
                    name.EndsWith(":open", StringComparison.Ordinal) && Interlocked.Increment(ref copies) <= 2 &&
                    !rendezvous.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The replacement copies ran serially.");
            });
            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            Assert.That(copies, Is.EqualTo(originals.Count));
            AssertGeneration(fs, plan, true);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Direct publication skips staging moves and preserves ownership through commit or interruption.</summary>
    /// <param name="interrupt">The completed operation at which to interrupt, or null for a full commit.</param>
    [TestCase(null)]
    [TestCase("windows-candidate-1:inherit")]
    [TestCase("windows-candidate-1:release-probe")]
    [TestCase("install-1:publish")]
    [TestCase("install-3:publish")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void NewFiles_PublishDirectlyFromTheVerifiedOperationAndRecover(string? interrupt)
    {
        var (fs, plan, root) = DirectPublicationFixture();
        try
        {
            int moves = 0;
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (!after)
                    return;
                if (name is "journal-prepared:flush" or "journal-committed:flush")
                {
                    string marker = fs.Path.Combine(plan.TransactionRoot, "windows-publication-v2");
                    Assert.Throws<IOException>(() =>
                    {
                        using var writer = fs.File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    });
                }
                if (name.StartsWith("stage-", StringComparison.Ordinal) && name.EndsWith(":move", StringComparison.Ordinal))
                    moves++;
                if (name == interrupt)
                    throw new IOException("Interrupted during file publication.");
            });
            if (interrupt is null)
            {
                Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
                AssertGeneration(fs, plan, true);
            }
            else
            {
                var error = Assert.Throws<IOException>(() => engine.Apply(plan));
                Assert.That(error!.Message, Does.Contain("Interrupted during file publication"));
                Assert.That(new InstallTransactionEngine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
                AssertGeneration(fs, plan, false);
            }
            Assert.That(moves, Is.Zero);
            Assert.That(fs.File.ReadAllBytes(fs.Path.Combine(plan.InstallRoot, USER)), Is.EqualTo(USER_BYTES));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }
}
