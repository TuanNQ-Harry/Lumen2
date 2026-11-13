using System.Windows;

namespace Lumen2.App.Helpers;

/// <summary>Shared UI thread marshaling helper avoiding duplicated dispatcher checks across ViewModels.</summary>
public static class UiDispatcher
{
    /// <summary>Posts <paramref name="action"/> asynchronously to a custom runner or active WPF Application dispatcher.</summary>
    public static void Post(Action<Action>? customDispatch, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (customDispatch is not null)
        {
            customDispatch(action);
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null &&
            !dispatcher.HasShutdownStarted &&
            !dispatcher.HasShutdownFinished &&
            dispatcher.Thread.IsAlive &&
            !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
            return;
        }

        action();
    }

    /// <summary>Executes <paramref name="action"/> on the active WPF dispatcher when off-thread, or directly otherwise.</summary>
    public static async Task InvokeAsync(Action<Action>? customDispatch, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (customDispatch is not null)
        {
            customDispatch(action);
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null &&
            !dispatcher.HasShutdownStarted &&
            !dispatcher.HasShutdownFinished &&
            dispatcher.Thread.IsAlive &&
            !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(action);
            return;
        }

        action();
    }
}
