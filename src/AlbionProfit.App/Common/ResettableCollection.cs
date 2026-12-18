using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace AlbionProfit.App.Common;

/// <summary>
/// ObservableCollection with one bulk Reset notification instead of one Add per row.
/// Used by grid view models that refresh whole result sets.
/// </summary>
public sealed class ResettableCollection<T> : ObservableCollection<T>
{
    public void ResetWith(IEnumerable<T> items)
    {
        var replacement = items.ToList();
        Items.Clear();
        foreach (var item in replacement) Items.Add(item);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
