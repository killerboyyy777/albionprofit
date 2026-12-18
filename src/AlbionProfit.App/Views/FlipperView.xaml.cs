using System.Windows.Controls;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

namespace AlbionProfit.App.Views;

public partial class FlipperView : UserControl
{
    private readonly SelectionDebouncer _selection;

    public FlipperView()
    {
        InitializeComponent();
        _selection = new SelectionDebouncer(async (itemId, cancellationToken) =>
        {
            await AppServices.Snapshots.GetQuotesAsync([itemId], cancellationToken: cancellationToken)
                .ConfigureAwait(true);
            await AppServices.Snapshots.RefreshHotSetAsync([itemId], cancellationToken).ConfigureAwait(true);
        });
    }

    /// <summary>Inspecting a row fetches a fresh quote and folds the item into the hot set.</summary>
    private void FlipGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _selection.Select((DataContext as FlipperViewModel)?.SelectedRow?.ItemId);
}
