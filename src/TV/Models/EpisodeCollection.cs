using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace TV.Models;

// Bindings keep the same collection. One reset avoids a layout pass per episode.
public sealed class EpisodeCollection : ObservableCollection<Episode>
{
    internal void Replace(IReadOnlyList<Episode> episodes)
    {
        if (Count == episodes.Count && this.SequenceEqual(episodes, ReferenceEqualityComparer.Instance)) return;
        CheckReentrancy();
        Items.Clear();
        foreach (var episode in episodes) Items.Add(episode);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
