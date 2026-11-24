using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Network;

/// <summary>hosts ve Firewall engelleyicileri için ön yüz + "anında geri al" acil durum işlemi.</summary>
public sealed class NetworkBlocker(HostsFileBlocker hosts, FirewallBlocker firewall, IStateBackupManager backup, IAppLogger log)
    : INetworkBlocker
{
    public async Task<IReadOnlyList<TweakResult>> BlockAsync(Guid sessionId, IReadOnlyList<string> domains, NetworkBlockMethod method,
        CancellationToken ct)
    {
        var results = new List<TweakResult>();
        if (domains.Count == 0)
        {
            results.Add(TweakResult.Skipped("ağ", "Ayarlarda onaylı alan adı yok"));
            return results;
        }

        if (method is NetworkBlockMethod.Firewall or NetworkBlockMethod.Both)
            results.AddRange(await firewall.BlockAsync(sessionId, domains, ct).ConfigureAwait(false)); // DNS, hosts'tan önce çözülmeli

        if (method is NetworkBlockMethod.HostsFile or NetworkBlockMethod.Both)
            results.Add(await hosts.BlockAsync(sessionId, domains, ct).ConfigureAwait(false));

        return results;
    }

    public async Task<RestoreReport> EmergencyUnblockAllAsync(CancellationToken ct)
    {
        log.Warn("ACİL AĞ GERİ ALMA başlatıldı.");

        // 1) Yedek kayıtları üzerinden normal geri alma (durumlar "Restored" olarak işaretlenir).
        var report = await backup.RestoreAllAsync(e => e.Kind is BackupKind.HostsFile or BackupKind.FirewallRule, ct)
            .ConfigureAwait(false);

        // 2) Kayıt dışı kalmış her şeyi temizle (ör. uygulama yarıda çökmüşse).
        var knownRules = backup.GetSessions().SelectMany(s => s.Entries)
            .Where(e => e.Kind == BackupKind.FirewallRule).Select(e => e.Target);
        var rules = await firewall.RemoveAllAsync(knownRules, ct).ConfigureAwait(false);
        var lines = await hosts.RemoveAllAsync(ct).ConfigureAwait(false);

        if (rules + lines > 0) report.Messages.Add($"Ek temizlik: {rules} firewall kuralı, {lines} hosts satırı kaldırıldı.");
        return report;
    }
}
