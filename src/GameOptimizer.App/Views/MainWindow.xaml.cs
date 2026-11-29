using System.ComponentModel;
using System.Windows.Threading;
using GameOptimizer.App.ViewModels;
using GameOptimizer.App.Views.Pages;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GameOptimizer.App.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private bool _closeConfirmed;
    private bool _restoreInProgress;

    public MainWindow(MainViewModel viewModel, INavigationViewPageProvider pageProvider, INavigationService navigation,
        ISnackbarService snackbar)
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        var forcedTheme = PreviewThemeOverride();
        ApplySystemTheme(forcedTheme);
        InitializeComponent();
        if (App.IsUiPreview) AppTitleBar.Title += "  —  önizleme";

        RootNavigation.SetPageProviderService(pageProvider);
        navigation.SetNavigationControl(RootNavigation);
        snackbar.SetSnackbarPresenter(SnackbarPresenter);

        Loaded += (_, _) =>
        {
            // Windows açık/koyu tema ve vurgu rengi değişikliklerini canlı izle (Windows 10'da Mica yerine düz arka plan).
            if (forcedTheme is null) SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
            RootNavigation.Navigate(typeof(LibraryPage));
        };
    }

    /// <summary>Yalnızca DEBUG önizlemesinde: GTO_UI_THEME=light|dark ile iki temayı da test edebilmek için.</summary>
    private static ApplicationTheme? PreviewThemeOverride()
    {
        if (!App.IsUiPreview) return null;
        return Environment.GetEnvironmentVariable("GTO_UI_THEME")?.ToLowerInvariant() switch
        {
            "light" => ApplicationTheme.Light,
            "dark" => ApplicationTheme.Dark,
            _ => null,
        };
    }

    private static void ApplySystemTheme(ApplicationTheme? forced)
    {
        if (forced is { } f)
        {
            ApplicationThemeManager.Apply(f, WindowBackdropType.Mica, true);
            return;
        }
        var theme = ApplicationThemeManager.GetSystemTheme() switch
        {
            SystemTheme.Light or SystemTheme.Sunrise or SystemTheme.Flow or SystemTheme.HCWhite => ApplicationTheme.Light,
            _ => ApplicationTheme.Dark,
        };
        ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeConfirmed) return;

        // Aktif oyun oturumu yoksa normal şekilde kapan.
        if (!_viewModel.HasActiveGameSessions) return;

        // Aktif oturum var: kapanmayı iptal et. Async geri alma ve ardından gelen Close() çağrısı,
        // kapanma olayı BİTTİKTEN sonra Dispatcher kuyruğunda çalışır. (Closing içinden Close() çağırmak
        // WPF'te InvalidOperationException verir — await zaman uyumlu tamamlansa bile.)
        e.Cancel = true;
        if (_restoreInProgress) return;
        _restoreInProgress = true;

        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await _viewModel.ConfirmAndRestoreOnExitAsync();
            }
            finally
            {
                _restoreInProgress = false;
                _closeConfirmed = true;
                Close();
            }
        }, DispatcherPriority.Background);
    }
}
