using System.Text.Json;
using System.Text.Json.Serialization;

namespace TV.Models;

public sealed partial class VodCategory : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    [JsonPropertyName("type_id"), JsonConverter(typeof(FlexibleStringConverter))] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("type_name")] public string Name { get; set; } = string.Empty;
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty, JsonIgnore] private bool _isSelected;
    public override string ToString() => Name;
}

public sealed class VodItem
{
    // Persist the restricted origin when an episode is saved to history or favorites.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromLinkedDevice { get; set; }
    [JsonIgnore] internal object? LinkedCatalogSession { get; set; }
    [JsonPropertyName("vod_id"), JsonConverter(typeof(FlexibleStringConverter))] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("vod_name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("vod_pic")] public string Picture { get; set; } = string.Empty;
    [JsonPropertyName("vod_pic_slide"), JsonConverter(typeof(FlexibleStringConverter))]
    public string WidePicture { get; set; } = string.Empty;
    [JsonPropertyName("vod_remarks")] public string Remarks { get; set; } = string.Empty;
    [JsonPropertyName("vod_year")] public string Year { get; set; } = string.Empty;
    [JsonPropertyName("vod_area")] public string Area { get; set; } = string.Empty;
    [JsonPropertyName("vod_score"), JsonConverter(typeof(FlexibleStringConverter))] public string SiteRating { get; set; } = string.Empty;
    [JsonPropertyName("vod_director")] public string Director { get; set; } = string.Empty;
    [JsonPropertyName("vod_actor")] public string Actor { get; set; } = string.Empty;
    [JsonPropertyName("vod_content")] public string Content { get; set; } = string.Empty;
    [JsonPropertyName("vod_blurb")] public string Blurb { get; set; } = string.Empty;
    [JsonPropertyName("type_id"), JsonConverter(typeof(FlexibleStringConverter))] public string TypeId { get; set; } = string.Empty;
    [JsonPropertyName("type_name")] public string TypeName { get; set; } = string.Empty;
    [JsonPropertyName("vod_play_from")] public string PlayFrom { get; set; } = string.Empty;
    [JsonPropertyName("vod_play_url")] public string PlayUrl { get; set; } = string.Empty;
    [JsonPropertyName("vod_lyrics")] public string? Lyrics { get; set; }

    public string SiteKey { get; set; } = string.Empty;
    public string SiteName { get; set; } = string.Empty;
    // Only a verified linked record supplies this provenance; never infer it from the active repository.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkedSiteDigest { get; set; }
    [JsonIgnore] public string? DoubanId { get; set; }
    [JsonIgnore] public string? DoubanPicture { get; set; }
    private string? _enrichedRating;
    [JsonIgnore] public string? Rating
    {
        get => string.IsNullOrWhiteSpace(SiteRating) ? _enrichedRating : SiteRating;
        set => _enrichedRating = value;
    }
    [JsonIgnore] public string? CloudProvider { get; set; }
    [JsonIgnore] public List<SourceShareEntry> SourceShares { get; private set; } = [];
    [JsonIgnore] public bool HasSourceShares => SourceShares.Count != 0;
    [JsonIgnore] public string BestPicture => string.IsNullOrWhiteSpace(Picture) ? DoubanPicture ?? string.Empty : Picture;
    [JsonIgnore] public string Description => string.IsNullOrWhiteSpace(Content) ? Blurb : Content;

    public VodItem Copy()
    {
        var copy = (VodItem)MemberwiseClone();
        copy.SourceShares = [.. SourceShares];
        return copy;
    }
}

public sealed record SourceShareEntry(string Name, Uri Address, string Status);

public sealed class CmsResponse
{
    [JsonIgnore] internal bool FromLinkedDevice { get; init; }
    private List<VodCategory> _categories = [];
    private List<VodItem> _list = [];
    [JsonPropertyName("class")] public List<VodCategory> Categories { get => _categories; set => _categories = value ?? []; }
    [JsonPropertyName("list")] public List<VodItem> List { get => _list; set => _list = value ?? []; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? HomeCategoryName { get; set; }
    // Set only when home is exactly the first page of a real category.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? HomeCategoryId { get; set; }
    [JsonIgnore] public bool UsesFirstCategory => !string.IsNullOrEmpty(HomeCategoryId) &&
        Categories.Count > 0 && string.Equals(Categories[0].Id, HomeCategoryId, StringComparison.Ordinal);
    [JsonPropertyName("page"), JsonConverter(typeof(FlexibleIntConverter))] public int Page { get; set; }
    [JsonPropertyName("pagecount"), JsonConverter(typeof(FlexibleIntConverter))] public int PageCount { get; set; }
    [JsonPropertyName("total"), JsonConverter(typeof(FlexibleIntConverter))] public int Total { get; set; }
    [JsonPropertyName("limit"), JsonConverter(typeof(FlexibleIntConverter))] public int Limit { get; set; }
    [JsonPropertyName("filters"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Filters { get; set; }
}

public sealed class Episode
{
    public string Name { get; set; } = string.Empty;
    [JsonIgnore] public string DisplayName
    {
        get
        {
            if (Name.Length<=54) return Name;
            var start=char.IsHighSurrogate(Name[23]) ? 23 : 24;
            var end=char.IsLowSurrogate(Name[^22]) ? Name.Length-21 : Name.Length-22;
            var part=EpisodeNames.Part(EpisodeNames.Key(Name));
            var prefix=part is { } p ? (p.Season>1 ? $"S{p.Season} E{p.Number}  " : $"第{p.Number}集  ") : "";
            return prefix+Name[..start]+"…"+Name[end..];
        }
    }
    public string Url { get; set; } = string.Empty;
    public override string ToString() => Name;
}

public sealed class PlaybackLine
{
    public string Name { get; set; } = string.Empty;
    public List<Episode> Episodes { get; set; } = [];
}

public enum PlaybackKind
{
    Vod,
    Live
}

// In-memory only. A search result may contain temporary addresses and must not be serialized into history.
internal sealed record PlaybackSource(SourceSite Site, VodItem Item, int Revision, long SearchedAt, long DetailedAt);

public sealed class PlaybackRequest
{
    public PlaybackKind Kind { get; init; }
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string SiteKey { get; set; } = string.Empty;
    public string VodId { get; set; } = string.Empty;
    public string? Picture { get; set; }
    public long StartPositionMs { get; set; }
    [JsonIgnore] internal long KnownDurationMs { get; set; }
    [JsonIgnore] internal bool PreserveRequestedPosition { get; set; }
    public bool IsMusic { get; set; }
    public string? MusicCover { get; set; }
    public string? MusicLyrics { get; set; }
    public string? MusicTranslatedLyrics { get; set; }
    public string? MusicTitle { get; set; }
    public string? MusicArtist { get; set; }
    public string? MusicAlbum { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public VodItem? Item { get; set; }
    [JsonIgnore] internal IReadOnlyList<PlaybackSource> Sources { get; set; } = [];
    public List<PlaybackLine> Lines { get; set; } = [];
    public int LineIndex { get; set; }
    public int EpisodeIndex { get; set; }
    public LiveChannel? Channel { get; set; }
    [JsonIgnore] internal IReadOnlyList<LiveChannel> LiveLines { get; set; } = [];
    [JsonIgnore] internal DateTimeOffset? LiveReplayFrom { get; set; }
    [JsonIgnore] internal bool IsIncomingCast { get; set; }
    public List<Uri> Subtitles { get; set; } = [];
    [JsonIgnore] internal bool ManualSidecars { get; set; }
    [JsonIgnore] internal bool CaptionOverlay { get; set; }
    public List<Uri> AudioTracks { get; set; } = [];
    [JsonIgnore] public IReadOnlyList<CloudSubtitleTrack> CloudSubtitles { get; set; } = [];
    [JsonIgnore] internal IReadOnlySet<int>? AvailableVideoHeights { get; set; }
    [JsonIgnore] internal IReadOnlyList<QualityOption>? AvailableQualities { get; set; }
    [JsonIgnore] internal QualityOption? ResolvedQuality { get; set; }
    [JsonIgnore] internal long? TargetMaxBandwidthBps { get; set; }
    [JsonIgnore] internal IReadOnlyList<long>? SameResolutionBitratesBps { get; set; }
    [JsonIgnore] internal long CurrentStreamBandwidthBps { get; set; }
    [JsonIgnore] internal string? Notice { get; set; }
    [JsonIgnore] internal TV.Services.Playback.VideoColorKind ColorKind { get; set; }
    [JsonIgnore] internal bool? FullColorRange { get; set; }
    [JsonIgnore] internal double? MasteringPeakNits { get; set; }
    [JsonIgnore] internal bool NativeHdrOutput { get; set; }
    [JsonIgnore] internal bool UseCustomColorRendering { get; set; }
    [JsonIgnore] internal bool PromptForColorRestoration { get; set; }
    [JsonIgnore] internal bool UsesProviderVideoHeights { get; set; }
    [JsonIgnore] internal bool UsesNativeAdaptiveBitrate { get; set; }
    [JsonIgnore] internal Func<TV.Services.Playback.HlsVodTimeline?>? HlsVodTimelineProvider { get; set; }
    [JsonIgnore] internal bool HasFixedVideoTrack { get; set; }
    [JsonIgnore] internal bool SeekOnAudioTrackChange { get; set; }
    [JsonIgnore] internal IReadOnlyList<string> BiliAudioChoices { get; set; } = [];
    [JsonIgnore] internal bool UseAvformatDemuxer { get; set; }
    [JsonIgnore] internal bool ForceSoftwareDecoding { get; set; }
    [JsonIgnore] internal bool IsDiscImage { get; set; }
    [JsonIgnore] internal bool Has48KhzSbr { get; set; }
    [JsonIgnore] internal bool UnwrapPngHlsSegments { get; set; }
    [JsonIgnore] internal string? PreviewUrl { get; set; }
    [JsonIgnore] internal Dictionary<string, string>? PreviewHeaders { get; set; }
    [JsonIgnore] internal int MainVideoHeight { get; set; }
    [JsonIgnore] internal bool MagnetApproved { get; set; }
    [JsonIgnore] internal TV.Services.Playback.MagnetPlayback? Magnet { get; set; }
    public Uri? Danmaku { get; set; }
    public bool RecoverMissingSource { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkedSiteDigest { get; set; }

    public PlaybackRequest Copy() => new()
    {
        Kind = Kind, Title = Title, Subtitle = Subtitle, Url = Url, SiteKey = SiteKey, VodId = VodId,
        Picture = Picture, StartPositionMs = StartPositionMs, Headers = new(Headers, StringComparer.OrdinalIgnoreCase),
        PreserveRequestedPosition = PreserveRequestedPosition, KnownDurationMs = KnownDurationMs,
        IsMusic = IsMusic, MusicCover = MusicCover, MusicLyrics = MusicLyrics,
        MusicTranslatedLyrics = MusicTranslatedLyrics, MusicTitle = MusicTitle, MusicArtist = MusicArtist, MusicAlbum = MusicAlbum,
        Item = Item, Sources = Sources, Lines = Lines, LineIndex = LineIndex, EpisodeIndex = EpisodeIndex, Channel = Channel,
        LiveLines = LiveLines, LiveReplayFrom = LiveReplayFrom, IsIncomingCast = IsIncomingCast,
        ManualSidecars = ManualSidecars, CaptionOverlay = CaptionOverlay,
        Subtitles = [.. Subtitles], AudioTracks = [.. AudioTracks], CloudSubtitles = CloudSubtitles, Danmaku = Danmaku,
        RecoverMissingSource = RecoverMissingSource, LinkedSiteDigest = LinkedSiteDigest,
        AvailableVideoHeights = AvailableVideoHeights, AvailableQualities = AvailableQualities, ResolvedQuality = ResolvedQuality,
        TargetMaxBandwidthBps = TargetMaxBandwidthBps, SameResolutionBitratesBps = SameResolutionBitratesBps,
        CurrentStreamBandwidthBps = CurrentStreamBandwidthBps,
        Notice = Notice, ColorKind = ColorKind, FullColorRange = FullColorRange,
        MasteringPeakNits = MasteringPeakNits, NativeHdrOutput = NativeHdrOutput,
        UseCustomColorRendering = UseCustomColorRendering,
        PromptForColorRestoration = PromptForColorRestoration,
        UsesProviderVideoHeights = UsesProviderVideoHeights, UsesNativeAdaptiveBitrate = UsesNativeAdaptiveBitrate, HasFixedVideoTrack = HasFixedVideoTrack,
        HlsVodTimelineProvider = HlsVodTimelineProvider,
        BiliAudioChoices = BiliAudioChoices,
        SeekOnAudioTrackChange = SeekOnAudioTrackChange, UseAvformatDemuxer = UseAvformatDemuxer, IsDiscImage = IsDiscImage,
        ForceSoftwareDecoding = ForceSoftwareDecoding,
        Has48KhzSbr = Has48KhzSbr,
        UnwrapPngHlsSegments = UnwrapPngHlsSegments,
        PreviewUrl = PreviewUrl,
        PreviewHeaders = PreviewHeaders is null ? null : new(PreviewHeaders, StringComparer.OrdinalIgnoreCase),
        MainVideoHeight = MainVideoHeight,
        MagnetApproved = MagnetApproved,
        Magnet = Magnet
    };
}

public sealed record QualityOption(string Name, int Height)
{
    public int? ProviderId { get; init; }
    [JsonIgnore] internal int? PreferredBiliId { get; init; }
    public int? FrameRate { get; init; }
    public long? BandwidthBps { get; init; }
    public bool IsOriginal { get; init; }
    public bool IsAvailable { get; init; } = true;

    internal bool RequestsOriginal => IsOriginal || Height < 0;
    internal bool IsSpecific => ProviderId.HasValue || Height > 0;
}

public sealed class LiveChannel
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public string Logo { get; set; } = string.Empty;
    public string EpgId { get; set; } = string.Empty;
    public string EpgName { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public string EpgUrl { get; set; } = string.Empty;
    [JsonIgnore] internal TV.Services.Live.LiveArchive? Archive { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DoubanMetadata
{
    public string SubjectId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Picture { get; set; } = string.Empty;
    public string Rating { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}
