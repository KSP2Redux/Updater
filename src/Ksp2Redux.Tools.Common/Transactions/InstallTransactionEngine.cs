using Ksp2Redux.Tools.BundleConversion.Bundles;
using System.Buffers;
using System.IO.Abstractions;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Microsoft.Win32.SafeHandles;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Transactions;

/// <summary>
/// Stage, journal and replace owned installation files with restartable rollback.
/// </summary>
/// <remarks>
/// The caller must stop the game and exclude concurrent writers to all participating roots.
/// The installation lock excludes other engine instances, including instances using another work root.
/// Existing reparse points and case aliases are rejected. This is not a hostile-writer sandbox.
/// Undo and journals remain after completion for separately reviewed retirement.
/// </remarks>
public partial class InstallTransactionEngine
{
    private const string LOCK_NAME = ".redux-transaction.lock";
    private const string ACTIVE_NAME = ".redux-transaction.active";
    private const int BUFFER_BYTES = 1024 * 1024;
    private const int HASH_BUFFER_BYTES = 128 * 1024;
    private const int JOURNAL_MAX_BYTES = 4096;
    private const string ROLLBACK_ADDITIONS = "rollback-additions";
    private const string ROLLBACK_INTENT_PREFIX = ROLLBACK_ADDITIONS + ".";
    // One bit per target, base64 encoded, for up to 100,000 files plus the journal header.
    private const int ROLLBACK_ADDITIONS_MAX_BYTES = 24 * 1024;
    private const long RESERVE_BYTES = 64L * 1024 * 1024;
    private readonly IFileSystem _fileSystem;
    private readonly Func<string, long?> _availableSpace;
    private readonly Action<string, bool>? _operationBoundary;
    private readonly Action<string>? _validateFileStreams;
    private readonly Func<string, string> _pathIdentity;

    /// <summary>
    /// Construct the engine using the launcher's filesystem abstraction.
    /// </summary>
    /// <param name="fileSystem">The filesystem used for every disk operation.</param>
    /// <param name="availableSpace">The free-space provider, or the filesystem drive query.</param>
    /// <param name="operationBoundary">The optional fault observer receiving an operation name and true after completion.</param>
    /// <param name="validateFileStreams">The unnamed-stream validator for a virtual filesystem, or the native Windows validator.</param>
    /// <param name="pathIdentity">The physical path identity for a virtual filesystem, or null for native identities.</param>
    public InstallTransactionEngine(IFileSystem fileSystem, Func<string, long?>? availableSpace = null,
        Action<string, bool>? operationBoundary = null, Action<string>? validateFileStreams = null,
        Func<string, string>? pathIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (fileSystem is RealFileSystem && pathIdentity is not null)
            throw new ArgumentException("Native path identity cannot be overridden.", nameof(pathIdentity));
        _fileSystem = fileSystem;
        _availableSpace = availableSpace ?? AvailableSpace;
        _operationBoundary = operationBoundary;
        _validateFileStreams = validateFileStreams;
        _pathIdentity = pathIdentity ?? (fileSystem is RealFileSystem ? NativePathIdentity : path => path);
    }

    /// <summary>
    /// Validate a canonical controlled local path with the same native identity rules as transactions.
    /// </summary>
    /// <remarks>
    /// Missing descendants are allowed only after validating their existing ancestor. This grants no ownership.
    /// Native Windows validation is required for real filesystems.
    /// </remarks>
    /// <param name="path">The canonical absolute local path.</param>
    public void ValidateControlledPath(string path)
    {
        DiskPath(path);
        Safe(path);
    }

    // A configured legacy installation can be protected without admitting its
    // filesystem for writes. Preserve canonical path, alias and link checks.
    internal void ValidateReferencedPath(string path)
    {
        DiskPath(path);
        Safe(path, readOnlyReference: true);
    }

    /// <summary>Validate a path in a release source tree whose directory entries remain stable.</summary>
    /// <remarks>Callers must exclude writers and discard the listing cache after the read phase.
    /// Leaf attributes, native identity and stream checks remain active. This grants no ownership.</remarks>
    /// <param name="path">The canonical absolute local path.</param>
    /// <param name="listings">Directory listings scoped to this stable read phase.</param>
    public void ValidateStableControlledPath(string path, StablePathListings listings)
    {
        DiskPath(path);
        Safe(path, listings);
    }

    /// <summary>Validate a prospective file path against a case-unique manifest and stable parent entries.</summary>
    /// <remarks>Exclude writers for the check. When populating a private stage, only create each
    /// manifested name once, without overwriting, and verify the finished stage with fresh listings.</remarks>
    /// <param name="path">The canonical absolute path of the file to create.</param>
    /// <param name="listings">Directory listings used only during this stage's creation.</param>
    public void ValidateNewManifestFilePath(string path, StablePathListings listings)
    {
        DiskPath(path);
        Safe(path, listings, useListedAbsence: true);
    }

    /// <summary>
    /// Compare controlled roots using their native physical identities for containment.
    /// </summary>
    /// <param name="first">The first canonical local path.</param>
    /// <param name="second">The second canonical local path.</param>
    /// <returns>True if the physical paths overlap, false otherwise.</returns>
    public bool PathsOverlap(string first, string second)
    {
        ValidateReferencedPath(first);
        ValidateReferencedPath(second);
        return Overlaps(first, second);
    }

    /// <summary>
    /// Apply a fully verified generation without clearing the installation root.
    /// </summary>
    /// <remarks>
    /// Ordinary failures retain a transaction for Recover. Cancellation attempts rollback without
    /// the cancelled token. A rollback failure is attached as TransactionRecoveryFailure.
    /// Archive content is checked against the caller's verified reference and held read-only.
    /// The caller must first verify that reference with StockArchive and its stock contract.
    /// </remarks>
    /// <param name="plan">The independently trusted immutable ownership and backup contract.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="progress">The optional phase and file progress receiver.</param>
    /// <returns>The committed durable result.</returns>
    /// <exception cref="InvalidDataException">Thrown when contracts, paths, ownership or bytes conflict.</exception>
    /// <exception cref="IOException">Thrown when locking, storage, native publication or journaling fails.</exception>
    /// <exception cref="OperationCanceledException">Thrown when cancellation is requested.</exception>
    public InstallTransactionResult Apply(InstallTransactionPlan plan, CancellationToken ct = default,
        Action<string>? progress = null) => Apply(plan, ct, progress, null);

    // Only a live Omni install can supply the ownership manifest it hashed under its installation lease.
    // Recovery and standalone transactions always verify their own starting bytes.
    internal InstallTransactionResult Apply(InstallTransactionPlan plan, CancellationToken ct,
        Action<string>? progress, StockBaselineManifest? verifiedCurrent, bool verifyStockUndo = false,
        ReadPins? publicationPins = null, bool freshStock = false, ReadPins? removalPins = null)
    {
        ValidateRoots(plan, true);
        using FileSystemStream installationLock = AcquireLock(plan);
        if (Exists(Active(plan)) || Exists(plan.TransactionRoot))
            throw new IOException("An active marker or stale transaction exists. Recover it explicitly first.");
        // Tracked phases report their own start through the install clock.
        var untrackedProgress = InstallProgressClock.Current is null ? progress : null;
        if (plan.HasArchive)
            untrackedProgress?.Invoke(InstallProgressMessages.CheckingZipIntegrityEvent.English);
        var stock = plan.UsesStockArchiveSource ? new StockArchive(_fileSystem, new ZipFileService(_fileSystem)) : null;
        SafeFileHandle? original = null;
        using FileSystemStream? archive = plan.HasArchive ? OpenVerifiedArchive(plan, ct, stock, out original) : null;
        using StockArchive.PinnedEntries? stockSource = stock?.OpenPinnedEntries(archive!, plan.Stock, ct, original);
        progress?.Invoke(InstallProgressMessages.CheckingInstallationBeforeStaging.English);
        using (RecipePerformance.Measure("install-transaction-current-check"))
            VerifyInitial(plan, ct, verifiedCurrent, verifyStockUndo);
        long required = EstimateRequiredSpace(plan);
        string storage = _fileSystem.Path.GetDirectoryName(plan.TransactionRoot)!;
        long? available = _availableSpace(storage);
        if (available is null || available < required)
            throw new IOException($"Insufficient or unknown transaction disk space at '{storage}'. Need {DiskCapacity.Format(required)} free. " +
                (available is { } known ? $"{DiskCapacity.Format(known)} is available." : "Available space could not be read."));
        ct.ThrowIfCancellationRequested();
        try
        {
            // Release every unconsumed pin before cancellation enters recovery.
            using var pins = publicationPins ?? SelectPublicationPins(plan);
            // Intent is published before owned content is created or any active file is mutated.
            WriteNew(Active(plan), Encoding.ASCII.GetBytes(plan.GetDigest()), "write-active");
            Mutate("create-work", () => CreateDirectory(plan.TransactionRoot));
            WriteNew(Work(plan, "plan.json"), plan.ToJson(), "write-plan");
            AppendState(plan, "preparing");
            if (IsNativeWindows)
                WriteNew(Work(plan, WINDOWS_SIBLING_AUTHORITY), WindowsPublicationAuthority(plan, WINDOWS_SIBLING_AUTHORITY), "write-windows-publication-authority");
            foreach (string directory in new[] { "target", "undo", "removed", "rollback" })
            {
                Mutate($"create-{directory}", () => CreateDirectory(Work(plan, directory)));
            }
            untrackedProgress?.Invoke(InstallProgressMessages.PreparingInstallationAndRollbackFilesEvent.English);
            PrepareFileSlots(plan, stockSource, ct, pins);
            progress?.Invoke(InstallProgressMessages.TransactionStagingComplete.English);
            using (RecipePerformance.Measure("install-transaction-current-check"))
                VerifyInitial(plan, ct, pins: pins);
            // Pin v2 from the prepared transition through the final permission checks and commit.
            using FileSystemStream? windowsAuthority = IsNativeWindows ? OpenFileSource(Work(plan, WINDOWS_SIBLING_AUTHORITY)) : null;
            if (windowsAuthority is not null && !HasWindowsSiblingAuthority(plan))
                throw new InvalidDataException("Windows publication requires qualified candidate ownership.");
            AppendState(plan, "prepared");
            ct.ThrowIfCancellationRequested();
            AppendState(plan, "mutating");
            untrackedProgress?.Invoke(InstallProgressMessages.WritingGameFilesEvent.English);
            using (RecipePerformance.Measure("install-transaction-publish"))
            {
                CreateTargetDirectories(plan, ct);
                ApplyFiles(plan, ct, pins, freshStock, removalPins);
                RemoveOldEmptyDirectories(plan);
            }
            progress?.Invoke(InstallProgressMessages.CheckingInstalledGameFiles.English);
            using (RecipePerformance.Measure("install-transaction-target-check"))
            {
                VerifyGeneration(plan, true, ct, pins: pins);
                VerifyWindowsReplacementSecurity(plan);
            }
            ct.ThrowIfCancellationRequested();
            AppendState(plan, "committed");
            ClearActive(plan);
            return InstallTransactionResult.Committed;
        }
        catch (OperationCanceledException failure)
        {
            removalPins?.Dispose();
            try
            {
                failure.Data["TransactionRecoveryResult"] = RecoverCore(plan, archive);
            }
            catch (Exception recoveryFailure)
            {
                failure.Data["TransactionRecoveryFailure"] = recoveryFailure;
            }
            failure.Data["TransactionRoot"] = plan.TransactionRoot;
            throw;
        }
        catch (Exception failure)
        {
            removalPins?.Dispose();
            failure.Data["TransactionRoot"] = plan.TransactionRoot;
            throw;
        }
    }

