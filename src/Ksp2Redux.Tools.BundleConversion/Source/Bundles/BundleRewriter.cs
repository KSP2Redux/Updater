using System.Buffers;
using AssetsTools.NET;
using LZ4ps;

namespace Ksp2Redux.Tools.BundleConversion.Bundles;

/// <summary>
/// Writes a converted copy of a stock bundle: externals added, PPtrs retargeted, LZ4HC compressed.
/// </summary>
internal static class BundleRewriter
{
    /// <summary>
    /// Unity's LZ4 chunk size. Matching it keeps the copy's random access behaviour the same as stock.
    /// </summary>
    private const int BLOCK_SIZE = 128 * 1024;

    // LZ4HC, as stock uses. Measured on the test set it lands within 1% of the stock sizes, where
    // plain LZ4 came out 30% larger for 15% less time.
    private const ushort LZ4HC_BLOCK = 3;
    private const ushort UNCOMPRESSED_BLOCK = 0;

    /// <summary>
    /// Writes the converted copy.
    /// </summary>
    /// <param name="stock">The stock bundle, read from the start. The rewriter takes ownership of it.</param>
    /// <param name="plan">The bundle's edits.</param>
    /// <param name="output">A writable, seekable, empty stream for the copy.</param>
    /// <exception cref="InvalidDataException">The stock bytes do not match what the plan expects.</exception>
    public static void Write(Stream stock, BundleEditPlan plan, Stream output)
    {
        using var bundle = UnityFsBundle.Open(stock);
        var editsByFile = plan.Edits
            .GroupBy(edit => edit.SerializedFile, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        List<KeyValuePair<AssetBundleDirectoryInfo, Stream>> entries = [];
        foreach (var entry in bundle.Directory)
        {
            var source = new SegmentStream(bundle.Data, entry.Offset, entry.DecompressedSize);
            editsByFile.TryGetValue(entry.Name, out var edits);
            plan.AddedExternals.TryGetValue(entry.Name, out var externals);
            if (edits is null && externals is null)
            {
                entries.Add(new KeyValuePair<AssetBundleDirectoryInfo, Stream>(entry, source));
                continue;
            }

            entries.Add(new KeyValuePair<AssetBundleDirectoryInfo, Stream>(
                entry,
                RewriteSerializedFile(source, entry, edits ?? [], externals ?? [])));
        }

        var missing = editsByFile.Keys.Where(name => bundle.Directory.All(entry => entry.Name != name)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"The plan edits {string.Join(", ", missing)}, which the bundle does not contain.");
        }

        WriteBundle(output, bundle.Header, entries, compress: true);
    }

    private static MemoryStream RewriteSerializedFile(
        Stream source,
        AssetBundleDirectoryInfo entry,
        IReadOnlyList<PlannedEdit> edits,
        IReadOnlyList<string> addedExternals)
    {
        var file = new AssetsFile();
        file.Read(new AssetsFileReader(source));
        file.GenerateQuickLookup();

        // Appended rather than inserted, so every file ID already in the file keeps its meaning.
        foreach (var cab in addedExternals)
        {
            var path = $"archive:/{cab}/{cab}";
            file.Metadata.Externals.Add(new AssetsFileExternal
            {
                VirtualAssetPathName = "",
                Guid = default,
                Type = AssetsFileExternalType.Normal,
                PathName = path,
                OriginalPathName = path,
            });
        }

        foreach (var group in edits.GroupBy(edit => edit.ObjectPathId))
        {
            var info = file.GetAssetInfo(group.Key)
                       ?? throw new InvalidDataException($"{entry.Name} has no object {group.Key}.");
            var start = info.GetAbsoluteByteOffset(file);
            file.Reader.Position = start;
            var bytes = file.Reader.ReadBytes((int)info.ByteSize);

            foreach (var edit in group)
            {
                var offset = edit.DataOffset - entry.Offset - start;
                if (offset < 0 || offset + Hex.PPTR_SIZE > bytes.Length)
                {
                    throw new InvalidDataException($"Edit at data offset {edit.DataOffset} is outside object {group.Key}.");
                }

                if (!bytes.AsSpan((int)offset, Hex.PPTR_SIZE).SequenceEqual(edit.Old))
                {
                    throw new InvalidDataException(
                        $"{entry.Name} object {group.Key} {edit.FieldPath} holds {Hex.Encode(bytes.AsSpan((int)offset, Hex.PPTR_SIZE))}, the plan expected {Hex.Encode(edit.Old)}.");
                }

                Buffer.BlockCopy(edit.New, 0, bytes, (int)offset, Hex.PPTR_SIZE);
            }

            info.SetNewData(bytes);
        }

        MemoryStream rewritten = new();
        file.Write(new AssetsFileWriter(rewritten));
        rewritten.Position = 0;
        return rewritten;
    }

