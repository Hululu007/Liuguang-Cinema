using LibVLCSharp.Shared;

namespace TV.Services.Playback;

internal enum PlaybackRecoveryReason
{
    OpenFailure,
    MediaError,
    PrematureEnd,
    StalledClock,
    DecoderFailure
}

internal sealed class PlaybackRecoveryPolicy
{
    private const int MaxAttempts = 5;
    private const long StallTimeMs = 12_000;
    private const long StablePlaybackTimeMs = 15_000;
    private long _retryAfterMs;
    private long _mediaGeneration = -1;
    private long _lastTimeMs = -1;
    private long _lastProgressAtMs;
    private long _healthySinceMs;

    internal int Attempts { get; private set; }
    internal bool IsExhausted => Attempts >= MaxAttempts;

    internal void Reset(long nowMs)
    {
        Attempts = 0;
        _retryAfterMs = 0;
        RestartClock(nowMs);
    }

    internal void RestartClock(long nowMs)
    {
        _mediaGeneration = -1;
        _lastTimeMs = -1;
        _lastProgressAtMs = nowMs;
        _healthySinceMs = 0;
    }

    internal bool ObserveStall(PlayerSnapshot snapshot, long nowMs, bool seekingOrPaused)
    {
        if (_mediaGeneration != snapshot.MediaGeneration || seekingOrPaused || snapshot.State == VLCState.Paused)
        {
            _mediaGeneration = snapshot.MediaGeneration;
            _lastTimeMs = snapshot.TimeMs;
            _lastProgressAtMs = nowMs;
            _healthySinceMs = 0;
            return false;
        }
        if (snapshot.State == VLCState.Playing && !snapshot.PositionPending &&
            Math.Abs(snapshot.TimeMs - _lastTimeMs) >= 40)
        {
            // The recovery budget returns only after sustained forward playback.
            if (_healthySinceMs == 0 || snapshot.TimeMs < _lastTimeMs || nowMs - _lastProgressAtMs > 2500)
                _healthySinceMs = nowMs;
            if (Attempts > 0 && nowMs - _healthySinceMs >= StablePlaybackTimeMs)
            {
                Attempts = 0;
                _retryAfterMs = 0;
            }
            _lastTimeMs = snapshot.TimeMs;
            _lastProgressAtMs = nowMs;
            return false;
        }
        if (nowMs - _lastProgressAtMs > 2500) _healthySinceMs = 0;
        return nowMs - _lastProgressAtMs >= StallTimeMs &&
            snapshot.State is VLCState.Playing or VLCState.Buffering or VLCState.Opening;
    }

    internal bool TryBeginAttempt(long nowMs)
    {
        if (IsExhausted || nowMs < _retryAfterMs) return false;
        Attempts++;
        _retryAfterMs = nowMs + (Attempts switch { 1 => 2000, 2 => 4000, 3 => 8000, 4 => 16_000, _ => 30_000 });
        return true;
    }

    internal static bool IsPrematureEnd(long confirmedPositionMs, long durationMs) =>
        durationMs > 30_000 && confirmedPositionMs < durationMs - 4000;
}
