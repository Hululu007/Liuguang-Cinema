namespace TV.Services.Playback;

internal enum VideoColorKind { Unknown, Sdr, Hdr10, Hlg, DolbyVision }

internal static class VideoColorCompatibility
{
    internal const string UseSdrNotice = "当前设备已切换到 SDR 兼容画质。";
    internal const string ToneMapNotice = "已启用智能色彩还原与清晰度优化。";
    internal const string NativeToneMapNotice = "当前设备使用兼容色调映射。";
    internal const string UseBaseLayerNotice = "已使用兼容的基础色彩层播放。";
    internal const string DolbyOnlyMessage = "此杜比专用线路将在后续版本提供，请切换普通画质。";

    internal static bool IsDolbyCodec(string codec) =>
        codec.StartsWith("dvh1.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dvhe.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dav1.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dva1.", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("dvav.", StringComparison.OrdinalIgnoreCase);

    internal static bool RequiresDolbyDecoder(string codecs) =>
        codecs.Split(',', StringSplitOptions.TrimEntries).Any(codec =>
            IsDolbyCodec(codec) && codec.Split('.', 3) is [_, "05", _]);
}
