using System.Windows.Controls;
using GameOptimizer.App.ViewModels;

namespace GameOptimizer.App.Views.Pages;

public partial class ActivityPage : Page
{
    public ActivityPage(MainViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
