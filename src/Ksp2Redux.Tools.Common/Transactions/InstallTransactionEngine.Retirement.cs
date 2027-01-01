using Ksp2Redux.Tools.BundleConversion.Bundles;
using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    private const string RETIREMENT_INTENT = "payload-retirement.json";
    private const string RETIREMENT_CANDIDATE = "payload-retirement.pending";
    private const string RETIREMENT_COMPLETE = "payload-retirement.complete";
    private static readonly string[] PAYLOAD_DIRECTORIES = ["target", "undo", "removed", "rollback"];
    private static readonly JsonSerializerOptions RETIREMENT_JSON = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // The persisted inventory limits which bytes may be deleted. Each deletion rechecks its file.
    private record PayloadRetirement(int FormatVersion, string PlanDigest, string AuthorizationSha256,
        InstallTransactionResult Result, byte[] Source, byte[] Work);

    /// <summary>
    /// Retire exact disposable payloads of a terminal transaction while retaining its authority and journals.
    /// </summary>
    /// <remarks>
    /// The coordinator must hold its lease, verify a published head with no pending transaction and verify
    /// the complete archive against the stock contract. The installation lease and archive handle remain held
    /// during retirement. Interrupted deletion retries only the saved inventory. Completed retirement cannot
    /// reacquire recreated payloads. Source and work roots must be separately owned disposable stages.
    /// </remarks>
    /// <param name="plan">The independently pinned terminal transaction plan.</param>
    /// <param name="result">The independently published terminal result.</param>
    /// <param name="source">The exact source-stage contract, including empty directories.</param>
    /// <param name="authorizationSha256">The digest binding the coordinator's durable head and operation authority.</param>
    /// <param name="ct">The cancellation token, leaving a retryable intent on interruption.</param>
    /// <param name="engineStorageWasAbsent">True only when durable independent authority witnessed absent engine storage after terminal rollback.</param>
    /// <param name="progress">The optional phase and file progress receiver.</param>
    /// <exception cref="InvalidDataException">Thrown when paths, terminal evidence or inventory bytes conflict.</exception>
    /// <exception cref="IOException">Thrown when locking, archive verification or retirement fails.</exception>
    public void RetireTerminalPayloads(InstallTransactionPlan plan, InstallTransactionResult result,
        StockBaselineManifest source, string authorizationSha256, CancellationToken ct = default,
        bool engineStorageWasAbsent = false, Action<string>? progress = null) =>
        TryRetireTerminalPayloads(plan, result, source, authorizationSha256, ct, engineStorageWasAbsent, progress,
            retainDamagedAdditions: false);

    /// <summary>Retire terminal payloads or preserve a failed publication after verifying rollback again.</summary>
    /// <param name="plan">The independently pinned terminal transaction plan.</param>
    /// <param name="result">The independently published terminal result.</param>
    /// <param name="source">The exact source-stage contract.</param>
    /// <param name="authorizationSha256">The coordinator's published retirement authority digest.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="engineStorageWasAbsent">True if the coordinator witnessed absent engine storage.</param>
    /// <param name="progress">The optional progress receiver.</param>
    /// <param name="retainDamagedAdditions">True to preserve conflicting private additions after rollback.</param>
    /// <param name="generationJustVerified">True only for the coordinator's first cleanup immediately after publication.</param>
    /// <param name="removalPins">Read handles passed directly from a successful first installation.</param>
    /// <returns>True if retirement completed, false if the entire transaction was retained for review.</returns>
    internal bool TryRetireTerminalPayloads(InstallTransactionPlan plan, InstallTransactionResult result,
        StockBaselineManifest source, string authorizationSha256, CancellationToken ct,
        bool engineStorageWasAbsent, Action<string>? progress, bool retainDamagedAdditions, bool generationJustVerified = false,
        ReadPins? removalPins = null)
    {
        using var timing = RecipePerformance.Measure("install-retirement-total");
        if (_fileSystem is RealFileSystem && !IsNativeWindows && !IsNativeLinux)
            throw new PlatformNotSupportedException("Payload retirement requires a verified Windows or Linux host.");
        if (!Enum.IsDefined(result) || authorizationSha256.Length != 64 ||
            !authorizationSha256.All(Uri.IsHexDigit) || authorizationSha256 != authorizationSha256.ToUpperInvariant())
            throw new InvalidDataException("Retirement requires exact published authority.");
        ValidateRoots(plan, false);
        using FileSystemStream lease = AcquireLock(plan);
        RequireAbsent(Active(plan));
        RequireWindowsPublicationCandidatesAbsent(plan, true);
        RequireWindowsSecurityCandidatesAbsent(plan);
        if (engineStorageWasAbsent)
        {
            if (result != InstallTransactionResult.RolledBack)
                throw new InvalidDataException("Unstarted engine storage cannot authorize committed retirement.");
            if (!Exists(Work(plan, RETIREMENT_COMPLETE)))
                VerifyGeneration(plan, false, ct);
            PrepareRetirementWithoutEngineStorage(plan);
        }
        RequireBytes(Work(plan, "plan.json"), plan.ToJson(), 48 * 1024 * 1024);
        if (!engineStorageWasAbsent)
            RequireTerminalRetirementJournal(plan, result);
        string intentPath = Work(plan, RETIREMENT_INTENT);
        Safe(intentPath);
        PayloadRetirement intent;
        bool resuming = Exists(intentPath);
        if (resuming)
        {
            byte[] bytes = ReadBounded(intentPath, 48 * 1024 * 1024);
            try
            {
                intent = JsonSerializer.Deserialize<PayloadRetirement>(bytes, RETIREMENT_JSON)
                    ?? throw new InvalidDataException("Retirement intent is empty.");
            }
            catch (JsonException failure)
            {
                throw new InvalidDataException("Retirement intent is unreadable. Evidence retained.", failure);
            }
            if (!bytes.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(intent, RETIREMENT_JSON)))
                throw new InvalidDataException("Retirement intent is noncanonical.");
        }
        else
        {
            using var intentTiming = RecipePerformance.Measure("install-retirement-inventory");
            progress?.Invoke(InstallProgressMessages.PreparingCleanupInventory.English);
            RequireAbsent(Work(plan, RETIREMENT_COMPLETE));
            if (!engineStorageWasAbsent)
            {
                if (result == InstallTransactionResult.Committed)
                    VerifyWindowsReplacementSecurity(plan);
                else if (ReadState(plan) != "preparing")
                    VerifyWindowsRollbackSecurity(plan);
            }
            // Both inventories check names now. Only the durable intent permits deletion.
            ObserveRetirementTree(plan.SourceRoot, source, false, ct, mayBeMissing: plan.MovesSourceFile);
            StockBaselineManifest work = ObserveRetirementWork(plan, result, ct);
            intent = new PayloadRetirement(1, plan.GetDigest(), authorizationSha256, result, source.ToJson(), work.ToJson());
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(intent, RETIREMENT_JSON);
            if (bytes.Length > 48 * 1024 * 1024)
                throw new InvalidDataException("Retirement inventory exceeds its metadata budget.");
            PublishRetirementIntent(plan, bytes);
        }
        if (intent.FormatVersion != 1 || intent.PlanDigest != plan.GetDigest() ||
            intent.AuthorizationSha256 != authorizationSha256 || intent.Result != result || intent.Source is null ||
            intent.Work is null || !intent.Source.SequenceEqual(source.ToJson()))
            throw new InvalidDataException("Retirement intent differs from published authority.");
        RequireAbsent(Work(plan, RETIREMENT_CANDIDATE));
        StockBaselineManifest retainedWork = StockBaselineManifest.FromJson(intent.Work);
        if (!retainedWork.ToJson().SequenceEqual(intent.Work))
            throw new InvalidDataException("Retirement work inventory is noncanonical.");
        ValidateRetirementWorkContract(plan, result, retainedWork, engineStorageWasAbsent);
        progress?.Invoke(InstallProgressMessages.CheckingCleanupFiles.English);
        var metadata = new HashSet<string>([RETIREMENT_INTENT, RETIREMENT_CANDIDATE, RETIREMENT_COMPLETE], StringComparer.Ordinal);
        var sourceFiles = ObserveRetirementTree(plan.SourceRoot, source, true, ct);
        var workFiles = ObserveRetirementTree(plan.TransactionRoot, retainedWork, true, ct, metadata);
        using var pins = SelectReadPins((plan.SourceRoot, sourceFiles),
            (plan.TransactionRoot, workFiles.Where(file => file.Path.Contains('/'))));
        if (removalPins is not null)
        {
            if (generationJustVerified && !resuming && result == InstallTransactionResult.Committed &&
                plan.UsesDirectPublication && !plan.HasArchive && pins is not null)
                pins.AdoptRemovals(removalPins);
            else
                removalPins.Dispose();
        }
        bool stagedAdditions = IsNativeLinux && plan.UsesOwnedSourceStaging || IsNativeWindows && plan.UsesDirectPublication;
        bool rolledBack = retainDamagedAdditions && result == InstallTransactionResult.RolledBack && stagedAdditions;
        string? rollbackState = rolledBack && !engineStorageWasAbsent ? ReadState(plan) : null;
        // A moved addition can only remain damaged in the private source before staging.
        // Direct publication keeps it there until the final rename into the installation.
        bool canRetain = rolledBack && (engineStorageWasAbsent || rollbackState == "preparing" ||
            plan.UsesDirectPublication && rollbackState is "prepared" or "mutating");
        int damagedAddition = 0;
        bool RetainAddition(StockBaselineFile file)
        {
            if (!plan.MovesSourceFile(file) || !_fileSystem.File.Exists(At(plan.SourceRoot, file.Path)))
                return false;
            Interlocked.Exchange(ref damagedAddition, 1);
            return true;
        }

        using (RecipePerformance.Measure("install-retirement-preflight"))
        {
            VerifyFiles(plan.SourceRoot, sourceFiles, ct, InstallProgressMessages.VerifyingTemporaryFilesForCleanup,
                pins: pins, retainMismatch: canRetain ? RetainAddition : null);
            // Unix cannot pin immutable contents. After commit, check private undo bytes once,
            // just before unlinking. Recovery and retries still verify all bytes up front.
            bool freshCommit = generationJustVerified && !resuming && result == InstallTransactionResult.Committed &&
                IsNativeLinux && plan.UsesOwnedSourceStaging;
            VerifyFiles(plan.TransactionRoot, workFiles, ct, InstallProgressMessages.VerifyingTemporaryFilesForCleanup,
                metadataOnly: freshCommit ? static file => file.Path.StartsWith("undo/", StringComparison.Ordinal) ||
                    file.Path.StartsWith("removed/", StringComparison.Ordinal) : null, pins: pins);
            foreach (StockBaselineFile file in retainedWork.Files.Where(file => !file.Path.Contains('/')))
                RequireMatch(Work(plan, file.Path), file);
        }
        byte[] completion = System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(intent, RETIREMENT_JSON))));
        string completePath = Work(plan, RETIREMENT_COMPLETE);
        // A complete receipt grants no new deletion, so avoid hashing a stock-sized archive again.
        // Every path that can still delete payloads below holds the exact archive read-only.
        bool completionExists = Exists(completePath);
        if (!completionExists && plan.HasArchive)
            progress?.Invoke(InstallProgressMessages.CleanupFilesChecked.English);
        using FileSystemStream? archive = completionExists || !plan.HasArchive ? null : OpenVerifiedArchive(plan, ct);
        if (completionExists)
        {
            Safe(completePath);
            byte[] actual = ReadBounded(completePath, completion.Length);
            RequirePrefix(actual, completion);
            if (actual.SequenceEqual(completion))
            {
                RequireRetiredPayloadsAbsent(plan);
                return true;
            }
            // A partial completion record can only follow complete payload deletion.
            RequireRetiredPayloadsAbsent(plan);
        }
        else if (damagedAddition != 0)
        {
            // A retained transaction grants no deletion. Recheck the restored files, absent additions,
            // retained player files and Windows permissions under the same installation lock.
            RequireAbsent(Active(plan));
            RequireAbsent(completePath);
            VerifyGeneration(plan, false, ct);
            // An aborted preparation never touched the game and may have no undo slots.
            if (rollbackState is "prepared" or "mutating")
                VerifyWindowsRollbackSecurity(plan);
            return false;
        }
        else
        {
            using var deleteTiming = RecipePerformance.Measure("install-retirement-verify-delete");
            progress?.Invoke(InstallProgressMessages.RemovingTemporaryFiles.English);
            DeleteRetirementTree(plan.SourceRoot, source, sourceFiles, ct, pins);
            DeleteRetirementWork(plan, workFiles, ct, pins);
            RequireRetiredPayloadsAbsent(plan);
        }
        Safe(completePath);
        byte[] previous = Exists(completePath) ? ReadBounded(completePath, completion.Length) : [];
        RequirePrefix(previous, completion);
        AppendExpected(completePath, previous, completion[previous.Length..], "retirement-complete", completion.Length);
        return true;
    }

    private void RequireTerminalRetirementJournal(InstallTransactionPlan plan, InstallTransactionResult result)
    {
        var journal = ReadJournal(plan, "journal", "preparing");
        var recovery = ReadJournal(plan, "recovery", journal.State == "preparing" ? "aborting" : "rollingback");
        if ((journal.State is "committed" or "rolledback") && recovery.Exists)
            throw new InvalidDataException("A terminal installation journal conflicts with recovery metadata.");
        if (recovery.Bytes.Length != recovery.CompleteLength)
            throw new InvalidDataException("Retirement requires complete terminal journals.");
        bool committed = journal.State == "committed" && recovery.Bytes.Length == 0 &&
            journal.Bytes.Length == journal.CompleteLength;
        bool rolledBack = (journal.State == "rolledback" && recovery.Bytes.Length == 0) ||
            (journal.State is "prepared" or "mutating" or "rollingback" && recovery.State == "rolledback") ||
            (journal.State == "preparing" && recovery.State == "aborted");
        if (result == InstallTransactionResult.Committed ? !committed : !rolledBack)
            throw new InvalidDataException("Retirement outcome conflicts with the terminal journals.");
    }

    /// <summary>Discard verified private payloads after the coordinator detached an interrupted first install.</summary>
    /// <param name="plan">The old plan pinned by the pending operation.</param>
    /// <param name="source">The exact release source contract.</param>
    /// <param name="ct">Cancellation leaves the remaining payloads in place.</param>
    internal void DiscardInterruptedInstallPayloads(InstallTransactionPlan plan, StockBaselineManifest source, CancellationToken ct)
    {
        // The coordinator holds its lease and has verified the entire storefront replacement.
        // Leave the new game unmarked. Only the two private directories belong to this operation.
        if (!plan.UsesDirectPublication || plan.HasArchive || !plan.Current.ToJson().AsSpan().SequenceEqual(plan.Stock.ToJson()))
            throw new InvalidDataException("Only a first install from verified stock can discard interrupted payloads.");
        ValidateRoots(plan, false);
        RequireAbsent(At(plan.InstallRoot, LOCK_NAME));
        RequireAbsent(Active(plan));
        RequireBytes(Work(plan, "plan.json"), plan.ToJson(), 48 * 1024 * 1024);
        var journal = ReadJournal(plan, "journal", "preparing");
        if (journal.State is not ("prepared" or "mutating" or "committed") || journal.Bytes.Length != journal.CompleteLength)
            throw new InvalidDataException("The interrupted installation has no complete staging record.");
        RequireAbsent(Work(plan, "recovery"));
        RequireAbsent(Work(plan, RETIREMENT_CANDIDATE));
        RequireWindowsPublicationCandidatesAbsent(plan);
        RequireWindowsSecurityCandidatesAbsent(plan);

        var sourceFiles = ObserveRetirementTree(plan.SourceRoot, source, false, ct,
            mayBeMissing: file => journal.State != "prepared" && plan.MovesSourceFile(file));
        var work = ObserveRetirementWork(plan, journal.State == "committed" ? InstallTransactionResult.Committed : null, ct);
        if (journal.State == "prepared" && work.Files.Any(file => file.Path.StartsWith("removed/", StringComparison.Ordinal)))
            throw new InvalidDataException("A prepared installation cannot have removed originals.");
        var blobs = work.Files.Where(file => file.Path.Contains('/')).ToArray();
        using var pins = SelectReadPins((plan.SourceRoot, sourceFiles), (plan.TransactionRoot, blobs));
        VerifyFiles(plan.SourceRoot, sourceFiles, ct, InstallProgressMessages.VerifyingTemporaryFilesForCleanup, pins: pins);
        VerifyFiles(plan.TransactionRoot, blobs, ct, InstallProgressMessages.VerifyingTemporaryFilesForCleanup, pins: pins);
        DeleteRetirementTree(plan.SourceRoot, source, sourceFiles, ct, pins);
        DeleteRetirementWork(plan, blobs, ct, pins);
    }

    private StockBaselineManifest ObserveRetirementWork(InstallTransactionPlan plan, InstallTransactionResult? result, CancellationToken ct)
    {
        Dictionary<string, StockBaselineFile> allowed = RetirementWorkFiles(plan, result);
        var files = new List<StockBaselineFile>();
        var directories = new List<string>();
        var listings = IsNativeWindows || IsNativeLinux ? new StablePathListings() : null;
        foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(plan.TransactionRoot))
        {
            Safe(entry, listings);
            string name = _fileSystem.Path.GetFileName(entry);
            if (name == RETIREMENT_CANDIDATE)
            {
                if (!_fileSystem.File.Exists(entry))
                    throw new InvalidDataException("Retirement candidate is not a regular file.");
                continue;
            }
            if (PAYLOAD_DIRECTORIES.Contains(name, StringComparer.Ordinal) && _fileSystem.Directory.Exists(entry))
            {
                directories.Add(name);
                foreach (string blob in _fileSystem.Directory.EnumerateFileSystemEntries(entry))
                {
                    Safe(blob, listings);
                    string relative = name + "/" + _fileSystem.Path.GetFileName(blob);
                    if (!allowed.TryGetValue(relative, out StockBaselineFile? expected) || !_fileSystem.File.Exists(blob))
                        throw new InvalidDataException("Unrecognized terminal payload retained.");
                    ct.ThrowIfCancellationRequested();
                    files.Add(expected);
                }
                continue;
            }
            // A detached install may have stopped between the complete bitmap and its
            // recovery journal. Retain only the matching empty intent alongside that record.
            if (result is null && name.StartsWith(ROLLBACK_INTENT_PREFIX, StringComparison.Ordinal))
            {
                RequireRollbackIntent(plan, entry);
                continue;
            }
            bool metadata = name is "plan.json" or "journal" or "recovery" ||
                (name == ROLLBACK_ADDITIONS && result != InstallTransactionResult.Committed && ReadState(plan) == "mutating") ||
                (IsNativeWindows && name is WINDOWS_PUBLICATION_AUTHORITY or WINDOWS_SIBLING_AUTHORITY);
            if (!metadata || !_fileSystem.File.Exists(entry))
                throw new InvalidDataException("Unrecognized transaction entry retained.");
            if (name is WINDOWS_PUBLICATION_AUTHORITY or WINDOWS_SIBLING_AUTHORITY)
                _ = HasWindowsPublicationAuthority(plan, true);
            byte[] bytes = ReadBounded(entry, name switch
            {
                "plan.json" => 48 * 1024 * 1024,
                ROLLBACK_ADDITIONS => ROLLBACK_ADDITIONS_MAX_BYTES,
                _ => JOURNAL_MAX_BYTES
            });
            if (name == ROLLBACK_ADDITIONS)
                _ = ReadRollbackAdditions(plan, bytes);
            files.Add(new StockBaselineFile(name, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)),
                IsNativeLinux ? StockArchive.ReadUnixPermissions(_fileSystem, entry) : null));
        }
        var modes = IsNativeLinux ? directories.ToDictionary(name => name,
            name => StockArchive.ReadUnixPermissions(_fileSystem, Work(plan, name))!.Value, StringComparer.Ordinal) : null;
        return new StockBaselineManifest("terminal-work-v1", "verified terminal payload and retained metadata", files, directories, modes);
    }

    // An interrupted mutation has no result. Both unpublished targets and moved originals may remain.
    private Dictionary<string, StockBaselineFile> RetirementWorkFiles(InstallTransactionPlan plan, InstallTransactionResult? result)
    {
        var files = new Dictionary<string, StockBaselineFile>(StringComparer.Ordinal);
        bool windowsPublication = HasWindowsPublicationAuthority(plan, true);
        bool legacyCopies = IsNativeWindows && !plan.UsesDirectPublication &&
            (!plan.UsesStockArchiveSource || !ReadJournal(plan, "journal", "preparing").ConsumesSource);
        for (int index = 0; index < plan.Target.Files.Count; index++)
        {
            StockBaselineFile file = plan.Target.Files[index];
            if (plan.RequiresTargetBlob(file) && ((legacyCopies && windowsPublication && plan.CurrentFile(file.Path) is null) || result != InstallTransactionResult.Committed ||
                plan.CurrentFile(file.Path) == file || plan.RetainedUnownedFiles.Contains(file.Path)))
                files.Add($"target/{index:D8}", file with { Path = $"target/{index:D8}" });
            if (result == InstallTransactionResult.RolledBack && legacyCopies &&
                plan.CurrentFile(file.Path) is null && !plan.RetainedUnownedFiles.Contains(file.Path))
            {
                string returned = $"rollback/{plan.Current.Files.Count + index:D8}";
                files.Add(returned, file with { Path = returned });
            }
        }
        for (int index = 0; index < plan.Current.Files.Count; index++)
        {
            StockBaselineFile file = plan.Current.Files[index];
            if (plan.IsMovedUndo(file) && result != InstallTransactionResult.RolledBack)
            {
                string relative = $"removed/{index:D8}";
                files.Add(relative, file with { Path = relative });
            }
            if (!plan.RequiresUndoBlob(file))
                continue;
            foreach (string directory in new[] { "undo", "removed", "rollback" })
            {
                if ((directory == "removed" && plan.TargetFile(file.Path) is not null) ||
                    (directory == "rollback" && result != InstallTransactionResult.RolledBack))
                    continue;
                string relative = $"{directory}/{index:D8}";
                files.Add(relative, file with { Path = relative });
            }
        }
        return files;
    }

    private void ValidateRetirementWorkContract(InstallTransactionPlan plan, InstallTransactionResult result,
        StockBaselineManifest work, bool engineStorageWasAbsent)
    {
        Dictionary<string, StockBaselineFile> allowed = RetirementWorkFiles(plan, result);
        if (work.Directories.Any(path => !PAYLOAD_DIRECTORIES.Contains(path, StringComparer.Ordinal)) ||
            !work.Files.Any(file => file.Path == "plan.json") ||
            (!engineStorageWasAbsent && !work.Files.Any(file => file.Path is "journal" or "recovery")))
            throw new InvalidDataException("Retirement inventory escaped its fixed owned names.");
        foreach (StockBaselineFile file in work.Files)
        {
            if (file.Path is "plan.json" or "journal" or "recovery" ||
                (file.Path == ROLLBACK_ADDITIONS && result == InstallTransactionResult.RolledBack) ||
                (IsNativeWindows && file.Path is WINDOWS_PUBLICATION_AUTHORITY or WINDOWS_SIBLING_AUTHORITY))
                continue;
            if (!allowed.TryGetValue(file.Path, out StockBaselineFile? expected) || file != expected)
                throw new InvalidDataException("Retirement inventory escaped its exact payload contracts.");
        }
    }

    private void PrepareRetirementWithoutEngineStorage(InstallTransactionPlan plan)
    {
        Safe(plan.TransactionRoot);
        if (!Exists(plan.TransactionRoot))
            Mutate("retirement-unstarted:create", () => CreateDirectory(plan.TransactionRoot));
        RequireDirectory(plan.TransactionRoot);
        foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(plan.TransactionRoot))
        {
            Safe(entry);
            if (_fileSystem.Path.GetFileName(entry) is not ("plan.json" or RETIREMENT_INTENT or RETIREMENT_CANDIDATE or RETIREMENT_COMPLETE) ||
                !_fileSystem.File.Exists(entry))
                throw new InvalidDataException("Unstarted retirement contains unexplained engine work.");
        }
        string path = Work(plan, "plan.json");
        Safe(path);
        byte[] expected = plan.ToJson();
        byte[] previous = Exists(path) ? ReadBounded(path, expected.Length) : [];
        RequirePrefix(previous, expected);
        if (!previous.SequenceEqual(expected))
            AppendExpected(path, previous, expected[previous.Length..], "retirement-unstarted:plan", expected.Length);
    }

    /// <summary>Remove completed files from a preparation interrupted before transaction handoff.</summary>
    /// <param name="root">The private stage identified by the locked receipt.</param>
    /// <param name="manifest">The exact file and directory contract from the receipt.</param>
    /// <param name="ct">Cancellation leaves the receipt and remaining files available to retry.</param>
    /// <returns>True when the stage is gone and the caller can release its receipt.</returns>
    internal bool TryDiscardTrackedStage(string root, StockBaselineManifest manifest, CancellationToken ct)
    {
        if (!Exists(root))
        {
            Safe(root);
            return true;
        }
        // Reject unfamiliar layouts before deleting anything. A partial last write should
        // keep its own bytes and receipt without stranding the rest of the release.
        ulong? mount = RetirementMount(root);
        var observed = ObserveRetirementTree(root, manifest, true, ct, expectedMount: mount);
        bool complete = true;
        using var files = new FileWorkProgress(InstallProgressMessages.RemovingTemporarySourceFiles, observed.Count);
        foreach (StockBaselineFile file in observed)
        {
            ct.ThrowIfCancellationRequested();
            using var item = files.BeginFile();
            string path = At(root, file.Path);
            Mutate("retirement-delete-file", () =>
            {
                if (Matches(path, file, expectedMount: mount))
                    _fileSystem.File.Delete(path);
                else
                    complete = false;
            });
            item.Complete();
        }
        if (complete)
            DeleteRetirementDirectories(root, manifest, ct, expectedMount: mount);
        return complete;
    }

    // Directory.CreateDirectory succeeds even for an existing folder. Ownership of a new scratch
    // directory must come from exclusive creation, never from its name or an earlier absence check.
    internal void CreateWorkingDirectory(string path)
    {
        ValidateControlledPath(path);
        if (IsNativeWindows)
        {
            if (!CreateWindowsDirectory($@"\\?\{path}", IntPtr.Zero))
                throw new IOException($"Could not create a new working directory at '{path}'.",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }
        else if (IsNativeLinux)
        {
            if (CreateUnixDirectory(path, 0x1ff) != 0)
                throw new IOException($"Could not create a new working directory at '{path}'.",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }
        else
        {
            RequireAbsent(path);
            _fileSystem.Directory.CreateDirectory(path);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool CreateWindowsDirectory(string path, IntPtr security);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static safe extern int CreateUnixDirectory(string path, int mode);

    // Only for a freshly created or exclusively restored tree, while the caller still owns its
    // preparation lease. Bind cleanup to this directory object, including across a failed rename.
    internal Action<StockBaselineManifest> BindWorkingCopyCleanup(string root)
    {
        ulong? mount = RetirementMount(root);
        RequireDirectory(root, mount);
        var identity = WorkingDirectoryIdentity(root);
        return layout =>
        {
            if (!Exists(root)) return;
            RequireDirectory(root, mount);
            if (identity is null || WorkingDirectoryIdentity(root) != identity)
                throw new InvalidDataException("The working directory was replaced. Its contents were preserved.");
            // Check names, links and mount boundaries only. A cancelled patch can legitimately
            // contain partial files, so never read or hash their contents for this cleanup.
            var observed = ObserveRetirementTree(root, layout, true, CancellationToken.None, expectedMount: mount);
            var listings = new StablePathListings();
            foreach (var file in observed)
            {
                string path = At(root, file.Path);
                Safe(path, listings, expectedMount: mount);
                _fileSystem.File.Delete(path);
            }
            DeleteRetirementDirectories(root, layout, CancellationToken.None, expectedMount: mount);
        };
    }

    private (ulong Mount, ulong Inode, WindowsFileIdentity Windows)? WorkingDirectoryIdentity(string path)
    {
        if (IsNativeLinux)
        {
            var status = StockArchive.LinuxIdentity(path);
            return (status.Mount, status.Inode, default);
        }
        if (!IsNativeWindows)
            return (0, (ulong)_fileSystem.Directory.GetCreationTimeUtc(path).Ticks, default);
        using var handle = OpenPath($@"\\?\{path}", 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        // Lack of file IDs on this volume disables fast cleanup, not the installation.
        if (handle.IsInvalid || !WindowsFileIdentity.TryGet(handle, out var identity))
            return null;
        return (0, 0, identity);
    }

    /// <summary>Discard a disposable source tree that the caller has independently identified and locked.</summary>
    /// <param name="root">The controlled source root.</param>
    /// <param name="manifest">The authenticated file and directory contract.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="allowMissing">True when a failed copy or earlier cleanup may have left entries absent.</param>
    /// <param name="beforeRemovingRoot">The optional completion action after the verified root becomes empty.</param>
    internal void DiscardVerifiedSourceTree(string root, StockBaselineManifest manifest, CancellationToken ct,
        bool allowMissing = true, Action? beforeRemovingRoot = null)
    {
        if (allowMissing && !Exists(root))
        {
            Safe(root);
            return;
        }
        // The caller's durable contract is also the retry inventory. A failed copy or removal can leave
        // expected names absent, but each remaining entry must still match the complete contract.
        var observed = ObserveRetirementTree(root, manifest, allowMissing, ct);
        using var pins = SelectReadPins((root, observed));
        VerifyFiles(root, observed, ct, InstallProgressMessages.VerifyingTemporaryFilesForCleanup, pins: pins);
        DeleteRetirementTree(root, manifest, observed, ct, pins, beforeRemovingRoot);
    }

    // A bind mount can have exactly the expected names, device and bytes while belonging to another tree.
    private ulong? RetirementMount(string root) => IsNativeLinux
        ? StockArchive.LinuxIdentity(_fileSystem.Path.GetDirectoryName(root)!).Mount : null;

    private IReadOnlyList<StockBaselineFile> ObserveRetirementTree(string root, StockBaselineManifest manifest, bool allowMissing,
        CancellationToken ct, HashSet<string>? ignoredRootFiles = null, Func<StockBaselineFile, bool>? mayBeMissing = null,
        ulong? expectedMount = null)
    {
        Safe(root);
        if (!Exists(root))
        {
            if (!allowMissing)
                throw new InvalidDataException("Expected disposable stage is absent before retirement intent.");
            return Array.Empty<StockBaselineFile>();
        }
        expectedMount ??= RetirementMount(root);
        RequireDirectory(root, expectedMount);
        var files = manifest.Files.ToDictionary(file => At(root, file.Path), StringComparer.Ordinal);
        var directories = manifest.Directories.Select(path => At(root, path)).ToHashSet(StringComparer.Ordinal);
        var observed = new List<StockBaselineFile>();
        var pending = new Stack<string>();
        var listings = IsNativeWindows || IsNativeLinux ? new StablePathListings() : null;
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                Safe(entry, listings, expectedMount: expectedMount);
                if (directory == root && ignoredRootFiles?.Contains(_fileSystem.Path.GetFileName(entry)) == true)
                {
                    if (!_fileSystem.File.Exists(entry))
                        throw new InvalidDataException("Retirement metadata is not a regular file.");
                    continue;
                }
                if (_fileSystem.Directory.Exists(entry) && directories.Remove(entry))
                {
                    if (manifest.HasUnixMetadata)
                        RequireLinuxDirectoryMode(entry, manifest, _fileSystem.Path.GetRelativePath(root, entry).Replace('\\', '/'));
                    pending.Push(entry);
                    continue;
                }
                if (!_fileSystem.File.Exists(entry) || !files.Remove(entry, out StockBaselineFile? file))
                    throw new InvalidDataException("Unrecognized disposable-stage entry retained.");
                observed.Add(file);
            }
        }
        // Entries left in the inventories were never found during the verified walk.
        if (!allowMissing)
        {
            string? missing = files.FirstOrDefault(entry => mayBeMissing?.Invoke(entry.Value) != true).Key ??
                directories.FirstOrDefault();
            if (missing is not null)
                throw new InvalidDataException($"Expected disposable-stage entry is missing at '{missing}'.");
        }
        // Moved or already retired files are absent. A later arrival blocks nonrecursive directory removal.
        return observed;
    }

    private void PublishRetirementIntent(InstallTransactionPlan plan, byte[] bytes)
    {
        string candidate = Work(plan, RETIREMENT_CANDIDATE);
        Safe(candidate);
        byte[] previous = Exists(candidate) ? ReadBounded(candidate, bytes.Length) : [];
        RequirePrefix(previous, bytes);
        AppendExpected(candidate, previous, bytes[previous.Length..], "retirement-intent", bytes.Length);
        Mutate("retirement-intent:publish", () =>
        {
            RequireBytes(candidate, bytes, bytes.Length);
            RequireAbsent(Work(plan, RETIREMENT_INTENT));
            StockArchive.PublishFile(_fileSystem, candidate, Work(plan, RETIREMENT_INTENT), false);
        });
    }

    private void DeleteRetirementWork(InstallTransactionPlan plan, IReadOnlyList<StockBaselineFile> observed, CancellationToken ct,
        ReadPins? pins)
    {
        using var files = new FileWorkProgress(InstallProgressMessages.RemovingRollbackData,
            observed.Count(file => file.Path.Contains('/')));
        foreach (string directory in PAYLOAD_DIRECTORIES)
        {
            string prefix = directory + "/";
            var blobs = observed.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            DeleteRetirementFiles(plan.TransactionRoot, blobs, files, ct, pins);
            DeleteRetirementDirectory(Work(plan, directory), ct);
        }
    }

    private void DeleteRetirementFiles(string root, IReadOnlyList<StockBaselineFile> observed, FileWorkProgress files,
        CancellationToken ct, ReadPins? pins)
    {
        // Join all readers and writers before removing directories or recording completion.
        if ((IsNativeWindows || IsNativeLinux) && observed.Count >= 64)
        {
            // Identical files may be hard links. Retire those names serially so one worker's
            // verification handle cannot deny another worker delete access to the same file.
            var queue = Partitioner.Create(observed.GroupBy(file => file.Sha256, StringComparer.Ordinal)
                .OrderByDescending(group => group.First().Length), EnumerablePartitionerOptions.NoBuffering);
            try
            {
                Parallel.ForEach(queue, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, group =>
                {
                    foreach (StockBaselineFile file in group)
                        DeleteFile(file);
                });
            }
            catch (AggregateException failure)
            {
                var failures = failure.Flatten().InnerExceptions;
                var first = failures.FirstOrDefault(error => error is not OperationCanceledException) ?? failures[0];
                ExceptionDispatchInfo.Capture(first).Throw();
            }
            return;
        }
        foreach (StockBaselineFile file in observed)
            DeleteFile(file);

        void DeleteFile(StockBaselineFile file)
        {
            using var item = files.BeginFile();
            DeleteRetirementFile(At(root, file.Path), file, ct, pins);
            item.Complete();
        }
    }

    private void DeleteRetirementTree(string root, StockBaselineManifest manifest, IReadOnlyList<StockBaselineFile> observed,
        CancellationToken ct, ReadPins? pins, Action? beforeRemovingRoot = null)
    {
        using var files = new FileWorkProgress(InstallProgressMessages.RemovingTemporarySourceFiles, observed.Count);
        DeleteRetirementFiles(root, observed, files, ct, pins);
        DeleteRetirementDirectories(root, manifest, ct, beforeRemovingRoot);
    }

    private void DeleteRetirementDirectories(string root, StockBaselineManifest manifest, CancellationToken ct,
        Action? beforeRemovingRoot = null, ulong? expectedMount = null)
    {
        foreach (string directory in manifest.Directories.OrderByDescending(Depth))
        {
            DeleteRetirementDirectory(At(root, directory), ct, expectedMount);
        }
        if (beforeRemovingRoot is not null)
        {
            RequireDirectory(root);
            if (_fileSystem.Directory.EnumerateFileSystemEntries(root).Any())
                throw new InvalidDataException("The preparation source root is not empty. Evidence retained.");
            beforeRemovingRoot();
        }
        DeleteRetirementDirectory(root, ct, expectedMount);
    }

    private void DeleteRetirementFile(string path, StockBaselineFile expected, CancellationToken ct, ReadPins? pins = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!Exists(path))
        {
            Safe(path);
            return;
        }
        Mutate("retirement-delete-file", () =>
        {
            RequireMutationMatch(path, expected, pins);
            _fileSystem.File.Delete(path);
        });
    }

    private void DeleteRetirementDirectory(string path, CancellationToken ct, ulong? expectedMount = null)
    {
        ct.ThrowIfCancellationRequested();
        Safe(path);
        if (Exists(path))
            Mutate("retirement-delete-directory", () =>
            {
                RequireDirectory(path, expectedMount);
                _fileSystem.Directory.Delete(path, false);
                FlushParent(path);
            });
    }

    private void RequireRetiredPayloadsAbsent(InstallTransactionPlan plan)
    {
        RequireAbsent(plan.SourceRoot);
        RequireAbsent(Work(plan, RETIREMENT_CANDIDATE));
        foreach (string directory in PAYLOAD_DIRECTORIES)
        {
            RequireAbsent(Work(plan, directory));
        }
    }
}
