using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Lumen2.App.Helpers;

/// <summary>
/// <see cref="ObservableCollection{T}"/> that supports replacing all elements with a single Reset notification
/// and tracks mutations via <see cref="MutationVersion"/>.
/// </summary>
public class BulkObservableCollection<T> : ObservableCollection<T>
{
    private int _mutationVersion;

    /// <summary>Monotonic counter incremented whenever items in the collection change.</summary>
    public int MutationVersion => _mutationVersion;

    /// <summary>Replaces all items in the collection and raises a single Reset notification.</summary>
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();

        if (Count == 0 && items.Count == 0)
        {
            return;
        }

        Items.Clear();
        if (Items is List<T> backingList)
        {
            backingList.EnsureCapacity(items.Count);
        }

        for (int i = 0; i < items.Count; i++)
        {
            Items.Add(items[i]);
        }

        _mutationVersion++;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void ClearItems()
    {
        _mutationVersion++;
        base.ClearItems();
    }

    protected override void InsertItem(int index, T item)
    {
        _mutationVersion++;
        base.InsertItem(index, item);
    }

    protected override void RemoveItem(int index)
    {
        _mutationVersion++;
        base.RemoveItem(index);
    }

    protected override void SetItem(int index, T item)
    {
        _mutationVersion++;
        base.SetItem(index, item);
    }
}
