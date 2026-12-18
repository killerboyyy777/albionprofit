using System.Windows;

namespace AlbionProfit.App.Common;

/// <summary>Marshals capture/timer callbacks onto the WPF dispatcher; inline when headless.</summary>
public static class UiDispatch
{
    public static void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }
}
