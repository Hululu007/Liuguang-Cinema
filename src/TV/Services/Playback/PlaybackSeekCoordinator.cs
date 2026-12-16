using System.Diagnostics;
using LibVLCSharp.Shared;

namespace TV.Services.Playback;

/// <summary>
/// Pure, deterministic state machine governing seek target locking, slider snap-back prevention,
/// pause/play intent stability across transient seek buffering, and non-invasive stall detection.
/// Eliminates pause/play oscillation loops and backward-seek false stall triggers.
/// </summary>
internal sealed class PlaybackSeekCoordinator
{
    private const long SeekCommitWindowMs = 2600;
    private const long SeekMatchToleranceMs = 2500;
    private const long PostSeekStallGraceMs = 4500;
    private const long BufferingIndicatorDelayMs = 220;
    private const long PauseIntentOverrideMs = 900;

    private bool _isDragging;
    private bool _manualPaused;
    private bool _hasPlayedMedia;
    private bool _pauseOverrideActive;
    private bool _pauseDesiredPlaying;
    private long _pauseOverrideUntilMs;

    private bool _seekLockActive;
    private long _seekTargetMs;
    private long _seekGeneration;
    private long _seekCommittedAtMs;
    private long _seekLockUntilMs;
    private long _postSeekGraceUntilMs;
    private long _bufferingStartedMs = -1;

    private long _lastProgressMs = -1;
    private long _lastProgressAtMs;
    private int _rollingStallCount;
    private long _rollingStallWindowStartMs;
    private bool _stallCountedForCurrentBuffering;

    public bool IsDragging => _isDragging;
    public bool ManualPaused => _manualPaused;
    public long ActiveSeekTargetMs => _seekLockActive ? _seekTargetMs : -1;
    public bool IsInSeekGracePeriod(long nowMs) => _isDragging || nowMs < _postSeekGraceUntilMs;

    public void Reset(long nowMs, long startPositionMs = 0, bool paused = false, long lockWindowMs = SeekCommitWindowMs, long currentSeekGeneration = 0)
    {
        var effectiveLock = Math.Max(SeekCommitWindowMs, lockWindowMs);
        _isDragging = false;
        _manualPaused = paused;
        _hasPlayedMedia = false;
        _pauseOverrideActive = false;
        _pauseDesiredPlaying = false;
        _pauseOverrideUntilMs = 0;
        _seekLockActive = startPositionMs > 0;
        _seekTargetMs = Math.Max(0, startPositionMs);
        _seekGeneration = Math.Max(0, currentSeekGeneration);
        _seekCommittedAtMs = nowMs;
        _seekLockUntilMs = startPositionMs > 0 ? nowMs + effectiveLock : 0;
        _postSeekGraceUntilMs = nowMs + Math.Max(PostSeekStallGraceMs, effectiveLock);
        _bufferingStartedMs = -1;
        _lastProgressMs = Math.Max(0, startPositionMs);
        _lastProgressAtMs = nowMs;
        _rollingStallCount = 0;
        _rollingStallWindowStartMs = 0;
        _stallCountedForCurrentBuffering = false;
    }

    public void SyncPauseIntent(bool paused)
    {
        _manualPaused = paused;
        _pauseOverrideActive = false;
        if (!paused) _lastProgressAtMs = NowMs();
    }

    public void BeginDrag() => _isDragging = true;
    public void CancelDrag() => _isDragging = false;

    public long CommitSeek(long targetMs, long durationMs, long seekGeneration, long nowMs, long lockWindowMs = SeekCommitWindowMs)
    {
        var effectiveLock = Math.Max(SeekCommitWindowMs, lockWindowMs);
        _isDragging = false;
        var clamped = durationMs > 0 ? Math.Clamp(targetMs, 0, durationMs) : Math.Max(0, targetMs);
        _seekLockActive = true;
        _seekTargetMs = clamped;
        _seekGeneration = seekGeneration;
        _seekCommittedAtMs = nowMs;
        _seekLockUntilMs = nowMs + effectiveLock;
        _postSeekGraceUntilMs = nowMs + Math.Max(PostSeekStallGraceMs, effectiveLock);
        // Reset progress baseline immediately so backward seeks NEVER look like a stall!
        _lastProgressMs = clamped;
        _lastProgressAtMs = nowMs;
        _stallCountedForCurrentBuffering = false;
        _bufferingStartedMs = -1;
        return clamped;
    }

    public long ComputeRelativeSeekTarget(double deltaSeconds, long snapshotTimeMs, long durationMs, long nowMs)
    {
        var baseTime = _seekLockActive && nowMs < _seekLockUntilMs ? _seekTargetMs : snapshotTimeMs;
        var target = baseTime + (long)Math.Round(deltaSeconds * 1000.0);
        return durationMs > 0 ? Math.Clamp(target, 0, durationMs) : Math.Max(0, target);
    }

    public bool TogglePause(bool currentDisplayedPlaying, long nowMs)
    {
        var desiredPlaying = !currentDisplayedPlaying;
        _manualPaused = !desiredPlaying;
        _pauseDesiredPlaying = desiredPlaying;
        _pauseOverrideActive = true;
        _pauseOverrideUntilMs = nowMs + PauseIntentOverrideMs;
        if (desiredPlaying)
        {
            _lastProgressAtMs = nowMs;
            _postSeekGraceUntilMs = Math.Max(_postSeekGraceUntilMs, nowMs + 2500);
            _stallCountedForCurrentBuffering = false;
        }
        return desiredPlaying;
    }

    public readonly record struct TickDecision(
        bool EffectivePlaying,
        bool ShowBuffering,
        long DisplayPositionMs,
        bool ShouldUpdatePosition,
        int StallEventsInWindow = 0);

