using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Application;

public sealed class AdvancedModeDisabledException()
    : InvalidOperationException("Gelişmiş mod kapalı. Bu işlem için Ayarlar'dan Gelişmiş Mod'u etkinleştirin.");

/// <summary>
/// Optimizasyon motoru: profili aktif moda göre uygular, oturumları geri alır.
///
/// ÇİFT KAPI: Gelişmiş katmandaki hiçbir işlem, <see cref="AppSettings.AdvancedModeEnabled"/> false iken
/// çalışmaz — profilde gelişmiş seçenekler işaretli olsa bile. UI'da gizlemek tek başına güvenlik sayılmaz;
/// kontrol burada, iş mantığında da yapılır.
/// </summary>
public sealed class OptimizationEngine(
    IStateBackupManager backup,
    ISettingsStore settings,
    IServiceTweaker services,
    IScheduledTaskTweaker tasks,
    IProcessTweaker processes,
    IConfigTelemetryPatcher configPatcher,
    INetworkBlocker network,
    IPowerPlanManager power,
    IEtwSessionManager etw,
    IRegistryTweaker registry,
    IAppLogger log) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    public OptimizationMode CurrentMode => settings.Current.CurrentMode;

    // ======================================================================= oyun oturumu

    /// <summary>Oyun başlarken (veya uygulama oyunu başlatmadan hemen önce) profili uygular.</summary>
    public async Task<SessionReport> StartGameSessionAsync(GameProfile profile, int? gameProcessId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mode = CurrentMode;
            var session = await backup.BeginSessionAsync(SessionKind.GameSession, profile.Name, profile.Id, mode, ct).ConfigureAwait(false);
            var report = new SessionReport(session.Id, mode);

            await ApplyStandardLayerAsync(session.Id, profile, report, ct).ConfigureAwait(false);

            if (mode == OptimizationMode.Advanced)
            {
                await ApplyAdvancedLayerAsync(session.Id, profile, report, ct).ConfigureAwait(false);
                if (gameProcessId is { } pid)
                    report.Add(await TuneGameProcessCoreAsync(session.Id, profile, pid, ct).ConfigureAwait(false));
            }
            else if (profile.HasAnyAdvancedOption)
            {
                report.Add(TweakResult.Skipped("Gelişmiş katman", "Gelişmiş mod kapalı — profildeki gelişmiş seçenekler yok sayıldı"));
            }

            log.Info($"Profil uygulandı: {profile.Name}. {report.AppliedCount} değişiklik, {report.FailedCount} hata.");
            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Uygulama tarafından başlatılan oyunun PID'si sonradan algılandığında öncelik/affinity uygular.</summary>
    public async Task<TweakResult> AttachGameProcessAsync(Guid sessionId, GameProfile profile, int processId, CancellationToken ct = default)
    {
        if (CurrentMode != OptimizationMode.Advanced)
            return TweakResult.Skipped($"PID {processId}", "Gelişmiş mod kapalı");
        return await TuneGameProcessCoreAsync(sessionId, profile, processId, ct).ConfigureAwait(false);
    }

    /// <summary>Oyun kapandığında: servisler, güç planı, ağ kuralları ve (gerekirse) yapılandırmalar geri yüklenir.</summary>
    public async Task<RestoreReport> EndGameSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        var report = await backup.RestoreSessionAsync(sessionId, null, ct).ConfigureAwait(false);
        log.Info($"Oyun oturumu geri alındı: {report.Restored} başarılı, {report.Failed} hata.");
        return report;
    }

    // ======================================================================= katmanlar

    private async Task ApplyStandardLayerAsync(Guid sessionId, GameProfile profile, SessionReport report, CancellationToken ct)
    {
        if (profile.StopTelemetryServices)
            foreach (var svc in KnownTargets.TelemetryServices)
                report.Add(await services.StopAndDisableAsync(sessionId, svc, ct).ConfigureAwait(false));

        if (profile.DisableCeipTasks)
            foreach (var task in KnownTargets.CeipScheduledTasks)
                report.Add(await tasks.DisableAsync(sessionId, task, ct).ConfigureAwait(false));

        if (profile.BackgroundProcessesToClose.Count > 0)
            report.AddRange(await processes.CloseBackgroundProcessesAsync(sessionId, profile.BackgroundProcessesToClose,
                profile.RelaunchBackgroundProcesses, ct).ConfigureAwait(false));

        // Yardımcı süreç (crash reporter) politikası oturum boyunca HelperProcessMonitor tarafından uygulanır.
    }

    private async Task ApplyAdvancedLayerAsync(Guid sessionId, GameProfile profile, SessionReport report, CancellationToken ct)
    {
        EnsureAdvanced();
        var adv = profile.Advanced;
        var s = settings.Current;

        if (adv.SwitchToHighPerformancePlan)
            report.Add(await power.SwitchToHighPerformanceAsync(sessionId, ct).ConfigureAwait(false));

        if (adv.StopEtwSessions)
        {
            if (s.ApprovedEtwSessions.Count == 0)
                report.Add(TweakResult.Skipped("ETW", "Ayarlarda onaylı ETW oturumu yok"));
            foreach (var name in s.ApprovedEtwSessions)
                report.Add(await etw.StopSessionAsync(sessionId, name, ct).ConfigureAwait(false));
        }

        if (adv.BlockAnalyticsDomains)
            report.AddRange(await network.BlockAsync(sessionId, s.ApprovedBlockDomains, s.BlockMethod, ct).ConfigureAwait(false));

        if (adv.PatchConfigTelemetryFlags)
        {
            if (string.IsNullOrWhiteSpace(profile.ConfigDirectory))
            {
                report.Add(TweakResult.Skipped("Yapılandırma", "Profilde yapılandırma klasörü tanımlı değil"));
            }
            else
            {
                // Oyun bu dosyaları açılışta okur. Oyun dışarıdan başlatıldıysa yama bir SONRAKİ açılışta etkili olur;
                // "Oyunu Başlat" ile başlatıldığında oyundan önce uygulanır.
                var targetSessionId = adv.RestoreConfigsOnGameExit
                    ? sessionId
                    : (await GetOrCreatePersistentConfigSessionAsync(profile, ct).ConfigureAwait(false)).Id;
                var plan = configPatcher.BuildPlan(profile.ConfigDirectory, adv.RuleSetIds);
                foreach (var w in plan.Warnings) report.Add(TweakResult.Skipped("Yapılandırma", w));
                if (!plan.IsEmpty)
                    report.AddRange(await configPatcher.ApplyAsync(targetSessionId, plan, adv.MakePatchedConfigsReadOnly, ct).ConfigureAwait(false));
            }
        }
    }

    private Task<TweakResult> TuneGameProcessCoreAsync(Guid sessionId, GameProfile profile, int pid, CancellationToken ct)
    {
        EnsureAdvanced();
        var adv = profile.Advanced;
        if (!adv.SetHighPriority && adv.Affinity == AffinityMode.AllCores)
            return Task.FromResult(TweakResult.Skipped($"PID {pid}", "Öncelik/affinity seçilmedi"));
        return processes.TuneGameProcessAsync(sessionId, pid, adv.SetHighPriority, adv.Affinity, adv.CustomAffinityMask, ct);
    }

    // ======================================================================= genel (sistem geneli) optimizasyon

    private static bool IsGeneralSession(BackupSession s) => s.Kind is SessionKind.General or SessionKind.Manual;

    /// <summary>
    /// Oyundan bağımsız genel optimizasyon. Oyun oturumlarından farklı olarak oyun kapanınca geri ALINMAZ;
    /// <see cref="RevertGeneralOptimizationAsync"/> veya Varsayılanlara Geri Dön ile geri alınır.
    /// Tekrar uygulanırsa yalnızca henüz değiştirilmemiş öğeler eklenir (orijinal durumlar korunur).
    /// </summary>
    public async Task<SessionReport> ApplyGeneralOptimizationAsync(GeneralOptimizationOptions o, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mode = CurrentMode;
            var session = await backup.BeginSessionAsync(SessionKind.General, "Genel optimizasyon", null, mode, ct).ConfigureAwait(false);
            var report = new SessionReport(session.Id, mode);

            // --- Standart katman ---
            if (o.StopTelemetryServices)
                foreach (var svc in KnownTargets.TelemetryServices)
                    report.Add(await services.StopAndDisableAsync(session.Id, svc, ct).ConfigureAwait(false));

            if (o.DisableCeipTasks)
                foreach (var task in KnownTargets.CeipScheduledTasks)
                    report.Add(await tasks.DisableAsync(session.Id, task, ct).ConfigureAwait(false));

            foreach (var tweak in KnownTargets.RegistryTweaks.Where(t => IsSelected(o, t.Group)))
                report.Add(await registry.ApplyAsync(session.Id, tweak.Id, ct).ConfigureAwait(false));

            if (o.CloseBackgroundApps && o.BackgroundApps.Count > 0)
                report.AddRange(await processes.CloseBackgroundProcessesAsync(session.Id, o.BackgroundApps,
                    o.RelaunchBackgroundAppsOnRevert, ct).ConfigureAwait(false));

            // --- Gelişmiş katman (çift kapı) ---
            if (mode == OptimizationMode.Advanced)
            {
                var s = settings.Current;
                if (o.SwitchToHighPerformancePlan)
                    report.Add(await power.SwitchToHighPerformanceAsync(session.Id, ct).ConfigureAwait(false));
                if (o.StopEtwSessions)
                {
                    if (s.ApprovedEtwSessions.Count == 0) report.Add(TweakResult.Skipped("ETW", "Ayarlarda onaylı ETW oturumu yok"));
                    foreach (var name in s.ApprovedEtwSessions)
                        report.Add(await etw.StopSessionAsync(session.Id, name, ct).ConfigureAwait(false));
                }
                if (o.BlockAnalyticsDomains)
                    report.AddRange(await network.BlockAsync(session.Id, s.ApprovedBlockDomains, s.BlockMethod, ct).ConfigureAwait(false));
            }
            else if (o.HasAnyAdvancedOption)
            {
                report.Add(TweakResult.Skipped("Gelişmiş katman", "Gelişmiş mod kapalı — gelişmiş seçenekler yok sayıldı"));
            }

            log.Info($"Genel optimizasyon uygulandı: {report.AppliedCount} değişiklik, {report.FailedCount} hata.");
            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsSelected(GeneralOptimizationOptions o, RegistryTweakGroup group) => group switch
    {
        RegistryTweakGroup.Privacy => o.ApplyPrivacySettings,
        RegistryTweakGroup.GameMode => o.EnableGameMode,
        RegistryTweakGroup.GameDvr => o.DisableGameDvr,
        _ => false,
    };

    /// <summary>Yalnızca genel optimizasyonun değişikliklerini geri alır (oyun oturumları ve .ini yamaları etkilenmez).</summary>
    public async Task<RestoreReport> RevertGeneralOptimizationAsync(CancellationToken ct = default)
    {
        var report = new RestoreReport();
        foreach (var s in backup.GetUnrestoredSessions().Where(IsGeneralSession).OrderByDescending(s => s.StartedAt))
            report.Merge(await backup.RestoreSessionAsync(s.Id, null, ct).ConfigureAwait(false));
        log.Info($"Genel optimizasyon geri alındı: {report.Restored} başarılı, {report.Failed} hata.");
        return report;
    }

    public GeneralOptimizationStatus GetGeneralOptimizationStatus()
    {
        var sessions = backup.GetUnrestoredSessions().Where(IsGeneralSession).ToList();
        var active = sessions.SelectMany(s => s.Entries).Count(e => e.Status is BackupStatus.Applied or BackupStatus.Pending);
        return new GeneralOptimizationStatus(active > 0, active, sessions.Count == 0 ? null : sessions.Min(s => s.StartedAt));
    }

    /// <summary>Gelişmiş: yapılandırma yaması önizlemesi (dosyalara dokunmaz).</summary>
    public ConfigPatchPlan PreviewConfigPatch(GameProfile profile)
    {
        EnsureAdvanced();
        if (string.IsNullOrWhiteSpace(profile.ConfigDirectory))
            return new ConfigPatchPlan([], ["Profilde yapılandırma klasörü tanımlı değil."]);
        return configPatcher.BuildPlan(profile.ConfigDirectory, profile.Advanced.RuleSetIds);
    }

    /// <summary>Gelişmiş: onaylanmış planı kalıcı yapılandırma oturumuna uygular.</summary>
    public async Task<IReadOnlyList<TweakResult>> ApplyConfigPatchAsync(GameProfile profile, ConfigPatchPlan plan, CancellationToken ct = default)
    {
        EnsureAdvanced();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await GetOrCreatePersistentConfigSessionAsync(profile, ct).ConfigureAwait(false);
            return await configPatcher.ApplyAsync(session.Id, plan, profile.Advanced.MakePatchedConfigsReadOnly, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Bir profilin orijinal .ini/.cfg dosyalarını tek tıkla geri yükler.</summary>
    public async Task<RestoreReport> RestoreProfileConfigsAsync(Guid profileId, CancellationToken ct = default)
    {
        var report = new RestoreReport();
        foreach (var s in backup.GetUnrestoredSessions().Where(s => s.ProfileId == profileId))
            report.Merge(await backup.RestoreSessionAsync(s.Id, e => e.Kind == BackupKind.ConfigFile, ct).ConfigureAwait(false));
        return report;
    }

    /// <summary>"Varsayılanlara Geri Dön": tüm oturumlardaki tüm değişiklikler (LIFO).</summary>
    public Task<RestoreReport> RestoreAllAsync(CancellationToken ct = default) => backup.RestoreAllAsync(null, ct);

    /// <summary>Gelişmiş mod kapatılırken: gelişmiş katmana ait tüm aktif değişiklikleri geri alır.</summary>
    public Task<RestoreReport> RestoreAdvancedChangesAsync(CancellationToken ct = default) =>
        backup.RestoreAllAsync(e => BackupKinds.IsAdvanced(e.Kind), ct);

    /// <summary>Online oyunda bağlantı sorunu: tüm hosts/firewall engellerini anında kaldırır.</summary>
    public Task<RestoreReport> EmergencyNetworkRestoreAsync(CancellationToken ct = default) => network.EmergencyUnblockAllAsync(ct);

    public bool HasActiveAdvancedChanges() =>
        backup.GetUnrestoredSessions().SelectMany(s => s.Entries)
            .Any(e => BackupKinds.NeedsRestore(e.Status) && BackupKinds.IsAdvanced(e.Kind));

    private async Task<BackupSession> GetOrCreatePersistentConfigSessionAsync(GameProfile profile, CancellationToken ct) =>
        backup.FindOpenSession(SessionKind.PersistentConfig, profile.Id)
        ?? await backup.BeginSessionAsync(SessionKind.PersistentConfig, $"Yapılandırma yaması: {profile.Name}", profile.Id,
            OptimizationMode.Advanced, ct).ConfigureAwait(false);

    private void EnsureAdvanced()
    {
        if (!settings.Current.AdvancedModeEnabled) throw new AdvancedModeDisabledException();
    }
}
