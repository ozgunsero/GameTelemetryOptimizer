using System.Collections.Concurrent;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Application;

public sealed record ActiveGameSession(Guid SessionId, GameProfile Profile, int? ProcessId, DateTimeOffset StartedAt);

/// <summary>
/// Oyun yaÅŸam dÃ¶ngÃ¼sÃ¼ otomasyonu:
///  - Oyun algÄ±lanÄ±nca (veya "Oyunu BaÅŸlat" ile) profil aktif moda gÃ¶re uygulanÄ±r,
///  - Oyun kapanÄ±nca kÄ±sa bir bekleme sÃ¼resinden sonra (launcher'larÄ±n exe'yi yeniden baÅŸlatmasÄ±na karÅŸÄ±)
///    oturumdaki her ÅŸey geri alÄ±nÄ±r.
/// </summary>
public sealed class GameSessionCoordinator : IDisposable
{
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromMinutes(5) /* launcher güncellemesi zaman alabilir */;

    private readonly IProcessWatcher _watcher;
    private readonly OptimizationEngine _engine;
    private readonly HelperProcessMonitor _helpers;
    private readonly IProfileRepository _profiles;
    private readonly ISettingsStore _settings;
    private readonly IProcessTweaker _processes;
    private readonly IAppLogger _log;

    private readonly ConcurrentDictionary<Guid, ActiveGameSession> _active = new();      // profil Id â†’ oturum
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _pendingEnds = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public GameSessionCoordinator(IProcessWatcher watcher, OptimizationEngine engine, HelperProcessMonitor helpers,
        IProfileRepository profiles, ISettingsStore settings, IProcessTweaker processes, IAppLogger log)
    {
        _watcher = watcher;
        _engine = engine;
        _helpers = helpers;
        _profiles = profiles;
        _settings = settings;
        _processes = processes;
        _log = log;
        _watcher.GameStarted += (_, e) => _ = OnGameStartedAsync(e);
        _watcher.GameExited += (_, e) => _ = OnGameExitedAsync(e);
    }

    public event EventHandler? ActiveSessionsChanged;
    public event EventHandler<string>? Notification;

    public IReadOnlyCollection<ActiveGameSession> ActiveSessions => _active.Values.ToList();
    public bool HasActiveSessions => !_active.IsEmpty;
    public bool IsActive(Guid profileId) => _active.ContainsKey(profileId);

    private TimeSpan Interval => TimeSpan.FromMilliseconds(Math.Clamp(_settings.Current.WatchIntervalMs, 500, 30000));

    public void Start() => _watcher.Start(GetWatchedProfiles, Interval);

    public void Restart()
    {
        _watcher.Stop();
        Start();
    }

    private IReadOnlyList<GameProfile> GetWatchedProfiles()
    {
        var autoApply = _settings.Current.AutoApplyProfiles;
        return _profiles.GetAll().Where(p => (autoApply && p.AutoApply) || _active.ContainsKey(p.Id)).ToList();
    }

    /// <summary>Profili oyundan Ã–NCE uygular (yapÄ±landÄ±rma yamalarÄ± aÃ§Ä±lÄ±ÅŸta okunur), ardÄ±ndan oyunu normal kullanÄ±cÄ± olarak baÅŸlatÄ±r.</summary>
    public async Task<SessionReport?> LaunchGameAsync(GameProfile profile, CancellationToken ct = default)
    {
        // Launcher adresi varsa (Steam/Epic/Ubisoft) onunla baÅŸlat: DRM'li oyunlar exe doÄŸrudan aÃ§Ä±lÄ±nca
        // kendini launcher Ã¼zerinden yeniden baÅŸlatÄ±r ve izleme karÄ±ÅŸÄ±r.
        var target = !string.IsNullOrWhiteSpace(profile.LaunchUri) ? profile.LaunchUri : profile.ExecutablePath;
        if (string.IsNullOrWhiteSpace(profile.LaunchUri) && !File.Exists(profile.ExecutablePath))
            throw new FileNotFoundException("Oyun exe dosyasÄ± bulunamadÄ±.", profile.ExecutablePath);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        SessionReport report;
        try
        {
            if (_active.ContainsKey(profile.Id))
            {
                Notify($"{profile.Name} iÃ§in zaten aktif bir oturum var.");
                return null;
            }
            report = await _engine.StartGameSessionAsync(profile, null, ct).ConfigureAwait(false);
            _active[profile.Id] = new ActiveGameSession(report.SessionId, profile, null, DateTimeOffset.Now);
            _helpers.Start(report.SessionId, profile, Interval);
        }
        finally
        {
            _gate.Release();
        }
        RaiseChanged();

        try
        {
            _processes.LaunchUnelevated(target);
        }
        catch
        {
            // BaÅŸlatÄ±lamadÄ±ysa uygulanan deÄŸiÅŸiklikleri hemen geri al.
            await EndSessionAsync(profile.Id).ConfigureAwait(false);
            throw;
        }
        Notify($"{profile.Name} baÅŸlatÄ±lÄ±yor â€” telemetri ayarlarÄ± uygulandÄ± ({report.AppliedCount} deÄŸiÅŸiklik).");

        // Oyun hiÃ§ gÃ¶rÃ¼nmezse (baÅŸlatma iptal edildi vb.) oturumu geri al.
        // BilinÃ§li olarak 'ct'ye baÄŸlÄ± deÄŸil: Ã§aÄŸÄ±ran iptal etse bile yarÄ±m kalmÄ±ÅŸ oturum geri alÄ±nmalÄ±.
        _ = Task.Run(async () =>
        {
            await Task.Delay(LaunchTimeout, CancellationToken.None).ConfigureAwait(false);
            if (_active.TryGetValue(profile.Id, out var s) && s.SessionId == report.SessionId && s.ProcessId is null)
            {
                _log.Warn($"{profile.Name} {LaunchTimeout.TotalMinutes} dk iÃ§inde algÄ±lanmadÄ±; deÄŸiÅŸiklikler geri alÄ±nÄ±yor.");
                await EndSessionAsync(profile.Id).ConfigureAwait(false);
            }
        }, CancellationToken.None);

        return report;
    }

