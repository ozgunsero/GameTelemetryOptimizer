using System.Windows.Controls;
using GameOptimizer.App.ViewModels;

namespace GameOptimizer.App.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
