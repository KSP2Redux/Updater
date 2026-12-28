using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Services;
using System.IO.Abstractions;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Testably.Abstractions;

namespace Ksp2Redux.Tools.Common.Restoration;

public partial class StockArchive
{
    private const int ARCHIVE_READERS = 4;
    private const long LARGE_ARCHIVE_MIN_BYTES = 128L * 1024 * 1024;

    private bool CanUseParallelReaders(int count, long bytes) =>
        (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) &&
        _fileSystem is RealFileSystem &&
        _zipFileService.GetType() == typeof(ZipFileService) && count >= ARCHIVE_READERS && bytes >= LARGE_ARCHIVE_MIN_BYTES;

    internal FileSystemStream OpenVerificationInput(string path, StockBaselineManifest expected, int bufferBytes,
        out SafeFileHandle? handle, bool asynchronous = true)
    {
        FileOptions options = asynchronous ? FileOptions.Asynchronous | FileOptions.SequentialScan : FileOptions.SequentialScan;
        handle = null;
        if (CanUseParallelReaders(expected.Files.Count, expected.TotalBytes))
        {
            handle = _fileSystem.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, options);
            try
            {
                return _fileSystem.FileStream.New(handle, FileAccess.Read, bufferBytes, asynchronous);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        return _fileSystem.FileStream.New(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferBytes, options);
    }

    private async Task VerifyFileAsync(FileSystemStream input, SafeFileHandle? handle, StockBaselineManifest expected,
        CancellationToken ct)
    {
        using var timing = RecipePerformance.Measure("install-archive-entry-verify-total");
        if (handle is not null &&
            await TryVerifyParallelAsync(input, handle, expected, ct).ConfigureAwait(false))
            return;

        await VerifyAsync((Stream)input, expected, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryVerifyParallelAsync(FileSystemStream input, SafeFileHandle original,
        StockBaselineManifest expected, CancellationToken ct)
    {
        byte[] manifestBytes = ValidateContract(expected);
        ct.ThrowIfCancellationRequested();
        ValidateArchiveStream(input, expected, ct);
        input.Position = 0;
        using (var archive = _zipFileService.NewArchive(input, ZipArchiveMode.Read, true))
            _ = InspectCanonicalEntries(archive, expected, manifestBytes, ct, out _);
        input.Position = 0;

        var handles = new List<SafeFileHandle>(ARCHIVE_READERS);
        try
        {
            if (!TryOpenReaders(original, handles, ct))
                return false;

            using var timing = RecipePerformance.Measure("install-archive-entry-parallel");
            var workers = new List<Task>(ARCHIVE_READERS);
            using var entries = new FileWorkProgress(InstallProgressMessages.VerifyingStockZipEntries, expected.Files.Count);
            foreach (var (reader, first, last) in ReaderRanges(handles, expected.Files, expected.TotalBytes))
            {
                workers.Add(Task.Run(() => VerifyArchiveRange(reader, expected.Files, first, last, entries, ct), ct));
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
            return true;
        }
        finally
        {
            foreach (SafeFileHandle handle in handles)
                handle.Dispose();
        }
    }

    // Open all cursors on the pinned object before starting work. If reopening is unavailable,
    // callers can still use the original archive without having written any files.
    private bool TryOpenReaders(SafeFileHandle original, List<SafeFileHandle> handles, CancellationToken ct)
    {
        for (int index = 0; index < ARCHIVE_READERS; index++)
        {
            ct.ThrowIfCancellationRequested();
            SafeFileHandle? reader = ReopenArchiveReader(original);
            if (reader is null)
                return false;
            handles.Add(reader);
            if (reader.IsInvalid)
                return false;
        }
        return true;
    }

    private static IEnumerable<(SafeFileHandle Reader, int First, int Last)> ReaderRanges(
        List<SafeFileHandle> handles, IReadOnlyList<StockBaselineFile> files, long totalBytes)
    {
        int end = 0;
        long assignedBytes = 0;
        for (int index = 0; index < handles.Count; index++)
        {
            int first = end;
            // Keep one entry per remaining reader and stop at the nearer byte boundary.
            int limit = files.Count - (handles.Count - index - 1);
            long goal = totalBytes * (index + 1) / handles.Count;
            do
            {
                assignedBytes += files[end++].Length;
            }
            while (end < limit && (index == handles.Count - 1 ||
                Math.Abs(assignedBytes + files[end].Length - goal) <= Math.Abs(assignedBytes - goal)));
            yield return (handles[index], first, end);
        }
    }

    private bool TryReadPinnedFiles(SafeFileHandle original, IReadOnlyList<StockBaselineFile> files,
        Action<int, Stream> consume, CancellationToken ct)
    {
        long totalBytes = files.Sum(file => file.Length);
        if (!CanUseParallelReaders(files.Count, totalBytes))
            return false;

        var handles = new List<SafeFileHandle>(ARCHIVE_READERS);
        try
        {
            if (!TryOpenReaders(original, handles, ct))
                return false;
            var options = new ParallelOptions { MaxDegreeOfParallelism = ARCHIVE_READERS, CancellationToken = ct };
            Parallel.ForEach(ReaderRanges(handles, files, totalBytes), options, (range, state) =>
            {
                using var cursor = _fileSystem.FileStream.New(range.Reader, FileAccess.Read, _limits.BufferBytes);
                using var archive = _zipFileService.NewArchive(cursor, ZipArchiveMode.Read, true);
                for (int index = range.First; index < range.Last && !state.ShouldExitCurrentIteration; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    string path = files[index].Path;
                    var entry = archive.GetEntry(path) ?? throw new InvalidDataException($"ZIP entry is missing: '{path}'.");
                    using Stream content = entry.Open();
                    consume(index, content);
                }
            });
            return true;
        }
        finally
        {
            foreach (SafeFileHandle handle in handles)
                handle.Dispose();
        }
    }

    private SafeFileHandle? ReopenArchiveReader(SafeFileHandle original)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return ReOpenFile(original, 0x80000000, 1, 0x08000000);
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return null;

        try
        {
            // The caller holds the original read-only stream open until all readers finish.
            string descriptor = $"/proc/self/fd/{original.DangerousGetHandle()}";
            return _fileSystem.File.OpenHandle(descriptor, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.SequentialScan);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void VerifyArchiveRange(SafeFileHandle handle, IReadOnlyList<StockBaselineFile> files, int first, int last,
        FileWorkProgress entries, CancellationToken ct)
    {
        using FileSystemStream input = _fileSystem.FileStream.New(handle, FileAccess.Read, _limits.BufferBytes);
        using var archive = _zipFileService.NewArchive(input, ZipArchiveMode.Read, true);
        var buffer = new byte[_limits.BufferBytes];
        for (int index = first; index < last; index++)
        {
            ct.ThrowIfCancellationRequested();
            using var item = entries.BeginFile();
            StockBaselineFile file = files[index];
            var entry = archive.GetEntry(file.Path) ?? throw new InvalidDataException($"ZIP entry is missing: '{file.Path}'.");
            using Stream content = entry.Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = file.Length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int read = content.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (read == 0)
                    throw new InvalidDataException($"Content is truncated: '{file.Path}'.");
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
            if (content.ReadByte() != -1)
                throw new InvalidDataException($"Content exceeds expected length: '{file.Path}'.");
            if (Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
                throw new InvalidDataException($"SHA-256 differs from the baseline: '{file.Path}'.");
            item.Complete();
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static safe extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, uint share, uint flags);
}
