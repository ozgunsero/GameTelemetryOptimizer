using GameOptimizer.Core.Models;

namespace GameOptimizer.Core.Catalog;

public sealed record DomainSuggestion(string Domain, string Vendor, string Note);
public sealed record EtwSessionSuggestion(string Name, string? OwnerService, string Note);

/// <summary>
/// Bilinen hedefler. Standart katmandaki listeler sabittir; gelişmiş katmandaki alan adı / ETW listeleri
/// yalnızca ÖNERİDİR — kullanıcı Ayarlar'da tek tek onaylamadan hiçbiri uygulanmaz.
/// </summary>
public static class KnownTargets
{
    /// <summary>Connected User Experiences and Telemetry + WAP Push mesaj yönlendirme servisi.</summary>
    public static readonly IReadOnlyList<string> TelemetryServices = ["DiagTrack", "dmwappushservice"];

    /// <summary>CEIP / uyumluluk telemetrisi zamanlanmış görevleri. Sistemde olmayanlar sessizce atlanır.</summary>
    public static readonly IReadOnlyList<string> CeipScheduledTasks =
    [
        @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
        @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
        @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
        @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
        @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
    ];

    /// <summary>Oyun klasöründe sık görülen, anti-cheat ile ilgisi olmayan hata raporlayıcılar.</summary>
    public static readonly IReadOnlyList<string> SuggestedHelperProcesses =
    [
        "CrashReportClient.exe",      // Unreal Engine
        "UnityCrashHandler64.exe",    // Unity
        "UnityCrashHandler32.exe",
        "BsSndRpt.exe",               // BugSplat
        "BsSndRpt64.exe",
        "crashpad_handler.exe",       // Crashpad (yalnızca oyun klasörü altındaysa ele alınır)
    ];

    /// <summary>Oyun süresince kapatılması önerilebilecek arka plan / overlay uygulamaları.</summary>
    public static readonly IReadOnlyList<string> SuggestedBackgroundProcesses =
    [
        "OneDrive.exe",
        "ms-teams.exe",
        "GameBar.exe",
        "GameBarFTServer.exe",
        "GameOverlayUI.exe",
    ];

    public static readonly IReadOnlyList<DomainSuggestion> SuggestedAnalyticsDomains =
    [
        new("cdp.cloud.unity3d.com", "Unity", "Unity Analytics olay toplama"),
        new("api.uca.cloud.unity3d.com", "Unity", "Unity Analytics API"),
        new("config.uca.cloud.unity3d.com", "Unity", "Unity Analytics yapılandırma"),
        new("perf-events.cloud.unity3d.com", "Unity", "Unity performans raporlama"),
        new("datarouter.ol.epicgames.com", "Epic / Unreal", "UE telemetri ve crash veri yönlendirici; bazı online oyunlarda sorun çıkarabilir"),
        new("api.gameanalytics.com", "GameAnalytics", "Üçüncü parti oyun analitiği SDK'sı"),
    ];

    public static readonly IReadOnlyList<EtwSessionSuggestion> SuggestedEtwSessions =
    [
        new("Diagtrack-Listener", "DiagTrack", "DiagTrack telemetri dinleyicisi; servis yeniden başlayınca geri gelir"),
        new("SQMLogger", null, "Eski CEIP/SQM oturumu; yeniden başlatmada AutoLogger tarafından oluşturulur"),
    ];

    /// <summary>
    /// Genel optimizasyonda yazılabilecek TEK Kayıt Defteri ayarları. Hepsi Windows'un belgelenmiş kullanıcı
    /// ayarları / ilkeleridir; orijinal değer (veya yokluğu) yedeklenir ve geri alınır.
    /// </summary>
    public static readonly IReadOnlyList<RegistryTweak> RegistryTweaks =
    [
        new("privacy.advertising-id", RegistryTweakGroup.Privacy, RegistryHive.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0,
            "Reklam kimliğini kapat (uygulamalar arası reklam takibi)"),
        new("privacy.tailored-experiences", RegistryTweakGroup.Privacy, RegistryHive.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0,
            "Tanılama verisiyle kişiye özel deneyimleri kapat"),
        new("privacy.feedback-frequency", RegistryTweakGroup.Privacy, RegistryHive.CurrentUser,
            @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0,
            "Windows geri bildirim isteklerini kapat"),
        new("privacy.telemetry-policy", RegistryTweakGroup.Privacy, RegistryHive.LocalMachine,
            @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0,
            "Tanılama verisini en düşük düzeye indir (ilke; Home/Pro'da 'Gerekli' düzeyi uygulanır)"),
        new("gaming.game-mode", RegistryTweakGroup.GameMode, RegistryHive.CurrentUser,
            @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1,
            "Windows Oyun Modu'nu aç"),
        new("gaming.dvr-config", RegistryTweakGroup.GameDvr, RegistryHive.CurrentUser,
            @"System\GameConfigStore", "GameDVR_Enabled", 0,
            "Game DVR arka plan kaydını kapat"),
        new("gaming.dvr-capture", RegistryTweakGroup.GameDvr, RegistryHive.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0,
            "Game Bar ile oyun yakalamayı kapat"),
    ];

