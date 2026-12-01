using System.Globalization;

namespace TV.Services.Playback;

internal enum VideoColorKind
{
    Unknown,
    Sdr,
    Hdr10,
    Hlg,
    DolbyVision,
    DolbyVisionProfile5,
    WideColorSdr
}

internal static class VideoColorCompatibility
{
    internal const string UseSdrNotice = "当前设备已切换到 SDR 兼容画质。";
    internal const string ToneMapNotice = "已启用智能色彩还原，保留高动态层次与自然色彩。";
    internal const string DolbyNativeNotice = "已启用原生杜比 / HDR 广色域播放。";
    internal const string DolbyCompatNotice = "已启用杜比视界兼容色彩还原播放。";
    internal const string WideColorNotice = "已启用广色域 / 帧彩色彩还原。";
    internal const string NativeToneMapNotice = "当前设备使用兼容色调映射。";
    internal const string UseBaseLayerNotice = "已使用兼容的基础色彩层播放。";
    internal const string DolbyOnlyMessage = "当前设备无法解码此杜比专用线路，请切换其他画质。";

    internal static bool IsDolbyCodec(string codec) =>
        codec.StartsWith("dvh1.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dvhe.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dav1.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dva1.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dvav.", StringComparison.OrdinalIgnoreCase);

    internal static int? GetDolbyProfile(string codecs)
    {
        if (string.IsNullOrWhiteSpace(codecs)) return null;
        foreach (var codec in codecs.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IsDolbyCodec(codec)) continue;
            var parts = codec.Split('.', 3);
            if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var profile))
                return profile;
        }
        return null;
    }

    internal static bool RequiresDolbyDecoder(string codecs) => GetDolbyProfile(codecs) == 5;

    internal static bool IsEnhancedColor(VideoColorKind kind) => kind is
        VideoColorKind.Hdr10 or
        VideoColorKind.Hlg or
        VideoColorKind.DolbyVision or
        VideoColorKind.DolbyVisionProfile5 or
        VideoColorKind.WideColorSdr;

    internal static bool IsTenBitColor(VideoColorKind kind) => kind is
        VideoColorKind.Hdr10 or
        VideoColorKind.Hlg or
        VideoColorKind.DolbyVision or
        VideoColorKind.DolbyVisionProfile5;

    internal static VideoColorKind ClassifyCodec(string codecs, string? videoRange = null)
    {
        if (GetDolbyProfile(codecs) is { } profile)
            return profile == 5 ? VideoColorKind.DolbyVisionProfile5 : VideoColorKind.DolbyVision;
        if (codecs.Split(',', StringSplitOptions.TrimEntries).Any(IsDolbyCodec))
            return VideoColorKind.DolbyVision;
        return (videoRange ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "PQ" => VideoColorKind.Hdr10,
            "HLG" => VideoColorKind.Hlg,
            "SDR" => VideoColorKind.Sdr,
            _ => VideoColorKind.Unknown
        };
    }

    internal static string DescribeColorKind(VideoColorKind kind) => kind switch
    {
        VideoColorKind.Hdr10 => "HDR10 (PQ)",
        VideoColorKind.Hlg => "HLG",
        VideoColorKind.DolbyVision => "杜比视界 (兼容层)",
        VideoColorKind.DolbyVisionProfile5 => "杜比视界 (Profile 5)",
        VideoColorKind.WideColorSdr => "广色域 / 帧彩",
        VideoColorKind.Sdr => "SDR",
        _ => "标准"
    };
}
