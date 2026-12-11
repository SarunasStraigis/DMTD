using JitterMeasurement.Module.ViewModels;
using System.Windows.Controls;

namespace JitterMeasurement.Module.Views;

public partial class JitterCaptureToolbar : UserControl
{
    public JitterCaptureToolbar(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
