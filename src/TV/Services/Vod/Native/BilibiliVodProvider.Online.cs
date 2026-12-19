using System.Net;
using System.Text.Json;
using TV.Models;
using TV.Services.Http;
using TV.Services.Playback;

namespace TV.Services.Vod.Native;

public sealed partial class BilibiliVodProvider
{
    private static readonly string[] MediaSearchTypes = ["media_ft", "media_bangumi"];
    public Task<OnlineMediaMatch> MatchAsync(string title, string episodeName, int episodeIndex, CancellationToken token, string? year = null, string? typeName = null) =>
        MatchEditionAsync(MediaMatching.Parse(title,episodeName,episodeIndex,year,typeName),episodeName,episodeIndex,token);

    internal async Task<OnlineMediaMatch> MatchEditionAsync(MediaIdentity identity,string episodeName,int episodeIndex,CancellationToken token)
    {
        var site = OnlineSite();
        var wanted = identity.CleanTitle.Length >= 2 ? identity.CleanTitle : identity.BaseTitle;
        if (wanted.Length == 0) throw new InvalidDataException("无法从当前标题识别节目名称。");
        var queries = new List<string> { wanted };
        if (identity.BaseTitle.Length >= 2 && !identity.BaseTitle.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            queries.Add(identity.BaseTitle);

        Exception? searchFailure = null;
        var candidates = new List<(JsonElement Item, string Season, int? Number, CommentKind Kind, double Score)>();
        var seenSeasons = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var q in queries)
            {
                var typeTasks = MediaSearchTypes.Select(async type =>
                {
                    try
                    {
                        var search = await ReadWbiApiAsync(site, "/x/web-interface/wbi/search/type", token,
                            ("search_type", type), ("keyword", q), ("page", "1")).ConfigureAwait(false);
                        return (Type: type, Search: search, Error: (Exception?)null);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested &&
                        ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException or SiteVerificationRequiredException)
                    {
                        Diagnostics.Log($"哔哩媒体搜索不可用 ({type}): {ex.GetType().Name}");
                        return (Type: type, Search: default(JsonElement), Error: (Exception?)ex);
                    }
                }).ToArray();

                var results = await Task.WhenAll(typeTasks).ConfigureAwait(false);
                foreach (var entry in results)
                {
                    if (entry.Error is not null)
                    {
                        searchFailure ??= entry.Error;
                        continue;
                    }
                    foreach (var item in Array(entry.Search, "result"))
                    {
                        var seasonId = Text(item, "season_id");
                        if (seasonId.Length == 0 || !seasonId.All(char.IsAsciiDigit) || seenSeasons.Contains(seasonId)) continue;
                        var itemTitle = PlaybackParsing.StripHtml(Text(item, "title"));
                        var orgTitle = PlaybackParsing.StripHtml(Text(item, "org_title"));
                        var scoreA = DanDanPlayService.ComputeTitleRelevance(identity, itemTitle, out var seasonA);
                        int? seasonB = null;
                        var scoreB = orgTitle.Length > 0 ? DanDanPlayService.ComputeTitleRelevance(identity, orgTitle, out seasonB) : 0;
                        var titleScore = Math.Max(scoreA, scoreB);
                        if (titleScore < 420) continue;
                        var number = seasonA ?? seasonB;
                        var kind = MediaKind(item,entry.Type=="media_bangumi" ? CommentKind.Animation : CommentKind.Unknown);
                        var year = PublicationYear(item);
                        if (!CommentEdition.Accepts(identity,number,year,kind,knownTotal:false)) continue;
                        seenSeasons.Add(seasonId);
                        var score = titleScore + 300 + (year.HasValue && identity.Year==year ? 100 : 0) +
                            (kind!=CommentKind.Unknown && kind==identity.Edition.Kind ? 100 : 0);
                        candidates.Add((item,seasonId,number,kind,score));
                    }
                }
                if (candidates.Any(c => c.Score >= 1100)) break;
            }
            foreach (var candidate in candidates.OrderByDescending(c => c.Score).Take(4))
            {
                var season = await ReadApiAsync(site, "/pgc/view/web/season", token, ("season_id", candidate.Season)).ConfigureAwait(false);
                var episodes=Array(season,"episodes");
                var total=Long(season,"total") is >0 and <=10000 and var count ? (int)count :
                    episodes.Count(ep=>!MediaMatching.IsSpecialEpisodeTitle(Text(ep,"badge")+" "+Text(ep,"title")));
                var number=MediaMatching.ExtractBaseAndSeason(Text(season,"title")).SeasonNumber ?? candidate.Number;
                if (!CommentEdition.Accepts(identity,number,PublicationYear(season),MediaKind(season,candidate.Kind),total)) continue;
                var episode = SelectEpisode(episodes, identity, episodeName, episodeIndex);
                if (episode.ValueKind!=JsonValueKind.Object || !identity.Edition.CompatibleLength(Long(episode,"duration"))) continue;
                var aid = Long(episode, "aid");
                var cid = Long(episode, "cid");
                if (aid <= 0 || cid <= 0) continue;
                return new OnlineMediaMatch(PlaybackParsing.StripHtml(Text(candidate.Item, "title")),
                    Text(episode, "long_title") is { Length: > 0 } name ? name : Text(episode, "title"), aid, cid);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException or SiteVerificationRequiredException)
        {
            searchFailure ??= ex;
            Diagnostics.Log($"哔哩番剧弹幕匹配失败: {ex.GetType().Name}");
        }
        JsonElement videos;
        try
        {
            videos = await ReadWbiApiAsync(site, "/x/web-interface/wbi/search/type", token,
                ("search_type", "video"), ("keyword", wanted)).ConfigureAwait(false);
        }
        catch (SiteVerificationRequiredException ex)
        {
            throw new HttpRequestException("哔哩哔哩触发人机校验，已跳过 B 站来源。", ex, HttpStatusCode.PreconditionFailed);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("哔哩哔哩弹幕搜索超时，请稍后重试。", ex);
        }
        var normalized = SearchScoring.Normalize(MediaMatching.FoldTraditionalChinese(identity.BaseTitle));
        foreach (var video in Array(videos, "result").Where(item =>
            SearchScoring.Normalize(MediaMatching.FoldTraditionalChinese(PlaybackParsing.StripHtml(Text(item, "title")))) == normalized).Take(3))
        {
            var detail = await ReadApiAsync(site, "/x/web-interface/view", token, ("bvid", Text(video, "bvid"))).ConfigureAwait(false);
            var pages = Array(detail, "pages");
            var episode = SelectEpisode(pages, identity, episodeName, episodeIndex);
            if (episode.ValueKind!=JsonValueKind.Object ||
                !CommentEdition.Accepts(identity,MediaMatching.ExtractBaseAndSeason(Text(detail,"title")).SeasonNumber,
                    null,CommentEdition.ReadKind(Text(detail,"tname")),pages.Length) ||
                !identity.Edition.CompatibleLength(Math.Clamp(Long(episode,"duration"),0,86400)*1000)) continue;
            var aid = Long(detail, "aid");
            var cid = Long(episode, "cid");
            if (aid > 0 && cid > 0) return new OnlineMediaMatch(PlaybackParsing.StripHtml(Text(detail, "title")), Text(episode, "part"), aid, cid);
        }
        if (searchFailure is not null) throw new HttpRequestException("部分哔哩哔哩弹幕搜索暂不可用，请稍后重试。", searchFailure);
        throw new DanmakuNotMatchedException("未找到标题与集数完全匹配的哔哩哔哩节目，请手动选择其它来源。");
    }

