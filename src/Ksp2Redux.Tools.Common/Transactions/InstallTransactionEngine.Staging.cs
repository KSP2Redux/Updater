using System.IO.Abstractions;
using System.Runtime.ExceptionServices;
using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Restoration;
using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Common.Transactions;

public partial class InstallTransactionEngine
{
    private void PrepareFileSlots(InstallTransactionPlan plan, StockArchive.PinnedEntries? stockSource,
        CancellationToken ct)
    {
        var currentIndices = IsNativeWindows
            ? plan.Current.Files.Select((file, index) => (file.Path, Index: index))
                .ToDictionary(file => file.Path, file => file.Index, StringComparer.Ordinal)
            : null;
        int[] targets = Enumerable.Range(0, plan.Target.Files.Count)
            .Where(index => plan.RequiresTargetBlob(plan.Target.Files[index])).ToArray();
        int[] undo = Enumerable.Range(0, plan.Current.Files.Count)
            .Where(index => plan.RequiresUndoBlob(plan.Current.Files[index])).ToArray();
        // This stage only loses files as they move into work slots. Every source name is used once.
        var sourceListings = (IsNativeWindows || IsNativeLinux) && plan.UsesOwnedSourceStaging && targets.Length >= 64
            ? new StablePathListings() : null;
        using var files = new FileWorkProgress(InstallProgressMessages.PreparingInstallationAndRollbackFiles,
            targets.Length + undo.Length);

        void StageTarget(int index)
        {
            ct.ThrowIfCancellationRequested();
            using var item = files.BeginFile();
            StockBaselineFile file = plan.Target.Files[index];
            string staged = Blob(plan, "target", index);
            if (plan.MovesSourceFile(file))
            {
                string source = At(plan.SourceRoot, file.Path);
                Mutate($"stage-{index}:move", () => MoveVerifiedFile(source, staged, file, sourceListings));
            }
            else
            {
                StockBaselineFile? old = plan.CurrentFile(file.Path);
                string? securitySource = old is not null && old != file ? At(plan.InstallRoot, old.Path) : null;
                using Stream input = stockSource is null ? OpenFileSource(At(plan.SourceRoot, file.Path), sourceListings) : stockSource.Open(file);
                CopyVerified(input, staged, file, ct, $"stage-{index}", securitySource,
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
            try
            {
                Parallel.ForEach(slots, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, slot =>
                {
                    // A replacement's target and undo copy use the same Windows security candidate.
                    if (slot.Target >= 0)
                        StageTarget(slot.Target);
                    if (slot.Undo >= 0)
                        StageUndo(slot.Undo);
                });
            }
            catch (AggregateException failure)
            {
                var failures = failure.Flatten().InnerExceptions;
                var first = failures.FirstOrDefault(error => error is not OperationCanceledException) ?? failures[0];
                ExceptionDispatchInfo.Capture(first).Throw();
            }
            return;
        }

        using (RecipePerformance.Measure("install-transaction-stage-target"))
        {
            foreach (int target in targets)
                StageTarget(target);
        }
        using (RecipePerformance.Measure("install-transaction-copy-undo"))
        {
            foreach (int index in undo)
                StageUndo(index);
        }
    }
}
