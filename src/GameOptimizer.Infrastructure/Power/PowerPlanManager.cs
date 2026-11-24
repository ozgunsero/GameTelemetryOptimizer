using System.Text.RegularExpressions;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Power;

/// <summary>
/// powercfg ile oyun süresince Yüksek Performans planına geçer; çıkışta orijinal plana döner.
/// Modern Standby cihazlarda Yüksek Performans gizli olabilir: bu durumda plan kopyalanır ve geri almada silinir.
/// </summary>
public sealed partial class PowerPlanManager(IStateBackupManager backup, ICommandRunner cmd, IAppLogger log)
    : IPowerPlanManager, IStateRestorer
{
    public const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string UltimatePerformance = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    public bool CanRestore(BackupKind kind) => kind == BackupKind.PowerPlan;

    public async Task<TweakResult> SwitchToHighPerformanceAsync(Guid sessionId, CancellationToken ct)
    {
        var active = await GetActiveSchemeAsync(ct).ConfigureAwait(false);
        if (active is null) return TweakResult.Failed("Güç planı", "Etkin plan okunamadı");

        var schemes = await ListSchemesAsync(ct).ConfigureAwait(false);
        if (active.Equals(HighPerformance, StringComparison.OrdinalIgnoreCase) ||
            active.Equals(UltimatePerformance, StringComparison.OrdinalIgnoreCase))
            return TweakResult.Skipped("Güç planı", "Zaten yüksek performans planında");

        var entry = await backup.RecordAsync(sessionId, BackupKind.PowerPlan, "ActivePowerScheme",
            new Dictionary<string, string> { ["originalScheme"] = active }, ct: ct).ConfigureAwait(false);
        if (entry is null) return TweakResult.AlreadyManaged("Güç planı");

        string? created = null;
        try
        {
            string target;
            if (schemes.Contains(HighPerformance)) target = HighPerformance;
            else if (schemes.Contains(UltimatePerformance)) target = UltimatePerformance;
            else
            {
                var dup = await cmd.RunAsync("powercfg.exe", ["/duplicatescheme", HighPerformance], ct: ct).ConfigureAwait(false);
                created = dup.Succeeded ? GuidRegex().Match(dup.StdOut).Value : null;
                if (string.IsNullOrEmpty(created)) throw new InvalidOperationException("Yüksek Performans planı bu sistemde kullanılamıyor.");
                target = created;
            }

            var set = await cmd.RunAsync("powercfg.exe", ["/setactive", target], ct: ct).ConfigureAwait(false);
            if (!set.Succeeded) throw new InvalidOperationException($"powercfg /setactive kod {set.ExitCode}");

            await backup.MarkAppliedAsync(entry.Id, new Dictionary<string, string>
            {
                ["activatedScheme"] = target,
                ["createdScheme"] = created ?? "",
            }, ct).ConfigureAwait(false);
            return TweakResult.Applied("Güç planı", $"{active} → {target}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await backup.MarkFailedAsync(entry.Id, ex.Message, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(created))
                await cmd.RunAsync("powercfg.exe", ["/delete", created], ct: CancellationToken.None).ConfigureAwait(false);
            return TweakResult.Failed("Güç planı", ex.Message);
        }
    }

    public async Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        var original = entry.Get("originalScheme");
        if (string.IsNullOrEmpty(original)) return;

        var set = await cmd.RunAsync("powercfg.exe", ["/setactive", original], ct: ct).ConfigureAwait(false);
        if (!set.Succeeded) throw new InvalidOperationException($"Orijinal güç planı etkinleştirilemedi (kod {set.ExitCode}).");

        var created = entry.GetApplied("createdScheme");
        if (!string.IsNullOrEmpty(created))
        {
            var del = await cmd.RunAsync("powercfg.exe", ["/delete", created], ct: ct).ConfigureAwait(false);
            if (!del.Succeeded) log.Warn($"Geçici güç planı silinemedi: {created}");
        }
    }

    private async Task<string?> GetActiveSchemeAsync(CancellationToken ct)
    {
        var r = await cmd.RunAsync("powercfg.exe", ["/getactivescheme"], ct: ct).ConfigureAwait(false);
        var m = GuidRegex().Match(r.StdOut);
        return r.Succeeded && m.Success ? m.Value.ToLowerInvariant() : null;
    }

    private async Task<HashSet<string>> ListSchemesAsync(CancellationToken ct)
    {
        var r = await cmd.RunAsync("powercfg.exe", ["/list"], ct: ct).ConfigureAwait(false);
        return GuidRegex().Matches(r.StdOut).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();
}
