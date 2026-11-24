using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Persistence;

public sealed class JsonSettingsStore(AppPaths paths, IAppLogger log) : ISettingsStore
{
    private AppSettings? _current;

    public AppSettings Current => _current ??= Load();
    public event EventHandler? SettingsChanged;

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await FileUtil.WriteJsonAsync(paths.SettingsFile, Current, keepBak: true, ct).ConfigureAwait(false);
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private AppSettings Load()
    {
        try
        {
            return FileUtil.ReadJson<AppSettings>(paths.SettingsFile) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            // Bozuk ayar dosyasında güvenli varsayılan: Gelişmiş mod KAPALI.
            log.Error("Ayarlar okunamadı; güvenli varsayılanlar kullanılıyor.", ex);
            return new AppSettings();
        }
    }
}

public sealed class JsonProfileRepository(AppPaths paths, IAppLogger log) : IProfileRepository
{
    private readonly Lock _sync = new();
    private List<GameProfile>? _cache;

    public IReadOnlyList<GameProfile> GetAll()
    {
        lock (_sync)
        {
            if (_cache is null)
            {
                try { _cache = FileUtil.ReadJson<List<GameProfile>>(paths.ProfilesFile) ?? []; }
                catch (Exception ex) { log.Error("Profiller okunamadı.", ex); _cache = []; }
            }
            return _cache.ToList();
        }
    }

    public async Task SaveAllAsync(IEnumerable<GameProfile> profiles, CancellationToken ct = default)
    {
        List<GameProfile> snapshot;
        lock (_sync) { _cache = profiles.ToList(); snapshot = _cache.ToList(); }
        await FileUtil.WriteJsonAsync(paths.ProfilesFile, snapshot, keepBak: true, ct).ConfigureAwait(false);
    }
}

public sealed class JsonTelemetryRuleRepository : ITelemetryRuleRepository
{
    private readonly IReadOnlyList<TelemetryRuleSet> _rules;

    public JsonTelemetryRuleRepository(AppPaths paths, IAppLogger log)
    {
        try
        {
            if (!File.Exists(paths.RulesFile))
            {
                FileUtil.WriteJsonAsync(paths.RulesFile, DefaultTelemetryRules.Create()).GetAwaiter().GetResult();
            }
            _rules = FileUtil.ReadJson<List<TelemetryRuleSet>>(paths.RulesFile) ?? DefaultTelemetryRules.Create();
        }
        catch (Exception ex)
        {
            log.Error("Telemetri kuralları okunamadı; yerleşik varsayılanlar kullanılıyor.", ex);
            _rules = DefaultTelemetryRules.Create();
        }
    }

    public IReadOnlyList<TelemetryRuleSet> GetAll() => _rules;
}
