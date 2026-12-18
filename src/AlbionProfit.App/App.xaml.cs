using System.Windows;
using AlbionProfit.App.Services;
using AlbionProfit.App.Views;

namespace AlbionProfit.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            await AppServices.InitializeAsync().ConfigureAwait(true);
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "AlbionProfit startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
