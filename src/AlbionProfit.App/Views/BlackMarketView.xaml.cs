using System.Windows.Controls;

namespace AlbionProfit.App.Views;

public partial class BlackMarketView : UserControl
{
    public BlackMarketView() => InitializeComponent();

    /// <summary>Inspecting a row fetches a fresh quote and folds the item into the hot set.</summary>
    private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        (DataContext as ViewModels.BlackMarketViewModel)?.NotifySelectionChanged();
}
