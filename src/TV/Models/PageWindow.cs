namespace TV.Models;

internal static class PageWindow
{
    // Start near the last screen. A short first page can be followed without a wheel gesture.
    internal static bool NeedsPage(double viewport, double extent, double offset)
    {
        if (!double.IsFinite(viewport + extent + offset) || viewport <= 0 || extent <= 0 || offset < 0) return false;
        return extent - viewport - offset <= Math.Clamp(viewport * .85, 240, 1100);
    }

    // Keep the current virtualized list and its scroll anchor alive on cache refresh and sorted paging.
    internal static void Reconcile<T>(IList<T> target, IReadOnlyList<T> source, int skip = 0) where T : class
    {
        skip = Math.Clamp(skip, 0, source.Count);
        var count = source.Count - skip;
        for (var i = 0; i < count; i++)
        {
            var item = source[i + skip];
            if (i >= target.Count) target.Add(item);
            else if (!ReferenceEquals(target[i], item)) target[i] = item;
        }
        if (count == 0) { if (target.Count != 0) target.Clear(); return; }
        while (target.Count > count) target.RemoveAt(target.Count - 1);
    }

    // Some upstream APIs repeat the final page forever or overlap page boundaries.
    internal static List<T> NewRows<T, TKey>(IEnumerable<T> existing, IEnumerable<T> next, Func<T, TKey> key)
    {
        var seen = existing.Select(key).ToHashSet();
        return next.Where(item => seen.Add(key(item))).ToList();
    }
}
