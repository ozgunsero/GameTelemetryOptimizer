using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Infrastructure.Logging;

/// <summary>Günlük dosyası + UI için olay yayan basit logger (logs/yyyy-MM-dd.log).</summary>
public sealed class FileAppLogger(AppPaths paths) : IAppLogger
{
    private readonly Lock _sync = new();

    public event EventHandler<LogEntry>? Logged;

    public void Log(AppLogLevel level, string message, Exception? exception = null)
    {
        var text = exception is null ? message : $"{message} — {exception.GetType().Name}: {exception.Message}";
        var entry = new LogEntry(DateTimeOffset.Now, level, text);
        try
        {
            lock (_sync)
            {
                var file = Path.Combine(paths.LogsDirectory, $"{DateTime.Now:yyyy-MM-dd}.log");
                File.AppendAllText(file, entry + (exception is null ? "" : Environment.NewLine + exception) + Environment.NewLine);
            }
        }
        catch
        {
            // Günlük yazılamaması uygulamayı durdurmamalı.
        }
        Logged?.Invoke(this, entry);
    }
}
