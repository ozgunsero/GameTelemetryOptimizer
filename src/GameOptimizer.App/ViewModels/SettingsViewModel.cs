using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameOptimizer.App.Services;
using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.App.ViewModels;

/// <summary>
/// Mod görünürlüğünü yönetir.
///  - <see cref="IsAdvancedModeEnabled"/> false iken gelişmiş bölüm <see cref="Visibility.Collapsed"/> olur.
///  - true yapılmak istendiğinde açık bir uyarı diyaloğu gösterilir; onay yoksa kutu işaretsiz kalır.
///  - false yapıldığında aktif gelişmiş değişiklikler geri alınır (gizli kalan bir ayar arka planda etkin kalmaz).
/// Asıl güvenlik kapısı OptimizationEngine'dedir; burası yalnızca UI ve onay akışıdır.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    public const string AdvancedWarningText =
        "GELİŞMİŞ / AGRESİF MOD UYARISI\n\n" +
        "Bu mod şu işlemleri etkinleştirir:\n" +
        " • Oyun yapılandırma dosyalarında (.ini/.cfg/.json) telemetri bayraklarını değiştirme\n" +
        " • hosts dosyası / Windows Firewall ile analitik alan adlarını engelleme\n" +
        " • ETW tanılama oturumlarını durdurma, oyun önceliği/affinity ve güç planı değişikliği\n\n" +
        "Olası etkiler: online oyunlarda bağlantı hataları, oyunun ayarları sıfırlaması, " +
        "yayıncının hizmet koşullarıyla çelişme. Anti-cheat bileşenlerine hiçbir koşulda dokunulmaz.\n\n" +
        "Her değişiklik yedeklenir ve 'Varsayılanlara Geri Dön' ile tek tıkla geri alınabilir.\n\n" +
        "Riskleri anladım ve Gelişmiş Mod'u etkinleştirmek istiyorum.";

    private readonly ISettingsStore _store;
    private readonly IDialogService _dialogs;
    private readonly OptimizationEngine _engine;
    private readonly IAppLogger _log;
    private readonly SynchronizationContext? _ui;
    private bool _isAdvancedModeEnabled;
    private bool _toggleInProgress;

    public SettingsViewModel(ISettingsStore store, IDialogService dialogs, OptimizationEngine engine, IAppLogger log, AppPaths paths)
    {
        _store = store;
        _dialogs = dialogs;
        _engine = engine;
        _log = log;
        _ui = SynchronizationContext.Current;
        DataDirectory = paths.Root;
        Reload();
    }

    // ===================================================================== hakkında

    public RuntimeSupportInfo Runtime { get; } = RuntimeSupport.Current();
    public string DataDirectory { get; }
    public string AppVersion { get; } =
        typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "?";

    [RelayCommand]
    private void OpenDataDirectory()
    {
        var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(DataDirectory);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }

    /// <summary>Ayarlar değiştiğinde (ör. coordinator yeniden başlatılmalı) tetiklenir.</summary>
    public event EventHandler? Saved;

    // ===================================================================== mod

    /// <summary>"Gelişmiş / Agresif Telemetri ve Sistem Optimizasyonlarını Aktive Et" onay kutusu.</summary>
    public bool IsAdvancedModeEnabled
    {
        get => _isAdvancedModeEnabled;
        set
        {
            if (value == _isAdvancedModeEnabled || _toggleInProgress) return;
            _ = value ? EnableAdvancedAsync() : DisableAdvancedAsync();
        }
    }

    public Visibility AdvancedSectionVisibility => _isAdvancedModeEnabled ? Visibility.Visible : Visibility.Collapsed;
    public string ModeDisplayName => _isAdvancedModeEnabled ? "GELİŞMİŞ MOD" : "Standart Mod";

    private async Task EnableAdvancedAsync()
    {
        _toggleInProgress = true;
        try
        {
            if (!await _dialogs.ConfirmAsync("Gelişmiş Modu Etkinleştir", AdvancedWarningText, "Anladım, Etkinleştir", warning: true))
            {
                RevertCheckBox(); // kullanıcı vazgeçti: anahtar kapalı kalsın
                return;
            }

            var s = _store.Current;
            s.AdvancedModeEnabled = true;
            s.AdvancedModeConsentAt = DateTimeOffset.Now;
            await _store.SaveAsync();
            SetAdvancedState(true);
            _log.Warn("Gelişmiş mod kullanıcı onayıyla etkinleştirildi.");
        }
        finally
        {
            _toggleInProgress = false;
        }
    }

    private async Task DisableAdvancedAsync()
    {
        _toggleInProgress = true;
        try
        {
            var hasActive = _engine.HasActiveAdvancedChanges();
            if (hasActive && !await _dialogs.ConfirmAsync("Gelişmiş Modu Kapat",
                    "Gelişmiş moda ait aktif değişiklikler var (hosts/firewall kuralları, yapılandırma yamaları, güç planı...).\n\n" +
                    "Mod kapatılırken bunların TÜMÜ yedekten geri alınacak.", "Geri Al ve Kapat", warning: true))
            {
                RevertCheckBox();
                return;
            }

            if (hasActive)
            {
                var report = await _engine.RestoreAdvancedChangesAsync();
                if (!report.Success) await _dialogs.ErrorAsync("Geri alma", report.ToString());
            }
            _store.Current.AdvancedModeEnabled = false;
            await _store.SaveAsync();
            SetAdvancedState(false);
            _log.Info("Gelişmiş mod kapatıldı.");
        }
        catch (Exception ex)
        {
            _log.Error("Gelişmiş mod kapatılırken hata.", ex);
            await _dialogs.ErrorAsync("Hata", ex.Message);
            RevertCheckBox();
        }
        finally
        {
            _toggleInProgress = false;
        }
    }

    private void SetAdvancedState(bool enabled)
    {
        _isAdvancedModeEnabled = enabled;
        OnPropertyChanged(nameof(IsAdvancedModeEnabled));
        OnPropertyChanged(nameof(AdvancedSectionVisibility));
        OnPropertyChanged(nameof(ModeDisplayName));
        Saved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Bağlama (binding) setter'ı içindeyken PropertyChanged yükseltmek CheckBox'ı her zaman geri çevirmez;
    /// bu yüzden bildirim UI kuyruğuna ertelenir.
    /// </summary>
    private void RevertCheckBox()
    {
        void Raise() => OnPropertyChanged(nameof(IsAdvancedModeEnabled));
        if (_ui is null) Raise();
        else _ui.Post(_ => Raise(), null);
    }

    // ===================================================================== genel ayarlar

    [ObservableProperty] private bool _autoApplyProfiles;
    [ObservableProperty] private int _watchIntervalMs;
    [ObservableProperty] private int _restoreGraceSeconds;

    // ===================================================================== gelişmiş ayarlar (onaylı listeler)

    public ObservableCollection<SelectableItem> DomainItems { get; } = [];
    public ObservableCollection<SelectableItem> EtwItems { get; } = [];
    public IReadOnlyList<NetworkBlockMethod> BlockMethods { get; } = Enum.GetValues<NetworkBlockMethod>();

    [ObservableProperty] private NetworkBlockMethod _blockMethod;
    [ObservableProperty] private string _customDomain = "";
    [ObservableProperty] private string _customEtwSession = "";

    [RelayCommand]
    private void AddCustomDomain()
    {
        var d = CustomDomain.Trim().ToLowerInvariant();
        if (d.Length == 0 || DomainItems.Any(i => i.Value == d)) return;
        DomainItems.Add(new SelectableItem(d, "Kullanıcı ekledi", true));
        CustomDomain = "";
    }

    [RelayCommand]
    private void AddCustomEtwSession()
    {
        var n = CustomEtwSession.Trim();
        if (n.Length == 0 || EtwItems.Any(i => i.Value.Equals(n, StringComparison.OrdinalIgnoreCase))) return;
        EtwItems.Add(new SelectableItem(n, "Kullanıcı ekledi", true));
        CustomEtwSession = "";
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var s = _store.Current;
        s.AutoApplyProfiles = AutoApplyProfiles;
        s.WatchIntervalMs = Math.Clamp(WatchIntervalMs, 500, 30000);
        s.RestoreGraceSeconds = Math.Clamp(RestoreGraceSeconds, 0, 300);
        s.BlockMethod = BlockMethod;
        s.ApprovedBlockDomains = DomainItems.Where(i => i.IsSelected).Select(i => i.Value).ToList();
        s.ApprovedEtwSessions = EtwItems.Where(i => i.IsSelected).Select(i => i.Value).ToList();
        await _store.SaveAsync();
        _log.Info("Ayarlar kaydedildi.");
        _dialogs.Notify("Ayarlar", "Ayarlar kaydedildi.", NotifyKind.Success);
        Saved?.Invoke(this, EventArgs.Empty);
    }

    public void Reload()
    {
        var s = _store.Current;
        _isAdvancedModeEnabled = s.AdvancedModeEnabled;
        AutoApplyProfiles = s.AutoApplyProfiles;
        WatchIntervalMs = s.WatchIntervalMs;
        RestoreGraceSeconds = s.RestoreGraceSeconds;
        BlockMethod = s.BlockMethod;

        DomainItems.Clear();
        foreach (var d in KnownTargets.SuggestedAnalyticsDomains)
            DomainItems.Add(new SelectableItem(d.Domain, $"{d.Vendor} — {d.Note}", s.ApprovedBlockDomains.Contains(d.Domain)));
        foreach (var d in s.ApprovedBlockDomains.Where(d => DomainItems.All(i => i.Value != d)))
            DomainItems.Add(new SelectableItem(d, "Kullanıcı ekledi", true));

        EtwItems.Clear();
        foreach (var e in KnownTargets.SuggestedEtwSessions)
            EtwItems.Add(new SelectableItem(e.Name, e.Note, s.ApprovedEtwSessions.Contains(e.Name)));
        foreach (var e in s.ApprovedEtwSessions.Where(e => EtwItems.All(i => i.Value != e)))
            EtwItems.Add(new SelectableItem(e, "Kullanıcı ekledi", true));

        OnPropertyChanged(nameof(IsAdvancedModeEnabled));
        OnPropertyChanged(nameof(AdvancedSectionVisibility));
        OnPropertyChanged(nameof(ModeDisplayName));
    }
}
