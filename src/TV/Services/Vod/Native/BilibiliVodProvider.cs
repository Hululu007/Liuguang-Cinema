using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Playback;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

public sealed partial class BilibiliVodProvider(SourceHttpClient http, CloudDriveService? cloud, BilibiliAccountService? account = null) :
    ICategoryFilterVodProvider, IQualityVodProvider
{
    private const string Api = BilibiliAccountService.Api;
    private const string SiteUrl = BilibiliAccountService.Site;
    private const int HighestQuality = 127;
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36";
    private static readonly IReadOnlyDictionary<string, string> PublicHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["User-Agent"] = UserAgent,
        ["Referer"] = SiteUrl
    };
    private static readonly SemaphoreSlim PublicWbiGate = new(1, 1);
    private sealed record WbiState(string Buvid3, string Buvid4, string Img, string Sub, DateTimeOffset ExpiresAt);
    private static volatile WbiState _wbiState = new(string.Empty, string.Empty, string.Empty, string.Empty, DateTimeOffset.MinValue);
    private static readonly Dictionary<int, (string Label, int Height)> QualityFormats = new()
    {
        [6] = ("240P 极速", 240), [15] = ("360P 流畅", 360), [16] = ("360P 流畅", 360),
        [32] = ("480P 清晰", 480), [48] = ("720P 高清", 720), [64] = ("720P 高清", 720), [74] = ("720P 60帧", 720),
        [80] = ("1080P 高清", 1080), [100] = ("智能修复", 0), [112] = ("1080P 高码率", 1080), [116] = ("1080P 60帧", 1080),
        [120] = ("4K 超高清", 2160), [125] = ("HDR 真彩", 0), [126] = ("杜比视界", 0), [127] = ("8K 超高清", 4320)
    };
    private static readonly Dictionary<int, int> DefaultQualityIds = new()
    {
        [240] = 6, [360] = 16, [480] = 32, [720] = 64, [1080] = 80, [2160] = 120, [4320] = 127
    };

    private static readonly VodCategory[] DefaultBiliCategories =
    [
        new() { Id = "番剧推荐", Name = "番剧" },
        new() { Id = "国创动画", Name = "国创" },
        new() { Id = "高分电影解说", Name = "影视" },
        new() { Id = "纪录片", Name = "纪录片" },
        new() { Id = "华语经典音乐现场", Name = "音乐" },
        new() { Id = "科技数码评测", Name = "科技" },
        new() { Id = "科普知识", Name = "知识" },
        new() { Id = "游戏实况", Name = "游戏" },
        new() { Id = "美食探店", Name = "美食" },
        new() { Id = "演唱会4K", Name = "演唱会" }
    ];

    public static bool Supports(SourceSite site) => site.Type == 3 &&
        (IsBevaShelf(site) || site.Api.Equals("csp_BiliGuard", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_Bili", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_BiliAmns", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_BiliYS", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_BiliYsGuard", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_BiliCAT", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_Bilibili", StringComparison.OrdinalIgnoreCase) ||
         site.Api.Equals("csp_BiliBili", StringComparison.OrdinalIgnoreCase));

    public static bool IsLoginCategory(string id) => id.Equals("peizhi", StringComparison.OrdinalIgnoreCase);

    public bool CanHandle(SourceSite site) => Supports(site);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        if (IsBevaShelf(site)) return await BevaAsync(site, "", 1, cancellationToken).ConfigureAwait(false);
        var address = ChannelConfig(site);
        CmsResponse response;
        if (address is not null)
        {
            try
            {
                var payload = await http.GetBytesAsync(address.AbsoluteUri, PublicHeaders, maxBytes: 4 * 1024 * 1024,
                    cancellationToken: cancellationToken, scopeRedirectHeaders: true).ConfigureAwait(false);
                var rawBytes = MaybeGunzip(payload.Content);
                response = JsonSerializer.Deserialize<CmsResponse>(SourceHttpClient.DecodeText(rawBytes).TrimStart('\uFEFF'), JsonUtil.Options)
                    ?? new CmsResponse();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Diagnostics.Log($"哔哩外部分类配置读取降级 ({site.Key}): {ex.GetType().Name}");
                response = new CmsResponse
                {
                    HomeCategoryName = "B站热门",
                    Categories = [.. DefaultBiliCategories]
                };
            }
        }
        else
        {
            response = new CmsResponse
            {
                HomeCategoryName = "B站热门",
                Categories = [.. DefaultBiliCategories]
            };
        }
        response.Categories ??= [];
        response.List ??= [];
        response.Categories.RemoveAll(static category => category is null || IsLoginCategory(category.Id));
        response.List.RemoveAll(static item => item is null);
        if (response.Categories.Count == 0)
            response.Categories.AddRange(DefaultBiliCategories);
        foreach (var item in response.List)
        {
            item.SiteKey = site.Key;
            item.SiteName = site.Name;
        }

        // The Android catalog supplies this feed when the collection defines no curated list.
        if (response.List.Count == 0)
        {
            try
            {
                var popular = await ReadWbiApiAsync(site, "/x/web-interface/popular", cancellationToken, ("ps", "20"), ("pn", "1"))
                    .ConfigureAwait(false);
                response.List = Videos(site, popular, "list");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or InvalidDataException or JsonException)
            {
                Diagnostics.Log($"哔哩推荐暂不可用 ({site.Key}): {ex.GetType().Name}");
            }
        }
        response.Page = 1;
        response.PageCount = Math.Max(response.PageCount, 1);
        return response;
    }

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default) =>
        GetCategoryAsync(site, categoryId, page, null, cancellationToken);

    public Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page,
        IReadOnlyDictionary<string, string>? filters, CancellationToken cancellationToken)
    {
        if (IsBevaShelf(site)) return categoryId.Length == 0 ? BevaAsync(site, "", page, cancellationToken) :
            Task.FromResult(new CmsResponse { Page = page, PageCount = 1 });
        if (categoryId.Length == 0) return GetHomeAsync(site, cancellationToken);
        if (IsLoginCategory(categoryId)) throw new InvalidOperationException("请在「媒体库 → 哔哩哔哩」或「设置 → 网盘」管理账号。");
        if (categoryId.EndsWith("/{pg}", StringComparison.Ordinal) && NumericId(categoryId[..^5]))
            return ReadUploaderAsync(site, categoryId[..^5], page, cancellationToken);
        var topic = filters?.GetValueOrDefault("tid");
        var keyword = string.IsNullOrWhiteSpace(topic) ? categoryId : $"{categoryId} {topic}";
        return ReadSearchAsync(site, keyword, page, filters?.GetValueOrDefault("order") ?? "totalrank",
            filters?.GetValueOrDefault("duration") ?? "0", cancellationToken);
    }

    public Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default) =>
        IsBevaShelf(site) ? BevaAsync(site, keyword, page, cancellationToken) :
            ReadSearchAsync(site, keyword, page, "totalrank", "0", cancellationToken);

    private async Task<CmsResponse> ReadSearchAsync(SourceSite site, string keyword, int page, string order, string duration, CancellationToken token)
    {
        var data = await ReadWbiApiAsync(site, "/x/web-interface/wbi/search/type", token, ("search_type", "video"),
            ("keyword", keyword), ("page", page.ToString(CultureInfo.InvariantCulture)), ("order", order), ("duration", duration))
            .ConfigureAwait(false);
        var items = Videos(site, data, "result");
        return new CmsResponse { List = items, Page = page, PageCount = Int(data, "numPages"), Total = Int(data, "numResults"), Limit = Int(data, "pagesize") };
    }

    private async Task<CmsResponse> ReadUploaderAsync(SourceSite site, string uploader, int page, CancellationToken token)
    {
        const int pageSize = 30;
        var data = await ReadWbiApiAsync(site, "/x/space/wbi/arc/search", token,
            ("mid", uploader), ("pn", page.ToString(CultureInfo.InvariantCulture)), ("ps", pageSize.ToString(CultureInfo.InvariantCulture)))
            .ConfigureAwait(false);
        var total = Int(Value(data, "page"), "count");
        return new CmsResponse { List = Videos(site, Value(data, "list"), "vlist"), Page = page, PageCount = (int)Math.Ceiling(total / (double)pageSize),
            Total = total, Limit = pageSize };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        if (site.Key == LibraryKey && id.StartsWith("ss", StringComparison.Ordinal))
            return await ReadSeasonAsync(site, id, cancellationToken).ConfigureAwait(false);
        var keys = id.Split('@', 2);
        var useBvid = IsBvid(keys[0]);
        var submittedId = useBvid ? keys[0] : keys[^1];
        if (!useBvid && !NumericId(submittedId)) throw new InvalidDataException("哔哩视频编号无效。");
        var beva = IsBevaShelf(site);
        var data = beva ? await BevaViewAsync(site, id, cancellationToken).ConfigureAwait(false) :
            await ReadWbiApiAsync(site, "/x/web-interface/view", cancellationToken,
                (useBvid ? "bvid" : "aid", submittedId)).ConfigureAwait(false);
        var item = Item(site, data) ?? throw new InvalidDataException("哔哩哔哩没有返回视频详情。");
        var personal = site.Key == LibraryKey;
        var aid = Text(data, "aid");
        if (personal && submittedId != (useBvid ? Text(data, "bvid") : aid))
            throw new InvalidDataException("B 站未返回收藏的视频。");
        item.Id = id;
        if (beva) LabelBeva(item);
        var episodes = Array(data, "pages").Select(part => EpisodeEntry(aid, Text(part, "cid"), Text(part, "part")))
            .Where(entry => entry is not null).ToList();
        if (episodes.Count == 0 && EpisodeEntry(aid, Text(data, "cid"), "正片") is { } episode) episodes.Add(episode);
        if (episodes.Count == 0) return item;
        item.PlayFrom = "B站";
        item.PlayUrl = string.Join('#', episodes);
        // Related uploads are independent works. They must never be counted as
        // parts of a favorite or used as failover sources for it.
        if (personal || beva) return item;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1400));
        try
        {
            var related = await ReadWbiApiAsync(site, "/x/web-interface/archive/related", budget.Token, ("bvid", Text(data, "bvid")))
                .ConfigureAwait(false);
            if (related.ValueKind == JsonValueKind.Array)
            {
                var entries = related.EnumerateArray().Select(video => EpisodeEntry(Text(video, "aid"), Text(video, "cid"), Text(video, "title")))
                    .OfType<string>().ToArray();
                if (entries.Length > 0)
                {
                    item.PlayFrom += "$$$相关";
                    item.PlayUrl += "$$$" + string.Join('#', entries);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
        {
            Diagnostics.Log($"哔哩相关推荐暂不可用 ({site.Key}): {ex.GetType().Name}");
        }
        return item;
    }

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token) =>
        ResolvePlayAsync(site, flag, id, new QualityOption("自动", 0), token);

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, QualityOption quality, CancellationToken token) =>
        ResolvePlayAsync(site, flag, id, quality, forDownload: false, token);

    public Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, QualityOption quality, bool forDownload, CancellationToken token) =>
        ResolvePlayAsync(site, flag, id, quality, forDownload, hdrOutput: null, colorRestoration: false, token);

    internal async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id,
        QualityOption quality, bool forDownload, bool? hdrOutput, bool colorRestoration, CancellationToken token)
    {
        if (cloud is null) throw new NotSupportedException("直达播放模式不支持在线媒体代理，请在完整应用中打开此内容。");
        var ids = id.Split('+', 3);
        if (ids.Length < 2 || !NumericId(ids[0]) || !NumericId(ids[1])) throw new InvalidDataException("哔哩分集编号无效。");
        var beva = IsBevaShelf(site);
        if (beva)
        {
            await CheckBevaPartAsync(site, ids, token).ConfigureAwait(false);
            site = new SourceSite { Type = 3, Api = "csp_Bili", Key = site.Key, Name = site.Name };
        }
        var ep = site.Key == LibraryKey && ids.Length == 3 && ids[2].StartsWith("ep", StringComparison.Ordinal)
            ? ids[2][2..] : null;
        if (ep is not null && !NumericId(ep)) throw new InvalidDataException("番剧分集编号无效。");
        var requested = quality.ProviderId ?? (quality.Height > 0 ? DefaultQualityIds.GetValueOrDefault(quality.Height) : HighestQuality);
        if (requested <= 0) throw new NotSupportedException($"该线路未提供 {quality.Name}。");
        var accountRevision=account?.AccountRevision;
        void VerifyAccount()
        {
            token.ThrowIfCancellationRequested();
            if (!beva && account?.AccountRevision!=accountRevision)
                throw new InvalidOperationException("哔哩哔哩账号已切换，请重新播放。");
        }
        var cookie = beva || account is null ? null : await account.GetPlaybackCookieAsync(token).ConfigureAwait(false);
        var siteCookie = site.GetHeaders().GetValueOrDefault("Cookie") ?? Text(site.Ext, "cookie");
        var effectiveCookie = string.IsNullOrWhiteSpace(cookie) ? siteCookie : cookie;
        if (CookieValue(effectiveCookie, "buvid3") is null)
        {
            var (buvid3, buvid4, _, _) = await EnsurePublicWbiContextAsync(site, token).ConfigureAwait(false);
            if (buvid3.Length > 0)
                cookie = AppendCookie(string.IsNullOrWhiteSpace(cookie) ? siteCookie : cookie, "buvid3", buvid3);
            if (buvid4.Length > 0 && CookieValue(cookie, "buvid4") is null)
                cookie = AppendCookie(cookie, "buvid4", buvid4);
        }
        var danmaku = new Uri($"{Api}/x/v1/dm/list.so?oid={ids[1]}");
        var headers = new Dictionary<string, string>(PublicHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = ep is null ? $"{SiteUrl}video/av{ids[0]}/" : $"{SiteUrl}bangumi/play/ep{ep}"
        };
        Task<JsonElement> ReadPlaybackAsync(int qn, string format, CancellationToken cancellationToken) =>
            ep is null
                ? ReadApiQueryAsync(site, "/x/player/playurl", FormattableString.Invariant($"avid={ids[0]}&cid={ids[1]}&qn={qn}&{format}"),
                    cancellationToken, cookie)
                : ReadSeasonPlaybackAsync(site, ep, ids[1], qn, format, cookie, cancellationToken);

        const string progressiveFormat = "fnval=1&platform=html5&high_quality=1";
        if (site.Api is "csp_Buguyy" or "csp_ChuXin" or "csp_AiTingMusic" or "csp_Music24bit")
        {
            var audioResult = await ReadPlaybackAsync(HighestQuality, "fnval=4048&fourk=1", token).ConfigureAwait(false);
            VerifyAccount();
            foreach (var (_,track,audio) in RankAudio(Value(audioResult,"dash"),account?.AudioPreference))
            {
                var mime=AudioMimeType(track);
                var localAudio = RegisterBiliStream(new CloudPlayResult(audio.AbsoluteUri, headers, mime, ".m4a") { UseBoundedRanges=true }, track);
                return new SpiderPlayResult(localAudio, new Dictionary<string, string>(), 0, 0, ContentType: mime, ReplaceHeaders: true);
            }
            throw new NotSupportedException("哔哩哔哩未提供此条目的独立音轨。");
        }
        var directRequest = ReadPlaybackAsync(forDownload ? requested : HighestQuality, progressiveFormat, token);
        if (forDownload)
        {
            var data = await directRequest.ConfigureAwait(false);
            VerifyAccount();
            var idForDownload = Int(data, "quality");
            var option = ReadQuality(idForDownload, ReadFormats(data).GetValueOrDefault(idForDownload), default, true);
            if (quality.IsSpecific && idForDownload != requested) throw UnavailableQuality(quality);
            return CreateProgressive(data, headers, danmaku, [option], option);
        }

        using var dashDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        dashDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        var directAttempt = ReadPlaybackResultAsync(directRequest, token);
        var dashAttempt = ReadPlaybackResultAsync(ReadPlaybackAsync(HighestQuality, "fnval=4048&fourk=1", dashDeadline.Token), token);
        await Task.WhenAll(directAttempt, dashAttempt).ConfigureAwait(false);
        var (direct, directError) = await directAttempt.ConfigureAwait(false);
        var (dashResponse, dashError) = await dashAttempt.ConfigureAwait(false);
        var dash = Value(dashResponse, "dash");
        var tracks = ReadVideoTracks(dash);
        var availableTracks = tracks.Values.Where(track => track.IsPlayable).ToArray();
        var directId = ProgressiveAddress(direct) is null ? 0 : Int(direct, "quality");
        var formats = ReadFormats(direct, dashResponse);
        if (quality.IsSpecific && directId > 0 && directId != requested && !availableTracks.Any(track => track.Id == requested) &&
            ReadFormats(direct).ContainsKey(requested))
        {
            var alternate = await ReadPlaybackResultAsync(ReadPlaybackAsync(requested, progressiveFormat, token), token).ConfigureAwait(false);
            if (ProgressiveAddress(alternate.Data) is not null && Int(alternate.Data, "quality") == requested)
                direct = alternate.Data;
        }
        VerifyAccount();
        var actualDirect = ProgressiveAddress(direct) is null ? 0 : Int(direct, "quality");
        var options = formats.Keys.Concat(tracks.Keys).Append(directId).Append(actualDirect).Where(id => id > 0).Distinct()
            .OrderDescending().Select(id =>
            {
                tracks.TryGetValue(id, out var track);
                return ReadQuality(id, formats.GetValueOrDefault(id), track?.Metadata ?? default,
                    id == directId || id == actualDirect || track?.IsPlayable == true);
            }).ToArray();
        var restoreHdr = hdrOutput == false && colorRestoration;
        var explicitDolbyOrHdr = quality.IsSpecific && (requested is 125 or 126 ||
            tracks.TryGetValue(requested, out var requestedTrack) && requestedTrack.HasEnhancedColor);
        var colorFallback = hdrOutput == false && !colorRestoration && !explicitDolbyOrHdr;
        var playbackTracks = availableTracks.Where(track =>
            hdrOutput == true || !track.HasEnhancedColor || restoreHdr || explicitDolbyOrHdr && track.Id == requested).ToArray();
        var video = quality.IsSpecific ? playbackTracks.FirstOrDefault(track => track.Id == requested)
            : playbackTracks.Where(track => (hdrOutput.HasValue || !track.HasEnhancedColor) && track.Id >= actualDirect)
                .OrderByDescending(track => track.Id).FirstOrDefault();
        if (video is null && !quality.IsSpecific && (actualDirect == 0 || hdrOutput == false && !colorRestoration && actualDirect is 125 or 126))
            video = playbackTracks.OrderByDescending(track => track.Id).FirstOrDefault();
        if (video is null && quality.IsSpecific && hdrOutput == false && !colorRestoration && explicitDolbyOrHdr)
            video = availableTracks.FirstOrDefault(track => track.Id == requested);
        if (!quality.IsSpecific && quality.PreferredBiliId is { } preferred)
        {
            if (preferred==actualDirect && (preferred is not (125 or 126) || hdrOutput==true || restoreHdr))
                video=playbackTracks.FirstOrDefault(track=>track.Id==preferred);
            else if (playbackTracks.FirstOrDefault(track=>track.Id==preferred) is { } preferredTrack)
                video=preferredTrack;
        }
        var selectedTrack = video ?? (tracks.TryGetValue(actualDirect, out var directTrack) ? directTrack : null);
        var colorKind = (selectedTrack?.Id ?? actualDirect) switch
        {
            125 => VideoColorKind.Hdr10,
            126 => selectedTrack is not null && VideoColorCompatibility.RequiresDolbyDecoder(selectedTrack.Codec)
                ? VideoColorKind.DolbyVisionProfile5 : VideoColorKind.DolbyVision,
            _ => selectedTrack is not null && VideoColorCompatibility.IsDolbyCodec(selectedTrack.Codec)
                ? VideoColorCompatibility.ClassifyCodec(selectedTrack.Codec) : VideoColorKind.Unknown
        };
        var customColorSupported = VideoColorCompatibility.IsEnhancedColor(colorKind);
        var enhancedColorSource = customColorSupported || tracks.Values.Any(track => track.HasEnhancedColor);
        var colorNotice = hdrOutput == true && colorKind is VideoColorKind.DolbyVision or VideoColorKind.DolbyVisionProfile5
            ? VideoColorCompatibility.DolbyNativeNotice
            : hdrOutput == false && colorKind is VideoColorKind.DolbyVision or VideoColorKind.DolbyVisionProfile5
                ? (colorRestoration || colorKind == VideoColorKind.DolbyVisionProfile5
                    ? VideoColorCompatibility.DolbyCompatNotice : VideoColorCompatibility.UseBaseLayerNotice)
                : hdrOutput == false && colorKind == VideoColorKind.Hdr10
                    ? (colorRestoration ? VideoColorCompatibility.ToneMapNotice : VideoColorCompatibility.NativeToneMapNotice)
                    : colorFallback && tracks.Values.Any(track => track.HasEnhancedColor)
                        ? VideoColorCompatibility.UseSdrNotice : null;

        var audioPreference=account?.AudioPreference;
        var ranked=RankAudio(dash,audioPreference);
        var audioChoices=ranked.Select(t=>t.Key).ToArray();
        // A complete progressive file cannot expose a selectable DASH soundtrack.
        // Prefer it only when the available audio adds no alternative to the mix.
        if (video?.Id==actualDirect && ProgressiveAddress(direct)!=null && audioChoices.Length<2 &&
            !BilibiliPlayback.PreferDash(audioPreference,audioChoices)) video=null;
        if (video?.Address is { } address)
        {
            var audio = ranked.Select(t=>new Uri(RegisterBiliStream(new CloudPlayResult(t.Address.AbsoluteUri,
                headers,AudioMimeType(t.Track),".m4a") { UseBoundedRanges=true },t.Track))).ToArray();
            var local = RegisterBiliStream(new CloudPlayResult(address.AbsoluteUri, headers, "video/mp4", ".mp4")
            {
                UseBoundedRanges = true
            }, video.Metadata);
            return new SpiderPlayResult(local, new Dictionary<string, string>(), 0, 0, Danmaku: danmaku,
                ContentType: "video/mp4", AudioTracks: audio, ReplaceHeaders: true)
            {
                ColorKind = colorKind,
                CustomColorSupported = customColorSupported,
                HasEnhancedColorSource = enhancedColorSource,
                ProviderVideoHeights = AvailableHeights(options),
                ProviderQualities = options,
                ResolvedQuality = options.First(option => option.ProviderId == video.Id),
                BiliAudioChoices = audioChoices,
                SeekOnAudioTrackChange = audio.Length > 0,
                PlaybackNotice = colorNotice
            };
        }
        if (quality.IsSpecific && actualDirect != requested) throw UnavailableQuality(quality);
        if (directError is not null)
            throw new InvalidOperationException(directError.Message, directError);
        if (actualDirect == 0 && tracks.Count > 0 && (availableTracks.Length == 0 || playbackTracks.Length == 0))
            throw new NotSupportedException(VideoColorCompatibility.DolbyOnlyMessage);
        if (ProgressiveAddress(direct) is null && dashError is not null)
            throw new InvalidOperationException(dashError.Message, dashError);
        return CreateProgressive(direct, headers, danmaku, options, options.FirstOrDefault(option => option.ProviderId == actualDirect))
            with
            {
                PlaybackNotice = colorNotice,
                ColorKind = colorKind,
                CustomColorSupported = customColorSupported,
                HasEnhancedColorSource = enhancedColorSource
            };
    }

    private SpiderPlayResult CreateProgressive(JsonElement data, IReadOnlyDictionary<string, string> headers, Uri danmaku,
        IReadOnlyList<QualityOption> options, QualityOption? selected)
    {
        if (ProgressiveAddress(data) is not { } media)
            throw new NotSupportedException(Array(data, "durl").Length > 1
                ? "该视频没有可用的单文件媒体。" : "哔哩哔哩没有返回此视频的可用播放地址。");
        var local = RegisterBiliStream(new CloudPlayResult(media.AbsoluteUri, headers, "video/mp4", ".mp4")
        {
            UseBoundedRanges = true
        }, Array(data, "durl")[0]);
        return new SpiderPlayResult(local, new Dictionary<string, string>(), 0, 0, Danmaku: danmaku, ContentType: "video/mp4", ReplaceHeaders: true)
        {
            ProviderVideoHeights = AvailableHeights(options),
            ProviderQualities = options,
            ResolvedQuality = selected
        };
    }

    private string RegisterBiliStream(CloudPlayResult media, JsonElement stream)
    {
        var backup = Array(stream, "backup_url").Concat(Array(stream, "backupUrl"))
            .Where(url => url.ValueKind == JsonValueKind.String)
            .Select(url => AsHttpUri(url.GetString() ?? ""))
            .FirstOrDefault(url => url is { Scheme: "https" } && url.AbsoluteUri != media.Url);
        return cloud!.ProxyMedia(media, null, backup is null ? null : token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(media with { Url = backup.AbsoluteUri });
        });
    }

    private static Uri? ProgressiveAddress(JsonElement data)
    {
        var sources = Array(data, "durl");
        return sources.Length == 1 ? AsHttpUri(Text(sources[0], "url")) : null;
    }

    private static Dictionary<int, JsonElement> ReadFormats(params JsonElement[] responses)
    {
        var formats = new Dictionary<int, JsonElement>();
        foreach (var format in responses.SelectMany(response => Array(response, "support_formats")))
            if (Int(format, "quality") is > 0 and var id) formats[id] = format;
        return formats;
    }

    private static Dictionary<int, DashVideo> ReadVideoTracks(JsonElement dash) =>
        Array(dash, "video")
            .Select(track => new DashVideo(Int(track, "id"), ReadTrackAddress(track, "video/mp4"), Text(track, "codecs"), track))
            .Where(track => track.Id > 0 && track.Address is not null)
            .GroupBy(track => track.Id).ToDictionary(group => group.Key, group => group.OrderByDescending(track => track.HasCompatibleBaseLayer)
                .ThenByDescending(track => track.Codec.StartsWith("avc1.", StringComparison.OrdinalIgnoreCase)).First());

    private static QualityOption ReadQuality(int id, JsonElement format, JsonElement track, bool available)
    {
        var (label, height) = QualityFormats.GetValueOrDefault(id);
        var name = Text(format, "new_description");
        if (name.Length == 0)
            name = string.Join(' ', new[] { Text(format, "display_desc"), Text(format, "superscript") }.Where(value => value.Length > 0));
        if (name.Length == 0) name = label ?? $"B 站画质 {id}";
        var fps = VideoFormat.ReadFrameRate(Text(track, "frameRate"));
        if (fps == 0) fps = VideoFormat.ReadFrameRate(Text(track, "frame_rate"));
        var bandwidth = Int(track, "bandwidth");
        return new QualityOption(name, height > 0 ? height : Int(track, "height"))
        {
            FrameRate = fps,
            BandwidthBps = bandwidth > 0 ? bandwidth : null,
            ProviderId = id,
            IsAvailable = available
        };
    }

    private static HashSet<int> AvailableHeights(IEnumerable<QualityOption> options) =>
        options.Where(option => option.IsAvailable && option.Height > 0).Select(option => option.Height).ToHashSet();

    private static NotSupportedException UnavailableQuality(QualityOption quality) =>
        new($"B 站未向当前会话提供「{quality.Name}」的可播流。");

    private sealed record DashVideo(int Id, Uri? Address, string Codec, JsonElement Metadata)
    {
        public bool IsPlayable => Address is not null || Id > 0;
        public bool HasCompatibleBaseLayer => !VideoColorCompatibility.RequiresDolbyDecoder(Codec);
        public bool HasEnhancedColor => Id is 125 or 126 || VideoColorCompatibility.IsDolbyCodec(Codec);
    }

    private static Uri? ReadAudioTrackAddress(JsonElement track)
    {
        var type = Text(track, "mime_type");
        if (type.Length == 0) type = Text(track, "mimeType");
        if (type.Length > 0 && !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return null;
        return AsHttpUri(Text(track, "base_url")) ?? AsHttpUri(Text(track, "baseUrl")) ??
            Array(track, "backup_url").Concat(Array(track, "backupUrl"))
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => AsHttpUri(value.GetString() ?? "")).FirstOrDefault(uri => uri?.Scheme == "https");
    }

    private static string AudioMimeType(JsonElement track)
    {
        var type = Text(track, "mime_type");
        if (type.Length == 0) type = Text(track, "mimeType");
        return AudioMedia.IsAudioType(type) ? type : "audio/mp4";
    }

    private static Uri? ReadTrackAddress(JsonElement track, string mediaType)
    {
        var type = Text(track, "mime_type");
        if (!mediaType.Equals(type.Length > 0 ? type : Text(track, "mimeType"), StringComparison.OrdinalIgnoreCase)) return null;
        return AsHttpUri(Text(track, "base_url")) ?? AsHttpUri(Text(track, "baseUrl"));
    }

    private static async Task<(JsonElement Data, Exception? Error)> ReadPlaybackResultAsync(Task<JsonElement> request, CancellationToken token)
    {
        try { return (await request.ConfigureAwait(false), null); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or InvalidDataException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            return (default, ex);
        }
    }

    private async Task<JsonElement> ReadWbiApiAsync(SourceSite site, string path, CancellationToken token, params (string Key, string Value)[] parameters)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (buvid3, buvid4, img, sub) = await EnsurePublicWbiContextAsync(site, token).ConfigureAwait(false);
            var siteCookie = site.GetHeaders().GetValueOrDefault("Cookie") ?? Text(site.Ext, "cookie");
            var accountCookie = account is null ? null : await account.GetPlaybackCookieAsync(token).ConfigureAwait(false);
            var verifiedSession = await ReadVerifiedBiliSessionAsync(token).ConfigureAwait(false);
            var sessionCookie = MergeCookies(MergeCookies(accountCookie, verifiedSession?.CookieHeader), siteCookie);
            if (buvid3.Length > 0 && CookieValue(sessionCookie, "buvid3") is null)
                sessionCookie = AppendCookie(sessionCookie, "buvid3", buvid3);
            if (buvid4.Length > 0 && CookieValue(sessionCookie, "buvid4") is null)
                sessionCookie = AppendCookie(sessionCookie, "buvid4", buvid4);
            try
            {
                if (img.Length > 0 && sub.Length > 0)
                {
                    var signedQuery = BilibiliWebQuery.Create(img, sub, parameters);
                    return await ReadApiQueryAsync(site, path, signedQuery, token, sessionCookie, userAgent: verifiedSession?.UserAgent).ConfigureAwait(false);
                }
                if (path.Contains("/wbi/", StringComparison.Ordinal))
                    throw new InvalidDataException("哔哩哔哩 WBI 校验参数暂不可用，请稍后重试。");
                var rawQuery = string.Join('&', parameters.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"));
                return await ReadApiQueryAsync(site, path, rawQuery, token, sessionCookie, userAgent: verifiedSession?.UserAgent).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                Diagnostics.Log($"哔哩 WBI 请求被拒绝，刷新校验参数后重试 ({site.Key})");
                _wbiState = new WbiState(string.Empty, string.Empty, string.Empty, string.Empty, DateTimeOffset.MinValue);
                await Task.Delay(TimeSpan.FromMilliseconds(400), token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt > 0 && ex.StatusCode == HttpStatusCode.PreconditionFailed &&
                path.Contains("/wbi/", StringComparison.Ordinal))
            {
                throw new SiteVerificationRequiredException(site.Key, site.Name,
                    new Uri("https://search.bilibili.com/"), SiteVerificationKind.BrowserChallenge,
                    "哔哩哔哩需要在官方页面完成验证后搜索。");
            }
        }
    }

    private async Task<SiteSession?> ReadVerifiedBiliSessionAsync(CancellationToken token)
    {
        if (http.Sessions is not { } sessions) return null;
        return await sessions.GetAsync(new Uri("https://api.bilibili.com/"), token).ConfigureAwait(false)
            ?? await sessions.GetAsync(new Uri("https://search.bilibili.com/"), token).ConfigureAwait(false);
    }

    private async Task<(string Buvid3, string Buvid4, string ImgUrl, string SubUrl)> EnsurePublicWbiContextAsync(SourceSite site, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var cached = _wbiState;
        if (now < cached.ExpiresAt && cached.Buvid3.Length > 0 && cached.Img.Length > 0 && cached.Sub.Length > 0)
            return (cached.Buvid3, cached.Buvid4, cached.Img, cached.Sub);

        await PublicWbiGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            cached = _wbiState;
            if (now < cached.ExpiresAt && cached.Buvid3.Length > 0 && cached.Img.Length > 0 && cached.Sub.Length > 0)
                return (cached.Buvid3, cached.Buvid4, cached.Img, cached.Sub);

            if (cached.Buvid3.Length == 0)
            {
                try
                {
                    var spi = await ReadApiAsync(site, "/x/frontend/finger/spi", token).ConfigureAwait(false);
                    var b3 = Text(spi, "b_3");
                    var b4 = Text(spi, "b_4");
                    if (b3.Length > 0) _wbiState = _wbiState with { Buvid3 = b3, Buvid4 = b4 };
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
                {
                    Diagnostics.Log($"哔哩 buvid3 获取跳过: {ex.GetType().Name}");
                }
            }

            try
            {
                var navCookie = _wbiState.Buvid3.Length > 0
                    ? (_wbiState.Buvid4.Length > 0 ? $"buvid3={_wbiState.Buvid3}; buvid4={_wbiState.Buvid4}" : $"buvid3={_wbiState.Buvid3}")
                    : null;
                var nav = await ReadApiQueryAsync(site, "/x/web-interface/nav", string.Empty, token, navCookie).ConfigureAwait(false);
                var wbi = Value(nav, "wbi_img");
                var img = Text(wbi, "img_url");
                var sub = Text(wbi, "sub_url");
                if (img.Length > 0 && sub.Length > 0)
                {
                    // Without buvid3 the context is incomplete and 412-prone; retry it soon instead of caching for 30 minutes.
                    var ttl = _wbiState.Buvid3.Length > 0 ? TimeSpan.FromMinutes(30) : TimeSpan.FromSeconds(45);
                    _wbiState = new WbiState(_wbiState.Buvid3, _wbiState.Buvid4, img, sub, DateTimeOffset.UtcNow + ttl);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
            {
                Diagnostics.Log($"哔哩 WBI 密钥获取跳过: {ex.GetType().Name}");
            }

            cached = _wbiState;
            return (cached.Buvid3, cached.Buvid4, cached.Img, cached.Sub);
        }
        finally
        {
            PublicWbiGate.Release();
        }
    }

    private Task<JsonElement> ReadApiAsync(SourceSite site, string path, CancellationToken token, params (string Key, string Value)[] parameters) =>
        ReadApiQueryAsync(site, path, string.Join('&', parameters.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}")), token);

    private async Task<JsonElement> ReadApiQueryAsync(SourceSite site, string path, string query, CancellationToken token,
        string? session = null, bool allowLoginRetry = true, string? userAgent = null)
    {
        var headers = new Dictionary<string, string>(PublicHeaders, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(userAgent) && userAgent.IndexOfAny(['\r', '\n']) < 0)
            headers["User-Agent"] = userAgent.Trim();
        var cookie = session ?? site.GetHeaders().GetValueOrDefault("Cookie") ?? Text(site.Ext, "cookie");
        if (!string.IsNullOrWhiteSpace(cookie) && !Uri.TryCreate(cookie, UriKind.Absolute, out _) && cookie.IndexOfAny(['\r', '\n']) < 0)
            headers["Cookie"] = cookie;
        var url = query.Length == 0 ? Api + path : Api + path + "?" + query;
        var payload = await http.GetBytesAsync(url, headers, maxBytes: 4 * 1024 * 1024, cancellationToken: token, scopeRedirectHeaders: true)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(payload.Content);
        var root = document.RootElement;
        var code = Value(root, "code");
        var data = Value(root, "data");
        if (data.ValueKind == JsonValueKind.Undefined && Value(root, "result").ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            data = Value(root, "result");
        if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var status))
            throw new InvalidDataException("哔哩哔哩响应格式无法识别。");
        if (status == 0 && !string.IsNullOrWhiteSpace(Text(data, "v_voucher")))
            throw new SiteVerificationRequiredException(site.Key, site.Name,
                new Uri("https://search.bilibili.com/"), SiteVerificationKind.BrowserChallenge,
                "哔哩哔哩需要在官方页面完成验证后搜索。");
        if (status == 0 || path == "/x/web-interface/nav" && status == -101) return data.Clone();
        if (status == -101 && session is not null && allowLoginRetry)
        {
            var buvid3 = CookieValue(session, "buvid3")
                ?? (_wbiState.Buvid3.Length > 0 ? _wbiState.Buvid3 : null);
            return await ReadApiQueryAsync(site, path, query, token,
                buvid3 is null ? string.Empty : $"buvid3={buvid3}", allowLoginRetry: false).ConfigureAwait(false);
        }
        if (status == -412) throw new HttpRequestException("哔哩哔哩拒绝当前请求。", null, HttpStatusCode.PreconditionFailed);
        if (status == -352) throw new SiteVerificationRequiredException(site.Key, site.Name,
            new Uri("https://search.bilibili.com/"), SiteVerificationKind.BrowserChallenge, "站点搜索需要验证码。");
        if (status == -101) throw new InvalidOperationException("此哔哩哔哩视频需要登录。");
        throw new InvalidDataException($"哔哩哔哩接口返回 {status}。");
    }

    private static string? MergeCookies(string? preferred, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(preferred)) return string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim();
        if (string.IsNullOrWhiteSpace(fallback)) return preferred.Trim();
        var values = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[] { preferred, fallback })
        {
            foreach (var part in source.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = part.IndexOf('=');
                if (separator <= 0 || !names.Add(part[..separator].Trim())) continue;
                values.Add(part);
            }
        }
        return values.Count > 0 ? string.Join("; ", values) : null;
    }

    private static string AppendCookie(string? cookie, string name, string value) =>
        string.IsNullOrWhiteSpace(cookie) ? $"{name}={value}" : $"{cookie.TrimEnd(';', ' ')}; {name}={value}";

    private static string? CookieValue(string? cookie, string name)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return null;
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0 || !string.Equals(part[..separator].Trim(), name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = part[(separator + 1)..].Trim();
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    private static List<VodItem> Videos(SourceSite site, JsonElement data, string property) =>
        Array(data, property).Select(value => Item(site, value)).OfType<VodItem>().ToList();

    private static VodItem? Item(SourceSite site, JsonElement data)
    {
        var aid = Text(data, "aid");
        var bvid = Text(data, "bvid");
        var name = PlaybackParsing.StripHtml(Text(data, "title"));
        if ((!NumericId(aid) && !IsBvid(bvid)) || name.Length == 0) return null;
        var picture = Text(data, "pic");
        if (picture.StartsWith("//", StringComparison.Ordinal)) picture = "https:" + picture;
        var date = Text(data, "pubdate");
        var year = long.TryParse(date, NumberStyles.None, CultureInfo.InvariantCulture, out var stamp) && stamp is > 0 and < 253402272000L
            ? DateTimeOffset.FromUnixTimeSeconds(stamp).ToOffset(TimeSpan.FromHours(8)).Year.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var duration = Text(data, "duration");
        if (duration.Length == 0) duration = Text(data, "length");
        if (int.TryParse(duration, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            duration = seconds < 3600 ? $"{seconds / 60}:{seconds % 60:00}" : $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}";
        var author = Text(Value(data, "owner"), "name");
        return new VodItem
        {
            Id = IsBvid(bvid) ? $"{bvid}@{aid}" : aid, Name = name,
            Picture = site.Key == LibraryKey ? LibraryPicture(data, "pic") : AsHttpUri(picture)?.AbsoluteUri ?? string.Empty,
            Year = year, Remarks = duration, TypeName = Text(data, "tname"), Director = author.Length > 0 ? author : Text(data, "author"),
            Content = PlaybackParsing.StripHtml(Text(data, "desc")), SiteKey = site.Key, SiteName = site.Name
        };
    }

    private static string? EpisodeEntry(string aid, string cid, string name) => NumericId(aid) && NumericId(cid)
        ? $"{(name.Length > 0 ? name.Replace('$', '＄').Replace('#', '＃') : "正片")}${aid}+{cid}" : null;

    private static Uri? ChannelConfig(SourceSite site)
    {
        if (site.Ext.ValueKind == JsonValueKind.String)
            return AsHttpUri(site.Ext.GetString() ?? string.Empty);
        return AsHttpUri(Text(site.Ext, "json"));
    }

    internal static byte[] MaybeGunzip(byte[] payload)
    {
        if (payload.Length < 2 || payload[0] != 0x1F || payload[1] != 0x8B)
            return payload;
        const int maxDecompressedBytes = 8 * 1024 * 1024;
        using var input = new MemoryStream(payload, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxDecompressedBytes)
                throw new InvalidDataException("哔哩分类配置压缩包超出安全大小限制。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
    private static Uri? AsHttpUri(string text) => Uri.TryCreate(text, UriKind.Absolute, out var result) &&
        result.Scheme is "http" or "https" && result.UserInfo.Length == 0 ? result : null;
    private static bool NumericId(string value) => value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit);
    private static bool IsBvid(string value) => value.Length == 12 && value.StartsWith("BV", StringComparison.Ordinal) && value.All(char.IsAsciiLetterOrDigit);
    private static JsonElement Value(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;
    private static string Text(JsonElement root, string key)
    {
        var value = Value(root, key);
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        };
    }
    private static int Int(JsonElement root, string key) => AsInt(Value(root, key));
    private static int AsInt(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
    internal static long Long(JsonElement root, string key) => AsLong(Value(root, key));
    internal static long AsLong(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out var number) => number,
        JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => 0
    };
    private static JsonElement[] Array(JsonElement root, string key) =>
        Value(root, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
}
