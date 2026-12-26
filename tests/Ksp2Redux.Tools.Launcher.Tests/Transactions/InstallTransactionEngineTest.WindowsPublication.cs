using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Tests.Transactions;

public partial class InstallTransactionEngineTest
{
    [SupportedOSPlatform("windows")]
    private static (RealFileSystem Fs, InstallTransactionPlan Plan, string Root) WindowsPublicationFixture(bool earlierSibling = false)
    {
        var (fs, fixture, root, _) = WindowsSecurityFixture();
        Put(fs, fixture.InstallRoot, USER, USER_BYTES);
        var files = new Dictionary<string, string>
        {
            ["game.exe"] = "new",
            ["mods/first.bin"] = "first",
            ["mods/second.bin"] = "second",
            ["mods/third.bin"] = "third",
            ["new.bin"] = "added"
        };
        if (earlierSibling)
            files["first.bin"] = "sibling";
        foreach ((string path, string contents) in files)
        {
            Put(fs, fixture.SourceRoot, path, Encoding.UTF8.GetBytes(contents));
        }
        var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, fixture.SourceRoot,
            fs.Path.Combine(root, "owned-work"), fixture.Current, Manifest("publication", files), fixture.Stock,
            fixture.Archive, existingUnownedDirectories: new[] { "mods" }, useChangedFileStaging: true,
            useMovedFileUndo: true, useOwnedSourceStaging: true);
        return (fs, plan, root);
    }

    /// <summary>Sharing a probe keeps per-file descriptor checks, including a protected source in the same directory.</summary>
    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_SharesOnlyDirectoryInheritanceAndChecksEachCandidateOnceAtRename()
    {
        var (fs, plan, root) = WindowsPublicationFixture();
        try
        {
            var protectedFile = new FileInfo(fs.Path.Combine(plan.SourceRoot, "mods", "second.bin"));
            FileSecurity access = FileSystemAclExtensions.GetAccessControl(protectedFile);
            access.SetAccessRuleProtection(true, true);
            FileSystemAclExtensions.SetAccessControl(protectedFile, access);
            int probes = 0;
            int copies = 0;
            int stageValidations = 0;
            bool atRename = false;
            string staged = fs.Path.Combine(plan.TransactionRoot, "target", "00000003");
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (after && name.EndsWith(":inherit", StringComparison.Ordinal))
                    probes++;
                if (after && name.StartsWith("windows-candidate-", StringComparison.Ordinal) &&
                    name.EndsWith(":write", StringComparison.Ordinal))
                    copies++;
                if (name == "install-3:publish")
                    atRename = !after;
            }, validateFileStreams: path =>
            {
                if (atRename && path == staged)
                    stageValidations++;
            });

            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            AssertGeneration(fs, plan, true);
            byte[] expected = WindowsDescriptor(fs.Path.Combine(plan.InstallRoot, "mods", "user.bin"));
            Assert.That(WindowsDescriptor(fs.Path.Combine(plan.InstallRoot, "mods", "second.bin")), Is.EqualTo(expected));
            TestContext.Out.WriteLine($"Inheritance probes {probes}, sibling copies {copies}, staged path checks at rename {stageValidations}");
            Assert.That(probes, Is.EqualTo(2));
            Assert.That(copies, Is.EqualTo(1));
            Assert.That(stageValidations, Is.EqualTo(1));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>A new file follows the live inheritance of an existing mod directory after an ACL change.</summary>
    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_RechecksParentWhenPublishingTheNextFile()
    {
        var (fs, plan, root) = WindowsPublicationFixture();
        try
        {
            string mods = fs.Path.Combine(plan.InstallRoot, "mods");
            byte[] previous = WindowsDescriptor(fs.Path.Combine(mods, "user.bin"));
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (after || name != "install-2:publish")
                    return;
                var directory = new DirectoryInfo(mods);
                DirectorySecurity access = FileSystemAclExtensions.GetAccessControl(directory);
                access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
                    FileSystemRights.Delete, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
                FileSystemAclExtensions.SetAccessControl(directory, access);
            });

            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            AssertGeneration(fs, plan, true);
            Put(fs, mods, "witness.bin", USER_BYTES);
            byte[] expected = WindowsDescriptor(fs.Path.Combine(mods, "witness.bin"));
            Assert.That(expected, Is.Not.EqualTo(previous));
            Assert.That(WindowsDescriptor(fs.Path.Combine(mods, "second.bin")), Is.EqualTo(expected));
            Assert.That(WindowsDescriptor(fs.Path.Combine(mods, "third.bin")), Is.EqualTo(expected));
            Assert.That(WindowsDescriptor(fs.Path.Combine(plan.InstallRoot, "new.bin")), Is.EqualTo(previous));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Write access without directory READ_CONTROL falls back to fresh sibling probes.</summary>
    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_ProbesEachFileWhenTheParentDescriptorIsUnreadable()
    {
        var (fs, plan, root) = WindowsPublicationFixture();
        try
        {
            var directory = new DirectoryInfo(fs.Path.Combine(plan.InstallRoot, "mods"));
            DirectorySecurity access = FileSystemAclExtensions.GetAccessControl(directory);
            // OWNER RIGHTS overrides the owner's implicit read permission on this fixture directory only.
            access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-3-4"),
                FileSystemRights.ReadPermissions, AccessControlType.Deny));
            access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadPermissions, AccessControlType.Deny));
            FileSystemAclExtensions.SetAccessControl(directory, access);
            Assert.Throws<UnauthorizedAccessException>(() => WindowsParentDescriptor(directory.FullName));
            int probes = 0;
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (after && name.EndsWith(":inherit", StringComparison.Ordinal))
                    probes++;
            });
            Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            AssertGeneration(fs, plan, true);
            Assert.That(probes, Is.EqualTo(4));
            Assert.That(WindowsDescriptor(fs.Path.Combine(directory.FullName, "third.bin")),
                Is.EqualTo(WindowsDescriptor(fs.Path.Combine(directory.FullName, "user.bin"))));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Publication refuses new conflicts at the rename boundary even when a previous probe is available.</summary>
    /// <param name="kind">The unexpected file, named stream or conflicting ownership version.</param>
    [TestCase("destination")]
    [TestCase("stream")]
    [TestCase("authority")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_RefusesLateConflictWithoutTouchingModFiles(string kind)
    {
        var (fs, plan, root) = WindowsPublicationFixture();
        try
        {
            string active = fs.Path.Combine(plan.InstallRoot, "mods", "second.bin");
            string conflict = kind switch
            {
                "stream" => fs.Path.Combine(plan.TransactionRoot, "target", "00000002") + ":user",
                "authority" => fs.Path.Combine(plan.TransactionRoot, "windows-publication-v1"),
                _ => active
            };
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (!after && name == "install-2:publish")
                    fs.File.WriteAllBytes(conflict, USER_BYTES);
            });
            Assert.Throws<InvalidDataException>(() => engine.Apply(plan));
            Assert.That(fs.File.ReadAllBytes(conflict), Is.EqualTo(USER_BYTES));
            Assert.That(fs.File.Exists(active), Is.EqualTo(kind == "destination"));
            AssertPreserved(fs, plan);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    private static async Task<InstallTransactionPlan> WindowsArchivePlanAsync(RealFileSystem fs,
        InstallTransactionPlan fixture, string root, bool movedUndo, bool matchingInheritance = false)
    {
        var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue);
        await archive.CreateAsync(fixture.SourceRoot, fixture.Archive.Path, fixture.Target);
        string empty = fs.Path.Combine(root, "empty");
        fs.Directory.CreateDirectory(empty);
        var pin = await archive.VerifyAndPinAsync(fixture.Archive.Path, fixture.Target);
        string work = matchingInheritance ? fs.Path.Combine(root, "owned-work") : fixture.TransactionRoot;
        return new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, empty, work,
            fixture.Current, fixture.Target, fixture.Target, pin,
            useChangedFileStaging: true, useStockArchiveSource: true, useMovedFileUndo: movedUndo);
    }

    private static async Task<(InstallTransactionPlan Plan, string Active, string Staged, string Candidate)>
        InterruptWindowsArchiveAsync(RealFileSystem fs, InstallTransactionPlan fixture, string root,
            string boundary, bool afterOperation = true, bool movedUndo = true)
    {
        var plan = await WindowsArchivePlanAsync(fs, fixture, root, movedUndo);
        var applying = Engine(fs, (name, after) =>
        {
            if (after == afterOperation && name == boundary)
                throw new IOException(name);
        });
        Assert.That(Assert.Throws<IOException>(() => applying.Apply(plan))!.Message, Is.EqualTo(boundary));
        return (plan, fs.Path.Combine(plan.InstallRoot, "new.bin"), fs.Path.Combine(plan.TransactionRoot, "target", "00000001"),
            fs.Path.Combine(plan.InstallRoot, $".redux-transaction-{plan.TransactionId:N}-00000001.tmp"));
    }

    private static void AssertArchiveRollbackBlocked(RealFileSystem fs, InstallTransactionPlan plan)
    {
        using var scope = Assert.EnterMultipleScope();
        Assert.That(() => Engine(fs).Recover(plan), Throws.TypeOf<InvalidDataException>());
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "rollback-additions")), Is.False);
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.TransactionRoot, "recovery")), Is.False);
        Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, ".redux-transaction.active")), Is.True);
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo("new"));
        Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.TransactionRoot, "undo", "00000000")), Is.EqualTo("old"));
    }

    private static void RetireWindowsArchiveRollback(RealFileSystem fs, InstallTransactionPlan plan)
    {
        var empty = new StockBaselineManifest(plan.Target.BaselineIdentity, plan.Target.Provenance, []);
        Engine(fs).RetireTerminalPayloads(plan, InstallTransactionResult.RolledBack, empty, new string('A', 64));
        Assert.That(fs.Directory.Exists(fs.Path.Combine(plan.TransactionRoot, "target")), Is.False);
        Assert.That(fs.Directory.Exists(fs.Path.Combine(plan.TransactionRoot, "rollback")), Is.False);
        Assert.That(Digest(fs.File.ReadAllBytes(plan.Archive.Path)), Is.EqualTo(plan.Archive.Sha256));
    }

    /// <summary>Independent readers can extract different files while one write is blocked or cancelled.</summary>
    /// <param name="interrupt">Optional cancellation during extraction or failure during undo staging.</param>
    /// <returns>The archive restore test.</returns>
    [TestCase(null)]
    [TestCase("extract")]
    [TestCase("undo")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublication_LargeArchiveStagesIndependentEntriesAsync(string? interrupt)
    {
        var (fs, fixture, root, expected) = WindowsSecurityFixture(protectedOriginal: true);
        try
        {
            var current = Manifest("current", new Dictionary<string, string> { ["game.exe"] = "old", ["other.exe"] = "previous" });
            Put(fs, fixture.InstallRoot, "other.exe", "previous"u8.ToArray());
            string other = fs.Path.Combine(fixture.InstallRoot, "other.exe");
            byte[] otherSecurity = WindowsDescriptor(other);
            Put(fs, fixture.InstallRoot, USER, USER_BYTES);
            Put(fs, fixture.SourceRoot, USER, USER_BYTES);
            Put(fs, fixture.SourceRoot, "other.exe", "update"u8.ToArray());
            var files = fixture.Target.Files.ToList();
            files.Add(new StockBaselineFile(USER, USER_BYTES.Length, Digest(USER_BYTES)));
            files.Add(new StockBaselineFile("other.exe", 6, Digest("update"u8.ToArray())));
            // Additions sort before both replacements. The retained file between them has no target slot.
            for (int index = 0; index < 4; index++)
            {
                var bytes = new byte[(index % 2 == 0 ? 31 : 33) * 1024 * 1024];
                string path = $"asset-{index}.bin";
                bytes[0] = (byte)index;
                Put(fs, fixture.SourceRoot, path, bytes);
                files.Add(new StockBaselineFile(path, bytes.Length, Digest(bytes)));
            }
            var stock = new StockBaselineManifest("large", "archive fixture", files);
            var archive = new StockArchive(fs, new ZipFileService(fs), availableSpace: _ => long.MaxValue, compressEntries: true);
            await archive.CreateAsync(fixture.SourceRoot, fixture.Archive.Path, stock);
            var pin = await archive.VerifyAndPinAsync(fixture.Archive.Path, stock);
            string empty = fs.Path.Combine(root, "empty");
            fs.Directory.CreateDirectory(empty);
            var plan = new InstallTransactionPlan(fixture.TransactionId, fixture.InstallRoot, empty,
                fs.Path.Combine(root, "owned-work"), current, stock, stock, pin,
                retainedUnownedFiles: [USER], existingUnownedDirectories: ["mods"],
                useChangedFileStaging: true, useStockArchiveSource: true, useMovedFileUndo: true);
            using var second = new ManualResetEventSlim();
            using var cancellation = new CancellationTokenSource();
            int started = 0;
            var engine = Engine(fs, (name, after) =>
            {
                if (interrupt == "undo" && after && name == "undo-1:write")
                    throw new IOException("interrupted undo");
                if (after || !name.StartsWith("stage-", StringComparison.Ordinal) || !name.EndsWith(":write", StringComparison.Ordinal))
                    return;
                switch (Interlocked.Increment(ref started))
                {
                    case 1:
                        if (!second.Wait(TimeSpan.FromSeconds(10)))
                            throw new TimeoutException("No other archive entry could progress during a blocked write.");
                        break;
                    case 2:
                        if (interrupt == "extract")
                            cancellation.Cancel();
                        second.Set();
                        break;
                }
            });
            if (interrupt == "extract")
            {
                var failure = Assert.Throws<OperationCanceledException>(() => engine.Apply(plan, cancellation.Token))!;
                Assert.That(failure.Data["TransactionRecoveryFailure"], Is.Null);
                Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, ".redux-transaction.active")), Is.False);
            }
            else if (interrupt == "undo")
            {
                Assert.That(Assert.Throws<IOException>(() => engine.Apply(plan))!.Message, Is.EqualTo("interrupted undo"));
                Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            }
            else
            {
                Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
            }
            foreach (var file in (interrupt is null ? stock : plan.Current).Files)
                Assert.That(Digest(fs.File.ReadAllBytes(fs.Path.Combine(plan.InstallRoot, file.Path))), Is.EqualTo(file.Sha256));
            Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "asset-0.bin")), Is.EqualTo(interrupt is null));
            Assert.That(fs.File.ReadAllBytes(fs.Path.Combine(plan.InstallRoot, USER.Replace('/', '\\'))), Is.EqualTo(USER_BYTES));
            Assert.That(WindowsDescriptor(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo(expected));
            Assert.That(WindowsDescriptor(other), Is.EqualTo(otherSecurity));
            Assert.That(Digest(fs.File.ReadAllBytes(plan.Archive.Path)), Is.EqualTo(pin.Sha256));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Use the extracted file itself only when it already has the destination permissions.</summary>
    /// <param name="matchingInheritance">Whether the extraction directory inherits the game's permissions.</param>
    /// <param name="interruption">Optional publication boundary at which to restart.</param>
    /// <returns>The archive restore test.</returns>
    [TestCase(false, null)]
    [TestCase(true, null)]
    [TestCase(true, "windows-candidate-1:inherit")]
    [TestCase(true, "install-1:publish")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublication_ArchiveMovesExtractedFileWithMatchingPermissions(bool matchingInheritance, string? interruption)
    {
        var (fs, fixture, root, expected) = WindowsSecurityFixture();
        try
        {
            var plan = await WindowsArchivePlanAsync(fs, fixture, root, true, matchingInheritance);
            bool copied = false;
            var engine = Engine(fs, (name, after) =>
            {
                copied |= name == "windows-candidate-1:write";
                if (after && name == interruption)
                    throw new IOException(name);
            });
            string active = fs.Path.Combine(plan.InstallRoot, "new.bin");
            if (interruption is null)
            {
                Assert.That(engine.Apply(plan), Is.EqualTo(InstallTransactionResult.Committed));
                Assert.That(fs.File.ReadAllText(active), Is.EqualTo("added"));
                Assert.That(WindowsDescriptor(active), Is.EqualTo(expected));
            }
            else
            {
                Assert.That(Assert.Throws<IOException>(() => engine.Apply(plan))!.Message, Is.EqualTo(interruption));
                Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
                Assert.That(fs.File.Exists(active), Is.False);
                Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo("old"));
                RetireWindowsArchiveRollback(fs, plan);
            }
            Assert.That(copied, Is.EqualTo(!matchingInheritance));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>The storefront can restore identical stock bytes while the launcher is stopped before publication.</summary>
    /// <param name="movedUndo">True for archive plan version four, false for version three.</param>
    /// <returns>The archive creation and recovery test.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublication_ArchivePreservesIdenticalArrivalBeforeFirstRollbackAsync(bool movedUndo)
    {
        var (fs, fixture, root, _) = WindowsSecurityFixture();
        try
        {
            var (plan, active, staged, candidate) = await InterruptWindowsArchiveAsync(fs, fixture, root,
                "install-1:publish", afterOperation: false, movedUndo: movedUndo);
            Assert.That(fs.File.Exists(candidate), Is.False);
            Assert.That(fs.File.Exists(active), Is.False);
            Assert.That(fs.File.ReadAllText(staged), Is.EqualTo("added"));
            fs.File.WriteAllText(active, "added");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                AssertArchiveRollbackBlocked(fs, plan);
                Assert.That(fs.File.ReadAllText(active), Is.EqualTo("added"));
                Assert.That(fs.File.ReadAllText(staged), Is.EqualTo("added"));
            }
            fs.File.Delete(active);
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo("old"));
            RetireWindowsArchiveRollback(fs, plan);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Older archive restores published the verified sibling before removing the private copy.</summary>
    /// <param name="damagedStage">True to interrupt recovery with a truncated historical copy.</param>
    /// <returns>The archive creation and recovery test.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublication_ArchiveOldJournalRecoversPublishedCopyBesideStageAsync(bool damagedStage)
    {
        var (fs, fixture, root, _) = WindowsSecurityFixture();
        try
        {
            var (plan, active, staged, candidate) = await InterruptWindowsArchiveAsync(fs, fixture, root,
                "windows-candidate-1:flush");
            // Reproduce the v1 install journal and the native rename that left both verified copies.
            fs.File.WriteAllBytes(fs.Path.Combine(plan.TransactionRoot, "journal"),
                [.. Record(plan, "preparing"), .. Record(plan, "prepared"), .. Record(plan, "mutating")]);
            StockArchive.PublishFile(fs, candidate, active, false);
            Assert.That(fs.File.ReadAllText(active), Is.EqualTo("added"));
            Assert.That(fs.File.ReadAllText(staged), Is.EqualTo("added"));
            if (damagedStage)
            {
                fs.File.WriteAllText(staged, "ad");
                AssertArchiveRollbackBlocked(fs, plan);
                Assert.That(fs.File.ReadAllText(active), Is.EqualTo("added"));
                Assert.That(fs.File.ReadAllText(staged), Is.EqualTo("ad"));
                fs.File.WriteAllText(staged, "added");
            }
            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(fs.File.Exists(active), Is.False);
            Assert.That(fs.File.ReadAllText(staged), Is.EqualTo("added"));
            Assert.That(fs.File.ReadAllText(fs.Path.Combine(plan.InstallRoot, "game.exe")), Is.EqualTo("old"));
            RetireWindowsArchiveRollback(fs, plan);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Contradictory archive evidence must stop recovery before it changes the active generation.</summary>
    /// <param name="conflict">The ownership or file conflict left for the next launcher.</param>
    /// <returns>The archive creation and recovery test.</returns>
    [TestCase("missing-authority")]
    [TestCase("partial-authority")]
    [TestCase("v1-authority")]
    [TestCase("mixed-journal")]
    [TestCase("partial-sibling")]
    [TestCase("sibling-and-active")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublication_ArchiveRefusesConflictingEvidenceAsync(string conflict)
    {
        var (fs, fixture, root, _) = WindowsSecurityFixture();
        try
        {
            bool sibling = conflict is "partial-sibling" or "sibling-and-active";
            string boundary = sibling ? "install-1:release-stage" : "install-1:publish";
            var (plan, active, staged, candidate) = await InterruptWindowsArchiveAsync(fs, fixture, root, boundary);
            string marker = fs.Path.Combine(plan.TransactionRoot, "windows-publication-v2");
            string journal = fs.Path.Combine(plan.TransactionRoot, "journal");
            Assert.That(fs.File.Exists(staged), Is.False);
            Assert.That(fs.File.Exists(active), Is.EqualTo(!sibling));
            Assert.That(fs.File.Exists(candidate), Is.EqualTo(sibling));
            switch (conflict)
            {
                case "missing-authority":
                    fs.File.Delete(marker);
                    break;
                case "partial-authority":
                    fs.File.WriteAllBytes(marker, fs.File.ReadAllBytes(marker)[..^1]);
                    break;
                case "v1-authority":
                    fs.File.Delete(marker);
                    fs.File.WriteAllText(fs.Path.Combine(plan.TransactionRoot, "windows-publication-v1"),
                        $"windows-publication-v1\n{plan.GetDigest()}\n", new UTF8Encoding(false));
                    break;
                case "mixed-journal":
                    byte[] old = Record(plan, "mutating");
                    fs.File.WriteAllBytes(journal, [.. fs.File.ReadAllBytes(journal)[..^old.Length], .. old]);
                    break;
                case "partial-sibling":
                    fs.File.WriteAllText(candidate, "ad");
                    break;
                case "sibling-and-active":
                    fs.File.WriteAllText(active, "added");
                    break;
            }
            AssertArchiveRollbackBlocked(fs, plan);
            if (sibling)
                Assert.That(fs.File.ReadAllText(candidate), Is.EqualTo(conflict == "partial-sibling" ? "ad" : "added"));
            if (conflict != "partial-sibling")
                Assert.That(fs.File.ReadAllText(active), Is.EqualTo("added"));
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Archive rollback distinguishes a published copy from an identical arrival after candidate cleanup.</summary>
    /// <param name="interruption">The publication boundary at which the launcher stops.</param>
    /// <returns>The archive creation and recovery test.</returns>
    [TestCase("windows-candidate-1:write")]
    [TestCase("install-1:release-stage")]
    [TestCase("install-1:publish")]
    [TestCase("rollback-add:new.bin")]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublication_ArchiveRollbackDistinguishesLateArrivalsFromPublishedCopiesAsync(string interruption)
    {
        var (fs, fixture, root, _) = WindowsSecurityFixture();
        try
        {
            bool stopAfterRollback = interruption == "rollback-add:new.bin";
            var (plan, active, staged, candidate) = await InterruptWindowsArchiveAsync(fs, fixture, root,
                stopAfterRollback ? "install-1:publish" : interruption);
            string undo = fs.Path.Combine(plan.TransactionRoot, "undo", "00000000");
            string game = fs.Path.Combine(plan.InstallRoot, "game.exe");
            string marker = fs.Path.Combine(plan.InstallRoot, ".redux-transaction.active");
            byte[] added = Encoding.UTF8.GetBytes("added");
            const string CLEANUP = "cleanup-windows-publication-1";
            void Interrupt(string name, bool after)
            {
                if (after && (name == interruption || name == CLEANUP))
                    throw new IOException(name);
            }

            Assert.That(fs.File.Exists(staged), Is.EqualTo(interruption == "windows-candidate-1:write"));
            if (stopAfterRollback)
            {
                Assert.That(Assert.Throws<IOException>(() => Engine(fs, Interrupt).Recover(plan))!.Message, Is.EqualTo(interruption));
                Assert.That(fs.File.Exists(active), Is.False);
                Assert.That(fs.File.ReadAllBytes(staged), Is.EqualTo(added));
                fs.File.WriteAllBytes(active, added);
                Assert.Throws<InvalidDataException>(() => Engine(fs).Recover(plan));
                Assert.That(fs.File.ReadAllBytes(active), Is.EqualTo(added));
                fs.File.Delete(active);
            }
            else if (interruption is "windows-candidate-1:write" or "install-1:release-stage")
            {
                Assert.That(fs.File.Exists(candidate), Is.True);
                Assert.That(Assert.Throws<IOException>(() => Engine(fs, Interrupt).Recover(plan))!.Message, Is.EqualTo(CLEANUP));
                Assert.That(fs.File.Exists(candidate), Is.False);
                Assert.That(fs.File.Exists(active), Is.False);
                Assert.That(fs.File.ReadAllBytes(staged), Is.EqualTo(added));
                Assert.That(fs.File.ReadAllText(game), Is.EqualTo("new"));
                fs.File.WriteAllBytes(active, added);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(() => Engine(fs).Recover(plan), Throws.TypeOf<InvalidDataException>());
                        Assert.That(fs.File.Exists(active), Is.True);
                        Assert.That(fs.File.Exists(marker), Is.True);
                        Assert.That(fs.File.ReadAllText(game), Is.EqualTo("new"));
                    }
                    Assert.That(fs.File.ReadAllBytes(active), Is.EqualTo(added));
                    Assert.That(fs.File.ReadAllText(marker), Is.EqualTo(plan.GetDigest()));
                    Assert.That(fs.File.ReadAllBytes(staged), Is.EqualTo(added));
                    Assert.That(fs.File.ReadAllText(undo), Is.EqualTo("old"));
                }
                fs.File.Delete(active);
            }
            else
            {
                Assert.That(fs.File.ReadAllBytes(active), Is.EqualTo(added));
            }

            Assert.That(Engine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(fs.File.Exists(active), Is.False);
            Assert.That(fs.File.Exists(marker), Is.False);
            Assert.That(fs.File.ReadAllText(game), Is.EqualTo("old"));
            Assert.That(fs.File.ReadAllBytes(staged), Is.EqualTo(added));
            RetireWindowsArchiveRollback(fs, plan);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>An earlier sibling's directory listing cannot authorize replacing a case alias.</summary>
    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_RechecksTheExactNameBeforeReplacement()
    {
        // The first new file reads the install directory before the replacement starts.
        var (fs, plan, root) = WindowsPublicationFixture(earlierSibling: true);
        try
        {
            string active = fs.Path.Combine(plan.InstallRoot, "game.exe");
            string alias = fs.Path.Combine(plan.InstallRoot, "GAME.exe");
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (after || name != "install-1:publish")
                    return;
                fs.File.Move(active, active + ".tmp");
                fs.File.Move(active + ".tmp", alias);
            });
            Assert.Throws<InvalidDataException>(() => engine.Apply(plan));
            Assert.That(fs.File.ReadAllText(alias), Is.EqualTo("old"));
            AssertPreserved(fs, plan);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }

    /// <summary>Publication retains its validated ownership marker and releases it before recovery.</summary>
    [Test]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public void WindowsPublication_PinsAuthorityUntilInterruptionAndRecoversPublishedFiles()
    {
        var (fs, plan, root) = WindowsPublicationFixture();
        try
        {
            string marker = fs.Path.Combine(plan.TransactionRoot, "windows-publication-v2");
            var engine = new InstallTransactionEngine(fs, operationBoundary: (name, after) =>
            {
                if (name != "install-2:publish" || !after)
                    return;
                Assert.Throws<IOException>(() =>
                {
                    using var writer = fs.File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                });
                throw new IOException("Interrupted during publication.");
            });
            Assert.That(() => engine.Apply(plan), Throws.TypeOf<IOException>().With.Message.EqualTo("Interrupted during publication."));
            using (fs.File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                Assert.That(fs.File.Exists(fs.Path.Combine(plan.InstallRoot, "mods", "second.bin")), Is.True);
            }
            Assert.That(new InstallTransactionEngine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            Assert.That(new InstallTransactionEngine(fs).Recover(plan), Is.EqualTo(InstallTransactionResult.RolledBack));
            AssertGeneration(fs, plan, false);
        }
        finally
        {
            Assert.That(root, Does.StartWith(LongWindowsPath(fs.Path.GetTempPath())));
            fs.Directory.Delete(root, true);
        }
    }
}
