namespace Ksp2Redux.Tools.Common.Services;

/// <summary>A sampled phase for the install bar.</summary>
public sealed record InstallPhaseProgress(string Caption, int Completed = 0,
    int? Total = null, TimeSpan? Remaining = null, bool IsStalled = false);

/// <summary>Coalesces work from one install into a single timed progress stream.</summary>
public sealed class InstallProgressClock : IDisposable
{
    private static readonly AsyncLocal<InstallProgressClock?> Active = new();
    private static readonly TimeSpan REPORT_INTERVAL = TimeSpan.FromMilliseconds(330);
    private static readonly TimeSpan STALL_INTERVAL = TimeSpan.FromMilliseconds(990);
    private static readonly AsyncLocal<bool> Background = new();
    private readonly TimeProvider _time;
    private readonly Action<string> _writeEvent;
    private readonly Action<InstallPhaseProgress>? _progress;
    private readonly ITimer? _timer;
    private readonly object _gate = new();
    private readonly List<(Func<long, InstallPhaseProgress> Sample, bool Background)> _activities = new();
    private string _phase = "Preparing the install";
    private Func<long, InstallPhaseProgress>? _lastActivity;
    private int _lastCount;
    private long _lastChange;
    private int _owners = 1;
    private bool _ownerDisposed;
    private bool _outputUnavailable;

    /// <summary>Record task events and sample the foreground bar when a display is attached.</summary>
    public InstallProgressClock(Action<string> writeEvent, Action<InstallPhaseProgress>? progress = null, TimeProvider? time = null)
    {
        _writeEvent = writeEvent;
        _progress = progress;
        _time = time ?? TimeProvider.System;
        if (progress is not null)
            _timer = _time.CreateTimer(_ => Pulse(), null, REPORT_INTERVAL, REPORT_INTERVAL);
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

    /// <summary>Record a milestone and update the bar when no foreground counter owns it.</summary>
    public void Milestone(string phase, Action emit)
    {
        lock (_gate)
        {
            if (_owners == 0)
                return;
            emit();
            if (Background.Value)
                return;
            _phase = phase.Trim().TrimEnd('.', '…');
            if (!_activities.Any(activity => !activity.Background))
                _progress?.Invoke(new(_phase));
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
        var progress = new InstallPhaseProgress(description);
        return clock.Track(description, _ => progress);
    }

    /// <summary>Give concurrent foreground work priority on the single install bar.</summary>
    public static IDisposable EnterBackground()
    {
        bool previous = Background.Value;
        Background.Value = true;
        return new Scope(() => Background.Value = previous);
    }

    internal long Timestamp => _time.GetTimestamp();

    internal long Seconds(long start, long end) => (long)_time.GetElapsedTime(start, end).TotalSeconds;

    /// <summary>Sample an existing worker counter without adding callbacks for each item.</summary>
    public IDisposable TrackCount(string phase, int total, string unit, Func<int> completed)
    {
        return Track(phase, _ =>
        {
            int count = completed();
            string text = $"{phase} ({count:N0}/{total:N0} {unit})";
            return new InstallPhaseProgress(text, count, total);
        }, () => completed() == total);
    }

    internal IDisposable Track(string phase, Func<long, InstallPhaseProgress> snapshot, Func<bool>? reportOnEnd = null)
    {
        var activity = (snapshot, Background.Value);
        lock (_gate)
        {
            _activities.Add(activity);
            if (_owners != 0)
            {
                _writeEvent(phase + "...");
                ReportProgress();
            }
        }
        return new Scope(() =>
        {
            lock (_gate)
            {
                if (_owners != 0 && reportOnEnd?.Invoke() == true)
                {
                    ReportProgress();
                    _writeEvent(phase.Length == 0 ? "Task complete." : $"Finished {char.ToLowerInvariant(phase[0])}{phase[1..]}.");
                }
                _activities.Remove(activity);
                if (_owners != 0 && _activities.Count != 0)
                    ReportProgress();
            }
        });
    }

    private void Pulse()
    {
        lock (_gate)
        {
            if (_owners != 0)
                ReportProgress();
        }
    }

    private void ReportProgress()
    {
        if (_progress is null || _outputUnavailable)
            return;
        long now = Timestamp;
        try
        {
            var activity = _activities.FirstOrDefault(activity => !activity.Background);
            var sample = activity.Sample ?? _activities.FirstOrDefault().Sample;
            var progress = sample is null ? new InstallPhaseProgress(_phase) : sample(now);
            if (!ReferenceEquals(sample, _lastActivity) || progress.Completed != _lastCount)
            {
                _lastActivity = sample;
                _lastCount = progress.Completed;
                _lastChange = now;
            }
            else if (progress.Completed > 0 && progress.Completed < progress.Total &&
                _time.GetElapsedTime(_lastChange, now) >= STALL_INTERVAL)
            {
                progress = progress with { IsStalled = true };
            }
            _progress(progress);
        }
        catch (Exception failure) when (failure is IOException or ObjectDisposedException)
        {
            _outputUnavailable = true;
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
        _timer?.Dispose();
    }

    private sealed class Scope(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
