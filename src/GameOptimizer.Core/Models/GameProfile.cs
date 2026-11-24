using System.Text.Json.Serialization;

namespace GameOptimizer.Core.Models;

/// <summary>Oyun başına profil. Standart seçenekler her zaman, gelişmiş seçenekler yalnızca Gelişmiş Mod açıkken uygulanır.</summary>
public sealed class GameProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Yeni Oyun";

    /// <summary>Oyunun asıl çalıştırılabilir dosyası (UE oyunlarında genellikle *-Win64-Shipping.exe).</summary>
    public string ExecutablePath { get; set; } = "";

    /// <summary>Kurulum kökü; yardımcı süreçler (crash reporter) yalnızca bu klasör altındaysa ele alınır. Boşsa otomatik bulunur.</summary>
    public string? InstallDirectory { get; set; }

    /// <summary>Kullanıcı yapılandırma klasörü (ör. %LOCALAPPDATA%\Oyun\Saved\Config\Windows).</summary>
    public string? ConfigDirectory { get; set; }

    /// <summary>Oyun algılandığında profili otomatik uygula.</summary>
    public bool AutoApply { get; set; } = true;

    /// <summary>Taramada bulunan kaynak (ör. "steam:1466860"). Elle oluşturulan profillerde boş.</summary>
    public string? SourceId { get; set; }

    /// <summary>
    /// Launcher üzerinden başlatma adresi (steam://, com.epicgames.launcher://, uplay://). Boşsa exe doğrudan
    /// başlatılır. Steam DRM'li oyunlar exe doğrudan açılınca kendini Steam üzerinden yeniden başlatır.
    /// </summary>
    public string? LaunchUri { get; set; }

    /// <summary>
    /// true: kurulum klasörü altındaki herhangi bir oyun süreci (launcher/yardımcılar hariç) oyunu "çalışıyor"
    /// sayar. Exe adı yanlış tahmin edilse veya oyun birden fazla exe kullansa da oturum doğru izlenir.
    /// </summary>
    public bool MatchByInstallDirectory { get; set; }

    // ---------------- Standart katman ----------------
    public bool StopTelemetryServices { get; set; } = true;
    public bool DisableCeipTasks { get; set; } = true;

    /// <summary>Kullanıcı onaylı yardımcı hata/telemetri gönderici süreç adları (ör. CrashReportClient.exe).</summary>
    public List<string> HelperProcessNames { get; set; } = [];
    public HelperProcessPolicy HelperPolicy { get; set; } = HelperProcessPolicy.LowerPriority;

    /// <summary>Oyun süresince kapatılacak arka plan / overlay uygulamaları.</summary>
    public List<string> BackgroundProcessesToClose { get; set; } = [];
    public bool RelaunchBackgroundProcesses { get; set; } = true;

    // ---------------- Gelişmiş katman ----------------
    public AdvancedProfileOptions Advanced { get; set; } = new();

    [JsonIgnore]
    public string ExecutableName => Path.GetFileName(ExecutablePath);

    [JsonIgnore]
    public bool HasAnyAdvancedOption =>
        Advanced.PatchConfigTelemetryFlags || Advanced.BlockAnalyticsDomains || Advanced.StopEtwSessions ||
        Advanced.SetHighPriority || Advanced.Affinity != AffinityMode.AllCores || Advanced.SwitchToHighPerformancePlan;

    /// <summary>
    /// Kurulum kökünü çözer. Açıkça verilmemişse exe klasöründen yukarı doğru (en fazla 4 seviye)
    /// Unreal "Engine" klasörünü arar; bulunamazsa exe klasörünü döndürür.
    /// </summary>
    public string? ResolveInstallRoot()
    {
        if (!string.IsNullOrWhiteSpace(InstallDirectory)) return Path.GetFullPath(InstallDirectory);
        if (string.IsNullOrWhiteSpace(ExecutablePath)) return null;

        var exeDir = Path.GetDirectoryName(Path.GetFullPath(ExecutablePath));
        var dir = exeDir is null ? null : new DirectoryInfo(exeDir);
        for (var i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Engine"))) return dir.FullName;
        }
        return exeDir;
    }
}

public sealed class AdvancedProfileOptions
{
    // .ini / .cfg / .json telemetri bayrakları
    public bool PatchConfigTelemetryFlags { get; set; }
    public List<string> RuleSetIds { get; set; } = ["unreal-engine"];
    /// <summary>true: oyun kapanınca orijinal dosya geri yüklenir. false: yama kalıcıdır, Restore ile geri alınır.</summary>
    public bool RestoreConfigsOnGameExit { get; set; }
    /// <summary>Oyunun yamayı ezmesini önlemek için dosyayı salt-okunur yap (geri alırken eski öznitelik döner).</summary>
    public bool MakePatchedConfigsReadOnly { get; set; }

    // Ağ filtreleme (alan adı listesi Ayarlar'daki kullanıcı onaylı listeden gelir)
    public bool BlockAnalyticsDomains { get; set; }

    // Derin sistem optimizasyonu
    public bool StopEtwSessions { get; set; }
    public bool SetHighPriority { get; set; }
    public AffinityMode Affinity { get; set; } = AffinityMode.AllCores;
    public long CustomAffinityMask { get; set; }
    public bool SwitchToHighPerformancePlan { get; set; }
}
