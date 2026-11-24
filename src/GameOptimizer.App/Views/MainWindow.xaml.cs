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

        ApplySystemTheme();
        InitializeComponent();
        if (App.IsUiPreview) AppTitleBar.Title += "  —  Arayüz önizleme (yönetici değil, sistem değişikliği yapılmaz)";

        RootNavigation.SetPageProviderService(pageProvider);
        navigation.SetNavigationControl(RootNavigation);
        snackbar.SetSnackbarPresenter(SnackbarPresenter);

        Loaded += (_, _) =>
        {
            // Windows açık/koyu tema ve vurgu rengi değişikliklerini canlı izle (Windows 10'da Mica yerine düz arka plan).
            SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
            RootNavigation.Navigate(typeof(LibraryPage));
        };
    }

    private static void ApplySystemTheme()
    {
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
