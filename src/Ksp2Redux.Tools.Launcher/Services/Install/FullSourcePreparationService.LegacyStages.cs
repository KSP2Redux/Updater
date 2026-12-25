using System.IO.Abstractions;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.ReleasePreparation;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class FullSourcePreparationService
{
    private static readonly TimeSpan LegacyStageGrace = TimeSpan.FromHours(12);
    private sealed record LegacyStageContract(StockBaselineManifest Manifest, IReadOnlyDictionary<string, StockBaselineFile> Files,
        IReadOnlySet<string> Directories);

    private async Task SweepLegacyStagesBeforeStockAsync(AuthorityRelease release, CancellationToken ct)
    {
        if (!CanRetirePreparationStages || !_fs.Directory.Exists(At(CacheRoot(), "stages")))
            return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await Task.Run(() => Lease(release, ct), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A busy cache should not prevent stock admission from reporting its own result.
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SweepLegacyStages(string cache, IReadOnlyList<byte[]> trustedManifests, CancellationToken ct)
    {
        string stages = At(cache, "stages");
        DateTime cutoff = DateTime.UtcNow - LegacyStageGrace;
        try
        {
            _paths.ValidateControlledPath(stages);
            if (!_fs.Directory.Exists(stages))
                return;
            LegacyStageContract[]? contracts = null;
            foreach (string stage in _fs.Directory.EnumerateDirectories(stages).ToArray())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string name = _fs.Path.GetFileName(stage);
                    if (!Guid.TryParseExact(name, "N", out Guid id) || id == Guid.Empty || name != id.ToString("N") ||
                        !IsOldUnmarkedStage(stage, cutoff))
                        continue;
                    contracts ??= trustedManifests.Select(bytes => StockBaselineManifest.FromJson(bytes))
                        .Select(manifest => new LegacyStageContract(manifest,
                            manifest.Files.ToDictionary(file => file.Path, StringComparer.Ordinal),
                            manifest.Directories.ToHashSet(StringComparer.Ordinal))).ToArray();
                    if (MatchLegacyStage(stages, stage, cutoff, contracts, ct) is { } manifest && IsOldUnmarkedStage(stage, cutoff))
                    {
                        ct.ThrowIfCancellationRequested();
                        AdoptLegacyStage(stages, stage, manifest, ct);
                    }
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // A locked, unfamiliar or changing stage is left for a later attempt or inspection.
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Optional stage cleanup must not block preparation.
        }
    }

    private bool IsOldUnmarkedStage(string stage, DateTime cutoff)
    {
        RequireCacheChild(stage, "stages");
        string receipt = stage + STAGE_RECEIPT_SUFFIX;
        _paths.ValidateControlledPath(receipt);
        return !_fs.File.Exists(receipt) && !_fs.Directory.Exists(receipt) &&
            _fs.Directory.GetLastWriteTimeUtc(stage) <= cutoff;
    }

    private StockBaselineManifest? MatchLegacyStage(string stages, string root, DateTime cutoff,
        IReadOnlyList<LegacyStageContract> contracts, CancellationToken ct)
    {
        var candidates = contracts.ToList();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var listings = new InstallTransactionEngine.StablePathListings();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            RequireLegacyStageDirectory(stages, directory);
            if (_fs.Directory.GetLastWriteTimeUtc(directory) > cutoff)
                return null;
            foreach (string path in _fs.Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                _paths.ValidateStableControlledPath(path, listings);
                string relative = _fs.Path.GetRelativePath(root, path).Replace(_fs.Path.DirectorySeparatorChar, '/');
                if (_fs.Directory.Exists(path))
                {
                    candidates.RemoveAll(candidate => !candidate.Directories.Contains(relative));
                    directories.Add(relative);
                    pending.Push(path);
                }
                else
                {
                    IFileInfo info = _fs.FileInfo.New(path);
                    if (!info.Exists || info.LastWriteTimeUtc > cutoff)
                        return null;
                    long length = info.Length;
                    candidates.RemoveAll(candidate => !candidate.Files.TryGetValue(relative, out var file) || file.Length != length);
                    files.Add(relative, path);
                }
                if (candidates.Count == 0)
                    return null;
            }
        }

        // Sparse stages have the target directory layout and a subset of that release's files.
        candidates.RemoveAll(candidate => candidate.Directories.Count != directories.Count);
        if (files.Count == 0 || candidates.Count == 0)
            return null;
        using var progress = new FileWorkProgress(
            new InstallProgressMessage("Checking old prepared release files", "Install.Progress.CheckingOldReleaseFiles"), files.Count);
        foreach (var (relative, path) in files)
        {
            ct.ThrowIfCancellationRequested();
            using var item = progress.BeginFile();
            using var input = OpenLegacyStageInput(stages, path);
            string digest = Convert.ToHexString(SHA256.HashDataAsync(input, ct).GetAwaiter().GetResult());
            candidates.RemoveAll(candidate => candidate.Files[relative].Sha256 != digest);
            if (candidates.Count == 0 || _fs.File.GetLastWriteTimeUtc(path) > cutoff)
                return null;
            item.Complete();
        }

        if (directories.Any(path => _fs.Directory.GetLastWriteTimeUtc(At(root, path)) > cutoff))
            return null;
        StockBaselineManifest? matched = candidates.FirstOrDefault(candidate =>
            MatchesLegacyStageModes(candidate, root, directories, files))?.Manifest;
        if (matched is null)
            return null;
        return ReleaseRecipePipeline.RetainedStageContract(matched,
            matched.Files.Where(file => !files.ContainsKey(file.Path)).Select(file => file.Path).ToHashSet(StringComparer.Ordinal));
    }

    private bool MatchesLegacyStageModes(LegacyStageContract candidate, string root, IEnumerable<string> directories,
        IReadOnlyDictionary<string, string> files)
    {
        if (!candidate.Manifest.HasUnixMetadata || !UsesNativeLinuxStageChecks)
            return true;
        return directories.All(directory => StockArchive.LinuxModeMatches(At(root, directory), candidate.Manifest.UnixDirectoryModes[directory])) &&
            files.All(file => StockArchive.LinuxModeMatches(file.Value, candidate.Files[file.Key].UnixMode!.Value));
    }

    private bool UsesNativeLinuxStageChecks => _os.IsLinux() && _fs is RealFileSystem;

    private void RequireLegacyStageDirectory(string stages, string path)
    {
        if (!UsesNativeLinuxStageChecks)
            return;
        RequireLegacyStageMount(stages, path);
        StockArchive.RequireLinuxStageDirectoryUnlocked(path);
    }

    private void RequireLegacyStageMount(string stages, string path)
    {
        if (!StockArchive.CanRenameOnLinux(path, stages))
            throw new InvalidDataException("An old preparation stage overlaps a different mount. Evidence retained.");
    }

    private FileSystemStream OpenLegacyStageInput(string stages, string path)
    {
        _paths.ValidateControlledPath(path);
        if (!UsesNativeLinuxStageChecks)
            return _fs.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.None);
        RequireLegacyStageMount(stages, path);
        var handle = _fs.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            StockArchive.RequireLinuxStageFileUnlocked(handle, path);
            return _fs.FileStream.New(handle, FileAccess.Read, 64 * 1024, false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void AdoptLegacyStage(string stages, string stage, StockBaselineManifest manifest, CancellationToken ct)
    {
        string owned = At(stages, Guid.NewGuid().ToString("N"));
        // Publish ownership before moving the tree so an interrupted removal can resume safely.
        // The old sibling ZIP is independent and is never included in this receipt.
        FileSystemStream lease = OpenStageLease(owned, manifest, null);
        try
        {
            using var scope = lease;
            if (UsesNativeLinuxStageChecks)
                StockArchive.PublishLinuxDirectory(_fs, stage, owned);
            else
                _fs.Directory.Move(stage, owned);
        }
        finally
        {
            TryRetireTrackedStage(owned, ct);
        }
    }
}
