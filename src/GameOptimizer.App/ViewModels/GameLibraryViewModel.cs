using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows.Data;
using System.Windows.Media;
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

/// <summary>Kütüphane listesindeki tek bir oyun (liste satırı + ayrıntı paneli).</summary>
public sealed partial class GameCardViewModel(DiscoveredGame game) : ObservableObject
{
    public DiscoveredGame Game { get; private set; } = game;

    public string Name => Game.Name;
    public string LauncherText => LauncherName(Game.Launcher);
    public string EngineText => EngineName(Game.Engine);
    // Motor bilinmiyorsa satırı gereksiz metinle doldurmayalım.
    public string Subtitle => Game.Engine == GameEngine.Unknown ? LauncherText : $"{LauncherText} · {EngineText}";

    public string ExecutableText => Game.ExecutablePath ?? "Ana exe bulunamadı — launcher ile başlatılır";
    public string InstallDirectory => Game.InstallDirectory;
    public string ConfigDirectoryText => Game.ConfigDirectory ?? "Bulunamadı";
    public string LaunchText => Game.LaunchUri ?? "Exe doğrudan başlatılır";

    public bool HasAntiCheat => Game.HasAntiCheat;
    public string AntiCheatList => Game.HasAntiCheat ? string.Join(", ", Game.AntiCheats) : "Tespit edilmedi";
    public string AntiCheatShort => Game.AntiCheats.Count > 0 ? Game.AntiCheats[0] : "";

    public bool HasHelpers => Game.HelperProcesses.Count > 0;
    public string HelperList => HasHelpers ? string.Join(", ", Game.HelperProcesses) : "Yok";
    public bool CanLaunch => Game.CanLaunch;

