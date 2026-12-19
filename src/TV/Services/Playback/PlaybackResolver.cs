using System.Text;
using TV.Models;
using TV.Services.Http;
using TV.Services.Cloud;
using TV.Services.Library;
using TV.Services.Link;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

namespace TV.Services.Playback;

public sealed class PlaybackResolver(AppServices services)
{
    private SourceHttpClient TransportFor(PlaybackRequest request) =>
        request.Item?.FromLinkedDevice == true ? services.LinkedHttp : services.Http;

    public Task<PlaybackRequest> ResolveAsync(PlaybackRequest source, QualityOption quality, CancellationToken token) =>
        ResolveAsync(source, quality, getHdrOutput: null, token);

    internal Task<PlaybackRequest> ResolveForDownloadAsync(PlaybackRequest source, CancellationToken token) =>
        ResolveAsync(source, new QualityOption("原画", -1), getHdrOutput: null, token, forDownload: true);

    internal async Task<PlaybackRequest> ResolveAsync(PlaybackRequest source, QualityOption quality,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token, bool forDownload = false)
    {
        var request = source.Copy();
        var linked = request.Item?.FromLinkedDevice == true;
        if (linked)
        {
            var localSite = services.Config.FindSite(request.SiteKey);
            var line = request.Lines.ElementAtOrDefault(request.LineIndex)?.Name ?? string.Empty;
            var active = request.Url.StartsWith(LinkEpisode.Marker, StringComparison.Ordinal) ? services.SiteLink.CurrentSession : null;
            var media = await LinkEpisode.ResolveCurrentAsync(active, localSite, line, request.Url, services.LinkedHttp, token);
            if (active != null && services.SiteLink.CurrentSession != active) throw LinkSession.Unavailable();
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(localSite, services.Config.FindSite(request.SiteKey)))
                throw new SiteUnavailableException("仓库已更改，请刷新详情后再试。", "link-media");
            request.Url = media.Url;
            request.Headers = new(media.Headers, StringComparer.OrdinalIgnoreCase);
            request.IsDiscImage = false;
        }
        request.Has48KhzSbr = false;
        var episodeName = request.Lines.ElementAtOrDefault(request.LineIndex)?.Episodes.ElementAtOrDefault(request.EpisodeIndex)?.Name ?? "";
        request.IsMusic |= AudioMedia.IsAudio(request.Url) || AudioMedia.IsAudio(episodeName);
        request.IsDiscImage |= !linked && (IsoMediaReader.IsIsoPath(request.Url) || IsoMediaReader.IsIsoPath(episodeName) || IsoMediaReader.IsIsoPath(request.Title));
        request.MusicLyrics ??= request.Item?.Lyrics;
        if (MagnetPlayback.IsMagnet(request.Url)) return ResolveMagnet(request);
        if (MediaServerService.IsMediaServerUri(request.Url))
        {
            if (services.PlayerOnly || services.MediaServers is null)
                throw new InvalidOperationException("自建影视库服务未初始化。");
            var resolved = await services.MediaServers.ResolveMediaServerUriAsync(request, token);
            if (resolved.Url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(resolved.Url, UriKind.Absolute, out var nasUri) &&
                !resolved.IsMusic && !forDownload && !resolved.IsDiscImage)
                await ApplyProbedColorAsync(resolved, MediaColorProbe.ProbeFile(nasUri.LocalPath), getHdrOutput, token);
            return resolved;
        }
        if (Uri.TryCreate(request.Url, UriKind.Absolute, out var input) && input.IsFile)
        {
            var allowedLocal = request.Kind == PlaybackKind.Vod && request.SiteKey == "local";
            var allowedNas = !allowedLocal && request.Kind == PlaybackKind.Vod &&
                request.SiteKey.StartsWith("mediaserver:", StringComparison.Ordinal) &&
                !services.PlayerOnly && services.MediaServers is not null &&
                await services.MediaServers.IsAllowedNasPathAsync(input.LocalPath, token);
            if (!allowedLocal && !allowedNas)
                throw new InvalidDataException("远程站点不能打开本地文件。");
            request.HasFixedVideoTrack = !request.IsMusic;
            request.IsDiscImage |= IsoMediaReader.IsIsoPath(input.LocalPath);
            if (!request.IsMusic && !forDownload && !request.IsDiscImage)
            {
                var path = input.LocalPath;
                var color = await Task.Run(() => MediaColorProbe.ProbeFile(path), token);
                token.ThrowIfCancellationRequested();
                await ApplyProbedColorAsync(request, color, getHdrOutput, token);
            }
            return request;
        }
        if (!linked && request.IsIncomingCast && input?.Scheme is "http" or "https") return request;
        var config = services.Config.Current;
        var site = linked ? null : services.Config.FindSite(request.SiteKey);
        var parses = services.Config.FindParsesForSite(request.SiteKey);
        var flag = request.Lines.ElementAtOrDefault(request.LineIndex)?.Name ?? string.Empty;
        string? contentType = null;
        string? closedHls = null;
        var useHttpProxy = linked;
        var unwrapPngHlsSegments = false;
        var usesDeclaredAudioVariant = false;
        var probePrefetchedAudio = false;
        var probePrefetchedColor = false;
        if (!linked && CloudShareLink.TryParse(request.Url, out _))
        {
            var share = await services.Cloud.GetShareAsync(request.Url, token);
            var file = share.Files.FirstOrDefault() ?? throw new InvalidDataException("分享中没有可播放的媒体文件。");
            request.IsMusic |= AudioMedia.IsAudio(file.Name);
            request.IsDiscImage |= IsoMediaReader.IsIsoPath(file.Name);
            request.Url = CloudDriveService.GetPlaybackId(file);
            input = new Uri(request.Url);
        }
        if (request.Url.StartsWith("cloud://", StringComparison.OrdinalIgnoreCase))
        {
            var originalLine = flag.Contains("原画", StringComparison.Ordinal) || flag.StartsWith("夸父原", StringComparison.Ordinal);
            var cloudQuality = quality.Height == 0 && originalLine ? new QualityOption("原画", -1) : quality;
            if (cloudQuality.IsSpecific && !cloudQuality.RequestsOriginal && input?.Host is "ali" or "baidu")
                throw new NotSupportedException($"该网盘未提供 {quality.Name}。");
            CloudPlayResult cloud;
            try
            {
                cloud = forDownload ? await services.Cloud.ResolveAsync(request.Url, "原画", token)
                    : await services.Cloud.ResolveAsync(request.Url, cloudQuality, token);
            }
            catch (InvalidOperationException ex) when (!forDownload && input?.Host == "quark" && quality.Name == "自动" && cloudQuality.RequestsOriginal &&
                ex.Message.StartsWith("原画地址获取失败", StringComparison.Ordinal))
            {
                cloudQuality = quality;
                cloud = await services.Cloud.ResolveAsync(request.Url, cloudQuality, token);
            }
            request.Url = cloud.Url;
            request.IsMusic |= AudioMedia.IsAudio(cloud.Url) || AudioMedia.IsAudioType(cloud.ContentType);
            request.IsDiscImage |= IsoMediaReader.IsIsoPath(cloud.Url) ||
                string.Equals(cloud.ContentType, "application/x-iso9660-image", StringComparison.OrdinalIgnoreCase);
            request.CloudSubtitles = cloud.SubtitleTracks ?? [];
            request.AvailableQualities = cloud.AvailableQualities;
            request.ResolvedQuality = cloud.ResolvedQuality;
            request.Notice = cloud.Notice;
            request.HasFixedVideoTrack = request.IsDiscImage || (cloud.ResolvedQuality?.RequestsOriginal == true ||
                cloudQuality.RequestsOriginal && cloud.AvailableVideoHeights is not { Count: > 0 } &&
                cloud.ResolvedQuality is null)
                || input?.Host is "ali" or "baidu";
            if (cloud.AvailableVideoHeights is { Count: > 0 } heights)
            {
                request.AvailableVideoHeights = heights;
                request.UsesProviderVideoHeights = true;
            }
            // The default MP4 and adaptive demuxers can fault when stopping a retimed seek on Quark/UC transcoded streams.
            // Original (原画) files are standard unmodified containers served via CloudBlockCache and play far more cleanly
            // with LibVLC's native mp4/mkv demuxers (avoiding avformat DEMUX_SET_TIME / post-pause audio track drops).
            var isOriginalFile = cloudQuality.RequestsOriginal || cloud.ResolvedQuality?.RequestsOriginal == true;
            request.UseAvformatDemuxer = input?.Host is "quark" or "uc" && !isOriginalFile &&
                (cloud.ContentType == "video/mp4" || HlsManifest.IsPlaylist(cloud.Url, cloud.ContentType));
            if (input?.Host == "ali") request.AvailableVideoHeights = new HashSet<int>();
            request.Headers.Clear();
            return request;
        }

