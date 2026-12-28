using System.IO.Abstractions;
using System.Runtime.ExceptionServices;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    private void PrepareFileSlots(InstallTransactionPlan plan, StockArchive.PinnedEntries? stockSource,
        CancellationToken ct, ReadPins? pins)
    {
        var currentIndices = IsNativeWindows
            ? plan.Current.Files.Select((file, index) => (file.Path, Index: index))
                .ToDictionary(file => file.Path, file => file.Index, StringComparer.Ordinal)
            : null;
        // Direct additions still need a source check and count toward parallel staging of a mixed update.
        int[] targets = Enumerable.Range(0, plan.Target.Files.Count)
            .Where(index => plan.RequiresTargetBlob(plan.Target.Files[index]) || plan.MovesSourceFile(plan.Target.Files[index]))
            .ToArray();
        int[] undo = Enumerable.Range(0, plan.Current.Files.Count)
            .Where(index => plan.RequiresUndoBlob(plan.Current.Files[index])).ToArray();
        // This stage only loses files as they move into work slots. Every source name is used once.
        var sourceListings = (IsNativeWindows || IsNativeLinux) && plan.UsesOwnedSourceStaging && targets.Length >= 64
            ? new StablePathListings() : null;
        bool batchPrivateMoves = plan.UsesOwnedSourceStaging && UsesLinuxKernel;
        using var files = new FileWorkProgress(InstallProgressMessages.PreparingInstallationAndRollbackFiles,
            targets.Length + undo.Length);

        void StageTarget(int index, Stream? archiveEntry = null)
        {
            ct.ThrowIfCancellationRequested();
            using var item = files.BeginFile();
            StockBaselineFile file = plan.Target.Files[index];
            if (plan.MovesSourceFile(file))
            {
                string source = At(plan.SourceRoot, file.Path);
                if (plan.UsesDirectPublication)
                    CheckWindowsPublicationSource(source, file, sourceListings, pins, ct);
                else
                    Mutate($"stage-{index}:move", () => MoveVerifiedFile(source, Blob(plan, "target", index), file,
                        sourceListings, deferDirectoryFlush: batchPrivateMoves));
            }
            else
            {
                StockBaselineFile? old = plan.CurrentFile(file.Path);
                string? securitySource = old is not null && old != file ? At(plan.InstallRoot, old.Path) : null;
                using Stream? source = archiveEntry is null
                    ? stockSource?.Open(file) ?? OpenFileSource(At(plan.SourceRoot, file.Path), sourceListings)
                    : null;
                CopyVerified(archiveEntry ?? source!, Blob(plan, "target", index), file, ct, $"stage-{index}", securitySource,
                    currentIndices is not null && securitySource is not null ? (plan, currentIndices[file.Path]) : null);
            }
            item.Complete();
        }

        void StageUndo(int index)
        {
            ct.ThrowIfCancellationRequested();
            using var item = files.BeginFile();
            StockBaselineFile file = plan.Current.Files[index];
            string active = At(plan.InstallRoot, file.Path);
            CopyVerified(active, Blob(plan, "undo", index), file, ct, $"undo-{index}", active,
                IsNativeWindows ? (plan, index) : null);
            item.Complete();
        }

        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
            if (sourceListings is not null && stockSource is null)
            {
                using var timing = RecipePerformance.Measure("install-transaction-stage-slots");
                var rest = new HashSet<int>(undo);
                var slots = new List<(int Target, int Undo)>(targets.Length + undo.Length);
                foreach (int target in targets)
                {
                    int old = currentIndices?.GetValueOrDefault(plan.Target.Files[target].Path, -1) ?? -1;
                    slots.Add((target, rest.Remove(old) ? old : -1));
                }
                slots.AddRange(rest.Select(index => (-1, index)));
                Parallel.ForEach(slots, options, slot =>
                {
                    // A replacement's target and undo copy use the same Windows security candidate.
                    if (slot.Target >= 0)
                        StageTarget(slot.Target);
                    if (slot.Undo >= 0)
                        StageUndo(slot.Undo);
                });
            }
            else
            {
                bool parallel;
                using (RecipePerformance.Measure("install-transaction-stage-target"))
                {
                    parallel = stockSource is not null && stockSource.TryReadParallel(
                        targets.Select(index => plan.Target.Files[index]).ToArray(),
                        (offset, input) => StageTarget(targets[offset], input), ct);
                    if (!parallel)
                    {
                        foreach (int target in targets)
                            StageTarget(target);
                    }
                }
                // Target and undo can share a security candidate, so finish every extraction first.
                using (RecipePerformance.Measure("install-transaction-copy-undo"))
                {
                    if (parallel)
                        Parallel.ForEach(undo, options, StageUndo);
                    else
                        foreach (int index in undo)
                            StageUndo(index);
                }
            }
        }
        catch (AggregateException failure)
        {
            var failures = failure.Flatten().InnerExceptions;
            var first = failures.FirstOrDefault(error => error is not OperationCanceledException) ?? failures[0];
            ExceptionDispatchInfo.Capture(first).Throw();
        }

        if (batchPrivateMoves)
        {
            // During preparing, recovery accepts any subset of complete private moves.
            // Persist both sides before the journal can authorize changes to the game.
            FlushLinuxMoves(plan, plan.SourceRoot);
        }
    }
}
