using System.Collections.Concurrent;
using System.IO.Abstractions;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;
using Microsoft.Win32.SafeHandles;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    // One operation owns these read handles. Each writer consumes its own pin.
    // Disposing the group also releases every unconsumed pin on cancellation or failure.
    internal sealed class ReadPins(HashSet<string> selected) : IDisposable
    {
        private readonly HashSet<string> _published = new(StringComparer.Ordinal);

        internal bool Includes(string path) => selected.Contains(path) || IsPublished(path);
        internal bool IsPublished(string path) => _published.Contains(path);
        internal readonly ConcurrentDictionary<string, (FileSystemStream Stream, WindowsFileIdentity Identity, StockBaselineFile File)> Held =
            new(StringComparer.Ordinal);

        internal void Release(string path)
        {
            if (Held.TryRemove(path, out var held))
                held.Stream.Dispose();
        }

        // Publication is serial. Only the verified file itself can carry its handle to the new name.
        internal void FollowRename(string source, string destination)
        {
            if (!Held.TryRemove(source, out var held))
                return;
            if (!Held.TryAdd(destination, held))
            {
                held.Stream.Dispose();
                throw new InvalidDataException($"Duplicate publication path at '{destination}'.");
            }
            _published.Add(destination);
        }

        // Ownership passes to the queued job before the coordinator releases its lease.
        internal ReadPins Detach()
        {
            var next = new ReadPins([]);
            foreach (var pair in Held)
                next.Held[pair.Key] = pair.Value;
            Held.Clear();
            return next;
        }

        // A fresh retirement must independently select each slot. Published pins recheck
        // the live name, file identity and readable range before any deletion is allowed.
        internal void AdoptRemovals(ReadPins source)
        {
            foreach (string path in source.Held.Keys)
            {
                if (!selected.Contains(path) || !source.Held.TryRemove(path, out var pin))
                    continue;
                Held[path] = pin;
                _published.Add(path);
            }
            source.Dispose();
        }

        // Reconstruction and immediate stock admission each open the live file. The
        // original read handle must stay open without a gap until both have finished.
        internal bool MatchesVerification(string path, StockBaselineFile expected, SafeFileHandle current) =>
            Held.TryGetValue(path, out var held) && held.Stream.CanRead && held.File == expected &&
            WindowsFileIdentity.TryGet(current, out var live) && held.Identity == live &&
            RandomAccess.GetLength(current) == expected.Length;

        public void Dispose()
        {
            foreach (var pin in Held.Values)
                pin.Stream.Dispose();
            Held.Clear();
        }
    }

    internal ReadPins? SelectPublicationPins(InstallTransactionPlan plan)
    {
        var removals = (plan.InstallRoot, plan.Current.Files.Where(plan.IsMovedUndo));
        return plan.UsesDirectPublication
            ? SelectReadPins(removals, (plan.SourceRoot, plan.Target.Files.Where(plan.MovesSourceFile)))
            : SelectReadPins(removals);
    }

    internal ReadPins? SelectReadPins(params (string Root, IEnumerable<StockBaselineFile> Files)[] trees)
    {
        if (!IsNativeWindows)
            return null;
        // Two names for one file always have the same verified bytes. Exclude possible hard links
        // across all participating trees so a pin cannot block the other name's rename or deletion.
        var selected = trees.SelectMany(tree => tree.Files.Where(file => file.Length >= 8 * 1024 * 1024)
                .Select(file => (tree.Root, File: file)))
            .GroupBy(entry => entry.File.Sha256, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.First())
            .OrderByDescending(entry => entry.File.Length).Take(256)
            .Select(entry => At(entry.Root, entry.File.Path)).ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0)
            return null;
        try
        {
            foreach (string root in trees.Select(tree => _fileSystem.Path.GetPathRoot(tree.Root)!).Distinct())
            {
                var drive = _fileSystem.DriveInfo.New(root);
                if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
                    return null;
            }
            return new ReadPins(selected);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal bool VerifyAndHold(ReadPins pins, string path, StockBaselineFile file, StablePathListings? listings,
        CancellationToken ct, bool allowMismatch = false, bool directPublication = false, FileWorkProgress.WorkItem item = default)
    {
        if (directPublication)
            DiskPath(path);
        Safe(path, listings);
        if (allowMismatch && !_fileSystem.File.Exists(path))
            return false;
        // Only private additions need to admit the staging check's DELETE access.
        FileShare share = directPublication ? FileShare.Read | FileShare.Delete : FileShare.Read;
        var handle = _fileSystem.File.OpenHandle(path, FileMode.Open, FileAccess.Read, share, FileOptions.SequentialScan);
        FileSystemStream? input = null;
        bool held = false;
        try
        {
            if (RandomAccess.GetLength(handle) != file.Length)
            {
                if (allowMismatch)
                    return false;
                throw new InvalidDataException($"Unexpected length at '{path}'.");
            }
            bool verified = pins.MatchesVerification(path, file, handle);
            if (verified && !pins.IsPublished(path))
                return true;
            // The live handle now denies both writes and renames through commit.
            // It overlaps the original handle, so a matching identity needs no second hash.
            pins.Release(path);
            input = _fileSystem.FileStream.New(handle, FileAccess.Read, 1, false);
            try
            {
                if (!verified || !IsNativeWindows || !CanReadWindowsRange(handle, file.Length))
                    VerifyStream(item.TrackFile(input, file.Length), null, file, ct);
            }
            catch (InvalidDataException) when (allowMismatch)
            {
                return false;
            }
            if (!WindowsFileIdentity.TryGet(handle, out var identity))
                return true;
            held = pins.Held.TryAdd(path, (input, identity, file));
            if (!held)
                throw new InvalidDataException($"Duplicate verified path at '{path}'.");
            return true;
        }
        finally
        {
            if (!held)
            {
                input?.Dispose();
                handle.Dispose();
            }
        }
    }

    // Overlap the original restrictive handle with one that admits just the rename.
    // Never retain a hard link that might prevent another path from being moved.
    private SafeFileHandle? OpenRemovalBridge(string source, StockBaselineFile file, ReadPins? pins)
    {
        if (pins?.Held.ContainsKey(source) != true)
            return null;
        Safe(source);
        var handle = _fileSystem.File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (pins.MatchesVerification(source, file, handle) && WindowsFileIdentity.HasSingleLink(handle))
                return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        handle.Dispose();
        return null;
    }

    private void HoldRemovedFile(SafeFileHandle bridge, string destination, StockBaselineFile slot, ReadPins removals)
    {
        Safe(destination);
        var handle = _fileSystem.File.OpenHandle(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        FileSystemStream? stream = null;
        bool held = false;
        try
        {
            if (!WindowsFileIdentity.TryGet(bridge, out var original) || !WindowsFileIdentity.TryGet(handle, out var current))
                return;
            if (original != current || RandomAccess.GetLength(handle) != slot.Length)
                throw new InvalidDataException($"Moved original changed at '{destination}'.");
            if (!WindowsFileIdentity.HasSingleLink(handle))
                return;
            stream = _fileSystem.FileStream.New(handle, FileAccess.Read, 1, false);
            held = removals.Held.TryAdd(destination, (stream, current, slot));
            if (!held)
                throw new InvalidDataException($"Duplicate removal slot at '{destination}'.");
        }
        finally
        {
            if (!held)
            {
                stream?.Dispose();
                handle.Dispose();
            }
        }
    }

    private static bool CheckLengthAndReadPin(string path, StockBaselineFile file, SafeFileHandle current, ReadPins? pins)
    {
        if (RandomAccess.GetLength(current) != file.Length)
            throw new InvalidDataException($"Verified file changed length at '{path}'.");
        if (pins is null || !pins.Held.TryGetValue(path, out var held))
            return false;
        if (!held.Stream.CanRead || !WindowsFileIdentity.TryGet(current, out var live))
        {
            pins.Release(path);
            return false;
        }
        if (held.File != file || live != held.Identity)
            throw new InvalidDataException($"Verified file identity changed at '{path}'.");
        return true;
    }

    private void RequireMutationMatch(string path, StockBaselineFile file, ReadPins? pins, StablePathListings? listings = null,
        bool releasePin = true)
    {
        if (pins?.Held.ContainsKey(path) == true)
        {
            // A source pin permits renames. Always check the live spelling, streams and volume.
            Safe(path);
            using var current = _fileSystem.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (CheckLengthAndReadPin(path, file, current, pins))
            {
                if (releasePin)
                    pins.Release(path);
                return;
            }
        }
        RequireMatch(path, file, listings);
    }
}
