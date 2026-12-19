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
        return Filter(line.Episodes, filter, reversed);
    }

    internal static IReadOnlyList<Episode> Filter(IReadOnlyList<Episode> episodes,string? filter,bool reversed)
    {
        var term = filter?.Normalize(System.Text.NormalizationForm.FormKC).Trim();
        if (string.IsNullOrEmpty(term) && !reversed) return episodes;
        IEnumerable<Episode> rows = episodes;
        if (!string.IsNullOrEmpty(term))
        {
            // Prefer an actual part number to substrings ("1" must not lead to "10").
            if (int.TryParse(term,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var n))
            {
                var exact=episodes.Where(ep=>EpisodeNames.Part(EpisodeNames.Key(ep.Name))?.Number==n).ToArray();
                if (exact.Length>0) return reversed ? exact.Reverse().ToArray() : exact;
                var position=n-1;
                return (uint)position<(uint)episodes.Count && EpisodeNames.Part(EpisodeNames.Key(episodes[position].Name))==null ?
                    [episodes[position]] : [];
            }
            rows = rows.Where(ep => ep.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase));
        }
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
