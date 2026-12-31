using System.IO.Abstractions;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class CacheService
{
    private enum FileAction { Restore, Leave, Preserve }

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
                string name = target.Replace('\\', '/');
                if (!name.EndsWith('/'))
                    _targets.Add(name);
                AddParents(name, _directories);
            }
        }

        internal static void AddParents(string name, HashSet<string> directories)
        {
            for (int slash = name.LastIndexOf('/'); slash > 0; slash = name.LastIndexOf('/'))
            {
                name = name[..slash];
                if (!directories.Add(name))
                    break;
            }
        }

        // A file can block a required directory, or sit underneath a path the
        // installer is about to replace as a whole. Only compare complete components.
        internal static bool Conflicts(string name, HashSet<string> files, HashSet<string> directories)
        {
            if (directories.Contains(name)) return true;
            while (true)
            {
                if (files.Contains(name)) return true;
                int slash = name.LastIndexOf('/');
                if (slash < 0) return false;
                name = name[..slash];
            }
        }

        internal void RecordOriginal(string name, byte[] hash) => _originalHashes[name] = hash;

        // A parked path or a streaming file can now be a directory containing
        // both patch outputs and player files. Only discard bytes we recognize.
        internal void ClearRestoreConflict(string path)
        {
            if (_fs.Directory.Exists(path))
            {
                var folder = _fs.DirectoryInfo.New(path);
                RejectLink(folder);
                foreach (var child in folder.GetFileSystemInfos())
                    ClearRestoreConflict(child.FullName);
                folder.Delete();
                return;
            }

            var file = _fs.FileInfo.New(path);
            if (!file.Exists)
                return;
            RejectLink(file);
            string relative = _fs.Path.GetRelativePath(_root, path);
            string name = relative.Replace(_fs.Path.DirectorySeparatorChar, '/');
            if (MatchesKnownFile(relative, _originalHashes.GetValueOrDefault(name)))
            {
                file.IsReadOnly = false;
                file.Delete();
                return;
            }
            Preserve(file, relative);
        }

        // A path can have both a stock and a patch fingerprint. Read it once.
        private bool MatchesKnownFile(string relative, byte[]? original = null)
        {
            byte[]? written = _patchOutputs?.GetValueOrDefault(relative);
            if (written is null && original is null)
                return false;
            using var input = _fs.FileStream.New(_fs.Path.Combine(_root, relative), FileMode.Open,
                FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            var hash = SHA256.HashData(input).AsSpan();
            return hash.SequenceEqual(written) || hash.SequenceEqual(original);
        }

        private FileAction Classify(string relative, bool checkContents = true)
        {
            string name = relative.Replace(_fs.Path.DirectorySeparatorChar, '/');
            // These have their own parking and removal rules. Explicit uninstall
            // still removes Redux settings unless the caller requested otherwise.
            if (name.Equals("uninstall.zip", _comparison) || name.Equals(Ksp2Install.PrepatchMarker, _comparison) ||
                IsPlayerSetting(_fs, _root, name) || name.StartsWith(CONFIG + "/", _comparison) ||
                name.StartsWith(BUNDLE_CONVERSION + "/", _comparison) || name.StartsWith(UNINSTALL_TEMP + "/", _comparison))
                return FileAction.Restore;

            byte[]? original = _originalHashes.GetValueOrDefault(name);
            if (_targets.Contains(name) && original is null)
                return FileAction.Restore;
            if (checkContents && MatchesKnownFile(relative, original))
                return FileAction.Restore;

            if (original is not null || IsRuntimeLocation(_fs, name))
                return FileAction.Preserve;
            return Conflicts(name, _targets, _directories) ? FileAction.Preserve : FileAction.Leave;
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
                root.Equals("pm_cache", ignoreCase) ||
                root.Equals("D3D12", ignoreCase) ||
                root.Equals("Kerbal Space Program 2_BurstDebugInformation_DoNotShip", ignoreCase) ||
                (slash < 0 && (name.EndsWith(".dll", ignoreCase) || name.EndsWith(".asi", ignoreCase) ||
                    name.EndsWith(".so", ignoreCase) || name.EndsWith(".dylib", ignoreCase)));
        }

        // Reserve by name before reverting bundles. Only a failed reservation needs
        // an early content check to tell if the restore can proceed without moving files.
        internal void ReserveIfNeeded(List<string> files)
        {
            if (!files.Exists(path => Classify(path, checkContents: false) == FileAction.Preserve))
                return;
            try
            {
                Reserve();
            }
            catch (IOException)
            {
                if (files.Exists(path => Classify(path) == FileAction.Preserve))
                    throw;
            }
        }

        internal void RetireSetting(string setting)
        {
            string relative = setting.Replace('/', _fs.Path.DirectorySeparatorChar);
            if (_patchOutputs?.ContainsKey(relative) != true)
                return;
            var file = _fs.FileInfo.New(_fs.Path.Combine(_root, relative));
            if (!file.Exists)
                return;
            RejectLink(file);
            if (MatchesKnownFile(relative))
                file.Delete();
        }

        // A patch can write into a directory that ordinary restoration skips.
        // Only visit branches containing recorded outputs. Remove empty parents
        // of those outputs so a displaced file can return to the same name.
        internal bool RetirePatchOutputs(string directory, string prefix)
        {
            if (!_outputFolders.Contains(prefix) || !_fs.Directory.Exists(directory))
                return false;
            var folder = _fs.DirectoryInfo.New(directory);
            RejectLink(folder);
            bool retired = false;
            foreach (var item in folder.GetFileSystemInfos())
            {
                string relative = _fs.Path.Combine(prefix, item.Name);
                if (item is IDirectoryInfo child)
                {
                    if (RetirePatchOutputs(item.FullName, relative))
                    {
                        retired = true;
                        if (!child.EnumerateFileSystemInfos().Any())
                            child.Delete();
                    }
                    continue;
                }
                if (_patchOutputs?.ContainsKey(relative) != true)
                    continue;
                RejectLink(item);
                if (MatchesKnownFile(relative))
                {
                    item.Delete();
                    retired = true;
                }
            }
            return retired;
        }

        internal void ProtectArchivedStreamingFiles()
        {
            foreach (string name in _originalHashes.Keys)
            {
                if (!IsStreamingFile(name))
                    continue;
                string path = _root;
                string[] parts = name.TrimEnd('/').Split('/');
                for (int i = 0; i < parts.Length; i++)
                {
                    path = _fs.Path.Combine(path, parts[i]);
                    // A file can block a required parent. An explicit directory
                    // entry in the ZIP does not own the contents of a live folder.
                    if (_fs.File.Exists(path) || (i == parts.Length - 1 && !name.EndsWith('/')))
                    {
                        ClearRestoreConflict(path);
                        break;
                    }
                    if (!_fs.Directory.Exists(path))
                        break;
                    RejectLink(_fs.DirectoryInfo.New(path));
                }
            }
        }

        internal bool IsStreamingFile(string name) =>
            name.StartsWith("KSP2_x64_Data/StreamingAssets/", _comparison);

        internal bool IsGeneratedStreamingPath(string name)
        {
            const string prefix = "KSP2_x64_Data/StreamingAssets/";
            if (!name.StartsWith(prefix, _comparison))
                return false;
            int end = name.IndexOf('/', prefix.Length);
            string folder = end < 0 ? name[prefix.Length..] : name[prefix.Length..end];
            return StreamingPurge.Any(item => item.Equals(folder, _comparison));
        }

        internal void ProtectConflict(string relative, PatchOperation.PatchAction action, byte[]? original,
            Dictionary<string, (string Path, bool Restore)> saved)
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
                if (IsStockPayload(portable) || (!input && MatchesKnownFile(name)))
                {
                    if (!remove && !input && name != relative)
                        file.Delete();
                    return;
                }

                if (input)
                {
                    // The patcher verifies the input before writing. If it expects a
                    // previous output, any other bytes will be left untouched.
                    if (original is { Length: 32 } && original.AsSpan().SequenceEqual(_patchOutputs?.GetValueOrDefault(name)))
                        return;
                    using var stream = file.OpenRead();
                    if (!SHA256.HashData(stream).AsSpan().SequenceEqual(original))
                        return;
                }
                string backup = Preserve(file, name, copy: input);
                // An older installation lacks our output index. A verified delta input
                // or removed tree in a Redux-only folder must not return over stock.
                // An Add can displace an unrelated player file, so undo that on rollback.
                saved[name] = (backup, !(input || remove) || !IsGeneratedStreamingPath(portable));
            }
        }

        internal static bool RestoreOnRollback(IFileSystem fs, string root, string name)
        {
            var comparison = PathComparer(fs, root) == StringComparer.OrdinalIgnoreCase
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string portable = name.Replace(fs.Path.DirectorySeparatorChar, '/');
            return !IsRuntimeLocation(fs, portable) || IsPlayerSetting(fs, root, portable) ||
                   portable.StartsWith(CONFIG + "/", comparison) ||
                   portable.StartsWith("KSP2_x64_Data/StreamingAssets/", comparison) ||
                   ModFolders.Any(folder => portable.StartsWith(folder + "/", comparison));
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
