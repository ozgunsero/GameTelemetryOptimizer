using System.Text;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Network;

/// <summary>
/// hosts dosyasına oturum etiketli satırlar ekler: "0.0.0.0 alan.adi # GTO:&lt;oturum&gt;".
/// Geri alma tüm dosyanın üzerine yazmaz; yalnızca o oturumun etiketli satırlarını siler
/// (arada başka bir aracın yaptığı değişiklikler korunur). Dosyanın tam kopyası yine de yedeklenir.
/// </summary>
public sealed class HostsFileBlocker(IStateBackupManager backup, IAntiCheatGuard guard, ICommandRunner cmd, IAppLogger log)
    : IStateRestorer
{
    internal const string Tag = "# GTO:";
    public static string HostsPath => Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

    public bool CanRestore(BackupKind kind) => kind == BackupKind.HostsFile;

    public async Task<TweakResult> BlockAsync(Guid sessionId, IReadOnlyList<string> domains, CancellationToken ct)
    {
        var path = HostsPath;
        var content = File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : "";
        var existing = ParseActiveHostnames(content);

        var toAdd = domains
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(d => !guard.IsProtectedDomain(d))
            .Where(d => !existing.Contains(d))
            .Distinct()
            .ToList();

        if (toAdd.Count == 0) return TweakResult.Skipped("hosts", "Eklenecek yeni alan adı yok");

        var sessionTag = sessionId.ToString("N");
        var entry = await backup.BackupFileAsync(sessionId, BackupKind.HostsFile, path,
            new Dictionary<string, string> { ["tag"] = sessionTag, ["domains"] = string.Join(',', toAdd) },
            key: $"hosts#{sessionTag}", ct: ct).ConfigureAwait(false);
        if (entry is null) return TweakResult.AlreadyManaged("hosts");

        try
        {
            var newLine = content.Contains("\r\n") ? "\r\n" : "\n";
            var sb = new StringBuilder(content);
            if (content.Length > 0 && !content.EndsWith('\n')) sb.Append(newLine);
            foreach (var d in toAdd)
            {
                sb.Append($"0.0.0.0 {d} {Tag}{sessionTag}").Append(newLine);
                sb.Append($":: {d} {Tag}{sessionTag}").Append(newLine);
            }

            await WriteHostsAsync(sb.ToString(), ct).ConfigureAwait(false);
            await FlushDnsAsync(ct).ConfigureAwait(false);
            await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
            return TweakResult.Applied("hosts", $"{toAdd.Count} alan adı engellendi: {string.Join(", ", toAdd)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await backup.MarkFailedAsync(entry.Id, ex.Message, ct).ConfigureAwait(false);
            return TweakResult.Failed("hosts", ex.Message);
        }
    }

    public async Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        var tag = entry.Get("tag");
        if (string.IsNullOrEmpty(tag)) throw new InvalidDataException("hosts yedeğinde oturum etiketi yok.");
        await RemoveTaggedLinesAsync($"{Tag}{tag}", ct).ConfigureAwait(false);
    }

    /// <summary>Acil durum: uygulamanın eklediği TÜM satırları kaldırır.</summary>
    public Task<int> RemoveAllAsync(CancellationToken ct) => RemoveTaggedLinesAsync(Tag, ct);

    private async Task<int> RemoveTaggedLinesAsync(string marker, CancellationToken ct)
    {
        var path = HostsPath;
        if (!File.Exists(path)) return 0;

        var content = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        var newLine = content.Contains("\r\n") ? "\r\n" : "\n";
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var kept = lines.Where(l => !l.Contains(marker, StringComparison.Ordinal)).ToList();
        var removed = lines.Length - kept.Count;
        if (removed == 0) return 0;

        await WriteHostsAsync(string.Join(newLine, kept), ct).ConfigureAwait(false);
        await FlushDnsAsync(ct).ConfigureAwait(false);
        log.Info($"hosts: {removed} satır kaldırıldı.");
        return removed;
    }

    private static async Task WriteHostsAsync(string content, CancellationToken ct)
    {
        // hosts özel ACL'lere sahip olabilir; rename yerine yerinde yazılır (yedek zaten alınmış durumda).
        var path = HostsPath;
        var attrs = File.Exists(path) ? File.GetAttributes(path) : FileAttributes.Normal;
        if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        try
        {
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
        }
        finally
        {
            if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attrs);
        }
    }

    private Task FlushDnsAsync(CancellationToken ct) => cmd.RunAsync("ipconfig.exe", ["/flushdns"], ct: ct);

    private static HashSet<string> ParseActiveHostnames(string content)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var host in parts.Skip(1)) set.Add(host);
        }
        return set;
    }
}
