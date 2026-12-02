using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class InstallProgressClockTest
{
    [Test]
    public void BarSamplesEveryTwoSecondsAndFinishesImmediatelyWithoutLoggingCounts()
    {
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(events.Add, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress("Checking stock files", 3);
        files.BeginFile().Complete();
        time.Advance(1);
        Assert.That(samples.Select(s => s.Completed), Is.EqualTo(new[] { 0 }));
        time.Advance(1);
        files.BeginFile().Complete();
        time.Advance(2);
        var last = files.BeginFile();
        last.Complete();
        last.Complete();
        Assert.That(samples.Select(s => s.Completed), Is.EqualTo(new[] { 0, 1, 2, 3 }));
        Assert.That(events, Is.EqualTo(new[] { "Checking stock files...", "Finished checking stock files." }));
    }

    [Test]
    public void ForegroundKeepsItsBarAndEstimateDuringBackgroundWork()
    {
        var events = new List<string>();
        var reports = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(events.Add, reports.Add, time);
        using var context = clock.Enter();
        IDisposable? archive;
        using (InstallProgressClock.EnterBackground())
            archive = InstallProgressClock.TrackActivity("Checking ZIP");
        using (archive)
        {
            using var files = new FileWorkProgress("Reconstructing", 3, totalBytes: 1000);
            files.BeginFile().Complete(40);
            time.Advance(30);
            Assert.That(reports[^1].Remaining, Is.Null);
            files.BeginFile().Complete(460);
            time.Advance(10);
            Assert.That(reports[^1].Caption, Is.EqualTo("Reconstructing (2/3 files)"));
            Assert.That(reports[^1].Remaining, Is.EqualTo(TimeSpan.FromSeconds(40)));
            files.BeginFile().Complete(500);
            Assert.That(reports[^2].Completed, Is.EqualTo(3));
            Assert.That(reports[^1].Caption, Is.EqualTo("Checking ZIP"));
        }
        Assert.That(events, Is.EqualTo(new[] { "Checking ZIP...", "Reconstructing...", "Finished reconstructing." }));
    }

    [TestCase(0)]
    [TestCase(7668)]
    public void FastAndEmptyPhasesFinishOnceBetweenTicks(int total)
    {
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(events.Add, samples.Add, new ManualTime());
        using var context = clock.Enter();
        using (var files = new FileWorkProgress("Reconstructing", total))
        {
            Parallel.For(0, total, _ => files.BeginFile().Complete());
        }
        Assert.That(events, Is.EqualTo(new[] { "Reconstructing...", "Finished reconstructing." }));
        Assert.That(samples[^1].Completed, Is.EqualTo(total));
        Assert.That(samples[^1].Total, Is.EqualTo(total));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CancelledWorkNeverLogsCompletionAndRetainedCleanupKeepsReporting(bool cleanupQueued)
    {
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(events.Add, samples.Add, time);
        using var context = clock.Enter();
        using var cleanup = cleanupQueued ? clock.Retain() : null;
        using (var files = new FileWorkProgress("Verifying", 1))
        {
            using var abandoned = files.BeginFile();
        }
        clock.Dispose();
        using var activity = InstallProgressClock.TrackActivity("Checking ZIP");
        time.Advance(2);
        Assert.That(events, Is.EqualTo(cleanupQueued ? new[] { "Verifying...", "Checking ZIP..." } : new[] { "Verifying..." }));
        if (cleanupQueued)
            Assert.That(samples[^1].Caption, Is.EqualTo("Checking ZIP"));
        int count = samples.Count;
        cleanup?.Dispose();
        time.Advance(10);
        Assert.That(samples, Has.Count.EqualTo(count));
    }

    internal sealed class ManualTime : TimeProvider
    {
        private Timer? _timer;
        private long _seconds;
        private long _next;
        private long _period;

        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _next = _seconds + (long)dueTime.TotalSeconds;
            _period = (long)period.TotalSeconds;
            _timer = new Timer(() => callback(state));
            return _timer;
        }

        public void Advance(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                _seconds++;
                if (_seconds == _next)
                {
                    _timer?.Fire();
                    _next += _period;
                }
            }
        }

        private sealed class Timer(Action callback) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                if (!_disposed)
                    callback();
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
