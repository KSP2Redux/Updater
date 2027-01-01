using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Ksp2Redux.Tools.Launcher.Services.Infrastructure;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3
}

public interface ILogService
{
    void Info(string message, [CallerFilePath] string source = "", [CallerMemberName] string member = "");
    void Warn(string message, [CallerFilePath] string source = "", [CallerMemberName] string member = "");
    void Error(string message, Exception? exception = null, [CallerFilePath] string source = "", [CallerMemberName] string member = "");
    void Debug(string message, [CallerFilePath] string source = "", [CallerMemberName] string member = "");
    string? CurrentLogFilePath { get; }

    /// <summary>
    /// Gets or sets the file threshold. The console follows it unless a separate threshold was supplied.
    /// </summary>
    LogLevel MinimumLevel { get; set; }
}

public sealed class LogService : ILogService, IDisposable
{
    private const int MaxLogFilesToKeep = 10;
    private const long DefaultMaxLogFileSizeBytes = 20 * 1024 * 1024;
    public const string LAUNCHER_LOG_PREFIX = "launcher-";
    public const string CLI_LOG_PREFIX = "cli-";
    private const string LogFileExtension = ".log";

    private readonly IFileSystem _fileSystem;
    private readonly long _maxLogFileSizeBytes;
    private readonly string _logFilePrefix;
    private readonly object _writeLock = new();
    private StreamWriter? _writer;
    private bool _disposed;
    private bool _sizeCapReached;
    private readonly int _processId;
    private readonly LogLevel? _consoleMinimumLevel;

    public string? CurrentLogFilePath { get; private set; }
    public LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    public LogService(IFileSystem fileSystem, IEnvironmentProvider environmentProvider,
        long maxLogFileSizeBytes = DefaultMaxLogFileSizeBytes, string logFilePrefix = LAUNCHER_LOG_PREFIX,
        LogLevel? consoleMinimumLevel = null)
    {
        _fileSystem = fileSystem;
        _maxLogFileSizeBytes = maxLogFileSizeBytes;
        _logFilePrefix = logFilePrefix;
        _consoleMinimumLevel = consoleMinimumLevel;
        _processId = environmentProvider.ProcessId;
        try
        {
            var logsDir = LocalStoragePaths.GetLogsDirectory(fileSystem, environmentProvider);
            fileSystem.Directory.CreateDirectory(logsDir);
            RotateOldLogs(logsDir);

            var fileName = _logFilePrefix + DateTime.Now.ToString("yyyyMMdd-HHmmss") + LogFileExtension;
            CurrentLogFilePath = fileSystem.Path.Combine(logsDir, fileName);

            var stream = fileSystem.FileStream.New(CurrentLogFilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };

            WriteHeader();
        }
        catch (Exception ex)
        {
            _writer = null;
            CurrentLogFilePath = null;
            Console.WriteLine($"[LogService] Failed to open log file, falling back to console only: {ex.Message}");
        }
    }

