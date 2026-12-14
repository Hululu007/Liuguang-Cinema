using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace TV.Models;

// Bindings keep the same collection. One reset avoids a layout pass per episode.
public sealed class EpisodeCollection : ObservableCollection<Episode>
{
    internal static IReadOnlyList<Episode> Visible(PlaybackLine? line, string? filter, bool reversed)
    {
        if (line is null) return [];
        var term = filter?.Trim();
        if (string.IsNullOrEmpty(term) && !reversed) return line.Episodes;
        IEnumerable<Episode> rows = line.Episodes;
        if (!string.IsNullOrEmpty(term))
            rows = rows.Where(ep => ep.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase));
        return (reversed ? rows.Reverse() : rows).ToArray();
    }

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
