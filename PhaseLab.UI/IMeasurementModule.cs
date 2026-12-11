using System.Windows;
using System.Windows.Controls;
using PhaseLab.Api;

namespace PhaseLab.UI;

public interface IMeasurementModule : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    UserControl View { get; }
    FrameworkElement? ToolbarView => null;
    IMeasurementApiModule? Api { get; }
    void Activate();
    void Deactivate();
}
