using System.Diagnostics;

namespace TV.Services.Playback;

/// <summary>Interpolates sparse observations of the media clock, in media seconds.</summary>
internal sealed class DanmakuClock
{
    private const double PredictionWindow = 0.55;
    private double _sample;
    private long _sampleStamp;
    private long _frameStamp;
    private double _rate = 1;

    internal bool Initialized { get; private set; }
    internal bool Running { get; private set; }
    internal double Time { get; private set; }
    internal double Rate => _rate;

    internal void Reset()
    {
        Initialized = false;
        Running = false;
        Time = 0;
    }

    internal void Hold() => Running = false;

    // Returns true when the frame needs to be rebuilt around a new position.
    internal bool Sync(double media, long stamp, double rate, bool running, long now)
    {
        if (!double.IsFinite(media) || media < 0) return false;
        stamp = stamp <= 0 || stamp > now ? now : stamp;
        rate = double.IsFinite(rate) && rate > 0 ? rate : 1;

        var sampleAge = Initialized ? Stopwatch.GetElapsedTime(_sampleStamp, stamp).TotalSeconds : 0;
        if (Initialized && sampleAge < 0) return false;
        var rawDelta = media - _sample;
        var discontinuity = !Initialized || rawDelta < -1.25 ||
            rawDelta > 1.5 + sampleAge * Math.Max(rate, _rate);
        var changedRate = Math.Abs(rate - _rate) > 0.001;
        if (discontinuity)
        {
            Initialized = true;
            Time = media;
        }
        if (discontinuity || rawDelta > 0.004 || !Running && running || changedRate)
        {
            _sample = media;
            _sampleStamp = stamp;
        }
        if (discontinuity || !Running || !running || changedRate) _frameStamp = now;
        _rate = rate;
        Running = running;
        return discontinuity;
    }

    internal void Wake(long now)
    {
        // A sparse timeline can stop requesting frames between batches of comments.
        Time = Math.Max(Time, Target(now));
        _frameStamp = now;
    }

    internal void Step(long now)
    {
        if (!Running) return;
        var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(_frameStamp, now).TotalSeconds, 0, 0.10);
        _frameStamp = now;
        var target = Target(now);
        var error = target - Time;
        if (error > 0.85)
        {
            Time = target;
            return;
        }

        // Bound extrapolation during silent stalls and absorb ordinary PTS jitter without reversing motion.
        var step = elapsed * _rate * Math.Clamp(1 + error * 2, 0, 1.5);
        var limit = Math.Max(Time, _sample + PredictionWindow * _rate + 0.04);
        Time = Math.Min(Time + step, limit);
    }

    private double Target(long now) =>
        _sample + (Running ? Math.Clamp(Stopwatch.GetElapsedTime(_sampleStamp, now).TotalSeconds, 0, PredictionWindow) * _rate : 0);
}

internal static class DanmakuTimeline
{
    internal static int LowerBound(DanmakuEntry[] comments, int start, double seconds)
    {
        var end = comments.Length;
        while (start < end)
        {
            var mid = start + ((end - start) >> 1);
            if (comments[mid].Seconds < seconds) start = mid + 1;
            else end = mid;
        }
        return start;
    }

    internal static bool CanEnterLane(double viewport, double precedingRight, double precedingSpeed, double nextSpeed, double gap)
    {
        if (precedingRight + gap > viewport) return false;
        if (nextSpeed <= precedingSpeed || precedingRight <= 0) return true;
        return (viewport - gap) / nextSpeed >= precedingRight / precedingSpeed;
    }
}
