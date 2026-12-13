using System.Buffers.Binary;
using System.Text;

namespace TV.Services.Playback;

internal readonly record struct MediaColorInfo(
    VideoColorKind ColorKind,
    bool? FullRange = null,
    double? MasteringPeakNits = null,
    int? DolbyProfile = null,
    int? DolbyBlCompat = null,
    int Width = 0,
    int Height = 0);

/// <summary>
/// Lightweight, bounded media probe for MP4/MOV/MKV/WebM and elementary video streams.
/// Reads visible dimensions, Dolby Vision, HDR10/HLG, wide-gamut SDR, signal range,
/// and mastering luminance without a full decoder or external dependencies.
/// </summary>
internal static class MediaColorProbe
{
    private const int MaxProbeBytes = 512 * 1024;
    private const int MaxBoxDepth = 10;

    internal static MediaColorInfo ProbeFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return default;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < 12) return default;
            var headLen = (int)Math.Min(stream.Length, MaxProbeBytes);
            var buffer = new byte[headLen];
            var read = ReadFully(stream, buffer, headLen);
            if (read < 12) return default;
            var info = ProbeBytes(buffer.AsSpan(0, read));
            if (info.ColorKind != VideoColorKind.Unknown || info.DolbyProfile.HasValue) return info;

            // Fast-start MP4 files put moov at head; non-fast-start MP4s put moov at tail.
            if (IsIsoBmff(buffer.AsSpan(0, read)) && stream.Length > MaxProbeBytes)
            {
                var tailInfo = ProbeMp4MoovFromStream(stream);
                if (tailInfo.ColorKind != VideoColorKind.Unknown || tailInfo.DolbyProfile.HasValue) return tailInfo;
            }
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log($"媒体色彩元数据探测跳过: {ex.GetType().Name}");
            return default;
        }
    }

    internal static MediaColorInfo ProbeBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return default;
        if (IsIsoBmff(data)) return ProbeMp4Span(data);
        if (IsEbml(data)) return ProbeMkvSpan(data);
        if (TryDetectMpegTsStride(data, out var stride, out var syncOffset))
            return ProbeMpegTsSpan(data, stride, syncOffset);
        if (HasAnnexBStartCode(data))
            return ProbeAnnexBSpan(data);
        return default;
    }

    private static bool IsIsoBmff(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p';

    private static bool IsEbml(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3;

    private static bool TryDetectMpegTsStride(ReadOnlySpan<byte> data, out int stride, out int syncOffset)
    {
        // Standard MPEG-TS (188-byte packets) or Blu-ray BDAV M2TS (192-byte packets with 4-byte TP_extra_header).
        if (data.Length >= 188 * 3 && data[0] == 0x47 && data[188] == 0x47 && data[376] == 0x47)
        {
            stride = 188;
            syncOffset = 0;
            return true;
        }
        if (data.Length >= 192 * 3 && data[4] == 0x47 && data[196] == 0x47 && data[388] == 0x47)
        {
            stride = 192;
            syncOffset = 4;
            return true;
        }
        stride = 0;
        syncOffset = 0;
        return false;
    }

    private static bool HasAnnexBStartCode(ReadOnlySpan<byte> data)
    {
        var limit = Math.Min(data.Length - 4, 64);
        for (var i = 0; i < limit; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && (data[i + 2] == 1 || (data[i + 2] == 0 && data[i + 3] == 1)))
                return true;
        }
        return false;
    }

    private static MediaColorInfo ProbeMp4MoovFromStream(FileStream stream)
    {
        long offset = 0;
        var header = new byte[16];
        var hops = 0;
        while (offset + 8 <= stream.Length && ++hops <= 64)
        {
            stream.Position = offset;
            if (ReadFully(stream, header, 8) < 8) break;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var type = Encoding.ASCII.GetString(header, 4, 4);
            var headerSize = 8L;
            if (size == 1)
            {
                if (ReadFully(stream, header.AsSpan(8, 8)) < 8) break;
                size = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8, 8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = (ulong)(stream.Length - offset);
            }
            if (size < (ulong)headerSize || size > (ulong)(stream.Length - offset)) break;
            if (type == "moov")
            {
                var readLen = (int)Math.Min((long)size - headerSize, MaxProbeBytes);
                if (readLen <= 0) break;
                var moov = new byte[readLen];
                var actual = ReadFully(stream, moov, readLen);
                return ParseMp4Container(moov.AsSpan(0, actual), 0);
            }
            offset += (long)size;
        }
        return default;
    }

    private static MediaColorInfo ProbeMp4Span(ReadOnlySpan<byte> data) => ParseMp4Container(data, 0);

    internal static MediaColorInfo ProbeMp4Metadata(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data.Slice(4, 4).SequenceEqual("moov"u8) ? ParseMp4Container(data, 0) : default;

    internal static bool TryFindMp4MoovRange(ReadOnlySpan<byte> head, long totalLength, int maxBytes,
        out long offset, out int length)
    {
        offset = 0;
        length = 0;
        if (!IsIsoBmff(head) || totalLength < head.Length || maxBytes < 16) return false;
        while (offset + 8 <= head.Length && offset + 8 <= totalLength)
        {
            var pos = (int)offset;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(pos, 4));
            var headerSize = 8L;
            if (size == 1)
            {
                if (pos + 16 > head.Length) return false;
                size = BinaryPrimitives.ReadUInt64BigEndian(head.Slice(pos + 8, 8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = (ulong)(totalLength - offset);
            }
            if (size < (ulong)headerSize || size > (ulong)(totalLength - offset)) return false;
            if (head.Slice(pos + 4, 4).SequenceEqual("moov"u8))
            {
                if (size > (ulong)maxBytes) return false;
                length = (int)size;
                return true;
            }
            var next = offset + (long)size;
            if (next > head.Length)
            {
                if (totalLength - next < 16 || totalLength - next > maxBytes) return false;
                offset = next;
                length = (int)(totalLength - next);
                return true;
            }
            offset = next;
        }
        return false;
    }

    private static MediaColorInfo ParseMp4Container(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > MaxBoxDepth) return default;
        VideoColorKind color = VideoColorKind.Unknown;
        bool? fullRange = null;
        double? peakNits = null;
        int? dolbyProfile = null;
        int? dolbyBlCompat = null;
        int primaries = 0, transfer = 0;
        var width = 0;
        var height = 0;

        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            var b0 = data[pos + 4];
            var b1 = data[pos + 5];
            var b2 = data[pos + 6];
            var b3 = data[pos + 7];
            var hdr = 8;
            if (size == 1 && pos + 16 <= data.Length)
            {
                size = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                hdr = 16;
            }
            else if (size == 0)
            {
                size = (ulong)(data.Length - pos);
            }
            if (size < (ulong)hdr) break;

            var fourcc = (uint)((b0 << 24) | (b1 << 16) | (b2 << 8) | b3);
            var truncated = size > (ulong)(data.Length - pos);
            var availableEnd = truncated ? data.Length : pos + (int)size;
            var isContainer = fourcc is 0x6D6F6F76 or 0x7472616B or 0x6D646961 or 0x6D696E66 or 0x7374626C or
                0x73747364 or 0x64766831 or 0x64766865 or 0x64617631 or 0x64766131 or 0x64766176 or
                0x68766331 or 0x68657631 or 0x61766331 or 0x61763031 or 0x76703039;
            if (truncated && !isContainer) break;
            if (availableEnd <= pos + hdr) break;

            var body = data.Slice(pos + hdr, availableEnd - (pos + hdr));
            switch (fourcc)
            {
                case 0x6D6F6F76: // moov
                case 0x7472616B: // trak
                case 0x6D646961: // mdia
                case 0x6D696E66: // minf
                case 0x7374626C: // stbl
                    Merge(ref color, ref fullRange, ref peakNits, ref dolbyProfile, ref dolbyBlCompat, ref width, ref height, ParseMp4Container(body, depth + 1));
                    break;
                case 0x73747364: // stsd (4 version/flags + 4 entry_count)
                    if (body.Length > 8)
                        Merge(ref color, ref fullRange, ref peakNits, ref dolbyProfile, ref dolbyBlCompat, ref width, ref height, ParseMp4Container(body[8..], depth + 1));
                    break;
                case 0x64766831: // dvh1
                case 0x64766865: // dvhe
                case 0x64617631: // dav1
                case 0x64766131: // dva1
                case 0x64766176: // dvav
                    if (color == VideoColorKind.Unknown) color = VideoColorKind.DolbyVision;
                    ReadMp4VisualSampleSize(body, ref width, ref height);
                    if (body.Length > 78)
                        Merge(ref color, ref fullRange, ref peakNits, ref dolbyProfile, ref dolbyBlCompat, ref width, ref height, ParseMp4Container(body[78..], depth + 1));
                    break;
                case 0x68766331: // hvc1
                case 0x68657631: // hev1
                case 0x61766331: // avc1
                case 0x61763031: // av01
                case 0x76703039: // vp09
                    ReadMp4VisualSampleSize(body, ref width, ref height);
                    if (body.Length > 78)
                        Merge(ref color, ref fullRange, ref peakNits, ref dolbyProfile, ref dolbyBlCompat, ref width, ref height, ParseMp4Container(body[78..], depth + 1));
                    break;
                case 0x64766343: // dvcC
                case 0x64767643: // dvvC
                case 0x64767743: // dvwC
                    if (body.Length >= 5)
                    {
                        dolbyProfile = (body[2] >> 1) & 0x7F;
                        dolbyBlCompat = (body[4] >> 4) & 0x0F;
                    }
                    break;
                case 0x636F6C72: // colr
                    if (body.Length >= 10 && body[0] == (byte)'n' && body[1] == (byte)'c' && body[2] == (byte)'l' &&
                        (body[3] == (byte)'x' || body[3] == (byte)'c'))
                    {
                        primaries = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(4, 2));
                        transfer = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(6, 2));
                        if (body[3] == (byte)'x' && body.Length >= 11)
                            fullRange = (body[10] & 0x80) != 0;
                    }
                    break;
                case 0x6D646376: // mdcv
                    if (body.Length >= 24)
                    {
                        var maxLum = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4)) / 10_000d;
                        if (maxLum is >= 100 and <= 10_000) peakNits = maxLum;
                    }
                    break;
                case 0x636C6C69: // clli
                    if (body.Length >= 4)
                    {
                        var maxCll = (double)BinaryPrimitives.ReadUInt16BigEndian(body.Slice(0, 2));
                        if (maxCll is >= 100 and <= 10_000 && (!peakNits.HasValue || maxCll < peakNits.Value))
                            peakNits = maxCll;
                    }
                    break;
            }
            if (truncated) break;
            pos += (int)size;
        }

        var resolved = ResolveCicpAndDolby(color, dolbyProfile, dolbyBlCompat, primaries, transfer);
        return new MediaColorInfo(resolved, fullRange, peakNits, dolbyProfile, dolbyBlCompat, width, height);
    }

    private static void ReadMp4VisualSampleSize(ReadOnlySpan<byte> body, ref int width, ref int height)
    {
        if (body.Length < 28) return;
        var sampleWidth = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(24, 2));
        var sampleHeight = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(26, 2));
        if (sampleWidth is > 0 and <= 16384 && sampleHeight is > 0 and <= 16384)
        {
            width = sampleWidth;
            height = sampleHeight;
        }
    }

    private static MediaColorInfo ProbeMkvSpan(ReadOnlySpan<byte> data)
    {
        int primaries = 0, transfer = 0;
        bool? fullRange = null;
        double? peakNits = null;
        int? dolbyProfile = null;
        int? dolbyBlCompat = null;
        var width = 0;
        var height = 0;

        // Scan bounded EBML header/Tracks window for video dimensions, Matroska Colour (0x55B0) and Dolby dvcC/dvvC extra data.
        // Stop immediately at the first Cluster (0x1F43B675) so compressed media payloads never trigger false positives.
        var pos = 0;
        while (pos + 4 < data.Length)
        {
            if (data[pos] == 0x1F && data[pos + 1] == 0x43 && data[pos + 2] == 0xB6 && data[pos + 3] == 0x75)
                break;
            if (data[pos] == 0xE1) // Video element
            {
                var p = pos + 1;
                if (TryReadEbmlVint(data, ref p, out var size) && size > 0 && size <= 64 * 1024 && p < data.Length)
                {
                    var end = (int)Math.Min(p + (long)size, data.Length);
                    for (var vp = p; vp + 3 <= end; vp++)
                    {
                        if (data[vp] is not (0xB0 or 0xBA)) continue;
                        var id = data[vp];
                        var sp = vp + 1;
                        if (!TryReadEbmlVint(data, ref sp, out var dimension) || dimension == 0 || dimension > 4 || sp + (int)dimension > end) continue;
                        var value = ReadBigEndianUint(data.Slice(sp, (int)dimension));
                        if (value == 0 || value > 16384) continue;
                        if (id == 0xB0) width = Math.Max(width, (int)value);
                        else height = Math.Max(height, (int)value);
                    }
                    pos = end;
                    continue;
                }
            }
            if (data[pos] == 0x55 && data[pos + 1] == 0xB0) // Colour element
            {
                var p = pos + 2;
                if (TryReadEbmlVint(data, ref p, out var size) && size > 0 && size <= 4096 && p + (int)size <= data.Length)
                {
                    ParseMkvColour(data.Slice(p, (int)size), ref primaries, ref transfer, ref fullRange, ref peakNits);
                    pos = p + (int)size;
                    continue;
                }
            }
            else if (data[pos] == 0x41 && data[pos + 1] == 0xE7) // BlockAddIDType
            {
                var p = pos + 2;
                if (TryReadEbmlVint(data, ref p, out var size) && size == 4 && p + 4 <= data.Length)
                {
                    var idType = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p, 4));
                    if (idType is 0x64766343 or 0x64767643 or 0x64767743) // dvcC / dvvC / dvwC
                    {
                        var scan = p + 4;
                        var limit = Math.Min(data.Length, scan + 64);
                        while (scan + 4 < limit)
                        {
                            if (data[scan] == 0x41 && data[scan + 1] == 0xA4) // BlockAddIDExtraData
                            {
                                var ep = scan + 2;
                                if (TryReadEbmlVint(data, ref ep, out var esize) && esize >= 5 && ep + (int)esize <= data.Length)
                                {
                                    dolbyProfile = (data[ep + 2] >> 1) & 0x7F;
                                    dolbyBlCompat = (data[ep + 4] >> 4) & 0x0F;
                                    break;
                                }
                            }
                            scan++;
                        }
                    }
                }
            }
            pos++;
        }

        var color = ResolveCicpAndDolby(VideoColorKind.Unknown, dolbyProfile, dolbyBlCompat, primaries, transfer);
        return new MediaColorInfo(color, fullRange, peakNits, dolbyProfile, dolbyBlCompat, width, height);
    }

    private static void ParseMkvColour(ReadOnlySpan<byte> colour, ref int primaries, ref int transfer,
        ref bool? fullRange, ref double? peakNits)
    {
        var pos = 0;
        while (pos + 3 <= colour.Length)
        {
            if (colour[pos] != 0x55) { pos++; continue; }
            var id2 = colour[pos + 1];
            var p = pos + 2;
            if (!TryReadEbmlVint(colour, ref p, out var size) || p + (int)size > colour.Length) break;
            var payload = colour.Slice(p, (int)size);
            switch (id2)
            {
                case 0xB9: // Range (1 = broadcast/limited, 2 = full)
                    var range = ReadBigEndianUint(payload);
                    if (range == 1) fullRange = false;
                    else if (range == 2) fullRange = true;
                    break;
                case 0xBA: // TransferCharacteristics
                    transfer = (int)ReadBigEndianUint(payload);
                    break;
                case 0xBB: // Primaries
                    primaries = (int)ReadBigEndianUint(payload);
                    break;
                case 0xBC: // MaxCLL
                    var cll = (double)ReadBigEndianUint(payload);
                    if (cll is >= 100 and <= 10_000) peakNits = cll;
                    break;
                case 0xD0: // MasteringMetadata -> LuminanceMax (0x55D9, IEEE float)
                    var mp = 0;
                    while (mp + 3 <= payload.Length)
                    {
                        if (payload[mp] == 0x55 && payload[mp + 1] == 0xD9)
                        {
                            var lp = mp + 2;
                            if (TryReadEbmlVint(payload, ref lp, out var lsize) && lp + (int)lsize <= payload.Length)
                            {
                                var lum = lsize == 4
                                    ? BinaryPrimitives.ReadSingleBigEndian(payload.Slice(lp, 4))
                                    : lsize == 8 ? BinaryPrimitives.ReadDoubleBigEndian(payload.Slice(lp, 8)) : 0d;
                                if (lum is >= 100 and <= 10_000 && !peakNits.HasValue) peakNits = lum;
                                break;
                            }
                        }
                        mp++;
                    }
                    break;
            }
            pos = p + (int)size;
        }
    }

    private static VideoColorKind ResolveCicpAndDolby(VideoColorKind current, int? dolbyProfile, int? dolbyBlCompat,
        int primaries, int transfer)
    {
        if (dolbyProfile == 5) return VideoColorKind.DolbyVisionProfile5;
        if (dolbyProfile is 7 or 8 or 10)
            return dolbyBlCompat == 4 ? VideoColorKind.Hlg : VideoColorKind.DolbyVision;
        if (current is VideoColorKind.DolbyVision or VideoColorKind.DolbyVisionProfile5) return current;
        if (transfer == 16) return VideoColorKind.Hdr10;
        if (transfer == 18) return VideoColorKind.Hlg;
        if (primaries == 9 && transfer is 1 or 6 or 13 or 14 or 15 or 0) return VideoColorKind.WideColorSdr;
        if (primaries == 1 && transfer is 1 or 6 or 13) return VideoColorKind.Sdr;
        return current;
    }

    private static void Merge(ref VideoColorKind color, ref bool? fullRange, ref double? peakNits,
        ref int? dolbyProfile, ref int? dolbyBlCompat, ref int width, ref int height, MediaColorInfo child)
    {
        if (child.DolbyProfile.HasValue) dolbyProfile = child.DolbyProfile;
        if (child.DolbyBlCompat.HasValue) dolbyBlCompat = child.DolbyBlCompat;
        if (child.ColorKind == VideoColorKind.DolbyVisionProfile5 ||
            child.ColorKind != VideoColorKind.Unknown && color is VideoColorKind.Unknown or VideoColorKind.Sdr)
            color = child.ColorKind;
        fullRange ??= child.FullRange;
        peakNits ??= child.MasteringPeakNits;
        if (child.Width > 0 && child.Height > 0) (width, height) = (child.Width, child.Height);
    }

    private static bool TryReadEbmlVint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        if (pos >= data.Length) return false;
        var first = data[pos];
        if (first == 0) return false;
        var length = 1;
        byte mask = 0x80;
        while ((first & mask) == 0 && length < 8)
        {
            mask >>= 1;
            length++;
        }
        if (pos + length > data.Length) return false;
        value = (ulong)(first & (mask - 1));
        for (var i = 1; i < length; i++) value = (value << 8) | data[pos + i];
        pos += length;
        return true;
    }

    private static ulong ReadBigEndianUint(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        var count = Math.Min(bytes.Length, 8);
        for (var i = 0; i < count; i++) value = (value << 8) | bytes[i];
        return value;
    }

    private static int ReadFully(Stream stream, byte[] buffer, int count) => ReadFully(stream, buffer.AsSpan(0, count));

    private static int ReadFully(Stream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var n = stream.Read(destination[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static MediaColorInfo ProbeMpegTsSpan(ReadOnlySpan<byte> data, int stride, int syncOffset)
    {
        // Reassemble bounded video elementary stream (<= 128 KB) from MPEG-TS/M2TS packets so SPS NAL units
        // spanning 188-byte packet boundaries parse cleanly.
        const int maxEsBytes = 128 * 1024;
        var es = new byte[Math.Min(data.Length, maxEsBytes)];
        var esLen = 0;
        var videoPid = -1;

        for (var pos = 0; pos + stride <= data.Length && esLen < es.Length; pos += stride)
        {
            var pkt = data.Slice(pos + syncOffset, 188);
            if (pkt[0] != 0x47) continue;
            var pusi = (pkt[1] & 0x40) != 0;
            var pid = ((pkt[1] & 0x1F) << 8) | pkt[2];
            if (pid is 0 or 0x1FFF) continue; // PAT / null packet
            var afc = (pkt[3] >> 4) & 0x03;
            if ((afc & 0x01) == 0) continue; // No payload
            var payloadStart = 4;
            if ((afc & 0x02) != 0)
            {
                var adaptLen = pkt[4];
                payloadStart = 5 + adaptLen;
                if (payloadStart >= 188) continue;
            }
            var payload = pkt[payloadStart..];

            if (pusi && payload.Length >= 9 && payload[0] == 0x00 && payload[1] == 0x00 && payload[2] == 0x01)
            {
                var streamId = payload[3];
                if (streamId is >= 0xE0 and <= 0xEF)
                {
                    if (videoPid < 0) videoPid = pid;
                    if (pid != videoPid) continue;
                    var pesHeaderLen = 9 + payload[8];
                    if (pesHeaderLen >= payload.Length) continue;
                    payload = payload[pesHeaderLen..];
                }
                else
                {
                    // Non-video PES packet (audio, private, etc.)
                    if (pid == videoPid) continue;
                    continue;
                }
            }
            else if (pid != videoPid)
            {
                continue;
            }

            var copy = Math.Min(payload.Length, es.Length - esLen);
            payload[..copy].CopyTo(es.AsSpan(esLen, copy));
            esLen += copy;
        }

        return esLen >= 16 ? ProbeAnnexBSpan(es.AsSpan(0, esLen)) : default;
    }

    private static MediaColorInfo ProbeAnnexBSpan(ReadOnlySpan<byte> es)
    {
        var pos = 0;
        while (FindNextStartCode(es, pos, out var nalStart, out var nextStart))
        {
            var nal = es.Slice(nalStart, nextStart - nalStart);
            pos = nextStart;
            if (nal.Length < 4) continue;

            // Check HEVC (H.265) SPS NAL unit: forbidden_zero_bit == 0, nal_unit_type == 33, nuh_temporal_id_plus1 >= 1
            if ((nal[0] & 0x80) == 0 && ((nal[0] >> 1) & 0x3F) == 33 && (nal[1] & 0x07) >= 1)
            {
                var rbsp = StripEmulationPrevention(nal[2..], maxOut: 1024);
                if (TryParseHevcSpsVui(rbsp, out var primaries, out var transfer, out var fullRange, out var width, out var height))
                {
                    var kind = ResolveCicpAndDolby(VideoColorKind.Unknown, null, null, primaries, transfer);
                    return new MediaColorInfo(kind, fullRange, Width: width, Height: height);
                }
            }

            // Check H.264 (AVC) SPS NAL unit: forbidden_zero_bit == 0, nal_unit_type == 7
            if ((nal[0] & 0x80) == 0 && (nal[0] & 0x1F) == 7)
            {
                var rbsp = StripEmulationPrevention(nal[1..], maxOut: 1024);
                if (TryParseAvcSpsVui(rbsp, out var primaries, out var transfer, out var fullRange, out var width, out var height))
                {
                    var kind = ResolveCicpAndDolby(VideoColorKind.Unknown, null, null, primaries, transfer);
                    return new MediaColorInfo(kind, fullRange, Width: width, Height: height);
                }
            }
        }
        return default;
    }

    private static bool FindNextStartCode(ReadOnlySpan<byte> data, int from, out int nalStart, out int nextStart)
    {
        nalStart = -1;
        nextStart = data.Length;
        for (var i = from; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1) { nalStart = i + 3; break; }
                if (data[i + 2] == 0 && data[i + 3] == 1) { nalStart = i + 4; break; }
            }
        }
        if (nalStart < 0 || nalStart >= data.Length) return false;
        for (var i = nalStart; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && (data[i + 2] == 1 || (data[i + 2] == 0 && data[i + 3] == 1)))
            {
                nextStart = i;
                break;
            }
        }
        return true;
    }

    private static byte[] StripEmulationPrevention(ReadOnlySpan<byte> nalPayload, int maxOut)
    {
        var limit = Math.Min(nalPayload.Length, maxOut * 2);
        var output = new byte[Math.Min(nalPayload.Length, maxOut)];
        var o = 0;
        var zeros = 0;
        for (var i = 0; i < limit && o < output.Length; i++)
        {
            var b = nalPayload[i];
            if (zeros == 2 && b == 0x03)
            {
                zeros = 0;
                continue;
            }
            output[o++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return o == output.Length ? output : output[..o];
    }

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _bitPos;

        public bool CanRead(int bits) => bits >= 0 && _bitPos + bits <= _data.Length * 8;

        public uint ReadBits(int count)
        {
            uint val = 0;
            for (var i = 0; i < count; i++)
            {
                var byteIdx = _bitPos >> 3;
                if (byteIdx >= _data.Length) return val;
                var bitIdx = 7 - (_bitPos & 7);
                val = (val << 1) | (uint)((_data[byteIdx] >> bitIdx) & 1);
                _bitPos++;
            }
            return val;
        }

        public bool SkipBits(int count)
        {
            if (!CanRead(count)) return false;
            _bitPos += count;
            return true;
        }

        public bool TryReadUe(out uint value)
        {
            value = 0;
            var leadingZeros = 0;
            while (CanRead(1) && ReadBits(1) == 0)
            {
                leadingZeros++;
                if (leadingZeros > 31) return false;
            }
            if (leadingZeros == 0) return true;
            if (!CanRead(leadingZeros)) return false;
            value = ((1u << leadingZeros) - 1u) + ReadBits(leadingZeros);
            return true;
        }

        public bool TrySkipSe() => TryReadUe(out _);
    }

    private static uint CropDimension(uint coded, uint first, uint second, uint unit)
    {
        var crop = ((ulong)first + second) * unit;
        return crop >= coded ? 0 : coded - (uint)crop;
    }

    private static bool TryParseHevcSpsVui(ReadOnlySpan<byte> rbsp, out int primaries, out int transfer, out bool? fullRange,
        out int width, out int height)
    {
        primaries = 0;
        transfer = 0;
        fullRange = null;
        width = 0;
        height = 0;
        var r = new BitReader(rbsp);
        if (!r.SkipBits(4)) return false; // sps_video_parameter_set_id
        if (!r.CanRead(4)) return false;
        var maxSubLayersMinus1 = (int)r.ReadBits(3);
        _ = r.ReadBits(1); // sps_temporal_id_nesting_flag

        // profile_tier_level(1, maxSubLayersMinus1): 96 bits general + sub-layer flags
        if (!r.SkipBits(96)) return false;
        Span<bool> subProfile = stackalloc bool[8];
        Span<bool> subLevel = stackalloc bool[8];
        for (var i = 0; i < maxSubLayersMinus1; i++)
        {
            if (!r.CanRead(2)) return false;
            subProfile[i] = r.ReadBits(1) != 0;
            subLevel[i] = r.ReadBits(1) != 0;
        }
        if (maxSubLayersMinus1 > 0 && !r.SkipBits((8 - maxSubLayersMinus1) * 2)) return false;
        for (var i = 0; i < maxSubLayersMinus1; i++)
        {
            if (subProfile[i] && !r.SkipBits(88)) return false;
            if (subLevel[i] && !r.SkipBits(8)) return false;
        }

        if (!r.TryReadUe(out _)) return false; // sps_seq_parameter_set_id
        if (!r.TryReadUe(out var chromaFormatIdc) || chromaFormatIdc > 3) return false;
        var separateColourPlane = false;
        if (chromaFormatIdc == 3)
        {
            if (!r.CanRead(1)) return false;
            separateColourPlane = r.ReadBits(1) != 0;
        }
        if (!r.TryReadUe(out var codedWidth) || !r.TryReadUe(out var codedHeight) ||
            codedWidth is 0 or > 16384 || codedHeight is 0 or > 16384) return false;
        Span<uint> crop = [0, 0, 0, 0];
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0) // conformance_window_flag
        {
            for (var i = 0; i < 4; i++) if (!r.TryReadUe(out crop[i])) return false;
        }
        var subWidth = chromaFormatIdc is 1 or 2 && !separateColourPlane ? 2u : 1u;
        var subHeight = chromaFormatIdc == 1 && !separateColourPlane ? 2u : 1u;
        var visibleWidth = CropDimension(codedWidth, crop[0], crop[1], subWidth);
        var visibleHeight = CropDimension(codedHeight, crop[2], crop[3], subHeight);
        if (visibleWidth == 0 || visibleHeight == 0) return false;
        width = (int)visibleWidth;
        height = (int)visibleHeight;
        if (!r.TryReadUe(out _) || !r.TryReadUe(out _)) return false; // bit_depth_luma/chroma_minus8
        if (!r.TryReadUe(out var log2MaxPocLsbMinus4)) return false;
        if (!r.CanRead(1)) return false;
        var subLayerOrdering = r.ReadBits(1) != 0;
        for (var i = subLayerOrdering ? 0 : maxSubLayersMinus1; i <= maxSubLayersMinus1; i++)
        {
            if (!r.TryReadUe(out _) || !r.TryReadUe(out _) || !r.TryReadUe(out _)) return false;
        }
        for (var i = 0; i < 6; i++) if (!r.TryReadUe(out _)) return false; // coding/transform block sizes & depths

        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0) // scaling_list_enabled_flag
        {
            if (!r.CanRead(1)) return false;
            if (r.ReadBits(1) != 0 && !SkipHevcScalingListData(ref r)) return false;
        }
        if (!r.SkipBits(2)) return false; // amp_enabled + sao_enabled
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0) // pcm_enabled_flag
        {
            if (!r.SkipBits(8) || !r.TryReadUe(out _) || !r.TryReadUe(out _) || !r.SkipBits(1)) return false;
        }

        if (!r.TryReadUe(out var numShortTermRps) || numShortTermRps > 64) return false;
        Span<int> numDeltaPocs = stackalloc int[65];
        for (var i = 0; i < (int)numShortTermRps; i++)
        {
            if (!SkipHevcShortTermRps(ref r, i, numDeltaPocs)) return false;
        }

        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0) // long_term_ref_pics_present_flag
        {
            if (!r.TryReadUe(out var numLt) || numLt > 32) return false;
            var pocBits = (int)Math.Min(16, log2MaxPocLsbMinus4 + 4);
            for (var i = 0; i < (int)numLt; i++)
                if (!r.SkipBits(pocBits + 1)) return false;
        }

        if (!r.SkipBits(2)) return false; // sps_temporal_mvp + strong_intra_smoothing
        if (!r.CanRead(1) || r.ReadBits(1) == 0) return true; // vui_parameters_present_flag

        // Parse VUI parameters (ITU-T H.265 E.2.1)
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0) // aspect_ratio_info_present_flag
        {
            if (!r.CanRead(8)) return false;
            var idc = r.ReadBits(8);
            if (idc == 255 && !r.SkipBits(32)) return false;
        }
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0 && !r.SkipBits(1)) return false; // overscan_info_present_flag
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) == 0) return true; // video_signal_type_present_flag
        if (!r.CanRead(5)) return false;
        _ = r.ReadBits(3); // video_format
        fullRange = r.ReadBits(1) != 0;
        if (r.ReadBits(1) != 0) // colour_description_present_flag
        {
            if (!r.CanRead(24)) return false;
            primaries = (int)r.ReadBits(8);
            transfer = (int)r.ReadBits(8);
            _ = r.ReadBits(8); // matrix_coeffs
        }
        return true;
    }

    private static bool SkipHevcScalingListData(ref BitReader r)
    {
        for (var sizeId = 0; sizeId < 4; sizeId++)
        {
            var step = sizeId == 3 ? 3 : 1;
            for (var matrixId = 0; matrixId < 6; matrixId += step)
            {
                if (!r.CanRead(1)) return false;
                if (r.ReadBits(1) == 0)
                {
                    if (!r.TryReadUe(out _)) return false;
                }
                else
                {
                    var coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1 && !r.TrySkipSe()) return false;
                    for (var i = 0; i < coefNum; i++) if (!r.TrySkipSe()) return false;
                }
            }
        }
        return true;
    }

    private static bool SkipHevcShortTermRps(ref BitReader r, int idx, scoped Span<int> numDeltaPocs)
    {
        var interPredict = idx != 0 && r.CanRead(1) && r.ReadBits(1) != 0;
        if (interPredict)
        {
            if (!r.CanRead(1)) return false;
            _ = r.ReadBits(1); // delta_rps_sign
            if (!r.TryReadUe(out _)) return false; // abs_delta_rps_minus1
            var refCount = numDeltaPocs[idx - 1];
            var curCount = 0;
            for (var j = 0; j <= refCount; j++)
            {
                if (!r.CanRead(1)) return false;
                var used = r.ReadBits(1) != 0;
                var deltaFlag = used || (r.CanRead(1) && r.ReadBits(1) != 0);
                if (deltaFlag) curCount++;
            }
            numDeltaPocs[idx] = curCount;
            return true;
        }
        if (!r.TryReadUe(out var numNeg) || !r.TryReadUe(out var numPos)) return false;
        if (numNeg > 32 || numPos > 32) return false;
        for (var i = 0; i < (int)numNeg; i++) if (!r.TryReadUe(out _) || !r.SkipBits(1)) return false;
        for (var i = 0; i < (int)numPos; i++) if (!r.TryReadUe(out _) || !r.SkipBits(1)) return false;
        numDeltaPocs[idx] = (int)(numNeg + numPos);
        return true;
    }

    private static bool TryParseAvcSpsVui(ReadOnlySpan<byte> rbsp, out int primaries, out int transfer, out bool? fullRange,
        out int width, out int height)
    {
        primaries = 0;
        transfer = 0;
        fullRange = null;
        width = 0;
        height = 0;
        var chroma = 1u;
        var separateColourPlane = false;
        var r = new BitReader(rbsp);
        if (!r.CanRead(24)) return false;
        var profileIdc = r.ReadBits(8);
        _ = r.ReadBits(16); // constraint flags + level_idc
        if (!r.TryReadUe(out _)) return false; // seq_parameter_set_id
        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            if (!r.TryReadUe(out chroma) || chroma > 3) return false;
            if (chroma == 3)
            {
                if (!r.CanRead(1)) return false;
                separateColourPlane = r.ReadBits(1) != 0;
            }
            if (!r.TryReadUe(out _) || !r.TryReadUe(out _) || !r.SkipBits(1)) return false;
            if (!r.CanRead(1)) return false;
            if (r.ReadBits(1) != 0) // seq_scaling_matrix_present_flag
            {
                var lists = chroma != 3 ? 8 : 12;
                for (var i = 0; i < lists; i++)
                {
                    if (!r.CanRead(1)) return false;
                    if (r.ReadBits(1) != 0)
                    {
                        var size = i < 6 ? 16 : 64;
                        var lastScale = 8;
                        var nextScale = 8;
                        for (var j = 0; j < size; j++)
                        {
                            if (nextScale != 0)
                            {
                                if (!r.TryReadUe(out var ue)) return false;
                                var se = (ue & 1) != 0 ? (int)((ue + 1) >> 1) : -(int)(ue >> 1);
                                nextScale = (lastScale + se + 256) % 256;
                            }
                            lastScale = nextScale == 0 ? lastScale : nextScale;
                        }
                    }
                }
            }
        }
        if (!r.TryReadUe(out _) || !r.TryReadUe(out var pocType)) return false;
        if (pocType == 0) { if (!r.TryReadUe(out _)) return false; }
        else if (pocType == 1)
        {
            if (!r.SkipBits(1) || !r.TrySkipSe() || !r.TrySkipSe() || !r.TryReadUe(out var n) || n > 256) return false;
            for (var i = 0; i < (int)n; i++) if (!r.TrySkipSe()) return false;
        }
        if (!r.TryReadUe(out _) || !r.SkipBits(1) || !r.TryReadUe(out var widthMbs) || !r.TryReadUe(out var heightMapUnits) ||
            widthMbs > 1024 || heightMapUnits > 1024) return false;
        if (!r.CanRead(1)) return false;
        var frameMbsOnly = r.ReadBits(1) != 0;
        if (!frameMbsOnly && !r.SkipBits(1)) return false; // mb_adaptive_frame_field_flag
        if (!r.SkipBits(1)) return false; // direct_8x8_inference_flag
        Span<uint> crop = [0, 0, 0, 0];
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0) { for (var i = 0; i < 4; i++) if (!r.TryReadUe(out crop[i])) return false; }
        var cropUnitX = chroma is 1 or 2 && !separateColourPlane ? 2u : 1u;
        var cropUnitY = (chroma == 1 && !separateColourPlane ? 2u : 1u) * (frameMbsOnly ? 1u : 2u);
        var codedWidth = (widthMbs + 1) * 16;
        var codedHeight = (heightMapUnits + 1) * 16 * (frameMbsOnly ? 1u : 2u);
        var visibleWidth = CropDimension(codedWidth, crop[0], crop[1], cropUnitX);
        var visibleHeight = CropDimension(codedHeight, crop[2], crop[3], cropUnitY);
        if (visibleWidth == 0 || visibleHeight == 0 || visibleWidth > 16384 || visibleHeight > 16384) return false;
        width = (int)visibleWidth;
        height = (int)visibleHeight;
        if (!r.CanRead(1) || r.ReadBits(1) == 0) return true; // vui_parameters_present_flag

        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0)
        {
            if (!r.CanRead(8)) return false;
            if (r.ReadBits(8) == 255 && !r.SkipBits(32)) return false;
        }
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) != 0 && !r.SkipBits(1)) return false;
        if (!r.CanRead(1)) return false;
        if (r.ReadBits(1) == 0) return true;
        if (!r.CanRead(5)) return false;
        _ = r.ReadBits(3);
        fullRange = r.ReadBits(1) != 0;
        if (r.ReadBits(1) != 0)
        {
            if (!r.CanRead(24)) return false;
            primaries = (int)r.ReadBits(8);
            transfer = (int)r.ReadBits(8);
            _ = r.ReadBits(8);
        }
        return true;
    }
}