    /// <summary>Additional space needed for the plan's target, undo and journal files.</summary>
    public long EstimateRequiredSpace(InstallTransactionPlan plan)
    {
        var targets = plan.Target.Files.Where(file => plan.RequiresTargetBlob(file) || plan.MovesSourceFile(file)).ToArray();
        var undo = plan.Current.Files.Where(plan.RequiresUndoBlob).ToArray();
        // Windows may copy one new file beside its staged blob before publishing it.
        var candidates = IsNativeWindows ? undo.Concat(targets) : undo;
        return checked(targets.Where(file => !plan.MovesSourceFile(file)).Sum(file => file.Length) +
            undo.Sum(file => file.Length) + candidates.Select(file => file.Length).DefaultIfEmpty().Max() +
            2L * plan.ToJson().Length + RESERVE_BYTES);
    }

    /// <summary>
    /// Reconcile a journal against trusted contracts and restore an uncommitted generation.
    /// </summary>
    /// <remarks>
    /// Repeated recovery uses a fresh engine instance and is idempotent. A committed journal
    /// verifies the target without rolling it back. Corrupt journals and external changes
    /// retain all evidence and fail before rollback mutations. A partial staged target needs
    /// verified source bytes to establish its prefix before preparation cleanup.
    /// Archive failure is reported after successful transaction recovery with the terminal
    /// result in exception Data. Use RecoverWithArchiveHealth to receive both outcomes directly.
    /// </remarks>
    /// <param name="plan">The same independently trusted plan used for Apply.</param>
    /// <returns>The committed or restored durable result.</returns>
    /// <exception cref="InvalidDataException">Thrown when evidence is corrupt, ambiguous or externally changed.</exception>
    /// <exception cref="IOException">Thrown when locking or rollback fails, or archive verification fails after recovery.</exception>
    public InstallTransactionResult Recover(InstallTransactionPlan plan)
    {
        var recovery = RecoverWithArchiveHealth(plan);
        if (recovery.ArchiveFailure is null)
            return recovery.Result;
        var failure = new IOException("Transaction recovery completed, but the immutable stock archive is unavailable or changed.",
            recovery.ArchiveFailure);
        failure.Data["TransactionRecoveryResult"] = recovery.Result;
        failure.Data["TransactionArchiveFailure"] = recovery.ArchiveFailure;
        failure.Data["TransactionRoot"] = plan.TransactionRoot;
        throw failure;
    }

    /// <summary>
    /// Recover trusted transaction evidence before checking the immutable archive's availability and bytes.
    /// </summary>
    /// <remarks>
    /// A non-null archive failure prevents future Apply and requires launcher attention even when
    /// the managed generation is restored or committed. Archive bytes are never repaired or removed.
    /// Rollback still requires exact active ownership, valid undo, plan and journal evidence.
    /// </remarks>
    /// <param name="plan">The same independently trusted plan used for Apply.</param>
    /// <returns>The terminal transaction result and a separate archive failure, or null for a verified archive.</returns>
    /// <exception cref="InvalidDataException">Thrown when transaction evidence or writable paths conflict.</exception>
    /// <exception cref="IOException">Thrown when locking or transaction recovery fails.</exception>
    public (InstallTransactionResult Result, Exception? ArchiveFailure) RecoverWithArchiveHealth(InstallTransactionPlan plan) =>
        RecoverWithArchiveHealth(plan, false, CancellationToken.None);

    internal (InstallTransactionResult Result, Exception? ArchiveFailure) RecoverWithArchiveHealth(
        InstallTransactionPlan plan, bool unmarked, CancellationToken ct)
    {
        ValidateRoots(plan, false);
        bool unstarted = unmarked && VerifyUnmarkedRecovery(plan, ct);
        using FileSystemStream installationLock = AcquireLock(plan);
        // The launcher still holds its profile lease. A verified game with no marker
        // or work on either side of lock acquisition has nothing to roll back.
        InstallTransactionResult result = unstarted && !Exists(plan.TransactionRoot) && !Exists(Active(plan))
            ? InstallTransactionResult.RolledBack : RecoverCore(plan);
        if (!plan.HasArchive)
            return (result, null);
        try
        {
            using FileSystemStream archive = OpenVerifiedArchive(plan, CancellationToken.None);
            return (result, null);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (result, failure);
        }
    }

    // The launcher holds the profile lease. When a storefront may still be restoring
    // the game, check the journal's generation before creating a persistent lock.
    private bool VerifyUnmarkedRecovery(InstallTransactionPlan plan, CancellationToken ct)
    {
        CheckActive(plan);
        bool hasWork = Exists(plan.TransactionRoot);
        bool unstarted = !hasWork && !Exists(Active(plan));
        if (hasWork)
            RequireBytes(Work(plan, "plan.json"), plan.ToJson(), 48 * 1024 * 1024);
        string state = ReadState(plan);
        if (state == "preparing")
            VerifyInitial(plan, ct);
        else
            VerifyGeneration(plan, state == "committed", ct);
        return unstarted;
    }

