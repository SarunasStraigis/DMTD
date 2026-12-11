using Dmtd.Module.ViewModels;
using System.Windows.Controls;

namespace Dmtd.Module.Views;

public partial class DmtdCaptureToolbar : UserControl
{
    public DmtdCaptureToolbar(DmtdViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
