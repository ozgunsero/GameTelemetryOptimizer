using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameOptimizer.App.Services;
using GameOptimizer.App.Views.Pages;
using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;
using Wpf.Ui;

namespace GameOptimizer.App.ViewModels;

/// <summary>Kütüphanedeki tek bir oyun kartı.</summary>
public sealed partial class GameCardViewModel(DiscoveredGame game) : ObservableObject
{
    public DiscoveredGame Game { get; private set; } = game;

    public string Name => Game.Name;
    private static readonly HashSet<string> MinorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "of", "the", "a", "an", "and", "to", "in", "on", "for", "&", "-", ":",
    };

    /// <summary>Kart avatarı: anlamlı ilk iki kelimenin baş harfleri ("Age of Empires IV" → "AE").</summary>
    public string Initials
    {
        get
        {
            var words = Game.Name.Split([' ', ':', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !MinorWords.Contains(w) && char.IsLetterOrDigit(w[0]))
                .ToList();
            if (words.Count == 0) return "?";
            if (words.Count == 1) return new string(words[0].Where(char.IsLetterOrDigit).Take(2).ToArray()).ToUpperInvariant();
            return string.Concat(words.Take(2).Select(w => char.ToUpperInvariant(w[0])));
        }
    }

    public string Subtitle => $"{LauncherName(Game.Launcher)} · {EngineName(Game.Engine)}";
    public string ExecutableText => Game.ExecutablePath is null ? "Ana exe bulunamadı (launcher ile başlatılır)" : Game.ExecutablePath;
    public bool HasAntiCheat => Game.HasAntiCheat;
    public string AntiCheatText => $"{string.Join(", ", Game.AntiCheats)} — dokunulmaz";
    public string HelperText => Game.HelperProcesses.Count == 0 ? "" : $"{Game.HelperProcesses.Count} hata raporlayıcı";
    public bool CanLaunch => Game.CanLaunch;

    [ObservableProperty] private bool _hasProfile;
    [ObservableProperty] private bool _isRunning;

    public void Replace(DiscoveredGame updated)
    {
        Game = updated;
        OnPropertyChanged(string.Empty);
    }

    private static string LauncherName(GameLauncher l) => l switch
    {
        GameLauncher.Steam => "Steam",
        GameLauncher.Epic => "Epic Games",
        GameLauncher.Gog => "GOG",
        GameLauncher.Ubisoft => "Ubisoft Connect",
        _ => "Elle eklendi",
    };

    private static string EngineName(GameEngine e) => e switch
    {
        GameEngine.Unreal => "Unreal Engine",
        GameEngine.Unity => "Unity",
        _ => "Motor bilinmiyor",
    };
}

/// <summary>
/// Oyun Kütüphanesi: sistemdeki oyunları tarar; "Optimize Et ve Başlat" ile profil oluşturur/günceller,
/// telemetri ayarlarını (aktif moda göre) uygular ve oyunu launcher üzerinden normal kullanıcı olarak başlatır.
/// Oyun kapanınca tüm değişiklikler otomatik geri alınır.
/// </summary>
public sealed partial class GameLibraryViewModel : ObservableObject
{
    private readonly IGameLibraryScanner _scanner;
    private readonly MainViewModel _profiles;
    private readonly GameSessionCoordinator _coordinator;
    private readonly IDialogService _dialogs;
    private readonly INavigationService _navigation;
    private readonly IAppLogger _log;
    private readonly SynchronizationContext? _ui;
    private bool _scannedOnce;

    public GameLibraryViewModel(IGameLibraryScanner scanner, MainViewModel profiles, GameSessionCoordinator coordinator,
        SettingsViewModel settings, IDialogService dialogs, INavigationService navigation, IAppLogger log)
    {
        _scanner = scanner;
        _profiles = profiles;
        _coordinator = coordinator;
        _dialogs = dialogs;
        _navigation = navigation;
        _log = log;
        _ui = SynchronizationContext.Current;
        Settings = settings;

        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => o is GameCardViewModel g &&
                                (string.IsNullOrWhiteSpace(SearchText) || g.Name.Contains(SearchText.Trim(), StringComparison.CurrentCultureIgnoreCase));

        _coordinator.ActiveSessionsChanged += (_, _) => OnUi(RefreshStates);
        settings.Saved += (_, _) => OnUi(() => OnPropertyChanged(nameof(ModeMessage)));
    }

    public SettingsViewModel Settings { get; }
    public ObservableCollection<GameCardViewModel> Games { get; } = [];
    public ICollectionView GamesView { get; }

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _summary = "Kütüphane taranmadı.";

    public bool IsEmpty => !IsScanning && Games.Count == 0;

    public string ModeMessage => Settings.IsAdvancedModeEnabled
        ? "Gelişmiş Mod açık: profildeki .ini yamaları, ağ filtreleme, ETW, öncelik ve güç planı seçenekleri de uygulanır."
        : "Standart Mod: Windows telemetri servisleri ve CEIP görevleri durdurulur, oyunun hata raporlayıcıları sınırlandırılır. " +
          "Anti-cheat bileşenlerine asla dokunulmaz; oyun kapanınca her şey geri alınır.";

