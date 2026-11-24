using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Tests;

internal sealed class NullLogger : IAppLogger
{
    public List<LogEntry> Entries { get; } = [];
    public event EventHandler<LogEntry>? Logged;

    public void Log(AppLogLevel level, string message, Exception? exception = null)
    {
        var e = new LogEntry(DateTimeOffset.Now, level, message);
        Entries.Add(e);
        Logged?.Invoke(this, e);
    }
}

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gto-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Path, recursive: true);
        }
        catch
        {
            // test temizliği en iyi çaba
        }
    }
}

/// <summary>Geri alma sırasını kaydeden sahte geri yükleyici.</summary>
internal sealed class RecordingRestorer(BackupKind kind) : IStateRestorer
{
    public List<string> Restored { get; } = [];
    public bool CanRestore(BackupKind k) => k == kind;

    public Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        Restored.Add(entry.Target);
        return Task.CompletedTask;
    }
}
