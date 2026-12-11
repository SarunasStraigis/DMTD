using Dmtd.Module;
using JitterMeasurement.Module;
using PhaseLab.Api;
using PhaseLab.Api.Host;
using PhaseLab.Shell.Services;
using PhaseLab.UI;
using System.Windows;
using System.Windows.Threading;

namespace PhaseLab.Shell;

public partial class App : Application
{
    private PhaseLabApiHost? _apiHost;
    private IReadOnlyList<IMeasurementModule> _modules = Array.Empty<IMeasurementModule>();

    private async void OnStartup(object sender, StartupEventArgs e)
    {
        var settings = ShellSettingsStore.Load();
        ThemeService.Initialize(settings.Theme);

        _modules =
        [
            new DmtdMeasurementModule(),
            new JitterMeasurementModule()
        ];

        var apiStartupError = await StartApiHostAsync(settings);

        MainWindow = new MainWindow(_modules, settings, apiStartupError);
        MainWindow.Show();

        _ = Dispatcher.InvokeAsync(CheckForUpdatesDeferred, DispatcherPriority.ApplicationIdle);
    }

    private static async void CheckForUpdatesDeferred()
    {
        await UpdateService.CheckForUpdatesAsync();
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
        if (_apiHost is not null)
        {
            var host = _apiHost;
            _apiHost = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                Task.Run(() => host.StopAsync(cts.Token)).Wait(TimeSpan.FromSeconds(4));
                Task.Run(() => host.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Best-effort shutdown.
            }
        }

        foreach (var module in _modules)
        {
            module.Deactivate();
            module.Dispose();
        }

        ThemeService.Shutdown();
    }

    private async Task<string?> StartApiHostAsync(ShellSettings settings)
    {
        if (!settings.ApiEnabled)
        {
            return null;
        }

        var apiModules = _modules
            .Select(m => m.Api)
            .OfType<IMeasurementApiModule>()
            .ToList();

        if (apiModules.Count == 0)
        {
            return null;
        }

        var registry = new ModuleApiRegistry(apiModules);
        var host = new PhaseLabApiHost();
        try
        {
            await host.StartAsync(registry, new PhaseLabApiOptions { Port = settings.ApiPort });
            _apiHost = host;
            return null;
        }
        catch (Exception ex)
        {
            await host.DisposeAsync();
            return ex.Message;
        }
    }
}
