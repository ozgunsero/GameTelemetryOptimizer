using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Infrastructure.Config;

/// <summary>
/// Oyunların YEREL yapılandırma dosyalarındaki (.ini / .cfg / .json) bilinen telemetri bayraklarını düzenler.
///
/// Akış: BuildPlan (salt-okunur önizleme) → kullanıcı onayı → ApplyAsync:
///   1. StateBackupManager ile dosyanın SHA-256 doğrulamalı birebir yedeği alınır (write-ahead),
///   2. Dosya kodlaması/satır sonları korunarak değiştirilir ve atomik olarak yazılır,
///   3. Herhangi bir hatada dosya anında yedekten geri yüklenir.
/// İkili dosyalara (.exe/.dll/.pak…) ve anti-cheat klasörlerine <see cref="IAntiCheatGuard"/> nedeniyle asla dokunulmaz.
/// </summary>
public sealed class ConfigTelemetryPatcher(
    IStateBackupManager backup,
    IAntiCheatGuard guard,
    ITelemetryRuleRepository rules,
    IAppLogger log) : IConfigTelemetryPatcher, IStateRestorer
{
    private static readonly EnumerationOptions SearchOptions = new()
    {
        RecurseSubdirectories = true,
        MaxRecursionDepth = 6,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Offline,
    };

    public bool CanRestore(BackupKind kind) => kind == BackupKind.ConfigFile;

    public ConfigPatchPlan BuildPlan(string configDirectory, IEnumerable<string> ruleSetIds)
    {
        var changes = new List<ConfigChange>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(configDirectory) || !Directory.Exists(configDirectory))
            return new ConfigPatchPlan(changes, ["Yapılandırma klasörü bulunamadı."]);

        var dirInfo = new DirectoryInfo(configDirectory);
        if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || guard.IsProtectedPath(dirInfo.FullName))
            return new ConfigPatchPlan(changes, ["Klasör korumalı konumda veya bir bağlantı (junction) — reddedildi."]);

        var ids = new HashSet<string>(ruleSetIds, StringComparer.OrdinalIgnoreCase);
        var activeRules = rules.GetAll()
            .Where(s => ids.Contains(s.Id))
            .SelectMany(s => s.Rules)
            .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.FileName) && !string.IsNullOrWhiteSpace(r.Key))
            .ToList();

        foreach (var fileGroup in activeRules.GroupBy(r => r.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var files = Directory.EnumerateFiles(dirInfo.FullName, fileGroup.Key, SearchOptions).ToList();
            if (files.Count == 0)
            {
                warnings.Add($"'{fileGroup.Key}' bulunamadı (oyun en az bir kez çalıştırılmış olmalı).");
                continue;
            }

            foreach (var file in files)
            {
                if (!guard.IsAllowedConfigFile(file, out var reason))
                {
                    warnings.Add($"{file}: {reason}");
                    continue;
                }

                try
                {
                    var content = TextFileContent.Read(file);
                    foreach (var formatGroup in fileGroup.GroupBy(r => (r.Format, r.Separator)))
                    {
                        var doc = ConfigDocumentFactory.Create(formatGroup.Key.Format, content.Text, content.NewLine, formatGroup.Key.Separator);
                        foreach (var rule in formatGroup)
                        {
                            var current = doc.GetValue(rule.Section, rule.Key);
                            if (ValuesEqual(current, rule.Value)) continue;
                            changes.Add(new ConfigChange(file, rule.Format, rule.Separator, rule.Section, rule.Key,
                                current, rule.Value, rule.Description));
                        }
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"{file} okunamadı: {ex.Message}");
                }
            }
        }

        return new ConfigPatchPlan(changes, warnings);
    }

    public async Task<IReadOnlyList<TweakResult>> ApplyAsync(Guid sessionId, ConfigPatchPlan plan, bool makeReadOnly, CancellationToken ct)
    {
        var results = new List<TweakResult>();

        foreach (var fileChanges in plan.Changes.GroupBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            var path = fileChanges.Key;
            if (!guard.IsAllowedConfigFile(path, out var reason))
            {
                results.Add(TweakResult.Blocked(path, reason));
                continue;
            }

            BackupEntry? entry;
            try
            {
                entry = await backup.BackupFileAsync(sessionId, BackupKind.ConfigFile, path, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Yedek alınamıyorsa dosyaya DOKUNMA.
                results.Add(TweakResult.Failed(path, $"Yedek alınamadı, değişiklik yapılmadı: {ex.Message}"));
                continue;
            }

            if (entry is null)
                log.Info($"{path}: orijinal yedek başka bir açık oturumda; yalnızca eksik bayraklar eklenecek.");

            try
            {
                var originalAttributes = File.GetAttributes(path);
                if (originalAttributes.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(path, originalAttributes & ~FileAttributes.ReadOnly);

                var content = TextFileContent.Read(path);
                var text = content.Text;
                foreach (var formatGroup in fileChanges.GroupBy(c => (c.Format, c.Separator)))
                {
                    var doc = ConfigDocumentFactory.Create(formatGroup.Key.Format, text, content.NewLine, formatGroup.Key.Separator);
                    foreach (var change in formatGroup) doc.SetValue(change.Section, change.Key, change.NewValue);
                    text = doc.Serialize();
                }

                await FileUtil.WriteAllTextAtomicAsync(path, text, content.Encoding, ct: ct).ConfigureAwait(false);

                File.SetAttributes(path, makeReadOnly
                    ? File.GetAttributes(path) | FileAttributes.ReadOnly
                    : originalAttributes);

                if (entry is not null)
                {
                    var patchedHash = await FileUtil.Sha256Async(path, ct).ConfigureAwait(false);
                    await backup.MarkAppliedAsync(entry.Id, new Dictionary<string, string>
                    {
                        ["patchedSha256"] = patchedHash,
                        ["changes"] = string.Join(" | ", fileChanges.Select(c => c.ToString())),
                    }, ct).ConfigureAwait(false);
                }

                results.Add(TweakResult.Applied(path, $"{fileChanges.Count()} bayrak güncellendi"));
                log.Info($"Yapılandırma yamalandı: {path}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Error($"Yama başarısız, dosya yedekten geri yükleniyor: {path}", ex);
                if (entry is not null)
                {
                    await backup.MarkFailedAsync(entry.Id, ex.Message, ct).ConfigureAwait(false);
                    try { await backup.RestoreFileFromBackupAsync(entry, ct).ConfigureAwait(false); }
                    catch (Exception rex) { log.Error($"Acil geri yükleme de başarısız: {path}", rex); }
                }
                results.Add(TweakResult.Failed(path, ex.Message));
            }
        }

        return results;
    }

    public Task RestoreAsync(BackupEntry entry, CancellationToken ct) => backup.RestoreFileFromBackupAsync(entry, ct);

    private static bool ValuesEqual(string? current, string desired) =>
        current is not null &&
        string.Equals(current.Trim().Trim('"'), desired.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);
}
