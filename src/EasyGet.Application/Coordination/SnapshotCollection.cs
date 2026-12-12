using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace EasyGet.Services;

/// <summary>Publishes a complete view snapshot in a single WPF-compatible reset.</summary>
public sealed class SnapshotCollection<T> : ObservableCollection<T>
{
    internal void ReplaceWith(IEnumerable<T> source)
    {
        if (ReferenceEquals(this, source))
            return;
        // Materialize lazy projections before replacing the list they may enumerate.
        IReadOnlyList<T> snapshot = source switch
        {
            T[] array => array,
            List<T> list => list,
            _ => source.ToArray()
        };
        CheckReentrancy();
        var sizeChanged = Count != snapshot.Count;
        Items.Clear();
        foreach (var item in snapshot)
            Items.Add(item);
        if (sizeChanged)
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
