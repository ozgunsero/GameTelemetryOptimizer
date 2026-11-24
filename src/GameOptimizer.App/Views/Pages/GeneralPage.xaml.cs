using System.Windows.Controls;
using GameOptimizer.App.ViewModels;

namespace GameOptimizer.App.Views.Pages;

public partial class GeneralPage : Page
{
    public GeneralPage(GeneralOptimizationViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
