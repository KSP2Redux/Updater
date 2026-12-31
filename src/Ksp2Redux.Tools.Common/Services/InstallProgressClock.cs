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
    private readonly Action<InstallProgressMessage, bool, string> _writeEvent;
    private readonly Func<InstallProgressMessage, int?, int?, InstallProgressMessage?, string>? _formatCaption;
    private readonly Action<InstallPhaseProgress>? _progress;
    private readonly ITimer? _timer;
    private readonly object _gate = new();
    private readonly List<(Func<long, InstallPhaseProgress> Sample, bool Background)> _activities = new();
    private readonly List<Func<long, string>> _countdowns = new();
    private string _phase;
    private Func<long, InstallPhaseProgress>? _lastActivity;
    private int _lastCount;
    private long _lastChange;
    private int _owners = 1;
    private bool _ownerDisposed;
    private bool _outputUnavailable;

    /// <summary>Record task events and sample the foreground bar when a display is attached.</summary>
    public InstallProgressClock(Action<string> writeEvent, Action<InstallPhaseProgress>? progress = null, TimeProvider? time = null)
        : this((_, _, english) => writeEvent(english), progress, null, time)
    {
    }

    internal InstallProgressClock(Action<InstallProgressMessage, bool, string> writeEvent,
        Action<InstallPhaseProgress>? progress,
        Func<InstallProgressMessage, int?, int?, InstallProgressMessage?, string>? formatCaption,
        TimeProvider? time = null)
    {
        _writeEvent = writeEvent;
        _progress = progress;
        _formatCaption = formatCaption;
        _phase = FormatCaption(InstallProgressMessages.PreparingInstall);
        _time = time ?? TimeProvider.System;
        if (progress is not null)
            _timer = _time.CreateTimer(_ => Pulse(), null, REPORT_INTERVAL, REPORT_INTERVAL);
    }

    /// <summary>Gets the clock for the current install work, if any.</summary>
    public static InstallProgressClock? Current => Active.Value;

    internal bool HasProgressDisplay => _progress is not null;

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
            if (_countdowns.Count == 0 && !_activities.Any(activity => !activity.Background))
                _progress?.Invoke(new(_phase));
        }
    }

    // Overlay the active counter without replacing its phase or treating the wait as work.
    internal IDisposable? ShowCountdown(int seconds, Func<int, InstallProgressMessage> message)
    {
        long started = Timestamp;
        string Caption(long now) => FormatCaption(message((int)Math.Max(1, seconds - Seconds(started, now))));
        lock (_gate)
        {
            if (_owners == 0)
                return null;
            var initial = message(seconds);
            _writeEvent(initial, false, initial.English);
            _countdowns.Add(Caption);
            ReportProgress();
        }
        return new Scope(() =>
        {
            lock (_gate)
            {
                _countdowns.Remove(Caption);
                if (_owners != 0)
                    ReportProgress();
            }
        });
    }

    /// <summary>Describe a long operation that has no useful count, such as a single archive checksum.</summary>
    /// <param name="description">The operation name.</param>
    /// <returns>A scope removing the activity.</returns>
    public static IDisposable? TrackActivity(string description) =>
        TrackActivity(InstallProgressMessages.FromEnglish(description));

    internal static IDisposable? TrackActivity(InstallProgressMessage description)
    {
        var clock = Current;
        if (clock is null)
            return null;
        var progress = new InstallPhaseProgress(clock.FormatCaption(description));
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
    public IDisposable TrackCount(string phase, int total, string unit, Func<int> completed) =>
        TrackCount(InstallProgressMessages.FromEnglish(phase), total, InstallProgressMessages.FromEnglish(unit), completed);

    internal IDisposable TrackCount(InstallProgressMessage phase, int total, InstallProgressMessage unit, Func<int> completed)
    {
        return Track(phase, _ =>
        {
            int count = completed();
            return new InstallPhaseProgress(FormatCaption(phase, count, total, unit), count, total);
        }, () => completed() == total);
    }

    internal string FormatCaption(InstallProgressMessage phase, int? completed = null, int? total = null,
        InstallProgressMessage? unit = null)
    {
        if (_formatCaption is not null)
            return _formatCaption(phase, completed, total, unit);
        if (completed is null || total is null)
            return phase.English;
        string suffix = unit is { English.Length: > 0 } ? " " + unit.Value.English : "";
        return $"{phase.English} ({completed:N0}/{total:N0}{suffix})";
    }

    internal IDisposable Track(InstallProgressMessage phase, Func<long, InstallPhaseProgress> snapshot, Func<bool>? reportOnEnd = null)
    {
        var activity = (snapshot, Background.Value);
        lock (_gate)
        {
            _activities.Add(activity);
            if (_owners != 0)
            {
                _writeEvent(phase, false, phase.English + "...");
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
                    string english = phase.English.Length == 0
                        ? "Task complete."
                        : $"Finished {char.ToLowerInvariant(phase.English[0])}{phase.English[1..]}.";
                    _writeEvent(phase, true, english);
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
            if (_countdowns.Count > 0)
            {
                progress = progress with { Caption = _countdowns[^1](now), Remaining = null, IsStalled = false };
                _lastActivity = null;
            }
            else if (!ReferenceEquals(sample, _lastActivity) || progress.Completed != _lastCount)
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
