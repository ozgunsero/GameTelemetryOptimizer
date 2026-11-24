using System.Windows.Controls;
using GameOptimizer.App.ViewModels;

namespace GameOptimizer.App.Views.Pages;

public partial class ProfilesPage : Page
{
    public ProfilesPage(MainViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
