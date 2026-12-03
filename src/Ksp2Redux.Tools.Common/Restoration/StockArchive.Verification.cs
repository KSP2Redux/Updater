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

    private FileSystemStream OpenVerificationInput(string path, StockBaselineManifest expected, int bufferBytes,
        out SafeFileHandle? handle)
    {
        const FileOptions options = FileOptions.Asynchronous | FileOptions.SequentialScan;
        handle = null;
        if ((RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) &&
            _fileSystem is RealFileSystem &&
            _zipFileService.GetType() == typeof(Services.ZipFileService) &&
            expected.Files.Count >= ARCHIVE_READERS && expected.TotalBytes >= LARGE_ARCHIVE_MIN_BYTES)
        {
            handle = _fileSystem.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, options);
            try
            {
                return _fileSystem.FileStream.New(handle, FileAccess.Read, bufferBytes, true);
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
            for (int index = 0; index < ARCHIVE_READERS; index++)
            {
                ct.ThrowIfCancellationRequested();
                // Each cursor opens the object pinned by the original read-only handle. A changed path
                // cannot supply a different ZIP to one reader while another reader checks the manifest.
                SafeFileHandle? reader = ReopenArchiveReader(original);
                if (reader is null)
                    return false;
                handles.Add(reader);
                if (reader.IsInvalid)
                    return false;
            }

            using var timing = RecipePerformance.Measure("install-archive-entry-parallel");
            int end = 0;
            long assignedBytes = 0;
            var workers = new List<Task>(ARCHIVE_READERS);
            using var entries = new FileWorkProgress(InstallProgressMessages.VerifyingStockZipEntries, expected.Files.Count);
            for (int index = 0; index < ARCHIVE_READERS && end < expected.Files.Count; index++)
            {
                int first = end;
                long goal = expected.TotalBytes * (index + 1) / ARCHIVE_READERS;
                do
                {
                    assignedBytes += expected.Files[end++].Length;
                }
                while (end < expected.Files.Count && (index == ARCHIVE_READERS - 1 || assignedBytes < goal));

                int last = end;
                SafeFileHandle reader = handles[index];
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
