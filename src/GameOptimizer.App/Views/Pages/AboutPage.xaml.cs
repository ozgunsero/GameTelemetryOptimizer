using System.Windows.Controls;
using GameOptimizer.App.ViewModels;

namespace GameOptimizer.App.Views.Pages;

public partial class AboutPage : Page
{
    public AboutPage(AboutViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