    /// <summary>
    /// Writes a UnityFS bundle from a list of entries.
    /// </summary>
    /// <param name="output">A writable, seekable, empty stream.</param>
    /// <param name="source">The header to copy the format and Unity version from.</param>
    /// <param name="entries">The directory entries, with streams holding their contents.</param>
    /// <param name="compress">True for LZ4HC blocks, false to store every block uncompressed.</param>
    /// <param name="useK4os">True for standalone pinned HC6 encoding, false for legacy AssetsTools encoding.</param>
    /// <param name="workers">Maximum pending HC6 blocks from one to 64, or zero for the automatic limit.</param>
    // Laid out the way Unity writes bundles: header, block list at the front padded to 16 bytes,
    // then 128 KiB blocks. The block list itself is stored uncompressed so its size is known before
    // the data is written, which lets it be patched in place afterwards instead of buffering the data.
    internal static void WriteBundle(
        Stream output,
        AssetBundleHeader source,
        IReadOnlyList<KeyValuePair<AssetBundleDirectoryInfo, Stream>> entries,
        bool compress, bool useK4os = false, int workers = 0)
    {
        long total = 0;
        List<AssetBundleDirectoryInfo> directory = [];
        foreach (var entry in entries)
        {
            directory.Add(new AssetBundleDirectoryInfo
            {
                Offset = total,
                DecompressedSize = entry.Value.Length,
                Flags = entry.Key.Flags,
                Name = entry.Key.Name,
            });
            total += entry.Value.Length;
        }

        var blockCount = (int)((total + BLOCK_SIZE - 1) / BLOCK_SIZE);
        var blocks = new AssetBundleBlockInfo[blockCount];
        for (var index = 0; index < blockCount; index++)
        {
            blocks[index] = new AssetBundleBlockInfo
            {
                DecompressedSize = (uint)Math.Min(BLOCK_SIZE, total - (long)index * BLOCK_SIZE),
            };
        }

        AssetBundleBlockAndDirInfo info = new()
        {
            Hash = new Hash128(new byte[16]),
            BlockInfos = blocks,
            DirectoryInfos = directory,
        };

        var header = new AssetBundleHeader
        {
            Signature = "UnityFS",
            Version = source.Version,
            GenerationVersion = source.GenerationVersion,
            EngineVersion = source.EngineVersion,
            FileStreamHeader = new AssetBundleFSHeader
            {
                Flags = AssetBundleFSHeaderFlags.HasDirectoryInfo | AssetBundleFSHeaderFlags.BlockInfoNeedPaddingAtStart,
            },
        };

        var infoBytes = Serialize(info);
        header.FileStreamHeader.CompressedSize = (uint)infoBytes.Length;
        header.FileStreamHeader.DecompressedSize = (uint)infoBytes.Length;

        var writer = new AssetsFileWriter(output);
        header.Write(writer);
        if (header.Version >= 7)
        {
            writer.Align16();
        }

        writer.Write(infoBytes);
        writer.Align16();
        if (writer.Position != header.GetFileDataOffset())
        {
            throw new InvalidOperationException("The bundle data offset does not match the header layout.");
        }

        // Keep another block ready per core while a slower block holds up ordered writes.
        int cores = Environment.ProcessorCount;
        int concurrency = workers > 0 ? workers : cores == 1 ? 1 : Math.Min(cores * 2, 64);
        if (concurrency < 1 || concurrency > 64)
            throw new ArgumentOutOfRangeException(nameof(workers));
        WriteBlocks(output, entries, blocks, compress, useK4os, concurrency);

        header.FileStreamHeader.TotalFileSize = output.Position;
        var rewrittenInfo = Serialize(info);
        if (rewrittenInfo.Length != infoBytes.Length)
        {
            throw new InvalidOperationException("The block list changed size between passes.");
        }

        output.Position = 0;
        header.Write(writer);
        if (header.Version >= 7)
        {
            writer.Align16();
        }

        writer.Write(rewrittenInfo);
        output.Position = header.FileStreamHeader.TotalFileSize;
        output.Flush();
    }

    private static void WriteBlocks(Stream output, IReadOnlyList<KeyValuePair<AssetBundleDirectoryInfo, Stream>> entries,
        AssetBundleBlockInfo[] blocks, bool compress, bool useK4os, int concurrency)
    {
        // Only the caller touches the shared streams. Each HC6 worker owns a pair of buffers
        // until the caller consumes its result in order and reuses the slot.
        int window = compress && useK4os ? Math.Min(concurrency, blocks.Length) : 0;
        var slots = new (byte[] Raw, byte[] Encoded, int Length, Task<int>? Size)[window];
        int pending = 0;
        int written = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BLOCK_SIZE);

