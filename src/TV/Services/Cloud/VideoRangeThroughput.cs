using TV.Services.Playback;

namespace TV.Services.Cloud;

// Count payload once per wall-clock window. Averaging the speeds of concurrent
// readers underestimates available bandwidth; multiplying by the configured
// thread count overestimates shared limits and gaps between requests.
internal sealed class VideoRangeThroughput
{
    private readonly object _gate = new();
    private readonly NetworkThroughputMeter _meter = new();
    private int _readers;
    private long _start, _bytes;

    internal void Start(long now)
    {
        lock (_gate)
        {
            if (_readers++ == 0) _start = now;
        }
    }

    internal void Record(int bytes, long now)
    {
        lock (_gate)
        {
            _bytes += bytes;
            if (now - _start >= 500) Flush(now);
        }
    }

    internal void Finish(long now)
    {
        lock (_gate)
        {
            if (--_readers == 0) Flush(now);
        }
    }

    private void Flush(long now)
    {
        if (_bytes > 0 && now > _start)
            _meter.Record(_bytes, TimeSpan.FromMilliseconds(now - _start), now);
        _bytes = 0;
        _start = now;
    }

    internal ThroughputSample Snapshot(long now) => _meter.Snapshot(now);
}
