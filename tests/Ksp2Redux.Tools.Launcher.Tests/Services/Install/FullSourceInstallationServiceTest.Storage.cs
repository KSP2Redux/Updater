using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.Json;
using Ksp2Redux.Tools.Cli.Commands;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Install;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Moq;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public partial class FullSourceInstallationServiceTest
{
    private static JsonObject Decode(byte[] bytes) => JsonNode.Parse(Convert.FromBase64String(
        JsonNode.Parse(bytes)!["Payload"]!.GetValue<string>()))!.AsObject();

    private static string LastWork(Fixture fixture)
    {
        JsonObject head = Decode(fixture.Fs.File.ReadAllBytes(fixture.Head));
        Guid id = head["LastTransaction"]!.GetValue<Guid>();
        return fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}", $"{id:N}-work");
    }

    private static async Task<Fixture> BeforeRetirement()
    {
        Fixture fixture = Create();
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service((name, after) =>
        {
            if (name == "retirement-authority:open" && !after)
                throw new IOException("Published generation retained before retirement.");
        })));
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)!.Release, Is.EqualTo(fixture.Target2.Identity));
        return fixture;
    }

    private static async Task<Fixture> InterruptBackupRemoval(Fixture? existing = null)
    {
        Fixture fixture = existing ?? Create();
        await Apply(fixture);
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockBackupChoiceMade = true;
        var service = fixture.Service((name, after) =>
        {
            if (name == "catalog-ownership:publish" && after)
                throw new IOException("Interrupted before removing the previous recovery ZIP.");
        });
        await Assert.ThrowsAsync<IOException>(() => Apply(fixture, service, fixture.Target3, initial: false));
        Assert.That(Decode(fixture.Fs.File.ReadAllBytes(fixture.Head))["BackupToRemove"], Is.Not.Null);
        return fixture;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WithoutAnExplicitChoiceAnUnattendedInstallKeepsItsExistingBackup(bool repair)
    {
        var fixture = Create();
        await Apply(fixture);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        fixture.Entry.KeepStockBackup = false;
        fixture.Entry.StockBackupChoiceMade = false;

        await Apply(fixture, target: repair ? fixture.Target2 : fixture.Target3, initial: false, repair: repair);

        Preserved(fixture, archive);
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)!.ArchiveFailure, Is.Null);
        Assert.That(Decode(fixture.Fs.File.ReadAllBytes(fixture.Head))["Archive"], Is.Not.Null);
    }

    [Test]
    public async Task ExistingBackupChoice_InterruptedOptOutMustBeConfirmedAgainAfterRollback()
    {
        var fixture = Create();
        await Apply(fixture);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        fixture.Entry.KeepStockBackup = false;
        int requests = 0;
        Task Update(FullSourceInstallationService service) => service.ApplyWithMessagesAsync(fixture.Entry.Id,
            fixture.Target3, null, false, _ => { }, CancellationToken.None, fixture.Install, confirmExistingBackup: size =>
            {
                requests++;
                Assert.That(size, Is.EqualTo(archive.LongLength));
                return Task.FromResult<bool?>(false);
            });

        await Assert.ThrowsAsync<IOException>(() => Update(fixture.Service((name, after) =>
        {
            if (name == "operation-ready:publish" && after)
                throw new IOException("Interrupted before changing the installed game.");
        })));
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)!.Release, Is.EqualTo(fixture.Target2.Identity));
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
        Preserved(fixture, archive);
        await Update(fixture.Service());
        Assert.That(requests, Is.EqualTo(2));
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.True);
    }

    [Test]
    public async Task AnOlderPendingRemovalDoesNotDiscardAnUnconfirmedBackupAtStartup()
    {
        var fixture = await InterruptBackupRemoval();
        var archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        fixture.Entry.StockBackupChoiceMade = false;
        fixture.Service().EnsureReady(fixture.Install);
        var head = Decode(fixture.Fs.File.ReadAllBytes(fixture.Head));
        Assert.That(head["BackupToRemove"], Is.Null);
        Assert.That(head["Archive"], Is.Not.Null);
        Preserved(fixture, archive);
        var restarted = fixture.Service();
        Assert.That(restarted.Reconcile(fixture.Entry.Id)!.Release, Is.EqualTo(fixture.Target3.Identity));
        Assert.That(fixture.Entry.StockBackupChoiceMade, Is.False);
    }

    [Test]
    public async Task CurrentAndShowReadBothProfilesWithoutFinishingAnInterruptedBackupRemoval()
    {
        if (OperatingSystem.IsMacOS() && !StockArchive.IsNativeUnixHost)
            Assert.Ignore("The host cannot read native installation catalogs.");
        var fixture = NativeFixture() with { Os = new OperatingSystemService() };
        var fs = fixture.Fs;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(At(fs, fixture.Install, RETAINED), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var stock = FullSourceInstallationService.ObserveLinuxStockPermissions(fs,
                new InstallTransactionEngine(fs, fixture.Space.GetAvailableFreeSpace), fixture.Stock.Stock, fixture.Stock.SourceRoot, CancellationToken.None);
            fixture = fixture with { Stock = fixture.Stock with { Stock = stock, CurrentOwned = stock } };
            fixture.Preparation.Setup(s => s.VerifyStockAsync(fixture.Stock, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        }
        await InterruptBackupRemoval(fixture);
        var config = fixture.Configuration.Config;
        string game = fs.Path.Combine(fixture.Root, "selected");
        var selected = new Ksp2InstallEntry { Name = "Selected", ExePath = At(fs, game, Ksp2Install.KSP2_EXE_NAME) };
        Put(fs, game, Ksp2Install.KSP2_EXE_NAME, "selected game");
        string managed = At(fs, game, "KSP2_x64_Data/Managed");
        fs.Directory.CreateDirectory(managed);
        using (var module = TestHelpers.GenerateMockVersionID(("VERSION_TEXT", "0.2.2.0.32914"), ("DEBUG_INFO", "BUILD_INFO")).module)
            module.Write(At(fs, managed, "Assembly-CSharp.dll"));
        config.Ksp2Installs.Add(selected);
        config.ActiveKsp2InstallId = selected.Id;
        config.MaxConcurrentChunkDownloads = 0;
        string configPath = At(fs, fixture.Storage, "redux-launcher-config.json");
        byte[] original = JsonSerializer.SerializeToUtf8Bytes(config);
        fs.File.WriteAllBytes(configPath, original);
        byte[] head = fs.File.ReadAllBytes(fixture.Head);
        byte[] archive = fs.File.ReadAllBytes(fixture.Archive);

        // The project reference copies the CLI assembly alongside the test host's framework.
        string tests = typeof(FullSourceInstallationServiceTest).Assembly.Location;
        foreach (var (command, selector, entry, version) in new[]
        {
            ("current", "--install", selected, "0.2.2.0.32914"),
            ("current", "--install", fixture.Entry, fixture.Target3.Identity.Version),
            ("installs", "show", fixture.Entry, fixture.Target3.Identity.Version)
        })
        {
            var start = new ProcessStartInfo("dotnet")
            {
                ArgumentList =
                {
                    "exec", "--runtimeconfig", fs.Path.ChangeExtension(tests, ".runtimeconfig.json"),
                    "--depsfile", fs.Path.ChangeExtension(tests, ".deps.json"), typeof(CurrentCommand).Assembly.Location,
                    command, selector, entry.Name, "--json", "--no-update-check"
                },
                Environment = { ["KSP2REDUX_LAUNCHER_STORAGE"] = fixture.Storage },
                WorkingDirectory = fixture.Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            };
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            string result = await output;
            Assert.That(process.ExitCode, Is.Zero, result + await errors);
            Assert.That(JsonNode.Parse(result)!["version"]!.GetValue<string>(), Is.EqualTo(version));
            Assert.That(fs.File.Exists(fixture.Archive), Is.True);
            Assert.That(fs.File.ReadAllBytes(fixture.Archive), Is.EqualTo(archive));
            Assert.That(fs.File.ReadAllBytes(fixture.Head), Is.EqualTo(head));
            Assert.That(fs.File.ReadAllBytes(configPath), Is.EqualTo(original));
        }

        fixture.Service().EnsureReady(fixture.Install);
        Assert.That(fs.File.Exists(fixture.Archive), Is.False);
    }

    /// <summary>Recovery finishes the opted-out backup before cleanup pins the published generation.</summary>
    /// <param name="startup">Whether the cleanup queue is the first caller after restart.</param>
    /// <returns>The verification task.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task StorageLifecycle_InterruptedBackupRemovalFinishesBeforeRetirement(bool startup)
    {
        Fixture fixture = await InterruptBackupRemoval();
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        var restarted = fixture.Service(cleanup: queue);
        if (startup)
        {
            await restarted.QueueStartupPayloadRetirementAsync(Task.CompletedTask);
            await queue.DrainAsync();
        }
        else
        {
            restarted.EnsureReady(fixture.Install);
        }
        Assert.That(fixture.Fs.File.Exists(fixture.Archive), Is.False);
        Assert.That(restarted.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target3.Identity));
        Generation(fixture, await Apply(fixture, restarted, initial: false));
        await queue.DrainAsync();
        fixture.Entry.StockSourceFolder = fixture.Stock.SourceRoot;
        Generation(fixture, await restarted.UninstallToStockAsync(fixture.Entry.Id, _ => { }, CancellationToken.None, fixture.Install));
    }

    /// <summary>Neither startup cleanup nor readiness can discard a backup modified after the interruption.</summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_InterruptedBackupRemovalKeepsChangedArchive()
    {
        Fixture fixture = await InterruptBackupRemoval();
        fixture.Fs.File.WriteAllText(fixture.Archive, USER_BYTES);
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        var restarted = fixture.Service(cleanup: queue);
        await restarted.QueueStartupPayloadRetirementAsync(Task.CompletedTask);
        await queue.DrainAsync();
        Assert.Throws<InvalidDataException>(() => restarted.EnsureReady(fixture.Install));
        Assert.That(fixture.Fs.File.ReadAllText(fixture.Archive), Is.EqualTo(USER_BYTES));
        Assert.That(fixture.Fs.Directory.Exists(LastWork(fixture)[..^5] + "-source"), Is.True);
    }

    /// <summary>A preview could finish cleanup before clearing the obsolete archive pin in the live head.</summary>
    /// <param name="conflict">Whether any other published fact differs.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StorageLifecycle_PreviewBackupRemovalReceiptAcceptsOnlyRetiredPin(bool conflict)
    {
        Fixture fixture = await InterruptBackupRemoval();
        var preview = Decode(fixture.Fs.File.ReadAllBytes(fixture.Head));
        var restarted = fixture.Service();
        restarted.Reconcile(fixture.Entry.Id);
        await restarted.RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None);

        // Recreate the preview's receipt and matching engine inventory without changing the current catalog.
        if (conflict)
            preview["UnownedDirectories"] = new JsonArray("different");
        string authority = OperationFile(fixture, preview)[..^5] + "-retirement.json";
        Rewrite(fixture, authority, record => record["PublishedHead"] = Convert.ToBase64String(Json(preview)));
        string intent = At(fixture.Fs, LastWork(fixture), "payload-retirement.json");
        var inventory = JsonNode.Parse(fixture.Fs.File.ReadAllBytes(intent))!;
        inventory["AuthorizationSha256"] = Digest(Json(Decode(fixture.Fs.File.ReadAllBytes(authority))));
        fixture.Fs.File.WriteAllBytes(intent, Json(inventory));
        fixture.Fs.File.WriteAllBytes(At(fixture.Fs, LastWork(fixture), "payload-retirement.complete"),
            System.Text.Encoding.ASCII.GetBytes(Digest(Json(inventory))));

        if (conflict)
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(fixture, initial: false));
        else
            Generation(fixture, await Apply(fixture, initial: false));
        Preserved(fixture);
    }

    [Test]
    public async Task StorageLifecycle_CommittedCleanupSurvivesCancelAndAllowsLaunch()
    {
        Fixture fixture = Create();
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var continueCleanup = new ManualResetEventSlim();
        using var installCancellation = new CancellationTokenSource();
        var service = fixture.Service(engineFault: (step, after) =>
        {
            if (step != "retirement-delete-file" || after || !deleting.TrySetResult())
                return;
            if (!continueCleanup.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The test did not release cleanup.");
        }, cleanup: queue);
        try
        {
            var status = await service.ApplyAsync(fixture.Entry.Id, fixture.Target2, fixture.Stock, false,
                line =>
                {
                    if (line.StartsWith("The game generation was verified and saved.", StringComparison.Ordinal))
                        installCancellation.Cancel();
                }, installCancellation.Token);
            Assert.That(status.Release, Is.EqualTo(fixture.Target2.Identity));
            Assert.That(installCancellation.IsCancellationRequested, Is.True);
            await deleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(queue.Completion.IsCompleted, Is.False);
            using IDisposable? launch = service.AcquireLaunchLease(fixture.Install);
            Assert.That(launch, Is.Not.Null);
        }
        finally
        {
            continueCleanup.Set();
            await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(LastWork(fixture), "payload-retirement.complete")), Is.True);
        Preserved(fixture);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StorageLifecycle_LauncherStartupRetriesUnfinishedCommittedCleanup(bool tornCompletion)
    {
        Fixture fixture = await BeforeRetirement();
        if (tornCompletion)
        {
            var interrupted = fixture.Service(engineFault: (step, after) =>
            {
                if (step == "retirement-complete:write" && !after)
                    throw new IOException("Interrupted before the completion receipt could be written.");
            });
            await Assert.ThrowsAsync<IOException>(async () =>
                await interrupted.RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None));
            Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(LastWork(fixture), "payload-retirement.complete")), Is.True);
        }
        var queue = new InstallCleanupQueue(Mock.Of<ILogService>());
        var service = fixture.Service(cleanup: queue);
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task scheduled = service.QueueStartupPayloadRetirementAsync(startup.Task);
        Assert.That(scheduled.IsCompleted, Is.False);
        Assert.That(queue.Completion.IsCompleted, Is.True);
        Assert.That(service.GetPublishedIdentity(fixture.Entry.Id), Is.EqualTo(fixture.Target2.Identity));
        startup.SetResult();
        await scheduled.WaitAsync(TimeSpan.FromSeconds(10));
        await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(LastWork(fixture), "payload-retirement.complete")), Is.True);
        Preserved(fixture);
    }

    /// <summary>
    /// Completed installation stages release duplicate bytes while exact stock and user bytes survive later operations.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_CompletedPayloadsRetireAndFutureOperationsUseRetainedAuthority()
    {
        Fixture fixture = Create();
        Generation(fixture, await Apply(fixture));
        string work = LastWork(fixture);
        string source = work[..^5] + "-source";
        Assert.That(fixture.Fs.Directory.Exists(source), Is.False, "A committed source copy is disposable.");
        Assert.That(fixture.Fs.Directory.Exists(fixture.Fs.Path.Combine(work, "undo")), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(work, "plan.json")), Is.True);
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(work, "journal")), Is.True);
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(work, "payload-retirement.complete")), Is.True);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        Generation(fixture, await Apply(fixture, target: fixture.Target3, initial: false));
        Generation(fixture, await fixture.Service().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None));
        Preserved(fixture, archive);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));
    }

    /// <summary>
    /// Source staging omits unchanged and explicitly retained bytes before engine mutation.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_SourceStageContainsOnlyChangedInputs()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        bool observed = false;
        var service = fixture.Service((name, after) =>
        {
            if (name != "engine-apply" || after)
                return;
            JsonObject head = Decode(fixture.Fs.File.ReadAllBytes(fixture.Head));
            Guid id = head["Pending"]!.GetValue<Guid>();
            string source = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}", $"{id:N}-source");
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, source, RETAINED)), Is.False);
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, source, BUNDLE)), Is.False);
            Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, source, BOOT)), Is.False);
            observed = true;
        });
        await Apply(fixture, service, initial: false);
        Assert.That(observed, Is.True);
    }

    /// <summary>
    /// An interruption before the engine ever starts still permits verified source-stage retirement after reconciliation.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_UnstartedEngineRetiresOnlyItsProvenSourceStage()
    {
        Fixture fixture = Create();
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service((name, after) =>
        {
            if (name == "engine-apply" && !after)
                throw new IOException("Engine never invoked.");
        })));
        fixture.Service().Reconcile(fixture.Entry.Id);
        await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None);
        string work = LastWork(fixture);
        Assert.That(fixture.Fs.Directory.Exists(work[..^5] + "-source"), Is.False);
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(work, "journal")), Is.False,
            "Retirement must not invent an engine journal for an operation that never began.");
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(work, "payload-retirement.complete")), Is.True);
        Generation(fixture, await Apply(fixture));
    }

    /// <summary>
    /// Interrupted retirement metadata for absent engine storage resumes under its independently saved absence witness.
    /// </summary>
    /// <param name="boundary">The interrupted retirement boundary.</param>
    /// <param name="after">True for interruption after completion.</param>
    /// <returns>The verification task.</returns>
    [TestCase("retirement-unstarted:create", false)]
    [TestCase("retirement-unstarted:create", true)]
    [TestCase("retirement-unstarted:plan:open", false)]
    [TestCase("retirement-unstarted:plan:write", true)]
    [TestCase("retirement-unstarted:plan:flush", true)]
    public async Task StorageLifecycle_AbsentEngineStorageRetirementRestarts(string boundary, bool after)
    {
        Fixture fixture = Create();
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service((name, completed) =>
        {
            if (name == "engine-apply" && !completed)
                throw new IOException("Engine never invoked.");
        })));
        Assert.Throws<IOException>(() => fixture.Service(engineFault: (name, completed) =>
        {
            if (name == boundary && completed == after)
                throw new IOException("Independent absent-storage retirement interrupted.");
        }).Reconcile(fixture.Entry.Id));
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Generation(fixture, await Apply(fixture));
    }

    /// <summary>
    /// A legacy retain-all head changes policy durably before its terminal payloads can be retired.
    /// </summary>
    /// <param name="after">True for interruption after policy publication.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StorageLifecycle_LegacyPolicyTransitionRestartsBeforeDeleting(bool after)
    {
        Fixture fixture = await BeforeRetirement();
        JsonObject head = Decode(fixture.Fs.File.ReadAllBytes(fixture.Head));
        head["RetentionPolicy"] = "retain-all-v1";
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(head);
        JsonNode envelope = JsonNode.Parse(fixture.Fs.File.ReadAllBytes(fixture.Head))!;
        envelope["Payload"] = Convert.ToBase64String(payload);
        envelope["Sha256"] = Digest(payload);
        fixture.Fs.File.WriteAllBytes(fixture.Head, JsonSerializer.SerializeToUtf8Bytes(envelope));
        string source = LastWork(fixture)[..^5] + "-source";
        await Assert.ThrowsAsync<IOException>(async () => await fixture.Service((name, completed) =>
        {
            if (name == "catalog-retention:publish" && completed == after)
                throw new IOException("Policy transition interrupted.");
        }).RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None));
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, source, BUNDLE)), Is.True);
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Generation(fixture, await Apply(fixture, target: fixture.Target3, initial: false));
    }

    /// <summary>
    /// Torn retirement publications are completed only from exact prefixes of independently rebuilt intent.
    /// </summary>
    /// <param name="completion">True for the completion record, false for the unpublished intent candidate.</param>
    /// <param name="length">The retained prefix length.</param>
    /// <returns>The verification task.</returns>
    [TestCase(false, 0)]
    [TestCase(false, 17)]
    [TestCase(true, 0)]
    [TestCase(true, 17)]
    public async Task StorageLifecycle_TornRetirementRecordsResumeExactPrefixes(bool completion, int length)
    {
        Fixture fixture = Create();
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service(engineFault: (name, after) =>
        {
            if (completion ? name == "retirement-complete:write" && after : name == "retirement-intent:publish" && !after)
                throw new IOException("Retirement record publication interrupted.");
        })));
        string record = fixture.Fs.Path.Combine(LastWork(fixture), completion ? "payload-retirement.complete" : "payload-retirement.pending");
        byte[] original = fixture.Fs.File.ReadAllBytes(record);
        fixture.Fs.File.WriteAllBytes(record, original[..length]);
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Assert.That(fixture.Fs.Directory.Exists(LastWork(fixture)[..^5] + "-source"), Is.False);
    }

    /// <summary>
    /// Cancellation after one retired file preserves the committed result and finishes on a fresh retry.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_CancellationAfterDeletionKeepsCommittedAuthority()
    {
        Fixture fixture = await BeforeRetirement();
        using var cancellation = new CancellationTokenSource();
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "retirement-delete-file" && after)
                cancellation.Cancel();
        });
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await service.RetireCompletedPayloadsAsync(fixture.Entry.Id, cancellation.Token));
        Assert.That(fixture.Service().Reconcile(fixture.Entry.Id)!.Release, Is.EqualTo(fixture.Target2.Identity));
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Generation(fixture, await fixture.Service().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None));
    }

    [Test]
    public async Task StorageLifecycle_InlineInstallCompletesCleanupAfterCommitCancellation()
    {
        Fixture fixture = Create();
        using var cancellation = new CancellationTokenSource();
        var service = fixture.Service(engineFault: (name, after) =>
        {
            if (name == "retirement-delete-file" && after)
                cancellation.Cancel();
        });
        var status = await Apply(fixture, service, ct: cancellation.Token);
        Assert.That(status.Release, Is.EqualTo(fixture.Target2.Identity));
        Assert.That(cancellation.IsCancellationRequested, Is.True);
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(LastWork(fixture), "payload-retirement.complete")), Is.True);
    }

    private static IEnumerable<TestCaseData> RetirementBoundaries()
    {
        Fixture fixture = Create();
        var boundaries = new List<(string Name, bool After)>();
        Task.Run(() => Apply(fixture, fixture.Service((name, after) => boundaries.Add((name, after)),
            (name, after) => boundaries.Add(("engine:" + name, after))))).GetAwaiter().GetResult();
        var distinct = new HashSet<(string, bool)>();
        for (int index = 0; index < boundaries.Count; index++)
        {
            (string name, bool after) = boundaries[index];
            if (!name.Contains("retirement", StringComparison.Ordinal) || !distinct.Add((name, after)))
                continue;
            yield return new TestCaseData(index, name, after).SetName($"StorageLifecycle_Restart_{index}_{name}_{after}");
        }
    }

    /// <summary>
    /// Process loss at every distinct retirement publication or deletion edge preserves the head and retries idempotently.
    /// </summary>
    /// <param name="index">The combined operation-boundary index.</param>
    /// <param name="name">The interrupted boundary name.</param>
    /// <param name="after">True for interruption after the operation.</param>
    /// <returns>The verification task.</returns>
    [TestCaseSource(nameof(RetirementBoundaries))]
    public async Task StorageLifecycle_RestartCompletesWithoutResumingAnOldGeneration(int index, string name, bool after)
    {
        Fixture fixture = Create();
        int count = -1;
        void Fail(string _, bool __)
        {
            if (++count == index)
                throw new IOException($"Retirement interruption at {name} {after}.");
        }
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture,
            fixture.Service(Fail, (operation, completed) => Fail("engine:" + operation, completed))));
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        Generation(fixture, fixture.Service().Reconcile(fixture.Entry.Id)!);
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Assert.That(await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Is.True);
        Assert.That(fixture.Fs.Directory.Exists(LastWork(fixture)[..^5] + "-source"), Is.False);
        Generation(fixture, await Apply(fixture, target: fixture.Target3, initial: false));
        Preserved(fixture, archive);
    }

    /// <summary>
    /// Missing, foreign or changed stage entries and unhealthy backups prevent every payload deletion.
    /// </summary>
    /// <param name="conflict">The independently introduced conflict.</param>
    /// <returns>The verification task.</returns>
    [TestCase("unknown-source")]
    [TestCase("unknown-work")]
    [TestCase("changed-source")]
    [TestCase("missing-source")]
    [TestCase("changed-undo")]
    [TestCase("changed-archive")]
    [TestCase("missing-archive")]
    [TestCase("changed-head")]
    [TestCase("changed-plan")]
    [TestCase("changed-journal")]
    public async Task StorageLifecycle_ConflictsRetainAllPayloads(string conflict)
    {
        Fixture fixture = await BeforeRetirement();
        string work = LastWork(fixture);
        string source = work[..^5] + "-source";
        string undo = fixture.Fs.Directory.EnumerateFiles(fixture.Fs.Path.Combine(work, "undo")).First();
        switch (conflict)
        {
            case "unknown-source": Put(fixture.Fs, source, "unknown.txt", USER_BYTES); break;
            case "unknown-work": Put(fixture.Fs, work, "undo/foreign.txt", USER_BYTES); break;
            case "changed-source": Put(fixture.Fs, source, BUNDLE, "changed source"); break;
            case "missing-source":
                string missing = At(fixture.Fs, source, BUNDLE);
                Assert.That(fixture.Fs.File.Exists(missing), Is.True);
                fixture.Fs.File.Delete(missing);
                break;
            case "changed-undo": fixture.Fs.File.WriteAllText(undo, "changed undo"); break;
            case "changed-archive": fixture.Fs.File.WriteAllText(fixture.Archive, "changed archive"); break;
            case "missing-archive": fixture.Fs.File.Delete(fixture.Archive); break;
            case "changed-head": fixture.Fs.File.WriteAllText(fixture.Head, "changed head"); break;
            case "changed-plan": fixture.Fs.File.WriteAllText(fixture.Fs.Path.Combine(work, "plan.json"), "changed plan"); break;
            case "changed-journal": fixture.Fs.File.WriteAllText(fixture.Fs.Path.Combine(work, "journal"), "changed journal"); break;
        }
        Dictionary<string, string> payload = fixture.Fs.Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Concat(fixture.Fs.Directory.EnumerateFiles(fixture.Fs.Path.Combine(work, "undo")))
            .ToDictionary(path => path, path => Digest(fixture.Fs.File.ReadAllBytes(path)));
        Assert.That(async () => await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None),
            Throws.Exception);
        foreach ((string path, string hash) in payload)
        {
            Assert.That(Digest(fixture.Fs.File.ReadAllBytes(path)), Is.EqualTo(hash), path);
        }
        Preserved(fixture);
    }

    /// <summary>
    /// Unexplained fixed-name metadata is rejected before any otherwise disposable file can be deleted.
    /// </summary>
    /// <param name="conflict">The unexplained retirement or recovery entry.</param>
    /// <returns>The verification task.</returns>
    [TestCase("empty-recovery")]
    [TestCase("foreign-retirement-candidate")]
    public async Task StorageLifecycle_UnrecognizedRetirementMetadataPreventsDeletion(string conflict)
    {
        Fixture fixture;
        if (conflict == "empty-recovery")
        {
            fixture = await BeforeRetirement();
        }
        else
        {
            fixture = Create();
            await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service(engineFault: (name, after) =>
            {
                if (name == "retirement-delete-file" && !after)
                    throw new IOException("Inventory published before the first deletion.");
            })));
        }
        string work = LastWork(fixture);
        Put(fixture.Fs, work, conflict == "empty-recovery" ? "recovery" : "payload-retirement.pending",
            conflict == "empty-recovery" ? "" : USER_BYTES);
        Assert.That(async () => await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Throws.Exception);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, work[..^5] + "-source", BUNDLE)), Is.True,
            "Foreign metadata must be rejected before deleting even exact disposable payloads.");
    }

    /// <summary>
    /// Active authority, coordinator exclusion and a running intended game prevent retirement.
    /// </summary>
    /// <param name="conflict">The active owner or transaction signal.</param>
    /// <returns>The verification task.</returns>
    [TestCase("pending")]
    [TestCase("active")]
    [TestCase("lease")]
    [TestCase("game")]
    public async Task StorageLifecycle_ActiveOwnersBlockRetirement(string conflict)
    {
        Fixture fixture = await BeforeRetirement();
        string source = LastWork(fixture)[..^5] + "-source";
        using IDisposable? lease = conflict == "lease" ? fixture.Service().AcquireLaunchLease(fixture.Install) : null;
        if (conflict == "game")
            fixture.GameProcesses.Setup(service => service.IsRunning(fixture.Install)).Returns(true);
        if (conflict == "active")
            Put(fixture.Fs, fixture.Install, ".redux-transaction.active", "independent active marker");
        if (conflict == "pending")
        {
            JsonObject head = Decode(fixture.Fs.File.ReadAllBytes(fixture.Head));
            head["Pending"] = Guid.NewGuid();
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(head);
            JsonNode envelope = JsonNode.Parse(fixture.Fs.File.ReadAllBytes(fixture.Head))!;
            envelope["Payload"] = Convert.ToBase64String(payload);
            envelope["Sha256"] = Digest(payload);
            fixture.Fs.File.WriteAllBytes(fixture.Head, JsonSerializer.SerializeToUtf8Bytes(envelope));
        }
        Assert.That(async () => await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Throws.Exception);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, source, BUNDLE)), Is.True);
    }

    /// <summary>
    /// A completed receipt never reacquires recreated source bytes, even when they match the old contract.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_CompletedReceiptRejectsRecreatedPayload()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        string source = LastWork(fixture)[..^5] + "-source";
        Put(fixture.Fs, source, BUNDLE, "full source streaming generation two");
        Assert.That(async () => await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Throws.Exception);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, source, BUNDLE)), Is.EqualTo("full source streaming generation two"));
    }

    /// <summary>
    /// A retired generation remains repairable after later user damage and keeps the original archive.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_RepairAfterRetirementUsesNewObservedUndo()
    {
        Fixture fixture = Create();
        await Apply(fixture);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        Put(fixture.Fs, fixture.Install, BUNDLE, "new damaged owned bytes");
        fixture.Fs.File.Delete(At(fixture.Fs, fixture.Install, "added.bin"));
        Generation(fixture, await Apply(fixture, initial: false, repair: true));
        Preserved(fixture, archive);
    }

    /// <summary>
    /// Real Windows stages retire, restart and restore exact original stock using small independent inputs.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test, Platform("Win")]
    public async Task StorageLifecycle_NativeWindowsRetirementAndUninstall()
    {
        Fixture fixture = NativeFixture();
        bool interrupted = false;
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service(engineFault: (name, after) =>
        {
            if (!interrupted && name == "retirement-delete-file" && after)
            {
                interrupted = true;
                throw new IOException("Native retirement interruption after one exact file deletion.");
            }
        })));
        Assert.That(interrupted, Is.True);
        Generation(fixture, fixture.Service().Reconcile(fixture.Entry.Id)!);
        byte[] archive = fixture.Fs.File.ReadAllBytes(fixture.Archive);
        await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None);
        Generation(fixture, await Apply(fixture, target: fixture.Target3, initial: false));
        Generation(fixture, await fixture.Service().UninstallAsync(fixture.Entry.Id, _ => { }, CancellationToken.None));
        await new StockArchive(fixture.Fs, new ZipFileService(fixture.Fs)).VerifyAsync(fixture.Archive, fixture.Stock.Stock);
        Preserved(fixture, archive);
        Assert.That(fixture.Fs.File.ReadAllText(At(fixture.Fs, fixture.Install, BOOT)), Is.EqualTo(STOCK_BOOT));
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        Assert.That(fixture.Fs.Directory.EnumerateDirectories(storage).Any(path => path.EndsWith("-source", StringComparison.Ordinal)), Is.False);
    }

    /// <summary>
    /// Retained sibling metadata does not consume the next transaction's protected-root budget.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_RetainedSiblingMetadataDoesNotExhaustOperations()
    {
        Fixture fixture = Create();
        string storage = fixture.Fs.Path.Combine(fixture.Root, $".redux-fullsource-{fixture.Entry.Id:N}");
        for (int index = 0; index < 1030; index++)
        {
            string sibling = fixture.Fs.Path.Combine(storage, $"retained-{index:D4}");
            Put(fixture.Fs, sibling, "unknown-metadata.txt", USER_BYTES);
        }
        Generation(fixture, await Apply(fixture));
        Assert.That(fixture.Fs.Directory.EnumerateDirectories(storage).Count(), Is.EqualTo(1031));
        Assert.That(fixture.Fs.File.ReadAllText(fixture.Fs.Path.Combine(storage, "retained-0000", "unknown-metadata.txt")), Is.EqualTo(USER_BYTES));
    }

    /// <summary>
    /// Newly configured roots inside a former stage revoke deletion eligibility.
    /// </summary>
    /// <returns>The verification task.</returns>
    [Test]
    public async Task StorageLifecycle_NewConfiguredInstallationInsideStageIsPreserved()
    {
        Fixture fixture = await BeforeRetirement();
        string source = LastWork(fixture)[..^5] + "-source";
        fixture.Configuration.Config.Ksp2Installs.Add(new Ksp2InstallEntry
        {
            Name = "New configured root", ExePath = fixture.Fs.Path.Combine(source, Ksp2Install.KSP2_EXE_NAME)
        });
        Assert.That(async () => await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Throws.Exception);
        Assert.That(fixture.Fs.File.Exists(fixture.Fs.Path.Combine(source, Ksp2Install.KSP2_EXE_NAME)), Is.True);
    }

    /// <summary>
    /// Native path validation rejects stage links and named streams before any payload deletion.
    /// </summary>
    /// <param name="conflict">The native unowned metadata kind.</param>
    /// <returns>The verification task.</returns>
    [TestCase("link")]
    [TestCase("directory-stream")]
    [TestCase("file-stream")]
    [Platform("Win")]
    public async Task StorageLifecycle_NativeWindowsRejectsUnownedMetadata(string conflict)
    {
        Fixture fixture = NativeFixture();
        await Assert.ThrowsAsync<IOException>(async () => await Apply(fixture, fixture.Service((name, after) =>
        {
            if (name == "retirement-authority:open" && !after)
                throw new IOException("Native generation published before retirement.");
        })));
        string source = LastWork(fixture)[..^5] + "-source";
        string empty = fixture.Fs.Path.Combine(source, "empty");
        string outside = fixture.Fs.Path.Combine(fixture.Root, "outside-retirement");
        Put(fixture.Fs, outside, "unique.txt", USER_BYTES);
        string? stream = null;
        if (conflict == "link")
        {
            fixture.Fs.Directory.Delete(empty, false);
            fixture.Fs.Directory.CreateSymbolicLink(empty, outside);
        }
        else
        {
            stream = (conflict == "directory-stream" ? empty : At(fixture.Fs, source, BUNDLE)) + ":unowned-metadata";
            fixture.Fs.File.WriteAllText(stream, USER_BYTES);
        }
        Assert.That(async () => await fixture.Service().RetireCompletedPayloadsAsync(fixture.Entry.Id, CancellationToken.None), Throws.Exception);
        Assert.That(fixture.Fs.File.Exists(At(fixture.Fs, source, BUNDLE)), Is.True);
        Assert.That(fixture.Fs.File.ReadAllText(fixture.Fs.Path.Combine(outside, "unique.txt")), Is.EqualTo(USER_BYTES));
        if (stream is not null)
            Assert.That(fixture.Fs.File.ReadAllText(stream), Is.EqualTo(USER_BYTES));
    }
}
