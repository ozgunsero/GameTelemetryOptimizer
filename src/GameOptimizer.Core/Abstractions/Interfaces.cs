using GameOptimizer.Core.Models;

namespace GameOptimizer.Core.Abstractions;

public interface IAppLogger
{
    void Log(AppLogLevel level, string message, Exception? exception = null);
    void Info(string message) => Log(AppLogLevel.Info, message);
    void Warn(string message, Exception? ex = null) => Log(AppLogLevel.Warning, message, ex);
    void Error(string message, Exception? ex = null) => Log(AppLogLevel.Error, message, ex);
    event EventHandler<LogEntry>? Logged;
}

/// <summary>System32 altındaki resmi Windows araçlarını (sc, schtasks, netsh, powercfg, logman) çalıştırır.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string tool, IEnumerable<string> arguments, TimeSpan? timeout = null, CancellationToken ct = default);
}

public interface IPrivilegeService
{
    bool IsAdministrator();
    /// <summary>Uygulamayı UAC ile yükseltilmiş olarak yeniden başlatır. Başarılıysa true.</summary>
    bool TryRelaunchElevated();
}

/// <summary>Belirli bir <see cref="BackupKind"/> için geri alma mantığı. Uygulamaları idempotent olmalıdır.</summary>
public interface IStateRestorer
{
    bool CanRestore(BackupKind kind);
    Task RestoreAsync(BackupEntry entry, CancellationToken ct);
}

public interface IStateBackupManager
{
    string BackupRoot { get; }
    event EventHandler? StateChanged;

    Task<BackupSession> BeginSessionAsync(SessionKind kind, string label, Guid? profileId, OptimizationMode mode, CancellationToken ct = default);
    BackupSession? FindOpenSession(SessionKind kind, Guid? profileId);

    /// <summary>
    /// Orijinal durumu kaydeder (değişiklikten ÖNCE çağrılır). Aynı anahtar için geri alınmamış kayıt varsa
    /// null döner; çağıran taraf değişikliği yine de uygulayabilir ama yeni "orijinal" kaydetmez.
    /// </summary>
    Task<BackupEntry?> RecordAsync(Guid sessionId, BackupKind kind, string target,
        IReadOnlyDictionary<string, string> originalState, string? key = null, CancellationToken ct = default);

    /// <summary>Dosyanın birebir kopyasını yedek klasörüne alır (SHA-256 doğrulamalı).</summary>
    Task<BackupEntry?> BackupFileAsync(Guid sessionId, BackupKind kind, string filePath,
        IReadOnlyDictionary<string, string>? extraState = null, string? key = null, CancellationToken ct = default);

    Task MarkAppliedAsync(Guid entryId, IReadOnlyDictionary<string, string>? appliedState = null, CancellationToken ct = default);
    Task MarkFailedAsync(Guid entryId, string error, CancellationToken ct = default);

    Task<RestoreReport> RestoreSessionAsync(Guid sessionId, Func<BackupEntry, bool>? filter = null, CancellationToken ct = default);
    Task<RestoreReport> RestoreAllAsync(Func<BackupEntry, bool>? filter = null, CancellationToken ct = default);

    /// <summary>Dosya yedeğini hedefine geri kopyalar (hash doğrulaması + geri yükleme öncesi güvenlik kopyası).</summary>
    Task RestoreFileFromBackupAsync(BackupEntry entry, CancellationToken ct = default);

    IReadOnlyList<BackupSession> GetSessions();
    IReadOnlyList<BackupSession> GetUnrestoredSessions();
    Task PruneHistoryAsync(TimeSpan olderThan, CancellationToken ct = default);
}

public interface IAntiCheatGuard
{
    bool IsProtectedProcess(string processNameOrPath);
    bool IsCriticalSystemProcess(string processName);
    bool IsProtectedService(string serviceName);
    bool IsProtectedPath(string path);
    bool IsProtectedDomain(string domain);
    bool IsProtectedEtwSession(string sessionName);
    bool IsAllowedConfigFile(string path, out string reason);
}

public interface IServiceTweaker
{
    Task<TweakResult> StopAndDisableAsync(Guid sessionId, string serviceName, CancellationToken ct);
}

public interface IRegistryTweaker
{
    /// <summary>Katalogdaki ayarı (Id ile) yedek alarak uygular. Katalog dışı Id reddedilir.</summary>
    Task<TweakResult> ApplyAsync(Guid sessionId, string tweakId, CancellationToken ct);
}

public interface IScheduledTaskTweaker
{
    Task<TweakResult> DisableAsync(Guid sessionId, string taskPath, CancellationToken ct);
}

public interface IProcessTweaker
{
    IReadOnlyList<RunningProcessInfo> FindProcesses(string processName);
    Task<IReadOnlyList<TweakResult>> CloseBackgroundProcessesAsync(Guid sessionId, IEnumerable<string> processNames, bool relaunchLater, CancellationToken ct);
    Task<TweakResult> ApplyHelperPolicyAsync(Guid sessionId, RunningProcessInfo process, HelperProcessPolicy policy, CancellationToken ct);
    Task<TweakResult> TuneGameProcessAsync(Guid sessionId, int processId, bool highPriority, AffinityMode affinity, long customMask, CancellationToken ct);
    /// <summary>
    /// Oyunu yükseltilmemiş (normal kullanıcı) bağlamında başlatır. Hedef, var olan bir .exe ya da izin verilen
    /// bir launcher adresi (steam://, com.epicgames.launcher://, uplay://) olmalıdır.
    /// </summary>
    void LaunchUnelevated(string target);
}