    private void WriteHeader()
    {
        string version = ExecutingAssemblyService.DisplayVersion(new ExecutingAssemblyService());
        var header = new StringBuilder();
        header.AppendLine("===== Ksp2Redux Launcher Log =====");
        header.AppendLine($"Started: {DateTime.Now:O}");
        header.AppendLine($"Version: {version}");
        header.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        header.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}");
        header.AppendLine($"Process: {_processId}");
        header.AppendLine("==================================");
        lock (_writeLock)
        {
            _writer?.Write(header.ToString());
        }
        if ((_consoleMinimumLevel ?? MinimumLevel) <= LogLevel.Info)
            Console.Write(header.ToString());
    }

    private void RotateOldLogs(string logsDir)
    {
        try
        {
            var existing = _fileSystem.Directory
                .EnumerateFiles(logsDir, $"{_logFilePrefix}*{LogFileExtension}")
                .Select(p => new { Path = p, Info = _fileSystem.FileInfo.New(p) })
                .OrderByDescending(f => f.Info.LastWriteTimeUtc)
                .Skip(MaxLogFilesToKeep - 1)
                .ToList();

            foreach (var stale in existing)
            {
                try { _fileSystem.File.Delete(stale.Path); }
                catch { }
            }
        }
        catch { }
    }

    public void Info(string message, [CallerFilePath] string source = "", [CallerMemberName] string member = "")
        => Write(LogLevel.Info, "INFO", message, null, source, member);

    public void Warn(string message, [CallerFilePath] string source = "", [CallerMemberName] string member = "")
        => Write(LogLevel.Warn, "WARN", message, null, source, member);

    public void Error(string message, Exception? exception = null, [CallerFilePath] string source = "", [CallerMemberName] string member = "")
        => Write(LogLevel.Error, "ERROR", message, exception, source, member);

    public void Debug(string message, [CallerFilePath] string source = "", [CallerMemberName] string member = "")
        => Write(LogLevel.Debug, "DEBUG", message, null, source, member);

    private void Write(LogLevel level, string levelName, string message, Exception? exception, string source, string member)
    {
        bool writeFile = level >= MinimumLevel;
        bool writeConsole = level >= (_consoleMinimumLevel ?? MinimumLevel);
        if (_disposed || (!writeFile && !writeConsole))
            return;

        var sourceName = string.IsNullOrEmpty(source)
            ? ""
            : _fileSystem.Path.GetFileNameWithoutExtension(source);

        // Tag every line with the process id so a fragment pasted out of a bug report can still be
        // matched back to which run (and which header, further up the file) it came from.
        var prefix = string.IsNullOrEmpty(sourceName)
            ? $"[{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}] [pid={_processId}] [{levelName}]"
            : $"[{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}] [pid={_processId}] [{levelName}] [{sourceName}.{member}]";

        var line = $"{prefix} {message}";
        if (writeFile)
            WriteToFile(line, exception);
        if (!writeConsole)
            return;
        Console.WriteLine(line);
        if (exception != null)
            Console.WriteLine(exception.ToString());
    }

    private void WriteToFile(string line, Exception? exception)
    {
        lock (_writeLock)
        {
            try
            {
                if (!_sizeCapReached && CurrentLogFilePath is not null &&
                    _fileSystem.FileInfo.New(CurrentLogFilePath).Length >= _maxLogFileSizeBytes)
                {
                    _sizeCapReached = true;
                    _writer?.WriteLine($"[{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}] [pid={_processId}] [WARN] Log file reached {_maxLogFileSizeBytes} bytes, no further lines will be written to disk this session.");
                }
                if (!_sizeCapReached)
                {
                    _writer?.WriteLine(line);
                    if (exception != null) _writer?.WriteLine(exception.ToString());
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_writeLock)
        {
            try { _writer?.Flush(); } catch { }
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }

    private const long MaxBootstrapLogSizeBytes = 1 * 1024 * 1024;

#pragma warning disable RS0030
    public static string BootstrapLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LocalStoragePaths.ReduxFolder, LocalStoragePaths.LogsSubfolder, "bootstrap.log");
#pragma warning restore RS0030

    /// <summary>
    /// Best-effort log used before the DI container is available (Program.cs update-stage error handling).
    /// Appends to a bootstrap log file shared across every launch, so entries are tagged with the process id
    /// to tell separate sessions apart, and the file is reset once it grows past a small cap.
    /// </summary>
    public static void WriteEarly(string message)
    {
#pragma warning disable RS0030
        try
        {
            var path = BootstrapLogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length >= MaxBootstrapLogSizeBytes)
            {
                File.Delete(path);
            }
            var line = $"[{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}] [EARLY] [pid={Environment.ProcessId}] {message}{Environment.NewLine}";
            File.AppendAllText(path, line);
            Console.WriteLine(line.TrimEnd());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LogService.WriteEarly] {message}");
            Console.WriteLine($"[LogService.WriteEarly] write failed: {ex.Message}");
        }
#pragma warning restore RS0030
    }
}
