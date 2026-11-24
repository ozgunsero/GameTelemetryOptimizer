using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameOptimizer.App.Services;
using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.App.ViewModels;

/// <summary>Genel optimizasyon sonucundaki tek satır.</summary>
public sealed record ResultLine(string Symbol, string Text, string Detail);

/// <summary>
/// Genel (sistem geneli) optimizasyon: tek düğmeyle Windows telemetrisini, gizlilik ayarlarını ve oyun performansı
/// ayarlarını uygular; tek düğmeyle geri alır. Seçimler ayarlarda saklanır.
/// </summary>
public sealed partial class GeneralOptimizationViewModel : ObservableObject
{
    private readonly OptimizationEngine _engine;
    private readonly ISettingsStore _store;
    private readonly IDialogService _dialogs;
    private readonly IAppLogger _log;
    private readonly SynchronizationContext? _ui;

    public GeneralOptimizationViewModel(OptimizationEngine engine, ISettingsStore store, IStateBackupManager backup,
        IDialogService dialogs, IAppLogger log, SettingsViewModel settings)
    {
        _engine = engine;
        _store = store;
        _dialogs = dialogs;
        _log = log;
        _ui = SynchronizationContext.Current;
        Settings = settings;
        Options = store.Current.General;
        BackgroundAppsText = string.Join(Environment.NewLine, Options.BackgroundApps);

        backup.StateChanged += (_, _) => OnUi(RefreshStatus);
        RefreshStatus();
    }

    public SettingsViewModel Settings { get; }

    /// <summary>Bağlama doğrudan ayar nesnesine yapılır; "Uygula" anında diske kaydedilir.</summary>
    public GeneralOptimizationOptions Options { get; }

    public IReadOnlyList<string> SuggestedBackground => KnownTargets.SuggestedBackgroundProcesses;
    public IReadOnlyList<RegistryTweak> PrivacyTweaks { get; } =
        KnownTargets.RegistryTweaks.Where(t => t.Group == RegistryTweakGroup.Privacy).ToList();

    public ObservableCollection<ResultLine> LastResults { get; } = [];

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _statusTitle = "";
    [ObservableProperty] private string _statusDetail = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _backgroundAppsText = "";
    [ObservableProperty] private string? _selectedSuggestedBackground;
    [ObservableProperty] private string _lastSummary = "";

    public bool HasResults => LastResults.Count > 0;

    [RelayCommand]
    private void AddSuggestedBackground()
    {
        if (SelectedSuggestedBackground is null) return;
        var list = SplitLines(BackgroundAppsText);
        if (!list.Contains(SelectedSuggestedBackground, StringComparer.OrdinalIgnoreCase)) list.Add(SelectedSuggestedBackground);
        BackgroundAppsText = string.Join(Environment.NewLine, list);
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (IsBusy) return;
        Options.BackgroundApps = SplitLines(BackgroundAppsText);

        var plan = new List<string>();
        if (Options.StopTelemetryServices) plan.Add($"Telemetri servislerini durdur ({string.Join(", ", KnownTargets.TelemetryServices)})");
        if (Options.DisableCeipTasks) plan.Add($"{KnownTargets.CeipScheduledTasks.Count} CEIP / uyumluluk telemetrisi görevini kapat");
        if (Options.ApplyPrivacySettings) plan.Add($"{PrivacyTweaks.Count} gizlilik ayarı (reklam kimliği, kişiye özel deneyimler, geri bildirim, tanılama ilkesi)");
        if (Options.EnableGameMode) plan.Add("Windows Oyun Modu'nu aç");
        if (Options.DisableGameDvr) plan.Add("Game DVR / Game Bar arka plan kaydını kapat");
        if (Options.CloseBackgroundApps && Options.BackgroundApps.Count > 0)
            plan.Add($"Arka plan uygulamalarını kapat: {string.Join(", ", Options.BackgroundApps)}");
        if (Settings.IsAdvancedModeEnabled)
        {
            if (Options.SwitchToHighPerformancePlan) plan.Add("Yüksek Performans güç planına geç");
            if (Options.StopEtwSessions) plan.Add("Onaylı ETW tanılama oturumlarını durdur");
            if (Options.BlockAnalyticsDomains) plan.Add("Onaylı analitik alan adlarını engelle");
        }

        if (plan.Count == 0)
        {
            _dialogs.Notify("Genel optimizasyon", "Hiçbir seçenek işaretli değil.", NotifyKind.Warning);
            return;
        }

        if (!await _dialogs.ConfirmAsync("Genel Optimizasyonu Uygula",
                "Şunlar uygulanacak:\n\n" + string.Join("\n", plan.Select(p => " • " + p)) +
                "\n\nBu ayarlar oyundan bağımsızdır ve siz 'Geri Al' diyene kadar (yeniden başlatmadan sonra da) etkin kalır. " +
                "Her değişikliğin orijinal durumu yedeklenir.", "Uygula"))
            return;

        IsBusy = true;
        try
        {
            await _store.SaveAsync();
            var report = await _engine.ApplyGeneralOptimizationAsync(Options);
            ShowResults(report);
            var kind = report.FailedCount > 0 ? NotifyKind.Warning : NotifyKind.Success;
            _dialogs.Notify("Genel optimizasyon", LastSummary, kind);
        }
        catch (Exception ex)
        {
            _log.Error("Genel optimizasyon başarısız.", ex);
            await _dialogs.ErrorAsync("Genel optimizasyon", ex.Message);
        }
        finally
        {
            IsBusy = false;
            RefreshStatus();
        }
    }

