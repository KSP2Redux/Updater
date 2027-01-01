using System.IO.Abstractions;

namespace Ksp2Redux.Tools.Common.Transactions;

// The coordinator announces the first batch. Workers count only successful deletions.
internal sealed class CleanupAudit(Action<string>? log, string operation, string root) : IDisposable
{
    private int _files;
    private long _bytes;
    private bool _started;
    internal bool Complete { get; set; }
    internal bool TotalsKnown { get; set; } = true;

    internal void Start()
    {
        if (log is null || _started)
            return;
        _started = true;
        Write($"Starting cleanup operation={operation} root=\"{root}\"");
    }

    // Use this only for files with no verified length. File.Delete also succeeds for absent names.
    internal long? StartFile(IFileSystem fs, string path)
    {
        if (log is null)
            return null;
        try
        {
            var file = fs.FileInfo.New(path);
            if (!file.Exists)
                return null;
            Start();
            return file.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TotalsKnown = false;
            return null;
        }
    }

    internal void Removed(long? length, int count = 1)
    {
        if (log is null || length is null)
            return;
        Interlocked.Add(ref _files, count);
        Interlocked.Add(ref _bytes, length.Value);
    }

    public void Dispose()
    {
        if (log is null || (!_started && Complete && _files == 0 && TotalsKnown))
            return;
        string totals = TotalsKnown
            ? $"removedFiles={_files} removedBytes={_bytes}"
            : "removedFiles=unknown removedBytes=unknown";
        Write($"Cleanup operation={operation} root=\"{root}\" {totals} complete={Complete}");
    }

    private void Write(string message)
    {
        try { log?.Invoke(message); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            // Diagnostics must not interrupt cleanup or replace the preparation error.
        }
    }
}
