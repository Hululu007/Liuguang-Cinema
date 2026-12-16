namespace TV.Services.Playback;

internal readonly record struct PlaybackSeek(long TargetMs, long Generation, long ExpiresAtMs = 0);

/// <summary>Waits for a real clock sample from the new position after libvlc_media_player_set_time.</summary>
internal sealed class PlaybackPositionSync
{
    internal const long DefaultSettleTimeoutMs = 2600;
    internal const long RemoteSeekSettleTimeoutMs = 7500;
    internal const long RemoteResumeSettleTimeoutMs = 9500;
    private long _targetMs;
    private long _beforeMs;
    private long _startedAtMs;
    private long _settleTimeoutMs = DefaultSettleTimeoutMs;
    private bool _waiting;
    private Task? _destination;

    internal void Reset()
    {
        _waiting = false;
        _destination = null;
    }

    internal void Begin(long targetMs, long beforeMs, long nowMs, long settleTimeoutMs = DefaultSettleTimeoutMs, Task? destination = null)
    {
        _destination = destination;
        _targetMs = targetMs;
        _beforeMs = beforeMs;
        _startedAtMs = nowMs;
        _settleTimeoutMs = Math.Max(1500, settleTimeoutMs);
        _waiting = true;
    }

    internal bool AwaitingPosition(long reportedMs, bool ready, float rate, long nowMs)
    {
        if (!_waiting) return false;
        var elapsed = Math.Max(0, nowMs - _startedAtMs);
        if (elapsed >= _settleTimeoutMs)
        {
            Reset();
            return false;
        }

        // Native time may already equal the destination while the old
        // playlist is still being read. Don't advance history on that clock.
        // A fully resident native seek needs no GET, so cap the extra wait.
        if (elapsed < 2600 && _destination is { IsCompleted: false }) return true;
        _destination = null;
        if (!ready || reportedMs < 0) return true;
        // Leave room for keyframe landing before target and native reporting granularity, while rejecting the old clock.
        var backTolerance = Math.Min(2500L, Math.Max(500L, Math.Abs(_beforeMs - _targetMs) / 2));
        var lead = Math.Min(15_000.0, 500 + elapsed * Math.Clamp((double)rate, 0, 4));
        var shortSeek = Math.Abs(_beforeMs - _targetMs) <= 500;
        var movedToTarget = shortSeek
            ? (Math.Abs(reportedMs - _beforeMs) > 20 || Math.Abs(reportedMs - _targetMs) <= 80 || elapsed >= 250)
            : Math.Abs(reportedMs - _targetMs) < Math.Abs(reportedMs - _beforeMs);
        if (reportedMs >= _targetMs - backTolerance && reportedMs <= _targetMs + lead && movedToTarget)
            _waiting = false;
        return _waiting;
    }
}
