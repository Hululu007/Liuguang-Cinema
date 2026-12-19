using System.Diagnostics;
using TV.Models;

namespace TV.Services.Vod;

internal sealed class SearchPredictions(string query)
{
    private readonly SearchRelevance _matcher = new(query);
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Title,int Score)> _ranked = [];

    internal void Add(IEnumerable<string> titles,int tier,CancellationToken token)
    {
        foreach (var raw in titles)
        {
            token.ThrowIfCancellationRequested();
            var name = raw?.Trim();
            if (!Displayable(name) || _seen.Contains(name!)) continue;
            var score = _matcher.Title(name);
            if (tier < 2 && score < 530) continue;
            _seen.Add(name!);
            _ranked.Add((name!,score-tier*12));
        }
    }

    internal static bool Displayable(string? name) => name is { Length: >= 1 and <= 128 } &&
        !name.Any(char.IsControl) && !name.Contains("://",StringComparison.Ordinal);

    internal string[] Best() => _ranked.OrderByDescending(x=>x.Score).ThenBy(x=>x.Title.Length)
        .Take(8).Select(x=>x.Title).ToArray();
}

internal static class SearchAttempts
{
    // Keep the original answer and verification flow intact. The small optional
    // retry shares the caller's concurrency slot, site deadline and cancellation.
    internal static async Task<(CmsResponse Page,bool Expanded)> RunAsync(string query, string? alternate,
        Func<string,CancellationToken,Task<CmsResponse>> search, TimeSpan budget,
        CancellationToken deadline, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        var page = await search(query,deadline).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (page.List.Count != 0 || page.PageCount > 1 || alternate == null || query == alternate)
            return (page,false);
        var remaining = Math.Min(2400, (budget-Stopwatch.GetElapsedTime(start)).TotalMilliseconds);
        if (remaining < 750) return (page,false);
        using var retry = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        retry.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        try
        {
            var extra = await search(alternate,retry.Token).ConfigureAwait(false);
            retry.Token.ThrowIfCancellationRequested();
            if (extra.List.Count > 0) return (extra,true);
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is not OutOfMemoryException)
        {
            Diagnostics.Log("本次未获得扩展搜索结果 " + e.GetType().Name);
        }
        token.ThrowIfCancellationRequested();
        return (page,false);
    }
}
