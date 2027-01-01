using System.IO.Abstractions;
using System.Text.Json;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Common.Restoration;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private const string TRASH_FOLDER = "trash";

    // Previous launchers kept a full normalized tree. Retire only independently
    // verified files, even if a damaged sibling made the tree unusable.
    internal async Task RetireCachedInputsAsync(StockBaselineManifest contract,
        Action<LogMessage>? log)
    {
        string root = BaselineRoot(contract);
        if (!_fs.Directory.Exists(root))
            return;
        using var audit = _paths.TrackCleanup("baseline-cache", root);
        try
        {
            RequireCacheChild(root, "baselines");
            foreach (var file in contract.Files)
            {
                string path = At(root, file.Path);
                if (await MatchesAsync(path, file, CancellationToken.None))
                {
                    audit.Start();
                    _fs.File.Delete(path);
                    audit.Removed(file.Length);
                }
            }
            foreach (string relative in contract.Directories.Reverse())
            {
                string path = At(root, relative);
                _paths.ValidateControlledPath(path);
                if (_fs.Directory.Exists(path) && !_fs.Directory.EnumerateFileSystemEntries(path).Any())
                    _fs.Directory.Delete(path);
            }
            if (!_fs.Directory.EnumerateFileSystemEntries(root).Any())
            {
                _fs.Directory.Delete(root);
                audit.Complete = true;
                return;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Busy or unverifiable contents stay in place.
        }
        log?.Invoke(Loc.Message("Install.PrepatchPreserved", root));
    }

    private void DiscardUsedDownloads(string?[] paths, RecipeArtifact artifact)
    {
        string parent = At(CacheRoot(), "downloads/patches");
        using var audit = _paths.TrackCleanup("downloads", parent);
        bool complete = true;

        void DiscardDownload(string? path, string digest)
        {
            if (path != At(parent, digest.ToUpperInvariant() + ".patch"))
                return;
            try
            {
                _paths.ValidateControlledPath(path);
                // Several packs or combined updates can share one cached file.
                long? length = audit.StartFile(_fs, path);
                _fs.File.Delete(path);
                audit.Removed(length);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A busy verified download may remain cached.
                complete = false;
            }
        }

        DiscardDownload(artifact.Marker, artifact.Sha256);
        foreach (var update in artifact.Updates)
            DiscardDownload(update.Marker, update.Sha256);
        for (int index = 0; index < paths.Length; index++)
        {
            if (paths[index] is { } path)
                DiscardDownload(path, artifact.Manifest.Packs[index].Sha256);
        }
        audit.Complete = complete;
    }

    // Caches written before boot.config left every contract are named by the digest of a contract that listed it.
    // Such a twin that holds exactly the current contract's bytes is renamed to the current name instead of being built
    // again, which needs no free space. A twin whose bytes are verified elsewhere is renamed into the trash folder and
    // deleted from there. A rename is atomic, so an interrupted delete leaves only trash, and the next run finishes it.
    // Only independently identified preparation-cache entries are transferred to trash.

    // Finish deletions that an earlier run started.
    internal void SweepTrash()
    {
        try
        {
            string trash = At(CacheRoot(), TRASH_FOLDER);
            if (!_fs.Directory.Exists(trash))
                return;
            foreach (string leftover in _fs.Directory.EnumerateFileSystemEntries(trash).ToArray())
                DeleteTrash(leftover);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Cleanup is optional. The next preparation tries again.
        }
    }

    private void DeleteTrash(string path)
    {
        using var audit = _paths.TrackCleanup("cache-trash", path);
        try
        {
            _paths.ValidateControlledPath(path);
            if (!_fs.Directory.Exists(path))
            {
                long? length = audit.StartFile(_fs, path);
                _fs.File.Delete(path);
                audit.Removed(length);
                audit.Complete = true;
                return;
            }
            // Use the existing validation walk. A failed recursive delete has no reliable partial count.
            int count = 0;
            long bytes = 0;
            foreach (var child in _fs.DirectoryInfo.New(path).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                _paths.ValidateControlledPath(child.FullName);
                if (child is IFileInfo entry)
                {
                    count++;
                    bytes += entry.Length;
                }
            }
            if (count != 0)
                audit.Start();
            audit.TotalsKnown = false;
            _fs.Directory.Delete(path, true);
            audit.Removed(bytes, count);
            audit.TotalsKnown = true;
            audit.Complete = true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // What is left is still trash. The next preparation tries again.
        }
    }

    // Rename a superseded cache entry into the trash folder, then delete it there.
    private void Discard(string path, string folder)
    {
        RequireCacheChild(path, folder);
        string trash = At(CacheRoot(), TRASH_FOLDER);
        CreateDirectory(trash);
        string target = At(trash, Guid.NewGuid().ToString("N"));
        _paths.ValidateControlledPath(path);
        _paths.ValidateControlledPath(target);
        if (_fs.Directory.Exists(path))
            _fs.Directory.Move(path, target);
        else
            _fs.File.Move(path, target);
        DeleteTrash(target);
    }

    // The trees of the baselines folder that an earlier build kept for this contract.
    private List<string> SupersededBaselines(StockBaselineManifest contract)
    {
        var twins = new List<string>();
        if (!_os.IsWindows() || contract.HasUnixMetadata)
            return twins;
        string parent = At(CacheRoot(), "baselines");
        if (!_fs.Directory.Exists(parent))
            return twins;
        string current = BaselineRoot(contract);
        foreach (string candidate in _fs.Directory.EnumerateDirectories(parent).ToArray())
        {
            string name = _fs.Path.GetFileName(candidate);
            if (candidate == current || name.Length != 64 || !name.All(Uri.IsHexDigit))
                continue;
            // The name is a digest of the whole contract with the boot.config this tree holds, so it proves the match.
            string bootConfig = At(candidate, BootConfigFile.RELATIVE_PATH);
            try
            {
                _paths.ValidateControlledPath(bootConfig);
                if (!_fs.File.Exists(bootConfig) || _fs.FileInfo.New(bootConfig).Length > BootConfigFile.MAX_BYTES)
                    continue;
                byte[] bytes = _fs.File.ReadAllBytes(bootConfig);
                if (Digest(contract.ToJsonWithBootConfig(bytes.Length, Digest(bytes))).Equals(name, StringComparison.OrdinalIgnoreCase))
                    twins.Add(candidate);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A tree that cannot be inspected stays where it is.
            }
        }
        return twins;
    }

    // Move the twin of this contract into place when it holds the bytes that `inputs` expects. That tree needs no copy.
    private async Task<bool> AdoptSupersededBaselineAsync(StockBaselineManifest contract, StockBaselineManifest inputs,
        string root, CancellationToken ct)
    {
        try
        {
            if (!_os.IsWindows() || contract.HasUnixMetadata || _fs.Directory.Exists(root))
                return false;
            foreach (string twin in SupersededBaselines(contract))
            {
                try
                {
                    if (!await TreeMatchesAsync(twin, inputs, ct))
                        continue;
                    RequireCacheChild(twin, "baselines");
                    _paths.ValidateControlledPath(root);
                    _fs.Directory.Move(twin, root);
                    // The file is in no contract, and the player's own copy is no cache content.
                    string bootConfig = At(root, BootConfigFile.RELATIVE_PATH);
                    var file = _fs.FileInfo.New(bootConfig);
                    if (file.Exists)
                    {
                        using var audit = _paths.TrackCleanup("baseline-cache", root);
                        long length = file.Length;
                        audit.Start();
                        _fs.File.Delete(bootConfig);
                        audit.Removed(length);
                        audit.Complete = true;
                    }
                    return true;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // This twin is not usable. The next one or a rebuild follows.
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Adoption is optional. A rebuild follows.
        }
        return false;
    }

    // The caller verified the tree of this contract in its current form, so its twins are no longer needed.
    internal void PruneSupersededBaselines(StockBaselineManifest contract)
    {
        try
        {
            foreach (string twin in SupersededBaselines(contract))
            {
                try
                {
                    Discard(twin, "baselines");
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // Cleanup is optional. The next verified preparation tries again.
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Cleanup is optional. The next verified preparation tries again.
        }
    }

    // The archives of the prepatch-backups folder that an earlier build kept for this contract. An earlier build's
    // archive carries the contract's older form as its embedded manifest, which its file name digests.
    private List<string> SupersededBackups(StockBaselineManifest contract, string currentBackup)
    {
        var twins = new List<string>();
        if (!_os.IsWindows() || contract.HasUnixMetadata)
            return twins;
        string parent = At(CacheRoot(), "prepatch-backups");
        if (!_fs.Directory.Exists(parent) || _fs.Path.GetDirectoryName(currentBackup) != parent)
            return twins;
        string currentDigest = Digest(contract.ToJson());
        foreach (string candidate in _fs.Directory.EnumerateFiles(parent, "*.zip").ToArray())
        {
            if (candidate == currentBackup)
                continue;
            if (ReadOlderContract(candidate) is { } older && older.Manifest.IsLegacyForm(older.Bytes) &&
                Digest(older.Manifest.ToJson()) == currentDigest &&
                _fs.Path.GetFileName(candidate) == Digest(older.Bytes).ToLowerInvariant() + ".zip")
                twins.Add(candidate);
        }
        return twins;
    }

    // Move the twin archive of this contract into place when it verifies. Verification already happened here.
    internal async Task<bool> AdoptSupersededBackupAsync(StockBaselineManifest contract, string backup, CancellationToken ct)
    {
        try
        {
            if (!_os.IsWindows() || contract.HasUnixMetadata || _fs.File.Exists(backup))
                return false;
            foreach (string twin in SupersededBackups(contract, backup))
            {
                try
                {
                    _paths.ValidateControlledPath(twin);
                    await _archive.VerifyAsync(twin, contract, ct);
                    RequireCacheChild(twin, "prepatch-backups");
                    _paths.ValidateControlledPath(backup);
                    _fs.File.Move(twin, backup);
                    return true;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // This archive is not usable. The next one or a rebuild follows.
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Adoption is optional. A rebuild follows.
        }
        return false;
    }

    // The caller verified the backup of this contract in its current form.
    internal void PruneSupersededBackups(StockBaselineManifest contract, string verifiedBackup)
    {
        try
        {
            foreach (string twin in SupersededBackups(contract, verifiedBackup))
            {
                try
                {
                    Discard(twin, "prepatch-backups");
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // Cleanup is optional. The next verified preparation tries again.
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Cleanup is optional. The next verified preparation tries again.
        }
    }

    private (byte[] Bytes, StockBaselineManifest Manifest)? ReadOlderContract(string archivePath)
    {
        try
        {
            byte[]? bytes = _archive.ReadEmbeddedManifest(archivePath);
            return bytes is null ? null : (bytes, StockBaselineManifest.FromJson(bytes));
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or KeyNotFoundException or FormatException or EndOfStreamException)
        {
            return null;
        }
    }
}
