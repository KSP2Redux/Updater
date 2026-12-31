using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ksp2Redux.Tools.Common.Patching;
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

        private readonly Dictionary<string, string> _saved = new(PathComparer(fs, root));
        private readonly ConcurrentDictionary<string, byte[]> _written = new(PathComparer(fs, root));
        private readonly HashSet<string> _removed = new(PathComparer(fs, root));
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

        internal void Save()
        {
            // Do not claim a future file at a path removed by a later delta.
            if (_removed.Count != 0)
            {
                foreach (string name in _written.Keys)
                {
                    for (string? path = name; !string.IsNullOrEmpty(path); path = fs.Path.GetDirectoryName(path))
                    {
                        if (!_removed.Contains(path))
                            continue;
                        _written.TryRemove(name, out _);
                        break;
                    }
                }
                _removed.Clear();
            }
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
            _removed.Clear();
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

        internal void Prepare(Ksp2Patch patch)
        {
            using var recovery = new LegacyFileRecovery(fs, root, [], log, Outputs);
            // Resolve the whole manifest before moving any files. A later delta can
            // encounter new files, even in a folder the first patch never touched.
            foreach (var (relative, action, original) in patch.ReplacementPaths(root).ToArray())
            {
                recovery.ProtectConflict(relative, action, original, _saved);
                if (action == PatchOperation.PatchAction.Remove)
                    _removed.Add(relative);
            }
        }

        internal void RestoreLooseInputs()
        {
            foreach (var (relative, saved) in _saved)
            {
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