public interface IConfigTelemetryPatcher
{
    ConfigPatchPlan BuildPlan(string configDirectory, IEnumerable<string> ruleSetIds);
    Task<IReadOnlyList<TweakResult>> ApplyAsync(Guid sessionId, ConfigPatchPlan plan, bool makeReadOnly, CancellationToken ct);
}

public interface INetworkBlocker
{
    Task<IReadOnlyList<TweakResult>> BlockAsync(Guid sessionId, IReadOnlyList<string> domains, NetworkBlockMethod method, CancellationToken ct);
    /// <summary>Uygulamanın eklediği TÜM hosts satırlarını ve firewall kurallarını kaldırır (online oyun bağlantı sorunu için).</summary>
    Task<RestoreReport> EmergencyUnblockAllAsync(CancellationToken ct);
}

public interface IPowerPlanManager
{
    Task<TweakResult> SwitchToHighPerformanceAsync(Guid sessionId, CancellationToken ct);
}

public interface IEtwSessionManager
{
    Task<TweakResult> StopSessionAsync(Guid sessionId, string sessionName, CancellationToken ct);
}

public sealed class GameProcessEventArgs(GameProfile profile, int processId, bool isPrimary = true, bool isFirst = true) : EventArgs
{
    public GameProfile Profile { get; } = profile;
    public int ProcessId { get; } = processId;
    /// <summary>Süreç, profildeki asıl exe yolu ile eşleşti (öncelik/affinity yalnızca buna uygulanır).</summary>
    public bool IsPrimary { get; } = isPrimary;
    /// <summary>Profil için çalışan ilk süreç (oyun "başladı").</summary>
    public bool IsFirst { get; } = isFirst;
}

/// <summary>Oyun görsellerini yerel launcher önbelleklerinden bulur ve kullanıcı görsellerini yönetir. Ağa erişmez.</summary>
public interface IGameArtworkProvider
{
    GameArtwork Resolve(DiscoveredGame game);

    /// <summary>Kullanıcının seçtiği resmi uygulamanın veri klasörüne kopyalar ve oyun için varsayılan yapar.</summary>
    void SetCustom(string sourceId, string imagePath);

    /// <summary>Elle seçilen görseli kaldırır; otomatik bulunan görsele dönülür.</summary>
    void ClearCustom(string sourceId);
}

/// <summary>
/// GitHub Release'leri üzerinden kendini güncelleme. Yalnızca tek dosyalık (single-file) exe güncellenebilir;
/// indirilen dosya, GitHub'ın verdiği SHA-256 özetiyle doğrulanmadan hiçbir şey değiştirilmez.
/// </summary>
public interface IUpdateService
{
    Version CurrentVersion { get; }
    string ReleasesPageUrl { get; }

    /// <summary>Bu çalıştırma kendini güncelleyebilir mi? Değilse <see cref="SelfUpdateBlockReason"/> nedenini söyler.</summary>
    bool CanSelfUpdate { get; }
    string? SelfUpdateBlockReason { get; }

    Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default);

    /// <summary>Yeni exe'yi indirir, boyutunu ve SHA-256 özetini doğrular; doğrulanmış dosyanın yolunu döndürür.</summary>
    Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Çalışan exe'yi doğrulanmış yeni dosyayla değiştirir (eski dosya ".old" olarak yeniden adlandırılır).
    /// Hata olursa eski dosya geri konur. Döndürülen yol yeniden başlatılacak exe'dir.
    /// </summary>
    string ReplaceRunningExecutable(string verifiedNewExe);

    /// <summary>Önceki güncellemeden kalan ".old" dosyasını ve indirme artıklarını temizler.</summary>
    void CleanupAfterUpdate();
}

public interface IGameLibraryScanner
{
    /// <summary>Steam, Epic, GOG ve Ubisoft kütüphanelerindeki kurulu oyunları bulur.</summary>
    Task<IReadOnlyList<DiscoveredGame>> ScanAsync(CancellationToken ct = default);

    /// <summary>Kullanıcının elle seçtiği exe'yi analiz eder (motor, anti-cheat, yardımcı süreçler).</summary>
    DiscoveredGame AnalyzeExecutable(string executablePath);
}

public interface IProcessWatcher : IDisposable
{
    event EventHandler<GameProcessEventArgs>? GameStarted;
    event EventHandler<GameProcessEventArgs>? GameExited;
    void Start(Func<IReadOnlyList<GameProfile>> profilesProvider, TimeSpan interval);
    void Stop();
}

public interface ISettingsStore
{
    AppSettings Current { get; }
    Task SaveAsync(CancellationToken ct = default);
    event EventHandler? SettingsChanged;
}

public interface IProfileRepository
{
    IReadOnlyList<GameProfile> GetAll();
    Task SaveAllAsync(IEnumerable<GameProfile> profiles, CancellationToken ct = default);
}

public interface ITelemetryRuleRepository
{
    IReadOnlyList<TelemetryRuleSet> GetAll();
}
