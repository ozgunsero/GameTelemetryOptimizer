using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameOptimizer.App.Services;
using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.App.ViewModels;

/// <summary>Profiller ve Etkinlik sayfalarının ortak modeli: profil düzenleme, geri alma, günlük.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxLogLines = 500;

    private readonly IProfileRepository _profiles;
    private readonly OptimizationEngine _engine;
    private readonly GameSessionCoordinator _coordinator;
    private readonly IStateBackupManager _backup;
    private readonly IDialogService _dialogs;
    private readonly IAppLogger _log;
    private readonly SynchronizationContext? _ui;

    public MainViewModel(IProfileRepository profiles, OptimizationEngine engine, GameSessionCoordinator coordinator,
        IStateBackupManager backup, IDialogService dialogs, IAppLogger log, SettingsViewModel settings,
        GeneralOptimizationViewModel general)
    {
        General = general;
        _profiles = profiles;
        _engine = engine;
        _coordinator = coordinator;
        _backup = backup;
        _dialogs = dialogs;
        _log = log;
        _ui = SynchronizationContext.Current;
        Settings = settings;

        foreach (var p in profiles.GetAll()) Profiles.Add(new ProfileViewModel(p));
        SelectedProfile = Profiles.FirstOrDefault();

        _log.Logged += (_, e) => OnUi(() =>
        {
            LogLines.Insert(0, e.ToString()); // en yeni üstte
            while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(LogLines.Count - 1);
        });
        _coordinator.ActiveSessionsChanged += (_, _) => OnUi(RefreshStatus);
        _backup.StateChanged += (_, _) => OnUi(RefreshStatus);
        _coordinator.Notification += (_, msg) => OnUi(() => StatusText = msg);
        Settings.Saved += (_, _) => _coordinator.Restart();

        RefreshStatus();
    }

    public SettingsViewModel Settings { get; }
    /// <summary>Başlık çubuğundaki "Genel optimizasyon etkin" rozeti için.</summary>
    public GeneralOptimizationViewModel General { get; }
    public ObservableCollection<ProfileViewModel> Profiles { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public ObservableCollection<string> UnrestoredSessions { get; } = [];

    public IReadOnlyList<string> SuggestedHelpers => KnownTargets.SuggestedHelperProcesses;
    public IReadOnlyList<string> SuggestedBackground => KnownTargets.SuggestedBackgroundProcesses;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(RemoveProfileCommand), nameof(LaunchGameCommand), nameof(PreviewConfigPatchCommand),
        nameof(RestoreProfileConfigsCommand))]
    private ProfileViewModel? _selectedProfile;

    [ObservableProperty] private string _statusText = "Hazır";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _selectedSuggestedHelper;
    [ObservableProperty] private string? _selectedSuggestedBackground;

    public bool HasSelection => SelectedProfile is not null;
    public int ActiveGameCount => _coordinator.ActiveSessions.Count;
    public bool HasActiveGameSessions => _coordinator.HasActiveSessions;
    public bool HasUnrestored => UnrestoredSessions.Count > 0;

    // ===================================================================== kütüphane ile eşleştirme

    /// <summary>Taramada bulunan oyuna ait profili bulur (kaynak kimliği, exe yolu veya kurulum klasörü ile).</summary>
    public ProfileViewModel? FindProfileFor(DiscoveredGame game) =>
        Profiles.FirstOrDefault(p => p.Model.SourceId == game.SourceId) ??
        Profiles.FirstOrDefault(p =>
            (game.ExecutablePath is not null &&
             string.Equals(p.Model.ExecutablePath, game.ExecutablePath, StringComparison.OrdinalIgnoreCase)) ||
            (p.Model.InstallDirectory is not null &&
             string.Equals(p.Model.InstallDirectory.TrimEnd('\\'), game.InstallDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));

    public ProfileViewModel GetOrCreateProfile(DiscoveredGame game, out bool created)
    {
        var existing = FindProfileFor(game);
        if (existing is not null)
        {
            GameProfileFactory.Update(existing.Model, game);
            existing.Refresh();
            created = false;
            return existing;
        }

        var vm = new ProfileViewModel(GameProfileFactory.Create(game));
        Profiles.Add(vm);
        created = true;
        return vm;
    }

    // ===================================================================== profiller

    [RelayCommand]
    private void AddProfile()
    {
        var vm = new ProfileViewModel(new GameProfile());
        Profiles.Add(vm);
        SelectedProfile = vm;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task RemoveProfileAsync()
    {
        if (SelectedProfile is null) return;
        if (!await _dialogs.ConfirmAsync("Profili Sil", $"'{SelectedProfile.Name}' profili silinsin mi? (Yedekler korunur.)", "Sil", warning: true))
            return;
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.FirstOrDefault();
        await SaveProfilesAsync();
    }

    [RelayCommand]
    public async Task SaveProfilesAsync()
    {
        await _profiles.SaveAllAsync(Profiles.Select(p => p.Model));
        StatusText = "Profiller kaydedildi.";
        _coordinator.Restart();
    }

    [RelayCommand]
    private void BrowseExecutable()
    {
        if (SelectedProfile is null) return;
        var path = _dialogs.PickExecutable(SelectedProfile.ExecutablePath);
        if (path is not null) SelectedProfile.ExecutablePath = path;
    }

    [RelayCommand]
    private void BrowseInstallDirectory()
    {
        if (SelectedProfile is null) return;
        var path = _dialogs.PickFolder(SelectedProfile.InstallDirectory);
        if (path is not null) SelectedProfile.InstallDirectory = path;
    }

    [RelayCommand]
    private void BrowseConfigDirectory()
    {
        if (SelectedProfile is null) return;
        var initial = SelectedProfile.ConfigDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var path = _dialogs.PickFolder(initial);
        if (path is not null) SelectedProfile.ConfigDirectory = path;
    }

    [RelayCommand]
    private void AddSuggestedHelper()
    {
        if (SelectedProfile is not null && SelectedSuggestedHelper is not null) SelectedProfile.AddHelper(SelectedSuggestedHelper);
    }

    [RelayCommand]
    private void AddSuggestedBackground()
    {
        if (SelectedProfile is not null && SelectedSuggestedBackground is not null) SelectedProfile.AddBackground(SelectedSuggestedBackground);
    }

    // ===================================================================== oyun

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task LaunchGameAsync() => RunBusyAsync("Oyun başlatılıyor", async () =>
    {
        var p = SelectedProfile!;
        await _profiles.SaveAllAsync(Profiles.Select(x => x.Model));
        var report = await _coordinator.LaunchGameAsync(p.Model);
        if (report is not null)
            _dialogs.Notify(p.Name, $"{report.AppliedCount} değişiklik uygulandı; oyun kapanınca geri alınacak.", NotifyKind.Success);
    });

    // ===================================================================== standart / geri alma

    [RelayCommand]
    private Task RestoreAllAsync() => RunBusyAsync("Varsayılanlara dönülüyor", async () =>
    {
        if (!await _dialogs.ConfirmAsync("Varsayılanlara Geri Dön",
                "Uygulamanın yaptığı TÜM değişiklikler (servisler, görevler, yapılandırma dosyaları, hosts/firewall, güç planı) " +
                "yedekten geri alınacak.", "Geri Al", warning: true)) return;
        var report = await _engine.RestoreAllAsync();
        if (report.Success) _dialogs.Notify("Geri alındı", $"{report.Restored} değişiklik geri alındı.", NotifyKind.Success);
        else await _dialogs.ErrorAsync("Geri Alma (kısmi)", report.ToString());
    });

    [RelayCommand]
    private Task EmergencyNetworkRestoreAsync() => RunBusyAsync("Ağ engelleri kaldırılıyor", async () =>
    {
        var report = await _engine.EmergencyNetworkRestoreAsync();
        await _dialogs.InfoAsync("Ağ Geri Alındı", "Tüm hosts satırları ve firewall kuralları kaldırıldı.\n\n" + report);
    });

    // ===================================================================== gelişmiş: yapılandırma yaması

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task PreviewConfigPatchAsync() => RunBusyAsync("Yapılandırma taranıyor", async () =>
    {
        var p = SelectedProfile!.Model;
        var plan = _engine.PreviewConfigPatch(p);

        var sb = new StringBuilder();
        if (plan.IsEmpty) sb.AppendLine("Değiştirilecek bayrak bulunamadı (zaten uygulanmış veya dosya yok).");
        else
        {
            sb.AppendLine($"{plan.Changes.Count} değişiklik planlandı:");
            foreach (var c in plan.Changes) sb.AppendLine($" • {c}");
        }
        if (plan.Warnings.Count > 0)
        {
            sb.AppendLine().AppendLine("Uyarılar:");
            foreach (var w in plan.Warnings) sb.AppendLine($" ! {w}");
        }

        if (plan.IsEmpty)
        {
            await _dialogs.InfoAsync("Yapılandırma Önizleme", sb.ToString());
            return;
        }

        sb.AppendLine().Append("Orijinal dosyalar yedeklenecek.");
        if (!await _dialogs.ConfirmAsync("Yapılandırma Önizleme", sb.ToString(), "Uygula", warning: true)) return;

        var results = await _engine.ApplyConfigPatchAsync(p, plan);
        await _dialogs.InfoAsync("Yapılandırma Yaması", string.Join(Environment.NewLine, results));
    });

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task RestoreProfileConfigsAsync() => RunBusyAsync("Yapılandırma geri yükleniyor", async () =>
    {
        var report = await _engine.RestoreProfileConfigsAsync(SelectedProfile!.Model.Id);
        await _dialogs.InfoAsync("Orijinal Yapılandırma", report.Restored + report.Failed == 0 ? "Geri yüklenecek yama yok." : report.ToString());
    });

    // ===================================================================== yardımcılar

    /// <summary>Aktif oyun oturumu varsa kullanıcıya sorar ve isterse geri alır. Hata olsa bile çıkışı engellemez.</summary>
    public async Task ConfirmAndRestoreOnExitAsync()
    {
        if (!_coordinator.HasActiveSessions) return;
        if (!await _dialogs.ConfirmAsync("Çıkış", "Aktif oyun oturumu var. Çıkmadan önce değişiklikler geri alınsın mı?\n\n" +
                                                  "(Vazgeç: değişiklikler kalır, bir sonraki açılışta geri alma önerilir.)", "Geri Al ve Çık"))
            return;
        try
        {
            StatusText = "Çıkmadan önce değişiklikler geri alınıyor…";
            await _coordinator.EndAllSessionsAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Çıkışta geri alma başarısız.", ex);
            await _dialogs.ErrorAsync("Geri alma", ex.Message + "\n\nDeğişiklikler kayıtlı; bir sonraki açılışta geri alma önerilecek.");
        }
    }

    private void RefreshStatus()
    {
        UnrestoredSessions.Clear();
        foreach (var s in _backup.GetUnrestoredSessions().OrderByDescending(s => s.StartedAt))
        {
            var pending = s.Entries.Count(e => BackupKinds.NeedsRestore(e.Status));
            UnrestoredSessions.Add($"{s.StartedAt:dd.MM HH:mm}   {KindName(s.Kind)}   {s.Label}   ({pending} değişiklik)");
        }
        OnPropertyChanged(nameof(ActiveGameCount));
        OnPropertyChanged(nameof(HasUnrestored));
    }

    private static string KindName(SessionKind k) => k switch
    {
        SessionKind.GameSession => "Oyun oturumu",
        SessionKind.Manual or SessionKind.General => "Genel optimizasyon",
        _ => "Kalıcı .ini yaması",
    };

    private async Task RunBusyAsync(string label, Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusText = label + "…";
        try
        {
            await action();
            if (StatusText == label + "…") StatusText = "Hazır";
        }
        catch (AdvancedModeDisabledException ex)
        {
            await _dialogs.ErrorAsync("Gelişmiş Mod Kapalı", ex.Message);
            StatusText = "Hazır";
        }
        catch (Exception ex)
        {
            _log.Error(label + " başarısız.", ex);
            await _dialogs.ErrorAsync("Hata", ex.Message);
            StatusText = "Hata: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnUi(Action action)
    {
        if (_ui is null || SynchronizationContext.Current == _ui) action();
        else _ui.Post(_ => action(), null);
    }
}
