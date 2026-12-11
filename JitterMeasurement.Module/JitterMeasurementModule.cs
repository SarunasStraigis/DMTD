using JitterMeasurement.Module.Api;
using JitterMeasurement.Module.ViewModels;
using JitterMeasurement.Module.Views;
using PhaseLab.Api;
using PhaseLab.UI;
using System.Windows;
using System.Windows.Controls;

namespace JitterMeasurement.Module;

public sealed class JitterMeasurementModule : IMeasurementModule
{
    private MainViewModel? _viewModel;
    private JitterView? _view;
    private JitterCaptureToolbar? _toolbar;
    private JitterApiModule? _api;

    public string Id => "jitter";
    public string DisplayName => "Jitter Measurement";

    public UserControl View => _view ??= new JitterView(ViewModel);

    public FrameworkElement ToolbarView => _toolbar ??= new JitterCaptureToolbar(ViewModel);

    public IMeasurementApiModule? Api => _api ??= new JitterApiModule(ViewModel);

    private MainViewModel ViewModel => _viewModel ??= new MainViewModel();

    public void Activate()
    {
        // Restore UI from saved settings on show.
    }

    public void Deactivate()
    {
        if (_viewModel is { IsCapturing: true })
        {
            _viewModel.StartStopCommand.Execute(null);
        }
    }

    public void Dispose() => _viewModel?.Dispose();
}
