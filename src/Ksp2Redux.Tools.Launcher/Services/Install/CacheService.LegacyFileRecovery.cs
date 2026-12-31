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
    private enum FileAction { Restore, Leave, Preserve }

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

    private sealed class LegacyFileRecovery : IDisposable
    {
        private readonly IFileSystem _fs;
        private readonly string _root;
        private readonly Action<LogMessage>? _log;
        private readonly HashSet<string> _targets;
        private readonly HashSet<string> _directories;
        private readonly Dictionary<string, byte[]> _originalHashes;
        private readonly IReadOnlyDictionary<string, byte[]>? _patchOutputs;
        private readonly HashSet<string> _outputFolders;
        private readonly StringComparison _comparison;
        private string? _folder;
        private bool _moved;

        internal LegacyFileRecovery(IFileSystem fs, string root, IEnumerable<string> targets, Action<LogMessage>? log,
            IReadOnlyDictionary<string, byte[]>? patchOutputs = null)
        {
            _fs = fs;
            _root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(root));
            _log = log;
            _patchOutputs = patchOutputs;
            var comparer = PathComparer(fs, root);
            _outputFolders = new HashSet<string>(comparer);
            if (patchOutputs != null)
            {
                foreach (string path in patchOutputs.Keys)
                {
                    int slash = path.LastIndexOf(fs.Path.DirectorySeparatorChar);
                    while (slash > 0 && _outputFolders.Add(path[..slash]))
                        slash = path.LastIndexOf(fs.Path.DirectorySeparatorChar, slash - 1);
                }
            }
            _comparison = comparer == StringComparer.OrdinalIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            _targets = new HashSet<string>(comparer);
            _directories = new HashSet<string>(comparer);
            _originalHashes = new Dictionary<string, byte[]>(comparer);
            foreach (string target in targets)
            {
                string name = target.Replace(fs.Path.DirectorySeparatorChar, '/');
                if (!name.EndsWith('/'))
                    _targets.Add(name);
                for (int slash = name.LastIndexOf('/'); slash > 0; slash = name.LastIndexOf('/'))
                {
                    name = name[..slash];
                    if (!_directories.Add(name)) break;
                }
            }
        }

        // A file can block a required directory, or sit underneath a path the
        // installer is about to replace as a whole. Only compare complete components.
        private bool Conflicts(string name)
        {
            if (_directories.Contains(name)) return true;
            while (true)
            {
                if (_targets.Contains(name)) return true;
                int slash = name.LastIndexOf('/');
                if (slash < 0) return false;
                name = name[..slash];
            }
        }

        internal void RecordOriginal(string name, byte[] hash) => _originalHashes[name] = hash;

        private FileAction Classify(string relative)
        {
            string name = relative.Replace(_fs.Path.DirectorySeparatorChar, '/');
            // These have their own parking and removal rules. Explicit uninstall
            // still removes Redux settings unless the caller requested otherwise.
            if (name.Equals("uninstall.zip", _comparison) || name.Equals(Ksp2Install.PrepatchMarker, _comparison) ||
                IsPlayerSetting(_fs, _root, name) || name.StartsWith(CONFIG + "/", _comparison) ||
                name.StartsWith(BUNDLE_CONVERSION + "/", _comparison) || name.StartsWith(UNINSTALL_TEMP + "/", _comparison))
                return FileAction.Restore;

            if (_targets.Contains(name) && !_originalHashes.ContainsKey(name))
                return FileAction.Restore;
            if (MatchesOutput(relative))
                return FileAction.Restore;

            // Old snapshots include personal files even inside runtime folders.
            // Check those before applying the broader rule for stale additions.
            if (_originalHashes.TryGetValue(name, out var original))
            {
                using var input = _fs.File.OpenRead(_fs.Path.Combine(_root, relative));
                return SHA256.HashData(input).AsSpan().SequenceEqual(original) ? FileAction.Restore : FileAction.Preserve;
            }
            if (IsRuntimeLocation(_fs, name)) return FileAction.Preserve;
            return Conflicts(name) ? FileAction.Preserve : FileAction.Leave;
        }

        // Legacy ZIPs have no ownership manifest. Only exempt recognized stock
        // payloads from conflict checks, never a whole directory or all of Redux.
        internal static bool IsStockPayload(string name)
        {
            int slash = name.LastIndexOf('/');
            if (slash < 0)
                return name is Ksp2Install.KSP2_EXE_NAME or "UnityPlayer.dll" or "UnityCrashHandler64.exe";
            string file = name[(slash + 1)..];
            return name[..slash] switch
            {
                "KSP2_x64_Data" => file is "app.info" or "boot.config" or "globalgamemanagers" or
                    "globalgamemanagers.assets" or "level0" or "resources.assets" or "resources.assets.resS" or
                    "sharedassets0.assets" or "sharedassets0.assets.resS" or "RuntimeInitializeOnLoads.json" or "ScriptingAssemblies.json",
                "KSP2_x64_Data/Resources" => file is "unity default resources" or "unity_builtin_extra",
                "KSP2_x64_Data/Managed" => file is "Assembly-CSharp.dll" or "Assembly-CSharp-firstpass.dll",
                "KSP2_x64_Data/Plugins" => file == "Steamworks.NET.txt",
                _ => false
            };
        }

        private static bool IsRuntimeLocation(IFileSystem fs, string name)
        {
            const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
            if (name.StartsWith("KSP2_x64_Data/Managed/", ignoreCase))
                return fs.Path.GetExtension(name).ToLowerInvariant() is ".dll" or ".exe" or ".config" or ".pdb" or ".mdb" or ".xml";
            int slash = name.IndexOf('/');
            string root = slash < 0 ? name : name[..slash];
            return Ksp2GameUninstallService.IsKnownGameEntry(root) ||
                root.Equals("D3D12", ignoreCase) ||
                root.Equals("Kerbal Space Program 2_BurstDebugInformation_DoNotShip", ignoreCase) ||
                (slash < 0 && (name.EndsWith(".dll", ignoreCase) || name.EndsWith(".asi", ignoreCase) ||
                    name.EndsWith(".so", ignoreCase) || name.EndsWith(".dylib", ignoreCase)));
        }

        // Find out whether the parent is writable before undoing any bundle edits.
        internal void ReserveIfNeeded(List<string> files)
        {
            if (files.Exists(path => Classify(path) == FileAction.Preserve))
                Reserve();
        }

        private bool MatchesOutput(string relative)
        {
            if (_patchOutputs == null || !_patchOutputs.TryGetValue(relative, out var written))
                return false;
            using var input = _fs.File.OpenRead(_fs.Path.Combine(_root, relative));
            return SHA256.HashData(input).AsSpan().SequenceEqual(written);
        }

        // A patch can explicitly name a file inside a mod folder. The ordinary
        // restore deliberately skips these trees. Visit only known output folders
        // and only retire unchanged patch files, leaving every other entry alone.
        internal void RetireModOutputs(string directory, string prefix)
        {
            if (!_outputFolders.Contains(prefix))
                return;
            var folder = _fs.DirectoryInfo.New(directory);
            RejectLink(folder);
            foreach (var item in folder.GetFileSystemInfos())
            {
                string relative = _fs.Path.Combine(prefix, item.Name);
                if (item is IDirectoryInfo)
                {
                    RetireModOutputs(item.FullName, relative);
                    continue;
                }
                if (_patchOutputs?.ContainsKey(relative) != true)
                    continue;
                RejectLink(item);
                if (MatchesOutput(relative))
                    item.Delete();
            }
        }

        internal void ProtectConflict(string relative, PatchOperation.PatchAction action, byte[]? original,
            Dictionary<string, string> saved)
        {
            bool remove = action == PatchOperation.PatchAction.Remove;
            bool binary = action == PatchOperation.PatchAction.Patch;
            string path = _root;
            RejectLink(_fs.DirectoryInfo.New(path));
            foreach (string part in relative.Split(_fs.Path.DirectorySeparatorChar))
            {
                path = _fs.Path.Combine(path, part);
                if (!_fs.Directory.Exists(path))
                {
                    if (!_fs.File.Exists(path))
                        return;
                    string file = _fs.Path.GetRelativePath(_root, path);
                    // Removing a nonexistent child must never displace a parent file.
                    if (!remove || file == relative)
                        ProtectFile(_fs.FileInfo.New(path), file, binary);
                    return;
                }
                RejectLink(_fs.DirectoryInfo.New(path));
                if (IsWinePrefix(_fs, path, _fs.Path.GetRelativePath(_root, path)))
                    throw UnsafeInterruptedRestore();
            }

            if (!binary)
                ProtectDirectory(_fs.DirectoryInfo.New(path));

            void ProtectDirectory(IDirectoryInfo directory)
            {
                foreach (var item in directory.GetFileSystemInfos())
                {
                    RejectLink(item);
                    if (item is IDirectoryInfo child)
                        ProtectDirectory(child);
                    else if (item is IFileInfo file)
                        ProtectFile(file, _fs.Path.GetRelativePath(_root, file.FullName), false);
                }
                // A Remove operation owns the remaining tree, including outputs from
                // earlier patches. Only an incoming file needs a vacant destination.
                if (!remove)
                    directory.Delete();
            }

            void ProtectFile(IFileInfo file, string name, bool input)
            {
                RejectLink(file);
                string portable = name.Replace(_fs.Path.DirectorySeparatorChar, '/');
                if (MatchesOutput(name) || IsStockPayload(portable) || IsPlayerSetting(_fs, _root, portable))
                {
                    if (!remove && !input && name != relative)
                        file.Delete();
                    return;
                }

                bool loose = !IsRuntimeLocation(_fs, portable) ||
                    ModFolders.Any(folder => portable.StartsWith(folder + "/", _comparison));
                if (input)
                {
                    // A diff must read the original in place. A mismatched input will
                    // be rejected by the patcher, so leave it untouched.
                    if (!loose)
                        return;
                    using var stream = file.OpenRead();
                    if (!SHA256.HashData(stream).AsSpan().SequenceEqual(original))
                        return;
                }
                string backup = Preserve(file, name, copy: input);
                if (loose)
                    saved[name] = backup;
            }
        }

        private string Reserve()
        {
            if (_folder is not null)
                return _folder;
            try
            {
                string parent = _fs.Path.GetDirectoryName(_root) ?? throw new IOException("The installation has no parent folder.");
                string folder = _fs.Path.Combine(parent, $"Redux-preserved-{Guid.NewGuid():N}");
                if (_fs.Path.Exists(folder))
                    throw new IOException("The recovery folder already exists.");
                RejectLink(_fs.Directory.CreateDirectory(folder));
                return _folder = folder;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw CannotPreserve(_root, error);
            }
        }

        internal FileAction HandleFile(IFileInfo file, string relative)
        {
            // Reconsider each file at deletion time, including arrivals during a
            // long bundle revert. Only live directory entries supply path components.
            FileAction action = Classify(relative);
            if (action == FileAction.Preserve)
                Preserve(file, relative);
            return action;
        }

        private string Preserve(IFileInfo file, string relative, bool copy = false)
        {
            string folder = Reserve();
            string target = folder;
            try
            {
                RejectLink(file);
                RejectLink(_fs.DirectoryInfo.New(folder));
                string[] parts = relative.Split(_fs.Path.DirectorySeparatorChar);
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    target = _fs.Path.Combine(target, parts[i]);
                    RejectLink(_fs.Directory.CreateDirectory(target));
                }
                target = _fs.Path.Combine(target, file.Name);
                if (copy)
                    _fs.File.Copy(file.FullName, target, overwrite: false);
                else
                    _fs.File.Move(file.FullName, target, overwrite: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw CannotPreserve(file.FullName, error);
            }
            if (!_moved)
            {
                _moved = true;
                _log?.Invoke(LocalizationService.Default.Message("Install.LegacyFilesPreserved", folder));
            }
            return target;
        }

        private IOException CannotPreserve(string path, Exception error) =>
            LocalizationService.Default.Message("Cache.PreservationFailed", path, _folder ?? _root, error.ToLogMessage())
                .ToException(message => new IOException(message, error)
                    { Data = { [FullSourceInstallationService.RECOVERY_GUIDANCE] = true } });

        public void Dispose()
        {
            if (_folder is null || _moved)
                return;
            // A cancellation or rejected bundle revert can leave an empty reservation.
            // Never remove a folder recursively, even if no moves were recorded.
            try
            {
                RejectLink(_fs.DirectoryInfo.New(_folder));
                _fs.Directory.Delete(_folder);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke(LocalizationService.Default.Message("Install.LegacyFilesPreserved", _folder));
            }
        }
    }
}
