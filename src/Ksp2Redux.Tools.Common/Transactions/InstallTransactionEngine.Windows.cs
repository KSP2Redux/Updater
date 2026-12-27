using System.ComponentModel;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Win32.SafeHandles;

using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    private const string WINDOWS_PUBLICATION_AUTHORITY = "windows-publication-v1";
    private const string WINDOWS_SIBLING_AUTHORITY = "windows-publication-v2";
    [SupportedOSPlatform("windows")]
    private const AccessControlSections WINDOWS_SECURITY_SECTIONS =
        AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;

    [SupportedOSPlatformGuard("windows")]
    internal bool IsNativeWindows => _fileSystem is Testably.Abstractions.RealFileSystem &&
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    // The filesystem abstraction has no ACL-read or security-at-creation API.
    // These BCL calls are confined to the guarded real Windows filesystem bridge.
#pragma warning disable RS0030
    [SupportedOSPlatform("windows")]
    private byte[] ReadWindowsFileSecurity(string path, StablePathListings? listings = null)
    {
        Safe(path, listings);
        return ReadValidatedWindowsFileSecurity(path);
    }

    // Only use between a path check and the next mutation boundary.
    [SupportedOSPlatform("windows")]
    private static byte[] ReadValidatedWindowsFileSecurity(string path)
        => FileSystemAclExtensions.GetAccessControl(new FileInfo(path), WINDOWS_SECURITY_SECTIONS)
            .GetSecurityDescriptorBinaryForm();

    [SupportedOSPlatform("windows")]
    private static byte[]? TryReadWindowsDirectorySecurity(string directory)
    {
        try
        {
            return FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(directory), WINDOWS_SECURITY_SECTIONS)
                .GetSecurityDescriptorBinaryForm();
        }
        catch (UnauthorizedAccessException)
        {
            // A directory can allow creation without granting READ_CONTROL. Probe each file there.
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private void RequireWindowsFileSecurity(string path, byte[] expected)
    {
        Safe(path);
        RequireValidatedWindowsFileSecurity(path, expected);
    }

    [SupportedOSPlatform("windows")]
    private static void RequireValidatedWindowsFileSecurity(string path, byte[] expected)
    {
        if (!ReadValidatedWindowsFileSecurity(path).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Windows owner, group, DACL or descriptor control changed. Evidence retained.");
    }

    [SupportedOSPlatform("windows")]
    private bool WindowsFileSecurityMatches(string path, byte[] expected)
        => ReadWindowsFileSecurity(path).AsSpan().SequenceEqual(expected);

    [SupportedOSPlatform("windows")]
    private void CopyWindowsSecurityVerified(Stream input, string destination, Restoration.StockBaselineFile file,
        CancellationToken ct, string name, string securitySource, (InstallTransactionPlan Plan, int Index)? sibling)
    {
        Safe(destination);
        string candidate = destination;
        if (sibling is { } owned)
        {
            if (!HasWindowsSiblingAuthority(owned.Plan))
                throw new InvalidDataException("Security-copy sibling requires complete versioned ownership.");
            Restoration.StockBaselineFile old = owned.Plan.Current.Files[owned.Index];
            if (!owned.Plan.RequiresUndoBlob(old) || (file != old && file != owned.Plan.TargetFile(old.Path)))
                throw new InvalidDataException("Security-copy content differs from its finite plan slot.");
            candidate = WindowsSecurityCandidate(owned.Plan, owned.Index);
            Safe(candidate);
            RequireAbsent(candidate);
        }
        byte[] expected = ReadWindowsFileSecurity(securitySource);
        var security = new FileSecurity();
        security.SetSecurityDescriptorBinaryForm(expected, WINDOWS_SECURITY_SECTIONS);
        Mutate($"{name}:open", () =>
        {
            // Original and parent permissions remain untouched. Only a fresh owned candidate is created.
            // Windows can drop the auto-inherited control bit when given an explicit descriptor at creation.
            // Create an inheriting sibling in its final parent and qualify its complete descriptor before writing bytes.
            var descriptor = new RawSecurityDescriptor(expected, 0);
            bool inherit = sibling is not null && descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclAutoInherited)
                && !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected);
            using FileStream output = inherit
                ? new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BUFFER_BYTES)
                : FileSystemAclExtensions.Create(new FileInfo(candidate), FileMode.CreateNew,
                    FileSystemRights.Write | FileSystemRights.ReadPermissions, FileShare.None, BUFFER_BYTES,
                    FileOptions.None, security);
            if (inherit && !FileSystemAclExtensions.GetAccessControl(output).GetSecurityDescriptorBinaryForm().AsSpan().SequenceEqual(expected))
            {
                SetWindowsFileAccess(candidate, expected);
                if (!FileSystemAclExtensions.GetAccessControl(output).GetSecurityDescriptorBinaryForm().AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("Inherited candidate permissions differ from the original. Evidence retained.");
            }
            VerifyStream(input, output, file, ct, name);
            Mutate($"{name}:flush", () => output.Flush(true));
        });
        if (sibling is not null)
            Mutate($"{name}:security", () =>
            {
                Safe(candidate);
                RequireMatch(candidate, file);
                RequireWindowsFileSecurity(securitySource, expected);
                if (!WindowsFileSecurityMatches(candidate, expected))
                    SetWindowsFileAccess(candidate, expected);
                RequireWindowsFileSecurity(candidate, expected);
            });
        RequireWindowsFileSecurity(securitySource, expected);
        RequireWindowsFileSecurity(candidate, expected);
        if (sibling is not null)
            Mutate($"{name}:transfer", () =>
            {
                Safe(candidate);
                RequireMatch(candidate, file);
                RequireWindowsFileSecurity(candidate, expected);
                RequireAbsent(destination);
                Restoration.StockArchive.PublishFile(_fileSystem, candidate, destination, false);
                FlushParent(candidate);
                FlushParent(destination);
                RequireWindowsFileSecurity(destination, expected);
            });
        RequireMatch(destination, file);
        RequireWindowsFileSecurity(securitySource, expected);
        RequireWindowsFileSecurity(destination, expected);
        FlushParent(destination);
    }
    [SupportedOSPlatform("windows")]
    private static void SetWindowsFileAccess(string path, byte[] expected)
    {
        var access = new FileSecurity();
        access.SetSecurityDescriptorBinaryForm(expected, AccessControlSections.Access);
        FileSystemAclExtensions.SetAccessControl(new FileInfo(path), access);
    }
