namespace GameOptimizer.Core.Models;

/// <summary>Uygulamanın çalışma katmanı.</summary>
public enum OptimizationMode
{
    /// <summary>Yalnızca güvenli, kararlılığı bozmayan ayarlar.</summary>
    Standard,
    /// <summary>Kullanıcının açık onayıyla etkinleşen agresif ayarlar.</summary>
    Advanced,
}

/// <summary>Yedeklenen değişikliğin türü. Her tür için bir <c>IStateRestorer</c> bulunur.</summary>
public enum BackupKind
{
    Service,
    ScheduledTask,
    TerminatedProcess,
    ProcessTuning,
    ConfigFile,
    HostsFile,
    FirewallRule,
    PowerPlan,
    EtwSession,
    /// <summary>Katalogdaki (KnownTargets.RegistryTweaks) bir Kayıt Defteri DWORD değeri.</summary>
    Registry,
}

public enum BackupStatus
{
    /// <summary>Orijinal durum kaydedildi, değişiklik henüz uygulanmadı (write-ahead).</summary>
    Pending,
    Applied,
    ApplyFailed,
    Restored,
    RestoreFailed,
}

public enum SessionKind
{
    /// <summary>Oyun süresince geçerli; oyun kapanınca otomatik geri alınır.</summary>
    GameSession,
    /// <summary>Kullanıcının "Şimdi uygula" ile başlattığı kalıcı değişiklik; yalnızca Restore ile geri alınır.</summary>
    Manual,
    /// <summary>Kalıcı yapılandırma dosyası yaması; yalnızca Restore ile geri alınır.</summary>
    PersistentConfig,
    /// <summary>
    /// Oyundan bağımsız, sistem geneli optimizasyon. Kullanıcı "Genel Optimizasyonu Geri Al" (veya Varsayılanlara
    /// Geri Dön) diyene kadar — yeniden başlatmalar dahil — etkin kalır. (Eski <see cref="Manual"/> oturumları da bu
    /// grupta sayılır.)
    /// </summary>
    General,
}

public enum HelperProcessPolicy
{
    /// <summary>Yalnızca günlüğe yaz.</summary>
    MonitorOnly,
    /// <summary>Önceliği "Idle" yap (süreç çalışmaya devam eder).</summary>
    LowerPriority,
    /// <summary>Süreci sonlandır (yeniden başlatılmaz).</summary>
    Terminate,
}

public enum NetworkBlockMethod
{
    HostsFile,
    Firewall,
    Both,
}

public enum AffinityMode
{
    /// <summary>Affinity değiştirilmez.</summary>
    AllCores,
    /// <summary>CPU 0 dışındaki tüm mantıksal çekirdekler.</summary>
    ExcludeCore0,
    /// <summary>Kullanıcının verdiği bit maskesi.</summary>
    Custom,
}

public enum ConfigFileFormat
{
    /// <summary>[Section] + Key=Value (Unreal Engine .ini).</summary>
    Ini,
    /// <summary>Bölümsüz Key=Value veya "key value" (.cfg).</summary>
    KeyValue,
    /// <summary>Noktalı yol ile JSON (ör. "telemetry.enabled").</summary>
    Json,
}

public enum TweakOutcome
{
    Applied,
    Skipped,
    /// <summary>Hedefin orijinal durumu başka bir açık oturumda zaten yedekli.</summary>
    AlreadyManaged,
    /// <summary>Güvenlik koruması (anti-cheat / kritik sistem bileşeni) nedeniyle reddedildi.</summary>
    Blocked,
    Failed,
}

public enum AppLogLevel
{
    Info,
    Warning,
    Error,
}

public static class BackupKinds
{
    /// <summary>Gelişmiş katmana ait değişiklik türleri.</summary>
    public static bool IsAdvanced(BackupKind kind) => kind is
        BackupKind.ConfigFile or BackupKind.HostsFile or BackupKind.FirewallRule or
        BackupKind.PowerPlan or BackupKind.EtwSession or BackupKind.ProcessTuning;

    public static bool NeedsRestore(BackupStatus status) => status is
        BackupStatus.Pending or BackupStatus.Applied or BackupStatus.ApplyFailed or BackupStatus.RestoreFailed;
}
