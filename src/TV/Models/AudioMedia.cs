namespace TV.Models;

internal static class AudioMedia
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mpeg", [".mp2"] = "audio/mpeg", [".flac"] = "audio/flac",
        [".wav"] = "audio/wav", [".m4a"] = "audio/mp4", [".m4b"] = "audio/mp4", [".aac"] = "audio/aac",
        [".ogg"] = "audio/ogg", [".oga"] = "audio/ogg", [".opus"] = "audio/ogg", [".wma"] = "audio/x-ms-wma",
        [".aiff"] = "audio/aiff", [".aif"] = "audio/aiff", [".aifc"] = "audio/aiff",
        [".ape"] = "audio/x-ape", [".alac"] = "audio/alac", [".wavpack"] = "audio/wavpack", [".wv"] = "audio/wavpack",
        [".dsf"] = "audio/dsf", [".dff"] = "audio/dff", [".mka"] = "audio/x-matroska", [".caf"] = "audio/x-caf",
        [".ac3"] = "audio/ac3", [".eac3"] = "audio/eac3", [".dts"] = "audio/vnd.dts", [".tta"] = "audio/x-tta"
    };

    internal static IReadOnlySet<string> Extensions { get; } = ContentTypes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string? ContentTypeForPath(string pathOrUrl)
    {
        var path = Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri)
            ? uri.IsFile ? uri.LocalPath : uri.AbsolutePath : pathOrUrl;
        return ContentTypes.GetValueOrDefault(Path.GetExtension(path));
    }

    internal static bool IsAudio(string pathOrUrl) => ContentTypeForPath(pathOrUrl) is not null;

    internal static bool IsAudioType(string? contentType) =>
        contentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true &&
        !contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) &&
        !contentType.Equals("audio/iso.segment", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLosslessType(string? type) => type?.ToLowerInvariant() is
        "audio/flac" or "audio/x-flac" or "audio/alac" or "audio/wav" or "audio/x-wav" or "audio/aiff" or "audio/x-aiff" or
        "audio/x-ape" or "audio/wavpack" or "audio/dsf" or "audio/dff" or "audio/x-tta";

    internal static string? NormalizeType(string? type) => type?.ToLowerInvariant() switch
    {
        "application/flac" or "application/x-flac" => "audio/flac",
        "application/vnd.wave" => "audio/wav",
        "application/x-ape" => "audio/x-ape",
        var other => other
    };

    internal static string? ProbeSignature(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length >= 10 && prefix.StartsWith("ID3"u8) &&
            (prefix[6] | prefix[7] | prefix[8] | prefix[9]) < 128)
        {
            var offset = 10 + (prefix[6] << 21 | prefix[7] << 14 | prefix[8] << 7 | prefix[9]);
            if (prefix[3] == 4 && (prefix[5] & 0x10) != 0) offset += 10;
            if (offset > prefix.Length) return null;
            prefix = prefix[offset..];
        }
        if (prefix.StartsWith("fLaC"u8)) return "audio/flac";
        if (prefix.StartsWith("MAC "u8)) return "audio/x-ape";
        if (prefix.StartsWith("wvpk"u8)) return "audio/wavpack";
        if (prefix.StartsWith("TTA1"u8)) return "audio/x-tta";
        if (prefix.StartsWith("DSD "u8)) return "audio/dsf";
        if (prefix.StartsWith("caff"u8)) return "audio/x-caf";
        if (prefix.Length >= 12)
        {
            var kind = prefix.Slice(8, 4);
            if ((prefix.StartsWith("RIFF"u8) || prefix.StartsWith("RF64"u8)) && kind.SequenceEqual("WAVE"u8))
                return "audio/wav";
            if (prefix.StartsWith("FORM"u8) && (kind.SequenceEqual("AIFF"u8) || kind.SequenceEqual("AIFC"u8)))
                return "audio/aiff";
            if (prefix.StartsWith("FRM8"u8) && kind.SequenceEqual("DSD "u8)) return "audio/dff";
            if (prefix.Slice(4, 4).SequenceEqual("ftyp"u8) && (kind.SequenceEqual("M4A "u8) || kind.SequenceEqual("M4B "u8)))
                return "audio/mp4";
        }
        if (prefix.Length >= 28 && prefix.StartsWith("OggS"u8) && prefix.Length >= 28 + prefix[26])
        {
            var packet = prefix[(27 + prefix[26])..];
            if (packet.StartsWith("OpusHead"u8) || packet.StartsWith("\u0001vorbis"u8) || packet.StartsWith("Speex   "u8) ||
                packet.StartsWith("\u007fFLAC"u8))
                return "audio/ogg";
        }
        var aacLength = AdtsFrameLength(prefix);
        if (aacLength > 0 && aacLength < prefix.Length && AdtsFrameLength(prefix[aacLength..]) > 0)
            return "audio/aac";
        var mpegLength = Mp3FrameLength(prefix);
        if (mpegLength > 0 && mpegLength < prefix.Length && Mp3FrameLength(prefix[mpegLength..]) > 0 &&
            (prefix[1] & 0x1e) == (prefix[mpegLength + 1] & 0x1e))
            return "audio/mpeg";
        return null;
    }

    private static int AdtsFrameLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7 || data[0] != 0xff || (data[1] & 0xf6) != 0xf0 || (data[2] >> 2 & 0xf) > 12)
            return 0;
        var length = (data[3] & 3) << 11 | data[4] << 3 | data[5] >> 5;
        return length >= ((data[1] & 1) == 1 ? 7 : 9) ? length : 0;
    }

    private static int Mp3FrameLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xff || (data[1] & 0xe6) != 0xe2) return 0;
        var version = data[1] >> 3 & 3;
        var bitrate = data[2] >> 4;
        var rateIndex = data[2] >> 2 & 3;
        if (version == 1 || bitrate is 0 or 15 || rateIndex == 3) return 0;
        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        ReadOnlySpan<ushort> mpeg1Kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<byte> mpeg2Kbps = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        var rate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        var kbps = version == 3 ? mpeg1Kbps[bitrate] : mpeg2Kbps[bitrate];
        return (version == 3 ? 144000 : 72000) * kbps / rate + (data[2] >> 1 & 1);
    }
}
