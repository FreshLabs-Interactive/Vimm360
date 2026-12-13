namespace VimmBridge;

/// <summary>Writes log lines to VimmBridgeData/vimmbridge.log as well as the console, so problems can be looked at afterwards.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly object _gate = new();
    private const long MaxBytes = 5 * 1024 * 1024;

    public FileLoggerProvider(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    public ILogger CreateLogger(string category) => new FileLogger(this, category);

    internal void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                    File.Move(_path, _path + ".old", overwrite: true);
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        private readonly string _short = category.Contains('.') ? category[(category.LastIndexOf('.') + 1)..] : category;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) =>
            level >= LogLevel.Information && !(category.StartsWith("Microsoft.") && level < LogLevel.Warning)
                                          && !category.StartsWith("System.Net.Http");

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            if (!IsEnabled(level)) return;
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level.ToString()[..4].ToUpperInvariant()} {_short}: {format(state, ex)}";
            if (ex != null) line += Environment.NewLine + "    " + ex.GetType().Name + ": " + ex.Message;
            owner.Write(line);
        }
    }
}
