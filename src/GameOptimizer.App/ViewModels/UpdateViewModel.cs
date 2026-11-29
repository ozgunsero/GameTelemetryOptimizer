using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameOptimizer.App.Services;
using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.App.ViewModels;

/// <summary>
/// Kendini güncelleme akışı. Açılışta (ayar açıksa) arka planda denetler; yeni sürüm varsa ve izlenen bir oyun
/// oturumu yoksa indirir, doğrular, çalışan exe'yi değiştirir ve yeni sürümle yeniden başlar.
/// </summary>
public sealed partial class UpdateViewModel : ObservableObject
{
    private readonly IUpdateService _updates;
    private readonly ISettingsStore _store;
    private readonly GameSessionCoordinator _coordinator;
    private readonly IDialogService _dialogs;
    private readonly IAppLogger _log;
    private readonly SynchronizationContext? _ui;

    public UpdateViewModel(IUpdateService updates, ISettingsStore store, GameSessionCoordinator coordinator,
        IDialogService dialogs, IAppLogger log)
    {
        _updates = updates;
        _store = store;
        _coordinator = coordinator;
        _dialogs = dialogs;
        _log = log;
        _ui = SynchronizationContext.Current;
        _statusText = updates.CanSelfUpdate ? "Henüz denetlenmedi." : updates.SelfUpdateBlockReason ?? "";
    }

    public string CurrentVersion => "v" + _updates.CurrentVersion.ToString(3);
    public bool CanSelfUpdate => _updates.CanSelfUpdate;

    /// <summary>Ayarlar'daki anahtar; anında kaydedilir.</summary>
    public bool AutoUpdate
    {
        get => _store.Current.AutoUpdate;
        set
        {
            if (value == _store.Current.AutoUpdate) return;
            _store.Current.AutoUpdate = value;
            OnPropertyChanged();
            _ = _store.SaveAsync();
        }
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasUpdate), nameof(AvailableVersionText))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private UpdateInfo? _available;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(InstallCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText;
    [ObservableProperty] private double _progress;

    public bool HasUpdate => Available is not null;
    public string AvailableVersionText => Available is null ? "" : $"v{Available.Version.ToString(3)}";

    /// <summary>Açılışta bir kez çağrılır: sessiz denetim, uygunsa otomatik kurulum.</summary>
    public async Task StartupCheckAsync()
    {
        if (!_store.Current.AutoUpdate || !_updates.CanSelfUpdate || App.IsUiPreview) return;
        await Task.Delay(TimeSpan.FromSeconds(3));
        var result = await CheckCoreAsync();
        if (result.Status != UpdateCheckStatus.UpdateAvailable) return;

        if (_coordinator.HasActiveSessions)
        {
            StatusText = $"{AvailableVersionText} hazır; izlenen oyun kapanınca Hakkında sayfasından yükleyebilirsiniz.";
            _dialogs.Notify("Güncelleme hazır", $"{AvailableVersionText} bulundu. Oyun açıkken uygulama yeniden başlatılmaz.", NotifyKind.Info);
            return;
        }

        _dialogs.Notify("Güncelleniyor", $"{AvailableVersionText} indiriliyor; uygulama birazdan yeniden başlayacak.", NotifyKind.Info);
        await InstallCoreAsync(askFirst: false);
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        var result = await CheckCoreAsync();
        if (result.Status == UpdateCheckStatus.UpdateAvailable)
            _dialogs.Notify("Güncelleme", $"{AvailableVersionText} mevcut.", NotifyKind.Info);
    }

    private bool CanCheck() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private Task InstallAsync() => InstallCoreAsync(askFirst: true);

    private bool CanInstall() => !IsBusy && Available is not null && _updates.CanSelfUpdate;

    [RelayCommand]
    private void OpenReleasesPage()
    {
        var url = Available?.ReleasePageUrl ?? _updates.ReleasesPageUrl;
        if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) return;
        // Tarayıcıyı yönetici olarak değil, normal kullanıcı olarak aç.
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(url);
        Process.Start(psi)?.Dispose();
    }

    private async Task<UpdateCheckResult> CheckCoreAsync()
    {
        IsBusy = true;
        StatusText = "Denetleniyor…";
        try
        {
            var result = await _updates.CheckAsync();
            Available = result.Update;
            StatusText = result.Message;
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task InstallCoreAsync(bool askFirst)
    {
        if (Available is not { } update) return;
        if (!_updates.CanSelfUpdate)
        {
            await _dialogs.InfoAsync("Güncelleme", _updates.SelfUpdateBlockReason ?? "Bu çalıştırma güncellenemez.");
            return;
        }
        if (_coordinator.HasActiveSessions)
        {
            await _dialogs.InfoAsync("Güncelleme", "İzlenen bir oyun oturumu var. Oyun kapandıktan sonra güncelleyin; aksi hâlde uygulanan ayarların geri alınması yarıda kalabilir.");
            return;
        }
        if (askFirst && !await _dialogs.ConfirmAsync("Güncelle ve yeniden başlat",
                $"{update.TagName} indirilecek, doğrulanacak ve çalışan uygulamanın yerine konacak. Uygulama yeniden başlatılacak.",
                "Güncelle"))
            return;

        IsBusy = true;
        try
        {
            var progress = new Progress<double>(p =>
            {
                Progress = p * 100;
                StatusText = $"{update.TagName} indiriliyor… %{p * 100:0}";
            });
            var file = await _updates.DownloadAsync(update, progress);
            StatusText = "Doğrulandı; uygulama değiştiriliyor…";
            var exe = _updates.ReplaceRunningExecutable(file);
            Restart(exe, update);
        }
        catch (Exception ex)
        {
            _log.Error("Güncelleme yüklenemedi.", ex);
            StatusText = "Güncelleme yüklenemedi: " + ex.Message;
            await _dialogs.ErrorAsync("Güncelleme yüklenemedi", ex.Message + "\n\nMevcut sürüm değiştirilmedi.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Restart(string exe, UpdateInfo update)
    {
        // Uygulama zaten yönetici olarak çalıştığından yeni süreç de UAC sormadan yükseltilmiş başlar.
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        psi.ArgumentList.Add("--updated-from");
        psi.ArgumentList.Add(_updates.CurrentVersion.ToString(3));
        Process.Start(psi)?.Dispose();
        _log.Info($"{update.TagName} başlatıldı; eski sürüm kapanıyor.");
        void Shutdown() => System.Windows.Application.Current.Shutdown();
        if (_ui is null) Shutdown(); else _ui.Post(_ => Shutdown(), null);
    }
}