    private InstallTransactionResult RecoverCore(InstallTransactionPlan plan, FileSystemStream? heldArchive = null)
    {
        if (!EnsureRecoveryPlan(plan))
            return InstallTransactionResult.RolledBack;
        CheckActive(plan);
        RequireBytes(Work(plan, "plan.json"), plan.ToJson(), 48 * 1024 * 1024);
        var journal = ReadJournal(plan, "journal", "preparing");
        string state = journal.State;
        string recoveryStart = state == "preparing" ? "aborting" : "rollingback";
        var recovery = ReadJournal(plan, "recovery", recoveryStart);
        if (state is "committed" or "rolledback" && recovery.Exists)
            throw new InvalidDataException("A terminal installation journal conflicts with recovery evidence.");
        if (state == "committed")
        {
            RequireWindowsPublicationCandidatesAbsent(plan);
            VerifyGeneration(plan, true, CancellationToken.None);
            VerifyWindowsReplacementSecurity(plan);
            ClearActive(plan);
            return InstallTransactionResult.Committed;
        }
        if (state == "rolledback" || recovery.State == "rolledback")
        {
            RequireWindowsPublicationCandidatesAbsent(plan);
            VerifyGeneration(plan, false, CancellationToken.None);
            VerifyWindowsRollbackSecurity(plan);
            ClearActive(plan);
            return InstallTransactionResult.RolledBack;
        }
        if (state == "preparing")
        {
            using var targetSource = new PreparationTargetSource(this, plan, heldArchive);
            RequireWindowsPublicationCandidatesAbsent(plan, true);
            VerifyInitial(plan, CancellationToken.None);
            ValidatePreparation(plan, targetSource.Open);
            ValidateWindowsSecurityCandidates(plan, true, targetSource.Open);
            if (recovery.State == "aborted")
            {
                RequireWindowsSecurityCandidatesAbsent(plan);
                foreach (string directory in new[] { "target", "undo", "removed", "rollback" })
                {
                    RequireAbsent(Work(plan, directory));
                }
                ClearActive(plan);
                return InstallTransactionResult.RolledBack;
            }
            if (recovery.State == "")
                AppendRecovery(plan, "aborting", recoveryStart);
            CleanupPreparation(plan, targetSource.Open);
            AppendRecovery(plan, "aborted", recoveryStart);
            ClearActive(plan);
            return InstallTransactionResult.RolledBack;
        }
        var candidates = ValidateWindowsPublicationCandidates(plan, state == "prepared", journal.ConsumesSource);
        var additions = ValidateRecoveryFiles(plan, state == "prepared", candidates is not null, journal.ConsumesSource);
        string? intent = state == "mutating" && (IsNativeWindows || IsNativeLinux)
            ? CheckRollbackAdditions(plan, additions, recovery.Exists ? recovery.Bytes : null, journal.ConsumesSource) : null;
        // An interruption may leave a subset of renames before either parent was flushed.
        // Cover removal-only batches too, even when the caller's fresh install hint is gone.
        if (state == "mutating" && recovery.State == "" && UsesLinuxKernel && plan.UsesOwnedSourceStaging &&
            (plan.Target.Files.Any(plan.MovesSourceFile) || (!plan.HasArchive && plan.Current.Files.Any(plan.IsMovedUndo))))
            StockArchive.FlushPreparedLinuxTree(_fileSystem, plan.InstallRoot);
        CleanupWindowsSecurityCandidates(plan, false);
        if (candidates is not null)
            CleanupWindowsPublicationCandidates(plan, candidates, journal.ConsumesSource);
        bool verifyWindowsUndoSecurity = HasWindowsPublicationAuthority(plan);
        if (recovery.State != "rollingback")
            AppendRecovery(plan, "rollingback", recoveryStart);
        else if (intent is not null)
            // A process interruption can leave the full first record visible before its flush.
            AppendExpected(Work(plan, "recovery"), recovery.Bytes, [], "recovery-rollingback", JOURNAL_MAX_BYTES);
        // The flushed journal now binds the same bitmap. Finish the handoff before any
        // rollback move can shrink the set of active additions.
        if (intent is not null)
            Mutate("rollback-additions:finish", () =>
            {
                RequireRollbackIntent(plan, intent);
                _fileSystem.File.Delete(intent);
                FlushParent(intent);
            });
        foreach (string directory in plan.Current.Directories.OrderBy(Depth))
        {
            string path = At(plan.InstallRoot, directory);
            Safe(path);
            if (!_fileSystem.Directory.Exists(path))
                Mutate($"restore-directory:{directory}", () =>
                {
                    CreateDirectory(path);
                    SetLinuxMode(path, plan.Current.HasUnixMetadata ? plan.Current.UnixDirectoryModes[directory] : null);
                });
        }
        for (int index = 0; index < plan.Current.Files.Count; index++)
        {
            StockBaselineFile old = plan.Current.Files[index];
            string active = At(plan.InstallRoot, old.Path);
            if (plan.IsMovedUndo(old))
            {
                if (!Exists(active))
                {
                    string removed = Blob(plan, "removed", index);
                    Mutate($"restore-moved-{index}", () => MoveVerifiedFile(removed, active, old));
                }
                continue;
            }
            string undo = Blob(plan, "undo", index);
            if (Matches(active, old))
            {
                if (!IsNativeWindows || !verifyWindowsUndoSecurity || !plan.RequiresUndoBlob(old))
                    continue;
                if (WindowsFileSecurityMatches(active, ReadWindowsFileSecurity(undo)))
                    continue;
            }
            string candidate = Blob(plan, "rollback", index);
            if (Exists(candidate))
            {
                // Only this fixed owned candidate may be incomplete after an interrupted copy.
                ValidateRollbackCandidate(candidate, undo, old);
                Mutate($"reset-rollback-{index}", () => _fileSystem.File.Delete(candidate));
            }
            CopyVerified(undo, candidate, old, CancellationToken.None, $"rollback-copy-{index}", undo,
                HasWindowsSiblingAuthority(plan) ? (plan, index) : null);
            byte[]? windowsSecurity = IsNativeWindows ? ReadWindowsFileSecurity(undo) : null;
            StockBaselineFile? target = plan.TargetFile(old.Path);
            Mutate($"restore-file-{index}", () =>
            {
                Safe(active);
                if (IsNativeWindows && windowsSecurity is not null)
                    RequireWindowsFileSecurity(candidate, windowsSecurity);
                if (!Exists(active))
                {
                    RequireAbsent(active);
                    StockArchive.PublishFile(_fileSystem, candidate, active, false);
                }
                else
                {
                    if (Matches(active, old))
                        RequireMatch(active, old);
                    else if (target is not null)
                        RequireMatch(active, target);
                    else
                        throw new InvalidDataException("Rollback active file is neither absent nor the verified old generation.");
                    StockArchive.PublishFile(_fileSystem, candidate, active, true);
                }
                if (IsNativeWindows && windowsSecurity is not null)
                    RequireWindowsFileSecurity(active, windowsSecurity);
            });
        }
        foreach (int index in additions)
        {
            StockBaselineFile file = plan.Target.Files[index];
            string active = At(plan.InstallRoot, file.Path);
            if (!Exists(active))
                continue;
            Mutate($"rollback-add:{file.Path}", () =>
            {
                RequireMatch(active, file);
                RequirePublishedAddition(plan, index, candidates is not null, journal.ConsumesSource);
                // Returning the verified file also leaves proof of rollback if recovery
                // itself stops and another program recreates the active name.
                if (IsNativeWindows || IsNativeLinux)
                    StockArchive.PublishFile(_fileSystem, active, RollbackAdditionSlot(plan, index, journal.ConsumesSource), false);
                else
                {
                    _fileSystem.File.Delete(active);
                    FlushParent(active);
                }
            });
        }
        foreach (string directory in NewDirectories(plan).OrderByDescending(Depth))
        {
            DeleteEmptyDirectory(At(plan.InstallRoot, directory), $"rollback-directory:{directory}");
        }
        VerifyGeneration(plan, false, CancellationToken.None);
        VerifyWindowsRollbackSecurity(plan);
        RequireWindowsPublicationCandidatesAbsent(plan);
        AppendRecovery(plan, "rolledback", recoveryStart);
        ClearActive(plan);
        return InstallTransactionResult.RolledBack;
    }

    // A new file already has a private name on the game volume. The same plan-bound location
    // supplies the bytes for an interrupted Windows inheritance probe or publication copy.
    private string PublicationSource(InstallTransactionPlan plan, int index)
    {
        StockBaselineFile file = plan.Target.Files[index];
        return plan.UsesDirectPublication && plan.MovesSourceFile(file)
            ? At(plan.SourceRoot, file.Path)
            : Blob(plan, "target", index);
    }

    private void ApplyFiles(InstallTransactionPlan plan, CancellationToken ct, ReadPins? pins, bool freshStock,
        ReadPins? removalPins)
    {
        int filesToPublish = InstallProgressClock.Current is null ? 0 :
            plan.Current.Files.Count(file => plan.TargetFile(file.Path) is null) +
            plan.Target.Files.Count(file => !plan.RetainedUnownedFiles.Contains(file.Path) &&
                plan.CurrentFile(file.Path) != file);
        using var publication = new FileWorkProgress(InstallProgressMessages.WritingGameFiles, filesToPublish);
        // This pass only removes case-unique originals. Discard its view before adding new names.
        var removalListings = IsNativeWindows ? new StablePathListings() : null;
        // Only independently verified, redownloadable originals can share the undo barrier.
        bool originals = freshStock && plan.UsesOwnedSourceStaging && !plan.HasArchive &&
            plan.Current.ToJson().AsSpan().SequenceEqual(plan.Stock.ToJson());
        var removalParents = originals && UsesLinuxKernel ? new HashSet<string>(StringComparer.Ordinal) : null;
        bool keepOriginals = originals && IsNativeWindows && plan.UsesDirectPublication && removalPins is not null;
        int batchFiles = 0;
        long batchBytes = 0;
        Dictionary<string, int>? windowsUndoIndices = IsNativeWindows
            ? plan.Current.Files.Select((file, index) => (file.Path, Index: index))
                .ToDictionary(file => file.Path, file => file.Index, StringComparer.Ordinal)
            : null;
        for (int index = 0; index < plan.Current.Files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            StockBaselineFile old = plan.Current.Files[index];
            if (plan.TargetFile(old.Path) is not null)
                continue;
            string active = At(plan.InstallRoot, old.Path);
            string removed = Blob(plan, "removed", index);
            using var item = publication.BeginFile();
            Mutate($"remove-{index}", () =>
            {
                if (plan.IsMovedUndo(old))
                {
                    using var bridge = keepOriginals ? OpenRemovalBridge(active, old, pins) : null;
                    MoveVerifiedFile(active, removed, old, removalListings, pins, deferDirectoryFlush: removalParents is not null);
                    if (bridge is not null)
                        HoldRemovedFile(bridge, removed, old with { Path = $"removed/{index:D8}" }, removalPins!);
                    return;
                }
                RequireMatch(active, old);
                RequireAbsent(removed);
                StockArchive.PublishFile(_fileSystem, active, removed, false);
            });
            if (removalParents is not null)
            {
                removalParents.Add(_fileSystem.Path.GetDirectoryName(active)!);
                batchBytes += old.Length;
                if (++batchFiles >= 64 || batchBytes >= 512L * 1024 * 1024)
                {
                    FlushLinuxRemovalBatch(plan, removalParents);
                    batchFiles = 0;
                    batchBytes = 0;
                }
            }
            item.Complete();
        }
        if (removalParents is { Count: > 0 })
            FlushLinuxRemovalBatch(plan, removalParents);
        // Every target and probe has its own slot. Numbered work files and new names
        // still get live attribute checks. The next generation check uses fresh listings.
        var publicationListings = IsNativeWindows ? new StablePathListings() : null;
        bool batchAdditions = plan.UsesOwnedSourceStaging && UsesLinuxKernel;
        WindowsInheritanceProbe? lastProbe = null;
        for (int index = 0; index < plan.Target.Files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            StockBaselineFile target = plan.Target.Files[index];
            if (plan.RetainedUnownedFiles.Contains(target.Path))
                continue;
            StockBaselineFile? old = plan.CurrentFile(target.Path);
            if (old == target)
                continue;
            string active = At(plan.InstallRoot, target.Path);
            string staged = PublicationSource(plan, index);
            using var item = publication.BeginFile();
            Mutate($"install-{index}", () =>
            {
                if (IsNativeWindows)
                {
                    string? undo = old is null ? null : Blob(plan, "undo", windowsUndoIndices![old.Path]);
                    PublishWindowsManagedFile(plan, staged, active, target, old, undo, index, ct, publicationListings!, pins, ref lastProbe);
                    return;
                }
                RequireMatch(staged, target);
                if (old is null)
                {
                    RequireAbsent(active);
                    if (batchAdditions && plan.MovesSourceFile(target))
                        StockArchive.PublishLinuxFile(_fileSystem, staged, active, false, deferDirectoryFlush: true);
                    else
                        StockArchive.PublishFile(_fileSystem, staged, active, false);
                }
                else
                {
                    RequireMatch(active, old);
                    StockArchive.PublishFile(_fileSystem, staged, active, true);
                }
            });
            item.Complete();
        }
        // Recovery under mutating accepts any subset of new names. Persist both sides
        // before the final layout checks and the committed record.
        if (batchAdditions)
            FlushLinuxMoves(plan, plan.InstallRoot);
    }

