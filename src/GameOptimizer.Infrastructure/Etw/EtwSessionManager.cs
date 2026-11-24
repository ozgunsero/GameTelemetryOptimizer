using System.ServiceProcess;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Etw;

/// <summary>
/// Kullanıcı onaylı ETW tanılama oturumlarını resmi logman.exe aracıyla durdurur.
///
/// Geri alma sınırı (dürüst not): Çalışan bir ETW oturumunu orijinal sağlayıcı yapılandırmasıyla genel olarak
/// yeniden oluşturmak mümkün değildir. Bu yüzden:
///  - Sahibi bilinen oturumlar (ör. Diagtrack-Listener → DiagTrack) sahibi servis yeniden başlatılarak geri getirilir,
///  - AutoLogger oturumları bir sonraki Windows açılışında otomatik olarak yeniden oluşturulur.
/// </summary>
public sealed class EtwSessionManager(IStateBackupManager backup, IAntiCheatGuard guard, ICommandRunner cmd, IAppLogger log)
    : IEtwSessionManager, IStateRestorer
{
    public bool CanRestore(BackupKind kind) => kind == BackupKind.EtwSession;

    public async Task<TweakResult> StopSessionAsync(Guid sessionId, string sessionName, CancellationToken ct)
    {
        if (guard.IsProtectedEtwSession(sessionName))
            return TweakResult.Blocked(sessionName, "Korumalı ETW oturumu (güvenlik / olay günlüğü / anti-cheat)");

        var query = await cmd.RunAsync("logman.exe", ["query", sessionName, "-ets"], ct: ct).ConfigureAwait(false);
        if (!query.Succeeded) return TweakResult.Skipped(sessionName, "Oturum çalışmıyor");

        var owner = KnownTargets.FindEtwOwnerService(sessionName) ?? "";
        var entry = await backup.RecordAsync(sessionId, BackupKind.EtwSession, sessionName,
            new Dictionary<string, string> { ["ownerService"] = owner, ["wasRunning"] = "True" }, ct: ct).ConfigureAwait(false);
        if (entry is null) return TweakResult.AlreadyManaged(sessionName);

        var stop = await cmd.RunAsync("logman.exe", ["stop", sessionName, "-ets"], ct: ct).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            await backup.MarkFailedAsync(entry.Id, $"logman kod {stop.ExitCode}", ct).ConfigureAwait(false);
            return TweakResult.Failed(sessionName, $"Durdurulamadı (kod {stop.ExitCode})");
        }

        await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
        return TweakResult.Applied(sessionName,
            string.IsNullOrEmpty(owner) ? "Durduruldu (Windows yeniden başlatıldığında geri gelir)" : $"Durduruldu (sahibi: {owner})");
    }

    public async Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        var query = await cmd.RunAsync("logman.exe", ["query", entry.Target, "-ets"], ct: ct).ConfigureAwait(false);
        if (query.Succeeded) return; // zaten çalışıyor

        var owner = entry.Get("ownerService");
        if (string.IsNullOrEmpty(owner))
        {
            log.Warn($"ETW oturumu '{entry.Target}' bir sonraki Windows açılışında AutoLogger ile yeniden oluşturulacak.");
            return;
        }

        using var sc = new ServiceController(owner);
        try
        {
            sc.Refresh();
            // Servis çalışıyorsa yeniden başlat (dinleyiciyi yeniden oluşturur). Durmuşsa, servis geri yükleyicisi
            // (LIFO sırasıyla bu kayıttan SONRA çalışır) servisi başlattığında oturum da geri gelir.
            if (sc.Status == ServiceControllerStatus.Running && sc.CanStop)
            {
                sc.Stop();
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)), ct).ConfigureAwait(false);
                sc.Start();
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)), ct).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex)
        {
            log.Warn($"ETW sahibi servis '{owner}' yeniden başlatılamadı.", ex);
        }
    }
}