        void WriteNext()
        {
            ref var slot = ref slots[written % window];
            int size;
            using (RecipePerformance.Measure("hc6-ordered-wait"))
                size = slot.Size!.GetAwaiter().GetResult();
            slot.Size = null;
            WriteEncoded(output, slot.Raw, slot.Length, blocks[written++], slot.Encoded, size);
            pending--;
        }

        void Emit(int length)
        {
            if (written + pending >= blocks.Length)
                throw new InvalidDataException("The input exceeds the declared bundle block count.");
            if (!compress || !useK4os)
            {
                byte[] bytes = compress ? LZ4Codec.Encode32HC(buffer, 0, length) : Array.Empty<byte>();
                WriteEncoded(output, buffer, length, blocks[written++], bytes, bytes.Length);
                return;
            }
#if UNITY_EDITOR
            throw new NotSupportedException("HC6 publication requires the standalone .NET tools.");
#else
            if (pending == window)
                WriteNext();
            ref var slot = ref slots[(written + pending) % window];
            int capacity = K4os.Compression.LZ4.LZ4Codec.MaximumOutputSize(length);
            byte[] encoded = slot.Encoded ??= ArrayPool<byte>.Shared.Rent(capacity);
            if (window == 1)
            {
                int size = EncodeHc6(buffer, length, encoded, capacity);
                WriteEncoded(output, buffer, length, blocks[written++], encoded, size);
                return;
            }

            // Swap in a free read buffer instead of copying the entire block. Task.Run uses
            // the default scheduler even if the caller occupies a limited scheduler's only slot.
            byte[] raw = buffer;
            buffer = slot.Raw ?? ArrayPool<byte>.Shared.Rent(BLOCK_SIZE);
            slot.Raw = raw;
            slot.Length = length;
            slot.Size = Task.Run(() => EncodeHc6(raw, length, encoded, capacity));
            pending++;
#endif
        }

        try
        {
            int filled = 0;
            foreach (var entry in entries)
            {
                Stream content = entry.Value;
                content.Position = 0;
                int read;
                while ((read = content.Read(buffer, filled, BLOCK_SIZE - filled)) > 0)
                {
                    filled += read;
                    if (filled == BLOCK_SIZE)
                    {
                        Emit(filled);
                        filled = 0;
                    }
                }
            }
            if (filled > 0)
                Emit(filled);
            while (pending > 0)
            {
                WriteNext();
            }
            if (written != blocks.Length)
                throw new InvalidOperationException($"Wrote {written} blocks, expected {blocks.Length}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            foreach (var slot in slots)
            {
                try
                {
                    slot.Size?.GetAwaiter().GetResult();
                }
                catch (Exception) when (slot.Size is { IsCompleted: true })
                {
                    // Observe outstanding faults without masking the original read, encode or write failure.
                }
                if (slot.Raw is not null)
                    ArrayPool<byte>.Shared.Return(slot.Raw);
                if (slot.Encoded is not null)
                    ArrayPool<byte>.Shared.Return(slot.Encoded);
            }
        }
    }

#if !UNITY_EDITOR
    private static int EncodeHc6(byte[] raw, int length, byte[] encoded, int capacity)
    {
        int size = K4os.Compression.LZ4.LZ4Codec.Encode(raw, 0, length, encoded, 0, capacity,
            K4os.Compression.LZ4.LZ4Level.L06_HC);
        return size > 0 ? size : throw new InvalidDataException("HC6 block encoding failed.");
    }
#endif

    private static void WriteEncoded(Stream output, byte[] buffer, int length, AssetBundleBlockInfo block,
        byte[] compressed, int size)
    {
        using var writeTime = RecipePerformance.Measure("bundle-output-write-io");
        if (size > 0 && size < length)
        {
            output.Write(compressed, 0, size);
            block.CompressedSize = (uint)size;
            block.Flags = LZ4HC_BLOCK;
        }
        else
        {
            output.Write(buffer, 0, length);
            block.CompressedSize = (uint)length;
            block.Flags = UNCOMPRESSED_BLOCK;
        }

        block.DecompressedSize = (uint)length;
    }

    private static byte[] Serialize(AssetBundleBlockAndDirInfo info)
    {
        using MemoryStream stream = new();
        info.Write(new AssetsFileWriter(stream) { BigEndian = true });
        return stream.ToArray();
    }
}
