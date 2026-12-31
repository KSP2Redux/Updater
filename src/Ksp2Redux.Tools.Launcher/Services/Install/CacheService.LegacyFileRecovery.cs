using System.IO.Abstractions;
using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Patching;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class CacheService
{
    private enum FileAction { Restore, Leave, Preserve }

    internal static List<string> LooseFiles(IFileSystem fs, string root)
    {
        List<string> files = [];
        ValidateRestoreTree(fs, root, files: files);
        files.RemoveAll(path => LegacyFileRecovery.IsStockPayload(path.Replace(fs.Path.DirectorySeparatorChar, '/')) ||
            IsPlayerSetting(fs, root, path));
        return files;
    }

    // The ZIP knows the original installation, but only a patch knows its own new
    // destinations. Check those just before applying each patch, including prepatches.
    internal static void ProtectPatchConflicts(IFileSystem fs, string root, List<string> retained,
        Ksp2Patch patch, Action<LogMessage> log)
    {
        if (retained.Count == 0) return;
        using var recovery = new LegacyFileRecovery(fs, root, patch.ReplacementPaths(root), log);
        recovery.ProtectConflicts(retained);
    }

    private sealed class LegacyFileRecovery : IDisposable
    {
        private readonly IFileSystem _fs;
        private readonly string _root;
        private readonly Action<LogMessage>? _log;
        private readonly HashSet<string> _targets;
        private readonly HashSet<string> _directories;
        private readonly Dictionary<string, byte[]> _originalHashes;
        private readonly StringComparison _comparison;
        private string? _folder;
        private bool _moved;

        internal LegacyFileRecovery(IFileSystem fs, string root, IEnumerable<string> targets, Action<LogMessage>? log)
        {
            _fs = fs;
            _root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(root));
            _log = log;
            var comparer = PathComparer(fs, root);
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

            // Old snapshots include personal files even inside runtime folders.
            // Check those before applying the broader rule for stale additions.
            if (_originalHashes.TryGetValue(name, out var original))
            {
                using var input = _fs.File.OpenRead(_fs.Path.Combine(_root, relative));
                return SHA256.HashData(input).AsSpan().SequenceEqual(original) ? FileAction.Restore : FileAction.Preserve;
            }
            if (_targets.Contains(name)) return FileAction.Restore;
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

        internal void ProtectConflicts(List<string> retained)
        {
            var emptyParents = new HashSet<string>(_targets.Comparer);
            retained.RemoveAll(relative =>
            {
                string name = relative.Replace(_fs.Path.DirectorySeparatorChar, '/');
                if (!Conflicts(name)) return false;

                string path = _root;
                RejectLink(_fs.DirectoryInfo.New(path));
                foreach (var part in relative.Split(_fs.Path.DirectorySeparatorChar))
                {
                    path = _fs.Path.Combine(path, part);
                    if (_fs.Directory.Exists(path))
                        RejectLink(_fs.DirectoryInfo.New(path));
                }
                if (_fs.File.Exists(path))
                    Preserve(_fs.FileInfo.New(path), relative);

                // A file target may have been a directory full of personal files.
                // Remove only the now-empty directories blocking the patch.
                for (int slash = name.LastIndexOf('/'); slash > 0; slash = name.LastIndexOf('/'))
                {
                    name = name[..slash];
                    if (!Conflicts(name) || _directories.Contains(name)) break;
                    emptyParents.Add(name);
                }
                return true;
            });
            foreach (string parent in emptyParents.OrderByDescending(path => path.Length))
            {
                var directory = _fs.DirectoryInfo.New(_fs.Path.Combine(_root, parent));
                if (!directory.Exists) continue;
                RejectLink(directory);
                directory.Delete();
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

        private void Preserve(IFileInfo file, string relative)
        {
            string folder = Reserve();
            try
            {
                RejectLink(file);
                RejectLink(_fs.DirectoryInfo.New(folder));
                string target = folder;
                string[] parts = relative.Split(_fs.Path.DirectorySeparatorChar);
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    target = _fs.Path.Combine(target, parts[i]);
                    RejectLink(_fs.Directory.CreateDirectory(target));
                }
                _fs.File.Move(file.FullName, _fs.Path.Combine(target, file.Name), overwrite: false);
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
