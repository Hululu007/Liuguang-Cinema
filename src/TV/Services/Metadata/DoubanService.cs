using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using TV.Models;
using TV.Services.Http;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Metadata;

public sealed class DoubanService : IDisposable
{
    private static readonly Dictionary<string, string> BrowserHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36",
        ["Accept-Language"] = "zh-CN,zh;q=0.9"
    };

    private readonly SourceHttpClient _http;
    private readonly DatabaseService _database;
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly SemaphoreSlim _coverLock = new(3, 3);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<DoubanMetadata?>> _pending = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<DoubanMetadata?>> _pendingCovers = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DoubanMetadata? Value, long ExpiresAt)> _coverMemory = new();
    private DateTimeOffset _lastRequest = DateTimeOffset.MinValue;
    private long _nextCoverTick;
    private bool? _enabledCache;
    private DateTimeOffset _enabledCachedAt = DateTimeOffset.MinValue;

    public DoubanService(SourceHttpClient http, DatabaseService database)
    {
        _http = http;
        _database = database;
    }

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        if (_enabledCache.HasValue && DateTimeOffset.UtcNow - _enabledCachedAt < TimeSpan.FromSeconds(15))
            return _enabledCache.Value;
        var enabled = !string.Equals(await _database.GetSettingAsync("douban.enabled", cancellationToken).ConfigureAwait(false), "false", StringComparison.OrdinalIgnoreCase);
        _enabledCache = enabled;
        _enabledCachedAt = DateTimeOffset.UtcNow;
        return enabled;
    }

    /// <summary>
    /// Fast, unthrottled autocomplete lookup against Douban's lightweight JSON suggest endpoint.
    /// Does not contend with the 900ms background poster-scraping lock, delivering predictions in ~80-180ms.
    /// </summary>
    public async Task<IReadOnlyList<string>> SuggestTitlesAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || !await IsEnabledAsync(cancellationToken).ConfigureAwait(false))
            return [];
        var url = "https://movie.douban.com/j/subject_suggest?q=" + Uri.EscapeDataString(query.Trim());
        var headers = new Dictionary<string, string>(BrowserHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://www.douban.com/"
        };
        var json = await _http.GetStringAsync(url, headers, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        var titles = new List<string>(8);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = ReadSubjectString(item, "title").Trim();
            if (title.Length > 0) titles.Add(title);
            if (titles.Count >= 8) break;
        }
        return titles;
    }

    public async Task<IReadOnlyList<VodItem>> GetTrendingAsync(CancellationToken token)
    {
        if (!await IsEnabledAsync(token).ConfigureAwait(false)) return [];
        const string key = "douban.trending.movies";
        var cached = await _database.GetMetadataAsync(key, token).ConfigureAwait(false);
        var previous = cached is null ? [] : ReadTrending(cached.Json);
        if (cached is not null && cached.ExpiresAt > DateTimeOffset.UtcNow) return previous;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var json = await ThrottledGetStringAsync("https://movie.douban.com/j/search_subjects?type=movie&tag=%E7%83%AD%E9%97%A8&page_limit=24&page_start=0", deadline.Token).ConfigureAwait(false);
            var items = ReadTrending(json);
            if (items.Count == 0) return previous;
            await _database.SaveMetadataAsync(key, json, DateTimeOffset.UtcNow.AddHours(6), deadline.Token).ConfigureAwait(false);
            return items;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or InvalidDataException or InvalidOperationException or JsonException)
        {
            Diagnostics.Log($"豆瓣推荐不可用: {ex.Message}");
            return previous;
        }
    }

    internal static IReadOnlyList<VodItem> ReadTrending(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("subjects", out var subjects) || subjects.ValueKind != JsonValueKind.Array) return [];
            var items = new List<VodItem>();
            foreach (var subject in subjects.EnumerateArray().Take(40))
            {
                var id = ReadSubjectString(subject, "id");
                var title = ReadSubjectString(subject, "title");
                if (id.Length == 0 || !id.All(char.IsAsciiDigit) || title.Length == 0) continue;
                items.Add(new VodItem
                {
                    Id = "msearch:douban:" + id, Name = title, DoubanId = id, SiteName = "豆瓣推荐",
                    Rating = ReadSubjectString(subject, "rate"), Picture = ReadSubjectString(subject, "cover")
                });
            }
            return items;
        }
        catch (JsonException) { return []; }
    }

    private static string ReadSubjectString(JsonElement subject, string name) =>
        subject.ValueKind == JsonValueKind.Object && subject.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;

    public Task<DoubanMetadata?> GetMetadataAsync(VodItem item, CancellationToken cancellationToken = default)
    {
        var title = PlaybackParsing.CleanTitle(item.Name);
        var key = $"{Normalize(title)}|{item.Year}";
        return _pending.GetOrAdd(key, _ => GetCoreAsync(key, title, item.Year, CancellationToken.None)).WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Fast, cached cover-only lookup using Douban's lightweight JSON suggest endpoint (~100ms).
    /// Used to automatically backfill missing or broken covers on list/search/home cards without
    /// scraping full HTML pages or blocking behind the 900ms detail-metadata lock.
    /// </summary>
    public Task<DoubanMetadata?> GetCoverAsync(VodItem item, CancellationToken cancellationToken = default)
    {
        var title = PlaybackParsing.CleanTitle(item.Name);
        var norm = Normalize(title);
        if (norm.Length < 2) return Task.FromResult<DoubanMetadata?>(null);
        var year = item.Year?.Trim() ?? string.Empty;
        var key = $"{norm}|{year}";
        if (_coverMemory.TryGetValue(key, out var hit) && hit.ExpiresAt > Environment.TickCount64)
            return Task.FromResult(hit.Value);
        return _pendingCovers.GetOrAdd(key, _ => GetCoverCoreAsync(key, title, year, CancellationToken.None)).WaitAsync(cancellationToken);
    }

    private async Task<DoubanMetadata?> GetCoverCoreAsync(string key, string title, string year, CancellationToken cancellationToken)
    {
        try
        {
            if (!await IsEnabledAsync(cancellationToken).ConfigureAwait(false)) return null;
            // Reuse full metadata cache if already present.
            var fullCached = await _database.GetMetadataAsync(key, cancellationToken).ConfigureAwait(false);
            if (fullCached is not null && fullCached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                var fullMeta = ReadMetadata(fullCached.Json);
                if (fullMeta is not null && !string.IsNullOrWhiteSpace(fullMeta.Picture))
                {
                    CacheCoverInMemory(key, fullMeta, 30 * 60_000L);
                    return fullMeta;
                }
            }
            var coverKey = "cover:v1:" + key;
            var cached = await _database.GetMetadataAsync(coverKey, cancellationToken).ConfigureAwait(false);
            if (cached is not null && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                var meta = ReadMetadata(cached.Json);
                CacheCoverInMemory(key, meta, meta is null ? 5 * 60_000L : 30 * 60_000L);
                return meta;
            }

            await _coverLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var now = Environment.TickCount64;
                var wait = Interlocked.Read(ref _nextCoverTick) - now;
                if (wait is > 0 and <= 800) await Task.Delay((int)wait, cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _nextCoverTick, Environment.TickCount64 + 180);

                var candidates = await FetchSuggestDirectAsync(title, cancellationToken).ConfigureAwait(false);
                var best = PickBestCover(candidates, title, year);
                if (best is null && title.Contains(' '))
                {
                    var shortTitle = title.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    if (Normalize(shortTitle).Length >= 2)
                    {
                        candidates = await FetchSuggestDirectAsync(shortTitle, cancellationToken).ConfigureAwait(false);
                        best = PickBestCover(candidates, shortTitle, year);
                    }
                }
                DoubanMetadata? result = best is null ? null : new DoubanMetadata
                {
                    SubjectId = best.Id,
                    Title = best.Title,
                    Picture = UpgradeDoubanCoverUrl(best.Picture)
                };
                var json = result is null ? string.Empty : JsonSerializer.Serialize(result, JsonUtil.Options);
                var expiry = DateTimeOffset.UtcNow.Add(result is null ? TimeSpan.FromHours(4) : TimeSpan.FromDays(30));
                await _database.SaveMetadataAsync(coverKey, json, expiry, cancellationToken).ConfigureAwait(false);
                CacheCoverInMemory(key, result, result is null ? 5 * 60_000L : 30 * 60_000L);
                return result;
            }
            finally { _coverLock.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CacheCoverInMemory(key, null, 60_000L);
            return null;
        }
        finally { _pendingCovers.TryRemove(key, out _); }
    }

    private void CacheCoverInMemory(string key, DoubanMetadata? value, long ttlMs)
    {
        if (_coverMemory.Count >= 512) _coverMemory.Clear();
        _coverMemory[key] = (value, Environment.TickCount64 + ttlMs);
    }

    private async Task<List<SubjectCandidate>> FetchSuggestDirectAsync(string title, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var url = "https://movie.douban.com/j/subject_suggest?q=" + Uri.EscapeDataString(title);
        var headers = new Dictionary<string, string>(BrowserHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://movie.douban.com/"
        };
        var json = await _http.GetStringAsync(url, headers, deadline.Token).ConfigureAwait(false);
        return ParseSuggestJson(json);
    }

    internal static string UpgradeDoubanCoverUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        var clean = url.Trim();
        if (clean.StartsWith("//", StringComparison.Ordinal)) clean = "https:" + clean;
        else if (clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) clean = "https://" + clean[7..];
        if (clean.Contains("doubanio.com", StringComparison.OrdinalIgnoreCase))
            clean = clean.Replace("/s_ratio_poster/", "/m_ratio_poster/", StringComparison.OrdinalIgnoreCase);
        return clean;
    }

    private static SubjectCandidate? PickBestCover(IReadOnlyList<SubjectCandidate> candidates, string title, string year)
    {
        var best = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Picture))
            .Select(candidate => new { Candidate = candidate, Score = Score(candidate, title, year) })
            .OrderByDescending(item => item.Score)
            .FirstOrDefault();
        return best is not null && best.Score >= 80 ? best.Candidate : null;
    }

    private static List<SubjectCandidate> ParseSuggestJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        var result = new List<SubjectCandidate>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = ReadSubjectString(item, "type");
            if (type.Length > 0 && !type.Equals("movie", StringComparison.OrdinalIgnoreCase) &&
                !type.Equals("tv", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new SubjectCandidate(
                ReadSubjectString(item, "id"),
                ReadSubjectString(item, "title"),
                ReadSubjectString(item, "year"),
                ReadSubjectString(item, "img")));
        }
        return result.Where(item => item.Id.Length > 0 && item.Title.Length > 0).ToList();
    }

    public async Task<DoubanMetadata?> GetCachedMetadataAsync(VodItem item, CancellationToken cancellationToken = default)
    {
        if (!await IsEnabledAsync(cancellationToken).ConfigureAwait(false)) return null;
        var title = PlaybackParsing.CleanTitle(item.Name);
        var cached = await _database.GetMetadataAsync($"{Normalize(title)}|{item.Year}", cancellationToken).ConfigureAwait(false);
        return ReadMetadata(cached?.Json);
    }

    internal async Task<DoubanMetadata?> GetExactLocalMetadataAsync(MediaIdentity identity, CancellationToken token)
    {
        var title = identity.SeasonNumber is > 1 ? identity.CleanTitle : identity.BaseTitle;
        if (Normalize(title).Length < 2 || !await IsEnabledAsync(token).ConfigureAwait(false)) return null;
        var key = $"local-artwork:v1:{Normalize(title)}|{identity.Year}";
        var cached = await _database.GetMetadataAsync(key, token).ConfigureAwait(false);
        if (cached?.ExpiresAt > DateTimeOffset.UtcNow) return ReadMetadata(cached.Json);
        var candidates = await GetSuggestionsAsync(title, token).ConfigureAwait(false);
        var exact = candidates.Where(item => IsExactLocalTitle(item.Title, item.Year, title, identity.Year) &&
            item.Id.Length <= 18 && item.Id.All(char.IsAsciiDigit)).DistinctBy(item => item.Id).Take(2).ToArray();
        DoubanMetadata? metadata = exact.Length == 1 ? await ReadSubjectAsync(exact[0], token).ConfigureAwait(false) : null;
        await _database.SaveMetadataAsync(key, metadata is null ? "" : JsonSerializer.Serialize(metadata, JsonUtil.Options),
            DateTimeOffset.UtcNow.Add(metadata is null ? TimeSpan.FromHours(12) : TimeSpan.FromDays(30)), token).ConfigureAwait(false);
        return metadata;
    }

    internal static bool IsExactLocalTitle(string candidate, string candidateYear, string title, int? year) =>
        Normalize(candidate) == Normalize(title) && (year is null || int.TryParse(candidateYear, out var releaseYear) && releaseYear == year);

    private static DoubanMetadata? ReadMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<DoubanMetadata>(json, JsonUtil.Options); }
        catch (JsonException) { return null; }
    }

    private async Task<DoubanMetadata?> GetCoreAsync(string key, string title, string year, CancellationToken cancellationToken)
    {
        try
        {
            if (!await IsEnabledAsync(cancellationToken).ConfigureAwait(false)) return null;
            var cached = await _database.GetMetadataAsync(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return ReadMetadata(cached.Json);

            try
            {
                var metadata = await FetchAsync(title, year, cancellationToken).ConfigureAwait(false);
                var json = metadata is null ? string.Empty : JsonSerializer.Serialize(metadata, JsonUtil.Options);
                var expiry = DateTimeOffset.UtcNow.Add(metadata is null ? TimeSpan.FromHours(12) : TimeSpan.FromDays(30));
                await _database.SaveMetadataAsync(key, json, expiry, cancellationToken).ConfigureAwait(false);
                return metadata;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (cached is not null && !string.IsNullOrWhiteSpace(cached.Json))
                    return JsonSerializer.Deserialize<DoubanMetadata>(cached.Json, JsonUtil.Options);
                await _database.SaveMetadataAsync(key, string.Empty, DateTimeOffset.UtcNow.AddHours(3), cancellationToken).ConfigureAwait(false);
                return null;
            }
        }
        finally { _pending.TryRemove(key, out _); }
    }

    private async Task<DoubanMetadata?> FetchAsync(string title, string year, CancellationToken cancellationToken)
    {
        var candidates = await GetSuggestionsAsync(title, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0) candidates = await SearchAsync(title, cancellationToken).ConfigureAwait(false);
        var best = candidates.Select(candidate => new { Candidate = candidate, Score = Score(candidate, title, year) })
            .OrderByDescending(item => item.Score).FirstOrDefault();
        if (best is null || best.Score < 80) return null;
        try
        {
            return await ReadSubjectAsync(best.Candidate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !string.IsNullOrWhiteSpace(best.Candidate.Picture))
        {
            return new DoubanMetadata
            {
                SubjectId = best.Candidate.Id,
                Title = best.Candidate.Title,
                Picture = UpgradeDoubanCoverUrl(best.Candidate.Picture)
            };
        }
    }

    private async Task<DoubanMetadata> ReadSubjectAsync(SubjectCandidate candidate, CancellationToken cancellationToken)
    {
        var subjectUrl = $"https://movie.douban.com/subject/{candidate.Id}/";
        var html = await ThrottledGetStringAsync(subjectUrl, cancellationToken).ConfigureAwait(false);
        var context = BrowsingContext.New(AngleSharp.Configuration.Default);
        using var document = await context.OpenAsync(request => request.Content(html).Address(subjectUrl), cancellationToken).ConfigureAwait(false);
        var rating = document.QuerySelector("strong[property='v:average']")?.TextContent.Trim()
            ?? document.QuerySelector("[property='v:average']")?.TextContent.Trim() ?? string.Empty;
        if (decimal.TryParse(rating, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var score)) rating = score.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        var picture = UpgradeDoubanCoverUrl(document.QuerySelector("meta[property='og:image']")?.GetAttribute("content")
            ?? document.QuerySelector("#mainpic img")?.GetAttribute("src") ?? candidate.Picture);
        var summary = document.QuerySelector("span[property='v:summary']")?.TextContent.Trim()
            ?? document.QuerySelector("meta[property='og:description']")?.GetAttribute("content") ?? string.Empty;
        summary = Regex.Replace(summary, @"\s+", " ");
        return new DoubanMetadata
        {
            SubjectId = candidate.Id,
            Title = document.QuerySelector("span[property='v:itemreviewed']")?.TextContent.Trim() ?? candidate.Title,
            Picture = picture,
            Rating = rating,
            Summary = summary
        };
    }

    private async Task<List<SubjectCandidate>> GetSuggestionsAsync(string title, CancellationToken cancellationToken)
    {
        var url = "https://movie.douban.com/j/subject_suggest?q=" + Uri.EscapeDataString(title);
        var json = await ThrottledGetStringAsync(url, cancellationToken).ConfigureAwait(false);
        return ParseSuggestJson(json);
    }

    private async Task<List<SubjectCandidate>> SearchAsync(string title, CancellationToken cancellationToken)
    {
        var url = "https://www.douban.com/search?cat=1002&q=" + Uri.EscapeDataString(title);
        var html = await ThrottledGetStringAsync(url, cancellationToken).ConfigureAwait(false);
        var context = BrowsingContext.New(AngleSharp.Configuration.Default);
        using var document = await context.OpenAsync(request => request.Content(html).Address(url), cancellationToken).ConfigureAwait(false);
        var result = new List<SubjectCandidate>();
        foreach (var anchor in document.QuerySelectorAll(".result h3 a, .result .content h3 a"))
        {
            var href = ResolveLink(anchor.GetAttribute("href") ?? string.Empty);
            var match = Regex.Match(href, @"movie\.douban\.com/subject/(\d+)");
            if (!match.Success) continue;
            var parent = anchor.Closest(".result");
            result.Add(new SubjectCandidate(match.Groups[1].Value, anchor.TextContent.Trim(), Regex.Match(parent?.TextContent ?? string.Empty, @"(19|20)\d{2}").Value, string.Empty));
        }
        return result;
    }

    private async Task<string> ThrottledGetStringAsync(string url, CancellationToken cancellationToken)
    {
        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var elapsed = DateTimeOffset.UtcNow - _lastRequest;
            if (elapsed < TimeSpan.FromMilliseconds(900))
                await Task.Delay(TimeSpan.FromMilliseconds(900) - elapsed, cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(BrowserHeaders, StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = "https://www.douban.com/"
            };
            var value = await _http.GetStringAsync(url, headers, cancellationToken).ConfigureAwait(false);
            _lastRequest = DateTimeOffset.UtcNow;
            return value;
        }
        finally { _requestLock.Release(); }
    }

    private static int Score(SubjectCandidate candidate, string title, string year)
    {
        var expected = Normalize(title);
        var actual = Normalize(PlaybackParsing.CleanTitle(candidate.Title));
        var score = actual == expected ? 90 : actual.Contains(expected) || expected.Contains(actual) ? 55 : 0;
        var expectedYear = 0;
        var actualYear = 0;
        var expectedYearValid = year.Length >= 4 && int.TryParse(year[..4], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out expectedYear);
        var actualYearValid = candidate.Year.Length >= 4 && int.TryParse(candidate.Year[..4], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out actualYear);
        if (expectedYearValid && actualYearValid && candidate.Year == year[..4]) score += 20;
        else if (expectedYearValid && actualYearValid && Math.Abs(expectedYear - actualYear) <= 1) score += 8;
        else if (expectedYearValid && actualYearValid) score -= 25;
        return score;
    }

    private static string Normalize(string value) => Regex.Replace(value, @"[\s\p{P}\p{S}]", string.Empty).ToLowerInvariant();

    private static string ResolveLink(string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return href;
        if (!uri.Host.Equals("www.douban.com", StringComparison.OrdinalIgnoreCase)) return href;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        return query["url"] ?? href;
    }

    public void Dispose()
    {
        _requestLock.Dispose();
        _coverLock.Dispose();
    }

    private sealed record SubjectCandidate(string Id, string Title, string Year, string Picture);
}
