using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using TV.Models;

namespace TV.Services.Playback;

internal sealed record DashSelection(IReadOnlyList<QualityOption> Options, string? Manifest, QualityOption? SelectedQuality,
    VideoColorKind ColorKind = VideoColorKind.Unknown, long SelectedBandwidthBps = 0, string? PreviewManifest = null);

internal static class DashManifest
{
    internal const string ContentType = "application/dash+xml";

    internal static bool IsPlaylist(string url, string? contentType) =>
        string.Equals(contentType, ContentType, StringComparison.OrdinalIgnoreCase) ||
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    internal static DashSelection? SelectQualities(string manifest, Uri address, QualityOption quality, long? maxBandwidthBps = null)
    {
        XElement? root;
        try
        {
            using var text = new StringReader(manifest.TrimStart('\uFEFF'));
            using var xml = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            });
            root = XDocument.Load(xml).Root;
        }
        catch (XmlException) { return null; }
        if (root?.Name.LocalName != "MPD" || (string?)root.Attribute("type") == "dynamic") return null;
        var ns = root.Name.Namespace;
        if (root.Descendants(ns + "ContentProtection").Any() || root.DescendantsAndSelf().Attributes().Any(attribute =>
            attribute.Name == XName.Get("href", "http://www.w3.org/1999/xlink"))) return null;
        var periods = root.Elements(ns + "Period").Select(period => period.Elements(ns + "AdaptationSet")
            .SelectMany(set => set.Elements(ns + "Representation").Select(rep => ReadVideo(rep, set)))
            .OfType<Representation>().ToArray()).Where(period => period.Length > 0).ToArray();
        if (periods.Length == 0) return null;

        var shared = periods[0].Select(item => item.Format).ToHashSet();
        foreach (var period in periods.Skip(1)) shared.IntersectWith(period.Select(item => item.Format));
        var options = VideoFormat.ToOptions(shared)
            .Select(option =>
            {
                var bw = periods.SelectMany(p => p).Where(r => r.Format.Matches(option) && r.Bandwidth > 0)
                    .Select(r => r.Bandwidth).DefaultIfEmpty(0).Max();
                return bw > 0 ? option with { BandwidthBps = bw } : option;
            }).ToArray();
        var detectedColor = DetectColorKind(periods.SelectMany(period => period));
        var previewManifest = BuildLightweightPreviewManifest(root, ns, address);
        if (!quality.IsSpecific && !quality.RequestsOriginal && maxBandwidthBps is not > 0)
            return new DashSelection(options, null, null, detectedColor, options.FirstOrDefault()?.BandwidthBps ?? 0, previewManifest);
        var selected = quality.IsSpecific || quality.RequestsOriginal
            ? options.FirstOrDefault(option => new VideoFormat(option.Height, option.FrameRate ?? 0).Matches(quality))
            : options.FirstOrDefault(option => !maxBandwidthBps.HasValue || option.BandwidthBps <= maxBandwidthBps.Value) ?? options.LastOrDefault();
        if (selected is null) return new DashSelection(options, null, null, detectedColor, PreviewManifest: previewManifest);

        var baseUrls = root.Descendants(ns + "BaseURL").ToArray();
        if (baseUrls.Length == 0)
        {
            var baseUri = new Uri(address, ".");
            if (!string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(baseUri.Query))
                baseUri = new UriBuilder(baseUri) { Query = address.Query }.Uri;
            root.AddFirst(new XElement(ns + "BaseURL", baseUri.AbsoluteUri));
        }
        foreach (var baseUrl in baseUrls)
        {
            if (!Uri.TryCreate(address, baseUrl.Value.Trim(), out var origin) || origin.Scheme is not ("http" or "https") ||
                origin.UserInfo.Length > 0) return null;
            baseUrl.Value = origin.AbsoluteUri;
        }
        var chosenList = new List<Representation>();
        foreach (var period in periods)
        {
            var matching = period.Where(item => item.Format.Matches(selected)).ToArray();
            var underCap = maxBandwidthBps is > 0 ? matching.Where(item => item.Bandwidth > 0 && item.Bandwidth <= maxBandwidthBps.Value).ToArray() : [];
            var chosen = (underCap.Length > 0 ? underCap : matching).MaxBy(item => item.Bandwidth)!;
            chosenList.Add(chosen);
            foreach (var other in period.Where(item => item != chosen)) other.Element.Remove();
            foreach (var set in period.Select(item => item.Set).Distinct())
                if (!set.Elements(ns + "Representation").Any()) set.Remove();
        }
        return new DashSelection(options, root.ToString(SaveOptions.DisableFormatting), selected, DetectColorKind(chosenList),
            chosenList.Select(r => r.Bandwidth).DefaultIfEmpty(0).Max(), previewManifest);
    }

    private static string? BuildLightweightPreviewManifest(XElement originalRoot, XNamespace ns, Uri address)
    {
        var clone = new XElement(originalRoot);
        var baseUrls = clone.Descendants(ns + "BaseURL").ToArray();
        if (baseUrls.Length == 0)
        {
            var baseUri = new Uri(address, ".");
            if (!string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(baseUri.Query))
                baseUri = new UriBuilder(baseUri) { Query = address.Query }.Uri;
            clone.AddFirst(new XElement(ns + "BaseURL", baseUri.AbsoluteUri));
        }
        foreach (var baseUrl in baseUrls)
        {
            if (!Uri.TryCreate(address, baseUrl.Value.Trim(), out var origin) || origin.Scheme is not ("http" or "https") ||
                origin.UserInfo.Length > 0) return null;
            baseUrl.Value = origin.AbsoluteUri;
        }

        var keptAnyVideo = false;
        foreach (var period in clone.Elements(ns + "Period").ToArray())
        {
            var sets = period.Elements(ns + "AdaptationSet").ToArray();
            var videos = sets.SelectMany(set => set.Elements(ns + "Representation").Select(rep => ReadVideo(rep, set)))
                .OfType<Representation>().ToArray();
            if (videos.Length == 0) continue;
            // Pick the lightest single MP4 video representation (<=720p, non-DV5 preferred) and strip audio/subtitle tracks
            // so hover previews decode a single tiny track cleanly (LibVLC 3's mkv demuxer fails seeking WebM DASH SegmentBase).
            var mp4Videos = videos.Where(v => v.MimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (mp4Videos.Length == 0) return null;
            var usable = mp4Videos.Where(v => v.ColorKind != VideoColorKind.DolbyVisionProfile5).DefaultIfEmpty(mp4Videos[0]).ToArray();
            var light = usable.Where(v => v.Format.Height is > 0 and <= 720).DefaultIfEmpty().OfType<Representation>().ToArray();
            var chosen = (light.Length > 0 ? light : usable)
                .OrderBy(v => v.Bandwidth > 0 ? v.Bandwidth : long.MaxValue)
                .ThenBy(v => v.Format.Height > 0 ? v.Format.Height : int.MaxValue)
                .First();
            keptAnyVideo = true;
            foreach (var set in sets)
            {
                if (!ReferenceEquals(set, chosen.Set))
                {
                    set.Remove();
                    continue;
                }
                foreach (var rep in set.Elements(ns + "Representation").ToArray())
                    if (!ReferenceEquals(rep, chosen.Element)) rep.Remove();
            }
        }
        return keptAnyVideo ? clone.ToString(SaveOptions.DisableFormatting) : null;
    }

    private static Representation? ReadVideo(XElement element, XElement set)
    {
        string? Attribute(string name) => (string?)element.Attribute(name) ?? (string?)set.Attribute(name);
        var type = Attribute("contentType");
        var mime = Attribute("mimeType");
        _ = int.TryParse(Attribute("height"), NumberStyles.None, CultureInfo.InvariantCulture, out var height);
        var isCmafVideo = string.Equals(mime, "application/mp4", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(type, "video", StringComparison.OrdinalIgnoreCase) || height > 0);
        if (type is not (null or "video") ||
            (mime is not null && !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && !isCmafVideo))
            return null;
        if (type is null && mime is null && height == 0) return null;
        _ = long.TryParse(Attribute("bandwidth"), NumberStyles.None, CultureInfo.InvariantCulture, out var bandwidth);
        return new Representation(element, set, new VideoFormat(height, VideoFormat.ReadFrameRate(Attribute("frameRate"))),
            bandwidth, ReadColorKind(element, set, Attribute("codecs") ?? string.Empty), mime ?? string.Empty);
    }

    private static VideoColorKind ReadColorKind(XElement element, XElement set, string codecs)
    {
        var codecColor = VideoColorCompatibility.ClassifyCodec(codecs);
        if (codecColor != VideoColorKind.Unknown) return codecColor;
        int primaries = 0, transfer = 0;
        var ns = element.Name.Namespace;
        foreach (var container in new[] { element, set })
        {
            foreach (var prop in container.Elements(ns + "EssentialProperty").Concat(container.Elements(ns + "SupplementalProperty")))
            {
                var scheme = (string?)prop.Attribute("schemeIdUri") ?? string.Empty;
                var val = (string?)prop.Attribute("value") ?? string.Empty;
                if (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var num)) continue;
                if (scheme.EndsWith(":TransferCharacteristics", StringComparison.OrdinalIgnoreCase)) transfer = num;
                else if (scheme.EndsWith(":ColourPrimaries", StringComparison.OrdinalIgnoreCase)) primaries = num;
            }
        }
        if (transfer == 16) return VideoColorKind.Hdr10;
        if (transfer == 18) return VideoColorKind.Hlg;
        if (primaries == 9 && transfer is 1 or 6 or 13 or 14 or 15 or 0) return VideoColorKind.WideColorSdr;
        return VideoColorKind.Unknown;
    }

    private static VideoColorKind DetectColorKind(IEnumerable<Representation> reps)
    {
        var kinds = reps.Select(rep => rep.ColorKind).Where(kind => kind != VideoColorKind.Unknown).Distinct().ToArray();
        return kinds.Length == 1 ? kinds[0] : VideoColorKind.Unknown;
    }

    private sealed record Representation(XElement Element, XElement Set, VideoFormat Format, long Bandwidth, VideoColorKind ColorKind, string MimeType);
}
