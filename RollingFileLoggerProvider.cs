using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

sealed class RollingFileLoggerProvider(string filePath) : ILoggerProvider
{
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const int BackupCount = 3;
    private readonly object _gate = new();
    private bool _disposed;

    public ILogger CreateLogger(string categoryName) => new RollingFileLogger(this, categoryName);

    internal void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] [{category}] {message}";
        if (eventId.Id != 0) line += $" (EventId: {eventId.Id})";
        if (exception is not null) line += $" | {exception.GetType().Name}: {exception.Message} | {exception.StackTrace}";
        line = line.Replace('\r', ' ').Replace('\n', ' ');
        if (line.Length > 32_000) line = line[..32_000] + " …[truncated]";
        var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);

        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                if (File.Exists(filePath) && new FileInfo(filePath).Length + bytes.LongLength > MaxFileBytes)
                    Rotate();

                using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Bot log write failed: {ex.Message}");
            }
        }
    }

    private void Rotate()
    {
        var oldest = $"{filePath}.{BackupCount}";
        if (File.Exists(oldest)) File.Delete(oldest);

        for (var index = BackupCount - 1; index >= 1; index--)
        {
            var source = $"{filePath}.{index}";
            if (File.Exists(source)) File.Move(source, $"{filePath}.{index + 1}", true);
        }

        if (File.Exists(filePath)) File.Move(filePath, $"{filePath}.1", true);
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }

    private sealed class RollingFileLogger(RollingFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Write(category, logLevel, eventId, formatter(state, exception), exception);
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
