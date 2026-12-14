using System.Collections.Concurrent;
using System.Globalization;
using TV.Models;
using TV.Services.Playback;

namespace TV.Services.Vod;

public sealed class SourceRecoveryService(AppServices services)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unsupportedNativeSites = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan UnsupportedRetryDelay = TimeSpan.FromMinutes(10);
    private const int UnsupportedSiteLimit = 512;

    private static string SiteHealthKey(SourceSite site) =>
        $"{site.RepositoryFingerprint}|{site.Key}|{site.Api}";

    internal void MarkUnsupportedNativeSite(SourceSite site, DateTimeOffset? observedAt = null)
    {
        _unsupportedNativeSites[SiteHealthKey(site)] = (observedAt ?? DateTimeOffset.UtcNow) + UnsupportedRetryDelay;
        // A newly installed adapter may support a previously rejected native site.
        // Keep recovery suppression temporary and bounded even across many repositories.
        var excess = _unsupportedNativeSites.Count - UnsupportedSiteLimit;
        if (excess > 0)
            foreach (var entry in _unsupportedNativeSites.OrderBy(pair => pair.Value).Take(excess))
                _unsupportedNativeSites.TryRemove(entry.Key, out _);
    }

    internal bool IsUnsupportedNativeSite(SourceSite site)
    {
        var key = SiteHealthKey(site);
        if (!_unsupportedNativeSites.TryGetValue(key, out var retryAt)) return false;
        if (retryAt > DateTimeOffset.UtcNow) return true;
        // Remove only the observed expired entry, preserving a simultaneous new failure.
        ((ICollection<KeyValuePair<string, DateTimeOffset>>)_unsupportedNativeSites).Remove(new(key, retryAt));
        return false;
    }

    internal static int ComputeSitePriority(SourceSite site)
    {
        if (site.Type is 0 or 1 or 4) return 0;
        if (Native.HttpSpiderProvider.Supports(site) ||
            Native.ZhinanVodProvider.Supports(site) ||
            Native.WoggNativeProvider.Supports(site) ||
            Native.GuaziVodProvider.Supports(site) ||
            Native.ReboVodProvider.Supports(site) ||
            Native.XbpqVodProvider.Supports(site) ||
            Native.ChangZhangVodProvider.Supports(site) ||
            Native.LibvioVodProvider.Supports(site) ||
            Native.SeedhubVodProvider.Supports(site) ||
            Native.ShortDramaVodProvider.Supports(site) ||
            Native.HtmlVodProvider.Supports(site) ||
            Native.BilibiliVodProvider.Supports(site) ||
            Native.AndroidAppVodProvider.Supports(site) ||
            Native.JianpianVodProvider.Supports(site) ||
            Native.TuXiaoBeiVodProvider.Supports(site) ||
            Native.App99VodProvider.Supports(site) ||
            Native.UniversalProtocolVodProvider.Supports(site))
            return 0;
        if (Spider.JsSpiderClient.Supports(site) || Spider.PySpiderClient.Supports(site))
            return 1;
        return 2;
    }

    public Task<IReadOnlyList<VodItem>> FindAsync(VodItem source, CancellationToken token, int limit = 6) =>
        FindAsync(source, limit, onCandidateFound: null, token);

    public async Task<IReadOnlyList<VodItem>> FindAsync(
        VodItem source,
        int limit,
        Action<VodItem>? onCandidateFound,
        CancellationToken token = default)
    {
        var config = services.Config.Current ?? await services.Config.LoadAsync(false, token).ConfigureAwait(false);
        var wanted = PlaybackParsing.CleanTitle(source.Name);
        if (wanted.Length == 0) return [];

        var concurrency = await ReadConcurrencyAsync(token).ConfigureAwait(false);
        var activeBudget = Math.Max(14, limit * 3);
        bool Skip(SourceSite site) => IsUnsupportedNativeSite(site) || !services.Vod.CanSearch(site);
        var sites = SelectCandidateSites(config.Sites, source.SiteKey, maxSites: activeBudget, Skip);
        // If the active repo has few fast desktop-native candidates (e.g. heavily .so-gated repos),
        // append top desktop-native sites from the user's other imported repositories as seamless fallback.
        var activeNativeCount = sites.Count(s => ComputeSitePriority(s) <= 1);
        if (activeNativeCount < limit * 2 && services.Config.Repositories.Count > 1)
        {
            var seenKeys = new HashSet<string>(config.Sites.Select(s => s.Key), StringComparer.OrdinalIgnoreCase) { source.SiteKey };
            var extraSites = services.Config.Repositories
                .Where(r => !string.Equals(r.Id, services.Config.ActiveRepositoryId, StringComparison.OrdinalIgnoreCase))
                .SelectMany(r => r.Document.Sites)
                .Where(s => ComputeSitePriority(s) == 0 && !Skip(s) && seenKeys.Add(s.Key));
            sites.AddRange(SelectCandidateSites(extraSites, source.SiteKey, maxSites: Math.Max(6, limit * 2), Skip));
        }
        if (sites.Count == 0) return [];

        using var earlyStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var found = new ConcurrentBag<(VodItem Item, double Score)>();
        var emittedSites = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var emittedCount = 0;

        try
        {
            await Parallel.ForEachAsync(sites,
                new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = earlyStop.Token },
                async (site, cancellationToken) =>
                {
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(site.Timeout > 0 ? site.Timeout : 8, 5, 12)));
                        var result = await services.Vod.SearchAsync(site, wanted, 1, deadline.Token).ConfigureAwait(false);
                        foreach (var item in result.List.Take(8))
                        {
                            if (!Matches(source, item, wanted)) continue;
                            var detail = await services.Vod.GetDetailAsync(site, item.Id, deadline.Token).ConfigureAwait(false);
                            if (string.IsNullOrWhiteSpace(detail.PlayUrl)) continue;
                            detail.SiteKey = site.Key;
                            detail.SiteName = site.Name;
                            if (string.IsNullOrWhiteSpace(detail.Picture)) detail.Picture = source.BestPicture;
                            if (string.IsNullOrWhiteSpace(detail.Content)) detail.Content = source.Description;
                            services.Vod.SeedDetailCache(site, detail);
                            found.Add((detail, SearchScoring.Score(wanted, detail)));
                            if (emittedSites.TryAdd(site.Key, 0))
                            {
                                onCandidateFound?.Invoke(detail);
                                if (Interlocked.Increment(ref emittedCount) >= limit)
                                    await earlyStop.CancelAsync().ConfigureAwait(false);
                            }
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (earlyStop.IsCancellationRequested) { }
                    catch (SiteUnavailableException ex) when (!cancellationToken.IsCancellationRequested &&
                        ex.Reason is "android-native-library" or "native-crypto-unverified")
                    {
                        MarkUnsupportedNativeSite(site);
                        Diagnostics.Log($"换源跳过需原生库站点 ({site.Key})");
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        Diagnostics.Log($"换源检索失败 ({site.Key}): {ex.GetType().Name}");
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && earlyStop.IsCancellationRequested)
        {
            // Early stop triggered once enough playable alternate sources were collected.
        }

        return found.OrderByDescending(candidate => candidate.Score).Select(candidate => candidate.Item)
            .DistinctBy(item => item.SiteKey, StringComparer.OrdinalIgnoreCase).Take(limit).ToArray();
    }

    internal static List<SourceSite> SelectCandidateSites(
        IEnumerable<SourceSite> allSites,
        string excludeSiteKey,
        int maxSites,
        Func<SourceSite, bool>? isUnsupported = null) =>
        allSites
            .Where(site => site.IsSupported && site.Searchable != 0 &&
                !string.Equals(site.Key, excludeSiteKey, StringComparison.OrdinalIgnoreCase) &&
                site.Tool == SourceTool.None &&
                Native.NativeVodProviderRouter.AllowsAutomaticTitleSearch(site.Key, site) &&
                !Native.MyDriveVodProvider.Supports(site) &&
                !Native.PushVodProvider.Supports(site) &&
                !site.Api.Contains("Douban", StringComparison.OrdinalIgnoreCase) &&
                !site.Api.Contains("DouDou", StringComparison.OrdinalIgnoreCase) &&
                (isUnsupported is null || !isUnsupported(site)))
            .OrderBy(ComputeSitePriority)
            .Take(maxSites)
            .ToList();

    private async Task<int> ReadConcurrencyAsync(CancellationToken token)
    {
        try
        {
            var saved = await services.Database.GetSettingAsync("search.concurrency", token).ConfigureAwait(false);
            if (int.TryParse(saved, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return Math.Clamp(parsed, 1, 36);
        }
        catch (Exception) { }
        return 6;
    }

    public PlaybackRequest Switch(PlaybackRequest current, VodItem source)
    {
        var lines = PlaybackParsing.ParseLines(source);
        if (lines.Count == 0) throw new InvalidDataException("新来源没有可播放线路。");
        var oldLine = current.Lines.ElementAtOrDefault(current.LineIndex);
        var oldEpisode = oldLine?.Episodes.ElementAtOrDefault(current.EpisodeIndex);
        var lineIndex = oldLine is null ? 0 : lines.FindIndex(line => line.Name == oldLine.Name);
        if (lineIndex < 0) lineIndex = 0;
        var line = lines[lineIndex];
        if (line.Episodes.Count == 0) throw new InvalidDataException("新来源没有可播放集数。");
        var episodeIndex = oldEpisode is null ? Math.Min(current.EpisodeIndex, line.Episodes.Count - 1)
            : line.Episodes.FindIndex(episode => episode.Name == oldEpisode.Name);
        if (episodeIndex < 0) episodeIndex = Math.Clamp(current.EpisodeIndex, 0, line.Episodes.Count - 1);
        var episode = line.Episodes[episodeIndex];
        var site = services.Config?.FindSite(source.SiteKey);
        var copy = current.Copy();
        copy.Item = source;
        copy.SiteKey = source.SiteKey;
        copy.VodId = source.Id;
        copy.Url = episode.Url;
        copy.Lines = lines;
        copy.LineIndex = lineIndex;
        copy.EpisodeIndex = episodeIndex;
        copy.Subtitle = $"{source.SiteName} · {line.Name} · {episode.Name}";
        copy.Picture = source.BestPicture;
        copy.Headers = site?.GetHeaders().ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        copy.Subtitles = [];
        copy.AudioTracks = [];
        copy.CloudSubtitles = [];
        copy.Danmaku = null;
        copy.Notice = null;
        copy.AvailableQualities = null;
        copy.AvailableVideoHeights = null;
        copy.ResolvedQuality = null;
        copy.CurrentStreamBandwidthBps = 0;
        copy.TargetMaxBandwidthBps = null;
        copy.SameResolutionBitratesBps = null;
        copy.ColorKind = VideoColorKind.Unknown;
        copy.FullColorRange = null;
        copy.MasteringPeakNits = null;
        copy.NativeHdrOutput = false;
        copy.UseCustomColorRendering = false;
        copy.PromptForColorRestoration = false;
        copy.HasFixedVideoTrack = false;
        copy.UsesProviderVideoHeights = false;
        copy.UsesNativeAdaptiveBitrate = false;
        copy.HlsVodTimelineProvider = null;
        copy.SeekOnAudioTrackChange = false;
        copy.UseAvformatDemuxer = false;
        copy.IsDiscImage = false;
        copy.UnwrapPngHlsSegments = false;
        return copy;
    }

    internal static bool Matches(VodItem source, VodItem candidate, string wanted)
    {
        if (candidate.Id.Length == 0) return false;
        var sourceFolded = MediaMatching.FoldTraditionalChinese(wanted);
        var candFolded = MediaMatching.FoldTraditionalChinese(PlaybackParsing.CleanTitle(candidate.Name));
        var (sourceBase, sourceSeason) = MediaMatching.ExtractBaseAndSeason(sourceFolded);
        var (candBase, candSeason) = MediaMatching.ExtractBaseAndSeason(candFolded);
        if (SearchScoring.Normalize(candBase) != SearchScoring.Normalize(sourceBase)) return false;
        if ((sourceSeason ?? 1) != (candSeason ?? 1)) return false;
        if (source.Year.Length == 4 && candidate.Year.Length == 4 && source.Year != candidate.Year) return false;
        var sourceType = SearchScoring.CanonicalType(source);
        var candType = SearchScoring.CanonicalType(candidate);
        if (sourceType.Length > 0 && candType.Length > 0 && sourceType != candType &&
            !SearchScoring.MatchesType(candidate, source.TypeName) && !SearchScoring.MatchesType(source, candidate.TypeName))
            return false;
        return true;
    }
}
