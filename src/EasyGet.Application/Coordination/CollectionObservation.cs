using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace EasyGet.Services;

internal static class CollectionObservation
{
    /// <summary>Track additions incrementally and release subscriptions on Clear or snapshot replacement.</summary>
    public static Action ObserveItems<T>(this ObservableCollection<T> source,
        PropertyChangedEventHandler itemChanged, Action membershipChanged) where T : class, INotifyPropertyChanged
    {
        var tracked = new Dictionary<T, int>(ReferenceEqualityComparer.Instance);
        void Add(T item)
        {
            var count = tracked.GetValueOrDefault(item);
            if (count == 0)
                item.PropertyChanged += itemChanged;
            tracked[item] = count + 1;
        }

        foreach (var item in source)
            Add(item);
        void OnChanged(object? sender, NotifyCollectionChangedEventArgs change)
        {
            if (change.Action == NotifyCollectionChangedAction.Reset)
            {
                foreach (var item in tracked.Keys)
                    item.PropertyChanged -= itemChanged;
                tracked.Clear();
                foreach (var item in source)
                    Add(item);
            }
            else if (change.Action != NotifyCollectionChangedAction.Move)
            {
                if (change.OldItems != null)
                    foreach (T item in change.OldItems)
                        if (--tracked[item] == 0)
                        {
                            tracked.Remove(item);
                            item.PropertyChanged -= itemChanged;
                        }
                if (change.NewItems != null)
                    foreach (T item in change.NewItems)
                        Add(item);
            }
            membershipChanged();
        }

        source.CollectionChanged += OnChanged;
        return () =>
        {
            source.CollectionChanged -= OnChanged;
            foreach (var item in tracked.Keys)
                item.PropertyChanged -= itemChanged;
            tracked.Clear();
        };
    }
}
