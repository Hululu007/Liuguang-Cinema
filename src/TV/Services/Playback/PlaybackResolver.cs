using System.Text;
using TV.Models;
using TV.Services.Http;
using TV.Services.Cloud;
using TV.Services.Library;
using TV.Services.Spider;
using TV.Services.Vod;
using TV.Services.Vod.Native;

namespace TV.Services.Playback;

public sealed class PlaybackResolver(AppServices services)
{
    public Task<PlaybackRequest> ResolveAsync(PlaybackRequest source, QualityOption quality, CancellationToken token) =>
        ResolveAsync(source, quality, getHdrOutput: null, token);

    internal Task<PlaybackRequest> ResolveForDownloadAsync(PlaybackRequest source, CancellationToken token) =>
        ResolveAsync(source, new QualityOption("原画", -1), getHdrOutput: null, token, forDownload: true);

    internal async Task<PlaybackRequest> ResolveAsync(PlaybackRequest source, QualityOption quality,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token, bool forDownload = false)
    {
        var request = source.Copy();
        var episodeName = request.Lines.ElementAtOrDefault(request.LineIndex)?.Episodes.ElementAtOrDefault(request.EpisodeIndex)?.Name ?? "";
        request.IsMusic |= AudioMedia.IsAudio(request.Url) || AudioMedia.IsAudio(episodeName);
        request.IsDiscImage |= IsoMediaReader.IsIsoPath(request.Url) || IsoMediaReader.IsIsoPath(episodeName) || IsoMediaReader.IsIsoPath(request.Title);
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
                await ApplyProbedColorAsync(request, MediaColorProbe.ProbeFile(input.LocalPath), getHdrOutput, token);
            return request;
        }
        if (request.IsIncomingCast && input?.Scheme is "http" or "https") return request;
        var config = services.Config.Current;
        var site = services.Config.FindSite(request.SiteKey);
        var parses = services.Config.FindParsesForSite(request.SiteKey);
        var flag = request.Lines.ElementAtOrDefault(request.LineIndex)?.Name ?? string.Empty;
        string? contentType = null;
        string? closedHls = null;
        var useHttpProxy = false;
        var unwrapPngHlsSegments = false;
        var usesDeclaredAudioVariant = false;
        if (CloudShareLink.TryParse(request.Url, out _))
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
            // The default MP4 and adaptive demuxers can fault when stopping a retimed seek on Quark/UC media.
            request.UseAvformatDemuxer = input?.Host is "quark" or "uc" &&
                (cloud.ContentType == "video/mp4" || HlsManifest.IsPlaylist(cloud.Url, cloud.ContentType));
            if (input?.Host == "ali") request.AvailableVideoHeights = new HashSet<int>();
            request.Headers.Clear();
            return request;
        }

        if (site?.Type is 3 or 4)
        {
            var isBilibili = BilibiliVodProvider.Supports(site);
            var nativeAdvanced = isBilibili && await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.NativeAdvancedColorKey, token);
            var colorRestoration = isBilibili && await PlaybackFeatures.IsEnabledAsync(services.Database, PlaybackFeatures.ColorRestorationKey, token);
            bool? nativeHdr = getHdrOutput is not null && nativeAdvanced && !forDownload && !request.IsMusic && isBilibili
                ? await getHdrOutput(token) : null;
            var result = await services.Vod.ResolvePlayAsync(site, flag, request.Url, quality, request.Item?.CloudProvider, forDownload, nativeHdr, colorRestoration, token);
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
            request.MusicLyrics = result.MusicLyrics ?? request.MusicLyrics;
            request.MusicCover = result.MusicCover ?? request.MusicCover;
            request.MusicTranslatedLyrics = result.MusicTranslatedLyrics ?? request.MusicTranslatedLyrics;
            request.MusicTitle = result.MusicTitle ?? request.MusicTitle;
            request.MusicArtist = result.MusicArtist ?? request.MusicArtist;
            request.MusicAlbum = result.MusicAlbum ?? request.MusicAlbum;
            request.IsMusic |= result.BrowserAudioPlayback || result.AudioVariants.Count > 0 ||
                AudioMedia.IsAudioType(contentType) || AudioMedia.IsAudio(request.Url);
            useHttpProxy = result.UseHttpProxy;
            unwrapPngHlsSegments = result.UnwrapPngHlsSegments;
            request.UnwrapPngHlsSegments = unwrapPngHlsSegments;
            request.SeekOnAudioTrackChange = result.SeekOnAudioTrackChange;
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
                contentType = await services.Http.ProbeMediaTypeAsync(candidate, request.Headers, token);
                directMedia = contentType is not null;
                request.IsMusic |= AudioMedia.IsAudioType(contentType);
            }
            if (variant is null && (result.Parse == 1 || result.Jx == 1) && !directMedia)
            {
                var userAgent = result.BrowserFailureMessage is null ? request.Headers.GetValueOrDefault("User-Agent") : null;
                var sniffed = result.Jx == 1 ? null : await services.Sniffer.SniffAsync(request.Url, userAgent,
                    result.BrowserMediaFilter, result.BrowserAudioPlayback || request.IsMusic, token);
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
                                await services.Http.ProbeMediaTypeAsync(resolved, request.Headers, token));
                        if (contentType is null)
                            throw new InvalidDataException((result.Jx == 1 ? null : services.Sniffer.RuntimeIssue) ?? "没有解析到可播放的媒体，请切换线路。");
                    }
                    request.Headers.TryAdd("Referer", result.Url);
                }
            }
        }
        else if (request.Kind == PlaybackKind.Vod && parses.Count > 0)
        {
            await ResolveParserAsync(request, parses, token);
        }
        if (MagnetPlayback.IsMagnet(request.Url)) return ResolveMagnet(request);
        if (!IsRemoteMediaAddress(request.Url))
            throw new InvalidDataException("站点未提供支持的播放地址。");

        if (!request.UsesProviderVideoHeights)
        {
            if (request.Kind == PlaybackKind.Vod && contentType is null or "" or "application/octet-stream" or "binary/octet-stream" &&
                !PlayUrlResolver.IsDirectMediaUrl(request.Url) &&
                Uri.TryCreate(request.Url, UriKind.Absolute, out var probe) && probe.Scheme is "http" or "https")
                contentType = await services.Http.ProbeMediaTypeAsync(probe, request.Headers, token);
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
                        if (selection.Heights.Count > 0) request.AvailableVideoHeights = selection.Heights;
                        if (selection.QualityOptions.Count > 0 && (!request.IsMusic || selection.AudioOnly && !usesDeclaredAudioVariant))
                            request.AvailableQualities = selection.QualityOptions;
                        request.ResolvedQuality ??= selection.SelectedQuality;
                        request.CurrentStreamBandwidthBps = selection.SelectedBandwidthBps;
                        request.SameResolutionBitratesBps = selection.SameResolutionBitratesBps;
                        request.UsesNativeAdaptiveBitrate = !selection.AudioOnly && variantQuality.Height == 0 && !variantQuality.RequestsOriginal &&
                            request.TargetMaxBandwidthBps is not > 0 && selection.VariantCount > 1;
                        if (variantQuality.IsSpecific && selection.VariantCount == 0)
                            throw new NotSupportedException($"该线路未提供 {quality.Name}。");
                        if (hdrOutput.HasValue)
                            Diagnostics.Log($"HLS selected: {quality.Name}, {selection.Range}, {selection.VariantCount} variants, HDR output={hdrOutput.Value}");
                        if (!forDownload && !request.IsMusic && request.Kind == PlaybackKind.Vod &&
                            request.ColorKind == VideoColorKind.Unknown && (colorRestoration || nativeAdvanced))
                        {
                            await TryProbeUnlabeledHlsColorAsync(request, selection.Playlist ?? master, payload.FinalUri, getHdrOutput, token);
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
                        if (!forDownload && !request.IsMusic && request.ColorKind == VideoColorKind.Unknown && (colorRestoration || nativeAdvanced))
                        {
                            await TryProbeUnlabeledHlsColorAsync(request, master, payload.FinalUri, getHdrOutput, token);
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
                    if (selection.Manifest is { } selected)
                    {
                        var origin = new Uri(request.Url);
                        var headers = MediaRequestHeaders.ForTarget(request.Headers, origin, payload.FinalUri);
                        ProxyTracks(request, origin);
                        request.Url = services.Cloud.ProxyMedia(new CloudPlayResult(payload.FinalUri.AbsoluteUri, headers,
                            DashManifest.ContentType), selected);
                        request.Headers.Clear();
                        foreach (var (name, value) in headers) request.Headers[name] = value;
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
        if (Uri.TryCreate(request.Url, UriKind.Absolute, out var mediaUri) && mediaUri.Scheme is "https" or "http")
        {
            request.HasFixedVideoTrack |= !request.UsesProviderVideoHeights && IsSingleVideoFile(mediaUri, contentType);
            ProxyTracks(request, mediaUri);
            // Use Windows' HTTPS transport for live feeds as well as providers that require it.
            var liveHttps = request.Kind == PlaybackKind.Live && mediaUri.Scheme == "https" && !mediaUri.IsLoopback;
            var isHls = HlsManifest.IsPlaylist(request.Url, contentType);
            var cleanHls = isHls && !forDownload && !string.Equals(
                await services.Database.GetSettingAsync(HlsPlaylistCleaner.SettingKey, token), "false", StringComparison.OrdinalIgnoreCase);
            var needsAudioType = AudioMedia.IsAudioType(contentType) && !AudioMedia.IsAudio(request.Url);
            if (useHttpProxy || liveHttps || MediaRequestHeaders.RequiresProxy(request.Headers) ||
                cleanHls || needsAudioType || isHls && !HlsManifest.IsPlaylist(request.Url, null))
            {
                request.Url = services.Cloud.ProxyMedia(new CloudPlayResult(request.Url, new Dictionary<string, string>(request.Headers), contentType)
                {
                    UnwrapPngHlsSegments = unwrapPngHlsSegments,
                    UseBoundedRanges = AudioMedia.IsAudioType(contentType) && request.Kind == PlaybackKind.Vod
                }, closedHls, isLive: request.Kind == PlaybackKind.Live && request.LiveReplayFrom is null,
                    preserveTimeline: PreserveHlsTimeline(request, forDownload));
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

    private void AttachProxiedHlsTimeline(PlaybackRequest request)
    {
        var url = request.Url;
        request.HlsVodTimelineProvider = () => services.Cloud.GetHlsVodTimeline(url);
    }

    private static bool PreserveHlsTimeline(PlaybackRequest request, bool forDownload) =>
        forDownload || request.Kind == PlaybackKind.Live || request.AudioTracks.Count > 0 ||
        request.Subtitles.Count > 0 || request.CloudSubtitles.Count > 0;

    private async Task ApplyProbedColorAsync(PlaybackRequest request, MediaColorInfo info,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        if (info.ColorKind == VideoColorKind.Unknown) return;
        request.ColorKind = info.ColorKind;
        request.FullColorRange = info.FullRange;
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

    private async Task TryProbeUnlabeledHlsColorAsync(PlaybackRequest request, string playlistText, Uri playlistUri,
        Func<CancellationToken, Task<bool>>? getHdrOutput, CancellationToken token)
    {
        try
        {
            var mediaText = playlistText;
            var mediaUri = playlistUri;
            var origin = Uri.TryCreate(request.Url, UriKind.Absolute, out var orig) ? orig : playlistUri;

            // If this is a master playlist missing VIDEO-RANGE tags, follow its first variant down to the media playlist.
            if (mediaText.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var variantRef = ExtractFirstHlsUri(mediaText, afterTag: "#EXT-X-STREAM-INF:");
                if (string.IsNullOrWhiteSpace(variantRef) || !Uri.TryCreate(mediaUri, variantRef, out var variantUri) ||
                    variantUri.Scheme is not ("http" or "https")) return;
                using var vCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                vCts.CancelAfter(TimeSpan.FromMilliseconds(1000));
                var vPayload = await services.Http.GetBytesAsync(variantUri.AbsoluteUri,
                    MediaRequestHeaders.ForTarget(request.Headers, origin, variantUri),
                    maxBytes: 512 * 1024, cancellationToken: vCts.Token, scopeRedirectHeaders: true);
                mediaText = Encoding.UTF8.GetString(vPayload.Content);
                mediaUri = vPayload.FinalUri;
                if (!HlsManifest.IsMediaPlaylist(mediaText)) return;
            }

            // Prefer #EXT-X-MAP (fMP4 init segment with colr/dvcC), otherwise probe first MPEG-TS/M4S segment head (<= 128 KB).
            var sampleRef = ExtractHlsMapUri(mediaText) ?? ExtractFirstHlsUri(mediaText, afterTag: "#EXTINF:");
            if (string.IsNullOrWhiteSpace(sampleRef) || !Uri.TryCreate(mediaUri, sampleRef, out var sampleUri) ||
                sampleUri.Scheme is not ("http" or "https")) return;

            var headBytes = await services.Http.ReadHeadBytesAsync(
                sampleUri,
                MediaRequestHeaders.ForTarget(request.Headers, origin, sampleUri),
                maxBytes: 128 * 1024,
                requestTimeout: TimeSpan.FromMilliseconds(1200),
                cancellationToken: token);
            if (headBytes is not { Length: >= 16 }) return;

            var info = MediaColorProbe.ProbeBytes(headBytes);
            if (info.ColorKind != VideoColorKind.Unknown)
            {
                Diagnostics.Log($"HLS 切片自动探测色彩空间: {info.ColorKind}, fullRange={info.FullRange}");
                await ApplyProbedColorAsync(request, info, getHdrOutput, token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException or InvalidDataException)
        {
            Diagnostics.Log($"HLS 切片色彩探测跳过: {ex.GetType().Name}");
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
        if (automatic) deadline.CancelAfter(TimeSpan.FromMilliseconds(1600));
        try
        {
            return await services.Http.GetBytesAsync(request.Url, request.Headers, maxBytes: 1024 * 1024,
                cancellationToken: deadline.Token, scopeRedirectHeaders: true);
        }
        catch (Exception ex) when (automatic && !token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static bool IsSingleVideoFile(Uri uri, string? contentType) =>
        contentType is "video/mp4" or "video/webm" or "video/x-matroska" or "video/quicktime" or "video/x-flv" or "application/x-iso9660-image" ||
        Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m4v" or ".webm" or ".mkv" or ".mov" or ".avi" or ".flv" or ".iso";

    private static bool IsLoopback(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private void ProxyTracks(PlaybackRequest request, Uri mediaUri)
    {
        if (request.Headers.Count == 0) return;
        Uri ResolveTrack(Uri uri, bool boundedRanges)
        {
            if (uri.Scheme is not ("http" or "https")) return uri;
            var headers = MediaRequestHeaders.ForTarget(request.Headers, mediaUri, uri);
            return headers.Count > 0 ? new Uri(services.Cloud.ProxyMedia(new CloudPlayResult(uri.AbsoluteUri, headers) { UseBoundedRanges = boundedRanges })) : uri;
        }
        request.Subtitles = request.Subtitles.Select(u => ResolveTrack(u, false)).ToList();
        request.AudioTracks = request.AudioTracks.Select(u => ResolveTrack(u, true)).ToList();
    }
}
