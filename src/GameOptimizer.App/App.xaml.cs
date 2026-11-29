using System.Text;
using System.Windows;
using System.Windows.Threading;
using GameOptimizer.App.Services;
using GameOptimizer.App.ViewModels;
using GameOptimizer.App.Views;
using GameOptimizer.App.Views.Pages;
using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Core.Security;
using GameOptimizer.Infrastructure.Backup;
using GameOptimizer.Infrastructure.Config;
using GameOptimizer.Infrastructure.Discovery;
using GameOptimizer.Infrastructure.Etw;
using GameOptimizer.Infrastructure.Logging;
using GameOptimizer.Infrastructure.Network;
using GameOptimizer.Infrastructure.Persistence;
using GameOptimizer.Infrastructure.Platform;
using GameOptimizer.Infrastructure.Power;
using GameOptimizer.Infrastructure.Processes;
using GameOptimizer.Infrastructure.Services;
using GameOptimizer.Infrastructure.SystemSettings;
using GameOptimizer.Infrastructure.Tasks;
using GameOptimizer.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui;
using Wpf.Ui.DependencyInjection;

namespace GameOptimizer.App;

/// <summary>Kompozisyon kökü: yönetici denetimi, DI, çökme sonrası kurtarma, ana pencere.</summary>
public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;

    /// <summary>
    /// Yalnızca DEBUG derlemesinde: GTO_UI_PREVIEW=1 ise yönetici yetkisi istenmez, otomatik oyun izleme başlatılmaz
    /// ve durum dosyalarına yazılmaz. Arayüz geliştirme/ekran görüntüsü içindir; Release derlemesinde her zaman false.
    /// </summary>
    internal static bool IsUiPreview { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // OEM/ANSI kod sayfaları (tr-TR: 857/1254)
#if DEBUG
        IsUiPreview = Environment.GetEnvironmentVariable("GTO_UI_PREVIEW") == "1";
#endif

        // 1) Yönetici yetkisi. Manifest asInvoker'dır; yükseltilmemiş örnek kendini UAC ile yeniden başlatır
        //    (UAC penceresinin kendisi onay istemidir, ayrıca soru sorulmaz) ve hiçbir sistem işlemi yapmadan çıkar.
        var privileges = new AdminPrivilegeService();
        if (!privileges.IsAdministrator() && !IsUiPreview)
        {
            if (privileges.TryRelaunchElevated())
            {
                Shutdown(0);
                return;
            }
            MessageBox.Show(
                "Bu uygulama Windows servislerini, zamanlanmış görevleri ve hosts/firewall ayarlarını yönettiği için " +
                "yönetici yetkisi gerektirir.\n\nUAC istemi reddedildi; uygulama kapatılıyor.",
                "Yönetici yetkisi gerekli", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        // 2) Bağımlılıklar.
        _services = ConfigureServices();
        var log = _services.GetRequiredService<IAppLogger>();
        var dialogs = _services.GetRequiredService<IDialogService>();
        DispatcherUnhandledException += (_, args) => OnUnhandled(log, args);

        // Önceki güncellemeden kalan ".old" exe'yi ve indirme artıklarını temizle.
        _services.GetRequiredService<IUpdateService>().CleanupAfterUpdate();

        // Çalışılan .NET runtime'ının destek durumu (RollForward=Major ile farklı bir sürümde çalışıyor olabiliriz).
        var runtime = RuntimeSupport.Current();
        log.Info($"Runtime: {runtime}");
        if (runtime.Status is RuntimeSupportStatus.EndOfSupport or RuntimeSupportStatus.EndingSoon)
        {
            await dialogs.InfoAsync(".NET destek uyarısı",
                $"Uygulama şu .NET sürümünde çalışıyor:\n{runtime}\n\n" +
                "Bu sürüm güvenlik güncellemesi almıyor veya yakında almayacak. " +
                "Desteklenen en güncel .NET Desktop Runtime'ı (10 LTS veya 11) kurmanız önerilir.");
        }

        // 3) Çökme sonrası kurtarma: geri alınmamış OYUN oturumları (kalıcı/manuel oturumlar bilinçli olarak bırakılır).
        var backup = _services.GetRequiredService<IStateBackupManager>();
        var orphaned = backup.GetUnrestoredSessions().Where(s => s.Kind == SessionKind.GameSession).ToList();
        if (orphaned.Count > 0 && !IsUiPreview)
        {
            var list = string.Join("\n", orphaned.Select(s => $" • {s.StartedAt:dd.MM.yyyy HH:mm} — {s.Label}"));
            if (await dialogs.ConfirmAsync("Geri alınmamış değişiklikler",
                    "Önceki çalıştırmadan geri alınmamış oyun oturumları bulundu (uygulama beklenmedik şekilde kapanmış olabilir):\n\n" +
                    $"{list}\n\nBu değişiklikler şimdi geri alınsın mı?", "Şimdi Geri Al", warning: true))
            {
                var total = new RestoreReport();
                foreach (var s in orphaned) total.Merge(await backup.RestoreSessionAsync(s.Id));
                if (total.Success) await dialogs.InfoAsync("Kurtarma", total.ToString());
                else await dialogs.ErrorAsync("Kurtarma (kısmi)", total.ToString());
            }
        }
        if (!IsUiPreview) await backup.PruneHistoryAsync(TimeSpan.FromDays(30));

        // 4) Ana pencere + otomasyon.
        var main = _services.GetRequiredService<MainWindow>();
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
        if (!IsUiPreview) _services.GetRequiredService<GameSessionCoordinator>().Start();
        log.Info($"Uygulama başladı. Mod: {_services.GetRequiredService<ISettingsStore>().Current.CurrentMode}" +
                 (IsUiPreview ? " (ARAYÜZ ÖNİZLEME — sistem değişikliği yapılmaz)" : ""));

        // 5) Güncelleme: yeni sürümle yeniden başladıysak bildir; ardından arka planda denetle.
        var updates = _services.GetRequiredService<UpdateViewModel>();
        var fromIndex = Array.IndexOf(e.Args, "--updated-from");
        if (fromIndex >= 0)
        {
            var from = fromIndex + 1 < e.Args.Length ? "v" + e.Args[fromIndex + 1] : "önceki sürüm";
            dialogs.Notify("Güncellendi", $"{from} → {updates.CurrentVersion}", NotifyKind.Success);
        }
        _ = updates.StartupCheckAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    private static ServiceProvider ConfigureServices()
    {
        var s = new ServiceCollection();

        // Temel
        s.AddSingleton(new AppPaths());
        s.AddSingleton<IAppLogger, FileAppLogger>();
        s.AddSingleton<ICommandRunner, CommandRunner>();
        s.AddSingleton<IPrivilegeService, AdminPrivilegeService>();
        s.AddSingleton<IAntiCheatGuard, AntiCheatGuard>();
        s.AddSingleton<ISettingsStore, JsonSettingsStore>();
        s.AddSingleton<IProfileRepository, JsonProfileRepository>();
        s.AddSingleton<ITelemetryRuleRepository, JsonTelemetryRuleRepository>();
        s.AddSingleton<IGameLibraryScanner, GameLibraryScanner>();
        s.AddSingleton<IGameArtworkProvider, GameArtworkProvider>();
        s.AddSingleton<IUpdateService, GitHubUpdateService>();

        // Yedekleme: geri yükleyiciler tembel çözülür (tweaker'lar da IStateBackupManager'a bağımlı → döngü yok).
        s.AddSingleton<Func<IEnumerable<IStateRestorer>>>(sp => () => sp.GetServices<IStateRestorer>());
        s.AddSingleton<IStateBackupManager, StateBackupManager>();

        // Tweaker'lar: hem kendi arabirimleri hem IStateRestorer olarak aynı örnek.
        AddRestorable<IServiceTweaker, WindowsServiceTweaker>(s);
        AddRestorable<IScheduledTaskTweaker, ScheduledTaskTweaker>(s);
        AddRestorable<IProcessTweaker, ProcessTweaker>(s);
        AddRestorable<IConfigTelemetryPatcher, ConfigTelemetryPatcher>(s);
        AddRestorable<IPowerPlanManager, PowerPlanManager>(s);
        AddRestorable<IEtwSessionManager, EtwSessionManager>(s);
        AddRestorable<IRegistryTweaker, RegistryTweaker>(s);
        AddRestorable<HostsFileBlocker, HostsFileBlocker>(s);
        AddRestorable<FirewallBlocker, FirewallBlocker>(s);
        s.AddSingleton<INetworkBlocker, NetworkBlocker>();
        s.AddSingleton<IProcessWatcher, PollingProcessWatcher>();

        // Uygulama katmanı
        s.AddSingleton<OptimizationEngine>();
        s.AddSingleton<HelperProcessMonitor>();
        s.AddSingleton<GameSessionCoordinator>();

        // Sunum: WPF-UI gezinme, snackbar ve sayfalar
        s.AddNavigationViewPageProvider();
        s.AddSingleton<INavigationService, NavigationService>();
        s.AddSingleton<ISnackbarService, SnackbarService>();
        s.AddSingleton<IDialogService, DialogService>();

        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<GeneralOptimizationViewModel>();
        s.AddSingleton<AboutViewModel>();
        s.AddSingleton<UpdateViewModel>();
        s.AddSingleton<MainViewModel>();
        s.AddSingleton<GameLibraryViewModel>();

        s.AddSingleton<LibraryPage>();
        s.AddSingleton<GeneralPage>();
        s.AddSingleton<ProfilesPage>();
        s.AddSingleton<ActivityPage>();
        s.AddSingleton<SettingsPage>();
        s.AddSingleton<AboutPage>();
        s.AddSingleton<MainWindow>();

        return s.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static void AddRestorable<TService, TImpl>(IServiceCollection s)
        where TService : class
        where TImpl : class, TService, IStateRestorer
    {
        s.AddSingleton<TImpl>();
        if (typeof(TService) != typeof(TImpl)) s.AddSingleton<TService>(sp => sp.GetRequiredService<TImpl>());
        s.AddSingleton<IStateRestorer>(sp => sp.GetRequiredService<TImpl>());
    }

    private static void OnUnhandled(IAppLogger log, DispatcherUnhandledExceptionEventArgs args)
    {
        log.Error("Beklenmeyen hata", args.Exception);
        MessageBox.Show(
            $"Beklenmeyen bir hata oluştu:\n{args.Exception.Message}\n\nYapılan değişiklikler backup_state.json'da kayıtlıdır; " +
            "'Varsayılanlara Geri Dön' ile geri alabilirsiniz.",
            "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        args.Handled = true;
    }
}
