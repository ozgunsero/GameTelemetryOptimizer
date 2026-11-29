using System.Text.Json.Serialization;

namespace GameOptimizer.Core.Models;

public sealed class AppSettings
{
    /// <summary>"Gelişmiş / Agresif Telemetri ve Sistem Optimizasyonlarını Aktive Et". Varsayılan: KAPALI.</summary>
    public bool AdvancedModeEnabled { get; set; }

    /// <summary>Kullanıcının uyarıyı onayladığı an (denetim izi).</summary>
    public DateTimeOffset? AdvancedModeConsentAt { get; set; }

    public bool AutoApplyProfiles { get; set; } = true;

    /// <summary>Açılışta GitHub'dan yeni sürümü denetle ve varsa kendiliğinden yükle.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Kütüphanede oyun görsellerini (Steam kapakları, logolar, exe ikonları) göster.</summary>
    public bool ShowGameArtwork { get; set; } = true;
    public int WatchIntervalMs { get; set; } = 2000;

    /// <summary>Oyun kapandıktan sonra geri almadan önce beklenecek süre (launcher yeniden başlatmalarına karşı).</summary>
    public int RestoreGraceSeconds { get; set; } = 15;

    // ---- Gelişmiş katman için kullanıcı onaylı listeler ----
    public List<string> ApprovedBlockDomains { get; set; } = [];
    public NetworkBlockMethod BlockMethod { get; set; } = NetworkBlockMethod.HostsFile;
    public List<string> ApprovedEtwSessions { get; set; } = [];

    /// <summary>Genel Optimizasyon sayfasında son seçilen seçenekler.</summary>
    public GeneralOptimizationOptions General { get; set; } = new();

    [JsonIgnore]
    public OptimizationMode CurrentMode => AdvancedModeEnabled ? OptimizationMode.Advanced : OptimizationMode.Standard;
}