    private async Task OnGameStartedAsync(GameProcessEventArgs e)
    {
        try
        {
            // Launcher yeniden baÅŸlatmasÄ±: bekleyen geri almayÄ± iptal et.
            if (_pendingEnds.TryRemove(e.Profile.Id, out var pending))
            {
                pending.Cancel();
                pending.Dispose();
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_active.TryGetValue(e.Profile.Id, out var existing))
                {
                    // Oturum zaten var (uygulamadan baÅŸlatÄ±ldÄ± ya da oyunun ikinci sÃ¼reci): sÃ¼reci iliÅŸkilendir.
                    if (e.IsPrimary || existing.ProcessId is null)
                        _active[e.Profile.Id] = existing with { ProcessId = e.ProcessId };
                    if (e.IsPrimary)
                    {
                        var tune = await _engine.AttachGameProcessAsync(existing.SessionId, existing.Profile, e.ProcessId).ConfigureAwait(false);
                        _log.Info(tune.ToString());
                    }
                }
                else if (e.IsFirst && _settings.Current.AutoApplyProfiles && e.Profile.AutoApply)
                {
                    var report = await _engine.StartGameSessionAsync(e.Profile, e.IsPrimary ? e.ProcessId : null).ConfigureAwait(false);
                    _active[e.Profile.Id] = new ActiveGameSession(report.SessionId, e.Profile, e.ProcessId, DateTimeOffset.Now);
                    _helpers.Start(report.SessionId, e.Profile, Interval);
                    Notify($"{e.Profile.Name} algÄ±landÄ± â€” profil uygulandÄ± ({report.Mode}).");
                }
            }
            finally
            {
                _gate.Release();
            }
            RaiseChanged();
        }
        catch (Exception ex)
        {
            _log.Error($"Profil uygulanamadÄ±: {e.Profile.Name}", ex);
        }
    }

    private async Task OnGameExitedAsync(GameProcessEventArgs e)
    {
        // Ä°zleyici bu olayÄ± profilin SON sÃ¼reci kapandÄ±ÄŸÄ±nda Ã¼retir.
        if (!_active.ContainsKey(e.Profile.Id)) return;

        var cts = new CancellationTokenSource();
        if (_pendingEnds.TryRemove(e.Profile.Id, out var old)) { old.Cancel(); old.Dispose(); }
        _pendingEnds[e.Profile.Id] = cts;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _settings.Current.RestoreGraceSeconds)), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // oyun yeniden baÅŸladÄ±
        }

        _pendingEnds.TryRemove(e.Profile.Id, out _);
        cts.Dispose();
        await EndSessionAsync(e.Profile.Id).ConfigureAwait(false);
    }

    public async Task<RestoreReport?> EndSessionAsync(Guid profileId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_active.TryRemove(profileId, out var s)) return null;
            _helpers.Stop(s.SessionId);
            var report = await _engine.EndGameSessionAsync(s.SessionId).ConfigureAwait(false);
            Notify($"{s.Profile.Name} kapandÄ± â€” {report.Restored} deÄŸiÅŸiklik geri alÄ±ndÄ±" +
                   (report.Failed > 0 ? $", {report.Failed} HATA (gÃ¼nlÃ¼ÄŸe bakÄ±n)." : "."));
            return report;
        }
        catch (Exception ex)
        {
            _log.Error("Oturum geri alÄ±namadÄ±.", ex);
            return null;
        }
        finally
        {
            _gate.Release();
            RaiseChanged();
        }
    }

    /// <summary>Uygulama kapanÄ±rken tÃ¼m aktif oyun oturumlarÄ±nÄ± geri alÄ±r.</summary>
    public async Task EndAllSessionsAsync()
    {
        foreach (var id in _active.Keys.ToList()) await EndSessionAsync(id).ConfigureAwait(false);
    }

    private void Notify(string message)
    {
        _log.Info(message);
        Notification?.Invoke(this, message);
    }

    private void RaiseChanged() => ActiveSessionsChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _watcher.Dispose();
        _helpers.Dispose();
        foreach (var c in _pendingEnds.Values) c.Cancel();
        _gate.Dispose();
    }
}
