using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class InstallProgressClockTest
{
    [Test]
    public void SlowFileReportsElapsedTimeAndCompletesOnce()
    {
        var lines = new List<string>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(lines.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress("Checking stock files", 1);
        using var item = files.BeginFile();

        time.Advance(60);

        Assert.That(lines, Is.EqualTo(Enumerable.Range(1, 6).Select(tick =>
            $"Checking stock files (0/1 files, 1 in flight, longest active {tick * 10}s).")));
        item.Complete();
        item.Complete();
        Assert.That(lines, Has.Count.EqualTo(6));
        time.Advance(10);
        Assert.That(lines[^1], Is.EqualTo("Checking stock files (1/1 files)."));
    }

    [Test]
    public void ConcurrentActivitiesShareOneClockAndMilestonesResetTheQuietPeriod()
    {
        var lines = new List<string>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(lines.Add, time);
        using var context = clock.Enter();
        using var recipe = new FileWorkProgress("Reconstructing", 2);
        using var archive = new FileWorkProgress("Writing recovery ZIP", 3);
        using var file = archive.BeginFile();

        time.Advance(9);
        clock.Milestone("Recipe inputs verified", () => lines.Add("Recipe inputs verified"));
        time.Advance(9);
        Assert.That(lines, Is.EqualTo(new[] { "Recipe inputs verified" }));

        time.Advance(1);
        Assert.That(lines, Is.EqualTo(new[]
        {
            "Recipe inputs verified",
            "Reconstructing (0/2 files). Writing recovery ZIP (0/3 files, 1 in flight, longest active 19s)."
        }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ClockStopsOnCancellationUnlessCommittedCleanupStillOwnsIt(bool cleanupQueued)
    {
        var lines = new List<string>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(lines.Add, time);
        using var context = clock.Enter();
        using var cleanup = cleanupQueued ? clock.Retain() : null;
        using var stop = new CancellationTokenSource();
        using (var files = new FileWorkProgress("Verifying game files", 1))
        {
            using var abandoned = files.BeginFile();
            stop.Cancel();
            Assert.Throws<OperationCanceledException>(stop.Token.ThrowIfCancellationRequested);
        }
        clock.Dispose();
        using var activity = InstallProgressClock.TrackActivity("Checking the recovery ZIP checksum");
        time.Advance(10);
        Assert.That(lines, Is.EqualTo(cleanupQueued
            ? new[] { "Checking the recovery ZIP checksum (10s elapsed)." }
            : Array.Empty<string>()));

        cleanup?.Dispose();
        time.Advance(60);
        Assert.That(lines, Has.Count.EqualTo(cleanupQueued ? 1 : 0));
    }

    internal sealed class ManualTime : TimeProvider
    {
        private Timer? _timer;
        private long _seconds;

        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new Timer(() => callback(state));
            return _timer;
        }

        public void Advance(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                _seconds++;
                _timer?.Fire();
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
