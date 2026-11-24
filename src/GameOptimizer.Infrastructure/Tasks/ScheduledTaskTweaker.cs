using System.Text.RegularExpressions;
using System.Xml.Linq;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Tasks;

/// <summary>
/// Zamanlanmış görevleri resmi schtasks.exe aracıyla devre dışı bırakır / etkinleştirir.
/// Görev durumu, dil bağımsız olması için /XML çıktısından okunur (yerelleştirilmiş "Hazır/Ready" metni ayrıştırılmaz).
/// </summary>
public sealed partial class ScheduledTaskTweaker(IStateBackupManager backup, ICommandRunner cmd, IAppLogger log)
    : IScheduledTaskTweaker, IStateRestorer
{
    public bool CanRestore(BackupKind kind) => kind == BackupKind.ScheduledTask;

    public async Task<TweakResult> DisableAsync(Guid sessionId, string taskPath, CancellationToken ct)
    {
        var enabled = await QueryEnabledAsync(taskPath, ct).ConfigureAwait(false);
        if (enabled is null) return TweakResult.Skipped(taskPath, "Görev bu sistemde yok");
        if (enabled == false) return TweakResult.Skipped(taskPath, "Zaten devre dışı");

        var entry = await backup.RecordAsync(sessionId, BackupKind.ScheduledTask, taskPath,
            new Dictionary<string, string> { ["enabled"] = "True" }, ct: ct).ConfigureAwait(false);
        if (entry is null) return TweakResult.AlreadyManaged(taskPath);

        var r = await cmd.RunAsync("schtasks.exe", ["/Change", "/TN", taskPath, "/DISABLE"], ct: ct).ConfigureAwait(false);
        if (!r.Succeeded)
        {
            // Bazı görevler SYSTEM sahipliğindedir ve yönetici için bile "Erişim engellendi" verebilir.
            await backup.MarkFailedAsync(entry.Id, $"schtasks kod {r.ExitCode}", ct).ConfigureAwait(false);
            log.Warn($"Görev devre dışı bırakılamadı (SYSTEM sahipliğinde olabilir): {taskPath}");
            return TweakResult.Failed(taskPath, $"Devre dışı bırakılamadı (kod {r.ExitCode})");
        }

        await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
        return TweakResult.Applied(taskPath, "Devre dışı bırakıldı");
    }

    public async Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        if (!bool.TryParse(entry.Get("enabled"), out var wasEnabled) || !wasEnabled) return;
        var current = await QueryEnabledAsync(entry.Target, ct).ConfigureAwait(false);
        if (current is null or true) return; // görev yok ya da zaten etkin

        var r = await cmd.RunAsync("schtasks.exe", ["/Change", "/TN", entry.Target, "/ENABLE"], ct: ct).ConfigureAwait(false);
        if (!r.Succeeded) throw new InvalidOperationException($"schtasks /ENABLE başarısız (kod {r.ExitCode}).");
    }

    /// <returns>null: görev yok; true/false: Settings/Enabled değeri.</returns>
    private async Task<bool?> QueryEnabledAsync(string taskPath, CancellationToken ct)
    {
        var r = await cmd.RunAsync("schtasks.exe", ["/Query", "/TN", taskPath, "/XML"], ct: ct).ConfigureAwait(false);
        if (!r.Succeeded) return null;
        return ParseSettingsEnabled(r.StdOut);
    }

    internal static bool ParseSettingsEnabled(string xml)
    {
        var text = xml.Replace("\0", "").Trim();
        var start = text.IndexOf("<Task", StringComparison.Ordinal);
        if (start > 0) text = text[start..];

        try
        {
            var doc = XDocument.Parse(text);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var enabled = doc.Root?.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value;
            return enabled is null || !enabled.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Xml.XmlException)
        {
            // Yedek yol: <Settings> bloğu içindeki doğrudan <Enabled> öğesi (tetikleyicilerdeki Enabled'ları atla).
            var settings = SettingsBlockRegex().Match(text);
            if (!settings.Success) return true;
            var m = EnabledRegex().Match(settings.Value);
            return !m.Success || !m.Groups[1].Value.Equals("false", StringComparison.OrdinalIgnoreCase);
        }
    }

    [GeneratedRegex("<Settings>.*?</Settings>", RegexOptions.Singleline)]
    private static partial Regex SettingsBlockRegex();

    [GeneratedRegex(@"<Enabled>\s*(\w+)\s*</Enabled>")]
    private static partial Regex EnabledRegex();
}
