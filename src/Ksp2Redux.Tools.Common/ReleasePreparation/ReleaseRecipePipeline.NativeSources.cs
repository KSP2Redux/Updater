using System.Runtime.InteropServices;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Ksp2Redux.Tools.Common.Transactions;
using Microsoft.Win32.SafeHandles;

namespace Ksp2Redux.Tools.Common.ReleasePreparation;

public partial class ReleaseRecipePipeline
{
    // Stable trees are a caller precondition. Rehash any source that could have been
    // reopened during reconstruction. Every staged output is verified independently.
    private sealed class NativeSourcePool : IDisposable
    {
        private readonly ReleaseRecipePipeline _owner;
        private readonly InstallTransactionEngine.StablePathListings _listings;
        private readonly Dictionary<string, Stream> _open = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _recent = new();
        private readonly List<SafeFileHandle> _pins = new();
        private readonly Dictionary<string, bool> _seekFreeDrives = new(StringComparer.OrdinalIgnoreCase);

        internal NativeSourcePool(ReleaseRecipePipeline owner, InstallTransactionEngine.StablePathListings? listings = null)
        {
            _owner = owner;
            _listings = listings ?? new InstallTransactionEngine.StablePathListings();
        }

        internal NativeView Create(string path, long length, bool pin = false)
        {
            SafeFileHandle? handle = pin ? TryPin(path) : null;
            if (handle is not null)
            {
                _pins.Add(handle);
                RecipePerformance.ObserveSourceHandles(_open.Count + _pins.Count);
            }
            return new NativeView(this, path, length, handle);
        }

        private SafeFileHandle? TryPin(string path)
        {
            try
            {
                var drive = _owner._fileSystem.DriveInfo.New(_owner._fileSystem.Path.GetPathRoot(path)!);
                if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
                    return null;

                // Deny write and delete sharing from the first hash through the last read.
                return _owner._fileSystem.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // The ordinary pool still has to open, validate and hash the file.
                return null;
            }
        }

        private bool CanReadConcurrently(string path)
        {
            string root = _owner._fileSystem.Path.GetPathRoot(path)!;
            if (_seekFreeDrives.TryGetValue(root, out bool seekFree))
                return seekFree;

            // Fixed drives include spinning disks. Keep sequential reads if the volume
            // cannot report its seek penalty, including when the metadata open is denied.
            seekFree = HasNoSeekPenalty(root);
            _seekFreeDrives.Add(root, seekFree);
            return seekFree;
        }

        private static bool HasNoSeekPenalty(string root)
        {
            const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
            const int STORAGE_DEVICE_SEEK_PENALTY_PROPERTY = 7;
            if (root.Length != 3 || root[1] != ':')
                return false;

            using SafeFileHandle volume = CreateFileW($@"\\.\{root[..2]}", 0, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
            if (volume.IsInvalid)
                return false;

            // STORAGE_PROPERTY_QUERY with PropertyStandardQuery and no additional parameters.
            int[] query = { STORAGE_DEVICE_SEEK_PENALTY_PROPERTY, 0, 0 };
            var descriptor = new byte[12];
            // DEVICE_SEEK_PENALTY_DESCRIPTOR holds Version, Size and then IncursSeekPenalty.
            return DeviceIoControl(volume, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length * sizeof(int),
                descriptor, descriptor.Length, out int bytes, IntPtr.Zero) && bytes == descriptor.Length &&
                BitConverter.ToInt32(descriptor, 4) == descriptor.Length && descriptor[8] == 0;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static safe extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            FileMode disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static safe extern bool DeviceIoControl(SafeFileHandle handle, uint code, int[] query, int queryLength,
            [Out] byte[] result, int resultLength, out int bytes, IntPtr overlapped);

        private Stream Get(string path, long length)
        {
            if (_open.TryGetValue(path, out var existing))
            {
                _recent.Remove(path);
                _recent.AddLast(path);
                return existing;
            }
            if (_open.Count == 16)
            {
                string victim = _recent.First!.Value;
                _recent.RemoveFirst();
                _open[victim].Dispose();
                _open.Remove(victim);
            }
            Stream input = _owner.OpenRead(path, _listings);
            if (input.Length != length)
            {
                input.Dispose();
                throw new InvalidDataException("A matching source changed length.");
            }
            _open.Add(path, input);
            RecipePerformance.ObserveSourceHandles(_open.Count + _pins.Count);
            _recent.AddLast(path);
            return input;
        }

        public void Dispose()
        {
            foreach (SafeFileHandle handle in _pins)
            {
                handle.Dispose();
            }
            _pins.Clear();
            foreach (Stream input in _open.Values)
                input.Dispose();
            _open.Clear();
        }

        internal sealed class NativeView : Stream
        {
            private readonly NativeSourcePool _pool;
            private readonly string _path;
            private readonly long _length;
            private readonly SafeFileHandle? _pin;

            internal NativeView(NativeSourcePool pool, string path, long length, SafeFileHandle? pin)
            {
                _pool = pool;
                _path = path;
                _length = length;
                _pin = pin;
            }

            internal bool CanHashInParallel => _pin is not null && _pool.CanReadConcurrently(_path);

            internal bool ReuseVerification(StockBaselineFile expected) =>
                _pin is not null && _pool._owner.VerifiedInputs?.MatchesVerification(_path, expected, _pin) == true;

            internal void Recheck(BundleRecipeSource expected, InstallTransactionEngine.StablePathListings listings,
                CancellationToken ct)
            {
                var owner = _pool._owner;
                if (_pin is null)
                {
                    // A cached reader can point at an unlinked file and skips live stream checks.
                    using Stream liveInput = owner.OpenRead(_path, listings);
                    Verify(liveInput, expected.Length, expected.Sha256, ct);
                    return;
                }

                owner._pathValidator.ValidateStableControlledPath(_path, listings);
                using var current = owner._fileSystem.File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (RandomAccess.GetLength(current) != expected.Length)
                    throw new InvalidDataException("A matching source changed length.");
                if (WindowsFileIdentity.TryGet(_pin, out var original) && WindowsFileIdentity.TryGet(current, out var live))
                {
                    if (original != live)
                        throw new InvalidDataException("A matching source changed identity.");
                    return;
                }

                // If file IDs are unavailable, hash the file at the current path.
                using Stream input = owner._fileSystem.FileStream.New(current, FileAccess.Read);
                Verify(input, expected.Length, expected.Sha256, ct);
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _pin is null ? _length : RandomAccess.GetLength(_pin);
            public override long Position { get; set; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                using var ioTime = RecipePerformance.Measure("matching-source-native-read-io");
                if (_pin is not null)
                {
                    int countRead = RandomAccess.Read(_pin, buffer.AsSpan(offset, count), Position);
                    Position += countRead;
                    return countRead;
                }
                Stream input = _pool.Get(_path, Length);
                input.Position = Position;
                int read = input.Read(buffer, offset, count);
                Position += read;
                return read;
            }
            public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(Position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
