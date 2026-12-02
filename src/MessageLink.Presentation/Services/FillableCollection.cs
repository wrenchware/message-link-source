using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MessageLink.Presentation.Services;

// An ObservableCollection that can be filled from empty with one change notification. Inserted one at a time, a cached
// inbox of 246 rows is 246 inserts, each handled by the list control on the interface thread: about 50 ms of a 240 ms
// launch stall (the rest is the shell's first layout). A reset tells the list once that the contents are new, and it
// lays them out once.
// Only an empty collection is filled this way, so no selection, scroll position or row identity is replaced by it.
public sealed class FillableCollection<T> : ObservableCollection<T>
{
    public void Fill(IEnumerable<T> items)
    {
        if (Count != 0) throw new InvalidOperationException("Only an empty collection is filled at once.");
        CheckReentrancy();
        foreach (var item in items) Items.Add(item);
        if (Count == 0) return;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
