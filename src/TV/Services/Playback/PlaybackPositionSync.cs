namespace TV.Services.Playback;

internal readonly record struct PlaybackSeek(long TargetMs, long Generation);

/// <summary>Waits for a real clock sample from the new position after libvlc_media_player_set_time.</summary>
internal sealed class PlaybackPositionSync
{
    private const long SettleTimeoutMs = 2600;
    private long _targetMs;
    private long _beforeMs;
    private long _startedAtMs;
    private bool _waiting;

    internal void Reset() => _waiting = false;

    internal void Begin(long targetMs, long beforeMs, long nowMs)
    {
        _targetMs = targetMs;
        _beforeMs = beforeMs;
        _startedAtMs = nowMs;
        _waiting = true;
    }

    internal bool AwaitingPosition(long reportedMs, bool ready, float rate, long nowMs)
    {
        if (!_waiting) return false;
        var elapsed = Math.Max(0, nowMs - _startedAtMs);
        if (elapsed >= SettleTimeoutMs)
        {
            _waiting = false;
            return false;
        }

        if (!ready || reportedMs < 0) return true;
        // Leave room for target/keyframe and native reporting granularity, but reject the old clock.
        var lead = 500 + elapsed * Math.Clamp((double)rate, 0, 4);
        if (reportedMs >= _targetMs - 500 && reportedMs <= _targetMs + lead &&
            (Math.Abs(_beforeMs - _targetMs) <= 500 || Math.Abs(reportedMs - _targetMs) < Math.Abs(reportedMs - _beforeMs)))
            _waiting = false;
        return _waiting;
    }
}
