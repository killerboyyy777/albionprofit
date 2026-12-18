using System.Windows;

namespace AlbionProfit.App.Common;

/// <summary>Marshals capture/timer callbacks onto the WPF dispatcher; inline when headless.</summary>
public static class UiDispatch
{
    /// <summary>Non-blocking marshal; safe from event callbacks that must not wait on the UI thread.</summary>
    public static void BeginInvoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.BeginInvoke(action);
    }

    public static void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }
}
