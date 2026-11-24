using System.Text.RegularExpressions;
using GameOptimizer.Core.Abstractions;

namespace GameOptimizer.Core.Security;

/// <summary>
/// Kesin güvenlik sınırı. Tüm tweaker sınıfları herhangi bir işlemden önce buraya danışır.
/// Burada "korumalı" sayılan hiçbir süreç, servis, dosya, alan adı veya ETW oturumuna DOKUNULMAZ.
/// Yanlış pozitif (gereksiz reddetme) kabul edilebilir; yanlış negatif kabul edilemez.
/// </summary>
public sealed partial class AntiCheatGuard : IAntiCheatGuard
{
    // Anti-cheat ve oyun koruma bileşenleri (süreç ve servis adları, uzantısız).
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EasyAntiCheat", "EasyAntiCheat_EOS", "EasyAntiCheat_Setup", "EasyAntiCheat_EOS_Setup",
        "BEService", "BEService_x64", "BEDaisy", "BattlEye", "BELauncher",
        "vgc", "vgk", "vgtray",
        "FACEIT", "FACEITService", "faceitclient",
        "EAAntiCheat.GameServiceLauncher", "EAAntiCheatService", "EAAntiCheat.Installer",
        "PnkBstrA", "PnkBstrB",
        "GameMon", "GameMon64", "GameGuard", "npggsvc",
        "xhunter1", "XIGNCODE",
        "ACE-Guard Client", "ACE-BASE", "AntiCheatExpert Service",
        "mhyprot", "mhyprot2", "mhyprot3",
        "Ricochet", "atvi-randgrid_sr", "javelin",
        "nProtect", "TenProtect", "TP3Helper",
    };

    // Ad veya yol içinde geçerse korumalı sayılan parçalar.
    private static readonly string[] ProtectedFragments =
    [
        "anticheat", "anti-cheat", "anti_cheat", "easyanticheat", "battleye", "vanguard", "faceit",
        "punkbuster", "gameguard", "xigncode", "nprotect", "acebase", "ace-base", "ace-guard",
        "javelin", "ricochet", "mhyprot",
    ];

    // Asla sonlandırılmaması / değiştirilmemesi gereken Windows ve güvenlik süreçleri.
    private static readonly HashSet<string> CriticalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "lsaiso", "svchost", "dwm", "fontdrvhost", "sihost", "ctfmon", "explorer",
        "audiodg", "conhost", "spoolsv", "taskhostw", "RuntimeBroker", "SearchHost", "StartMenuExperienceHost",
        "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray", "MpDefenderCoreService", "smartscreen",
    };

    private static readonly HashSet<string> CriticalServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "WdNisSvc", "Sense", "SecurityHealthService", "mpssvc", "BFE", "EventLog", "RpcSs",
        "DcomLaunch", "LSM", "Schedule", "wuauserv", "TrustedInstaller", "CryptSvc", "Dnscache", "nsi",
        "Winmgmt", "PlugPlay", "Power", "SamSs", "gpsvc", "ProfSvc",
    };

    // Asla engellenmemesi gereken alan adı son ekleri (güncelleme / güvenlik).
    private static readonly string[] CriticalDomainSuffixes =
    [
        "windowsupdate.com", "update.microsoft.com", "delivery.mp.microsoft.com", "wdcp.microsoft.com",
        "wd.microsoft.com", "smartscreen.microsoft.com", "login.live.com", "login.microsoftonline.com",
        "digicert.com", "msftconnecttest.com",
    ];

    // Durdurulması sistemi bozabilecek ETW oturumları.
    private static readonly string[] ProtectedEtwPrefixes =
    [
        "EventLog-", "Defender", "MpWpp", "Sense", "NT Kernel Logger", "UBPM", "Eventlog", "NtfsLog",
        "SecurityHealth", "Microsoft-Windows-Security", "WdiContextLog", "Circular Kernel Context Logger",
    ];

    private static readonly HashSet<string> AllowedConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ini", ".cfg", ".json",
    };

    public bool IsProtectedProcess(string processNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(processNameOrPath)) return true;
        var name = Path.GetFileNameWithoutExtension(processNameOrPath.Trim());
        if (ProtectedNames.Contains(name)) return true;
        return ContainsProtectedFragment(processNameOrPath);
    }

    public bool IsCriticalSystemProcess(string processName)
    {
        var name = Path.GetFileNameWithoutExtension(processName.Trim());
        return CriticalProcesses.Contains(name);
    }

    public bool IsProtectedService(string serviceName) =>
        string.IsNullOrWhiteSpace(serviceName) ||
        ProtectedNames.Contains(serviceName) ||
        CriticalServices.Contains(serviceName) ||
        ContainsProtectedFragment(serviceName);

    public bool IsProtectedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (ContainsProtectedFragment(path)) return true;

        var full = Path.GetFullPath(path);
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return !string.IsNullOrEmpty(windowsDir) &&
               full.StartsWith(windowsDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsProtectedDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return true;
        var d = domain.Trim().TrimEnd('.').ToLowerInvariant();
        if (!DomainRegex().IsMatch(d)) return true; // geçersiz alan adını da reddet
        if (ContainsProtectedFragment(d)) return true;
        return CriticalDomainSuffixes.Any(s => d == s || d.EndsWith("." + s, StringComparison.Ordinal));
    }

    public bool IsProtectedEtwSession(string sessionName)
    {
        if (string.IsNullOrWhiteSpace(sessionName)) return true;
        if (ContainsProtectedFragment(sessionName)) return true;
        return ProtectedEtwPrefixes.Any(p => sessionName.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsAllowedConfigFile(string path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path)) { reason = "Boş yol"; return false; }

        if (!AllowedConfigExtensions.Contains(Path.GetExtension(path)))
        {
            reason = "Yalnızca .ini, .cfg ve .json dosyaları düzenlenebilir (ikili dosyalara asla dokunulmaz)";
            return false;
        }
        if (IsProtectedPath(path)) { reason = "Korumalı konum (Windows klasörü veya anti-cheat bileşeni)"; return false; }

        var info = new FileInfo(path);
        if (!info.Exists) { reason = "Dosya bulunamadı"; return false; }
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) { reason = "Sembolik bağlantı/junction güvenlik nedeniyle reddedildi"; return false; }
        if (info.Length > 4 * 1024 * 1024) { reason = "Yapılandırma dosyası beklenenden büyük (>4 MB)"; return false; }
        return true;
    }

    private static bool ContainsProtectedFragment(string value) =>
        ProtectedFragments.Any(f => value.Contains(f, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex("^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$")]
    private static partial Regex DomainRegex();
}