    partial void OnSearchTextChanged(string value) => GamesView.Refresh();
    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    public async Task EnsureScannedAsync()
    {
        if (_scannedOnce) return;
        _scannedOnce = true;
        await ScanAsync();
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        Summary = "Steam, Epic Games, GOG ve Ubisoft kütüphaneleri taranıyor…";
        try
        {
            var found = await _scanner.ScanAsync();
            var manual = Games.Where(g => g.Game.Launcher == GameLauncher.Manual).ToList();
            Games.Clear();
            foreach (var g in found) Games.Add(new GameCardViewModel(g));
            foreach (var m in manual.Where(m => Games.All(g => g.Game.SourceId != m.Game.SourceId))) Games.Add(m);
            RefreshStates();

            var byLauncher = found.GroupBy(g => g.Launcher).Select(g => $"{g.Key}: {g.Count()}");
            Summary = $"{found.Count} oyun bulundu ({string.Join(", ", byLauncher)}). " +
                      $"{found.Count(g => g.HasAntiCheat)} oyunda anti-cheat var.";
        }
        catch (Exception ex)
        {
            _log.Error("Kütüphane taraması başarısız.", ex);
            Summary = "Tarama başarısız: " + ex.Message;
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private async Task AddManualAsync()
    {
        var exe = _dialogs.PickExecutable();
        if (exe is null) return;
        var game = _scanner.AnalyzeExecutable(exe);
        if (Games.Any(g => g.Game.SourceId == game.SourceId)) return;
        var card = new GameCardViewModel(game);
        Games.Insert(0, card);
        RefreshStates();
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task OptimizeAndLaunchAsync(GameCardViewModel? card)
    {
        if (card is null) return;
        var game = card.Game;

        if (_coordinator.IsActive(_profiles.FindProfileFor(game)?.Model.Id ?? Guid.Empty))
        {
            _dialogs.Notify(game.Name, "Bu oyun için zaten aktif bir oturum var.", NotifyKind.Warning);
            return;
        }

        var profile = _profiles.GetOrCreateProfile(game, out var created);
        if (created && !await _dialogs.ConfirmAsync($"{game.Name} — Optimize Et ve Başlat", BuildPlanText(game, profile.Model), "Optimize Et ve Başlat"))
            return;

        await _profiles.SaveProfilesAsync();
        try
        {
            var report = await _coordinator.LaunchGameAsync(profile.Model);
            if (report is null) return;
            var failed = report.FailedCount > 0 ? $" ({report.FailedCount} işlem başarısız, Etkinlik sayfasına bakın)" : "";
            _dialogs.Notify(game.Name,
                $"{report.AppliedCount} telemetri/arka plan ayarı uygulandı{failed}. Oyun kapanınca hepsi otomatik geri alınacak.",
                report.FailedCount > 0 ? NotifyKind.Warning : NotifyKind.Success);
        }
        catch (Exception ex)
        {
            _log.Error($"{game.Name} başlatılamadı.", ex);
            await _dialogs.ErrorAsync("Başlatılamadı", ex.Message);
        }
        RefreshStates();
    }

    [RelayCommand]
    private void OpenGeneralOptimization() => _navigation.Navigate(typeof(GeneralPage));

    [RelayCommand]
    private void EditProfile(GameCardViewModel? card)
    {
        if (card is null) return;
        var profile = _profiles.GetOrCreateProfile(card.Game, out _);
        _profiles.SelectedProfile = profile;
        RefreshStates();
        _navigation.Navigate(typeof(ProfilesPage));
    }

    private string BuildPlanText(DiscoveredGame game, GameProfile profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Oyun başlatılmadan önce şunlar yapılacak (hepsi yedeklenir, oyun kapanınca geri alınır):").AppendLine();
        sb.AppendLine($" • Windows telemetri servisleri durdurulur: {string.Join(", ", KnownTargets.TelemetryServices)}");
        sb.AppendLine($" • {KnownTargets.CeipScheduledTasks.Count} CEIP / uyumluluk telemetrisi görevi devre dışı bırakılır");
        if (profile.HelperProcessNames.Count > 0)
            sb.AppendLine($" • Hata raporlayıcılar ({string.Join(", ", profile.HelperProcessNames)}): {profile.HelperPolicy}");
        if (Settings.IsAdvancedModeEnabled)
        {
            if (profile.Advanced.PatchConfigTelemetryFlags) sb.AppendLine(" • Unreal .ini telemetri bayrakları kapatılır (yedekli)");
            sb.AppendLine(" • Profildeki diğer Gelişmiş seçenekler uygulanır");
        }
        if (game.HasAntiCheat)
            sb.AppendLine().AppendLine($"Anti-cheat tespit edildi ({string.Join(", ", game.AntiCheats)}): bu bileşenlere hiçbir şekilde dokunulmaz.");
        sb.AppendLine().Append($"Başlatma: {profile.LaunchUri ?? profile.ExecutablePath}");
        return sb.ToString();
    }

    private void RefreshStates()
    {
        foreach (var card in Games)
        {
            var profile = _profiles.FindProfileFor(card.Game);
            card.HasProfile = profile is not null;
            card.IsRunning = profile is not null && _coordinator.IsActive(profile.Model.Id);
        }
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void OnUi(Action action)
    {
        if (_ui is null || SynchronizationContext.Current == _ui) action();
        else _ui.Post(_ => action(), null);
    }
}