    public TickDecision EvaluateTick(PlayerSnapshot snapshot, long currentUiPositionMs, long nowMs, bool isLocalFile)
    {
        if (snapshot.State == VLCState.Playing)
            _hasPlayedMedia = true;

        // 1. Resolve logical playing state — NEVER flicker Paused during transient Buffering/Opening when user did not pause!
        var effectivePlaying = snapshot.IsPlaying;
        // A blocked HTTP read can keep reporting Playing well after SetPause.
        // Keep the next tap a resume until the user (or cast controller) changes intent.
        if (_manualPaused)
        {
            _pauseOverrideActive = false;
            effectivePlaying = false;
        }
        else if (_pauseOverrideActive)
        {
            if (snapshot.IsPlaying == _pauseDesiredPlaying || nowMs >= _pauseOverrideUntilMs)
                _pauseOverrideActive = false;
            else
                effectivePlaying = _pauseDesiredPlaying;
        }
        else if (_hasPlayedMedia &&
            (snapshot.State is VLCState.Buffering or VLCState.Opening ||
             _seekLockActive && snapshot.PositionPending && snapshot.State == VLCState.Paused))
        {
            effectivePlaying = true;
        }

        // 2. Resolve display position without snap-back during drag or seek commit settle window
        long displayPos = currentUiPositionMs;
        var shouldUpdatePos = false;
        if (!_isDragging)
        {
            if (_seekLockActive)
            {
                var generationCaughtUp = snapshot.SeekGeneration >= _seekGeneration;
                // Scale forward landing tolerance with playback speed so 1.5x-2.0x seeks never stay locked
                // after PlaybackPositionSync has already settled on the new clock.
                var effectiveRate = snapshot.Rate is > 1f and <= 4f ? snapshot.Rate : 1f;
                var elapsedSinceCommit = Math.Max(0, nowMs - _seekCommittedAtMs);
                var forwardToleranceMs = Math.Max(SeekMatchToleranceMs,
                    (long)Math.Round(SeekMatchToleranceMs + elapsedSinceCommit * effectiveRate));
                var nearTarget = snapshot.TimeMs >= _seekTargetMs - SeekMatchToleranceMs &&
                                 snapshot.TimeMs <= _seekTargetMs + forwardToleranceMs;
                if ((generationCaughtUp && nearTarget && !snapshot.PositionPending && snapshot.State is VLCState.Playing or VLCState.Paused) ||
                    nowMs >= _seekLockUntilMs && !snapshot.PositionPending)
                {
                    _seekLockActive = false;
                    displayPos = snapshot.TimeMs;
                    shouldUpdatePos = true;
                }
                else
                {
                    displayPos = _seekTargetMs;
                    shouldUpdatePos = false;
                }
            }
            else
            {
                displayPos = snapshot.PositionPending ? currentUiPositionMs : snapshot.TimeMs;
                shouldUpdatePos = !snapshot.PositionPending;
            }
        }

        // 3. Detect BOTH explicit VLC Buffering AND silent HTTP mid-segment starvation
        //    (LibVLC 3.x often stays VLCState.Playing while TimeMs freezes completely during HTTP stalls!).
        var stalledWhilePlaying = false;
        if (_hasPlayedMedia && !_manualPaused && !_isDragging && !isLocalFile && !snapshot.PositionPending &&
            snapshot.State == VLCState.Playing)
        {
            if (Math.Abs(snapshot.TimeMs - _lastProgressMs) > 40)
            {
                _lastProgressMs = snapshot.TimeMs;
                _lastProgressAtMs = nowMs;
                _stallCountedForCurrentBuffering = false;
            }
            else if (snapshot.LengthMs > 0 && nowMs >= _postSeekGraceUntilMs && nowMs - _lastProgressAtMs >= 1800)
            {
                stalledWhilePlaying = true;
            }
        }

        // 4. Debounce buffering indicator slightly after seeks so fast cached seeks don't flash a spinner
        var rawBuffering = snapshot.State is VLCState.Opening or VLCState.Buffering || stalledWhilePlaying;
        bool showBuffering;
        if (rawBuffering)
        {
            if (_bufferingStartedMs < 0) _bufferingStartedMs = nowMs;
            showBuffering = !_hasPlayedMedia || stalledWhilePlaying || (nowMs - _bufferingStartedMs >= BufferingIndicatorDelayMs);
        }
        else
        {
            _bufferingStartedMs = -1;
            showBuffering = false;
        }

        // 5. Non-invasive stall telemetry (fed to unified AdaptivePlaybackController; NEVER forces SetPause!)
        if (_rollingStallWindowStartMs > 0 && nowMs - _rollingStallWindowStartMs > 60_000)
        {
            _rollingStallCount = 0;
            _rollingStallWindowStartMs = 0;
        }
        if (_hasPlayedMedia && !_manualPaused && !_isDragging && !isLocalFile &&
            (snapshot.State == VLCState.Buffering || stalledWhilePlaying) &&
            nowMs >= _postSeekGraceUntilMs &&
            nowMs - _lastProgressAtMs >= 3500 &&
            !_stallCountedForCurrentBuffering)
        {
            _stallCountedForCurrentBuffering = true;
            if (_rollingStallWindowStartMs == 0 || nowMs - _rollingStallWindowStartMs > 60_000)
            {
                _rollingStallCount = 1;
                _rollingStallWindowStartMs = nowMs;
            }
            else
            {
                _rollingStallCount++;
            }
        }

        return new TickDecision(effectivePlaying, showBuffering, displayPos, shouldUpdatePos, _rollingStallCount);
    }

    public static long NowMs() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;
}
