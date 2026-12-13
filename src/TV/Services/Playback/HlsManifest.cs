using System.Globalization;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Playback;

internal enum HlsVideoRange { Unknown, Sdr, Pq, Hlg, DolbyVision }

internal sealed record HlsSelection(string? Playlist, IReadOnlySet<int> Heights, HlsVideoRange Range, int VariantCount, bool RequiresDolbyVision = false)
{
    public IReadOnlyList<QualityOption> QualityOptions { get; init; } = [];
    public QualityOption? SelectedQuality { get; init; }
    public string? ColorNotice { get; init; }
    public bool EnhancedColorAvailable { get; init; }
    public bool IsDolbyProfile5 { get; init; }
    public long SelectedBandwidthBps { get; init; }
    public IReadOnlyList<long> SameResolutionBitratesBps { get; init; } = [];
    public bool AudioOnly { get; init; }
    public string? PreviewVariantUri { get; init; }
    internal string? SingleVideoVariantUri { get; init; }
    public string? IFramePlaylistUri { get; init; }
}

internal static partial class HlsManifest
{
    private const string VariantTag = "#EXT-X-STREAM-INF:";
    private const string RenditionTag = "#EXT-X-MEDIA:";
    private const string HlsContentType = "application/vnd.apple.mpegurl";
    private static readonly string[] RenditionTypes = ["AUDIO", "VIDEO", "SUBTITLES", "CLOSED-CAPTIONS"];

