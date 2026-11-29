namespace Ksp2Redux.Tools.Common.Services;

/// <summary>Coalesces work from one install into a single timed progress stream.</summary>
public sealed class InstallProgressClock : IDisposable
{
    private static readonly AsyncLocal<InstallProgressClock?> Active = new();
    private static readonly TimeSpan REPORT_INTERVAL = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _time;
    private readonly Action<string> _write;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private readonly List<Func<long, string>> _activities = new();
    private long _lastReport;
    private long _phaseStarted;
    private string _phase = "Preparing the install";
    private int _owners = 1;
    private bool _ownerDisposed;
    private bool _outputUnavailable;

    /// <summary>Start a clock with an optional controllable time source.</summary>
    /// <param name="write">The receiver for periodic progress lines.</param>
    /// <param name="time">The monotonic clock and timer provider.</param>
    public InstallProgressClock(Action<string> write, TimeProvider? time = null)
    {
        _write = write;
        _time = time ?? TimeProvider.System;
        _lastReport = _phaseStarted = _time.GetTimestamp();
        _timer = _time.CreateTimer(_ => Pulse(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Gets the clock for the current install work, if any.</summary>
    public static InstallProgressClock? Current => Active.Value;

    /// <summary>Make this clock visible to callers and concurrent workers in this execution context.</summary>
    /// <returns>A scope restoring the previous clock.</returns>
    public IDisposable Enter()
    {
        var previous = Active.Value;
        Active.Value = this;
        return new Scope(() => Active.Value = previous);
    }

    /// <summary>Keep the same clock running for a queued cleanup job.</summary>
    /// <returns>A separate ownership scope.</returns>
    public IDisposable Retain()
    {
        var hold = new Scope(Release);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_owners == 0, this);
            _owners++;
        }
        return hold;
    }

    /// <summary>Emit a real transition immediately.</summary>
    /// <param name="phase">The text used to describe work when no explicit counter is active.</param>
    /// <param name="emit">The action preserving the caller's localized message.</param>
    public void Milestone(string phase, Action emit)
    {
        lock (_gate)
        {
            if (_owners == 0)
                return;
            string text = phase.Trim().TrimEnd('.', '…');
            _lastReport = _phaseStarted = _time.GetTimestamp();
            _phase = text;
            emit();
        }
    }

    /// <summary>Describe a long operation that has no useful count, such as a single archive checksum.</summary>
    /// <param name="description">The operation name.</param>
    /// <returns>A scope removing the activity.</returns>
    public static IDisposable? TrackActivity(string description)
    {
        var clock = Current;
        if (clock is null)
            return null;
        long start = clock.Timestamp;
        return clock.Track(now => $"{description} ({clock.Seconds(start, now)}s elapsed)");
    }

    internal long Timestamp => _time.GetTimestamp();

    internal long Seconds(long start, long end) => (long)_time.GetElapsedTime(start, end).TotalSeconds;

    internal IDisposable Track(Func<long, string> snapshot)
    {
        lock (_gate)
            _activities.Add(snapshot);
        return new Scope(() =>
        {
            lock (_gate)
                _activities.Remove(snapshot);
        });
    }

    private void Pulse()
    {
        lock (_gate)
        {
            long now = Timestamp;
            if (_owners == 0 || _outputUnavailable || _time.GetElapsedTime(_lastReport, now) < REPORT_INTERVAL)
                return;
            _lastReport = now;
            string text = _activities.Count == 0
                ? $"{_phase} ({Seconds(_phaseStarted, now)}s elapsed)"
                : string.Join(". ", _activities.Select(snapshot => snapshot(now)));
            try
            {
                _write(text + ".");
            }
            catch (Exception failure) when (failure is IOException or ObjectDisposedException)
            {
                _outputUnavailable = true;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_ownerDisposed)
                return;
            _ownerDisposed = true;
        }
        Release();
    }

    private void Release()
    {
        // Taking the same gate as Pulse settles any in-progress write before the owner returns.
        lock (_gate)
        {
            if (--_owners != 0)
                return;
        }
        _timer.Dispose();
    }

    private sealed class Scope(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