    public async Task<IReadOnlyList<OnlineSubtitleTrack>> GetOnlineSubtitlesAsync(OnlineMediaMatch match, CancellationToken token)
    {
        var site = OnlineSite();
        var cookie = account is null ? null : await account.GetPlaybackCookieAsync(token).ConfigureAwait(false);
        var query = FormattableString.Invariant($"aid={match.Aid}&cid={match.Cid}");
        var data = await ReadApiQueryAsync(site, "/x/player/v2", query, token, cookie).ConfigureAwait(false);
        var result = new List<OnlineSubtitleTrack>();
        foreach (var subtitle in Array(Value(data, "subtitle"), "subtitles"))
        {
            var address = Text(subtitle, "subtitle_url");
            if (address.StartsWith("//", StringComparison.Ordinal)) address = "https:" + address;
            if (AsHttpUri(address) is not { } uri) continue;
            var name = Text(subtitle, "lan_doc");
            result.Add(new OnlineSubtitleTrack(name.Length > 0 ? name : Text(subtitle, "lan"), uri));
        }
        return result;
    }

    private static SourceSite OnlineSite() => new() { Key = "online", Name = "哔哩哔哩", Type = 3, Api = "csp_BiliGuard" };

    internal static CommentKind MediaKind(JsonElement item,CommentKind fallback)
    {
        var kind=CommentEdition.ReadKind(Text(item,"season_type_name")+" "+Text(item,"type_name")+" "+Text(item,"typeName"));
        return kind!=CommentKind.Unknown ? kind : fallback;
    }

    internal static int? PublicationYear(JsonElement item)
    {
        if (item.TryGetProperty("publish",out var publish) && publish.ValueKind==JsonValueKind.Object &&
            CommentEdition.Year(Text(publish,"pub_time")) is { } year) return year;
        return CommentEdition.Year(Text(item,"year")) ?? CommentEdition.Year(Text(item,"pubtime")) ??
               CommentEdition.Year(Text(item,"pub_time")) ?? CommentEdition.Year(Text(item,"release_date_show"));
    }

    internal static JsonElement SelectEpisode(JsonElement[] episodes, MediaIdentity identity, string name, int index)
    {
        if (episodes.Length == 0) return default;
        var normal = episodes.Where(ep => !MediaMatching.IsSpecialEpisodeTitle(Text(ep, "badge") + " " + Text(ep, "title") + " " + Text(ep, "long_title"))).ToArray();
        var pool = identity.SpecialTag is null ? normal :
            episodes.Where(ep=>MediaMatching.IsSpecialEpisodeTitle(Text(ep,"badge")+" "+Text(ep,"title")+" "+Text(ep,"long_title"))).ToArray();
        if (pool.Length==0) return default;
        if (identity.IsMovie && !identity.EpisodeNumber.HasValue)
            return pool[0];
        var wanted = identity.EpisodeNumber ?? MediaMatching.EpisodeNumber(name) ?? (index >= 0 ? index + 1 : 1);
        var numbered=false;
        foreach (var episode in pool)
        {
            var number=MediaMatching.EpisodeNumber(Text(episode,"title")) ??
                MediaMatching.EpisodeNumber(Text(episode,"index_title")) ?? MediaMatching.EpisodeNumber(Text(episode,"part"));
            if (number==wanted) return episode;
            numbered|=number!=null;
        }
        return !numbered && wanted>=1 && wanted<=pool.Length ? pool[wanted-1] : default;
    }
}
