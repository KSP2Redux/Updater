namespace Ksp2Redux.Tools.Common.Services;

/// <summary>Tracks whole items for a concurrently sampled install phase.</summary>
public sealed class FileWorkProgress : IDisposable
{
    private readonly InstallProgressClock? _clock = InstallProgressClock.Current;
    private readonly IDisposable? _activity;
    private readonly object _gate = new();
    private readonly HashSet<long> _active = new();
    private readonly InstallProgressMessage _phase;
    private readonly InstallProgressMessage _unit;
    private readonly int _total;
    private readonly long _totalBytes;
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

    internal FileWorkProgress(InstallProgressMessage phase, int total, long totalBytes, InstallProgressMessage? unit = null)
    {
        _phase = phase;
        _total = total;
        _totalBytes = totalBytes;
        _started = _clock?.Timestamp ?? 0;
        _unit = unit ?? InstallProgressMessages.Files;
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
            _active.Add(item);
            return new WorkItem(this, item);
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
            TimeSpan? remaining = null;
            if (_completed < _total && _completedBytes > 0 && _completedBytes < _totalBytes &&
                elapsed >= 30 && _completedBytes >= _totalBytes * 0.05)
            {
                double seconds = (double)(_totalBytes - _completedBytes) / _completedBytes * elapsed;
                remaining = TimeSpan.FromSeconds(seconds);
            }
            return new(clock.FormatCaption(_phase, _completed, _total, _unit), _completed, _total, remaining);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _activity?.Dispose();

    /// <summary>Tracks one item without publishing a per-item log line.</summary>
    public readonly struct WorkItem : IDisposable
    {
        private readonly FileWorkProgress? _owner;
        private readonly long _item;

        internal WorkItem(FileWorkProgress owner, long item) => (_owner, _item) = (owner, item);

        /// <summary>Count this item once.</summary>
        public void Complete() => Complete(0);

        /// <summary>Count the item and its processed bytes once.</summary>
        public void Complete(long bytes) => _owner?.Finish(_item, true, bytes);

        /// <summary>Remove an abandoned item from the in-flight count.</summary>
        public void Dispose() => _owner?.Finish(_item, false, 0);
    }
}