    private void MoveVerifiedFile(string source, string destination, StockBaselineFile file, StablePathListings? sourceListings = null,
        ReadPins? pins = null, bool deferDirectoryFlush = false)
    {
        RequireMutationMatch(source, file, pins, sourceListings);
        byte[]? security = IsNativeWindows ? ReadValidatedWindowsFileSecurity(source) : null;
        RequireAbsent(destination);
        if (deferDirectoryFlush)
            StockArchive.PublishLinuxFile(_fileSystem, source, destination, false, deferDirectoryFlush: true);
        else
            StockArchive.PublishFile(_fileSystem, source, destination, false);
        if (IsNativeWindows && security is not null)
            RequireWindowsFileSecurity(destination, security);
    }

    private void VerifyInitial(InstallTransactionPlan plan, CancellationToken ct, StockBaselineManifest? verifiedCurrent = null,
        bool verifyStockUndo = false, ReadPins? pins = null)
    {
        var listings = IsNativeWindows || IsNativeLinux ? new StablePathListings() : null;
        if (verifiedCurrent is not null && verifiedCurrent.ToJson().AsSpan().SequenceEqual(plan.Current.ToJson()))
        {
            // A changed undo input could leave an invalid partial copy that blocks recovery.
            // Hash copied originals before creating work. Recheck the entire tree before publication.
            VerifyFiles(plan.InstallRoot, plan.Current.Files, ct, InstallProgressMessages.CheckingInstalledFilePathsAndSizes,
                listings, metadataOnly: file => !verifyStockUndo || !plan.RequiresUndoBlob(file));
            VerifyGenerationLayout(plan, false, ct, listings);
        }
        else
            VerifyGeneration(plan, false, ct, listings, pins);
        foreach (string directory in NewDirectories(plan))
        {
            ct.ThrowIfCancellationRequested();
            RequireAbsent(At(plan.InstallRoot, directory), listings);
        }
    }

    private void VerifyGeneration(InstallTransactionPlan plan, bool target, CancellationToken ct,
        StablePathListings? listings = null, ReadPins? pins = null)
    {
        if (listings is null && (IsNativeWindows || IsNativeLinux))
            listings = new StablePathListings();
        StockBaselineManifest manifest = target ? plan.Target : plan.Current;
        VerifyFiles(plan.InstallRoot, manifest.Files, ct,
            target ? InstallProgressMessages.VerifyingInstalledRelease : InstallProgressMessages.VerifyingCurrentInstallation,
            listings, pins: pins);
        VerifyGenerationLayout(plan, target, ct, listings);
    }

    private void VerifyGenerationLayout(InstallTransactionPlan plan, bool target, CancellationToken ct, StablePathListings? listings)
    {
        StockBaselineManifest manifest = target ? plan.Target : plan.Current;
        foreach (string directory in manifest.Directories)
        {
            RequireDirectory(At(plan.InstallRoot, directory));
            RequireLinuxDirectoryMode(At(plan.InstallRoot, directory), manifest, directory);
        }
        foreach (StockBaselineFile file in (target ? plan.Current : plan.Target).Files)
        {
            if ((target ? plan.TargetFile(file.Path) : plan.CurrentFile(file.Path)) is not null ||
                plan.RetainedUnownedFiles.Contains(file.Path))
                continue;
            ct.ThrowIfCancellationRequested();
            RequireAbsent(At(plan.InstallRoot, file.Path), listings);
        }
        // Retained files can include most of the original game. They are absent from Current,
        // but verifying Target above already checked every one of them after publication.
        if (!target && plan.RetainedUnownedFiles.Count != 0)
        {
            var retained = plan.RetainedUnownedFiles.Select(path => plan.TargetFile(path)!).ToArray();
            VerifyFiles(plan.InstallRoot, retained, ct, InstallProgressMessages.VerifyingCurrentInstallation, listings);
        }
        foreach (string directory in plan.ExistingUnownedDirectories)
        {
            RequireDirectory(At(plan.InstallRoot, directory));
        }
    }

    private void VerifyFiles(string root, IReadOnlyList<StockBaselineFile> files, CancellationToken ct,
        InstallProgressMessage phase, StablePathListings? listings = null, Func<StockBaselineFile, bool>? metadataOnly = null,
        ReadPins? pins = null, Func<StockBaselineFile, bool>? retainMismatch = null)
    {
        // A metadata-only pass can skip file contents, so count paths for that phase.
        long bytes = metadataOnly is null && InstallProgressClock.Current?.HasProgressDisplay == true
            ? files.Sum(file => file.Length) : 0;
        using var verified = new FileWorkProgress(phase, files.Count, bytes, showByteProgress: true);
        if ((IsNativeWindows || IsNativeLinux) && files.Count >= 64)
        {
            // Only independent readers run in parallel. Publication and recovery journals stay ordered.
            listings ??= new StablePathListings();
            try
            {
                Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                    VerifyFile);
            }
            catch (AggregateException failure)
            {
                ExceptionDispatchInfo.Capture(failure.Flatten().InnerExceptions[0]).Throw();
            }
            return;
        }
        foreach (StockBaselineFile file in files)
        {
            ct.ThrowIfCancellationRequested();
            VerifyFile(file);
        }

