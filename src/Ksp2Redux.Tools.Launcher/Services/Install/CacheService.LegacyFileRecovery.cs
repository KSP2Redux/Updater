using System.IO.Abstractions;
using Ksp2Redux.Tools.Common.Wrappers;
using Ksp2Redux.Tools.Launcher.Localization;
using Ksp2Redux.Tools.Launcher.Models;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

public partial class CacheService
{
    // A legacy ZIP only inventories the original installation. It cannot tell which
    // later additions came from patches. Keep them out of the restored game, including
    // DLLs that would otherwise be loaded on its next launch.
    private sealed class LegacyFileRecovery : IDisposable
    {
        private readonly IFileSystem _fs;
        private readonly string _root;
        private readonly Action<LogMessage>? _log;
        private readonly HashSet<string> _original;
        private readonly StringComparison _comparison;
        private string? _folder;
        private bool _moved;

        internal LegacyFileRecovery(IFileSystem fs, string root, IReadOnlyList<IZipArchiveEntry> entries, Action<LogMessage>? log)
        {
            _fs = fs;
            _root = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(root));
            _log = log;
            var comparer = PathComparer(fs, root);
            _comparison = comparer == StringComparer.OrdinalIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            _original = entries.Select(entry => entry.FullName.Replace(fs.Path.DirectorySeparatorChar, '/')).ToHashSet(comparer);
            _original.Add("uninstall.zip");
            _original.Add(Ksp2Install.PrepatchMarker);
        }

        private bool ShouldKeep(string relative)
        {
            string name = relative.Replace(_fs.Path.DirectorySeparatorChar, '/');
            // These have their own parking and removal rules. Explicit uninstall
            // still removes Redux settings unless the caller requested otherwise.
            return !_original.Contains(name) && !IsPlayerSetting(_fs, _root, name) &&
                !name.StartsWith(CONFIG + "/", _comparison) &&
                !name.StartsWith(BUNDLE_CONVERSION + "/", _comparison) &&
                !name.StartsWith(UNINSTALL_TEMP + "/", _comparison);
        }

        // Find out whether the parent is writable before undoing any bundle edits.
        internal void ReserveIfNeeded(List<string> files)
        {
            if (files.Exists(ShouldKeep))
                Reserve();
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

        internal bool TryKeep(IFileInfo file, string relative)
        {
            if (!ShouldKeep(relative))
                return false;

            // Reconsider each file at deletion time, including arrivals during a
            // long bundle revert. Only live directory entries supply path components.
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
            return true;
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
