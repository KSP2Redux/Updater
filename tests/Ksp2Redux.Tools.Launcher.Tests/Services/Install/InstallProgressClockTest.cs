using System.Security.Cryptography;
using Ksp2Redux.Tools.Common.Services;

namespace Ksp2Redux.Tools.Launcher.Tests.Services.Install;

public class InstallProgressClockTest
{
    private const int MIB = 1024 * 1024;

    [Test]
    public void VerificationSamplesPartialReadsAndLeavesTheChecksumUnchanged()
    {
        var time = new ManualTime();
        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(_ => { }, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress(new InstallProgressMessage("Checking"), 2, 64 * MIB, showByteProgress: true);
        using var item = files.BeginFile();
        byte[] content = new byte[3 * MIB];
        new Random(7).NextBytes(content);
        using var file = new MemoryStream(content, writable: false);
        Stream input = item.TrackFile(file, content.Length);
        byte[] chunk = new byte[4096];
        for (int i = 0; i < MIB / chunk.Length; i++)
            input.ReadExactly(chunk);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(1));
        input.Position = 0;
        Assert.That(SHA256.HashData(input), Is.EqualTo(SHA256.HashData(content)));
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(3));
        item.Complete(content.Length);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(3));
    }

    [Test]
    public void StagedWritesAdvanceWithinOneFileAndExcludeHeaderRewrites()
    {
        var time = new ManualTime();
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        using var clock = new InstallProgressClock(events.Add, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress(new InstallProgressMessage("Building"), 2, 64 * MIB, showByteProgress: true);
        files.BeginFile().Complete(60 * MIB);
        using var item = files.BeginFile();
        using var file = new MemoryStream(4 * MIB);
        Stream output = item.TrackFile(file, 4 * MIB);
        byte[] block = new byte[MIB];
        output.Write(block, 0, block.Length);
        time.AdvanceMilliseconds(330);
        output.Write(block.AsSpan());
        time.AdvanceMilliseconds(330);
        output.Seek(0, SeekOrigin.Begin);
        output.Write("UnityFS"u8);
        output.Write(block, 7, MIB - 7);
        time.AdvanceMilliseconds(330);
        Assert.That(samples.Select(p => p.Completed), Is.EqualTo(new[] { 0, 61, 62, 62 }));
        Assert.That(file.GetBuffer()[..7], Is.EqualTo("UnityFS"u8.ToArray()));
        output.Position = 2 * MIB;
        output.Write(block.AsSpan());
        output.Write(block.AsSpan());
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(63));
        Assert.That(events, Has.Count.EqualTo(1));
        item.Complete(4 * MIB);
        Assert.That(samples[^1].Completed, Is.EqualTo(64));
        Assert.That(events, Has.Count.EqualTo(2));
    }

    [Test]
    public void LargeScanSamplesInFlightBytesOnceAcrossWorkersAndWaitsForVerification()
    {
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(events.Add, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress(new InstallProgressMessage("Checking"), 2, 128 * MIB, showByteProgress: true);
        using var first = files.BeginFile();
        using var second = files.BeginFile();
        first.ReportBytes(16 * MIB);
        second.ReportBytes(48 * MIB);
        Assert.That(samples, Has.Count.EqualTo(1));
        time.AdvanceMilliseconds(30_030);
        Assert.That(samples[^1].Caption, Is.EqualTo("Checking (64/128 MiB)"));
        Assert.That(samples[^1].Remaining, Is.EqualTo(TimeSpan.FromSeconds(30)));
        Assert.That(samples[^1].IsStalled, Is.True);
        second.ReportBytes(49 * MIB);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(65));
        Assert.That(samples[^1].IsStalled, Is.False);
        first.Complete(16 * MIB);
        first.ReportBytes(17 * MIB);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(65));
        second.ReportBytes(112 * MIB);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Completed, Is.EqualTo(127));
        Assert.That(samples[^1].Remaining, Is.Null);
        Assert.That(events, Is.EqualTo(new[] { "Checking..." }));
        second.Complete(112 * MIB);
        Assert.That(samples[^1].Caption, Is.EqualTo("Checking (128/128 MiB)"));
        Assert.That(events, Is.EqualTo(new[] { "Checking...", "Finished checking." }));
    }

    [TestCase(0, true)]
    [TestCase(64 * MIB - 1, true)]
    [TestCase(128 * MIB, false)]
    public void OrdinaryScansKeepFileUnits(int totalBytes, bool showByteProgress)
    {
        var samples = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(_ => { }, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress(new InstallProgressMessage("Checking"), 2, totalBytes, showByteProgress: showByteProgress);
        using var item = files.BeginFile();
        Assert.That(item.ReportsBytes, Is.False);
        item.ReportBytes(10 * MIB);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Caption, Is.EqualTo("Checking (0/2 files)"));
        item.Complete(10 * MIB);
        time.AdvanceMilliseconds(330);
        Assert.That(samples[^1].Caption, Is.EqualTo("Checking (1/2 files)"));
    }

    [Test]
    public void LogOnlyVerificationSkipsReadTracking()
    {
        var events = new List<string>();
        using var clock = new InstallProgressClock(events.Add);
        using var context = clock.Enter();
        using var files = new FileWorkProgress(new InstallProgressMessage("Checking"), 1, 64 * MIB, showByteProgress: true);
        using var item = files.BeginFile();
        Assert.That(item.ReportsBytes, Is.False);
        item.Complete(64 * MIB);
        Assert.That(events, Is.EqualTo(new[] { "Checking...", "Finished checking." }));
    }

    [Test]
    public void BarSamplesEvery330MillisecondsAndFinishesImmediatelyWithoutLoggingCounts()
    {
        var events = new List<string>();
        var samples = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(events.Add, samples.Add, time);
        using var context = clock.Enter();
        using var files = new FileWorkProgress("Checking stock files", 3);
        files.BeginFile().Complete();
        time.AdvanceMilliseconds(329);
        Assert.That(samples.Select(s => s.Completed), Is.EqualTo(new[] { 0 }));
        time.AdvanceMilliseconds(1);
        files.BeginFile().Complete();
        time.AdvanceMilliseconds(330);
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
            time.AdvanceMilliseconds(10260);
            Assert.That(reports[^1].Caption, Is.EqualTo("Reconstructing (2/3 files)"));
            Assert.That(reports[^1].Remaining, Is.EqualTo(TimeSpan.FromSeconds(40)));
            files.BeginFile().Complete(500);
            Assert.That(reports[^2].Completed, Is.EqualTo(3));
            Assert.That(reports[^1].Caption, Is.EqualTo("Checking ZIP"));
        }
        Assert.That(events, Is.EqualTo(new[] { "Checking ZIP...", "Reconstructing...", "Finished reconstructing." }));
    }

    [Test]
    public void OnlyAnUnchangedPartialCountShimmersAndNewActivityResetsTheDelay()
    {
        var samples = new List<InstallPhaseProgress>();
        var time = new ManualTime();
        using var clock = new InstallProgressClock(_ => { }, samples.Add, time);
        using var context = clock.Enter();
        for (int pass = 0; pass < 2; pass++)
        {
            using var files = new FileWorkProgress("Checking", 3);
            time.AdvanceMilliseconds(1320);
            Assert.That(samples[^1].IsStalled, Is.False);
            files.BeginFile().Complete();
            time.AdvanceMilliseconds(330);
            time.AdvanceMilliseconds(989);
            Assert.That(samples[^1].IsStalled, Is.False);
            time.AdvanceMilliseconds(1);
            Assert.That(samples[^1], Has.Property("IsStalled").True.And.Property("Completed").EqualTo(1));
            files.BeginFile().Complete();
            time.AdvanceMilliseconds(330);
            Assert.That(samples[^1].IsStalled, Is.False);
            files.BeginFile().Complete();
            Assert.That(samples[^1].Completed, Is.EqualTo(3));
            Assert.That(samples[^1].IsStalled, Is.False);
        }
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
        private long _milliseconds;
        private long _next;
        private long _period;

        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _milliseconds;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _next = _milliseconds + (long)dueTime.TotalMilliseconds;
            _period = (long)period.TotalMilliseconds;
            _timer = new Timer(() => callback(state));
            return _timer;
        }

        public void Advance(int seconds) => AdvanceMilliseconds(seconds * 1000);

        public void AdvanceMilliseconds(int milliseconds)
        {
            long end = _milliseconds + milliseconds;
            while (_period > 0 && _next <= end)
            {
                _milliseconds = _next;
                _next += _period;
                _timer?.Fire();
            }
            _milliseconds = end;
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
