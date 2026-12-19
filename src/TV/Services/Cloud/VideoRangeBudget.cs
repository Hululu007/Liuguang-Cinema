namespace TV.Services.Cloud;

// A single network outage can hold every in-flight slice. Count it once, then measure
// full, clean ranges before probing a higher lane count. Never exceed the site's cap.
internal sealed class VideoRangeBudget(int maximum, bool reserveProbe = false)
{
    private readonly int _max = Math.Clamp(maximum, 1, 6);
    private int _active = Math.Clamp(maximum, 1, 6);
    private int _healthy, _probeCount;
    private long _lastBackoff, _noProbeBefore;
    private double _singleRate, _beforeProbe, _probeRate;
    private int _probeLanes;
    private long _poorSince;
    private int _provenLanes;

    internal void Backoff(long now, bool rejected)
    {
        if (_lastBackoff == 0 || now - _lastBackoff >= 5000)
            _active = Math.Max(1, _active - 1);
        if (rejected && reserveProbe) _active = Math.Min(_active, 2);
        _lastBackoff = now;
        _provenLanes = rejected ? 0 : Math.Min(_active, _provenLanes);
        _healthy = _probeCount = _probeLanes = 0;
        _singleRate = _beforeProbe = _probeRate = 0;
        _noProbeBefore = Math.Max(_noProbeBefore, now + (rejected ? 20_000 : 1500));
    }

    internal void Completed(long now, int bytes, double seconds)
    {
        if (seconds >= 5)
        {
            Backoff(now, false);
            return;
        }
        if (bytes < 512 * 1024 || seconds <= 0 || seconds > 3.5) return;
        if (++_healthy >= 2 && now >= _noProbeBefore && _active < _max)
        {
            _active++;
            _healthy = 0;
        }
        var rate = bytes / seconds;
        if (_probeLanes > 0)
        {
            // If bandwidth is shared, spreading it over more requests does not make
            // the next byte arrive sooner. Stop probing until the path changes.
            if (++_probeCount <= _probeLanes) return;
            // Slowdown must persist across distinct measurement windows. A fast
            // sample followed by a late one must not age the late sample retroactively.
            if (rate * _probeLanes >= _beforeProbe * 1.08) _poorSince = 0;
            else if (_poorSince == 0) _poorSince = now;
            _probeRate = _probeRate <= 0 ? rate : _probeRate * .6 + rate * .4;
            if (_probeCount < 2 * _probeLanes) return;
            // Completions in a single burst are correlated. A pause on one Wi-Fi link can
            // affect every socket and would otherwise retire a useful lane for half a minute.
            if (_probeRate * _probeLanes >= _beforeProbe * 1.08)
            {
                // Two concurrent ranges may improve on one and still fail to
                // feed the decoder. Use their measured rate as the next baseline.
                _provenLanes = _probeLanes;
                _singleRate = _probeRate;
                _probeCount = _probeLanes = 0;
                _probeRate = 0;
                _poorSince = 0;
                return;
            }
            if (_poorSince == 0 || now - _poorSince < 1800 && _probeCount < 4 * _probeLanes) return;
            _probeLanes = _probeCount = _healthy = 0;
            _singleRate = _probeRate = 0;
            _noProbeBefore = now + 30_000;
            return;
        }
        _singleRate = _singleRate <= 0 ? rate : _singleRate * .6 + rate * .4;
    }

    internal int Limit(long now, int preferred, double mediaBytesPerSec, double bufferedSeconds, bool knownRate = true, double refillSeconds = 8)
    {
        var regular = reserveProbe ? Math.Min(_active, 3) : _active;
        var limit = Math.Clamp(preferred, 1, regular);
        // A measured high-bitrate stream can exhaust eight seconds in a single
        // network interruption. Keep proven capacity until the *attainable*
        // reserve has recovered, without probing on an inferred playback burst.
        var highRate = reserveProbe && knownRate && mediaBytesPerSec >= 2_500_000;
        var reserve = highRate && double.IsFinite(refillSeconds) ? Math.Clamp(refillSeconds, 8, 16) : 8;
        if (bufferedSeconds >= reserve || mediaBytesPerSec < 1_200_000)
        {
            _provenLanes = _probeLanes = _probeCount = 0;
            _probeRate = 0;
            return limit;
        }
        limit = Math.Max(limit, _provenLanes);
        if (_probeLanes > 0) return Math.Min(_active, Math.Max(limit, _probeLanes));
        // At 20+ Mbps a near-empty range cache leaves only the decoder's own
        // reserve. One stalled range can consume that before the next measurement.
        // Test extra capacity only on measured transfers. The same backoff,
        // proof of aggregate gain and high water mark apply to the extra slot.
        var low = highRate && bufferedSeconds < (reserve > 8 ? reserve * 0.5 : 3) && _active >= 4;
        var cap = low ? Math.Min(_active, 4) : regular;
        var desired = mediaBytesPerSec * (low ? 1.7 : reserve > 8 ? 1.4 : 1.15);
        if (now < _noProbeBefore || cap <= limit || _singleRate <= 0 || _healthy < 2 ||
            _singleRate * limit >= desired)
            return limit;
        _probeLanes = Math.Clamp((int)Math.Min(cap, Math.Ceiling(desired / _singleRate)), limit + 1, cap);
        _poorSince = 0;
        _beforeProbe = _singleRate * limit;
        return _probeLanes;
    }
}
