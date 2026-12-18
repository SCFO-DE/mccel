using Microsoft.Extensions.Logging;

namespace RawAccel.Terminal;

/// <summary>
/// Plain text log at logs\terminal.log in the settings folder (Information and
/// up), so a failed Apply can be read afterwards. Starts over past 1 MB.
/// </summary>
public sealed class FileLogProvider : ILoggerProvider
{
    private readonly object gate = new();
    private readonly string path;

    public FileLogProvider(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "terminal.log");
        try { if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path); } catch (IOException) { }
    }

    public ILogger CreateLogger(string category) => new FileLogger(this, category.Split('.').Last());

    public void Dispose() { }

    private void Write(string line)
    {
        lock (gate)
        {
            try { File.AppendAllText(path, line + Environment.NewLine); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FileLogger(FileLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (!IsEnabled(level)) return;
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level.ToString().ToUpperInvariant(),-11} {category}: {format(state, error)}";
            if (error != null) line += Environment.NewLine + "    " + error.GetType().Name + ": " + error.Message;
            owner.Write(line);
        }
    }
}