    public static bool IsPlaylist(string url, string? contentType) =>
        contentType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true ||
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    public static bool IsManifest(string text) =>
        text.TrimStart('\uFEFF').AsSpan().TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal);

    internal static bool IsMediaPlaylist(string text) => IsManifest(text) &&
        !text.Contains(VariantTag, StringComparison.Ordinal) && text.Contains("#EXTINF:", StringComparison.Ordinal);

    public static string? RecognizeResponse(string url, string? mediaType)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        mediaType = AudioMedia.NormalizeType(mediaType);
        var path = uri.AbsolutePath;
        if (path.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
            mediaType is "video/mp2t" or "video/iso.segment" or "audio/iso.segment")
            return null;
        if (mediaType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true) return HlsContentType;
        if (mediaType == "application/dash+xml" || mediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true ||
            mediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            return mediaType;
        if (mediaType is not (null or "" or "application/octet-stream" or "binary/octet-stream")) return null;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".m3u8" => HlsContentType,
            ".mpd" => "application/dash+xml",
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".flv" => "video/x-flv",
            ".mov" => "video/quicktime",
            ".iso" => "application/x-iso9660-image",
            _ => AudioMedia.ContentTypeForPath(url)
        };
    }

    public static string? SelectVariant(string master, int height) =>
        ResolveVariants(master, height, hdrDisplay: null)?.Playlist;

    public static HlsSelection? ResolveVariants(string master, int height, bool? hdrDisplay)
        => SelectQualities(master, new QualityOption(string.Empty, height), hdrDisplay);

    internal static HlsSelection? SelectQualities(string master, QualityOption quality, bool? hdrDisplay, bool colorRestoration = false,
        long? maxBandwidthBps = null, bool expectAudio = false)
    {
        if (!IsManifest(master)) return null;
        var lines = master.TrimStart('\uFEFF').Split('\n').Select(line => line.Trim()).ToArray();
        var variants = new List<Variant>();
        var tags = new List<string>();
        string? iFramePlaylistUri = null;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (!line.StartsWith(VariantTag, StringComparison.Ordinal))
            {
                if (line.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.Ordinal))
                {
                    if (iFramePlaylistUri is null)
                    {
                        var attrs = ParseAttributes(line["#EXT-X-I-FRAME-STREAM-INF:".Length..]);
                        if (attrs.TryGetValue("URI", out var uriVal) && !string.IsNullOrWhiteSpace(uriVal))
                            iFramePlaylistUri = uriVal;
                    }
                }
                else if (line.StartsWith('#'))
                {
                    tags.Add(line);
                }
                continue;
            }
            // Empty lines and ordinary comments are legal between a variant tag and URI.
            // A new HLS tag instead means this variant is malformed; never pair it with another rendition.
            while (++index < lines.Length && (lines[index].Length == 0 ||
                lines[index].StartsWith('#') && !lines[index].StartsWith("#EXT", StringComparison.Ordinal))) { }
            if (index >= lines.Length || lines[index].StartsWith('#')) return null;
            var attributes = ParseAttributes(line[VariantTag.Length..]);
            var resolution = attributes.GetValueOrDefault("RESOLUTION", "").Split('x', 'X');
            var variantHeight = resolution.Length == 2 && int.TryParse(resolution[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
            long.TryParse(attributes.GetValueOrDefault("BANDWIDTH"), NumberStyles.None, CultureInfo.InvariantCulture, out var bandwidth);
            var frameRate = VideoFormat.ReadFrameRate(attributes.GetValueOrDefault("FRAME-RATE"));
            variants.Add(new Variant(line, lines[index], attributes, new VideoFormat(variantHeight, frameRate), bandwidth, GetVideoRange(attributes)));
        }
        if (variants.Count == 0) return null;
        if (variants.All(variant => variant.Format.Height == 0 &&
            (AudioCodec(variant) is not null || expectAudio && !variant.Values.ContainsKey("CODECS"))))
            return SelectAudioQualities(tags, variants, quality);

        var original = variants.ToArray();
        var originalVariantCount = original.Length;
        var heights = variants.Where(item => item.Format.Height > 0).Select(item => item.Format.Height).ToHashSet();
        var options = VideoFormat.ToOptions(variants.Select(item => item.Format))
            .Select(option =>
            {
                var bw = original.Where(item => item.Format.Matches(option) && item.Bandwidth > 0).Select(item => item.Bandwidth).DefaultIfEmpty(0).Max();
                return bw > 0 ? option with { BandwidthBps = bw } : option;
            }).ToArray();
        var candidates = variants.Where(item => item.Format.Matches(quality)).ToArray();
        var requested = original.Where(item => item.Format.Matches(quality)).ToArray();
        string? colorNotice = null;
        if (candidates.Length == 0) return new HlsSelection(null, heights, HlsVideoRange.Unknown, 0) { QualityOptions = options };
        var automatic = !quality.IsSpecific && !quality.RequestsOriginal;

        if (hdrDisplay.HasValue)
        {
            if (!hdrDisplay.Value)
            {
                if (colorRestoration)
                {
                    var hdrBase = candidates.Where(item => item.Range is HlsVideoRange.Pq or HlsVideoRange.Hlg).ToArray();
                    var dolbyCompat = candidates.Where(item => item.Range == HlsVideoRange.DolbyVision && !item.RequiresDolbyVision).ToArray();
                    var dolbyP5 = candidates.Where(item => item.RequiresDolbyVision).ToArray();
                    if (hdrBase.Length > 0)
                    {
                        candidates = hdrBase;
                        colorNotice = VideoColorCompatibility.ToneMapNotice;
                    }
                    else if (dolbyCompat.Length > 0)
                    {
                        candidates = dolbyCompat;
                        colorNotice = VideoColorCompatibility.DolbyCompatNotice;
                    }
                    else if (dolbyP5.Length > 0)
                    {
                        candidates = dolbyP5;
                        colorNotice = VideoColorCompatibility.DolbyCompatNotice;
                    }
                }
                else
                {
                    var baseLayer = candidates.Where(item => item.Range != HlsVideoRange.DolbyVision).ToArray();
                    if (baseLayer.Length > 0) candidates = baseLayer;
                    var sdr = candidates.Where(item => item.Range is HlsVideoRange.Sdr or HlsVideoRange.Unknown).ToArray();
                    if (sdr.Length == 0)
                        sdr = variants.Where(item => item.Range == HlsVideoRange.Sdr).ToArray();
                    if (sdr.Length > 0)
                    {
                        if (requested.Any(item => item.Range is not (HlsVideoRange.Sdr or HlsVideoRange.Unknown)))
                            colorNotice = VideoColorCompatibility.UseSdrNotice;
                        candidates = sdr;
                    }
                    else if (candidates.Any(item => item.Range is HlsVideoRange.Pq or HlsVideoRange.Hlg))
                        colorNotice = VideoColorCompatibility.NativeToneMapNotice;
                    else if (candidates.Any(item => item.RequiresDolbyVision))
                        colorNotice = VideoColorCompatibility.DolbyCompatNotice;
                    else if (requested.Any(item => item.Range == HlsVideoRange.DolbyVision))
                        colorNotice = VideoColorCompatibility.UseBaseLayerNotice;
                }
            }
            else
            {
                // Native HDR display: prefer compatible HDR10/HLG/DV Profile 8 over Profile 5 at the same height,
                // while retaining Profile 5 cleanly whenever it is the only Dolby/HDR variant available.
                var nonProfile5 = candidates.Where(item => !item.RequiresDolbyVision).ToArray();
                if (nonProfile5.Length > 0)
                {
                    var nativeHdrHeights = nonProfile5.Where(item => item.Range is HlsVideoRange.Pq or HlsVideoRange.Hlg or HlsVideoRange.DolbyVision)
                        .Select(item => item.Format.Height).ToHashSet();
                    if (nativeHdrHeights.Count > 0)
                        candidates = nonProfile5;
                }
                if (automatic)
                {
                    var hdrHeights = candidates.Where(item => item.Range is HlsVideoRange.Pq or HlsVideoRange.Hlg or HlsVideoRange.DolbyVision)
                        .Select(item => item.Format.Height).ToHashSet();
                    candidates = candidates.Where(item => item.Format.Height == 0 || !hdrHeights.Contains(item.Format.Height) ||
                        item.Range is HlsVideoRange.Pq or HlsVideoRange.Hlg or HlsVideoRange.DolbyVision).ToArray();
                }
                if (candidates.All(item => item.Range == HlsVideoRange.DolbyVision))
                    colorNotice = VideoColorCompatibility.DolbyNativeNotice;
            }
        }

        // Capture all distinct same-resolution bitrates within the active color-compatible candidate pool
        // so the unified stepless bitrate controller can step down bitrate at the SAME resolution before dropping resolution.
        var activeHeight = candidates.Max(item => item.Format.Height);
        var sameResBitrates = candidates
            .Where(item => item.Format.Height == activeHeight && item.Bandwidth > 0)
            .Select(item => item.Bandwidth)
            .Distinct()
            .OrderDescending()
            .ToArray();

        // Apply stepless bitrate ceiling if requested by the unified adaptive controller.
        var bitrateCapped = false;
        if (maxBandwidthBps is > 0 && candidates.Length > 1)
        {
            var withinBudget = candidates.Where(item => item.Bandwidth > 0 && item.Bandwidth <= maxBandwidthBps.Value).ToArray();
            if (withinBudget.Length > 0)
            {
                var bestUnderCap = withinBudget.OrderByDescending(item => item.Format.Height)
                    .ThenByDescending(item => item.Format.FrameRate)
                    .ThenByDescending(item => item.Bandwidth)
                    .First();
                candidates = [bestUnderCap];
                bitrateCapped = true;
            }
        }

        QualityOption? selected = null;
        if (!automatic)
        {
            var pool = maxBandwidthBps is > 0
                ? candidates.Where(item => item.Bandwidth <= 0 || item.Bandwidth <= maxBandwidthBps.Value).DefaultIfEmpty(candidates[0]).ToArray()
                : candidates;
            var top = pool.OrderByDescending(item => item.Format.Height)
                .ThenByDescending(item => item.Format.FrameRate)
                .ThenByDescending(item => hdrDisplay.HasValue && MatchesDisplay(item.Range, hdrDisplay.Value, colorRestoration))
                .ThenByDescending(item => !item.RequiresDolbyVision)
                .ThenByDescending(item => item.Bandwidth).First();
            candidates = [top];
            selected = options.FirstOrDefault(top.Format.Matches);
        }
        else if (bitrateCapped)
        {
            selected = options.FirstOrDefault(candidates[0].Format.Matches);
        }

        var selectedBandwidth = candidates.Where(item => item.Bandwidth > 0).Select(item => item.Bandwidth).DefaultIfEmpty(0).Max();
        var range = candidates.Select(item => item.Range).Distinct().Take(2).ToArray();
        var isProfile5 = candidates.Length > 0 && candidates.All(item => item.RequiresDolbyVision);
        var variantCount = candidates.Length;
        var preservesRouting = !tags.Any(tag => tag.StartsWith("#EXT-X-CONTENT-STEERING:", StringComparison.Ordinal) ||
            tag.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal));
        var previewVariantUri = SelectLightweightPreviewVariant(original);
        var rewrite = !automatic || bitrateCapped || variantCount < originalVariantCount && (preservesRouting || colorNotice is not null);
        var playlist = rewrite ? WritePlaylist(tags, candidates) : null;
        return new HlsSelection(playlist, heights, range.Length == 1 && (rewrite || variantCount == originalVariantCount)
            ? range[0] : HlsVideoRange.Unknown, rewrite ? variantCount : originalVariantCount)
        {
            QualityOptions = options,
            SelectedQuality = selected,
            ColorNotice = colorNotice,
            EnhancedColorAvailable = original.Any(item => item.Range is HlsVideoRange.Pq or HlsVideoRange.Hlg or HlsVideoRange.DolbyVision),
            IsDolbyProfile5 = isProfile5 && (rewrite || variantCount == originalVariantCount),
            SelectedBandwidthBps = selectedBandwidth,
            SameResolutionBitratesBps = sameResBitrates,
            PreviewVariantUri = previewVariantUri,
            SingleVideoVariantUri = original is [{ RequiresDolbyVision: false } only] ? only.Url : null,
            IFramePlaylistUri = iFramePlaylistUri
        };
    }

    internal static HlsPreviewSegment? FindPreviewSegment(string playlist, Uri baseUri, long targetMs)
    {
        if (!IsClosedVodPlaylist(playlist) ||
            playlist.Contains("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase) ||
            playlist.Contains("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase)) return null;
        // Only handle ordinary whole-segment AES in a rewritten local VOD.
        // Leave other key formats, remote manifests and partial inputs to VLC.
        var encrypted = playlist.Contains("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase);
        if (encrypted && !baseUri.IsLoopback) return null;
        Uri? key = null;
        byte[]? iv = null;
        ulong sequence = 0;
        HlsPreviewSegment? containing = null;
        var startSeconds = 0d;
        var durationSeconds = 0d;
        using var reader = new StringReader(playlist);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (encrypted && line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                if (startSeconds != 0 || !ulong.TryParse(line[22..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence)) return null;
                continue;
            }
            if (encrypted && line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributes(line[11..]);
                key = null;
                iv = null;
                if (attrs.GetValueOrDefault("METHOD") == "NONE") continue;
                if (attrs.GetValueOrDefault("METHOD") != "AES-128" ||
                    attrs.GetValueOrDefault("KEYFORMAT", "identity") != "identity" ||
                    !attrs.TryGetValue("URI", out var resource) || string.IsNullOrWhiteSpace(resource) ||
                    !Uri.TryCreate(baseUri, resource, out key) || !MediaRequestHeaders.SameOrigin(baseUri, key)) return null;
                if (attrs.TryGetValue("IV", out var valueHex))
                {
                    if (valueHex.Length != 34 || !valueHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                        !valueHex.Skip(2).All(Uri.IsHexDigit)) return null;
                    iv = Convert.FromHexString(valueHex.AsSpan(2));
                }
                continue;
            }
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[8..].Split(',', 2)[0];
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out durationSeconds) ||
                    !double.IsFinite(durationSeconds) || durationSeconds <= 0 || durationSeconds > 86_400) return null;
                continue;
            }
            if (line.Length == 0 || line.StartsWith('#') || durationSeconds <= 0) continue;
            if (!Uri.TryCreate(baseUri, line, out var uri) || !MediaRequestHeaders.IsHttpAddress(uri) ||
                Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".m4s" or ".mp4" or ".cmfv" or ".cmfa") return null;
            var startMs = (long)Math.Round(startSeconds * 1000);
            var endMs = (long)Math.Round((startSeconds + durationSeconds) * 1000);
            if (encrypted && !MediaRequestHeaders.SameOrigin(baseUri, uri)) return null;
            if (targetMs >= startMs && targetMs < endMs || startMs >= targetMs)
            {
                if (startMs - targetMs > 2000) return containing;
                var vector = iv;
                if (key is not null && vector is null)
                {
                    vector = new byte[16];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(vector.AsSpan(8), sequence);
                }
                containing = new(uri.AbsoluteUri, startMs, key, vector);
            }
            if (startMs >= targetMs)
                return containing;
            if (sequence == ulong.MaxValue) return null;
            sequence++;
            startSeconds += durationSeconds;
            durationSeconds = 0;
        }
        return containing;
    }

    private static bool IsClosedVodPlaylist(string playlist) =>
        IsMediaPlaylist(playlist) && HlsPlaylistCleaner.IsClosedVod(playlist);

    private static string? SelectLightweightPreviewVariant(Variant[] original)
    {
        if (original.Length <= 1) return null;
        // Prefer the lightest non-DV5 SDR/base-layer video rendition <= 720p so hover thumbnails
        // decode a 360p/480p stream even while main playback renders 4K HDR/DV.
        var usable = original.Where(v => !v.RequiresDolbyVision && !string.IsNullOrWhiteSpace(v.Url)).ToArray();
        if (usable.Length == 0) return null;
        var sdrLight = usable.Where(v => v.Range is HlsVideoRange.Sdr or HlsVideoRange.Unknown && v.Format.Height is > 0 and <= 720).ToArray();
        var pool = sdrLight.Length > 0
            ? sdrLight
            : usable.Where(v => v.Format.Height is > 0 and <= 720).DefaultIfEmpty().OfType<Variant>().ToArray();
        if (pool.Length == 0) pool = usable;
        var lightest = pool
            .OrderBy(v => v.Bandwidth > 0 ? v.Bandwidth : long.MaxValue)
            .ThenBy(v => v.Format.Height > 0 ? v.Format.Height : int.MaxValue)
            .FirstOrDefault();
        return lightest?.Url;
    }

    private static HlsSelection SelectAudioQualities(List<string> tags, List<Variant> variants, QualityOption quality)
    {
        // Prefer the stream's native lossless representation, then the highest advertised bitrate.
        var ranked = variants.Select(variant => (Item: variant, Codec: AudioCodec(variant)))
            .DistinctBy(entry => (entry.Codec, entry.Item.Bandwidth))
            .OrderByDescending(entry => entry.Codec is "FLAC" or "ALAC")
            .ThenByDescending(entry => entry.Item.Bandwidth).Take(24).ToArray();
        var options = ranked.Select((entry, index) =>
        {
            var format = entry.Codec ?? "音轨";
            var bandwidth = entry.Item.Bandwidth;
            var label = bandwidth > 0 ? string.Create(CultureInfo.InvariantCulture, $"{format} · {bandwidth / 1000.0:0.#} kbps") : format;
            return new QualityOption(label, 0)
            {
                ProviderId = AudioVariant.FirstHlsOptionId + index,
                BandwidthBps = bandwidth > 0 ? bandwidth : null
            };
        }).ToArray();
        var index = quality.ProviderId is >= AudioVariant.FirstHlsOptionId and < AudioVariant.FirstHlsOptionId + 24
            ? Array.FindIndex(options, option => option.Name == quality.Name && option.BandwidthBps == quality.BandwidthBps)
            : !quality.IsSpecific ? 0 : -1;
        var requiresRouting = tags.Any(tag => tag.StartsWith("#EXT-X-CONTENT-STEERING:", StringComparison.Ordinal) ||
            tag.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal));
        var chosen = index >= 0 && (!requiresRouting || quality.IsSpecific) ? ranked[index].Item : null;
        return new HlsSelection(chosen is null ? null : WritePlaylist(tags, [chosen]), new HashSet<int>(), HlsVideoRange.Unknown,
            chosen is not null ? 1 : index >= 0 ? variants.Count : 0)
        {
            AudioOnly = true,
            QualityOptions = options,
            SelectedQuality = chosen is not null ? options[index] : null,
            SelectedBandwidthBps = chosen?.Bandwidth ?? 0
        };
    }

    private static string? AudioCodec(Variant variant)
    {
        var codecs = variant.Values.GetValueOrDefault("CODECS", "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (codecs.Length != 1) return null;
        return codecs[0].Split('.', 2)[0].ToLowerInvariant() switch
        {
            "mp4a" => "AAC",
            "ac-3" => "AC-3",
            "ec-3" => "E-AC-3",
            "ac-4" => "AC-4",
            "opus" => "Opus",
            "flac" => "FLAC",
            "alac" => "ALAC",
            "mp3" => "MP3",
            _ => null
        };
    }

    private static bool MatchesDisplay(HlsVideoRange range, bool hdr, bool colorRestoration) => hdr || colorRestoration
        ? range is HlsVideoRange.Pq or HlsVideoRange.Hlg or HlsVideoRange.DolbyVision
        : range is HlsVideoRange.Sdr or HlsVideoRange.Unknown;

    private static string WritePlaylist(List<string> tags, Variant[] variants)
    {
        var groups = variants.SelectMany(item => RenditionTypes.Select(type => (Type: type, Group: item.Values.GetValueOrDefault(type, ""))))
            .Where(item => item.Group.Length > 0).ToHashSet();
        return string.Join('\n', tags.Where(tag => KeepTag(tag, groups)).Concat(variants.SelectMany(item => new[] { item.Tag, item.Url }))) + "\n";
    }

    private static HlsVideoRange GetVideoRange(Dictionary<string, string> attributes)
    {
        // A Dolby Vision entry in SUPPLEMENTAL-CODECS describes optional
        // metadata on a decodable base layer. A primary Dolby codec does not.
        var codecs = attributes.GetValueOrDefault("CODECS", "");
        if (codecs.Split(',', StringSplitOptions.TrimEntries).Any(VideoColorCompatibility.IsDolbyCodec))
            return HlsVideoRange.DolbyVision;

        return attributes.GetValueOrDefault("VIDEO-RANGE", "").ToUpperInvariant() switch
        {
            "SDR" => HlsVideoRange.Sdr,
            "PQ" => HlsVideoRange.Pq,
            "HLG" => HlsVideoRange.Hlg,
            _ => HlsVideoRange.Unknown
        };
    }

    private static bool KeepTag(string tag, HashSet<(string Type, string Group)> groups)
    {
        if (!tag.StartsWith(RenditionTag, StringComparison.Ordinal)) return true;
        var attributes = ParseAttributes(tag[RenditionTag.Length..]);
        return groups.Contains((attributes.GetValueOrDefault("TYPE", ""), attributes.GetValueOrDefault("GROUP-ID", "")));
    }

    internal static Dictionary<string, string> ParseAttributes(string attributes)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in AttributeRegex().Matches(attributes))
            values[match.Groups[1].Value] = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value.TrimEnd();
        return values;
    }

    private sealed record Variant(string Tag, string Url, Dictionary<string, string> Values, VideoFormat Format, long Bandwidth, HlsVideoRange Range)
    {
        public bool RequiresDolbyVision => VideoColorCompatibility.RequiresDolbyDecoder(Values.GetValueOrDefault("CODECS", ""));
    }

    [GeneratedRegex("(?:^|,)\\s*([A-Z0-9-]+)\\s*=\\s*(?:\"([^\"]*)\"|([^,]*))", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeRegex();
}
