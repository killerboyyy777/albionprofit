using System.Windows.Controls;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.Views;

public partial class BlackMarketView : UserControl
{
    public BlackMarketView() => InitializeComponent();

    private async void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not ViewModels.BlackMarketViewModel viewModel || viewModel.SelectedRow is null) return;
        var itemId = viewModel.SelectedRow.ItemId;
        await AppServices.Snapshots.GetQuotesAsync([itemId]).ConfigureAwait(true);
        await AppServices.Snapshots.RefreshHotSetAsync([itemId]).ConfigureAwait(true);
    }
}
