using System.Net;
using System.Net.Sockets;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Network;

/// <summary>
/// Windows Defender Firewall'a, alan adının çözümlenen IP'leri için giden (outbound) engelleme kuralı ekler (netsh).
/// Not: Firewall alan adı değil IP bazlı çalışır; CDN arkasındaki alan adlarında IP'ler başka servislerle
/// paylaşılabilir. Bu yüzden varsayılan yöntem hosts'tur ve bu yöntem ayrıca uyarı ile sunulur.
/// </summary>
public sealed class FirewallBlocker(IStateBackupManager backup, IAntiCheatGuard guard, ICommandRunner cmd, IAppLogger log)
    : IStateRestorer
{
    internal const string RulePrefix = "GTO_Block_";

    public bool CanRestore(BackupKind kind) => kind == BackupKind.FirewallRule;

    public async Task<IReadOnlyList<TweakResult>> BlockAsync(Guid sessionId, IReadOnlyList<string> domains, CancellationToken ct)
    {
        var results = new List<TweakResult>();
        foreach (var domain in domains.Select(d => d.Trim().TrimEnd('.').ToLowerInvariant()).Distinct())
        {
            if (guard.IsProtectedDomain(domain))
            {
                results.Add(TweakResult.Blocked(domain, "Korumalı veya geçersiz alan adı"));
                continue;
            }

            IPAddress[] addresses;
            try
            {
                addresses = (await Dns.GetHostAddressesAsync(domain, ct).ConfigureAwait(false))
                    .Where(a => !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any) &&
                                !a.Equals(IPAddress.None))
                    .Distinct()
                    .ToArray();
            }
            catch (SocketException ex)
            {
                results.Add(TweakResult.Skipped(domain, $"DNS çözümlenemedi: {ex.SocketErrorCode}"));
                continue;
            }

            if (addresses.Length == 0)
            {
                results.Add(TweakResult.Skipped(domain, "Çözümlenen genel IP yok (hosts ile zaten engelli olabilir)"));
                continue;
            }

            var ruleName = $"{RulePrefix}{domain}_{sessionId:N}";
            var ips = string.Join(',', addresses.Select(a => a.ToString()));
            var entry = await backup.RecordAsync(sessionId, BackupKind.FirewallRule, ruleName,
                new Dictionary<string, string> { ["domain"] = domain, ["ips"] = ips, ["existedBefore"] = "False" },
                ct: ct).ConfigureAwait(false);
            if (entry is null)
            {
                results.Add(TweakResult.AlreadyManaged(ruleName));
                continue;
            }

            var r = await cmd.RunAsync("netsh.exe",
            [
                "advfirewall", "firewall", "add", "rule",
                $"name={ruleName}", "dir=out", "action=block", $"remoteip={ips}", "enable=yes", "profile=any",
            ], ct: ct).ConfigureAwait(false);

            if (r.Succeeded)
            {
                await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
                results.Add(TweakResult.Applied(domain, $"Firewall kuralı: {ruleName} ({addresses.Length} IP)"));
            }
            else
            {
                await backup.MarkFailedAsync(entry.Id, $"netsh kod {r.ExitCode}", ct).ConfigureAwait(false);
                results.Add(TweakResult.Failed(domain, $"netsh kod {r.ExitCode}"));
            }
        }
        return results;
    }

    public async Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        if (!entry.Target.StartsWith(RulePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Yalnızca bu uygulamanın oluşturduğu kurallar silinebilir.");
        await DeleteRuleIfExistsAsync(entry.Target, ct).ConfigureAwait(false);
    }

    /// <summary>Acil durum: "GTO_Block_" önekli tüm kuralları siler (yedek kaydı olmasa bile).</summary>
    public async Task<int> RemoveAllAsync(IEnumerable<string> knownRuleNames, CancellationToken ct)
    {
        var names = new HashSet<string>(knownRuleNames, StringComparer.OrdinalIgnoreCase);
        foreach (var n in EnumerateOwnRulesViaCom()) names.Add(n);

        var removed = 0;
        foreach (var name in names.Where(n => n.StartsWith(RulePrefix, StringComparison.Ordinal)))
        {
            if (await DeleteRuleIfExistsAsync(name, ct).ConfigureAwait(false)) removed++;
        }
        return removed;
    }

    private async Task<bool> DeleteRuleIfExistsAsync(string ruleName, CancellationToken ct)
    {
        // "show rule" kural yoksa sıfır dışı kod döner; yerelleştirilmiş metin ayrıştırılmaz.
        var show = await cmd.RunAsync("netsh.exe", ["advfirewall", "firewall", "show", "rule", $"name={ruleName}"], ct: ct)
            .ConfigureAwait(false);
        if (!show.Succeeded) return false;

        var del = await cmd.RunAsync("netsh.exe", ["advfirewall", "firewall", "delete", "rule", $"name={ruleName}"], ct: ct)
            .ConfigureAwait(false);
        if (!del.Succeeded) throw new InvalidOperationException($"Firewall kuralı silinemedi: {ruleName} (kod {del.ExitCode})");
        log.Info($"Firewall kuralı silindi: {ruleName}");
        return true;
    }

    /// <summary>HNetCfg.FwPolicy2 COM arabirimi (resmi Windows Firewall API) ile kendi kurallarımızı listeler.</summary>
    private IEnumerable<string> EnumerateOwnRulesViaCom()
    {
        var names = new List<string>();
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type is null) return names;
            dynamic policy = Activator.CreateInstance(type)!;
            foreach (dynamic rule in policy.Rules)
            {
                string name = rule.Name;
                if (name.StartsWith(RulePrefix, StringComparison.Ordinal)) names.Add(name);
            }
        }
        catch (Exception ex)
        {
            log.Warn("Firewall kuralları COM ile listelenemedi; yalnızca yedek kayıtlarındaki kurallar silinecek.", ex);
        }
        return names;
    }
}
