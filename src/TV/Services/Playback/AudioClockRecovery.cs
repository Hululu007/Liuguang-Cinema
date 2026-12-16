namespace TV.Services.Playback;

internal enum AudioRepair { None, Realign, Reopen }

internal readonly record struct AudioClockSample(long Media, long Controls, long Late, long Flush, long Silence, long Drift);

// Sample counters on the native queue, decide on the UI tick. Do not call VLC from a log callback.
// Requests are proposals only. A superseded proposal must not spend a recovery attempt.
internal sealed class AudioClockRecovery
{
    private AudioClockSample _last, _baseline;
    private long _lastTick, _firstLoss, _lastLoss, _coolUntil, _healthySince;
    private int _lossSamples, _realignments, _resetBursts;
    private long _firstReset;
    private bool _aligned, _reopened;

    internal void Reset()
    {
        _last = _baseline = default;
        _lastTick = _firstLoss = _lastLoss = _coolUntil = _healthySince = 0;
        _lossSamples = _realignments = _resetBursts = 0;
        _firstReset = 0;
        _aligned = _reopened = false;
    }

    internal AudioRepair Observe(long now, AudioClockSample sample, bool ready, bool split = false)
    {
        var previous = _last;
        var separated = _lastTick == 0 || now <= _lastTick || now - _lastTick > 1000 ||
            sample.Media != previous.Media || sample.Controls != previous.Controls ||
            sample.Late < previous.Late || sample.Flush < previous.Flush ||
            sample.Drift < previous.Drift || sample.Silence < previous.Silence;
        _last = sample;
        _lastTick = now;
        if (!ready || separated || now < _coolUntil)
        {
            _lossSamples = 0;
            _healthySince = 0;
            return AudioRepair.None;
        }

        // One dropped group after a seek, a single resample or silence for a reconnect are not faults.
        if (sample.Late == previous.Late && sample.Flush == previous.Flush && sample.Silence == previous.Silence)
        {
            if (_healthySince == 0) _healthySince = now;
            if (now - _healthySince >= 120_000) _aligned = false;
            return AudioRepair.None;
        }

        _healthySince = 0;
        if (_lossSamples == 0 || now - _lastLoss > 750)
        {
            _firstLoss = now;
            _baseline = previous;
            _lossSamples = _resetBursts = 0;
        }
        _lastLoss = now;
        _lossSamples++;
        bool resetAgain = sample.Flush > previous.Flush && sample.Late > previous.Late;
        if (resetAgain && _resetBursts++ == 0) _firstReset = now;
        var duration = now - _firstLoss;
        var dropped = sample.Late - _baseline.Late;
        var resets = sample.Flush - _baseline.Flush;
        var oscillation = resets >= 4 && (sample.Drift - _baseline.Drift >= 4 || sample.Silence - _baseline.Silence >= 4);
        if (_lossSamples < 4 || duration < 1000 || !(dropped >= 12 || oscillation)) return AudioRepair.None;

        // A split input stuck in a continual flush/resample loop can stay
        // broken across a same-time seek. Recreate its output once, but only
        // after seeing paired drops and flushes in multiple distinct ticks.
        if (split && !_aligned && !_reopened && resetAgain && _resetBursts >= 4 &&
            now - _firstReset >= 750 && dropped >= 24 && resets >= 12 && sample.Drift - _baseline.Drift >= 8)
            return AudioRepair.Reopen;
        if (!_aligned && _realignments < 3) return AudioRepair.Realign;
        // Require fresh sustained evidence after settling. Reopening is disruptive, so at most once per load.
        return _aligned && !_reopened && duration >= 2000 && (dropped >= 24 || oscillation && resets >= 8)
            ? AudioRepair.Reopen : AudioRepair.None;
    }

    internal void Complete(long now, AudioRepair repair, bool applied, bool failed = false)
    {
        _lossSamples = 0;
        _healthySince = 0;
        _coolUntil = now + (applied || failed ? 6500 : 1000);
        // A veto (stale user intent or obsolete snapshot) is cheap and retryable. A native
        // failure may have already torn the input down. Bound both stages even on exceptions.
        if (!applied && !failed) return;
        _aligned = true;
        if (repair == AudioRepair.Realign) _realignments++;
        if (repair == AudioRepair.Reopen) _reopened = true;
    }
}