        if (!linked && site?.Type is 3 or 4)
        {
            if (forDownload && (NetEaseMusicProvider.Supports(site) || DjMusicProvider.Supports(site)))
                throw new NotSupportedException("站点仅提供在线试听。");
            var isBilibili = BilibiliVodProvider.Supports(site);
            var nativeAdvanced = isBilibili && await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.NativeAdvancedColorKey, token);
            var colorRestoration = isBilibili && await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.ColorRestorationKey, token);
            bool? nativeHdr = getHdrOutput is not null && nativeAdvanced && !forDownload && !request.IsMusic && isBilibili
                ? await getHdrOutput(token) : null;
            var result = await services.Vod.ResolvePlayAsync(site, flag, request.Url, quality, request.Item?.CloudProvider, forDownload, nativeHdr, colorRestoration, token);
            if (Uri.TryCreate(result.Url, UriKind.Absolute, out var localProxy) && localProxy.IsLoopback &&
                !services.Cloud.OwnsMediaAddress(localProxy) && !AndroidHostMedia.TryGetHlsTarget(result.Url, out _))
                throw new SiteUnavailableException("此播放地址需要外部适配器的媒体代理。", "external-media-proxy");
            foreach (var address in (result.Subtitles ?? []).Concat(result.AudioTracks ?? []).Concat(result.AudioVariants.Select(v => v.Url)))
                EnsureNativeProxy(address);
            request.Notice ??= result.PlaybackNotice;
            request.ColorKind = result.ColorKind;
            request.NativeHdrOutput = nativeHdr == true;
            request.UseCustomColorRendering = result.ColorKind == VideoColorKind.DolbyVisionProfile5 ||
                nativeHdr == false && colorRestoration && result.CustomColorSupported;
            request.PromptForColorRestoration = nativeHdr == false && !colorRestoration &&
                result.HasEnhancedColorSource && result.ColorKind != VideoColorKind.DolbyVisionProfile5;
            if (result.Subtitles is not null) request.Subtitles = request.Subtitles.Concat(result.Subtitles).Distinct().ToList();
            if (result.AudioTracks is not null) request.AudioTracks = request.AudioTracks.Concat(result.AudioTracks).Distinct().ToList();
            request.Danmaku = result.Danmaku ?? request.Danmaku;
            if (result.ReplaceHeaders) request.Headers.Clear();
            foreach (var header in result.Headers) request.Headers[header.Key] = header.Value;
            request.Url = result.Url;
            if (MagnetPlayback.IsMagnet(request.Url)) return ResolveMagnet(request);
            contentType = HlsManifest.RecognizeResponse(request.Url, result.ContentType) ?? result.ContentType;
            if (result.Parse == 0 && result.Jx == 0 && AndroidHostMedia.TryGetHlsTarget(request.Url, out var androidHls))
            {
                var publicHeaders = MediaRequestHeaders.ForTarget(request.Headers, new Uri(request.Url), androidHls);
                var payload = await TransportFor(request).GetBytesAsync(androidHls.AbsoluteUri, publicHeaders,
                    maxBytes: 2 * 1024 * 1024, cancellationToken: token, scopeRedirectHeaders: true);
                if (!HlsManifest.IsManifest(Encoding.UTF8.GetString(payload.Content)))
                    throw new InvalidDataException("Android 本机代理未提供有效的 HLS 播放列表。");
                var scopedHeaders = MediaRequestHeaders.ForTarget(publicHeaders, androidHls, payload.FinalUri);
                request.Headers = new(scopedHeaders, StringComparer.OrdinalIgnoreCase);
                request.Url = payload.FinalUri.AbsoluteUri;
                contentType = "application/vnd.apple.mpegurl";
            }
            request.MusicLyrics = result.MusicLyrics ?? request.MusicLyrics;
            request.MusicCover = result.MusicCover ?? request.MusicCover;
            request.MusicTranslatedLyrics = result.MusicTranslatedLyrics ?? request.MusicTranslatedLyrics;
            request.MusicTitle = result.MusicTitle ?? request.MusicTitle;
            request.MusicArtist = result.MusicArtist ?? request.MusicArtist;
            request.MusicAlbum = result.MusicAlbum ?? request.MusicAlbum;
            request.IsMusic |= result.BrowserAudioPlayback || result.AudioVariants.Count > 0 ||
                AudioMedia.IsAudioType(contentType) || AudioMedia.IsAudio(request.Url);
            useHttpProxy = result.UseHttpProxy || AndroidHostMedia.TryGetHlsTarget(result.Url, out _);
            unwrapPngHlsSegments = result.UnwrapPngHlsSegments;
            request.UnwrapPngHlsSegments = unwrapPngHlsSegments;
            request.SeekOnAudioTrackChange = result.SeekOnAudioTrackChange;
            request.BiliAudioChoices = result.BiliAudioChoices;
            if (result.ProviderQualities is { } options)
            {
                request.AvailableQualities = options;
                request.ResolvedQuality = result.ResolvedQuality;
                request.CurrentStreamBandwidthBps = result.ResolvedQuality?.BandwidthBps ?? 0;
                request.UsesProviderVideoHeights = true;
            }
            if (result.ProviderVideoHeights is { } heights)
            {
                request.AvailableVideoHeights = heights;
                request.UsesProviderVideoHeights = true;
            }
            var variant = AudioVariant.Select(result.AudioVariants, quality, result.Url);
            if (AudioVariant.IsProviderOption(quality) && variant is null)
                throw new NotSupportedException("该站点目前没有返回所选音质。");
            if (result.AudioVariants.Count > 0)
            {
                request.AvailableQualities = result.AudioVariants.Select(choice => choice.Option).ToArray();
                if (variant is not null)
                {
                    usesDeclaredAudioVariant = true;
                    if (Uri.TryCreate(result.Url, UriKind.Absolute, out var origin))
                        request.Headers = new(MediaRequestHeaders.ForTarget(request.Headers, origin, variant.Url), StringComparer.OrdinalIgnoreCase);
                    request.Url = variant.Url.AbsoluteUri;
                    contentType = variant.ContentType;
                    request.ResolvedQuality = variant.Option;
                }
            }
            var directMedia = PlayUrlResolver.IsDirectMediaUrl(request.Url) || AudioMedia.IsAudioType(contentType);
            if (!directMedia && variant is null && result.Parse == 1 && result.Jx != 1 && result.BrowserMediaFilter is null &&
                Uri.TryCreate(request.Url, UriKind.Absolute, out var candidate) && MediaRequestHeaders.IsHttpAddress(candidate))
            {
                contentType = await TransportFor(request).ProbeMediaTypeAsync(candidate, request.Headers, token);
                directMedia = contentType is not null;
                request.IsMusic |= AudioMedia.IsAudioType(contentType);
            }
            if (variant is null && (result.Parse == 1 || result.Jx == 1) && !directMedia)
            {
                var sniffed = result.Jx == 1 ? null : await CSharpPagePlayback.ResolveAsync(services.Http, request.Url, request.Headers,
                    request.SiteKey, site.Name, result.BrowserMediaFilter, result.BrowserAudioPlayback || request.IsMusic, token);
                if (sniffed is not null)
                {
                    if (Uri.TryCreate(result.Url, UriKind.Absolute, out var page))
                    {
                        var scoped = MediaRequestHeaders.ForTarget(request.Headers, page, new Uri(sniffed.Url));
                        if (!ReferenceEquals(scoped, request.Headers))
                        {
                            request.Headers.Clear();
                            foreach (var (name, value) in scoped) request.Headers[name] = value;
                        }
                    }
                    foreach (var (name, value) in sniffed.Headers) request.Headers[name] = value;
                    request.Url = sniffed.Url;
                    contentType = sniffed.ContentType;
                }
                else
                {
                    if (result.BrowserAudioPlayback) throw new KugouMediaUnavailableException(result.Url);
                    if (result.BrowserFailureMessage is { } message) throw new NotSupportedException(message);
                    await ResolveParserAsync(request, parses, token);
                    if (!PlayUrlResolver.IsDirectMediaUrl(request.Url) && !IsLoopback(request.Url))
                    {
                        if (request.Url != result.Url && Uri.TryCreate(request.Url, UriKind.Absolute, out var resolved))
                            contentType = HlsManifest.RecognizeResponse(request.Url,
                                await TransportFor(request).ProbeMediaTypeAsync(resolved, request.Headers, token));
                        if (contentType is null)
                            throw new SiteUnavailableException("此播放页没有返回 C# 可识别的媒体数据，请切换线路或更新适配。", "csharp-page-playback-unavailable");
                    }
                    request.Headers.TryAdd("Referer", result.Url);
                }
            }
        }
        else if (!linked && request.Kind == PlaybackKind.Vod && parses.Count > 0)
        {
            await ResolveParserAsync(request, parses, token);
        }
        if (MagnetPlayback.IsMagnet(request.Url)) return ResolveMagnet(request);
        if (!IsRemoteMediaAddress(request.Url))
            throw new InvalidDataException("站点未提供支持的播放地址。");
        if (site?.Type is 3 or 4 && Uri.TryCreate(request.Url, UriKind.Absolute, out var resolvedMedia))
            EnsureNativeProxy(resolvedMedia);

        if (!request.UsesProviderVideoHeights)
        {
            if (request.Kind == PlaybackKind.Vod && contentType is null or "" or "application/octet-stream" or "binary/octet-stream" &&
                !PlayUrlResolver.IsDirectMediaUrl(request.Url) &&
                Uri.TryCreate(request.Url, UriKind.Absolute, out var probe) && probe.Scheme is "http" or "https")
                contentType = await TransportFor(request).ProbeMediaTypeAsync(probe, request.Headers, token);
            request.IsMusic |= AudioMedia.IsAudioType(contentType);
            if (HlsManifest.IsPlaylist(request.Url, contentType))
            {
                var payload = await ReadPlaylistAsync(request, !quality.IsSpecific && !quality.RequestsOriginal, token);
                if (payload is not null)
                {
                    var master = Encoding.UTF8.GetString(payload.Content);
                    if (!HlsManifest.IsManifest(master) && (quality.IsSpecific || quality.RequestsOriginal))
                        throw new InvalidDataException("片源未返回有效的 HLS 播放列表。");
                    var nativeAdvanced = await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.NativeAdvancedColorKey, token);
                    var colorRestoration = await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.ColorRestorationKey, token);
                    var clarityEnhancement = await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.ClarityEnhancementKey, token);
                    bool? hdrOutput = !request.IsMusic && getHdrOutput is not null &&
                        master.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal) ? nativeAdvanced && await getHdrOutput(token) : null;
                    var variantQuality = usesDeclaredAudioVariant
                        ? new QualityOption("自动", 0) : quality;
                    if (HlsManifest.SelectQualities(master, variantQuality, hdrOutput, colorRestoration, request.TargetMaxBandwidthBps,
                        expectAudio: request.IsMusic) is { } selection)
                    {
                        if (selection.AudioOnly && request.Kind == PlaybackKind.Vod) request.IsMusic = true;
                        if (selection.RequiresDolbyVision)
                            throw new NotSupportedException(VideoColorCompatibility.DolbyOnlyMessage);
                        request.Notice ??= selection.ColorNotice;
                        request.ColorKind = selection.IsDolbyProfile5 ? VideoColorKind.DolbyVisionProfile5 : selection.Range switch
                        {
                            HlsVideoRange.Sdr => VideoColorKind.Sdr,
                            HlsVideoRange.Pq => VideoColorKind.Hdr10,
                            HlsVideoRange.Hlg => VideoColorKind.Hlg,
                            HlsVideoRange.DolbyVision => VideoColorKind.DolbyVision,
                            _ => VideoColorKind.Unknown
                        };
                        request.NativeHdrOutput = hdrOutput == true;
                        request.UseCustomColorRendering = request.ColorKind == VideoColorKind.DolbyVisionProfile5 ||
                            hdrOutput == false && colorRestoration && VideoColorCompatibility.IsEnhancedColor(request.ColorKind);
                        request.PromptForColorRestoration = hdrOutput == false && !colorRestoration &&
                            selection.EnhancedColorAvailable && request.ColorKind != VideoColorKind.DolbyVisionProfile5;
                        if (selection.Heights.Count > 0)
                        {
                            request.AvailableVideoHeights = selection.Heights;
                            request.MainVideoHeight = Math.Max(request.MainVideoHeight,
                                selection.SelectedQuality?.Height is > 0 and var selectedH ? selectedH : selection.Heights.Max());
                        }
                        if (selection.QualityOptions.Count > 0 && (!request.IsMusic || selection.AudioOnly && !usesDeclaredAudioVariant))
                            request.AvailableQualities = selection.QualityOptions;
                        request.ResolvedQuality ??= selection.SelectedQuality;
                        if (request.ResolvedQuality?.Height is > 0 and var resolvedHeight)
                            request.MainVideoHeight = Math.Max(request.MainVideoHeight, resolvedHeight);
                        request.CurrentStreamBandwidthBps = selection.SelectedBandwidthBps;
                        request.SameResolutionBitratesBps = selection.SameResolutionBitratesBps;
                        request.UsesNativeAdaptiveBitrate = !selection.AudioOnly && variantQuality.Height == 0 && !variantQuality.RequestsOriginal &&
                            request.TargetMaxBandwidthBps is not > 0 && selection.VariantCount > 1;
                        if (variantQuality.IsSpecific && selection.VariantCount == 0)
                            throw new NotSupportedException($"该线路未提供 {quality.Name}。");
                        if (hdrOutput.HasValue)
                            Diagnostics.Log($"HLS selected: {quality.Name}, {selection.Range}, {selection.VariantCount} variants, HDR output={hdrOutput.Value}");
                        var needsHlsProbe = request.ColorKind == VideoColorKind.Unknown &&
                            (colorRestoration || nativeAdvanced || (clarityEnhancement && request.MainVideoHeight <= 0));
                        if (!forDownload && !request.IsMusic && !unwrapPngHlsSegments && request.Kind == PlaybackKind.Vod &&
                            site != null && ModuAnimeProvider.Supports(site) && !PreserveHlsTimeline(request, forDownload) &&
                            await TryBindModuPlaylistAsync(request, payload.FinalUri, master, selection, needsHlsProbe, getHdrOutput, token))
                            return request;
                        if (!forDownload && !request.IsMusic && request.Kind == PlaybackKind.Vod && needsHlsProbe)
                        {
                            await TryProbeHlsMediaInfoAsync(request, selection.Playlist ?? master, payload.FinalUri, getHdrOutput, token);
                        }
                        if (!forDownload && !request.IsMusic && request.Kind == PlaybackKind.Vod &&
                            !string.IsNullOrWhiteSpace(selection.PreviewVariantUri) &&
                            Uri.TryCreate(payload.FinalUri, selection.PreviewVariantUri, out var previewUri) &&
                            MediaRequestHeaders.IsHttpAddress(previewUri) && (!linked || LinkCatalog.PublicUrl(previewUri.AbsoluteUri).Length != 0))
                        {
                            var origin = new Uri(request.Url);
                            var previewHeaders = new Dictionary<string, string>(
                                MediaRequestHeaders.ForTarget(request.Headers, origin, previewUri), StringComparer.OrdinalIgnoreCase);
                            request.PreviewUrl = services.Cloud.ProxyMedia(
                                new CloudPlayResult(previewUri.AbsoluteUri, previewHeaders, "application/vnd.apple.mpegurl")
                                {
                                    UnwrapPngHlsSegments = unwrapPngHlsSegments
                                }, isLive: false, preserveTimeline: true);
                            request.PreviewHeaders = null;
                        }
                        if (selection.Playlist is { } selected)
                        {
                            var origin = new Uri(request.Url);
                            var headers = new Dictionary<string, string>(MediaRequestHeaders.ForTarget(request.Headers, origin, payload.FinalUri), StringComparer.OrdinalIgnoreCase);
                            ProxyTracks(request, origin);
                            request.Url = services.Cloud.ProxyMedia(new CloudPlayResult(payload.FinalUri.AbsoluteUri, headers, contentType)
                            {
                                UnwrapPngHlsSegments = unwrapPngHlsSegments
                            }, selected, isLive: request.Kind == PlaybackKind.Live && request.LiveReplayFrom is null,
                                preserveTimeline: PreserveHlsTimeline(request, forDownload));
                            if (request.Kind == PlaybackKind.Vod && !forDownload)
                                AttachProxiedHlsTimeline(request);
                            request.Headers.Clear();
                            return request;
                        }
                    }
                    else if (request.Kind == PlaybackKind.Vod && HlsManifest.IsMediaPlaylist(master))
                    {
                        request.HasFixedVideoTrack = !request.IsMusic;
                        var probeAudio = site != null && GiriVodProvider.Supports(site) && GiriVodProvider.IsMediaOrigin(payload.FinalUri);
                        var probeColor = request.ColorKind == VideoColorKind.Unknown && (colorRestoration || nativeAdvanced || clarityEnhancement);
                        if (!forDownload && !request.IsMusic && probeAudio && useHttpProxy && HlsPlaylistCleaner.IsClosedVod(master) &&
                            await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.SmartPrefetchKey, token))
                        {
                            probePrefetchedAudio = true;
                            probePrefetchedColor = probeColor;
                        }
                        else if (!forDownload && !request.IsMusic && (probeAudio || probeColor))
                        {
                            await TryProbeHlsMediaInfoAsync(request, master, payload.FinalUri, getHdrOutput, token, probeAudio, probeColor);
                        }
                        if (HlsPlaylistCleaner.IsClosedVod(master))
                        {
                            closedHls = master;
                            var origin = new Uri(request.Url);
                            var headers = MediaRequestHeaders.ForTarget(request.Headers, origin, payload.FinalUri);
                            if (!ReferenceEquals(headers, request.Headers)) request.Headers = new(headers, StringComparer.OrdinalIgnoreCase);
                            request.Url = payload.FinalUri.AbsoluteUri;
                            contentType ??= payload.ContentType;
                        }
                    }
                }
            }
            else if (!forDownload && DashManifest.IsPlaylist(request.Url, contentType) && !MediaRequestHeaders.RequiresProxy(request.Headers))
            {
                var payload = await ReadPlaylistAsync(request, !quality.IsSpecific && !quality.RequestsOriginal, token);
                if (payload is not null && DashManifest.SelectQualities(Encoding.UTF8.GetString(payload.Content), payload.FinalUri, quality, request.TargetMaxBandwidthBps) is { } selection)
                {
                    if (selection.Options.Count > 0) request.AvailableQualities = selection.Options;
                    request.ResolvedQuality = selection.SelectedQuality;
                    request.CurrentStreamBandwidthBps = selection.SelectedBandwidthBps;
                    if (selection.ColorKind != VideoColorKind.Unknown && !request.IsMusic)
                        await ApplyProbedColorAsync(request, new MediaColorInfo(selection.ColorKind), getHdrOutput, token);
                    if (quality.IsSpecific && selection.SelectedQuality is null)
                        throw new NotSupportedException($"该线路未提供 {quality.Name}。");
                    if (!request.IsMusic && request.Kind == PlaybackKind.Vod && !string.IsNullOrWhiteSpace(selection.PreviewManifest))
                    {
                        var previewOrigin = new Uri(request.Url);
                        var previewHeaders = MediaRequestHeaders.ForTarget(request.Headers, previewOrigin, payload.FinalUri);
                        request.PreviewUrl = services.Cloud.ProxyMedia(
                            new CloudPlayResult(payload.FinalUri.AbsoluteUri, previewHeaders, DashManifest.ContentType),
                            selection.PreviewManifest);
                        request.PreviewHeaders = null;
                    }
                    if (selection.Manifest is { } selected)
                    {
                        var origin = new Uri(request.Url);
                        var headers = MediaRequestHeaders.ForTarget(request.Headers, origin, payload.FinalUri);
                        ProxyTracks(request, origin);
                        request.Url = services.Cloud.ProxyMedia(new CloudPlayResult(payload.FinalUri.AbsoluteUri, headers,
                            DashManifest.ContentType), selected);
                        request.Headers.Clear();
                        return request;
                    }
                }
            }
            if (quality.IsSpecific && request.ResolvedQuality is null && !flag.Contains(quality.Name, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"该线路未提供 {quality.Name}。");
        }

        request.IsMusic |= AudioMedia.IsAudio(request.Url) || AudioMedia.IsAudioType(contentType);
        request.IsDiscImage |= IsoMediaReader.IsIsoPath(request.Url) ||
            string.Equals(contentType, "application/x-iso9660-image", StringComparison.OrdinalIgnoreCase);
        if (!forDownload && request.Kind == PlaybackKind.Vod && !request.IsMusic && !request.IsDiscImage &&
            !request.UsesProviderVideoHeights && (request.MainVideoHeight <= 0 || request.ColorKind == VideoColorKind.Unknown) &&
            Uri.TryCreate(request.Url, UriKind.Absolute, out var remoteMedia) && remoteMedia.Scheme is "http" or "https" &&
            IsSingleVideoFile(remoteMedia, contentType))
        {
            await TryProbeRemoteMediaInfoAsync(request, remoteMedia, getHdrOutput, token);
        }
        if (Uri.TryCreate(request.Url, UriKind.Absolute, out var mediaUri) && mediaUri.Scheme is "https" or "http")
        {
            request.HasFixedVideoTrack |= !request.UsesProviderVideoHeights && IsSingleVideoFile(mediaUri, contentType);
            ProxyTracks(request, mediaUri);
            // Use Windows' HTTPS transport for live feeds as well as providers that require it.
            var liveHttps = request.Kind == PlaybackKind.Live && mediaUri.Scheme == "https" && !mediaUri.IsLoopback;
            var isHls = HlsManifest.IsPlaylist(request.Url, contentType);
            // A closed playlist already served by this proxy owns its own resources,
            // cancellation scope and seek timeline. Re-wrapping it would let
            // lookahead and thumbnails compete with the decoder for a second cursor.
            if (isHls && !forDownload && request.Kind == PlaybackKind.Vod && closedHls != null &&
                mediaUri.IsLoopback && services.Cloud.OwnsMediaAddress(mediaUri))
            {
                AttachProxiedHlsTimeline(request);
                request.Headers.Clear();
                return request;
            }
            var cleanHls = isHls && !forDownload && !string.Equals(
                await services.Database.GetSettingAsync(HlsPlaylistCleaner.SettingKey, token), "false", StringComparison.OrdinalIgnoreCase);
            if (closedHls != null && !unwrapPngHlsSegments && !PreserveHlsTimeline(request, forDownload))
                AdjustHlsResume(request, mediaUri, closedHls, cleanHls);
            var needsAudioType = AudioMedia.IsAudioType(contentType) && !AudioMedia.IsAudio(request.Url);
            var prefetchVideo = !forDownload && request.Kind == PlaybackKind.Vod && !request.IsMusic && !request.IsDiscImage &&
                !mediaUri.IsLoopback && !isHls && !DashManifest.IsPlaylist(request.Url, contentType) &&
                IsSingleVideoFile(mediaUri, contentType) && SourceHttpClient.IsPublicHttpAddress(mediaUri) &&
                await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.SmartPrefetchKey, token);
            if (useHttpProxy || prefetchVideo || liveHttps || MediaRequestHeaders.RequiresProxy(request.Headers) ||
                cleanHls || needsAudioType || isHls && !HlsManifest.IsPlaylist(request.Url, null))
            {
                request.Url = services.Cloud.ProxyMedia(new CloudPlayResult(request.Url, new Dictionary<string, string>(request.Headers), contentType)
                {
                    UnwrapPngHlsSegments = unwrapPngHlsSegments,
                    UseBoundedRanges = prefetchVideo || AudioMedia.IsAudioType(contentType) && request.Kind == PlaybackKind.Vod
                }, closedHls, isLive: request.Kind == PlaybackKind.Live && request.LiveReplayFrom is null,
                    preserveTimeline: PreserveHlsTimeline(request, forDownload));
                if (probePrefetchedAudio && closedHls != null)
                {
                    try
                    {
                        await ProbePrefetchedAudioAsync(request, mediaUri, closedHls, probePrefetchedColor, getHdrOutput, token);
                        token.ThrowIfCancellationRequested();
                    }
                    catch
                    {
                        services.Cloud.ReleaseMedia(request.Url);
                        throw;
                    }
                }
                request.Headers.Clear();
                if (isHls && request.Kind == PlaybackKind.Vod && !forDownload)
                    AttachProxiedHlsTimeline(request);
            }
            else if (isHls && request.Kind == PlaybackKind.Vod && !forDownload && closedHls is not null &&
                HlsVodTimeline.Read(closedHls) is { } timeline)
                request.HlsVodTimelineProvider = () => timeline;
        }
        return request;
    }

    // A one-rendition VOD is sometimes reissued with the intermissions at different
    // positions on each read. Resolve its media playlist once so the proxy, history
    // and thumbnail worker all see exactly the same edit.
    private async Task<bool> TryBindModuPlaylistAsync(PlaybackRequest request, Uri masterUri, string master,
        HlsSelection selection, bool probeColor, Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        if (selection.SingleVideoVariantUri is not { Length: > 0 } path || selection.AudioOnly ||
            !ModuAnimeProvider.IsPlaylist(masterUri) || !Uri.TryCreate(masterUri, path, out var variant) ||
            !ModuAnimeProvider.IsPlaylist(variant) || master.Contains("#EXT-X-MEDIA:", StringComparison.Ordinal) ||
            master.Contains("#EXT-X-SESSION-KEY", StringComparison.Ordinal) ||
            master.Contains("#EXT-X-CONTENT-STEERING:", StringComparison.Ordinal) ||
            master.Contains("#EXT-X-DEFINE:", StringComparison.Ordinal)) return false;

        var original = new Uri(request.Url);
        HttpPayload payload;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            payload = await TransportFor(request).GetBytesAsync(variant.AbsoluteUri,
                MediaRequestHeaders.ForTarget(request.Headers, original, variant), maxBytes: 1024 * 1024,
                cancellationToken: deadline.Token, scopeRedirectHeaders: true);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException)
        {
            Diagnostics.Log($"保留 HLS 主清单: {ex.GetType().Name}");
            return false;
        }
        var body = Encoding.UTF8.GetString(payload.Content);
        if (!ModuAnimeProvider.IsPlaylist(payload.FinalUri) || !HlsPlaylistCleaner.IsClosedVod(body) ||
            HlsPlaylistCleaner.HasSeparateRenditions(body)) return false;

        var clean = !string.Equals(await services.Database.GetSettingAsync(HlsPlaylistCleaner.SettingKey, token),
            "false", StringComparison.OrdinalIgnoreCase);
        AdjustHlsResume(request, payload.FinalUri, body, clean);
        if (probeColor) await TryProbeHlsMediaInfoAsync(request, body, payload.FinalUri, getHdrOutput, token);
        token.ThrowIfCancellationRequested();
        var headers = MediaRequestHeaders.ForTarget(request.Headers, original, payload.FinalUri);
        request.Url = services.Cloud.ProxyMedia(new CloudPlayResult(payload.FinalUri.AbsoluteUri,
            new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase), "application/vnd.apple.mpegurl"), body);
        request.Headers.Clear();
        request.HasFixedVideoTrack = true;
        AttachProxiedHlsTimeline(request);
        return true;
    }

    internal static void AdjustHlsResume(PlaybackRequest request, Uri origin, string playlist, bool clean)
    {
        if (request.PreserveRequestedPosition || request.StartPositionMs < 0 || request.KnownDurationMs <= 0 ||
            HlsRepeatFilter.Inspect(origin, playlist) is not { Verified: true } filter) return;
        (request.StartPositionMs, request.KnownDurationMs) =
            filter.Resume(request.StartPositionMs, request.KnownDurationMs, clean);
    }

    private void AttachProxiedHlsTimeline(PlaybackRequest request)
    {
        var url = request.Url;
        request.HlsVodTimelineProvider = () => services.Cloud.GetHlsVodTimeline(url);
    }

    private static bool PreserveHlsTimeline(PlaybackRequest request, bool forDownload) =>
        forDownload || request.Kind == PlaybackKind.Live || request.AudioTracks.Count > 0 ||
        request.Subtitles.Count > 0 || request.CloudSubtitles.Count > 0;

    private async Task TryProbeRemoteMediaInfoAsync(PlaybackRequest request, Uri mediaUri,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        var info = await ProbeRemoteMediaInfoAsync(TransportFor(request), mediaUri, request.Headers, token);
        if (info.ColorKind == VideoColorKind.Unknown && info.Height <= 0) return;
        Diagnostics.Log($"远程媒体自动探测: color={info.ColorKind}, fullRange={info.FullRange}, size={info.Width}x{info.Height}");
        await ApplyProbedColorAsync(request, info, getHdrOutput, token);
    }

    internal static async Task<MediaColorInfo> ProbeRemoteMediaInfoAsync(SourceHttpClient http, Uri mediaUri,
        IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        // Keep remote startup probes tiny and bounded (64 KB initial head + at most 1 MB tail moov within 800 ms total)
        // so normal 720p/1080p VOD playback never stalls waiting for multi-megabyte pre-probes.
        const int probeBytes = 64 * 1024;
        const int maxMoovBytes = 1024 * 1024;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(800));
        var head = await http.ReadMediaRangeAsync(mediaUri, 0, probeBytes - 1, headers,
            probeBytes, TimeSpan.FromMilliseconds(600), budget.Token);
        if (head is null || head.Content.Length < 12) return default;
        var info = MediaColorProbe.ProbeBytes(head.Content);
        if (info.Height <= 0 && head.TotalLength is > 0 && !budget.IsCancellationRequested &&
            MediaColorProbe.TryFindMp4MoovRange(head.Content, head.TotalLength.Value, maxMoovBytes, out var offset, out var length) &&
            offset + length > head.Content.Length)
        {
            var target = head.FinalUri;
            var rangeHeaders = MediaRequestHeaders.ForTarget(headers, mediaUri, target);
            var moov = await http.ReadMediaRangeAsync(target, offset, offset + length - 1, rangeHeaders,
                maxMoovBytes, TimeSpan.FromMilliseconds(600), budget.Token);
            if (moov is not null && moov.Content.Length == length)
                info = MediaColorProbe.ProbeMp4Metadata(moov.Content);
        }
        return info;
    }

    private async Task ApplyProbedColorAsync(PlaybackRequest request, MediaColorInfo info,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        if (info.Height > 0) request.MainVideoHeight = Math.Max(request.MainVideoHeight, info.Height);
        if (info.FullRange.HasValue) request.FullColorRange = info.FullRange;
        if (info.ColorKind == VideoColorKind.Unknown) return;
        request.ColorKind = info.ColorKind;
        request.MasteringPeakNits = info.MasteringPeakNits;
        if (!VideoColorCompatibility.IsEnhancedColor(info.ColorKind)) return;
        var nativeAdvanced = await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.NativeAdvancedColorKey, token);
        var colorRestoration = await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.ColorRestorationKey, token);
        var nativeHdr = getHdrOutput is not null && nativeAdvanced && await getHdrOutput(token);
        request.NativeHdrOutput = nativeHdr;
        if (info.ColorKind == VideoColorKind.DolbyVisionProfile5)
        {
            request.UseCustomColorRendering = true;
            request.Notice ??= nativeHdr ? VideoColorCompatibility.DolbyNativeNotice : VideoColorCompatibility.DolbyCompatNotice;
        }
        else if (!nativeHdr && colorRestoration)
        {
            request.UseCustomColorRendering = true;
            request.Notice ??= info.ColorKind switch
            {
                VideoColorKind.DolbyVision => VideoColorCompatibility.DolbyCompatNotice,
                VideoColorKind.WideColorSdr => VideoColorCompatibility.WideColorNotice,
                _ => VideoColorCompatibility.ToneMapNotice
            };
        }
        else if (nativeHdr && info.ColorKind == VideoColorKind.DolbyVision)
        {
            request.Notice ??= VideoColorCompatibility.DolbyNativeNotice;
        }
        else if (!nativeHdr && !colorRestoration)
        {
            request.PromptForColorRestoration = true;
        }
    }

    private async Task TryProbeHlsMediaInfoAsync(PlaybackRequest request, string playlistText, Uri playlistUri,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token, bool probeAudio = false, bool probeColor = true)
    {
        try
        {
            var mediaText = playlistText;
            var mediaUri = playlistUri;
            var origin = Uri.TryCreate(request.Url, UriKind.Absolute, out var orig) ? orig : playlistUri;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMilliseconds(probeAudio ? 3000 : 850));

            // If this is a master playlist missing VIDEO-RANGE tags, follow its first variant down to the media playlist.
            if (mediaText.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var variantRef = ExtractFirstHlsUri(mediaText, afterTag: "#EXT-X-STREAM-INF:");
                if (string.IsNullOrWhiteSpace(variantRef) || !Uri.TryCreate(mediaUri, variantRef, out var variantUri) ||
                    variantUri.Scheme is not ("http" or "https")) return;
                var vPayload = await TransportFor(request).GetBytesAsync(variantUri.AbsoluteUri,
                    MediaRequestHeaders.ForTarget(request.Headers, origin, variantUri),
                    maxBytes: 256 * 1024, cancellationToken: budget.Token, scopeRedirectHeaders: true,
                    requestTimeout: TimeSpan.FromMilliseconds(550));
                mediaText = Encoding.UTF8.GetString(vPayload.Content);
                mediaUri = vPayload.FinalUri;
                if (!HlsManifest.IsMediaPlaylist(mediaText)) return;
            }

            // Prefer #EXT-X-MAP (fMP4 init segment with colr/dvcC), otherwise probe first MPEG-TS/M4S segment head (<= 64 KB).
            var sampleRef = ExtractHlsMapUri(mediaText) ?? ExtractFirstHlsUri(mediaText, afterTag: "#EXTINF:");
            if (string.IsNullOrWhiteSpace(sampleRef) || !Uri.TryCreate(mediaUri, sampleRef, out var sampleUri) ||
                sampleUri.Scheme is not ("http" or "https")) return;

            probeAudio &= GiriVodProvider.IsMediaOrigin(sampleUri);
            if (!probeAudio && !probeColor) return;
            const int maxBytes = 64 * 1024;
            var head = await TransportFor(request).ReadMediaRangeAsync(sampleUri, 0, maxBytes - 1,
                MediaRequestHeaders.ForTarget(request.Headers, origin, sampleUri), maxBytes,
                requestTimeout: TimeSpan.FromMilliseconds(probeAudio ? 2800 : 600),
                cancellationToken: budget.Token);
            if (head?.Content is not { Length: >= 16 } headBytes) return;
            token.ThrowIfCancellationRequested();
            await ApplyHlsHeadAsync(request, head.FinalUri, headBytes, probeAudio, probeColor, getHdrOutput, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException or InvalidDataException)
        {
            Diagnostics.Log($"HLS 切片探测跳过: {ex.GetType().Name}");
        }
    }

    private async Task ProbePrefetchedAudioAsync(PlaybackRequest request, Uri original, string playlist, bool probeColor,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var warm = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            warm.CancelAfter(TimeSpan.FromMilliseconds(2200));
            var head = await services.Cloud.ReadHlsStartAsync(request.Url, warm.Token);
            if (head.HasValue)
            {
                await ApplyHlsHeadAsync(request, head.Value.Origin, head.Value.Prefix, true, probeColor, getHdrOutput, token);
                return;
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or HttpRequestException or
            OperationCanceledException or ObjectDisposedException or TimeoutException)
        {
            Diagnostics.Log($"HLS 预读尚未就绪: {ex.GetType().Name}");
        }

        // Some edges wait for an entire large segment before sending the
        // response. Bound the fallback to the same origin and the same budget.
        var reference = ExtractFirstHlsUri(playlist, afterTag: "#EXTINF:");
        if (reference == null || !Uri.TryCreate(original, reference, out var sample) ||
            !GiriVodProvider.IsMediaOrigin(sample) || !MediaRequestHeaders.SameOrigin(original, sample)) return;
        try
        {
            var head = await TransportFor(request).ReadMediaRangeAsync(sample, 0, 65535, request.Headers,
                maxBytes: 65536, requestTimeout: TimeSpan.FromMilliseconds(2600), cancellationToken: budget.Token);
            if (head != null)
                await ApplyHlsHeadAsync(request, head.FinalUri, head.Content, true, probeColor, getHdrOutput, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or
            OperationCanceledException or TimeoutException or InvalidDataException)
        {
            Diagnostics.Log($"HLS 首段范围探测跳过: {ex.GetType().Name}");
        }
    }

    private async Task ApplyHlsHeadAsync(PlaybackRequest request, Uri origin, byte[] headBytes, bool probeAudio,
        bool probeColor, Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        if (probeAudio && GiriVodProvider.IsMediaOrigin(origin) && HlsAudioProbe.Has48KhzSbr(headBytes))
        {
            request.Has48KhzSbr = true;
            Diagnostics.Log("HLS 音轨探测: HE-AAC 24/48 kHz");
        }
        if (!probeColor) return;
        var info = MediaColorProbe.ProbeBytes(headBytes);
        if (info.ColorKind != VideoColorKind.Unknown || info.Height > 0)
        {
            Diagnostics.Log($"HLS 切片自动探测: color={info.ColorKind}, fullRange={info.FullRange}, size={info.Width}x{info.Height}");
            await ApplyProbedColorAsync(request, info, getHdrOutput, token);
        }
    }

    private static string? ExtractHlsMapUri(string playlist)
    {
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)) continue;
            var marker = "URI=\"";
            var start = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            start += marker.Length;
            var end = line.IndexOf('"', start);
            if (end > start) return line[start..end];
        }
        return null;
    }

    private static string? ExtractFirstHlsUri(string playlist, string afterTag)
    {
        var waiting = false;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith(afterTag, StringComparison.OrdinalIgnoreCase)) { waiting = true; continue; }
            if (waiting && !line.StartsWith('#')) return line;
        }
        return null;
    }

    private static PlaybackRequest ResolveMagnet(PlaybackRequest request)
    {
        if (!MagnetPlayback.TryParse(request.Url, out _)) throw new InvalidDataException("磁力链接格式无效。");
        request.Headers.Clear();
        request.HasFixedVideoTrack = true;
        return request;
    }

    internal static bool IsRemoteMediaAddress(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && !uri.IsFile && uri.UserInfo.Length == 0 &&
        uri.Scheme is "http" or "https" or "rtsp" or "rtsps" or "rtmp" or "rtmps" or "mms" or "mmsh" or "udp" or "rtp" or "srt";

    private async Task ResolveParserAsync(PlaybackRequest request, IReadOnlyList<ParseSource> parses, CancellationToken token)
    {
        var original = request.Url;
        var resolved = await services.Resolver.ResolveAsync(original, parses, request.Headers, token).ConfigureAwait(false);
        if (resolved != original && Uri.TryCreate(original, UriKind.Absolute, out var origin) &&
            Uri.TryCreate(resolved, UriKind.Absolute, out var target) && !MediaRequestHeaders.SameOrigin(origin, target))
            request.Headers = new(MediaRequestHeaders.ForTarget(request.Headers, origin, target), StringComparer.OrdinalIgnoreCase);
        request.Url = resolved;
    }

    private async Task<HttpPayload?> ReadPlaylistAsync(PlaybackRequest request, bool automatic, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (automatic)
        {
            var audioProbe = request.SiteKey == "giri" && Uri.TryCreate(request.Url, UriKind.Absolute, out var origin) &&
                GiriVodProvider.IsMediaOrigin(origin);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(audioProbe ? 5500 : 1600));
        }
        try
        {
            return await TransportFor(request).GetBytesAsync(request.Url, request.Headers, maxBytes: 1024 * 1024,
                cancellationToken: deadline.Token, scopeRedirectHeaders: true);
        }
        catch (Exception ex) when (automatic && !token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException)
        {
            Diagnostics.Log($"HLS/DASH 清单自动探测跳过: {ex.GetType().Name}");
            return null;
        }
    }

    private static bool IsSingleVideoFile(Uri uri, string? contentType) =>
        contentType is "video/mp4" or "video/webm" or "video/x-matroska" or "video/quicktime" or "video/x-flv" or "application/x-iso9660-image" ||
        Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m4v" or ".webm" or ".mkv" or ".mov" or ".avi" or ".flv" or ".iso";

    private static bool IsLoopback(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private void EnsureNativeProxy(Uri address)
    {
        if (address.IsLoopback && !services.Cloud.OwnsMediaAddress(address))
            throw new SiteUnavailableException("此媒体地址依赖外部适配器的本机代理。", "external-media-proxy");
    }

    private void ProxyTracks(PlaybackRequest request, Uri mediaUri)
    {
        var linked = request.Item?.FromLinkedDevice == true;
        if (!linked && request.Headers.Count == 0) return;
        Uri ResolveTrack(Uri uri, bool boundedRanges)
        {
            if (uri.Scheme is not ("http" or "https")) return uri;
            if (linked && LinkCatalog.PublicUrl(uri.AbsoluteUri).Length == 0)
                throw new InvalidDataException("联动音轨或字幕未提供公网地址。");
            var headers = MediaRequestHeaders.ForTarget(request.Headers, mediaUri, uri);
            return linked || headers.Count > 0 ? new Uri(services.Cloud.ProxyMedia(new CloudPlayResult(uri.AbsoluteUri, headers) { UseBoundedRanges = boundedRanges })) : uri;
        }
        request.Subtitles = request.Subtitles.Select(u => ResolveTrack(u, false)).ToList();
        request.AudioTracks = request.AudioTracks.Select(u => ResolveTrack(u, true)).ToList();
    }
}
