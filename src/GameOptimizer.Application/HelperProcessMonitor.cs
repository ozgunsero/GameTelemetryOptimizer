using System.Collections.Concurrent;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Application;

/// <summary>
/// Oyun süresince, profilde kullanıcının onayladığı yardımcı süreçleri (CrashReportClient.exe vb.) izler ve
/// politikayı uygular. Yalnızca oyunun kurulum klasörü ALTINDAKİ süreçler ele alınır (aynı adlı başka
/// uygulamalara — ör. tarayıcının crashpad_handler.exe'sine — dokunulmaz).
/// </summary>
public sealed class HelperProcessMonitor(IProcessTweaker processes, IAppLogger log) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loops = new();

    public void Start(Guid sessionId, GameProfile profile, TimeSpan interval)
    {
        if (profile.HelperProcessNames.Count == 0) return;
        var root = profile.ResolveInstallRoot();
        if (root is null) return;

        var cts = new CancellationTokenSource();
        if (!_loops.TryAdd(sessionId, cts)) { cts.Dispose(); return; }

        var handled = new HashSet<int>();
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                do
                {
                    foreach (var name in profile.HelperProcessNames)
                    {
                        foreach (var p in processes.FindProcesses(name))
                        {
                            if (handled.Contains(p.ProcessId)) continue;
                            if (!IsUnder(p.ImagePath, root))
                            {
                                handled.Add(p.ProcessId);
                                log.Info($"{p.Name} (PID {p.ProcessId}) oyun klasörü dışında, atlandı: {p.ImagePath ?? "?"}");
                                continue;
                            }
                            handled.Add(p.ProcessId);
                            var r = await processes.ApplyHelperPolicyAsync(sessionId, p, profile.HelperPolicy, cts.Token).ConfigureAwait(false);
                            log.Info($"Yardımcı süreç: {r}");
                        }
                    }
                }
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // oturum bitti
            }
            catch (Exception ex)
            {
                log.Error("Yardımcı süreç izleyicisi durdu.", ex);
            }
        });
    }

    public void Stop(Guid sessionId)
    {
        if (_loops.TryRemove(sessionId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var id in _loops.Keys.ToList()) Stop(id);
    }

    private static bool IsUnder(string? path, string root)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var normalizedRoot = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        return Path.GetFullPath(path).StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
