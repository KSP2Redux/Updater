using System.IO.Abstractions;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    /// <summary>Bounded directory-name index for a phase with stable names.</summary>
    /// <remarks>In a private manifest stage, callers may create or consume each case-unique name once.
    /// Use fresh listings for the next phase.</remarks>
    public sealed class StablePathListings
    {
        private const long MAX_BYTES = 16 * 1024 * 1024;
        private readonly object _gate = new();
        private readonly Dictionary<string, Dictionary<string, string?>?> _directories = new(StringComparer.Ordinal);
        private long _remaining = MAX_BYTES;

        internal bool TryGetEntry(IFileSystem fs, string parent, string name, out string? entry, out bool listed)
        {
            lock (_gate)
            {
                if (!_directories.TryGetValue(parent, out var names) && _remaining >= 128 + 2L * parent.Length)
                {
                    _remaining -= 128 + 2L * parent.Length;
                    names = ReadNames(fs, parent);
                    _directories.Add(parent, names);
                }

                // Most callers check a miss against the live directory. Null records an ambiguous case-insensitive name.
                entry = null;
                listed = names is not null;
                return names is not null && names.TryGetValue(name, out entry);
            }
        }

        private Dictionary<string, string?>? ReadNames(IFileSystem fs, string parent)
        {
            var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            long remaining = _remaining;
            foreach (string path in fs.Directory.EnumerateFileSystemEntries(parent))
            {
                string name = fs.Path.GetFileName(path);
                remaining -= 96 + 2L * (path.Length + name.Length);
                if (remaining < 0)
                    return null;
                if (!names.TryAdd(name, path))
                    names[name] = null;
            }
            _remaining = remaining;
            return names;
        }
    }
}
