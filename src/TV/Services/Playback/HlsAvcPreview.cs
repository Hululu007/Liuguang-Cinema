using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TV.Services.Playback;

// An accelerated VLC scan of a short TS can finish between two TimeChanged
// events. For a self-contained H.264 GOP parse the source timestamps instead.
// One instance belongs to a single hover, never the main playback session.
internal sealed class HlsAvcPreview(long startMs, long offsetMs, int threads) : IDisposable
{
    private const int Packet = 188;
    private const int Limit = 4 * 1024 * 1024;
    private const long Wrap = (1L << 33) - 1;
    private readonly ArrayBufferWriter<byte> _unit = new(32 * 1024);
    private readonly long _target = Math.Max(0, offsetMs - 25) * 10_000;
    private AvcPreview? _codec;
    internal IReadOnlyList<SeekThumbnail> Neighbors => _codec?.Neighbors ?? [];
    private int _pid = -1, _counter, _count, _expected;
    private long _origin = -1, _time;

    internal async Task<(SeekThumbnail? Frame, byte[]? Data)> ReadAsync(Stream stream, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Limit);
#if WINUI_PLAYBACK_QA
        var started = Stopwatch.GetTimestamp();
#endif
        var cursor = 0;
        var total = 0;
        var supported = true;
        try
        {
            while (total < Limit)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, Math.Min(64 * 1024, Limit - total)), token)
                    .ConfigureAwait(false);
                total += read;
                token.ThrowIfCancellationRequested();
                if (supported)
                {
                    try
                    {
                        while (cursor <= total - Packet)
                        {
                            var result = Push(buffer.AsSpan(cursor, Packet), token);
                            cursor += Packet;
                            if (result != null) return (result, null);
                        }
                        if (read == 0 && cursor == total && _unit.WrittenCount > 0)
                        {
                            var result = Decode(token) ?? Drain(token);
                            if (result != null) return (result, null);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or COMException or InvalidCastException or
                        DllNotFoundException or EntryPointNotFoundException or NotSupportedException or
                        TypeLoadException or ArgumentException or InvalidOperationException or System.Reflection.TargetInvocationException)
                    {
                        supported = false;
                        Dispose();
#if WINUI_PLAYBACK_QA
                        Diagnostics.Log($"QA preview fallback {ex.GetType().Name} hr={ex.HResult:x} bytes={cursor}");
#endif
                    }
                }
                if (read == 0) break;
            }
            // Give the existing VLC demuxer the same bytes on an unsupported
            // stream. Never issue another HTTP request just to change codecs.
            return (null, total >= Packet * 2 && buffer[0] == 0x47 && buffer[Packet] == 0x47
                ? buffer.AsSpan(0, total).ToArray() : null);
        }
        finally
        {
#if WINUI_PLAYBACK_QA
            Diagnostics.Log($"QA preview PES start={startMs} offset={offsetMs} frames={_count} read={total} elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}ms");
#endif
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private SeekThumbnail? Push(ReadOnlySpan<byte> packet, CancellationToken token)
    {
        if (!HlsTransportClock.Valid(packet)) throw new InvalidDataException();
        if ((packet[3] & 0x10) == 0) return null;
        var start = (packet[1] & 0x40) != 0;
        var id = ((packet[1] & 31) << 8) | packet[2];
        var offset = (packet[3] & 32) != 0 ? 5 + packet[4] : 4;
        var data = packet[offset..];
        var video = start && data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] is >= 0xe0 and <= 0xef;
        if (!video && id != _pid) return null;

        var counter = packet[3] & 15;
        if (id is 0 or 0x1fff || start != video || data.IsEmpty) throw new InvalidDataException();
        if (_pid >= 0 && (_pid != id || counter != ((_counter + 1) & 15) ||
            offset > 5 && (packet[5] & 128) != 0))
            throw new InvalidDataException();
        _pid = id;
        _counter = counter;
        if (start)
        {
            if (_unit.WrittenCount != 0 && Decode(token) is { } result) return result;
            if (data.Length < 14 || (data[6] & 0xf0) != 0x80) throw new InvalidDataException();
            var flags = data[7] >> 6;
            var header = 9 + data[8];
            if (flags < 2 || data[8] < (flags == 3 ? 10 : 5) || header >= data.Length ||
                !HlsTransportClock.Timestamp(data[9..], flags) ||
                flags == 3 && !HlsTransportClock.Timestamp(data[14..], 1))
                throw new InvalidDataException();
            var length = data[4] * 256 + data[5];
            _expected = length > 0 ? length + 6 - header : -1;
            if (length > 0 && _expected <= 0) throw new InvalidDataException();
            var pts = HlsTransportClock.ReadTimestamp(data[9..]);
            if (_origin < 0) _origin = pts;
            var ticks = (pts - _origin) & Wrap;
            if (ticks > 12 * 90_000) throw new InvalidDataException();
            _time = (ticks * 1000 + 4) / 9; // 90 kHz to 100 ns
            data = data[header..];
        }
        if (_unit.WrittenCount + data.Length > 1024 * 1024) throw new InvalidDataException();
        _unit.Write(data);
        return null;
    }

    private SeekThumbnail? Decode(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((_expected >= 0 && _unit.WrittenCount != _expected) || ++_count > 360 ||
            !IsAccessUnit(_unit.WrittenSpan, _count == 1)) throw new InvalidDataException();
        _codec ??= new AvcPreview(threads);
        var result = _codec.Feed(_unit.WrittenSpan, _time, _target, startMs, token);
        _unit.ResetWrittenCount();
        // Once an access unit in the requested time window has been submitted,
        // flush reordered pictures instead of downloading another decoder queue.
        if (result != null || _time < _target || _time > _target + 500_000) return result;
        return Drain(token) ?? throw new InvalidDataException();
    }

    private SeekThumbnail? Drain(CancellationToken token) => _codec?.Feed(default, 0, _target, startMs, token);

    // An access unit delimiter and exactly one picture per PES are required.
    // Do not infer frame indices from the scan speed, framerate or arrival order.
    internal static bool IsAccessUnit(ReadOnlySpan<byte> data, bool first)
    {
        ReadOnlySpan<byte> code = [0, 0, 1];
        var delimiter = false;
        var sps = false;
        var pps = false;
        var picture = false;
        var index = data.IndexOf(code);
        if (index is < 0 or > 1 || index == 1 && data[0] != 0) return false;
        while (index >= 0)
        {
            data = data[(index + 3)..];
            if (data.Length < 2 || (data[0] & 128) != 0) return false;
            var type = data[0] & 31;
            if (!delimiter && type != 9) return false;
            switch (type)
            {
                case 9 when !delimiter: delimiter = true; break;
                case 7 when !picture && !sps: sps = true; break;
                case 8 when !picture && !pps: pps = true; break;
                case 6 or 12: break;
                case 5 when !first || sps && pps:
                case 1 when !first:
                    // first_mb_in_slice == 0 is the single Exp-Golomb bit 1.
                    if (((data[1] & 128) != 0) == picture) return false;
                    picture = true;
                    break;
                default: return false;
            }
            index = data.IndexOf(code);
        }
        return picture;
    }

    public void Dispose()
    {
        _codec?.Dispose();
        _codec = null;
    }
}