    // ---- Görseller (arka planda yüklenir) ----
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasThumbnail), nameof(ShowIconFallback))]
    private ImageSource? _thumbnail;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasHero), nameof(ShowIconFallback))]
    private ImageSource? _hero;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasLogo))]
    private ImageSource? _logo;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowIconFallback))]
    private ImageSource? _icon;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsCustomArtwork), nameof(ArtworkSourceText))]
    private ArtworkSource _artworkSource = ArtworkSource.None;

    public bool HasThumbnail => Thumbnail is not null;
    public bool HasHero => Hero is not null;
    public bool HasLogo => Logo is not null;
    public bool ShowIconFallback => Hero is null && Thumbnail is null;
    public bool IsCustomArtwork => ArtworkSource == ArtworkSource.Custom;
    public string ArtworkSourceText => ArtworkSource switch
    {
        ArtworkSource.Custom => "Görsel: elle seçildi",
        ArtworkSource.SteamLibraryCache => "Görsel: Steam kütüphanesi",
        ArtworkSource.ExecutableIcon => "Görsel: oyunun exe ikonu",
        _ => "Görsel bulunamadı",
    };

    public void SetArtwork(GameArtwork art, ImageSource? thumb, ImageSource? hero, ImageSource? logo, ImageSource? icon)
    {
        ArtworkSource = art.Source;
        Thumbnail = thumb;
        Hero = hero;
        Logo = logo;
        Icon = icon;
    }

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
    private readonly IGameArtworkProvider _artwork;
    private readonly MainViewModel _profiles;
    private readonly GameSessionCoordinator _coordinator;
    private readonly IDialogService _dialogs;
    private readonly INavigationService _navigation;
    private readonly IAppLogger _log;
    private readonly SynchronizationContext? _ui;
    private bool _scannedOnce;

    public GameLibraryViewModel(IGameLibraryScanner scanner, IGameArtworkProvider artwork, MainViewModel profiles,
        GameSessionCoordinator coordinator, SettingsViewModel settings, IDialogService dialogs, INavigationService navigation,
        IAppLogger log)
    {
        _scanner = scanner;
        _artwork = artwork;
        _profiles = profiles;
        _coordinator = coordinator;
        _dialogs = dialogs;
        _navigation = navigation;
        _log = log;
        _ui = SynchronizationContext.Current;
        Settings = settings;

        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = o => o is GameCardViewModel g &&
                                (string.IsNullOrWhiteSpace(SearchText) ||
                                 // InvariantCulture: tr-TR'de "ring" ile "RING" (i/İ) eşleşmezdi.
                                 g.Name.Contains(SearchText.Trim(), StringComparison.InvariantCultureIgnoreCase));

        _coordinator.ActiveSessionsChanged += (_, _) => OnUi(RefreshStates);
        settings.Saved += (_, _) => OnUi(() => OnPropertyChanged(nameof(PlannedActions)));
    }

    public SettingsViewModel Settings { get; }
    public ObservableCollection<GameCardViewModel> Games { get; } = [];
    public ICollectionView GamesView { get; }

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _summary = "Kütüphane taranmadı.";

    /// <summary>Listede seçili oyun; ayrıntı paneli ve tek birincil eylem buna bağlıdır.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(PlannedActions))]
    private GameCardViewModel? _selectedGame;

    public bool HasSelection => SelectedGame is not null;
    public bool IsEmpty => !IsScanning && Games.Count == 0;

    /// <summary>Seçili oyun başlatılırken uygulanacakların kısa listesi (aktif moda göre).</summary>
    public IReadOnlyList<string> PlannedActions
    {
        get
        {
            if (SelectedGame is null) return [];
            var list = new List<string>
            {
                $"Telemetri servislerini durdur ({string.Join(", ", KnownTargets.TelemetryServices)})",
                $"{KnownTargets.CeipScheduledTasks.Count} CEIP / uyumluluk görevini kapat",
            };
            if (SelectedGame.HasHelpers) list.Add($"Hata raporlayıcıları sınırla: {SelectedGame.HelperList}");
            if (Settings.IsAdvancedModeEnabled) list.Add("Profildeki Gelişmiş seçenekleri uygula");
            list.Add("Oyun kapanınca hepsini geri al");
            return list;
        }
    }

    /// <summary>Arama sonucu boş (ama kütüphane boş değil).</summary>
    public bool HasNoResults => !IsScanning && Games.Count > 0 && GamesView.IsEmpty;

    partial void OnSearchTextChanged(string value)
    {
        GamesView.Refresh();
        if (SelectedGame is null || !GamesView.Filter(SelectedGame))
            SelectedGame = GamesView.Cast<GameCardViewModel>().FirstOrDefault();
        OnPropertyChanged(nameof(HasNoResults));
    }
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
            var previous = SelectedGame?.Game.SourceId;
            SelectedGame = Games.FirstOrDefault(g => g.Game.SourceId == previous) ?? Games.FirstOrDefault();

            _ = LoadArtworkAsync(Games.ToList());

            var byLauncher = found.GroupBy(g => g.Launcher).Select(g => $"{g.Key} {g.Count()}");
            var ac = found.Count(g => g.HasAntiCheat);
            Summary = $"{found.Count} oyun · {string.Join(" · ", byLauncher)}" + (ac > 0 ? $" · {ac} anti-cheat'li" : "");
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
        SelectedGame = card;
        await LoadArtworkAsync([card]);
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

    // ===================================================================== görseller

    /// <summary>Görselleri arka planda, en fazla 4 eşzamanlı okuma ile yükler.</summary>
    private async Task LoadArtworkAsync(IReadOnlyList<GameCardViewModel> cards)
    {
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(cards.Select(async card =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var art = _artwork.Resolve(card.Game);
                var thumb = ArtworkLoader.LoadImage(art.ThumbnailPath, 184);
                var hero = ArtworkLoader.LoadImage(art.HeroPath, 760);
                var logo = ArtworkLoader.LoadImage(art.LogoPath, 400);
                var icon = thumb is null && hero is null ? ArtworkLoader.LoadExeIcon(art.IconExecutablePath) : null;
                OnUi(() => card.SetArtwork(icon is not null || thumb is not null ? art : GameArtwork.None, thumb, hero, logo, icon));
            }
            catch (Exception ex)
            {
                _log.Warn($"Görsel yüklenemedi: {card.Name}", ex);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ChangeArtworkAsync(GameCardViewModel? card)
    {
        if (card is null) return;
        var file = _dialogs.PickImage();
        if (file is null) return;
        if (!ArtworkLoader.IsValidImage(file))
        {
            await _dialogs.ErrorAsync("Görsel değiştirilemedi", "Seçilen dosya okunabilen bir resim değil.");
            return;
        }
        try
        {
            _artwork.SetCustom(card.Game.SourceId, file);
            await LoadArtworkAsync([card]);
            _dialogs.Notify(card.Name, "Görsel güncellendi.", NotifyKind.Success);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            await _dialogs.ErrorAsync("Görsel değiştirilemedi", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ResetArtworkAsync(GameCardViewModel? card)
    {
        if (card is null) return;
        _artwork.ClearCustom(card.Game.SourceId);
        await LoadArtworkAsync([card]);
        _dialogs.Notify(card.Name, "Otomatik bulunan görsele dönüldü.", NotifyKind.Success);
    }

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
