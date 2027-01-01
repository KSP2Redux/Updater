using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Transactions;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourceInstallationService
{
    internal const string LEGACY_UPGRADE_RECORD = "legacy-upgrade.json";

    // The install catalog does not exist until after legacy uninstall. This independent record
    // covers that gap. A non-null ParkedMods means restoration started with these folders parked.
    private sealed record LegacyUpgradeRecord(Guid InstallationId, string InstallRoot, Guid SnapshotId,
        StockBaselineFile[] Files, string[] Directories, string[] ModFolders, GameVersion? PreviousVersion,
        string PreviousChannel, string[]? ParkedMods = null);

    private string LegacyUpgradePath(Ksp2InstallEntry entry) => At(CatalogRoot(entry), LEGACY_UPGRADE_RECORD);

    /// <inheritdoc />
    public bool HasPendingLegacyUpgrade(Guid installationId) =>
        Exists(At(ProfileCatalogDirectory(installationId), LEGACY_UPGRADE_RECORD));

    private void RequireNoLegacyRecovery(Guid id)
    {
        if (HasPendingLegacyUpgrade(id))
            throw Loc.Message("Install.LegacyRecovery.Pending").ToException(message => new IOException(message));
    }

    internal string? LegacyUpgradeBlockReason(string root)
    {
        if (OwnsLegacyLease(root))
            return null;
        return _configuration.Config.Ksp2Installs.Any(profile =>
            string.Equals(_fs.Path.GetDirectoryName(profile.ExePath), root, RootComparison) && HasPendingLegacyUpgrade(profile.Id))
            ? Loc["Install.LegacyRecovery.Pending"] : null;
    }

    private string LegacySnapshotPath(Ksp2InstallEntry entry, Guid snapshotId)
    {
        if (snapshotId == Guid.Empty)
            throw new InvalidDataException("The legacy recovery identifier is missing.");
        // Never accept a move destination from a file. Both paths are fixed siblings of this game.
        var snapshot = At(_fs.Path.GetDirectoryName(Root(entry))!, $".redux-rollback-{snapshotId:N}");
        foreach (string path in new[] { snapshot, snapshot + "-failed" })
        {
            _engine.ValidateControlledPath(path);
            if (Overlaps(path, _configuration.GetLocalStorageDirectory()) ||
                _configuration.Config.Ksp2Installs.Any(profile => OverlapsProfile(path, profile)))
                throw new InvalidDataException("The legacy recovery folder overlaps a game or launcher folder.");
        }
        return snapshot;
    }

    // The managed manifest serializer deliberately omits boot.config. A rollback must include it.
    private static StockBaselineFile[] LegacyFiles(StockBaselineManifest manifest) =>
        manifest.DroppedBootConfig is { } boot ? [.. manifest.Files, boot] : manifest.Files.ToArray();

    private StockBaselineManifest ReadLegacyManifest(Ksp2InstallEntry entry, LegacyUpgradeRecord record)
    {
        if (record.InstallationId != entry.Id || record.InstallRoot != Root(entry) || record.Files is null ||
            record.Directories is null || record.ModFolders is null || string.IsNullOrWhiteSpace(record.PreviousChannel) ||
            record.PreviousVersion is { VersionNumber: null } or { BuildNumber: null })
            throw new InvalidDataException("The saved upgrade does not match this installation.");
        var manifest = new StockBaselineManifest("legacy-rollback", "Local installation before legacy upgrade",
            record.Files, record.Directories);
        if (!record.Files.SequenceEqual(LegacyFiles(manifest)) || !record.Directories.SequenceEqual(manifest.Directories) ||
            !manifest.Files.Any(file => file.Path == "uninstall.zip") ||
            manifest.Files.Any(file => file.Path == ".redux-transaction.active"))
            throw new InvalidDataException("The previous installation inventory is incomplete or ambiguous.");
        // During an interrupted swap the game name itself can be absent. Both siblings
        // must be on the same volume as the parent directory.
        string parent = _fs.Path.GetDirectoryName(record.InstallRoot)!;
        var comparer = CacheService.PathComparer(_fs, parent);
        var mods = new HashSet<string>(comparer);
        foreach (string path in record.ModFolders)
        {
            if (string.IsNullOrEmpty(path) || StockBaselineManifest.NormalizePath(path) != path || !mods.Add(path) ||
                manifest.Directories.Contains(path, comparer) || manifest.Files.Any(file => comparer.Equals(path, file.Path)))
                throw new InvalidDataException("The saved mod folder inventory is invalid.");
        }
        if (record.ParkedMods is { } parked && (parked.Distinct(comparer).Count() != parked.Length ||
            parked.Any(path => !mods.Contains(path) || !CacheService.IsModFolder(_fs, parent, path))))
            throw new InvalidDataException("The saved mod staging locations are invalid.");
        return manifest;
    }

    /// <inheritdoc />
    public async Task<bool> RecoverLegacyUpgradeAsync(Guid installationId, string expectedInstallRoot,
        Func<string, Task<bool>> confirm, Action<LogMessage> log)
    {
        if (!HasPendingLegacyUpgrade(installationId)) return false;
        var entry = Entry(installationId, expectedInstallRoot);
        using var lease = Lock(entry, recoveringLegacyUpgrade: true);
        var (record, manifest, snapshot, committed) = await Task.Run(() =>
        {
            var saved = Read<LegacyUpgradeRecord>(LegacyUpgradePath(entry));
            return (saved, ReadLegacyManifest(entry, saved), LegacySnapshotPath(entry, saved.SnapshotId), LegacyUpgradeCommitted(entry));
        });
        if (committed)
        {
            // The player already has the new release. Never roll it back or guess what remains
            // in a snapshot that may have been partially retired.
            await Task.Run(() => FinishLegacyUpgrade(entry, record));
            if (Exists(snapshot)) log(Loc.Message("Install.LegacyRetained", snapshot));
            return true;
        }

        // A crash after the final rename can leave only the profile save unfinished. The
        // previous game is already in place. Verify it without offering a second folder swap.
        bool alreadyRestored = record.ParkedMods is not null && !Exists(snapshot) &&
            _fs.Directory.Exists(snapshot + "-failed") && _fs.Directory.Exists(expectedInstallRoot);
        if (!alreadyRestored)
        {
            if (!_fs.Directory.Exists(snapshot))
                throw new InvalidDataException($"The previous installation could not be found at '{snapshot}'.");
            if (!await confirm(snapshot)) return false;
        }
        await Task.Run(() =>
        {
            var locations = FindLegacyModLocations(record, snapshot);
            RestoreLegacySnapshot(entry, snapshot, manifest, locations, record, log, restarting: true,
                finishOnly: alreadyRestored);
        });
        return true;
    }

    private Dictionary<string, string> FindLegacyModLocations(LegacyUpgradeRecord record, string snapshot)
    {
        string root = record.InstallRoot;
        string failed = snapshot + "-failed";
        bool resuming = record.ParkedMods is not null && _fs.Directory.Exists(failed);
        string parent = _fs.Path.GetDirectoryName(root)!;
        var comparer = CacheService.PathComparer(_fs, parent);
        var locations = new Dictionary<string, string>(comparer);
        foreach (string name in record.ModFolders)
        {
            string parked = $"{CacheService.UNINSTALL_TEMP}/{name}";
            bool mod = CacheService.IsModFolder(_fs, parent, name);
            bool saved = record.ParkedMods?.Contains(name, comparer) == true;
            if (record.ParkedMods is null && mod && !record.Directories.Contains(parked, comparer) &&
                _fs.Directory.Exists(At(root, parked)))
            {
                // A ZIP can put stale mods at the live name. CacheService creates the Missing
                // directory before parking anything, even when every player folder exists.
                const string marker = CacheService.UNINSTALL_TEMP + "/Missing";
                _engine.ValidateControlledPath(At(root, marker));
                if (record.Directories.Contains(marker, comparer) || !_fs.Directory.Exists(At(root, marker)))
                    throw new InvalidDataException($"The launcher cannot identify the parked copy of '{name}'. All copies were retained.");
                saved = true;
            }
            string location = saved ? parked : name;
            string source = At(resuming ? failed : root, location);
            string destination = At(_fs.Directory.Exists(snapshot) ? snapshot : root, name);
            bool moved = resuming && _fs.Directory.Exists(destination);
            _engine.ValidateControlledPath(_fs.Path.GetDirectoryName(source)!);
            _engine.ValidateControlledPath(_fs.Path.GetDirectoryName(destination)!);
            // Exactly one side of the move must exist.
            bool atSource = _fs.Directory.Exists(source);
            if (atSource == moved ||
                !mod && !CacheService.IsWinePrefix(_fs, moved ? destination : source, name))
                throw new InvalidDataException($"The previous location of '{name}' cannot be established. All copies were retained.");
            locations.Add(name, location);
        }
        return locations;
    }

    private bool LegacyUpgradeCommitted(Ksp2InstallEntry entry)
    {
        if (ReadCatalog(entry)?.Pending is not null)
            ReconcileLocked(entry);
        var catalog = ReadCatalog(entry);
        if (catalog?.Pending is not null)
            throw new IOException("The installation transaction still needs recovery.");
        return catalog?.Release is not null || catalog?.LastResult == InstallTransactionResult.Committed;
    }

    private void FinishLegacyUpgrade(Ksp2InstallEntry entry, LegacyUpgradeRecord record)
    {
        string path = LegacyUpgradePath(entry);
        _engine.ValidateControlledPath(path);
        RequirePublishedBytes(path, record);
        Boundary("legacy-upgrade-finished", () => _fs.File.Delete(path));
        StockArchive.FlushLinuxDirectory(_fs, CatalogRoot(entry));
    }

    private bool TryFinishLegacyUpgrade(Ksp2InstallEntry entry, LegacyUpgradeRecord record, string snapshot,
        Action<LogMessage> log)
    {
        try
        {
            FinishLegacyUpgrade(entry, record);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Error($"Unable to retire the upgrade record for {snapshot}.", failure);
            log(Loc.Message("Install.LegacyRetained", snapshot));
            return false;
        }
    }
}
