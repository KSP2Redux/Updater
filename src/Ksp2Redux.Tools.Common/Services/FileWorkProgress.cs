namespace Ksp2Redux.Tools.Common.Services;

/// <summary>Tracks whole items and optional byte counts for a sampled install phase.</summary>
public sealed class FileWorkProgress : IDisposable
{
    private const int MIB = 1024 * 1024;
    private readonly InstallProgressClock? _clock = InstallProgressClock.Current;
    private readonly IDisposable? _activity;
    private readonly object _gate = new();
    private readonly Dictionary<long, long> _active = new();
    private readonly InstallProgressMessage _phase;
    private readonly InstallProgressMessage _unit;
    private readonly int _total;
    private readonly long _totalBytes;
    private readonly int _totalMiB;
    private readonly long _started;
    private long _completedBytes;
    private int _completed;
    private long _nextItem;

    /// <summary>Register a counted phase with the shared install clock.</summary>
    /// <param name="phase">The work currently being done.</param>
    /// <param name="total">The number of items covered by the phase.</param>
    /// <param name="unit">The plural item name.</param>
    public FileWorkProgress(string phase, int total, string unit = "files") : this(phase, total, 0, unit) { }

    /// <summary>Register a counted phase with a known byte total for estimating its remaining time.</summary>
    public FileWorkProgress(string phase, int total, long totalBytes, string unit = "files")
        : this(InstallProgressMessages.FromEnglish(phase), total, totalBytes, InstallProgressMessages.FromEnglish(unit))
    {
    }

    internal FileWorkProgress(InstallProgressMessage phase, int total, InstallProgressMessage? unit = null)
        : this(phase, total, 0, unit)
    {
    }

    internal FileWorkProgress(InstallProgressMessage phase, int total, long totalBytes, InstallProgressMessage? unit = null,
        bool showByteProgress = false)
    {
        _phase = phase;
        _total = total;
        _totalBytes = totalBytes;
        _started = _clock?.Timestamp ?? 0;
        _unit = unit ?? InstallProgressMessages.Files;
        // A handful of very large bundles can account for most of a stock install. Choose
        // one scale for the whole scan, keeping file counts for small or unknown totals.
        if (showByteProgress && _clock?.HasProgressDisplay == true &&
            totalBytes >= 64L * MIB && totalBytes <= (long)int.MaxValue * MIB)
        {
            _totalMiB = (int)((totalBytes + MIB - 1) / MIB);
            _unit = InstallProgressMessages.Mebibytes;
        }
        _activity = _clock?.Track(phase, Snapshot, () => Volatile.Read(ref _completed) == _total);
        if (total == 0)
            _activity?.Dispose();
    }

    /// <summary>Mark one item in flight until its caller finishes or abandons the work.</summary>
    /// <returns>The scope to complete and then dispose.</returns>
    public WorkItem BeginFile()
    {
        if (_clock is null)
            return default;
        lock (_gate)
        {
            long item = ++_nextItem;
            _active.Add(item, 0);
            return new WorkItem(this, item);
        }
    }

    private void RecordBytes(long item, long bytes)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(item, out long previous) && bytes > previous)
                _active[item] = bytes;
        }
    }

    private void Finish(long item, bool completed, long bytes)
    {
        lock (_gate)
        {
            if (!_active.Remove(item) || !completed)
                return;
            _completedBytes += bytes;
            if (++_completed != _total)
                return;
        }

        // The clock samples under its own lock, so release the file lock before the final report.
        _activity?.Dispose();
    }

    private InstallPhaseProgress Snapshot(long now)
    {
        lock (_gate)
        {
            var clock = _clock!;
            long elapsed = clock.Seconds(_started, now);
            int completed = _completed;
            int total = _total;
            long bytes = _completedBytes;
            if (_totalMiB != 0)
            {
                // Only Finish can complete a file. Its bytes replace the in-flight count.
                foreach (long processed in _active.Values)
                    bytes += processed;
                total = _totalMiB;
                completed = _completed == _total ? total : (int)Math.Min(bytes / MIB, total - 1);
            }
            TimeSpan? remaining = null;
            if (_completed < _total && bytes > 0 && bytes < _totalBytes &&
                elapsed >= 30 && bytes >= _totalBytes * 0.05)
            {
                double seconds = (double)(_totalBytes - bytes) / bytes * elapsed;
                remaining = TimeSpan.FromSeconds(seconds);
            }
            return new(clock.FormatCaption(_phase, completed, total, _unit), completed, total, remaining);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _activity?.Dispose();

    // Exact copies, bundle writers and the transaction checksum all use seekable files.
    // Track the furthest offset so a UnityFS header rewrite does not count twice.
    // The caller owns and closes the underlying file.
    private sealed class MeasuredFile(Stream file, WorkItem item) : Stream
    {
        private long _sinceSample;

        public override bool CanRead => file.CanRead;
        public override bool CanWrite => file.CanWrite;
        public override bool CanSeek => file.CanSeek;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void SetLength(long value) => file.SetLength(value);
        public override void Flush() => file.Flush();

        public override int Read(byte[] buffer, int offset, int count) => Record(file.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Record(file.Read(buffer));

        public override void Write(byte[] buffer, int offset, int count)
        {
            file.Write(buffer, offset, count);
            Record(count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            file.Write(buffer);
            Record(buffer.Length);
        }

        // HashData can issue small reads. Only take the progress lock once per MiB.
        private int Record(int count)
        {
            _sinceSample += count;
            if (_sinceSample >= MIB)
            {
                _sinceSample %= MIB;
                item.ReportBytes(file.Position);
            }
            return count;
        }
    }

    /// <summary>Tracks one item without publishing a per-item log line.</summary>
    public readonly struct WorkItem : IDisposable
    {
        private readonly FileWorkProgress? _owner;
        private readonly long _item;

        internal WorkItem(FileWorkProgress owner, long item) => (_owner, _item) = (owner, item);

        internal bool ReportsBytes => _owner?._totalMiB > 0;

        internal Stream TrackFile(Stream file, long length) =>
            ReportsBytes && length >= MIB ? new MeasuredFile(file, this) : file;

        /// <summary>Record an absolute file offset without publishing a log line.</summary>
        internal void ReportBytes(long bytes)
        {
            if (ReportsBytes)
                _owner!.RecordBytes(_item, bytes);
        }

        /// <summary>Count this item once.</summary>
        public void Complete() => Complete(0);

        /// <summary>Count the item and its processed bytes once.</summary>
        public void Complete(long bytes) => _owner?.Finish(_item, true, bytes);

        /// <summary>Remove an abandoned item from the in-flight count.</summary>
        public void Dispose() => _owner?.Finish(_item, false, 0);
    }
}
