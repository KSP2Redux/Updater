using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class CacheService
{
    // A legacy plan can apply several patches, each with parallel writes. The ZIP
    // describes stock, not which loose paths this attempt wrote or displaced.
    internal sealed class LegacyPatchRecovery(IFileSystem fs, string root, Action<LogMessage> log, ILogService? diagnostics)
    {
        // Keep the hashes outside the game and its stock ZIP. The index only
        // identifies bytes at paths independently observed in the live tree.
        private sealed record PatchIndex(long ArchiveLength, long LastWriteTicks, Dictionary<string, byte[]> Files);

        private readonly Dictionary<string, (string Path, bool Restore)> _saved = new(PathComparer(fs, root));
        private readonly ConcurrentDictionary<string, byte[]> _written = new(PathComparer(fs, root));
        private string? _index;

        internal IReadOnlyDictionary<string, byte[]>? Outputs => _written.IsEmpty ? null : _written;

        internal void RecordWrite(string relative, byte[] hash) => _written[relative] = hash;

        internal void Load(string? storage)
        {
            if (string.IsNullOrEmpty(storage) || LegacyRestoreScope.Current != null)
                return;
            string key = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(root));
            if (PathComparer(fs, root) == StringComparer.OrdinalIgnoreCase)
                key = key.ToUpperInvariant();
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            _index = fs.Path.Combine(storage, $"legacy-patch-{id}.json");
            var archive = fs.FileInfo.New(fs.Path.Combine(root, "uninstall.zip"));
            if (!archive.Exists || !fs.File.Exists(_index))
                return;
            try
            {
                var index = fs.FileInfo.New(_index);
                RejectLink(index);
                if (index.Length > 16 * 1024 * 1024)
                    return;
                using var input = index.OpenRead();
                var saved = JsonSerializer.Deserialize<PatchIndex>(input);
                if (saved?.Files == null || saved.ArchiveLength != archive.Length ||
                    saved.LastWriteTicks != archive.LastWriteTimeUtc.Ticks)
                    return;
                foreach (var (name, hash) in saved.Files)
                {
                    if (hash is { Length: 32 })
                        _written[name] = hash;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                diagnostics?.Warn($"Ignoring unreadable legacy patch information: {error.Message}");
            }
        }

        internal void ForgetRemovedOutputs(IReadOnlyList<string> completed)
        {
            if (_written.IsEmpty)
                return;
            var removed = new HashSet<string>(completed, PathComparer(fs, root));
            foreach (string name in _written.Keys)
            {
                for (string? path = name; !string.IsNullOrEmpty(path); path = fs.Path.GetDirectoryName(path))
                {
                    if (!removed.Contains(path))
                        continue;
                    _written.TryRemove(name, out _);
                    break;
                }
            }
        }

        internal void Save()
        {
            if (_index == null)
                return;
            var archive = fs.FileInfo.New(fs.Path.Combine(root, "uninstall.zip"));
            // An imported local patch may have no stock ZIP. Keep its in-memory
            // writes for subsequent steps, even though there is no index to save.
            if (!archive.Exists)
                return;
            if (_written.IsEmpty)
            {
                Clear();
                return;
            }
            string temp = $"{_index}.{Guid.NewGuid():N}.tmp";
            try
            {
                var data = new PatchIndex(archive.Length, archive.LastWriteTimeUtc.Ticks, new(_written));
                using (var output = fs.FileStream.New(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, data);
                    output.Flush(true);
                }
                fs.File.Move(temp, _index, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                diagnostics?.Warn($"Could not save legacy patch information: {error.Message}");
                try { fs.File.Delete(temp); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    diagnostics?.Warn($"Could not clean up legacy patch information: {cleanup.Message}");
                }
            }
        }

        internal void Clear()
        {
            _written.Clear();
            if (_index == null)
                return;
            try
            {
                if (fs.File.Exists(_index))
                    fs.File.Delete(_index);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                diagnostics?.Warn($"Could not retire legacy patch information: {error.Message}");
            }
        }

        internal void Prepare(Ksp2Patch patch, IZipFileService archives)
        {
            using var recovery = new LegacyFileRecovery(fs, root, [], log, Outputs);
            // Resolve the whole manifest before moving any files. A later delta can
            // encounter new files, even in a folder the first patch never touched.
            foreach (var (relative, action, original) in patch.ReplacementPaths(root).ToArray())
            {
                recovery.ProtectConflict(relative, action, original, _saved);
            }
            BackUpStreamingInputs(recovery, archives);
        }

        // The legacy backup normally skips StreamingAssets. When a delta actually
        // needs an original there, include only that input in the portable ZIP.
        // Work on a copy so a failed append leaves the previous archive intact.
        private void BackUpStreamingInputs(LegacyFileRecovery recovery, IZipFileService archives)
        {
            var inputs = _saved.Select(pair => (Name: pair.Key.Replace(fs.Path.DirectorySeparatorChar, '/'), pair.Value.Path))
                .Where(input => recovery.IsStreamingFile(input.Name) && !recovery.IsGeneratedStreamingPath(input.Name) &&
                    !input.Name.Contains('\\')).ToArray();
            if (inputs.Length == 0)
                return;
            string archive = fs.Path.Combine(root, "uninstall.zip");
            if (!fs.File.Exists(archive))
                return;
            RejectLink(fs.FileInfo.New(archive));
            // The ZIP is portable and case-insensitive even when the game drive is not.
            // A later addition that conflicts with the original shape stays in recovery.
            List<(string Name, string Path)> missing = [];
            using (var stream = fs.File.OpenRead(archive))
            {
                var (files, directories) = InstallationStateService.ReadLegacyArchivePaths(fs, archives, stream)
                    ?? throw UnsafeInterruptedRestore();
                foreach (var input in inputs)
                {
                    if (LegacyFileRecovery.Conflicts(input.Name, files, directories))
                        continue;
                    files.Add(input.Name);
                    LegacyFileRecovery.AddParents(input.Name, directories);
                    missing.Add(input);
                }
            }
            if (missing.Count == 0)
                return;

            string copy = $"{archive}.{Guid.NewGuid():N}.tmp";
            try
            {
                fs.File.Copy(archive, copy, overwrite: false);
                using (var stream = fs.File.Open(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var zip = archives.NewArchive(stream, ZipArchiveMode.Update, false))
                {
                    foreach (var (name, saved) in missing)
                    {
                        RejectLink(fs.FileInfo.New(saved));
                        using var source = fs.File.OpenRead(saved);
                        using var target = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                        source.CopyTo(target);
                    }
                }
                using (var stream = fs.File.OpenRead(copy))
                {
                    if (InstallationStateService.ReadLegacyArchivePaths(fs, archives, stream) is null)
                        throw UnsafeInterruptedRestore();
                }
                fs.File.Move(copy, archive, overwrite: true);
            }
            finally
            {
                if (fs.File.Exists(copy))
                    fs.File.Delete(copy);
            }
        }

        internal void RestoreLooseInputs(bool includeRuntime = false)
        {
            foreach (var (relative, (saved, restore)) in _saved)
            {
                if (!includeRuntime && (!restore || !LegacyFileRecovery.RestoreOnRollback(fs, root, relative)))
                    continue;
                // The stock ZIP and any newer player edits take precedence. Leave the
                // preserved copy available in either case, at the location we reported.
                string target = fs.Path.Combine(root, relative);
                if (fs.Path.Exists(target)) continue;
                string directory = root;
                RejectLink(fs.DirectoryInfo.New(directory));
                foreach (string part in relative.Split(fs.Path.DirectorySeparatorChar)[..^1])
                {
                    directory = fs.Path.Combine(directory, part);
                    if (fs.File.Exists(directory)) break;
                    RejectLink(fs.Directory.CreateDirectory(directory));
                }
                if (!fs.Directory.Exists(fs.Path.GetDirectoryName(target)!)) continue;
                RejectLink(fs.FileInfo.New(saved));
                fs.File.Copy(saved, target, overwrite: false);
            }
        }
    }
}