#pragma warning restore RS0030

    private byte[] WindowsPublicationAuthority(InstallTransactionPlan plan, string marker)
        => Encoding.ASCII.GetBytes($"{marker}\n{plan.GetDigest()}\n");

    private bool HasWindowsPublicationAuthority(InstallTransactionPlan plan, bool allowPartial = false)
        => HasWindowsSiblingAuthority(plan, allowPartial) || ReadWindowsAuthority(plan, WINDOWS_PUBLICATION_AUTHORITY, allowPartial);

    private bool HasWindowsSiblingAuthority(InstallTransactionPlan plan, bool allowPartial = false)
    {
        if (!IsNativeWindows)
            return false;
        if (Exists(Work(plan, WINDOWS_PUBLICATION_AUTHORITY)) && Exists(Work(plan, WINDOWS_SIBLING_AUTHORITY)))
            throw new InvalidDataException("Conflicting Windows ownership versions. Evidence retained.");
        return ReadWindowsAuthority(plan, WINDOWS_SIBLING_AUTHORITY, allowPartial);
    }

    private bool ReadWindowsAuthority(InstallTransactionPlan plan, string marker, bool allowPartial)
    {
        if (!IsNativeWindows)
            return false;
        string path = Work(plan, marker);
        Safe(path);
        if (!Exists(path))
            return false;
        byte[] expected = WindowsPublicationAuthority(plan, marker);
        byte[] actual = ReadBounded(path, expected.Length);
        RequirePrefix(actual, expected);
        if (!allowPartial && !actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Incomplete Windows publication ownership. Evidence retained.");
        return actual.AsSpan().SequenceEqual(expected);
    }

    private string WindowsPublicationCandidate(InstallTransactionPlan plan, int index)
    {
        string active = At(plan.InstallRoot, plan.Target.Files[index].Path);
        return _fileSystem.Path.Combine(_fileSystem.Path.GetDirectoryName(active)!,
            $".redux-transaction-{plan.TransactionId:N}-{index:D8}.tmp");
    }

    private IEnumerable<int> WindowsPublicationIndices(InstallTransactionPlan plan)
        => Enumerable.Range(0, plan.Target.Files.Count).Where(index =>
            !plan.RetainedUnownedFiles.Contains(plan.Target.Files[index].Path) &&
            plan.CurrentFile(plan.Target.Files[index].Path) is null);

    private string WindowsSecurityCandidate(InstallTransactionPlan plan, int index)
    {
        string active = At(plan.InstallRoot, plan.Current.Files[index].Path);
        return _fileSystem.Path.Combine(_fileSystem.Path.GetDirectoryName(active)!,
            $".redux-transaction-{plan.TransactionId:N}-security-{index:D8}.tmp");
    }

    private IEnumerable<int> WindowsSecurityIndices(InstallTransactionPlan plan)
        => Enumerable.Range(0, plan.Current.Files.Count).Where(index => plan.RequiresUndoBlob(plan.Current.Files[index]));

    private void ValidateWindowsPublicationPaths(InstallTransactionPlan plan, bool requireAbsent)
    {
        var managed = new HashSet<string>(plan.Current.Files.Concat(plan.Target.Files).Select(file => At(plan.InstallRoot, file.Path))
            .Concat(plan.Current.Directories.Concat(plan.Target.Directories).Select(path => At(plan.InstallRoot, path))),
            StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> candidates = WindowsPublicationIndices(plan).Select(index => WindowsPublicationCandidate(plan, index));
        if (requireAbsent || Exists(Work(plan, WINDOWS_SIBLING_AUTHORITY)))
            candidates = candidates.Concat(WindowsSecurityIndices(plan).Select(index => WindowsSecurityCandidate(plan, index)));
        var listings = new StablePathListings();
        foreach (string candidate in candidates)
        {
            DiskPath(candidate);
            if (managed.Contains(candidate))
                throw new InvalidDataException("Windows publication candidate conflicts with managed content.");
            if (requireAbsent)
                RequireAbsent(candidate, listings);
            else
                Safe(candidate, listings, useListedAbsence: true);
        }
    }

    private void RequireWindowsPublicationCandidatesAbsent(InstallTransactionPlan plan, bool allowPartial = false)
    {
        if (!IsNativeWindows || (!Exists(Work(plan, WINDOWS_PUBLICATION_AUTHORITY)) && !Exists(Work(plan, WINDOWS_SIBLING_AUTHORITY))))
            return;
        _ = HasWindowsPublicationAuthority(plan, allowPartial);
        int[] indices = WindowsPublicationIndices(plan).ToArray();
        var listings = new StablePathListings();
        using (var paths = new FileWorkProgress(InstallProgressMessages.CheckingPublicationCandidates,
            indices.Length, InstallProgressMessages.Paths))
        {
            foreach (int index in indices)
            {
                using var item = paths.BeginFile();
                RequireAbsent(WindowsPublicationCandidate(plan, index), listings);
                item.Complete();
            }
        }
        if (!allowPartial)
            RequireWindowsSecurityCandidatesAbsent(plan);
    }

    private void RequireWindowsSecurityCandidatesAbsent(InstallTransactionPlan plan)
    {
        if (!IsNativeWindows || !Exists(Work(plan, WINDOWS_SIBLING_AUTHORITY)))
            return;
        _ = HasWindowsSiblingAuthority(plan, true);
        int[] indices = WindowsSecurityIndices(plan).ToArray();
        var listings = new StablePathListings();
        using var paths = new FileWorkProgress(InstallProgressMessages.CheckingRollbackCandidates,
            indices.Length, InstallProgressMessages.Paths);
        foreach (int index in indices)
        {
            using var item = paths.BeginFile();
            RequireAbsent(WindowsSecurityCandidate(plan, index), listings);
            item.Complete();
        }
    }

    private void ValidateWindowsSecurityCandidates(InstallTransactionPlan plan, bool preparing,
        Func<Restoration.StockBaselineFile, Stream>? openTarget = null)
    {
        if (!IsNativeWindows || !Exists(Work(plan, WINDOWS_SIBLING_AUTHORITY)))
            return;
        bool owned = HasWindowsSiblingAuthority(plan, true);
        foreach (int index in WindowsSecurityIndices(plan))
        {
            string candidate = WindowsSecurityCandidate(plan, index);
            if (!owned)
            {
                RequireAbsent(candidate);
                continue;
            }
            ValidateWindowsSecurityCandidate(plan, index, preparing, openTarget);
        }
    }

    private void ValidateWindowsSecurityCandidate(InstallTransactionPlan plan, int index, bool preparing,
        Func<Restoration.StockBaselineFile, Stream>? openTarget)
    {
        string candidate = WindowsSecurityCandidate(plan, index);
        Safe(candidate);
        if (!Exists(candidate))
            return;
        Restoration.StockBaselineFile old = plan.Current.Files[index];
        string original = preparing ? At(plan.InstallRoot, old.Path) : Blob(plan, "undo", index);
        RequireMatch(original, old);
        try
        {
            ValidateRollbackCandidate(candidate, original, old);
        }
        catch (InvalidDataException) when (preparing && plan.TargetFile(old.Path) is { } target && target != old)
        {
            // Preparation may be interrupted in either the target copy or the undo copy of this slot.
            using Stream targetSource = openTarget!(target);
            ValidateRollbackCandidate(candidate, targetSource, target);
        }
    }

    private void CleanupWindowsSecurityCandidates(InstallTransactionPlan plan, bool preparing,
        Func<Restoration.StockBaselineFile, Stream>? openTarget = null)
    {
        if (!HasWindowsSiblingAuthority(plan, true))
            return;
        foreach (int index in WindowsSecurityIndices(plan))
        {
            string candidate = WindowsSecurityCandidate(plan, index);
            if (Exists(candidate))
                Mutate($"cleanup-windows-security-{index}", () =>
                {
                    Safe(candidate);
                    ValidateWindowsSecurityCandidate(plan, index, preparing, openTarget);
                    _fileSystem.File.Delete(candidate);
                    FlushParent(candidate);
                });
        }
    }

    private List<int>? ValidateWindowsPublicationCandidates(InstallTransactionPlan plan, bool prepared, bool consumesSource)
    {
        if (!HasWindowsPublicationAuthority(plan))
            return null;
        var candidates = new List<int>();
        foreach (int index in WindowsPublicationIndices(plan))
        {
            string candidate = WindowsPublicationCandidate(plan, index);
            if (!Exists(candidate))
                continue;
            if (prepared)
                throw new InvalidDataException($"Publication has not started. Unexpected candidate at '{candidate}'.");
            ValidateWindowsPublicationCandidate(plan, index, candidate, consumesSource);
            candidates.Add(index);
        }
        return candidates;
    }

    private void ValidateWindowsPublicationCandidate(InstallTransactionPlan plan, int index, string candidate, bool consumesSource)
    {
        var target = plan.Target.Files[index];
        RequireAbsent(At(plan.InstallRoot, target.Path));
        // A direct source may be unavailable or damaged. A complete sibling carries its own proof.
        if (plan.UsesDirectPublication && Matches(candidate, target))
            return;
        string staged = PublicationSource(plan, index);
        // Archive copies retain the stage until the sibling is complete and verified.
        if (consumesSource && plan.UsesStockArchiveSource && !Exists(staged))
        {
            RequireDirectory(_fileSystem.Path.GetDirectoryName(staged)!);
            RequireAbsent(staged);
            RequireMatch(candidate, target);
            return;
        }
        RequireMatch(staged, target);
        ValidateRollbackCandidate(candidate, staged, target);
    }

    private void CleanupWindowsPublicationCandidates(InstallTransactionPlan plan, List<int> candidates, bool consumesSource)
    {
        foreach (int index in candidates)
        {
            string candidate = WindowsPublicationCandidate(plan, index);
            if (Exists(candidate))
                Mutate($"cleanup-windows-publication-{index}", () =>
                {
                    if (!HasWindowsPublicationAuthority(plan))
                        throw new InvalidDataException("Missing Windows publication ownership. Evidence retained.");
                    ValidateWindowsPublicationCandidate(plan, index, candidate, consumesSource);
                    string staged = PublicationSource(plan, index);
                    if (consumesSource && !Exists(staged))
                    {
                        // Only a complete sibling can pass validation without its source.
                        // Preserve it at the private name across repeated recovery attempts.
                        RequireDirectory(_fileSystem.Path.GetDirectoryName(staged)!);
                        RequireAbsent(staged);
                        Restoration.StockArchive.PublishFile(_fileSystem, candidate, staged, false);
                        return;
                    }
                    _fileSystem.File.Delete(candidate);
                    FlushParent(candidate);
                });
        }
    }

    private readonly record struct WindowsInheritanceProbe(string Directory, byte[]? ParentSecurity, byte[] FileSecurity);

    [SupportedOSPlatform("windows")]
    private WindowsInheritanceProbe ProbeWindowsDestinationSecurity(
        string directory, string probe, int index, StablePathListings listings)
    {
        byte[]? parentSecurity = null;
        Mutate($"windows-candidate-{index}:inherit", () =>
        {
            RequireAbsent(probe, listings);
            parentSecurity = TryReadWindowsDirectorySecurity(directory);
            using FileSystemStream empty = _fileSystem.FileStream.New(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        });
        byte[] inherited = ReadWindowsFileSecurity(probe);
        Mutate($"windows-candidate-{index}:release-probe", () =>
        {
            RequireWindowsFileSecurity(probe, inherited);
            if (_fileSystem.FileInfo.New(probe).Length != 0)
                throw new InvalidDataException("The Windows inheritance probe contains unexpected bytes. Evidence retained.");
            _fileSystem.File.Delete(probe);
            FlushParent(probe);
        });
        return new WindowsInheritanceProbe(directory, parentSecurity, inherited);
    }

    [SupportedOSPlatform("windows")]
    private void PublishWindowsManagedFile(InstallTransactionPlan plan, string staged, string active,
        Restoration.StockBaselineFile target, Restoration.StockBaselineFile? old, string? undo, int index, CancellationToken ct,
        StablePathListings listings, ReadPins? pins, ref WindowsInheritanceProbe? lastProbe)
    {
        WindowsInheritanceProbe? probe = null;
        // A verified archive extraction is disposable too. Move it directly when
        // it already has exactly the permissions a new file would inherit.
        if (plan.MovesSourceFile(target) || old is null && plan.UsesStockArchiveSource)
        {
            string directory = _fileSystem.Path.GetDirectoryName(active)!;
            probe = lastProbe is { ParentSecurity: not null } cached && cached.Directory == directory
                ? cached
                : ProbeWindowsDestinationSecurity(directory, WindowsPublicationCandidate(plan, index), index, listings);
        }

        string candidate = staged;
        bool consumesSource = plan.UsesDirectPublication || plan.UsesStockArchiveSource;
        Mutate($"install-{index}:publish", () =>
        {
            // The read handle pins v2, but cannot prevent a conflicting v1 name from appearing.
            if (_fileSystem.Path.Exists(Work(plan, WINDOWS_PUBLICATION_AUTHORITY)))
                throw new InvalidDataException("Conflicting Windows ownership versions. Evidence retained.");
            byte[]? expected = null;
            if (old is not null)
            {
                expected = ReadWindowsFileSecurity(undo!, listings);
                RequireMatch(staged, target, listings);
                RequireValidatedWindowsFileSecurity(staged, expected);
                // Windows can open a case-only rename by the old spelling. Enumerate the
                // existing destination again before authorizing an overwrite.
                RequireMatch(active, old);
                RequireValidatedWindowsFileSecurity(active, expected);
            }
            else if (probe is { } sample)
            {
                // A sibling copy leaves the verified source in place until release-stage.
                RequireMutationMatch(staged, target, pins, listings, releasePin: false);
                byte[] stagedSecurity = ReadValidatedWindowsFileSecurity(staged);
                RequireAbsent(active, listings);
                // Compare the live parent after checking its path. A changed directory must
                // supply fresh inheritance through a sibling copy, even on the first file.
                if (sample.ParentSecurity is not null &&
                    !sample.ParentSecurity.AsSpan().SequenceEqual(TryReadWindowsDirectorySecurity(sample.Directory)))
                    probe = null;
                else if (stagedSecurity.AsSpan().SequenceEqual(sample.FileSecurity))
                    expected = sample.FileSecurity;
            }
            if (expected is null)
            {
                candidate = WindowsPublicationCandidate(plan, index);
                RequireAbsent(candidate, listings);
                if (consumesSource)
                {
                    using (var input = OpenFileSource(staged))
                        CopyAndFlush(input, candidate, target, ct, $"windows-candidate-{index}");
                    // Keep the verified sibling read-only until the disposable source
                    // has been consumed. A complete sibling can then restore that name.
                    using var held = OpenFileSource(candidate);
                    VerifyStream(held, null, target, ct);
                    expected = ReadValidatedWindowsFileSecurity(candidate);
                    Mutate($"install-{index}:release-stage", () =>
                    {
                        RequireAbsent(active, listings);
                        RequireMutationMatch(staged, target, pins);
                        _fileSystem.File.Delete(staged);
                    });
                    RequireAbsent(staged);
                    RequireAbsent(active, listings);
                    RequireWindowsFileSecurity(candidate, expected);
                }
                else
                {
                    CopyVerified(staged, candidate, target, ct, $"windows-candidate-{index}");
                    expected = ReadValidatedWindowsFileSecurity(candidate);
                    RequireAbsent(active, listings);
                }
            }
            // Both names were just validated. The native rename cannot copy across volumes.
            Restoration.StockArchive.PublishFile(_fileSystem, candidate, active, old is not null);
            RequireValidatedWindowsFileSecurity(active, expected);
            if (candidate == staged && pins?.Includes(staged) == true)
                pins.FollowRename(staged, active);
        });
        if (old is null)
            lastProbe = probe;
        if (old is null && candidate != staged && !consumesSource)
            Mutate($"install-{index}:release-stage", () =>
            {
                // An unpublished candidate needs the stage for prefix validation. Once the rename
                // succeeds, rollback can verify and delete the exact new file in the install tree.
                RequireAbsent(candidate);
                RequireMatch(active, target);
                RequireMutationMatch(staged, target, pins);
                _fileSystem.File.Delete(staged);
                FlushParent(staged);
            });
    }

    private void VerifyWindowsReplacementSecurity(InstallTransactionPlan plan)
    {
        if (!IsNativeWindows || !HasWindowsPublicationAuthority(plan))
            return;
        for (int index = 0; index < plan.Current.Files.Count; index++)
        {
            Restoration.StockBaselineFile old = plan.Current.Files[index];
            Restoration.StockBaselineFile? target = plan.TargetFile(old.Path);
            if (target is not null && target != old)
                RequireWindowsFileSecurity(At(plan.InstallRoot, old.Path), ReadWindowsFileSecurity(Blob(plan, "undo", index)));
        }
    }

    private void VerifyWindowsRollbackSecurity(InstallTransactionPlan plan)
    {
        if (!IsNativeWindows || !HasWindowsPublicationAuthority(plan))
            return;
        for (int index = 0; index < plan.Current.Files.Count; index++)
        {
            Restoration.StockBaselineFile old = plan.Current.Files[index];
            if (plan.IsMovedUndo(old))
                RequireAbsent(Blob(plan, "removed", index));
            if (!plan.RequiresUndoBlob(old))
                continue;
            string undo = Blob(plan, "undo", index);
            RequireMatch(undo, old);
            RequireWindowsFileSecurity(At(plan.InstallRoot, old.Path), ReadWindowsFileSecurity(undo));
        }
    }

    private void CheckWindowsPublicationSource(string source, Restoration.StockBaselineFile file,
        StablePathListings? listings, ReadPins? pins, CancellationToken ct)
    {
        Safe(source, pins?.Includes(source) == true ? null : listings);
        // A reader can allow hashing but deny the delete access required by a rename.
        // Check the length and any verified identity on this same handle, keeping the pin for publication.
        const uint GENERIC_READ = 0x80000000;
        const uint DELETE = 0x00010000;
        const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        using SafeFileHandle handle = OpenPath($@"\\?\{source}", GENERIC_READ | DELETE, (uint)FileShare.Read,
            IntPtr.Zero, (uint)FileMode.Open, FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"Cannot open installation source for publication at '{source}'.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        if (!CheckLengthAndReadPin(source, file, handle, pins))
        {
            using var input = _fileSystem.FileStream.New(handle, FileAccess.Read, 1, false);
            VerifyStream(input, null, file, ct);
        }
    }

    // A read-only handle excludes writes but another reader may lock a range against reads.
    // Probe the entire range without waiting. If unavailable, let ordinary verification decide.
    [SupportedOSPlatform("windows")]
    private static bool CanReadWindowsRange(SafeFileHandle handle, long length)
    {
        const uint LOCKFILE_FAIL_IMMEDIATELY = 1;
        NativeOverlapped start = default;
        if (!LockFileEx(handle, LOCKFILE_FAIL_IMMEDIATELY, 0, (uint)length, (uint)(length >> 32), ref start))
            return false;
        if (!UnlockFileEx(handle, 0, (uint)length, (uint)(length >> 32), ref start))
            throw new IOException("Unable to release the verification lock.", new Win32Exception(Marshal.GetLastWin32Error()));
        return true;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool LockFileEx(SafeFileHandle handle, uint flags, uint reserved, uint low, uint high,
        ref NativeOverlapped start);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool UnlockFileEx(SafeFileHandle handle, uint reserved, uint low, uint high, ref NativeOverlapped start);

    private void ValidateWindowsPathIdentity(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("The native transaction filesystem contract requires Windows.");
        // Query metadata without reading content. Backup semantics allow directory handles.
        using SafeFileHandle handle = OpenPath($@"\\?\{path}", 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"Unable to validate native path identity at '{path}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        string expected = WindowsPhysicalPathIdentity(path);
        // A longer result cannot match the expected path. Leave room for the terminator.
        var finalPath = new StringBuilder(expected.Length + 1);
        // DOS-name conversion can fail for an accessible local volume. Compare normalized GUID paths instead.
        // The separately queried volume root binds the expected drive mapping without accepting opened aliases.
        uint length = GetFinalPath(handle, finalPath, (uint)finalPath.Capacity, 1);
        if (length == 0)
            throw new IOException($"Unable to resolve native path identity at '{path}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (length != expected.Length || !finalPath.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Native path alias is outside the transaction contract: '{path}'.");
    }

    private string WindowsPhysicalPathIdentity(string path)
    {
        string root = _fileSystem.Path.GetPathRoot(path)!;
        var volume = new StringBuilder(64);
        if (!GetVolumeName(root, volume, (uint)volume.Capacity))
            throw new IOException($"Unable to resolve native volume identity at '{root}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        return volume.ToString() + path[root.Length..];
    }

    private static void ValidateWindowsFileStreams(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("The native transaction filesystem contract requires Windows.");
        IntPtr handle = FindFirstStream($@"\\?\{path}", 0, out StreamData data, 0);
        if (handle == new IntPtr(-1))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 38)
                return;
            throw new IOException("Unable to validate Windows file streams.", new Win32Exception(error));
        }
        try
        {
            while (true)
            {
                if (data.Name != "::$DATA")
                    throw new InvalidDataException($"Named file streams are outside the transaction byte contract: '{path}'.");
                if (FindNextStream(handle, out data))
                    continue;
                int error = Marshal.GetLastWin32Error();
                if (error != 38)
                    throw new IOException("Unable to enumerate Windows file streams.", new Win32Exception(error));
                return;
            }
        }
        finally
        {
            _ = FindClose(handle);
        }
    }

    // The native layout is required to enumerate streams that IFileSystem does not expose.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        internal long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        internal string Name;
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static safe extern IntPtr FindFirstStream(string path, int level, out StreamData data, int flags);

    [DllImport("kernel32.dll", EntryPoint = "FindNextStreamW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool FindNextStream(IntPtr handle, out StreamData data);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool FindClose(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static safe extern SafeFileHandle OpenPath(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static safe extern uint GetFinalPath(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static safe extern bool GetVolumeName(string root, StringBuilder name, uint capacity);
}
