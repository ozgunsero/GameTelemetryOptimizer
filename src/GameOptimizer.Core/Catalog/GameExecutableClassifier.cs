namespace GameOptimizer.Core.Catalog;

/// <summary>
/// Oyun klasöründeki bir exe'nin "oyunun kendisi" mi, yoksa kurulum / launcher / hata raporlayıcı gibi
/// yardımcı bir araç mı olduğunu dosya adından tahmin eder. Hem oyun keşfinde (ana exe seçimi) hem de
/// süreç izlemede (klasör bazlı eşleştirme) kullanılır.
/// </summary>
public static class GameExecutableClassifier
{
    // Ana oyun exe'si OLMAYAN araçlar.
    private static readonly string[] NonGameFragments =
    [
        "unins", "setup", "install", "redist", "prereq", "vcredist", "dxsetup", "dotnet", "directx",
        "launcher", "updater", "update", "patcher", "repair", "browser", "webhelper", "cefsubprocess",
        "webclient", "webbooster", "editor", "generator", "benchmark", "gpuburner", "settings", "config",
        "social-club", "icafe", "touchup", "cleanup", "uploader", "handler", "elevate", "helper", "service",
    ];

    // Hata / telemetri gönderen yardımcılar (anti-cheat DEĞİL). Bunlar ayrıca NonGame'dir.
    private static readonly string[] TelemetryHelperFragments =
    [
        "crash", "bugsplat", "bssndrpt", "errrep", "reporter", "crs-uploader", "crs-handler", "crashpad",
        "sentry", "telemetry",
    ];

    // Anti-cheat başlatıcı varyantları (ör. GTA5_Enhanced_BE.exe). Bunlara asla dokunulmaz.
    private static readonly string[] AntiCheatBootstrapSuffixes = ["_be", "_eac", "_battleye"];

    public static bool IsTelemetryHelper(string fileName)
    {
        var n = Normalize(fileName);
        return TelemetryHelperFragments.Any(f => n.Contains(f, StringComparison.Ordinal));
    }

    public static bool IsNonGame(string fileName)
    {
        var n = Normalize(fileName);
        return IsTelemetryHelper(n) ||
               AntiCheatBootstrapSuffixes.Any(s => n.EndsWith(s, StringComparison.Ordinal)) ||
               NonGameFragments.Any(f => n.Contains(f, StringComparison.Ordinal));
    }

    /// <summary>Unreal Engine paketlenmiş oyun exe'si (ör. SB-Win64-Shipping.exe).</summary>
    public static bool IsUnrealShipping(string fileName) =>
        Normalize(fileName).EndsWith("-shipping", StringComparison.Ordinal);

    private static string Normalize(string fileName) =>
        Path.GetFileNameWithoutExtension(fileName.Trim()).ToLowerInvariant();
}