    public static RegistryTweak? FindRegistryTweak(string id) =>
        RegistryTweaks.FirstOrDefault(t => t.Id.Equals(id, StringComparison.Ordinal));

    public static string? FindEtwOwnerService(string sessionName) =>
        SuggestedEtwSessions.FirstOrDefault(s => s.Name.Equals(sessionName, StringComparison.OrdinalIgnoreCase))?.OwnerService;
}

/// <summary>Varsayılan telemetri bayrak kuralları. İlk çalıştırmada rules/telemetry_rules.json'a yazılır.</summary>
public static class DefaultTelemetryRules
{
    public static List<TelemetryRuleSet> Create() =>
    [
        new TelemetryRuleSet
        {
            Id = "unreal-engine",
            Name = "Unreal Engine (UE4/UE5) — kullanıcı yapılandırması",
            Description = @"Tipik konum: %LOCALAPPDATA%\<Oyun>\Saved\Config\Windows (veya WindowsNoEditor). " +
                          "Oyun bu anahtarları okumuyorsa etkisizdir ama zararsızdır; her değişiklik yedeklenir.",
            Rules =
            [
                new ConfigFlagRule { FileName = "Engine.ini", Section = "CrashReportClient", Key = "bAgreeToCrashUpload", Value = "false",
                    Description = "Crash raporlarının otomatik yüklenmesini kapatır" },
                new ConfigFlagRule { FileName = "Engine.ini", Section = "CrashReportClient", Key = "bSendUnattendedBugReports", Value = "false",
                    Description = "Gözetimsiz hata raporu gönderimini kapatır" },
                new ConfigFlagRule { FileName = "Engine.ini", Section = "CrashReportClient", Key = "bImplicitSend", Value = "false",
                    Description = "Kullanıcıya sormadan gönderimi kapatır" },
                new ConfigFlagRule { FileName = "Engine.ini", Section = "/Script/UnrealEd.AnalyticsPrivacySettings", Key = "bSendUsageData", Value = "False",
                    Description = "Kullanım verisi gönderimi (motor sürümüne göre etkisi değişir)" },
                new ConfigFlagRule { FileName = "GameUserSettings.ini", Section = "/Script/Engine.GameUserSettings", Key = "bSendAnonymousUsageData", Value = "False",
                    Description = "Yayıncıya özgü anonim kullanım verisi bayrağı (yalnızca oyun okuyorsa etkili)" },
                new ConfigFlagRule { FileName = "Engine.ini", Section = "Analytics", Key = "ProviderModuleName", Value = "", Enabled = false,
                    Description = "Analitik sağlayıcı modülünü boşaltır. Varsayılan KAPALI: bazı oyunlarda online özellikleri etkileyebilir." },
            ],
        },
        new TelemetryRuleSet
        {
            Id = "custom",
            Name = "Özel kurallar",
            Description = "Kendi .ini/.cfg/.json kurallarınızı rules/telemetry_rules.json içine ekleyin. " +
                          "Unity oyunları analitik ayarını genellikle dosyada tutmaz; onlar için Ağ Filtreleme kullanın.",
            Rules =
            [
                new ConfigFlagRule { FileName = "settings.json", Format = ConfigFileFormat.Json, Key = "telemetry.enabled", Value = "false", Enabled = false,
                    Description = "Örnek JSON kuralı (varsayılan kapalı)" },
                new ConfigFlagRule { FileName = "config.cfg", Format = ConfigFileFormat.KeyValue, Separator = " ", Key = "cl_telemetry", Value = "0", Enabled = false,
                    Description = "Örnek boşluk ayırıcılı .cfg kuralı (varsayılan kapalı)" },
            ],
        },
    ];
}