    [RelayCommand]
    private async Task RevertAsync()
    {
        if (IsBusy) return;
        if (!await _dialogs.ConfirmAsync("Genel Optimizasyonu Geri Al",
                "Genel optimizasyonla yapılan tüm değişiklikler yedekten geri alınacak. Oyun oturumları ve .ini yamaları etkilenmez.",
                "Geri Al", warning: true))
            return;

        IsBusy = true;
        try
        {
            var report = await _engine.RevertGeneralOptimizationAsync();
            LastResults.Clear();
            OnPropertyChanged(nameof(HasResults));
            LastSummary = "";
            if (report.Success) _dialogs.Notify("Genel optimizasyon", $"{report.Restored} değişiklik geri alındı.", NotifyKind.Success);
            else await _dialogs.ErrorAsync("Geri alma (kısmi)", report.ToString());
        }
        catch (Exception ex)
        {
            _log.Error("Genel optimizasyon geri alınamadı.", ex);
            await _dialogs.ErrorAsync("Geri alma", ex.Message);
        }
        finally
        {
            IsBusy = false;
            RefreshStatus();
        }
    }

    private void ShowResults(SessionReport report)
    {
        LastResults.Clear();
        foreach (var r in report.Results.OrderBy(r => r.Outcome switch
                 {
                     TweakOutcome.Failed => 0,
                     TweakOutcome.Applied => 1,
                     TweakOutcome.Blocked => 2,
                     _ => 3,
                 }))
        {
            var symbol = r.Outcome switch
            {
                TweakOutcome.Applied => "✓",
                TweakOutcome.Failed => "✕",
                TweakOutcome.Blocked => "⛨",
                _ => "–",
            };
            LastResults.Add(new ResultLine(symbol, r.Target, r.Message));
        }
        var skipped = report.Results.Count(r => r.Outcome is TweakOutcome.Skipped or TweakOutcome.AlreadyManaged);
        LastSummary = $"{report.AppliedCount} ayar değiştirildi, {skipped} zaten uygundu" +
                      (report.FailedCount > 0 ? $", {report.FailedCount} hata." : ".");
        OnPropertyChanged(nameof(HasResults));
    }

    private void RefreshStatus()
    {
        var status = _engine.GetGeneralOptimizationStatus();
        IsActive = status.IsActive;
        StatusTitle = status.IsActive ? "Genel optimizasyon etkin" : "Genel optimizasyon uygulanmadı";
        StatusDetail = status.IsActive
            ? $"{status.ActiveChanges} değişiklik etkin · {status.Since?.ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture)} tarihinden beri"
            : "Windows telemetrisini ve arka plan yükünü oyundan bağımsız olarak tek tıkla azaltın.";
    }

    private static List<string> SplitLines(string value) =>
        value.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private void OnUi(Action action)
    {
        if (_ui is null || SynchronizationContext.Current == _ui) action();
        else _ui.Post(_ => action(), null);
    }
}
