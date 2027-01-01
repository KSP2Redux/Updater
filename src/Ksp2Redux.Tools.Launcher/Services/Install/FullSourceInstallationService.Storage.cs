using System.IO.Abstractions;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourceInstallationService
{
    // A saved published head remains evidence after later generations replace installation.json.
    private record RetirementAuthority(int FormatVersion, byte[] PublishedHead, string OperationSha256,
        string PlanSha256, byte[] Source, bool EngineStorageWasAbsent);
    private record PreparingSourceRetirement(int FormatVersion, string OperationSha256, string SourceSha256);
    private record PendingPayloadRetirement(InstallTransactionPlan Plan, InstallTransactionResult Result,
        StockBaselineManifest Source, string AuthorityDigest, bool EngineStorageWasAbsent, bool GenerationJustVerified);

    private bool CanRetirePayloads => _os.IsWindows() || (_os.IsNativeUnix() && _fs is RealFileSystem);

    /// <inheritdoc />
    public async Task<bool> RetireCompletedPayloadsAsync(Guid installationId, CancellationToken ct)
    {
        if (!CanRetirePayloads)
            throw new PlatformNotSupportedException("Terminal payload retirement requires a verified Windows, Linux or Apple Silicon macOS host.");
        if (_cleanup is not null)
            await _cleanup.ForInstallation(installationId).WaitAsync(ct).ConfigureAwait(false);
        Ksp2InstallEntry entry = Entry(installationId);
        using FileSystemStream lease = Lock(entry);
        EnsureMutationAllowed(entry);
        return RetireCompletedPayloadsLocked(entry, ct);
    }

    internal async Task QueueStartupPayloadRetirementAsync(Task startup)
    {
        // Startup reads the installation identity under the same coordinator lock.
        await startup;
        if (_preparation is FullSourcePreparationService owner)
        {
            try { await owner.SweepAbandonedStagesAsync().ConfigureAwait(false); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _log.Warn($"Preparation cache cleanup will be retried. {failure.Message}");
            }
        }
        QueueUnfinishedPayloadRetirement();
    }

    internal void QueueUnfinishedPayloadRetirement()
    {
        if (_cleanup is null || !CanRetirePayloads)
            return;
        foreach (Guid id in _configuration.Config.Ksp2Installs.Select(entry => entry.Id).ToArray())
        {
            _cleanup.Enqueue(id, () =>
            {
                var entry = _configuration.Config.Ksp2Installs.SingleOrDefault(profile => profile.Id == id);
                if (entry is null || !Exists(ProfileCatalogDirectory(id)) || HasPendingLegacyUpgrade(id) || !Exists(HeadPath(entry)))
                    return;
                PendingPayloadRetirement? pending;
                using (Lock(entry))
                {
                    Catalog? head = ReadCatalog(entry);
                    if (head is not { Pending: null })
                        return;
                    RetirePreparingSourcesLocked(entry, head, CancellationToken.None);
                    if (head.LastTransaction is not { } last ||
                        (head.BackupToRemove is null && HasFinishedPayloadRetirement(entry, last)))
                        return;
                    pending = PreparePayloadRetirementLocked(entry, head, CancellationToken.None);
                }
                if (pending is not null)
                    CompletePayloadRetirement(pending, CancellationToken.None);
            });
        }
    }

    private bool HasFinishedPayloadRetirement(Ksp2InstallEntry entry, Guid transactionId)
    {
        string work = WorkRoot(entry, transactionId);
        string complete = At(work, "payload-retirement.complete");
        _engine.ValidateControlledPath(complete);
        if (!_fs.File.Exists(complete) || _fs.FileInfo.New(complete).Length != 64)
            return false;
        // A torn completion is retried. A full-size receipt only skips startup work if no payload remains.
        return !Exists(SourceRoot(entry, transactionId)) &&
            new[] { "target", "undo", "removed", "rollback" }.All(path => !Exists(At(work, path)));
    }

    private bool RetireCompletedPayloadsLocked(Ksp2InstallEntry entry, CancellationToken ct, bool generationJustVerified = false,
        Action<LogMessage>? progress = null, bool retainDamagedAdditions = false, InstallTransactionEngine.ReadPins? removalPins = null)
    {
        Catalog? catalog = ReadCatalog(entry);
        PendingPayloadRetirement? pending = PreparePayloadRetirementLocked(entry, catalog, ct, generationJustVerified);
        bool retired = false;
        if (pending is not null)
        {
            EnsureMutationAllowed(entry);
            retired = CompletePayloadRetirement(pending, ct, progress, retainDamagedAdditions, removalPins);
        }
        if (catalog is not null)
            RetirePreparingSourcesLocked(entry, catalog, ct);
        return retired;
    }

    private PendingPayloadRetirement? PreparePayloadRetirementLocked(Ksp2InstallEntry entry, CancellationToken ct,
        bool generationJustVerified = false) => PreparePayloadRetirementLocked(entry, ReadCatalog(entry), ct, generationJustVerified);

    private PendingPayloadRetirement? PreparePayloadRetirementLocked(Ksp2InstallEntry entry, Catalog? catalog, CancellationToken ct,
        bool generationJustVerified = false)
    {
        if (catalog is null)
            return null;
        if (catalog.Pending is not null || Exists(_fs.Path.Combine(Root(entry), ".redux-transaction.active")))
            throw new IOException("Pending transaction authority prevents payload retirement. Evidence retained.");
        // Pin the final published catalog even if cleanup is the first call after a restart.
        catalog = FinishBackupRemoval(entry, catalog);
        if (catalog.ReleaseIdentityMigrationPending)
            return null;
        if (catalog.LastTransaction is not { } id || catalog.LastResult is not { } result)
            return null;
        Operation operation = Read<Operation>(OperationPath(entry, id));
        // A preparing operation never ran the engine. An earlier build's ready operation that was rolled back before the
        // engine started stays as it was written, and has no engine storage either.
        if (operation.Phase == "preparing" || (operation.Phase == "ready" && result == InstallTransactionResult.RolledBack))
            return null;
        if (operation.FormatVersion != FORMAT_VERSION || operation.TransactionId != id ||
            operation.InstallationId != entry.Id || operation.InstallRoot != Root(entry) ||
            operation.SourceRoot != SourceRoot(entry, id) || operation.WorkRoot != WorkRoot(entry, id) ||
            operation.Phase != "terminal" || operation.Result != result || (!operation.BackupOmitted && operation.Archive != catalog.Archive) ||
            (catalog.Archive is null && !operation.BackupOmitted) || operation.Current is null || operation.Target is null ||
            operation.ReleaseManifest is null || operation.ProtectedRoots is null)
            throw new InvalidDataException("Published head and terminal operation conflict. Payloads retained.");
        // An operation written before boot.config left every contract lists it in its contracts and its saved engine plan.
        // Retirement compares those exact bytes, so such an operation keeps its payloads and is left alone.
        if (new[] { operation.Current, operation.Target, operation.ReleaseManifest }.Any(bytes => !NormalizeContract(bytes).SequenceEqual(bytes)))
        {
            _log.Info($"Payload retirement was skipped for transaction {id:N}, which an earlier launcher build wrote.");
            return null;
        }
        _engine.ValidateControlledPath(operation.SourceRoot);
        _engine.ValidateControlledPath(operation.WorkRoot);
        foreach (Ksp2InstallEntry other in _configuration.Config.Ksp2Installs.Where(other => other.Id != entry.Id))
        {
            if (OverlapsProfile(operation.SourceRoot, other) || OverlapsProfile(operation.WorkRoot, other))
                throw Loc.Message("Install.Cleanup.OverlapsInstallation").ToException(message => new InvalidDataException(message));
        }
        StockBaselineManifest target = Manifest(operation.Target);
        StockBaselineManifest release = Manifest(operation.ReleaseManifest);
        if (operation.Release is { } identity)
        {
            ValidateIdentity(identity);
            if (identity.ManifestSha256 != Digest(release.ToJson()) || !operation.Target.SequenceEqual(operation.ReleaseManifest))
                throw new InvalidDataException("Terminal release differs from its independently authenticated contract.");
        }
        else if (!operation.Target.SequenceEqual(catalog.Stock))
        {
            throw new InvalidDataException("Terminal stock restoration differs from its original contract.");
        }
        if (result == InstallTransactionResult.Committed)
        {
            var retained = catalog.RetainedFiles.ToHashSet(StringComparer.Ordinal);
            var expected = new StockBaselineManifest(target.BaselineIdentity, target.Provenance,
                target.Files.Where(file => !retained.Contains(file.Path)), target.Directories,
                target.HasUnixMetadata ? target.UnixDirectoryModes : null);
            if (!expected.ToJson().SequenceEqual(catalog.Ownership) || catalog.Release != operation.Release)
                throw new InvalidDataException("Terminal generation was not durably published by this head.");
        }
        // A completed receipt grants no further deletion. Later user drift still needs explicit repair.
        if (!generationJustVerified && !Exists(_fs.Path.Combine(operation.WorkRoot, "payload-retirement.complete")))
        {
            StockBaselineManifest published = Manifest(catalog.Ownership);
            StockBaselineManifest observed = result == InstallTransactionResult.Committed ? published : Manifest(operation.Current);
            var knownFiles = published.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            var knownDirectories = published.Directories.ToHashSet(StringComparer.Ordinal);
            if (result == InstallTransactionResult.RolledBack &&
                ((!operation.IsRepair && !operation.Current.SequenceEqual(catalog.Ownership)) ||
                    observed.Files.Any(file => !knownFiles.Contains(file.Path)) ||
                    observed.Directories.Any(path => !knownDirectories.Contains(path))))
                throw new InvalidDataException("Rolled-back observation escaped published ownership.");
            VerifyTree(Root(entry), observed, ct);
        }
        string planPath = _fs.Path.Combine(operation.WorkRoot, "plan.json");
        _engine.ValidateControlledPath(planPath);
        string receipt = _fs.Path.Combine(CatalogRoot(entry), $"{id:N}-retirement.json");
        RetirementAuthority? persisted = Exists(receipt) ? Read<RetirementAuthority>(receipt) : null;
        bool storageWasAbsent = persisted?.EngineStorageWasAbsent ?? !Exists(operation.WorkRoot);
        byte[] planBytes;
        InstallTransactionPlan plan;
        if (storageWasAbsent)
        {
            if (result != InstallTransactionResult.RolledBack)
                throw new InvalidDataException("Committed engine storage is absent. Payloads retained.");
            plan = BuildPlan(entry, catalog, operation);
            planBytes = plan.ToJson();
        }
        else
        {
            using (FileSystemStream input = _fs.FileStream.New(planPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length > 48 * 1024 * 1024)
                    throw new InvalidDataException("Terminal plan exceeds its metadata budget.");
                planBytes = new byte[checked((int)input.Length)];
                input.ReadExactly(planBytes);
            }
            // Disk metadata supplies only the two original exclusion lists. Every other field is rebuilt
            // from catalog and operation authority, then the entire canonical plan must match exactly.
            using JsonDocument saved = JsonDocument.Parse(planBytes);
            string[] retainedFiles = ReadPlanPaths(saved.RootElement, "retainedUnownedFiles");
            string[] unownedDirectories = ReadPlanPaths(saved.RootElement, "existingUnownedDirectories");
            plan = new InstallTransactionPlan(id, Root(entry), operation.SourceRoot, operation.WorkRoot,
                Manifest(operation.Current), target, Manifest(catalog.Stock), operation.Archive,
                retainedFiles, unownedDirectories, operation.ProtectedRoots, operation.ChangedFileStaging,
                operation.StockArchiveSource, operation.MovedFileUndo, operation.OwnedSourceStaging, operation.BackupOmitted,
                operation.DirectPublication);
        }
        if (Digest(planBytes) != operation.PlanDigest)
            throw new InvalidDataException("Terminal plan differs from the independently saved operation pin.");
        if (!planBytes.SequenceEqual(plan.ToJson()))
            throw new InvalidDataException("Terminal plan escaped its independently retained contracts.");
        StockBaselineManifest source = SourceContract(catalog, operation);
        if (catalog.RetentionPolicy == LEGACY_RETENTION)
        {
            Catalog previous = catalog;
            catalog = catalog with { RetentionPolicy = RETENTION };
            Write(HeadPath(entry), catalog, "catalog-retention", previous);
        }
        // Acknowledging the separate boot settings restore does not change the owned generation.
        Catalog publishedHead = catalog with { StockBootConfigRestore = null };
        byte[] headBytes = JsonSerializer.SerializeToUtf8Bytes(publishedHead, JSON_OPTIONS);
        if (result == InstallTransactionResult.Committed && operation.BackupOmitted && catalog.BackupOmitted &&
            persisted?.PublishedHead is { } savedHead && !savedHead.AsSpan().SequenceEqual(headBytes))
        {
            // A preview could record the head before finishing backup removal. Reproduce only that
            // field for the exact receipt comparison. It never authorizes deletion of a live ZIP.
            StockBaselineFile? pin;
            try
            {
                pin = JsonSerializer.Deserialize<Catalog>(savedHead, JSON_OPTIONS)?.BackupToRemove;
            }
            catch (JsonException failure)
            {
                throw new InvalidDataException("The retirement receipt has an unreadable catalog.", failure);
            }
            if (pin is not null)
            {
                ValidateArchiveReference(entry, pin);
                headBytes = JsonSerializer.SerializeToUtf8Bytes(publishedHead with { BackupToRemove = pin }, JSON_OPTIONS);
            }
        }
        var authority = new RetirementAuthority(1, headBytes,
            Digest(JsonSerializer.SerializeToUtf8Bytes(operation, JSON_OPTIONS)), plan.GetDigest(), source.ToJson(), storageWasAbsent);
        bool fresh = generationJustVerified && persisted is null;
        if (persisted is null)
            Write(receipt, authority, "retirement-authority");
        persisted = Read<RetirementAuthority>(receipt);
        if (!JsonSerializer.SerializeToUtf8Bytes(persisted, JSON_OPTIONS)
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(authority, JSON_OPTIONS)))
            throw new InvalidDataException("Retirement authority conflicts with its published head. Evidence retained.");
        return new PendingPayloadRetirement(plan, result, source,
            Digest(JsonSerializer.SerializeToUtf8Bytes(authority, JSON_OPTIONS)), storageWasAbsent, fresh);
    }

    private void RetirePreparingSourcesLocked(Ksp2InstallEntry entry, Catalog catalog, CancellationToken ct)
    {
        if (!CanRetirePayloads || catalog.Pending is not null ||
            Exists(At(catalog.InstallRoot, ".redux-transaction.active")) || !_fs.Directory.Exists(catalog.StorageRoot))
            return;

        foreach (string source in _fs.Directory.EnumerateDirectories(catalog.StorageRoot, "*-source"))
        {
            ct.ThrowIfCancellationRequested();
            string name = _fs.Path.GetFileName(source);
            if (name.Length != 39 || !name.EndsWith("-source", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(0, 32), "N", out Guid id) || id == Guid.Empty)
                continue;
            try
            {
                RetirePreparingSource(entry, catalog, id, source, ct);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _log.Warn($"Preparation source cleanup retained transaction {id:N}: {failure.Message}");
            }
        }
    }

    private void RetirePreparingSource(Ksp2InstallEntry entry, Catalog catalog, Guid id, string source, CancellationToken ct)
    {
        string metadata = OperationPath(entry, id);
        string receipt = At(CatalogRoot(entry), $"{id:N}-preparing-source-retired.json");
        if (source != SourceRoot(entry, id) || !Exists(metadata) || Exists(receipt) ||
            (catalog.LastTransaction == id && catalog.LastResult != InstallTransactionResult.RolledBack))
            return;
        if (_configuration.Config.Ksp2Installs.Any(profile => OverlapsProfile(source, profile)))
            throw new InvalidDataException("A configured installation overlaps the preparation source. Payloads retained.");

        Operation operation = Read<Operation>(metadata);
        // A source is created only after its operation is pending. If it is no longer pending and
        // the preparing journal and empty engine history agree, leaving preparation was never authorized.
        if (operation.Phase != "preparing" || operation.Result is not null || operation.PlanDigest is not null ||
            operation.FormatVersion != FORMAT_VERSION || operation.TransactionId != id || operation.InstallationId != entry.Id ||
            operation.InstallRoot != catalog.InstallRoot || operation.SourceRoot != source ||
            operation.WorkRoot != WorkRoot(entry, id) || operation.StockArchiveSource ||
            !IsManifestDigest(operation.PreviousDigest) ||
            operation.Target is null || operation.Current is null || operation.ReleaseManifest is null ||
            !operation.Target.SequenceEqual(operation.ReleaseManifest))
            return;

        _engine.ValidateControlledPath(operation.WorkRoot);
        if (Exists(operation.WorkRoot))
            return;
        if (operation.Release is { } release)
        {
            ValidateIdentity(release);
            if (Digest(operation.Target) != release.ManifestSha256)
                throw new InvalidDataException("The retained source has no matching release contract.");
        }
        else if (!operation.IsExternalStockRestore || !operation.Target.AsSpan().SequenceEqual(catalog.Stock))
        {
            // An external restore stages the complete original game from the recorded stock contract.
            return;
        }
        ValidateStaging(operation);
        StockBaselineManifest contract;
        try
        {
            contract = SourceContract(catalog, operation);
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException or FormatException or OverflowException or
                                        InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("The retained preparation source contract is unreadable. Evidence retained.", failure);
        }
        var retirement = new PreparingSourceRetirement(FORMAT_VERSION,
            Digest(JsonSerializer.SerializeToUtf8Bytes(operation, JSON_OPTIONS)), Digest(contract.ToJson()));
        // Publish the receipt once the payload is gone but the owned empty directory still exists.
        // An unrelated directory subsequently created at the old name cannot reacquire deletion authority.
        _engine.DiscardVerifiedSourceTree(source, contract, ct,
            beforeRemovingRoot: () => Write(receipt, retirement, "preparing-source-retired"));
        _log.Info($"Retired an unused preparation source for transaction {id:N}.");
    }

    private bool CompletePayloadRetirement(PendingPayloadRetirement pending, CancellationToken ct,
        Action<LogMessage>? progress = null, bool retainDamagedAdditions = false, InstallTransactionEngine.ReadPins? removalPins = null)
    {
        if (_cleanup is not null)
        {
            // Recheck after enqueue. Profile-root changes and queued work are admitted by the same gate.
            foreach (Ksp2InstallEntry profile in _configuration.Config.Ksp2Installs.ToArray())
            {
                if (OverlapsProfile(pending.Plan.SourceRoot, profile) || OverlapsProfile(pending.Plan.TransactionRoot, profile))
                    throw Loc.Message("Install.Cleanup.OverlapsInstallation").ToException(message => new InvalidDataException(message));
            }
        }
        // The published archive was verified against stock. The engine holds those exact bytes during deletion.
        if (!_engine.TryRetireTerminalPayloads(pending.Plan, pending.Result, pending.Source,
            pending.AuthorityDigest, ct, pending.EngineStorageWasAbsent,
            progress is null ? null : text => progress(InstallProgressLocalization.KnownMessage(text)), retainDamagedAdditions,
            pending.GenerationJustVerified, removalPins))
        {
            _log.Warn($"Verified rollback of {pending.Plan.TransactionId}. Retained the transaction because a private addition changed in '{pending.Plan.SourceRoot}'.");
            return false;
        }
        progress?.Invoke(Loc.Message("Install.Cleanup.Complete"));
        _log.Info($"Verified terminal payload retirement for transaction {pending.Plan.TransactionId}.");
        return true;
    }

    private static string[] ReadPlanPaths(JsonElement root, string property)
    {
        string[] paths = root.GetProperty(property).EnumerateArray().Select(value => value.GetString()
            ?? throw new InvalidDataException("Terminal plan exclusion is null.")).Take(100_001).ToArray();
        ValidatePaths(paths, property == "existingUnownedDirectories");
        return paths;
    }

    private static StockBaselineManifest SourceContract(Catalog catalog, Operation operation)
    {
        StockBaselineManifest target = Manifest(operation.Target);
        if (operation.StockArchiveSource || operation.IsStockRepair)
            return new StockBaselineManifest(target.BaselineIdentity, target.Provenance, []);
        if (!operation.SparseSourceStaging)
            return target;
        return ChangedSourceContract(target, Manifest(operation.Current), catalog.RetainedFiles);
    }

    private static StockBaselineManifest ChangedSourceContract(StockBaselineManifest target,
        StockBaselineManifest current, IEnumerable<string> retainedFiles)
    {
        var currentFiles = current.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var retained = retainedFiles.ToHashSet(StringComparer.Ordinal);
        return new StockBaselineManifest(target.BaselineIdentity, target.Provenance, target.Files.Where(file =>
                !retained.Contains(file.Path) && currentFiles.GetValueOrDefault(file.Path) != file),
            target.Directories, target.HasUnixMetadata ? target.UnixDirectoryModes : null);
    }
}
