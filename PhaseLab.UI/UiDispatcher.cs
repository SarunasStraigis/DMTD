using PhaseLab.Api;
using System.Windows;
using System.Windows.Threading;

namespace PhaseLab.UI;

public static class UiDispatcher
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultAsyncTimeout = TimeSpan.FromSeconds(15);

    public static T Invoke<T>(Func<T> action, TimeSpan? timeout = null)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new ModuleApiException("UI thread is not available.", 503);

        if (dispatcher.CheckAccess())
        {
            return action();
        }

        var effectiveTimeout = timeout ?? DefaultTimeout;
        var operation = dispatcher.InvokeAsync(action, DispatcherPriority.Send);
        try
        {
            if (operation.Task.Wait(effectiveTimeout))
            {
                return operation.Task.GetAwaiter().GetResult();
            }
        }
        catch (AggregateException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }

        operation.Abort();
        throw new ModuleApiException("UI thread is busy (a dialog may be open); retry shortly.", 503);
    }

    public static void Invoke(Action action, TimeSpan? timeout = null) =>
        Invoke(() =>
        {
            action();
            return true;
        }, timeout);

    public static async Task InvokeAsync(
        Func<Task> action,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new ModuleApiException("UI thread is not available.", 503);

        var effectiveTimeout = timeout ?? DefaultAsyncTimeout;
        if (dispatcher.CheckAccess())
        {
            await action().WaitAsync(effectiveTimeout, cancellationToken);
            return;
        }

        var operation = dispatcher.InvokeAsync(action, DispatcherPriority.Send);
        try
        {
            var innerTask = await operation.Task.WaitAsync(effectiveTimeout, cancellationToken);
            await innerTask.WaitAsync(effectiveTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            operation.Abort();
            throw new ModuleApiException("UI thread is busy (a dialog may be open); retry shortly.", 503);
        }
    }
}
