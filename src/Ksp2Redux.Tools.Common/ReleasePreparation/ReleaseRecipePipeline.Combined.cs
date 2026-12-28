using Ksp2Redux.Tools.BundleConversion.Bundles;
using Ksp2Redux.Tools.Common.Restoration;

namespace Ksp2Redux.Tools.Common.ReleasePreparation;

public partial class ReleaseRecipePipeline
{
    /// <summary>
    /// Combine two consecutive update recipes into one that reads only the earlier update's source.
    /// </summary>
    /// <remarks>
    /// Combine the updates of several skipped builds from the newest one back. Each call then only rewrites the files
    /// that change in the newest build. The packs and chunks of the earlier update come first in the result. Two
    /// updates can store the same chunk, so a combined recipe can list it twice.
    /// This only rearranges ranges. <see cref="PrepareCombined"/> verifies the source, the packs and every built file.
    /// </remarks>
    /// <param name="earlier">The inspected update to the build that the later update starts from.</param>
    /// <param name="later">The inspected or combined update to the final build.</param>
    /// <returns>The validated recipe from the earlier source to the later target.</returns>
    /// <exception cref="InvalidDataException">
    /// Thrown when the updates do not follow each other, or when the later one reads a file in a form that the earlier
    /// one does not build it in.
    /// </exception>
    public static ReleaseRecipeManifest CombineUpdates(ReleaseRecipeManifest earlier, ReleaseRecipeManifest later)
    {
        if (earlier.Variants.Count != 1 || later.Variants.Count != 1 || earlier.PackProfile != later.PackProfile ||
            !NormalizedTarget(earlier.TargetManifest).AsSpan().SequenceEqual(NormalizedTarget(later.Variants[0].SourceManifest)))
            throw new InvalidDataException("The updates to combine do not follow each other.");

        var source = StockBaselineManifest.FromJson(earlier.Variants[0].SourceManifest);
        var target = StockBaselineManifest.FromJson(later.TargetManifest);
        var copies = FindExactCopies(target, new ReleaseRecipeSourceTree("", source, []));
        var builder = new CombinedUpdateBuilder(earlier, later);
        var files = target.Files.Where(file => !copies.ContainsKey(file.Path)).Select(file => builder.Build(file.Path)).ToList();
        var combined = new ReleaseRecipeManifest(LOCAL_SOURCES_VERSION, later.PackProfile, later.TargetManifest,
            [new ReleaseRecipeVariant(earlier.Variants[0].SourceManifest, builder.Sources, files) { ExactCopies = copies }],
            [.. earlier.Packs, .. later.Packs],
            [.. earlier.Chunks, .. later.Chunks.Select(chunk => chunk with { PackIndex = chunk.PackIndex + earlier.Packs.Count })])
        {
            HistoricalBootRecipe = later.HistoricalBootRecipe is { } boot
                ? boot with { PayloadChunks = boot.PayloadChunks.Select(chunk => chunk + earlier.Chunks.Count).ToList() } : null
        };
        ValidateManifest(combined, target, isCombined: true);
        return combined;
    }