        void VerifyFile(StockBaselineFile file)
        {
            using var item = verified.BeginFile();
            string path = At(root, file.Path);
            if (metadataOnly?.Invoke(file) == true)
            {
                Safe(path, listings);
                var info = _fileSystem.FileInfo.New(path);
                if (!info.Exists || info.Length != file.Length ||
                    (IsNativeLinux && file.UnixMode is { } mode && !StockArchive.LinuxModeMatches(path, mode)))
                    throw new InvalidDataException($"Expected file is absent or changed at '{path}'.");
            }
            else
            {
                bool matches = pins?.Includes(path) == true
                    ? VerifyAndHold(pins, path, file, listings, ct, allowMismatch: retainMismatch is not null, item: item)
                    : Matches(path, file, listings, item: item);
                if (!matches && retainMismatch?.Invoke(file) != true)
                    throw UnexpectedFileBytes(path);
            }
            item.Complete(file.Length);
        }
    }

    // Older Windows copies can leave both the active and staged names. Keep the returned
    // copy past the rollback slots used for originals. Native renames can reuse their source.
    private string RollbackAdditionSlot(InstallTransactionPlan plan, int index, bool consumesSource) =>
        IsNativeWindows && !consumesSource
            ? Blob(plan, "rollback", plan.Current.Files.Count + index)
            : PublicationSource(plan, index);

    private void RequirePublishedAddition(InstallTransactionPlan plan, int index, bool windowsCandidates, bool consumesSource)
    {
        if (windowsCandidates)
            RequireAbsent(WindowsPublicationCandidate(plan, index));
        if (!IsNativeLinux && !IsNativeWindows)
            return;
        if (IsNativeWindows && plan.UsesStockArchiveSource && !consumesSource)
        {
            // A historical two-copy publication can only leave a complete, verified stage.
            string source = PublicationSource(plan, index);
            if (Exists(source))
                RequireMatch(source, plan.Target.Files[index]);
        }
        string staged = RollbackAdditionSlot(plan, index, consumesSource);
        RequireDirectory(_fileSystem.Path.GetDirectoryName(staged)!);
        RequireAbsent(staged);
    }

    private List<int> ValidateRecoveryFiles(InstallTransactionPlan plan, bool prepared, bool windowsCandidates, bool consumesSource)
    {
        ValidateWindowsSecurityCandidates(plan, false);
        // Validate the entire rollback set before the first active mutation, preserving conflicts as evidence.
        for (int index = 0; index < plan.Current.Files.Count; index++)
        {
            StockBaselineFile old = plan.Current.Files[index];
            if (plan.IsMovedUndo(old))
            {
                string original = At(plan.InstallRoot, old.Path);
                string removed = Blob(plan, "removed", index);
                // A same-volume rename leaves the original in exactly one of these locations.
                RequireAbsent(Blob(plan, "undo", index));
                RequireAbsent(Blob(plan, "rollback", index));
                if (Exists(original))
                {
                    RequireMatch(original, old);
                    RequireAbsent(removed);
                }
                else
                    RequireMatch(removed, old);
                continue;
            }
            if (!plan.RequiresUndoBlob(old))
            {
                RequireMatch(At(plan.InstallRoot, old.Path), old);
                RequireAbsent(Blob(plan, "undo", index));
                RequireAbsent(Blob(plan, "rollback", index));
                RequireAbsent(Blob(plan, "removed", index));
                continue;
            }
            RequireMatch(Blob(plan, "undo", index), old);
            ValidateRollbackCandidate(Blob(plan, "rollback", index), Blob(plan, "undo", index), old);
            string active = At(plan.InstallRoot, old.Path);
            StockBaselineFile? target = plan.TargetFile(old.Path);
            if (Matches(active, old) || (target is not null && Matches(active, target)))
                continue;
            // Earlier ReplaceFileW publication could fail after the changed active name disappeared.
            // Exact undo and trusted changed-path ownership remain mandatory before restoration.
            if (target is not null && target != old && !Exists(active))
                continue;
            if (target is null && !Exists(active) && Matches(Blob(plan, "removed", index), old))
                continue;
            throw new InvalidDataException($"External change or missing removal evidence at '{old.Path}'.");
        }
        // Only additions seen during preflight are eligible for rollback deletion.
        var additions = new List<int>();
        for (int index = 0; index < plan.Target.Files.Count; index++)
        {
            StockBaselineFile target = plan.Target.Files[index];
            if (plan.CurrentFile(target.Path) is not null)
                continue;
            string active = At(plan.InstallRoot, target.Path);
            bool retained = plan.RetainedUnownedFiles.Contains(target.Path);
            if (!retained && !Exists(active))
            {
                if (IsNativeLinux || IsNativeWindows)
                    RequireAbsent(active);
                continue;
            }
            if ((!retained && prepared) || !Matches(active, target))
                throw new InvalidDataException($"External change at '{target.Path}'.");
            if (!retained)
            {
                RequirePublishedAddition(plan, index, windowsCandidates, consumesSource);
                additions.Add(index);
            }
        }
        if (plan.UsesChangedFileStaging)
        {
            for (int index = 0; index < plan.Target.Files.Count; index++)
            {
                if (!plan.RequiresTargetBlob(plan.Target.Files[index]))
                    RequireAbsent(Blob(plan, "target", index));
            }
        }
        foreach (string directory in plan.Current.Directories.Concat(plan.Target.Directories))
        {
            Safe(At(plan.InstallRoot, directory));
            if (_fileSystem.File.Exists(At(plan.InstallRoot, directory)))
                throw new InvalidDataException($"External file/directory transition at '{directory}'.");
        }
        foreach (string directory in plan.ExistingUnownedDirectories)
        {
            RequireDirectory(At(plan.InstallRoot, directory));
        }
        return additions;
    }

    // A lost private file can leave both names absent. If rollback stops, an identical file
    // supplied later must not become eligible for removal on the next recovery attempt.
    private string? CheckRollbackAdditions(InstallTransactionPlan plan, List<int> additions, byte[]? recovery, bool consumesSource)
    {
        string path = Work(plan, ROLLBACK_ADDITIONS);
        Safe(path);
        bool exists = Exists(path);
        var mask = new byte[(plan.Target.Files.Count + 7) / 8];
        foreach (int index in additions)
            mask[index / 8] |= (byte)(1 << (index % 8));
        byte[] expected = StateRecord(plan, Convert.ToBase64String(mask));
        // The empty reservation's name commits to the entire observed set before the
        // first bitmap byte. A changed set cannot start a second reservation alongside it.
        string reservation = RollbackIntent(plan, expected);
        string? intent = null;
        foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(plan.TransactionRoot))
        {
            if (!_fileSystem.Path.GetFileName(entry).StartsWith(ROLLBACK_INTENT_PREFIX, StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry != reservation)
                throw new InvalidDataException("Conflicting rollback addition intent. Evidence retained.");
            RequireBytes(entry, [], 0);
            intent = entry;
        }
        // Opening the journal already follows bitmap publication. Older launchers wrote
        // v1 recovery without a bitmap. An empty journal cannot establish that version.
        if (recovery is not null && !exists)
        {
            if (!consumesSource && intent is null)
            {
                if (recovery is [(byte)'1', ..])
                    return null;
                // The plan requires every retained name to be distinct and target-only.
                // If they account for all target-only paths, rollback cannot take an arrival.
                if (recovery.Length == 0 && plan.Target.Files.Count(file => plan.CurrentFile(file.Path) is null) ==
                    plan.RetainedUnownedFiles.Count)
                    return null;
            }
            throw new InvalidDataException("Missing rollback addition record. Evidence retained.");
        }
        if (!exists)
        {
            if (intent is null)
                WriteNew(reservation, [], "reserve-rollback-additions");
            WriteNew(path, expected, ROLLBACK_ADDITIONS);
            return reservation;
        }
        byte[] bytes = ReadBounded(path, ROLLBACK_ADDITIONS_MAX_BYTES);
        // Reflush even a complete reserved record if the first writer may have stopped
        // before flushing it. An unreserved legacy prefix can only grant zero removals.
        if (recovery is null && (intent is not null || (additions.Count == 0 && bytes.Length < expected.Length)))
        {
            RequirePrefix(bytes, expected);
            AppendExpected(path, bytes, expected[bytes.Length..], ROLLBACK_ADDITIONS, ROLLBACK_ADDITIONS_MAX_BYTES);
            return intent;
        }
        if (intent is not null)
        {
            if (!bytes.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("Rollback additions differ from the reserved set. Evidence retained.");
            return intent;
        }
        mask = ReadRollbackAdditions(plan, bytes);
        foreach (int index in additions)
        {
            if ((mask[index / 8] & (1 << (index % 8))) == 0)
                throw new InvalidDataException($"File appeared during rollback at '{plan.Target.Files[index].Path}'. Evidence retained.");
        }
        return null;
    }

    private string RollbackIntent(InstallTransactionPlan plan, byte[] bytes) =>
        Work(plan, ROLLBACK_INTENT_PREFIX + Convert.ToHexString(SHA256.HashData(bytes)));

    private void RequireRollbackIntent(InstallTransactionPlan plan, string intent)
    {
        RequireBytes(intent, [], 0);
        string path = Work(plan, ROLLBACK_ADDITIONS);
        Safe(path);
        if (!_fileSystem.File.Exists(path) || intent != RollbackIntent(plan, ReadBounded(path, ROLLBACK_ADDITIONS_MAX_BYTES)))
            throw new InvalidDataException("Rollback addition intent differs from the record. Evidence retained.");
    }

    private static byte[] ReadRollbackAdditions(InstallTransactionPlan plan, byte[] bytes)
    {
        var mask = new byte[(plan.Target.Files.Count + 7) / 8];
        string[] fields = Encoding.ASCII.GetString(bytes).Split('|');
        if (fields.Length != 4 || !Convert.TryFromBase64String(fields[2], mask, out int size) ||
            size != mask.Length || !bytes.AsSpan().SequenceEqual(StateRecord(plan, Convert.ToBase64String(mask))))
            throw new InvalidDataException("Invalid rollback addition record. Evidence retained.");
        return mask;
    }

    private void CreateTargetDirectories(InstallTransactionPlan plan, CancellationToken ct)
    {
        foreach (string directory in NewDirectories(plan).OrderBy(Depth))
        {
            ct.ThrowIfCancellationRequested();
            string path = At(plan.InstallRoot, directory);
            Mutate($"create-directory:{directory}", () =>
            {
                RequireAbsent(path);
                CreateDirectory(path);
                SetLinuxMode(path, plan.Target.HasUnixMetadata ? plan.Target.UnixDirectoryModes[directory] : null);
            });
        }
    }

    private void RemoveOldEmptyDirectories(InstallTransactionPlan plan)
    {
        foreach (string directory in plan.Current.Directories.Except(plan.Target.Directories)
                     .Except(plan.ExistingUnownedDirectories).OrderByDescending(Depth))
        {
            DeleteEmptyDirectory(At(plan.InstallRoot, directory), $"remove-directory:{directory}");
        }
    }

    private void DeleteEmptyDirectory(string path, string operation)
    {
        Safe(path);
        if (!_fileSystem.Directory.Exists(path))
            return;
        if (_fileSystem.Directory.EnumerateFileSystemEntries(path).Any())
            return;
        Mutate(operation, () =>
        {
            Safe(path);
            _fileSystem.Directory.Delete(path, false);
            FlushParent(path);
        });
    }

    private static IEnumerable<string> NewDirectories(InstallTransactionPlan plan)
        => plan.Target.Directories.Except(plan.Current.Directories).Except(plan.ExistingUnownedDirectories);

    private static int Depth(string path) => path.Count(character => character == '/');

    private void ValidateRoots(InstallTransactionPlan plan, bool requireSource)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _ = plan.ToJson();
        string[] roots = [plan.InstallRoot, plan.SourceRoot, plan.TransactionRoot];
        foreach (string root in roots)
            ValidateControlledPath(root);
        foreach (string root in plan.ProtectedRoots)
            ValidateReferencedPath(root);
        if (plan.HasArchive)
        {
            DiskPath(plan.Archive.Path);
            if (requireSource)
                Safe(plan.Archive.Path);
        }
        if (Overlaps(roots[0], roots[1]) || Overlaps(roots[0], roots[2]) || Overlaps(roots[1], roots[2]) ||
            (plan.HasArchive && (Overlaps(roots[2], plan.Archive.Path) || Overlaps(roots[1], plan.Archive.Path))))
            throw new InvalidDataException("Installation, source, transaction and archive roots conflict.");
        foreach (string root in plan.ProtectedRoots)
        {
            if (Overlaps(plan.InstallRoot, root) || Overlaps(plan.TransactionRoot, root) ||
                (plan.UsesOwnedSourceStaging && Overlaps(plan.SourceRoot, root)))
                throw new InvalidDataException("A writable root overlaps a protected path.");
        }
        if (_fileSystem.Path.GetPathRoot(_pathIdentity(plan.InstallRoot)) != _fileSystem.Path.GetPathRoot(_pathIdentity(plan.TransactionRoot)))
            throw new InvalidDataException("Transaction storage must use the installation volume.");
        RequireDirectory(plan.InstallRoot);
        RequireDirectory(_fileSystem.Path.GetDirectoryName(plan.TransactionRoot)!);
        ValidateLinuxRoots(plan);
        if ((plan.UsesStockArchiveSource || plan.UsesMovedFileUndo) &&
            _fileSystem is RealFileSystem && !IsNativeWindows && !IsNativeLinux)
            throw new InvalidDataException("Archive-backed staging and moved undo require a verified Windows or Linux host.");
        if (plan.UsesDirectPublication && !IsNativeWindows)
            throw new InvalidDataException("Direct source publication requires a native Windows transaction.");
        if (plan.UsesOwnedSourceStaging && ((!IsNativeWindows && !IsNativeLinux) ||
            _fileSystem.Path.GetDirectoryName(plan.SourceRoot) != _fileSystem.Path.GetDirectoryName(plan.TransactionRoot)))
            throw new InvalidDataException("Owned source staging requires native sibling storage on Windows or Linux.");
        if (IsNativeWindows && (requireSource || Exists(Work(plan, WINDOWS_PUBLICATION_AUTHORITY)) || Exists(Work(plan, WINDOWS_SIBLING_AUTHORITY))))
        {
            if (!requireSource)
                _ = HasWindowsPublicationAuthority(plan, true);
            ValidateWindowsPublicationPaths(plan, requireSource);
        }
        if (requireSource)
        {
            RequireDirectory(plan.SourceRoot);
            if (plan.UsesStockArchiveSource && _fileSystem.Directory.EnumerateFileSystemEntries(plan.SourceRoot).Any())
                throw new InvalidDataException("Archive-backed staging requires an empty owned source directory.");
        }
        if (plan.HasArchive && Overlaps(plan.InstallRoot, plan.Archive.Path) &&
            !_pathIdentity(plan.Archive.Path).Equals(_pathIdentity(plan.InstallRoot) + _fileSystem.Path.DirectorySeparatorChar + "uninstall.zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only immutable uninstall.zip may occupy the installation root.");
    }

    private FileSystemStream AcquireLock(InstallTransactionPlan plan)
    {
        string path = At(plan.InstallRoot, LOCK_NAME);
        Safe(path);
        // Never truncate a preexisting lock. Nonempty user files are a reserved-name conflict.
        FileSystemStream stream = _fileSystem.FileStream.New(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length != 0)
        {
            stream.Dispose();
            throw new InvalidDataException("The installation lock path contains unknown bytes.");
        }
        return stream;
    }

    private FileSystemStream OpenVerifiedArchive(InstallTransactionPlan plan, CancellationToken ct) =>
        OpenVerifiedArchive(plan, ct, null, out _);

    private FileSystemStream OpenVerifiedArchive(InstallTransactionPlan plan, CancellationToken ct,
        StockArchive? stock, out SafeFileHandle? original)
    {
        Safe(plan.Archive.Path);
        original = null;
        FileSystemStream stream = stock is null
            ? _fileSystem.FileStream.New(plan.Archive.Path, FileMode.Open, FileAccess.Read, FileShare.Read)
            : stock.OpenVerificationInput(plan.Archive.Path, plan.Stock, BUFFER_BYTES, out original, asynchronous: false);
        try
        {
            using (InstallProgressClock.TrackActivity(InstallProgressMessages.CheckingZipIntegrity))
            using (RecipePerformance.Measure("install-open-archive-hash"))
                VerifyStream(stream, null, plan.Archive, ct);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private StockArchive.PinnedEntries OpenStockEntries(InstallTransactionPlan plan, Stream archive, CancellationToken ct) =>
        new StockArchive(_fileSystem, new ZipFileService(_fileSystem)).OpenPinnedEntries(archive, plan.Stock, ct);

    private FileSystemStream OpenFileSource(string source, StablePathListings? listings = null)
    {
        Safe(source, listings);
        return _fileSystem.FileStream.New(source, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private void CopyVerified(string source, string destination, StockBaselineFile file, CancellationToken ct, string name,
        string? windowsSecuritySource = null, (InstallTransactionPlan Plan, int Index)? windowsSibling = null)
    {
        using FileSystemStream input = OpenFileSource(source);
        CopyVerified(input, destination, file, ct, name, windowsSecuritySource, windowsSibling);
    }

    private void CopyVerified(Stream input, string destination, StockBaselineFile file, CancellationToken ct, string name,
        string? windowsSecuritySource = null, (InstallTransactionPlan Plan, int Index)? windowsSibling = null)
    {
        if (IsNativeWindows && windowsSecuritySource is not null)
        {
            CopyWindowsSecurityVerified(input, destination, file, ct, name, windowsSecuritySource, windowsSibling);
            return;
        }
        CopyAndFlush(input, destination, file, ct, name);
        RequireMatch(destination, file);
    }

    private void CopyAndFlush(Stream input, string destination, StockBaselineFile file, CancellationToken ct, string name)
    {
        Safe(destination);
        Mutate($"{name}:open", () =>
        {
            using FileSystemStream output = _fileSystem.FileStream.New(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            VerifyStream(input, output, file, ct, name);
            Mutate($"{name}:flush", () => output.Flush(true));
        });
        SetLinuxMode(destination, file.UnixMode);
        FlushParent(destination);
    }

    private void ValidateRollbackCandidate(string candidate, string undo, StockBaselineFile old)
    {
        Safe(candidate);
        if (!Exists(candidate))
            return;
        using FileSystemStream original = OpenFileSource(undo);
        ValidateRollbackCandidate(candidate, original, old);
    }

    private void ValidateRollbackCandidate(string candidate, Stream original, StockBaselineFile old)
    {
        Safe(candidate);
        if (!Exists(candidate))
            return;
        using FileSystemStream partial = _fileSystem.FileStream.New(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (partial.Length > old.Length)
            throw new InvalidDataException("Rollback candidate exceeds the verified original length.");
        byte[] candidateBytes = new byte[BUFFER_BYTES];
        byte[] originalBytes = new byte[BUFFER_BYTES];
        long remaining = partial.Length;
        while (remaining > 0)
        {
            int count = (int)Math.Min(remaining, BUFFER_BYTES);
            partial.ReadExactly(candidateBytes.AsSpan(0, count));
            original.ReadExactly(originalBytes.AsSpan(0, count));
            if (!candidateBytes.AsSpan(0, count).SequenceEqual(originalBytes.AsSpan(0, count)))
                throw new InvalidDataException("Rollback candidate is not an interrupted prefix of verified undo. Evidence retained.");
            remaining -= count;
        }
    }

    private void VerifyStream(Stream input, Stream? output, StockBaselineFile file, CancellationToken ct, string name = "verify")
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BUFFER_BYTES);
        try
        {
            long remaining = file.Length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, (int)Math.Min(remaining, BUFFER_BYTES));
                if (read == 0)
                    throw new InvalidDataException($"Truncated content at '{file.Path}'.");
                hash.AppendData(buffer, 0, read);
                if (output is not null)
                    Mutate($"{name}:write", () => output.Write(buffer, 0, read));
                remaining -= read;
            }
            if (input.ReadByte() != -1 || Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
                throw new InvalidDataException($"Unexpected bytes at '{file.Path}'.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool Matches(string path, StockBaselineFile file, StablePathListings? listings = null, ulong? expectedMount = null,
        FileWorkProgress.WorkItem item = default)
    {
        Safe(path, listings, expectedMount: expectedMount);
        if (!_fileSystem.File.Exists(path))
            return false;
        // Buffer the hash reader's small reads without allocating a large buffer for small files.
        int bufferSize = (int)Math.Clamp(file.Length, 4096, HASH_BUFFER_BYTES);
        using FileSystemStream stream = _fileSystem.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize, FileOptions.SequentialScan);
        if (stream.Length != file.Length)
            return false;
        return Convert.ToHexString(SHA256.HashData(item.TrackFile(stream, file.Length))) == file.Sha256 &&
            (!IsNativeLinux || file.UnixMode is null || StockArchive.LinuxModeMatches(path, file.UnixMode.Value));
    }

    private void RequireMatch(string path, StockBaselineFile file, StablePathListings? listings = null)
    {
        if (!Matches(path, file, listings))
            throw UnexpectedFileBytes(path);
    }

    private static InvalidDataException UnexpectedFileBytes(string path) =>
        new($"Expected bytes are absent or changed at '{path}'.");

    private void RequireAbsent(string path, StablePathListings? listings = null)
    {
        Safe(path, listings, useListedAbsence: listings is not null);
        if (Exists(path))
            throw new InvalidDataException($"An unowned or conflicting path already exists: '{path}'.");
    }

    private void RequireDirectory(string path, ulong? expectedMount = null)
    {
        Safe(path, expectedMount: expectedMount);
        if (!_fileSystem.Directory.Exists(path))
            throw new InvalidDataException($"Expected directory is absent: '{path}'.");
    }

    private bool Exists(string path) => _fileSystem.File.Exists(path) || _fileSystem.Directory.Exists(path);

    private void WriteNew(string path, byte[] bytes, string name)
    {
        Safe(path);
        Mutate($"{name}:open", () =>
        {
            using FileSystemStream stream = _fileSystem.FileStream.New(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Mutate($"{name}:write", () => stream.Write(bytes));
            Mutate($"{name}:flush", () => stream.Flush(true));
        });
        FlushParent(path);
    }

    private void AppendState(InstallTransactionPlan plan, string state)
    {
        string path = Work(plan, "journal");
        var journal = ReadJournal(plan, "journal", "preparing");
        byte[] bytes = StateRecord(plan, state, IsNativeWindows && plan.UsesStockArchiveSource ? 2 : 1);
        if (journal.Bytes.Length != journal.CompleteLength ||
            (journal.Bytes.Length != 0 && journal.Bytes[0] != bytes[0]) ||
            (journal.CompleteLength == 0 ? state != "preparing" : !AllowedTransition(journal.State, state)))
            throw new InvalidDataException($"Invalid or incomplete journal transition to '{state}'.");
        Safe(path);
        Mutate($"journal-{state}:open", () =>
        {
            using FileSystemStream stream = _fileSystem.FileStream.New(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (stream.Length + bytes.Length > JOURNAL_MAX_BYTES)
                throw new InvalidDataException("Journal byte budget exceeded.");
            stream.Seek(0, SeekOrigin.End);
            Mutate($"journal-{state}:write", () => stream.Write(bytes));
            Mutate($"journal-{state}:flush", () => stream.Flush(true));
        });
        FlushParent(path);
    }

    private string ReadState(InstallTransactionPlan plan)
        => ReadJournal(plan, "journal", "preparing").State;

    private static byte[] StateRecord(InstallTransactionPlan plan, string state, int version = 1)
    {
        string payload = $"{version}|{plan.GetDigest()}|{state}";
        return Encoding.ASCII.GetBytes($"{payload}|{Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(payload)))}\n");
    }

    private byte[] JournalRecord(InstallTransactionPlan plan, string name, string state)
    {
        if (name != "recovery" || state != "rollingback")
            return StateRecord(plan, state);

        // Bind the observed set to rollback intent. Losing it cannot turn a modern
        // journal into one from a launcher that never recorded additions.
        string path = Work(plan, ROLLBACK_ADDITIONS);
        Safe(path);
        if (!Exists(path))
            return StateRecord(plan, state);
        byte[] bytes = ReadBounded(path, ROLLBACK_ADDITIONS_MAX_BYTES);
        _ = ReadRollbackAdditions(plan, bytes);
        return StateRecord(plan, $"{state}:{Convert.ToHexString(SHA256.HashData(bytes))}", version: 2);
    }

    private (string State, byte[] Bytes, int CompleteLength, bool ConsumesSource, bool Exists) ReadJournal(InstallTransactionPlan plan,
        string name, string firstState)
    {
        string path = Work(plan, name);
        Safe(path);
        bool exists = _fileSystem.File.Exists(path);
        if (!exists && _fileSystem.Directory.Exists(path))
            throw new InvalidDataException("A journal path is not a regular file.");
        byte[] bytes = exists ? ReadBounded(path, JOURNAL_MAX_BYTES) : [];
        // Windows archive plans predate the change in rename order. Bind it to every install
        // record so losing a separate ownership marker cannot select the old two-copy rules.
        bool archiveV2 = name == "journal" && IsNativeWindows && plan.UsesStockArchiveSource &&
            bytes.Length != 0 && bytes[0] == '2';
        string previous = name == "journal" ? "preparing" : "";
        int offset = 0;
        while (offset < bytes.Length)
        {
            string[] nextStates = offset == 0 ? [firstState] : NextStates(previous, name == "recovery");
            int newline = Array.IndexOf(bytes, (byte)'\n', offset);
            int length = newline < 0 ? bytes.Length - offset : newline - offset + 1;
            string? matched = null;
            foreach (string next in nextStates)
            {
                byte[] expected = archiveV2 ? StateRecord(plan, next, version: 2) : JournalRecord(plan, name, next);
                if ((newline < 0 ? length < expected.Length : length == expected.Length) &&
                    bytes.AsSpan(offset, length).SequenceEqual(expected.AsSpan(0, length)))
                {
                    matched = next;
                    break;
                }
            }
            if (matched is null)
                throw new InvalidDataException("Corrupt, foreign or illegally ordered journal record. Evidence retained.");
            if (newline < 0)
                break;
            previous = matched;
            offset += length;
        }
        bool consumesSource = name == "journal" && (plan.UsesDirectPublication || archiveV2);
        if (consumesSource && previous != "preparing" && !HasWindowsSiblingAuthority(plan))
            throw new InvalidDataException("Publication requires complete Windows v2 ownership. Evidence retained.");
        return (previous, bytes, offset, consumesSource, exists);
    }

    private static string[] NextStates(string state, bool recovery)
        => recovery ? state switch
        {
            "aborting" => ["aborted"],
            "rollingback" => ["rolledback"],
            _ => []
        } : state switch
        {
            "preparing" => ["preparing", "prepared"],
            "prepared" => ["mutating", "rollingback"],
            "mutating" => ["committed", "rollingback"],
            "rollingback" => ["rolledback"],
            _ => []
        };

    private void AppendRecovery(InstallTransactionPlan plan, string state, string firstState)
    {
        var journal = ReadJournal(plan, "recovery", firstState);
        if (journal.State == state && journal.CompleteLength == journal.Bytes.Length)
            return;
        if (!(journal.CompleteLength == 0 ? state == firstState : NextStates(journal.State, true).Contains(state)))
            throw new InvalidDataException("Invalid recovery journal transition.");
        byte[] record = JournalRecord(plan, "recovery", state);
        int partialLength = journal.Bytes.Length - journal.CompleteLength;
        if (partialLength >= record.Length ||
            !journal.Bytes.AsSpan(journal.CompleteLength).SequenceEqual(record.AsSpan(0, partialLength)))
            throw new InvalidDataException("Incomplete recovery record conflicts with the verified outcome.");
        // Complete only the exact own prefix. The original installation journal is never rewritten.
        AppendExpected(Work(plan, "recovery"), journal.Bytes, record[partialLength..], $"recovery-{state}", JOURNAL_MAX_BYTES);
    }

    private void AppendExpected(string path, byte[] previous, byte[] suffix, string name, int limit)
    {
        Safe(path);
        Mutate($"{name}:open", () =>
        {
            using FileSystemStream stream = _fileSystem.FileStream.New(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length != previous.Length || stream.Length + suffix.Length > limit)
                throw new InvalidDataException("Publication length differs from verified evidence.");
            byte[] actual = new byte[previous.Length];
            stream.ReadExactly(actual);
            if (!actual.SequenceEqual(previous))
                throw new InvalidDataException("Publication changed after reconciliation.");
            Mutate($"{name}:write", () => stream.Write(suffix));
            Mutate($"{name}:flush", () => stream.Flush(true));
        });
        FlushParent(path);
    }

    private static bool AllowedTransition(string old, string next)
        => (old == "preparing" && next is "preparing" or "prepared") ||
           (old == "prepared" && next is "mutating" or "rollingback") ||
           (old == "mutating" && next is "committed" or "rollingback") ||
           (old == "rollingback" && next == "rolledback");

    private void CheckActive(InstallTransactionPlan plan)
    {
        string path = Active(plan);
        Safe(path);
        if (Exists(path))
            RequireBytes(path, Encoding.ASCII.GetBytes(plan.GetDigest()), 64);
        else if (ReadState(plan) is "prepared" or "mutating" or "rollingback" &&
                 ReadJournal(plan, "recovery", "rollingback").State != "rolledback")
            throw new InvalidDataException("Active transaction marker is missing. Recovery authority is ambiguous.");
    }

    private void ClearActive(InstallTransactionPlan plan)
    {
        CheckActive(plan);
        if (Exists(Active(plan)))
            Mutate("clear-active", () =>
            {
                _fileSystem.File.Delete(Active(plan));
                FlushParent(Active(plan));
            });
    }

    private bool EnsureRecoveryPlan(InstallTransactionPlan plan)
    {
        byte[] expectedPlan = plan.ToJson();
        byte[] expectedMarker = Encoding.ASCII.GetBytes(plan.GetDigest());
        if (!Exists(plan.TransactionRoot))
        {
            VerifyInitial(plan, CancellationToken.None);
            if (!Exists(Active(plan)))
                return false;
            byte[] marker = ReadBounded(Active(plan), expectedMarker.Length);
            RequirePrefix(marker, expectedMarker);
            AppendExpected(Active(plan), marker, expectedMarker[marker.Length..], "complete-active", expectedMarker.Length);
            Mutate("create-work", () => CreateDirectory(plan.TransactionRoot));
        }
        RequireDirectory(plan.TransactionRoot);
        string path = Work(plan, "plan.json");
        Safe(path);
        byte[] actual = _fileSystem.File.Exists(path) ? ReadBounded(path, 48 * 1024 * 1024) : [];
        if (actual.SequenceEqual(expectedPlan))
        {
            // The earlier protocol wrote the full plan before opening the marker.
            if (Exists(Active(plan)))
            {
                byte[] marker = ReadBounded(Active(plan), expectedMarker.Length);
                if (!marker.SequenceEqual(expectedMarker))
                {
                    RequirePrefix(marker, expectedMarker);
                    RequireInitializationEntries(plan);
                    VerifyInitial(plan, CancellationToken.None);
                    AppendExpected(Active(plan), marker, expectedMarker[marker.Length..], "complete-active", expectedMarker.Length);
                }
            }
            return true;
        }
        // A full reservation binds this otherwise incomplete tree to the trusted caller plan.
        RequireBytes(Active(plan), expectedMarker, expectedMarker.Length);
        RequireInitializationEntries(plan);
        RequirePrefix(actual, expectedPlan);
        VerifyInitial(plan, CancellationToken.None);
        AppendExpected(path, actual, expectedPlan[actual.Length..], "complete-plan", 48 * 1024 * 1024);
        return true;
    }

    private void RequireInitializationEntries(InstallTransactionPlan plan)
    {
        foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(plan.TransactionRoot))
        {
            Safe(entry);
            if (entry != Work(plan, "plan.json") || !_fileSystem.File.Exists(entry))
                throw new InvalidDataException("Incomplete initialization contains unrelated work. Evidence retained.");
        }
    }

    private static void RequirePrefix(byte[] actual, byte[] expected)
    {
        if (actual.Length > expected.Length || !actual.AsSpan().SequenceEqual(expected.AsSpan(0, actual.Length)))
            throw new InvalidDataException("Incomplete publication is not an exact prefix of trusted intent.");
    }

    private sealed class PreparationTargetSource(InstallTransactionEngine engine, InstallTransactionPlan plan,
        FileSystemStream? heldArchive) : IDisposable
    {
        private FileSystemStream? _archive;
        private StockArchive.PinnedEntries? _entries;

        internal Stream Open(StockBaselineFile file)
        {
            if (!plan.UsesStockArchiveSource)
            {
                string path = engine.At(plan.SourceRoot, file.Path);
                engine.RequireMatch(path, file);
                return engine.OpenFileSource(path);
            }
            // Preparation recovery needs archive bytes only when a partial target prefix exists.
            if (_entries is null)
            {
                // Cancellation still owns the original ZIP even if its name has changed. Only
                // native Windows enforces write exclusion for the lifetime of this read handle.
                if (heldArchive is null)
                    _archive = engine.OpenVerifiedArchive(plan, CancellationToken.None);
                else if (!engine.IsNativeWindows)
                {
                    heldArchive.Position = 0;
                    engine.VerifyStream(heldArchive, null, plan.Archive, CancellationToken.None);
                }
                _entries = engine.OpenStockEntries(plan, heldArchive ?? _archive!, CancellationToken.None);
            }
            return _entries.Open(file);
        }

        public void Dispose()
        {
            _entries?.Dispose();
            _archive?.Dispose();
        }
    }

    private void ValidatePreparation(InstallTransactionPlan plan, Func<StockBaselineFile, Stream> openTarget)
    {
        // Never recursively delete a caller-controlled tree. Only fixed owned names are eligible.
        foreach (string directory in new[] { "target", "undo", "removed", "rollback" })
        {
            string path = Work(plan, directory);
            Safe(path);
            if (!_fileSystem.Directory.Exists(path))
                continue;
            int count = directory switch
            {
                "target" => plan.Target.Files.Count,
                "undo" => plan.Current.Files.Count,
                _ => 0
            };
            var allowed = Enumerable.Range(0, count).Where(index => directory == "target"
                    ? plan.RequiresTargetBlob(plan.Target.Files[index]) : plan.RequiresUndoBlob(plan.Current.Files[index]))
                .ToDictionary(index => Blob(plan, directory, index),
                index => index, StringComparer.Ordinal);
            foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(path))
            {
                Safe(entry);
                if (!allowed.TryGetValue(entry, out int index) || !_fileSystem.File.Exists(entry))
                    throw new InvalidDataException("Unknown preparation data retained.");
                StockBaselineFile file = directory == "target" ? plan.Target.Files[index] : plan.Current.Files[index];
                if (directory == "target" && plan.MovesSourceFile(file))
                {
                    RequireAbsent(At(plan.SourceRoot, file.Path));
                    RequireMatch(entry, file);
                    continue;
                }
                if (Matches(entry, file))
                    continue;
                if (directory == "target")
                {
                    using Stream original = openTarget(file);
                    ValidateRollbackCandidate(entry, original, file);
                }
                else
                {
                    string original = At(plan.InstallRoot, file.Path);
                    RequireMatch(original, file);
                    ValidateRollbackCandidate(entry, original, file);
                }
            }
        }
        foreach (string entry in _fileSystem.Directory.EnumerateFileSystemEntries(plan.TransactionRoot))
        {
            Safe(entry);
            string name = _fileSystem.Path.GetFileName(entry);
            bool directory = new[] { "target", "undo", "removed", "rollback" }.Contains(name, StringComparer.Ordinal);
            bool metadata = new[] { "plan.json", "journal", "recovery" }.Contains(name, StringComparer.Ordinal) ||
                (IsNativeWindows && name is WINDOWS_PUBLICATION_AUTHORITY or WINDOWS_SIBLING_AUTHORITY);
            if (directory ? !_fileSystem.Directory.Exists(entry) : !metadata || !_fileSystem.File.Exists(entry))
                throw new InvalidDataException("Unknown transaction data retained.");
        }
    }

    private void CleanupPreparation(InstallTransactionPlan plan, Func<StockBaselineFile, Stream> openTarget)
    {
        CleanupWindowsSecurityCandidates(plan, true, openTarget);
        for (int index = 0; index < plan.Target.Files.Count; index++)
        {
            StockBaselineFile file = plan.Target.Files[index];
            if (plan.UsesDirectPublication || !plan.MovesSourceFile(file))
                continue;
            string staged = Blob(plan, "target", index);
            if (Exists(staged))
                Mutate($"cleanup-moved-stage-{index}", () => MoveVerifiedFile(staged, At(plan.SourceRoot, file.Path), file));
        }
        using var audit = TrackCleanup("transaction-payload", plan.TransactionRoot);
        foreach (string directory in new[] { "target", "undo", "removed", "rollback" })
        {
            string path = Work(plan, directory);
            if (!_fileSystem.Directory.Exists(path))
                continue;
            foreach (string file in _fileSystem.Directory.EnumerateFiles(path).ToArray())
            {
                Mutate("cleanup-prepared-file", () =>
                {
                    // A staging interruption can leave a shorter file than the manifest describes.
                    long? length = audit.StartFile(_fileSystem, file);
                    _fileSystem.File.Delete(file);
                    audit.Removed(length);
                });
            }
            Mutate("cleanup-prepared-directory", () => _fileSystem.Directory.Delete(path, false));
        }
        audit.Complete = true;
        // Plan and both journals remain as ownership evidence for every later recovery call.
    }

    private void RequireBytes(string path, byte[] expected, int limit)
    {
        Safe(path);
        if (!_fileSystem.File.Exists(path) || !ReadBounded(path, limit).SequenceEqual(expected))
            throw new InvalidDataException("Disk intent differs from the independently supplied plan.");
    }

    private byte[] ReadBounded(string path, int limit)
    {
        using FileSystemStream stream = _fileSystem.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > limit)
            throw new InvalidDataException("Metadata byte budget exceeded.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private string DiskPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!_fileSystem.Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("Only absolute local-volume disk paths are supported.");
        string full = _fileSystem.Path.TrimEndingDirectorySeparator(_fileSystem.Path.GetFullPath(path));
        if (full != path || path.Length > 32760)
            throw new InvalidDataException("Disk paths must be canonical, without traversal or trailing separators.");
        string root = _fileSystem.Path.GetPathRoot(full)!;
        if (full == _fileSystem.Path.TrimEndingDirectorySeparator(root))
            throw new InvalidDataException("A volume root cannot be an installation or transaction path.");
        foreach (string segment in full[root.Length..].Split(_fileSystem.Path.DirectorySeparatorChar))
        {
            StockBaselineManifest.ValidateSegment(segment);
        }
        return full;
    }

    private void RequireUnlistedPathAbsent(string parent, string path, bool readOnlyReference)
    {
        if (TryGetAttributes(path) is not null)
            throw new InvalidDataException($"An existing path is not explained by its enumerated name: '{path}'.");
        if (_fileSystem is RealFileSystem)
            ValidateNativePathIdentity(parent, readOnlyReference);
    }

    private void Safe(string path, StablePathListings? listings = null, bool useListedAbsence = false, bool readOnlyReference = false,
        ulong? expectedMount = null)
    {
        string root = _fileSystem.Path.GetPathRoot(path)!;
        string current = root;
        if ((_fileSystem.File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Reparse volume root is invalid.");
        foreach (string segment in path[root.Length..].Split(_fileSystem.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!_fileSystem.Directory.Exists(current))
                throw new InvalidDataException($"A path ancestor is a file: '{current}'.");
            string next = _fileSystem.Path.Combine(current, segment);
            FileAttributes attributes;
            bool listed = false;
            // A numbered work slot has no case variants. Native identity still rejects filesystem aliases.
            if (next == path && (IsNativeLinux || IsNativeWindows) && IsNumberedLeaf(segment))
            {
                if (TryGetAttributes(next) is not { } observed)
                {
                    ValidateNativePathIdentity(current, readOnlyReference);
                    return;
                }
                attributes = observed;
            }
            else if (listings is not null && listings.TryGetEntry(_fileSystem, current, segment, out string? entry, out listed))
            {
                if (entry != next)
                    throw new InvalidDataException($"Case alias or collision at '{next}'.");
                attributes = _fileSystem.File.GetAttributes(next);
            }
            else
            {
                if (listings is not null && listed && useListedAbsence)
                {
                    RequireUnlistedPathAbsent(current, next, readOnlyReference);
                    return;
                }
                if (!HasExactEntry(current, segment, next))
                {
                    RequireUnlistedPathAbsent(current, next, readOnlyReference);
                    return;
                }
                attributes = _fileSystem.File.GetAttributes(next);
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Reparse point at '{next}'.");
            // Ancestor streams outside participating roots are never changed or deleted.
            // Every managed directory is also validated as a leaf through its own contract entry.
            if (next == path)
            {
                if (_fileSystem is RealFileSystem)
                    ValidateNativePathIdentity(next, readOnlyReference, expectedMount);
                if (_validateFileStreams is not null)
                    _validateFileStreams(next);
                else if (!IsNativeLinux)
                    ValidateNativeFileStreams(next);
            }
            current = next;
        }
    }

    private bool HasExactEntry(string directory, string segment, string path)
    {
        if (UsesLinuxKernel && StockArchive.LinuxHasExactEntry(directory, segment, path) is { } exact)
            return exact;
        var matches = _fileSystem.Directory.EnumerateFileSystemEntries(directory)
            .Where(entry => _fileSystem.Path.GetFileName(entry).Equals(segment, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length > 1 || (matches.Length == 1 && matches[0] != path))
            throw new InvalidDataException($"Case alias or collision at '{path}'.");
        return matches.Length != 0;
    }

    private static bool IsNumberedLeaf(string name) => name.Length == 8 && name.All(char.IsAsciiDigit);

    private FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return _fileSystem.File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private string NativePathIdentity(string path) => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        ? WindowsPhysicalPathIdentity(path) : path;

    private bool Overlaps(string first, string second)
    {
        if (IsNativeLinux)
            return LinuxOverlaps(first, second);
        first = _pathIdentity(first);
        second = _pathIdentity(second);
        return first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
            first.StartsWith(second + _fileSystem.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            second.StartsWith(first + _fileSystem.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private string At(string root, string relative)
        => _fileSystem.Path.Combine(root, relative.Replace('/', _fileSystem.Path.DirectorySeparatorChar));

    private string Work(InstallTransactionPlan plan, string relative) => At(plan.TransactionRoot, relative);

    private string Blob(InstallTransactionPlan plan, string directory, int index) => Work(plan, $"{directory}/{index:D8}");

    private string Active(InstallTransactionPlan plan) => At(plan.InstallRoot, ACTIVE_NAME);

    private long? AvailableSpace(string path) => _fileSystem.DriveInfo.New(_fileSystem.Path.GetPathRoot(path)!).AvailableFreeSpace;

    private void Mutate(string name, Action action)
    {
        _operationBoundary?.Invoke(name, false);
        action();
        _operationBoundary?.Invoke(name, true);
    }
}
