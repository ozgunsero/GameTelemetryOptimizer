using System.Windows.Controls;
using GameOptimizer.App.ViewModels;

namespace GameOptimizer.App.Views.Pages;

public partial class LibraryPage : Page
{
    public LibraryPage(GameLibraryViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        // İlk açılışta kütüphaneyi otomatik tara (salt-okunur işlem).
        Loaded += async (_, _) => await viewModel.EnsureScannedAsync();
    }
}
