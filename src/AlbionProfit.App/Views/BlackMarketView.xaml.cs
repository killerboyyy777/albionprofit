using System.Windows.Controls;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.Views;

public partial class BlackMarketView : UserControl
{
    private readonly SelectionDebouncer _selection;

    public BlackMarketView()
    {
        InitializeComponent();
        _selection = new SelectionDebouncer(async (itemId, cancellationToken) =>
        {
            await AppServices.Snapshots.GetQuotesAsync([itemId], cancellationToken: cancellationToken)
                .ConfigureAwait(true);
            await AppServices.Snapshots.RefreshHotSetAsync([itemId], cancellationToken).ConfigureAwait(true);
        });
    }

    private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _selection.Select((DataContext as ViewModels.BlackMarketViewModel)?.SelectedRow?.ItemId);
}
