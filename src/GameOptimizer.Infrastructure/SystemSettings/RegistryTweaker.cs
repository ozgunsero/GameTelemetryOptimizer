using System.Globalization;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;
using Microsoft.Win32;
using Hive = GameOptimizer.Core.Models.RegistryHive;

namespace GameOptimizer.Infrastructure.SystemSettings;

/// <summary>
/// YalnÄ±zca <see cref="KnownTargets.RegistryTweaks"/> kataloÄŸundaki DWORD ayarlarÄ±nÄ± yazar.
/// Orijinal durum (anahtar var mÄ±ydÄ±, deÄŸer var mÄ±ydÄ±, tÃ¼rÃ¼ ve verisi) deÄŸiÅŸiklikten Ã–NCE yedeklenir;
/// geri almada deÄŸer eski hÃ¢line dÃ¶ner, uygulamanÄ±n oluÅŸturduÄŸu deÄŸer/boÅŸ anahtar silinir.
/// </summary>
public sealed class RegistryTweaker : IRegistryTweaker, IStateRestorer
{
    private readonly IStateBackupManager _backup;
    private readonly IAppLogger _log;
    private readonly IReadOnlyList<RegistryTweak> _catalog;
    private readonly HashSet<string> _allowedPaths;

    public RegistryTweaker(IStateBackupManager backup, IAppLogger log)
        : this(backup, log, KnownTargets.RegistryTweaks)
    {
    }

    /// <summary>Testler iÃ§in: Ã¶zel katalog (Ã¶r. HKCU altÄ±nda geÃ§ici bir test anahtarÄ±).</summary>
    internal RegistryTweaker(IStateBackupManager backup, IAppLogger log, IReadOnlyList<RegistryTweak> catalog)
    {
        _backup = backup;
        _log = log;
        _catalog = catalog;
        _allowedPaths = catalog.Select(t => PathKey(t.Hive, t.KeyPath, t.ValueName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public bool CanRestore(BackupKind kind) => kind == BackupKind.Registry;

    public async Task<TweakResult> ApplyAsync(Guid sessionId, string tweakId, CancellationToken ct)
    {
        var tweak = _catalog.FirstOrDefault(t => t.Id.Equals(tweakId, StringComparison.Ordinal));
        if (tweak is null) return TweakResult.Blocked(tweakId, "Katalog dÄ±ÅŸÄ± KayÄ±t Defteri ayarÄ± reddedildi");

        using var root = OpenRoot(tweak.Hive);
        Dictionary<string, string> original;
        using (var key = root.OpenSubKey(tweak.KeyPath, writable: false))
        {
            var current = key?.GetValue(tweak.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var kind = current is null ? RegistryValueKind.None : key!.GetValueKind(tweak.ValueName);

            if (kind == RegistryValueKind.DWord && current is int i && i == tweak.Value)
                return TweakResult.Skipped(tweak.Description, "Zaten ayarlÄ±");
            if (current is not null && kind is not (RegistryValueKind.DWord or RegistryValueKind.QWord or
                    RegistryValueKind.String or RegistryValueKind.ExpandString))
                return TweakResult.Skipped(tweak.Description, $"Beklenmeyen deÄŸer tÃ¼rÃ¼ ({kind}); dokunulmadÄ±");

            original = new Dictionary<string, string>
            {
                ["hive"] = tweak.Hive.ToString(),
                ["keyPath"] = tweak.KeyPath,
                ["valueName"] = tweak.ValueName,
                ["keyExisted"] = (key is not null).ToString(),
                ["valueExisted"] = (current is not null).ToString(),
                ["valueKind"] = kind.ToString(),
                ["value"] = current is null ? "" : Convert.ToString(current, CultureInfo.InvariantCulture) ?? "",
            };
        }

        var entry = await _backup.RecordAsync(sessionId, BackupKind.Registry, tweak.FullPath, original, ct: ct).ConfigureAwait(false);
        if (entry is null) return TweakResult.AlreadyManaged(tweak.Description);

        try
        {
            using var writable = root.CreateSubKey(tweak.KeyPath, writable: true)
                                 ?? throw new InvalidOperationException("Anahtar oluÅŸturulamadÄ±.");
            writable.SetValue(tweak.ValueName, tweak.Value, RegistryValueKind.DWord);
            await _backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
            return TweakResult.Applied(tweak.Description, $"{tweak.FullPath} = {tweak.Value}");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException
                                       or InvalidOperationException)
        {
            await _backup.MarkFailedAsync(entry.Id, ex.Message, ct).ConfigureAwait(false);
            _log.Warn($"KayÄ±t Defteri ayarÄ± uygulanamadÄ±: {tweak.FullPath}", ex);
            return TweakResult.Failed(tweak.Description, ex.Message);
        }
    }

    public Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        var hive = Enum.Parse<Hive>(entry.Get("hive") ?? throw new InvalidDataException("hive yok"));
        var path = entry.Get("keyPath") ?? throw new InvalidDataException("keyPath yok");
        var name = entry.Get("valueName") ?? throw new InvalidDataException("valueName yok");
        var valueExisted = bool.TryParse(entry.Get("valueExisted"), out var ve) && ve;
        var keyExisted = bool.TryParse(entry.Get("keyExisted"), out var ke) && ke;

        // Geri yÃ¼kleme, yalnÄ±zca katalogdaki bir yola yapÄ±labilir (bozulmuÅŸ/elle dÃ¼zenlenmiÅŸ yedeÄŸe karÅŸÄ±).
        if (!_allowedPaths.Contains(PathKey(hive, path, name)))
            throw new InvalidOperationException($"Katalog dÄ±ÅŸÄ± KayÄ±t Defteri yolu geri yÃ¼klenmez: {path}\\{name}");

        using var root = OpenRoot(hive);
        if (valueExisted)
        {
            using var key = root.CreateSubKey(path, writable: true);
            var raw = entry.Get("value") ?? "";
            switch (Enum.Parse<RegistryValueKind>(entry.Get("valueKind") ?? nameof(RegistryValueKind.DWord)))
            {
                case RegistryValueKind.DWord:
                    key.SetValue(name, int.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture), RegistryValueKind.DWord);
                    break;
                case RegistryValueKind.QWord:
                    key.SetValue(name, long.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture), RegistryValueKind.QWord);
                    break;
                case RegistryValueKind.ExpandString:
                    key.SetValue(name, raw, RegistryValueKind.ExpandString);
                    break;
                default:
                    key.SetValue(name, raw, RegistryValueKind.String);
                    break;
            }
            return Task.CompletedTask;
        }

        // DeÄŸer Ã¶nceden yoktu: sil. AnahtarÄ± da biz oluÅŸturduysak ve boÅŸ kaldÄ±ysa onu da sil.
        using (var key = root.OpenSubKey(path, writable: true))
        {
            key?.DeleteValue(name, throwOnMissingValue: false);
        }
        if (!keyExisted)
        {
            using var check = root.OpenSubKey(path, writable: false);
            if (check is not null && check.ValueCount == 0 && check.SubKeyCount == 0)
                root.DeleteSubKey(path, throwOnMissingSubKey: false);
        }
        return Task.CompletedTask;
    }

    private static string PathKey(Hive hive, string path, string name) => $"{hive}|{path}|{name}";

    private static RegistryKey OpenRoot(Hive hive) => RegistryKey.OpenBaseKey(
        hive == Hive.CurrentUser ? Microsoft.Win32.RegistryHive.CurrentUser : Microsoft.Win32.RegistryHive.LocalMachine,
        RegistryView.Registry64);
}
