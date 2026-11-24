namespace GameOptimizer.Core.Models;

/// <summary>Genel (sistem geneli) optimizasyonda nelerin uygulanacağı. Ayarlarda saklanır.</summary>
public sealed class GeneralOptimizationOptions
{
    // ---- Standart katman: Windows telemetrisi ve gizlilik ----
    public bool StopTelemetryServices { get; set; } = true;
    public bool DisableCeipTasks { get; set; } = true;
    /// <summary>Reklam kimliği, kişiye özel deneyimler, geri bildirim istekleri, tanılama verisi ilkesi.</summary>
    public bool ApplyPrivacySettings { get; set; } = true;

    // ---- Standart katman: oyun performansı ----
    public bool EnableGameMode { get; set; } = true;
    /// <summary>Xbox Game Bar arka plan kaydı / Game DVR. Varsayılan kapalı: Game Bar ile klip alan kullanıcıyı etkiler.</summary>
    public bool DisableGameDvr { get; set; }
    public bool CloseBackgroundApps { get; set; }
    public List<string> BackgroundApps { get; set; } = [];
    public bool RelaunchBackgroundAppsOnRevert { get; set; } = true;

    // ---- Gelişmiş katman (yalnızca Gelişmiş Mod açıkken uygulanır) ----
    public bool SwitchToHighPerformancePlan { get; set; }
    public bool StopEtwSessions { get; set; }
    public bool BlockAnalyticsDomains { get; set; }

    public bool HasAnyAdvancedOption => SwitchToHighPerformancePlan || StopEtwSessions || BlockAnalyticsDomains;
}

/// <summary>Genel optimizasyonun anlık durumu.</summary>
public sealed record GeneralOptimizationStatus(bool IsActive, int ActiveChanges, DateTimeOffset? Since);

public enum RegistryHive
{
    CurrentUser,
    LocalMachine,
}

public enum RegistryTweakGroup
{
    Privacy,
    GameMode,
    GameDvr,
}

/// <summary>
/// Kataloglanmış, geri alınabilir tek bir Kayıt Defteri DWORD ayarı. Uygulama YALNIZCA bu katalogdaki ayarları
/// yazabilir; rastgele bir anahtar/değer yazdırmak mümkün değildir.
/// </summary>
public sealed record RegistryTweak(
    string Id,
    RegistryTweakGroup Group,
    RegistryHive Hive,
    string KeyPath,
    string ValueName,
    int Value,
    string Description)
{
    public string FullPath => $"{(Hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM")}\\{KeyPath}\\{ValueName}";
}
