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
        Assert.That(lines, Has.Count.EqualTo(7));
        Assert.That(lines[^1], Is.EqualTo("Checking stock files (1/1 files)."));
        files.Dispose();
        time.Advance(10);
        Assert.That(lines.Count(line => line.Contains("1/1 files")), Is.EqualTo(1));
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

    [TestCase("Reconstructing game files", 7668)]
    [TestCase("Staging target and rollback files", 8512)]
    public void FastAndEmptyPhasesPublishFinalCountsWhileOtherWorkContinues(string phase, int total)
    {
        var lines = new List<string>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(lines.Add, time);
        using var context = clock.Enter();
        using var archive = InstallProgressClock.TrackActivity("Checking ZIP");
        using (var files = new FileWorkProgress(phase, total))
        {
            Parallel.For(0, total, _ =>
            {
                using var item = files.BeginFile();
                item.Complete();
            });
        }
        using var empty = new FileWorkProgress("Rollback", 0);
        time.Advance(10);
        Assert.That(lines, Is.EqualTo(new[]
        {
            $"Checking ZIP (0s elapsed). {phase} ({total:N0}/{total:N0} files).",
            "Checking ZIP (0s elapsed). Rollback (0/0 files).",
            "Checking ZIP (10s elapsed)."
        }));
    }

    [Test]
    public void ForegroundCountsAndByteEstimateShareLogTicksWithTheBackgroundArchive()
    {
        var reports = new List<(string Log, InstallPhaseProgress Phase)>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock((line, _, phase) => reports.Add((line, phase)), time);
        using var context = clock.Enter();
        IDisposable? archive;
        using (InstallProgressClock.EnterBackground())
            archive = InstallProgressClock.TrackActivity("Checking ZIP");
        using (archive)
        {
            using var files = new FileWorkProgress("Reconstructing", 3, totalBytes: 1000);
            using var first = files.BeginFile();
            first.Complete(40);
            time.Advance(30);
            Assert.That(reports[^1].Phase.Remaining, Is.Null);
            using var second = files.BeginFile();
            second.Complete(460);
            time.Advance(10);
            var (line, phase) = reports[^1];
            Assert.That(line, Does.Contain("Checking ZIP"));
            Assert.That(phase.Caption, Is.EqualTo("Reconstructing (2/3 files)"));
            Assert.That(phase.Remaining, Is.EqualTo(TimeSpan.FromSeconds(40)));
            using var last = files.BeginFile();
            last.Complete(500);
            Assert.That(reports[^1].Phase.Completed, Is.EqualTo(3));
            Assert.That(reports[^1].Phase.Remaining, Is.Null);
            time.Advance(10);
            Assert.That(reports[^1].Phase.Total, Is.Null);
            Assert.That(reports[^1].Phase.Caption, Is.EqualTo("Checking ZIP (50s elapsed)"));
        }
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
