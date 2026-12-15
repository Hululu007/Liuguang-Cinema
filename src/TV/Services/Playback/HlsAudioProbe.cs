namespace TV.Services.Playback;

/// <summary>Conservative AAC decoder hint. Never rewrite the elementary stream or force an output device format.</summary>
internal static class HlsAudioProbe
{
    // Some MPEG-TS feeds signal the 24 kHz core in ADTS, then enable SBR in-band.
    // LibVLC 3 resets its sample clock on the first 48 kHz frame. Only prime its
    // codec if two consecutive frames explicitly carry an SBR extension.
    internal static bool Has48KhzSbr(ReadOnlySpan<byte> ts)
    {
        Span<byte> audio = stackalloc byte[4096];
        int pid = -1, used = 0, next = -1, frame = 0;
        while (ts.Length >= 188 && used < audio.Length)
        {
            var packet = ts[..188];
            ts = ts[188..];
            if (packet[0] != 0x47 || (packet[1] & 0x80) != 0) return false;
            if ((packet[3] & 0x10) == 0) continue;
            var id = ((packet[1] & 31) << 8) | packet[2];
            if (pid >= 0 && pid != id) continue;
            var offset = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
            if (offset >= 188) return false;
            if ((packet[1] & 0x40) != 0)
            {
                var pes = packet[offset..];
                if (pes.Length < 9 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1 ||
                    (pes[3] & 0xe0) != 0xc0 || (pes[6] & 0xc0) != 0x80)
                {
                    if (pid >= 0) return false;
                    continue;
                }
                pid = id;
                offset += 9 + pes[8];
                if (offset >= 188) return false;
            }
            if (pid < 0) continue;
            var counter = packet[3] & 15;
            if ((packet[3] & 0xc0) != 0 || next >= 0 && counter != next) return false;
            next = (counter + 1) & 15;
            var take = Math.Min(188 - offset, audio.Length - used);
            packet.Slice(offset, take).CopyTo(audio[used..]);
            used += take;

            while (used >= 7)
            {
                // MPEG-4, layer zero, no CRC, LC core, 24 kHz, two channels, one raw block.
                if (audio[0] != 0xff || audio[1] != 0xf1 || (audio[2] & 0xfd) != 0x58 ||
                    (audio[3] & 0xc0) != 0x80 || (audio[6] & 3) != 0) return false;
                var length = ((audio[3] & 3) << 11) | (audio[4] << 3) | (audio[5] >> 5);
                if (length is < 10 or > 4096) return false;
                if (used < length) break;
                if (!EndsWithSbr(audio[7..length])) return false;
                if (++frame == 2) return true;
                audio[length..used].CopyTo(audio);
                used -= length;
            }
        }
        return false;
    }

    private static bool EndsWithSbr(ReadOnlySpan<byte> payload)
    {
        var end = payload.Length * 8;
        for (var n = 0; n < 8 && Bits(payload, end - 1, 1) == 0; n++) end--;
        end -= 3;
        if (Bits(payload, end, 3) != 7) return false; // ID_END before alignment padding

        // Walk only complete, terminal ID_FIL elements. Constant-bit-rate encoders
        // can append several 269-byte EXT_FILL_DATA blocks after EXT_SBR_DATA.
        for (var block = 0; block < 16; block++)
        {
            var previous = -1;
            for (var length = 1; length <= 269; length++)
            {
                var data = end - length * 8;
                var start = data - (length > 14 ? 15 : 7);
                if (start < 0) break;
                if (Bits(payload, start, 3) != 6 || Bits(payload, start + 3, 4) != Math.Min(15, length) ||
                    length > 14 && Bits(payload, start + 7, 8) != length - 14) continue;
                var type = Bits(payload, data, 4);
                if (type is 13 or 14) return true;
                if (type == 1 && Bits(payload, data + 4, 4) == 0) previous = start;
            }
            if (previous < 0) break;
            end = previous;
        }
        return false;
    }

    private static int Bits(ReadOnlySpan<byte> data, int start, int count)
    {
        var word = data[start >> 3] << 8;
        if ((start & 7) + count > 8) word |= data[(start >> 3) + 1];
        return (word >> (16 - (start & 7) - count)) & ((1 << count) - 1);
    }
}
