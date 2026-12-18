using System.Windows.Controls;
using AlbionProfit.App.Services;
using AlbionProfit.App.ViewModels;

namespace AlbionProfit.App.Views;

public partial class FlipperView : UserControl
{
    public FlipperView() => InitializeComponent();

    /// <summary>Inspecting a row fetches a fresh quote and folds the item into the hot set.</summary>
    private async void FlipGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not FlipperViewModel viewModel || viewModel.SelectedRow is null) return;
        var itemId = viewModel.SelectedRow.ItemId;
        await AppServices.Snapshots.GetQuotesAsync([itemId]).ConfigureAwait(true);
        await AppServices.Snapshots.RefreshHotSetAsync([itemId]).ConfigureAwait(true);
    }
}