    /// <summary>
    /// Reconstruct a target from a combined update, its downloaded packs and the installed files it reads.
    /// </summary>
    /// <remarks>
    /// The caller must verify every update marker before combining it, and the complete source tree independently.
    /// The staged files are verified against the target contract like those of a published artifact.
    /// </remarks>
    /// <param name="combined">The result of <see cref="CombineUpdates"/>.</param>
    /// <param name="expectedTargetSha256">The expected target contract digest from the release feed.</param>
    /// <param name="packFiles">The pack paths in manifest order. Unneeded packs may be null.</param>
    /// <param name="sourceRoot">The independently verified installed generation.</param>
    /// <param name="sourceContract">The independently expected complete installed contract.</param>
    /// <param name="stageRoot">An absent stage directory with an existing parent.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="retainedTargetPaths">Target paths independently verified and retained by the caller, if any.</param>
    /// <param name="progress">The optional phase and file progress receiver.</param>
    /// <param name="sourceOverlay">Optional private replacements for exact paths in the source contract.</param>
    /// <returns>The verified complete target manifest.</returns>
    public StockBaselineManifest PrepareCombined(ReleaseRecipeManifest combined, string expectedTargetSha256,
        IReadOnlyList<string?> packFiles, string sourceRoot, StockBaselineManifest sourceContract, string stageRoot,
        CancellationToken ct = default, IReadOnlySet<string>? retainedTargetPaths = null, Action<string>? progress = null,
        ReleaseRecipeSourceOverlay? sourceOverlay = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!EqualHash(Digest(combined.TargetManifest), expectedTargetSha256))
            throw new InvalidDataException("Release target contract digest mismatch.");
        return Prepare("", "", expectedTargetSha256, sourceRoot, sourceContract, stageRoot, null, packFiles.ToArray(), false, ct,
            recipeInputsOnly: true, retainedTargetPaths: retainedTargetPaths, progress: progress, sourceOverlay: sourceOverlay,
            combined: combined);
    }

    // Rewrites each file recipe of the later update so that it reads the earlier update's source and both sets of chunks.
    private sealed class CombinedUpdateBuilder
    {
        private readonly ReleaseRecipeVariant _earlierUpdate;
        private readonly ReleaseRecipeVariant _laterUpdate;
        private readonly Dictionary<string, FileRanges> _earlierFiles;
        private readonly Dictionary<string, FileRanges> _laterFiles;
        private readonly Dictionary<string, int> _sourceIndices = new(StringComparer.Ordinal);

        internal List<ReleaseRecipeSource> Sources { get; } = [];

        internal CombinedUpdateBuilder(ReleaseRecipeManifest earlier, ReleaseRecipeManifest later)
        {
            _earlierUpdate = earlier.Variants[0];
            _laterUpdate = later.Variants[0];
            _earlierFiles = _earlierUpdate.Files.ToDictionary(file => file.Path,
                file => new FileRanges(file, earlier.Chunks, 0), StringComparer.Ordinal);
            _laterFiles = _laterUpdate.Files.ToDictionary(file => file.Path,
                file => new FileRanges(file, later.Chunks, earlier.Chunks.Count), StringComparer.Ordinal);
        }

        internal ReleaseFileRecipe Build(string path)
        {
            if (_laterFiles.TryGetValue(path, out var changed))
                return Rewrite(path, changed, CopyFromLater);

            // The later update copies this file from the build between the two, and the source does not hold its bytes.
            string between = _laterUpdate.ExactCopies![path];
            return Rewrite(path, _earlierFiles[between], CopyFromEarlier);
        }

        private static ReleaseFileRecipe Rewrite(string path, FileRanges file, Action<FileRanges, BundleRecipeSegment, RecipeWriter> copy)
        {
            var recipe = file.Recipe;
            var writer = new RecipeWriter();
            var entries = new List<BundleRecipeEntry>(recipe.Entries.Count);
            foreach (var entry in recipe.Entries)
            {
                writer.StartEntry();
                foreach (var segment in entry.Segments)
                    copy(file, segment, writer);
                entries.Add(new BundleRecipeEntry
                {
                    Name = entry.Name, Flags = entry.Flags, Length = entry.Length, Segments = writer.Segments
                });
            }
            return new ReleaseFileRecipe(path, new BundleRecipe
            {
                Version = recipe.Version, PackingProfile = recipe.PackingProfile, MatchingProfile = recipe.MatchingProfile,
                Sources = writer.Sources, PayloadLength = writer.PayloadLength, TargetSha256 = recipe.TargetSha256,
                TargetLength = recipe.TargetLength, TargetHeader = recipe.TargetHeader, Entries = entries
            }, writer.Chunks) { SourceIndices = writer.SourceIndices.ToArray() };
        }

        private void CopyFromLater(FileRanges file, BundleRecipeSegment segment, RecipeWriter writer)
        {
            if (segment.Kind == BundleRecipeSegmentKind.Payload)
            {
                CopyLiterals(file, segment.Offset, segment.Length, writer);
                return;
            }
            var descriptor = file.Recipe.Sources[segment.SourceIndex];
            string between = _laterUpdate.Sources[file.SourceIndex(segment.SourceIndex)].Path;
            if (_earlierFiles.TryGetValue(between, out var built))
                CopyBuiltRange(built, descriptor, segment, writer);
            else
                CopySource(_earlierUpdate.ExactCopies![between], descriptor, segment.Offset, segment.Length, writer);
        }

        private void CopyFromEarlier(FileRanges file, BundleRecipeSegment segment, RecipeWriter writer)
        {
            if (segment.Kind == BundleRecipeSegmentKind.Payload)
                CopyLiterals(file, segment.Offset, segment.Length, writer);
            else
                CopySource(_earlierUpdate.Sources[file.SourceIndex(segment.SourceIndex)].Path,
                    file.Recipe.Sources[segment.SourceIndex], segment.Offset, segment.Length, writer);
        }

        // Reads a range of a file that only exists in the build between the two updates, from what that file is built of.
        private void CopyBuiltRange(FileRanges built, BundleRecipeSource descriptor, BundleRecipeSegment range, RecipeWriter writer)
        {
            // Bundle ranges count decompressed bytes. A bundle that was built as a plain file has no known layout to
            // count them in, and the reverse is true for a plain range of a repacked bundle.
            bool sameCoordinates = descriptor.Kind == (built.Recipe.Version == BundleRecipe.RAW_TARGET_VERSION
                ? BundleRecipeSourceKind.RawFile : BundleRecipeSourceKind.UnityFsData);
            if (!sameCoordinates || descriptor.DataLength != built.DataLength)
                throw new InvalidDataException($"The combined update cannot read '{built.Path}' in the form it was built in.");

            long offset = range.Offset;
            long remaining = range.Length;
            for (int index = built.FindSegment(offset); remaining > 0; index++)
            {
                var (segment, start) = built.Segment(index);
                long skipped = offset - start;
                long length = Math.Min(remaining, segment.Length - skipped);
                if (length == 0)
                    continue;
                CopyFromEarlier(built, new BundleRecipeSegment
                {
                    Kind = segment.Kind, SourceIndex = segment.SourceIndex, Offset = segment.Offset + skipped, Length = length
                }, writer);
                offset += length;
                remaining -= length;
            }
        }

        private void CopySource(string path, BundleRecipeSource descriptor, long offset, long length, RecipeWriter writer)
        {
            if (!_sourceIndices.TryGetValue(path, out int index))
            {
                index = Sources.Count;
                _sourceIndices.Add(path, index);
                Sources.Add(new ReleaseRecipeSource(path, descriptor.Kind));
            }
            else if (Sources[index].Kind != descriptor.Kind)
                throw new InvalidDataException($"The combined update reads '{path}' in two different forms.");
            writer.AddSource(index, descriptor, offset, length);
        }

        private static void CopyLiterals(FileRanges file, long offset, long length, RecipeWriter writer)
        {
            for (int index = file.FindChunk(offset); length > 0; index++)
            {
                var (chunk, start, size) = file.Chunk(index);
                long skipped = offset - start;
                long count = Math.Min(length, size - skipped);
                writer.AddLiteral(chunk, size, skipped, count);
                offset += count;
                length -= count;
            }
        }
    }

    // Finds the segment or literal chunk of a file recipe that holds a byte offset.
    private sealed class FileRanges
    {
        private readonly ReleaseFileRecipe _file;
        private readonly int _firstChunk;
        private readonly BundleRecipeSegment[] _segments;
        private readonly long[] _segmentStarts;
        private readonly long[] _chunkStarts;

        // The combined update lists the chunks of this recipe's update from firstChunk on.
        internal FileRanges(ReleaseFileRecipe file, List<ReleaseRecipeChunk> chunks, int firstChunk)
        {
            _file = file;
            _firstChunk = firstChunk;
            _segments = file.Recipe.Entries.SelectMany(entry => entry.Segments).ToArray();
            _segmentStarts = Starts(_segments.Select(segment => segment.Length), _segments.Length);
            _chunkStarts = Starts(file.PayloadChunks.Select(chunk => (long)chunks[chunk].Length), file.PayloadChunks.Count);
        }

        internal string Path => _file.Path;
        internal BundleRecipe Recipe => _file.Recipe;
        internal long DataLength => _segmentStarts[^1];

        internal int SourceIndex(int local) => _file.SourceIndices?[local] ?? local;
        internal (BundleRecipeSegment Segment, long Start) Segment(int index) => (_segments[index], _segmentStarts[index]);
        internal (int Chunk, long Start, long Length) Chunk(int index) =>
            (_file.PayloadChunks[index] + _firstChunk, _chunkStarts[index], _chunkStarts[index + 1] - _chunkStarts[index]);
        internal int FindSegment(long offset) => Find(_segmentStarts, offset);
        internal int FindChunk(long offset) => Find(_chunkStarts, offset);

        private static long[] Starts(IEnumerable<long> lengths, int count)
        {
            var starts = new long[count + 1];
            int index = 0;
            foreach (long length in lengths)
            {
                starts[index + 1] = checked(starts[index] + length);
                index++;
            }
            return starts;
        }

        private static int Find(long[] starts, long offset)
        {
            int index = Array.BinarySearch(starts, offset);
            return index < 0 ? ~index - 1 : index;
        }
    }

    // Collects the segments of one combined file recipe with only the sources and chunks it uses.
    private sealed class RecipeWriter
    {
        private readonly Dictionary<int, int> _localSources = [];
        private readonly Dictionary<int, long> _chunkOffsets = [];
        private int _segmentCount;

        internal List<BundleRecipeSource> Sources { get; } = [];
        internal List<int> SourceIndices { get; } = [];
        internal List<int> Chunks { get; } = [];
        internal long PayloadLength { get; private set; }
        internal List<BundleRecipeSegment> Segments { get; private set; } = [];

        internal void StartEntry() => Segments = [];

        internal void AddSource(int index, BundleRecipeSource descriptor, long offset, long length)
        {
            if (!_localSources.TryGetValue(index, out int local))
            {
                local = Sources.Count;
                _localSources.Add(index, local);
                Sources.Add(descriptor);
                SourceIndices.Add(index);
            }
            Add(BundleRecipeSegmentKind.Source, local, offset, length);
        }

        internal void AddLiteral(int chunk, long chunkLength, long offset, long length)
        {
            if (!_chunkOffsets.TryGetValue(chunk, out long start))
            {
                start = PayloadLength;
                _chunkOffsets.Add(chunk, start);
                Chunks.Add(chunk);
                PayloadLength += chunkLength;
            }
            Add(BundleRecipeSegmentKind.Payload, -1, start + offset, length);
        }

        private void Add(BundleRecipeSegmentKind kind, int source, long offset, long length)
        {
            if (Segments.Count > 0 && Segments[^1] is { } last && last.Kind == kind && last.SourceIndex == source &&
                last.Offset + last.Length == offset)
            {
                last.Length += length;
                return;
            }
            // Many ranges of one heavily split file could otherwise grow without a bound.
            if (++_segmentCount > MAX_FILE_RECORDS)
                throw new InvalidDataException("The combined update splits a file into too many ranges.");
            Segments.Add(new BundleRecipeSegment { Kind = kind, SourceIndex = source, Offset = offset, Length = length });
        }
    }
}
