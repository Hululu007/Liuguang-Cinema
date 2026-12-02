using System.Diagnostics;

namespace TV.Services.Playback;

internal readonly record struct DanmakuMotion(long Timestamp, double From, double To, double DurationSeconds)
{
    internal double Elapsed(long now) => Math.Max(0, Stopwatch.GetElapsedTime(Timestamp, now).TotalSeconds);

    internal double At(long now) =>
        DurationSeconds > 0 ? From + (To - From) * Math.Min(1, Elapsed(now) / DurationSeconds) : To;
}

/// <summary>Interpolates sparse observations of the media clock, in media seconds.</summary>
internal sealed class DanmakuClock
{
    private const double PredictionWindow = 0.55;
    private double _sample;
    private long _sampleStamp;
    private double _rate = 1;

    internal bool Initialized { get; private set; }
    internal bool Running { get; private set; }
    internal double Time { get; private set; }
    internal double Rate => _rate;
    internal DanmakuMotion Motion { get; private set; }

    internal void Reset()
    {
        Initialized = false;
        Running = false;
        Time = 0;
        Motion = default;
    }

    internal void Hold()
    {
        Running = false;
        Motion = new(0, Time, Time, 0);
    }

    // Returns true when the frame needs to be rebuilt around a new position.
    internal bool Sync(double media, long stamp, double rate, bool running, long now)
    {
        if (!double.IsFinite(media) || media < 0) return false;
        stamp = stamp <= 0 || stamp > now ? now : stamp;
        rate = double.IsFinite(rate) && rate > 0 ? rate : 1;

        var sampleAge = Initialized ? Stopwatch.GetElapsedTime(_sampleStamp, stamp).TotalSeconds : 0;
        if (Initialized && sampleAge < 0) return false;
        Step(now);
        var rawDelta = media - _sample;
        var discontinuity = !Initialized || rawDelta < -1.25 ||
            rawDelta > 1.5 + sampleAge * Math.Max(rate, _rate);
        var changedRate = Math.Abs(rate - _rate) > 0.001;
        var shouldPlan = discontinuity || rawDelta > 0.004 || running != Running || changedRate;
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
        _rate = rate;
        Running = running;
        if (shouldPlan)
        {
            if (!running) Hold();
            else
            {
                var target = _sample + Math.Clamp(Stopwatch.GetElapsedTime(_sampleStamp, now).TotalSeconds, 0, PredictionWindow) * _rate;
                if (target - Time > 0.85)
                {
                    Time = target;
                    discontinuity = true;
                }
                var speed = _rate * Math.Clamp(1 + (target - Time) * 2, 0, 1.5);
                var room = Math.Max(0, _sample + PredictionWindow * _rate + 0.04 - Time);
                var seconds = speed > 0 ? Math.Min(PredictionWindow, room / speed) : 0;
                Motion = new(now, Time, Time + speed * seconds, seconds);
            }
        }
        return discontinuity;
    }

    internal void Step(long now)
    {
        if (Running) Time = Math.Max(Time, Motion.At(now));
    }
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
