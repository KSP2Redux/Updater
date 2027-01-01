using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourceInstallationService
{
    // Support reports can quote a previous check. Never use this observation to authorize a restore.
    private readonly ConcurrentDictionary<Guid, (StockBaselineFile Pin, bool Matched)> _lastArchiveChecks = new();

    internal string DescribeStockBackup(Guid installationId)
    {
        // Copying diagnostics must not reconcile a pending install or hash a multi-GB archive on the UI thread.
        var entry = Entry(installationId);
        var catalog = ReadCatalog(entry, persistMigration: false);
        if (catalog is null) return "unknown";
        if (catalog.Pending is not null || catalog.BackupToRemove is not null || IsCommittedStockHandoff(catalog))
            return "pending recovery";
        string path = At(Root(entry), "uninstall.zip");
        _engine.ValidateControlledPath(path);
        if (!Exists(path))
        {
            if (!catalog.BackupOmitted) return "missing";
            // A previous switch to a legacy build can leave an inactive archive beside the game.
            string retained = ReleasedStockArchivePath(entry, catalog.Stock);
            _engine.ValidateControlledPath(retained);
            return _fs.File.Exists(retained)
                ? "not kept for this install (separate archive found, contents unchecked)"
                : "not kept";
        }
        if (catalog.Archive is not { } archive) return "invalid (unrecorded archive)";
        if (_fs.FileInfo.New(path).Length != archive.Length) return "invalid (size mismatch)";
        if (_lastArchiveChecks.TryGetValue(installationId, out var check) && check.Pin == archive)
            return check.Matched ? "present (last checksum matched)" : "present (last checksum failed)";
        return "present (size matches, checksum unchecked)";
    }

    private Catalog FinishBackupRemoval(Ksp2InstallEntry entry, Catalog catalog, bool? confirmedStockBackup = null)
    {
        if (catalog.BackupToRemove is not { } archived)
            return catalog;
        EnsureMutationAllowed(entry);
        ValidateArchiveReference(entry, archived);
        if (Exists(archived.Path))
        {
            RequireBackupPin(archived, CancellationToken.None);
            // A previous launcher may have committed the release with an inferred opt-out.
            // Reattach its verified ZIP before startup recovery can discard it without consent.
            if (confirmedStockBackup ?? (entry.KeepStockBackup || !entry.StockBackupChoiceMade))
            {
                var retained = catalog with { Archive = archived, BackupOmitted = false, BackupToRemove = null };
                Write(HeadPath(entry), retained, "catalog-backup-retained", catalog);
                return retained;
            }
            _fs.File.Delete(archived.Path);
            StockArchive.FlushLinuxDirectory(_fs, Root(entry));
        }
        Catalog completed = catalog with { BackupToRemove = null };
        Write(HeadPath(entry), completed, "catalog-backup-removed", catalog);
        return completed;
    }

    private string RequireStockFolder(Ksp2InstallEntry entry, Catalog catalog, CancellationToken ct,
        (string Path, StockBaselineManifest Stock)? verifiedSource = null)
    {
        StockBaselineManifest stock = Manifest(catalog.Stock);
        string install = Root(entry);
        try
        {
            // Cleanup may retire old temporary copies before staging the selected original.
            if (entry.StockSourceFolder is { } folder && _fs.Directory.Exists(folder) && !Overlaps(folder, install) &&
                !Overlaps(folder, StorageRoot(entry)) && !Overlaps(folder, CatalogRoot(entry)))
            {
                // Archive creation hashes every input as it is added, including after a long preparation.
                if (verifiedSource is not { } prior || prior.Path != folder || !prior.Stock.ToJson().AsSpan().SequenceEqual(catalog.Stock))
                    VerifyTree(folder, stock, ct, externalStock: true);
                return folder;
            }
        }
        catch (Exception failure) when (FullSourcePreparationService.IsUnavailableStockSource(failure))
        {
            // A disconnected, unsafe or mismatched source can be replaced through the stock picker.
        }
        throw MissingStockSource(entry.Id, stock);
    }

    private InvalidDataException MissingStockSource(Guid id, StockBaselineManifest stock) =>
        FullSourcePreparationService.MissingStockSource(id, FullSourcePreparationService.OriginalStockDistribution(stock, _zip));

    private string PreservedBackupPath(Ksp2InstallEntry entry, StockBaselineFile original) =>
        _fs.Path.Combine(StorageRoot(entry), $"legacy-{original.Sha256}.zip");

    private string BackupCandidatePath(Ksp2InstallEntry entry, Guid operation) =>
        _fs.Path.Combine(StorageRoot(entry), $"{operation:N}-stock.zip");

    private void RequireBackupPin(StockBaselineFile expected, CancellationToken ct)
    {
        if (!BackupMatches(expected, ct))
            throw new InvalidDataException("Backup bytes differ from their independently saved archive pin. All evidence retained.");
    }

    private bool BackupMatches(StockBaselineFile expected, CancellationToken ct)
    {
        var phase = new InstallProgressMessage("Verifying the original game backup", "Install.Progress.VerifyingStockBackup");
        using var verification = new FileWorkProgress(phase, 1, expected.Length, showByteProgress: true);
        using var item = verification.BeginFile();
        StockBaselineFile actual = ObserveFile(expected.Path, expected.Path, ct, item: item);
        if (actual != expected)
            return false;
        item.Complete(actual.Length);
        return true;
    }

    private void ValidateRecoveryInputPaths(Ksp2InstallEntry entry, StockBaselineManifest stock)
    {
        foreach (string path in stock.Files.Select(file => file.Path).Concat(stock.Directories))
        {
            _engine.ValidateControlledPath(At(Root(entry), path));
        }
    }

    private async Task<StockBaselineFile> PrepareExistingBackupAsync(Ksp2InstallEntry entry, Catalog catalog, CancellationToken ct)
    {
        StockBaselineFile original = catalog.ExistingBackup!;
        Operation operation = ReadOperation(entry, catalog);
        string candidate = BackupCandidatePath(entry, operation.TransactionId);
        string preserved = PreservedBackupPath(entry, original);
        _engine.ValidateControlledPath(candidate);
        _engine.ValidateControlledPath(preserved);
        if (operation.Archive is not null || Exists(preserved))
            return CompletePendingBackupPromotion(entry, catalog, operation).Archive
                ?? throw new InvalidDataException("Existing backup promotion has no complete archive reference.");
        RequireBackupPin(original, ct);
        if (!Exists(candidate))
        {
            ValidateRecoveryInputPaths(entry, Manifest(catalog.Stock));
            if (catalog.RecoverySources is null)
            {
                StockArchiveSources sources = await _archive.InspectAvailableSourcesAsync(original.Path, Root(entry), Manifest(catalog.Stock), ct).ConfigureAwait(false);
                if (sources.Journal is not null)
                    throw new InvalidDataException("Saved legacy preparation has no journal source pins. Original backup and journal retained.");
            }
            _boundary?.Invoke("archive-recovery-create", false);
            await _archive.CreateRecoveredAsync(original.Path, Root(entry), candidate, Manifest(catalog.Stock), ct,
                catalog.RecoverySources).ConfigureAwait(false);
            _boundary?.Invoke("archive-recovery-create", true);
        }
        return CompletePendingBackupPromotion(entry, catalog, operation).Archive
            ?? throw new InvalidDataException("Recovered backup has no complete archive reference.");
    }

    private Operation CompletePendingBackupPromotion(Ksp2InstallEntry entry, Catalog catalog, Operation operation)
    {
        if (catalog.Archive is not null)
            return operation;
        StockBaselineFile original = catalog.ExistingBackup!;
        string candidate = BackupCandidatePath(entry, operation.TransactionId);
        string preserved = PreservedBackupPath(entry, original);
        _engine.ValidateControlledPath(candidate);
        _engine.ValidateControlledPath(preserved);
        bool candidateVerified = false;
        if (operation.Archive is null)
        {
            if (!Exists(candidate))
            {
                RequireBackupPin(original, CancellationToken.None);
                if (Exists(preserved))
                    throw new InvalidDataException("Original backup retention exists without ready promotion authority.");
                return operation;
            }
            RequireBackupPin(original, CancellationToken.None);
            if (Exists(preserved))
                throw new InvalidDataException("Unknown legacy backup retention collision. Original and candidate preserved.");
            StockBaselineFile complete;
            using (FileSystemStream input = _fs.FileStream.New(candidate, FileMode.Open, FileAccess.Read,
                FileShare.Read, OBSERVATION_BUFFER_BYTES, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                _engine.ValidateControlledPath(candidate);
                // Keep verification and pinning on one read-only handle so the hash names the verified archive.
                Task.Run(() => _archive.VerifyAsync(input, Manifest(catalog.Stock))).GetAwaiter().GetResult();
                complete = new StockBaselineFile(original.Path, input.Length, Convert.ToHexString(SHA256.HashData(input)));
            }

            candidateVerified = true;
            Operation previous = operation;
            operation = operation with { Archive = complete };
            Write(OperationPath(entry, operation.TransactionId), operation, "archive-recovery-ready", previous);
        }
        StockBaselineFile expected = operation.Archive!;
        if (Exists(preserved))
        {
            RequireBackupPin(original with { Path = preserved }, CancellationToken.None);
            if (Exists(original.Path))
            {
                RequireBackupPin(expected, CancellationToken.None);
                if (Exists(candidate))
                    throw new InvalidDataException("Published archive conflicts with a remaining promotion candidate.");
                return operation;
            }
        }
        else
        {
            RequireBackupPin(original, CancellationToken.None);
            RequireBackupPin(expected with { Path = candidate }, CancellationToken.None);
            EnsureMutationAllowed(entry);
            Boundary("archive-legacy-preserve", () =>
            {
                _engine.ValidateControlledPath(preserved);
                RequireBackupPin(original, CancellationToken.None);
                if (Exists(preserved))
                    throw new InvalidDataException("Legacy retention storage changed before publication.");
                StockArchive.PublishFile(_fs, original.Path, preserved, false);
            });
        }
        RequireBackupPin(expected with { Path = candidate }, CancellationToken.None);
        if (!candidateVerified)
            Task.Run(() => _archive.VerifyAsync(candidate, Manifest(catalog.Stock))).GetAwaiter().GetResult();
        EnsureMutationAllowed(entry);
        using FileSystemStream originalLease = _fs.FileStream.New(preserved, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (originalLease.Length != original.Length || Convert.ToHexString(SHA256.HashData(originalLease)) != original.Sha256)
            throw new InvalidDataException("Retained original backup changed before complete archive publication.");
        Boundary("archive-recovery-promote", () =>
        {
            _engine.ValidateControlledPath(original.Path);
            RequireBackupPin(expected with { Path = candidate }, CancellationToken.None);
            RequireBackupPin(original with { Path = preserved }, CancellationToken.None);
            if (Exists(original.Path))
                throw new InvalidDataException("Backup publication destination contains unrecognized bytes.");
            StockArchive.PublishFile(_fs, candidate, original.Path, false);
        });
        RequireBackupPin(expected, CancellationToken.None);
        return operation;
    }
}
