using TV.Models;

namespace TV.Services.Playback;

// Once per second, measure only this process. Leave the decoder and selected
// rendition alone. Background previews and optional sharpening yield first.
internal sealed class PlaybackCpuBudget
{
    private long _at = -1;
    private double _previousCpuMs;
    private int _busySamples;
    private int _coolSamples;
    internal bool Busy { get; private set; }

    internal void Observe(long now, double cpuMs, int processors, bool playing)
    {
        var elapsed = now - _at;
        var usage = (cpuMs - _previousCpuMs) / Math.Max(1, elapsed) / Math.Max(1, processors);
        if (_at < 0 || elapsed is < 500 or > 3000 || !playing || !double.IsFinite(usage) || usage < 0)
        {
            _busySamples = _coolSamples = 0;
            Busy = false;
        }
        else
        {
            _busySamples = usage >= 0.75 ? Math.Min(2, _busySamples + 1) : 0;
            _coolSamples = usage < 0.55 ? Math.Min(4, _coolSamples + 1) : 0;
            if (_busySamples >= 2) Busy = true;
            else if (_coolSamples >= 4) Busy = false;
        }
        _at = now;
        _previousCpuMs = cpuMs;
    }
}

internal enum AdaptiveNoticeKind
{
    BitrateLowered,
    QualityLowered,
    QualityRestored
}

internal static class AdaptiveQualityLadder
{
    // Network budget is per wall second. The manifest describes bits per media second.
    internal static long? LowerBitrate(IReadOnlyList<long>? rates, long current, double budgetBytes = 0)
    {
        if (rates is not { Count: > 1 } || current <= 0) return null;
        var limit = double.IsFinite(budgetBytes) && budgetBytes > 0 ? budgetBytes * 8 : double.MaxValue;
        long best = 0, lowest = long.MaxValue;
        foreach (var rate in rates)
        {
            if (rate <= 0 || rate >= current * 0.90) continue;
            lowest = Math.Min(lowest, rate);
            if (rate <= limit) best = Math.Max(best, rate);
        }
        return best > 0 ? best : lowest < long.MaxValue ? lowest : null;
    }

    internal static IReadOnlyList<QualityOption> Order(IEnumerable<QualityOption> options) =>
        options.Where(option => option.IsSpecific && option.Height > 0 && option.IsAvailable)
            .Distinct()
            .OrderByDescending(option => option.Height)
            .ThenByDescending(option => option.FrameRate ?? 0)
            .ThenByDescending(option => option.BandwidthBps ?? 0)
            .ThenByDescending(option => option.ProviderId ?? 0)
            .ToArray();

    internal static (QualityOption? Option, bool SameResolution) FindNextLower(
        IReadOnlyList<QualityOption> ladder, QualityOption? current, int fallbackHeight)
    {
        if (ladder.Count == 0) return default;
        var currentIndex = -1;
        if (current is { IsSpecific: true })
        {
            for (var i = 0; i < ladder.Count; i++)
            {
                if (ladder[i] == current ||
                    current.ProviderId.HasValue && ladder[i].ProviderId == current.ProviderId)
                {
                    currentIndex = i;
                    break;
                }
            }
        }
        if (currentIndex < 0 && fallbackHeight > 0)
        {
            for (var i = 0; i < ladder.Count; i++)
            {
                if (ladder[i].Height == fallbackHeight)
                {
                    currentIndex = i;
                    break;
                }
            }
        }
        if (currentIndex < 0)
        {
            var lowerIndex = -1;
            for (var i = 0; i < ladder.Count; i++)
            {
                if (ladder[i].Height >= fallbackHeight) continue;
                lowerIndex = i;
                break;
            }
            if (lowerIndex < 0) return default;
            var lower = ladder[lowerIndex];
            return (lower, lowerIndex > 0 && lower.Height == ladder[lowerIndex - 1].Height);
        }
        if (currentIndex + 1 >= ladder.Count) return default;
        var next = ladder[currentIndex + 1];
        return (next, next.Height == ladder[currentIndex].Height);
    }

    internal static (QualityOption? Option, bool SameResolution) FindNextHigher(
        IReadOnlyList<QualityOption> ladder, QualityOption? current)
    {
        if (ladder.Count == 0 || current is not { IsSpecific: true }) return default;
        for (var i = 0; i < ladder.Count; i++)
        {
            if (ladder[i] == current ||
                current.ProviderId.HasValue && ladder[i].ProviderId == current.ProviderId)
            {
                if (i == 0) return default;
                var next = ladder[i - 1];
                return (next, next.Height == ladder[i].Height);
            }
        }
        return default;
    }

    internal static string FormatNotice(AdaptiveNoticeKind kind, QualityOption target, long? newCapBps, long? previousCapBps) =>
        kind switch
        {
            AdaptiveNoticeKind.BitrateLowered when newCapBps is > 0 =>
                $"网络波动 · 已平滑降码率（{newCapBps.Value / 1_000_000.0:0.#} Mbps）保持流畅",
            AdaptiveNoticeKind.BitrateLowered =>
                $"网络波动 · 已切换至 {target.Name} 保持流畅",
            AdaptiveNoticeKind.QualityLowered =>
                $"网络持续波动 · 已平滑切换至 {target.Name}",
            AdaptiveNoticeKind.QualityRestored when newCapBps is null && previousCapBps is > 0 =>
                "网络已稳定 · 码率已恢复原画标准",
            AdaptiveNoticeKind.QualityRestored =>
                $"网络已稳定 · 画质已恢复至 {target.Name}",
            _ => $"已切换至 {target.Name}"
        };
}

internal readonly record struct ThroughputSample(
    double BytesPerSecond,
    double Stability,
    double AverageRttMs = 0,
    bool IsStale = false);

/// <summary>
/// Weak-network resilient throughput estimator combining a sliding-window harmonic mean
/// (immune to short cache-hit bursts) with an asymmetric EWMA (fast-drop on congestion,
/// conservative rise on recovery) and staleness decay when upstream stalls silently.
/// </summary>
internal sealed class NetworkThroughputMeter
{
    private const int WindowCapacity = 16;
    private readonly object _sync = new();
    private readonly double[] _window = new double[WindowCapacity];
    private readonly double[] _windowWeights = new double[WindowCapacity];
    private int _windowCount;
    private int _windowCursor;
    private double _ewmaBytesPerSecond;
    private double _variance;
    private double _averageRttMs;
    private long _lastSampleTickMs;

    internal void Record(long bytes, TimeSpan elapsed) => Record(bytes, elapsed, Environment.TickCount64);

    internal void Record(long bytes, TimeSpan elapsed, long nowMs)
    {
        if (bytes <= 0 || elapsed <= TimeSpan.Zero) return;
        // Clamp micro-duration spikes (<4ms) so local TCP socket buffer copies never fabricate 500 MB/s bursts.
        var effectiveSeconds = Math.Max(elapsed.TotalSeconds, 0.004);
        var sample = bytes / effectiveSeconds;
        if (!double.IsFinite(sample) || sample <= 0) return;

        lock (_sync)
        {
            _lastSampleTickMs = nowMs;
            _window[_windowCursor] = sample;
            _windowWeights[_windowCursor] = bytes;
            _windowCursor = (_windowCursor + 1) % WindowCapacity;
            if (_windowCount < WindowCapacity) _windowCount++;

            if (_ewmaBytesPerSecond <= 0)
            {
                _ewmaBytesPerSecond = sample;
                return;
            }

            // Byte-weighted asymmetric winsorized EWMA: full weight for media chunks (>= 256 KB),
            // damped for tiny API/manifest probes so small transfers or cache bursts cannot distort EWMA or stability.
            var sizeFactor = Math.Clamp(bytes / (256.0 * 1024.0), 0.15, 1.0);
            var alpha = (sample < _ewmaBytesPerSecond ? 0.28 : 0.16) * sizeFactor;
            var boundedSample = sample > _ewmaBytesPerSecond ? Math.Min(sample, _ewmaBytesPerSecond * 3.0) : sample;
            var difference = boundedSample - _ewmaBytesPerSecond;
            _ewmaBytesPerSecond = Math.Max(1, _ewmaBytesPerSecond + difference * alpha);

            var relative = Math.Clamp((boundedSample - _ewmaBytesPerSecond) / Math.Max(1, _ewmaBytesPerSecond), -3.0, 3.0);
            _variance += (relative * relative - _variance) * (0.18 * sizeFactor);
        }
    }

    internal void RecordLatency(TimeSpan rtt)
    {
        var ms = rtt.TotalMilliseconds;
        if (!double.IsFinite(ms) || ms <= 0 || ms > 30_000) return;
        lock (_sync)
        {
            _averageRttMs = _averageRttMs <= 0 ? ms : _averageRttMs * 0.8 + ms * 0.2;
        }
    }

    internal void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_window);
            Array.Clear(_windowWeights);
            _windowCount = 0;
            _windowCursor = 0;
            _ewmaBytesPerSecond = 0;
            _variance = 0;
            _averageRttMs = 0;
            _lastSampleTickMs = 0;
        }
    }

    internal ThroughputSample Snapshot() => Snapshot(Environment.TickCount64);

    internal ThroughputSample Snapshot(long nowMs)
    {
        lock (_sync)
        {
            if (_windowCount == 0 || _ewmaBytesPerSecond <= 0)
                return new(0, 0, _averageRttMs, IsStale: true);

            // Byte-weighted harmonic mean equals total bytes / total transfer time, so tiny API probes
            // cannot distort the media throughput estimate merely by occupying most window slots.
            var invSum = 0d;
            var weightSum = 0d;
            for (var i = 0; i < _windowCount; i++)
            {
                var weight = _windowWeights[i];
                if (weight <= 0) continue;
                weightSum += weight;
                invSum += weight / Math.Max(1.0, _window[i]);
            }
            var harmonic = weightSum / Math.Max(1e-9, invSum);

            // Blend harmonic mean (65%) with asymmetric EWMA (35%), capped by EWMA to stay conservative under spikes.
            var estimate = Math.Min(_ewmaBytesPerSecond * 1.15, harmonic * 0.65 + _ewmaBytesPerSecond * 0.35);

            // Decay stale throughput if upstream has delivered zero bytes for >12 seconds.
            var idleMs = _lastSampleTickMs > 0 ? Math.Max(0, nowMs - _lastSampleTickMs) : 0;
            var isStale = idleMs > 12_000;
            if (isStale)
            {
                var decay = Math.Pow(0.5, (idleMs - 12_000) / 15_000.0);
                estimate = Math.Max(1, estimate * Math.Clamp(decay, 0.15, 1.0));
            }

            var stability = 1.0 / (1.0 + Math.Sqrt(Math.Max(0, _variance)));
            if (_averageRttMs > 400)
                stability *= Math.Clamp(1.0 - (_averageRttMs - 400) / 2500.0, 0.55, 1.0);

            return new(estimate, Math.Clamp(stability, 0, 1), _averageRttMs, isStale);
        }
    }
}

internal enum AdaptiveAction
{
    Maintain = 0,
    ProtectBuffer = 1,
    LowerBitrate = 2,
    LowerQuality = 3,
    RaiseQuality = 4
}

internal readonly record struct AdaptivePlaybackSample(
    double BytesPerSecond,
    double Stability,
    double BufferedSeconds,
    bool IsBuffering,
    bool IsPlaying,
    bool HasPlayed,
    bool IsAutomatic,
    bool HasLowerQuality,
    bool HasHigherQuality,
    double FrameCostMs,
    double FrameBudgetMs,
    long NowMs,
    double StreamBitrateBytesPerSec = 0,
    double NextHigherBitrateBytesPerSec = 0,
    bool HasSameResolutionLowerBitrate = false,
    int StallEventsInWindow = 0,
    double AverageRttMs = 0,
    double PlaybackRate = 1,
    bool ThroughputStale = false);

internal readonly record struct AdaptivePlaybackDecision(
    double TargetBytesPerSecond,
    double TargetBufferSeconds,
    double EnhancementScale,
    bool SuggestLowerQuality,
    bool SuggestRaiseQuality,
    AdaptiveAction Action = AdaptiveAction.Maintain,
    int RecommendedConcurrency = 2,
    bool PreferSameResolutionLowerBitrate = false);

/// <summary>
/// Unified state machine coupling Stepless Bitrate Regulation (无极码率调节) and Automatic Quality Selection (自动画质).
/// Quality-preservation redline:
/// 1. First shields playback via adaptive buffer expansion &amp; sequential priority prefetch (zero quality loss).
/// 2. Under sustained congestion, steps down within the same resolution (lower bitrate/fps) before reducing resolution.
/// 3. Enforces asymmetric hysteresis + bounce-back penalty backoff so weak fluctuating links NEVER oscillate.
/// </summary>
internal sealed class AdaptivePlaybackController
{
    private const long BaseDowngradeCooldownMs = 45_000;
    private const long BaseUpgradeCooldownMs = 90_000;
    private const long BaseUpgradeStableWindowMs = 60_000;
    private const long BounceWindowMs = 150_000;

    private double _enhancementScale = 1;
    private double _lastBufferedSeconds = -1;
    private long _lastEvaluateMs = -1;
    private double _bufferDrainVelocity; // seconds of buffer gained/lost per wall second
    private long _bufferingSinceMs = -1;
    private long _deficitSinceMs = -1;
    private long _stableSinceMs = -1;
    private long _downgradeCooldownUntilMs;
    private long _upgradeCooldownUntilMs;
    private long _lastUpgradeMs = -1;
    private int _oscillationPenaltyLevel; // 0..3: increases required stability window & headroom after bounce-back
    private int _lastProcessedStallCount;

    internal int OscillationPenaltyLevel => _oscillationPenaltyLevel;
    internal bool IsWeakNetworkActive { get; private set; }
    internal PlaybackCpuBudget CpuBudget { get; } = new();

    internal double UpdateEnhancement(double cost, double budget, bool audioPressure)
    {
        if (audioPressure) return _enhancementScale = 0;
        if (CpuBudget.Busy) _enhancementScale = Math.Min(0.60, _enhancementScale);
        if (!double.IsFinite(cost) || !double.IsFinite(budget) || cost <= 0 || budget <= 0) return _enhancementScale;
        var ratio = cost / budget;
        if (ratio > 1.35) _enhancementScale = 0;
        else if (ratio > 1.02) _enhancementScale = Math.Min(_enhancementScale, 0.60);
        else if (ratio < 0.75) _enhancementScale = Math.Min(CpuBudget.Busy ? 0.60 : 1, _enhancementScale + 0.04);
        return _enhancementScale;
    }

    internal AdaptivePlaybackDecision Evaluate(in AdaptivePlaybackSample sample)
    {
        var stability = double.IsFinite(sample.Stability) ? Math.Clamp(sample.Stability, 0, 1) : 0;
        var buffered = double.IsFinite(sample.BufferedSeconds) ? Math.Max(0, sample.BufferedSeconds) : 0;
        var throughput = sample.BytesPerSecond > 0 && double.IsFinite(sample.BytesPerSecond) ? sample.BytesPerSecond : 0;
        var streamRate = sample.StreamBitrateBytesPerSec > 0 && double.IsFinite(sample.StreamBitrateBytesPerSec)
            ? sample.StreamBitrateBytesPerSec : 0;
        var rttMs = double.IsFinite(sample.AverageRttMs) ? Math.Max(0, sample.AverageRttMs) : 0;
        var speed = double.IsFinite(sample.PlaybackRate) && sample.PlaybackRate > 0
            ? Math.Clamp(sample.PlaybackRate, 0.25, 4) : 1;
        streamRate *= speed;
        buffered /= speed;
        // Idle prefetch is not evidence of congestion or of capacity for an upgrade.
        if (sample.ThroughputStale) throughput = 0;
        // Direct playback often has no proxy samples. Missing measurements cannot establish a weak network.
        if (stability == 0 && throughput == 0 && buffered == 0 && rttMs == 0) stability = 0.85;

        // Track smoothed buffer drain velocity (dB/dt) to catch weak-network starvation before playback stalls.
        if (_lastEvaluateMs >= 0 && sample.NowMs > _lastEvaluateMs && _lastBufferedSeconds >= 0)
        {
            var dtSec = Math.Clamp((sample.NowMs - _lastEvaluateMs) / 1000.0, 0.2, 10.0);
            var rawVel = (buffered - _lastBufferedSeconds) / dtSec;
            _bufferDrainVelocity = _bufferDrainVelocity * 0.65 + Math.Clamp(rawVel, -4.0, 4.0) * 0.35;
        }
        _lastBufferedSeconds = buffered;
        _lastEvaluateMs = sample.NowMs;

        // 1. Dynamic target buffer horizon (8s on rock-solid links -> up to 34s on jittery/high-RTT weak links).
        var bufferHealth = Math.Clamp(buffered / 16.0, 0, 1);
        var rttBonus = Math.Clamp((rttMs - 120.0) / 150.0, 0, 6.0);
        var jitterBonus = (1.0 - stability) * 14.0;
        var pressureBonus = sample.IsBuffering ? 5.0 : (_bufferDrainVelocity < -0.25 ? 3.5 : 0.0);
        var targetBuffer = Math.Clamp(8.0 + jitterBonus + rttBonus + pressureBonus - bufferHealth * 2.0, 8.0, 34.0);

        // 2. Stepless target bitrate budget (BOLA-lite safety factor modulated by buffer health, stability, drain velocity & RTT).
        var drainPenalty = _bufferDrainVelocity < -0.15 ? Math.Clamp(-_bufferDrainVelocity * 0.08, 0, 0.14) : 0;
        var rttPenalty = rttMs > 250 ? Math.Clamp((rttMs - 250) / 3000.0, 0, 0.08) : 0;
        var safetyFactor = 0.66 + bufferHealth * 0.20 + stability * 0.06 - drainPenalty - rttPenalty;
        if (sample.IsBuffering) safetyFactor *= 0.85;
        var targetBytes = throughput > 0 ? throughput * Math.Clamp(safetyFactor, 0.50, 0.92) / speed : 0;

        // 3. Recommended proxy prefetch concurrency:
        //    - Weak / jittery / draining network: 1 lane (strict sequential priority so N+1 gets 100% of link!)
        //    - Moderate network: 2 lanes
        //    - Fast & stable (or high-BDP high-bitrate) network: 3..4 lanes
        var throughputRatio = streamRate > 0 && throughput > 0 ? throughput / streamRate : 0;
        int concurrency;
        if (sample.IsBuffering || stability < 0.50 || (throughputRatio > 0 && throughputRatio < 1.15))
            concurrency = 1;
        else if (stability < 0.72 || buffered < 6 || (throughput > 0 && throughput < 1_500_000))
            concurrency = 2;
        else if (throughput >= 4_000_000 || rttMs >= 160)
            concurrency = 4;
        else
            concurrency = 3;

        // 4. Local GPU/renderer enhancement budget scaling (continuous, decoupled from network stalls).
        UpdateEnhancement(sample.FrameCostMs, sample.FrameBudgetMs, false);

        // 5. Unified Quality & Stepless Bitrate State Machine
        var action = AdaptiveAction.Maintain;
        var lower = false;
        var raise = false;
        var preferSameResLowerBitrate = false;
        var canAdapt = sample.IsAutomatic && sample.IsPlaying && sample.HasPlayed;
        var hasAnyLower = sample.HasLowerQuality || sample.HasSameResolutionLowerBitrate;
        if (sample.StallEventsInWindow < _lastProcessedStallCount)
            _lastProcessedStallCount = sample.StallEventsInWindow;

        if (canAdapt)
        {
            // Trigger A: Sustained active buffering with low buffer or sub-bitrate throughput (classic severe stall, >= 8s)
            var severeBuffering = sample.IsBuffering && (buffered <= 4.5 || throughputRatio is > 0 and < 0.85);
            if (severeBuffering)
            {
                if (_bufferingSinceMs < 0) _bufferingSinceMs = sample.NowMs;
            }
            else
            {
                _bufferingSinceMs = -1;
            }

            // Trigger B: Repeated micro-stalls within window (e.g., 3s stall -> 1s play -> 3s stall)
            var microStallBurst = sample.StallEventsInWindow >= 3 &&
                sample.StallEventsInWindow > _lastProcessedStallCount &&
                buffered <= 4.5 &&
                (throughputRatio == 0 || throughputRatio < 0.95);

            // Trigger C: Predictive bandwidth deficit (buffer actively draining below 6.0s while throughput < 68% of stream bitrate for >= 10s,
            // leaving ~1.5-2s of runway to pre-warm the lower bitrate before stalling!)
            var sustainedDeficit = streamRate > 0 && throughput > 0 &&
                throughput < streamRate * 0.68 &&
                buffered <= 6.0 &&
                (_bufferDrainVelocity < -0.18 || sample.IsBuffering);
            if (sustainedDeficit)
            {
                if (_deficitSinceMs < 0) _deficitSinceMs = sample.NowMs;
            }
            else
            {
                _deficitSinceMs = -1;
            }

            // A ten-second dwell cannot protect a buffer that will empty in two seconds.
            // Require several fresh, consecutive observations and a measured downward slope.
            var imminent = !sample.IsBuffering && sustainedDeficit && _bufferDrainVelocity < -0.30 &&
                buffered <= -_bufferDrainVelocity * 3.0;
            var shouldStepDown =
                (_bufferingSinceMs >= 0 && sample.NowMs - _bufferingSinceMs >= 8_000) ||
                microStallBurst ||
                (_deficitSinceMs >= 0 && sample.NowMs - _deficitSinceMs >= (imminent ? 3_000 : 10_000));

            if (sample.NowMs < _downgradeCooldownUntilMs)
                _lastProcessedStallCount = Math.Max(_lastProcessedStallCount, sample.StallEventsInWindow);

            if (shouldStepDown && hasAnyLower && sample.NowMs >= _downgradeCooldownUntilMs)
            {
                // Detect upgrade->downgrade oscillation ("bounce-back") and ratchet hysteresis penalty up!
                if (_lastUpgradeMs >= 0 && sample.NowMs - _lastUpgradeMs <= BounceWindowMs)
                    _oscillationPenaltyLevel = Math.Min(3, _oscillationPenaltyLevel + 1);

                lower = true;
                preferSameResLowerBitrate = sample.HasSameResolutionLowerBitrate;
                action = preferSameResLowerBitrate ? AdaptiveAction.LowerBitrate : AdaptiveAction.LowerQuality;
                _downgradeCooldownUntilMs = sample.NowMs + BaseDowngradeCooldownMs;
                _upgradeCooldownUntilMs = sample.NowMs + BaseUpgradeCooldownMs * (1 + _oscillationPenaltyLevel);
                _bufferingSinceMs = -1;
                _deficitSinceMs = -1;
                _stableSinceMs = -1;
                _lastProcessedStallCount = sample.StallEventsInWindow;
            }
            else if (severeBuffering || sustainedDeficit || buffered < targetBuffer * 0.45)
            {
                // Shield quality first via expanded buffer & sequential priority before touching resolution/bitrate.
                _stableSinceMs = -1;
                if (sample.IsBuffering || sustainedDeficit || concurrency == 1)
                {
                    action = AdaptiveAction.ProtectBuffer;
                }
            }
            else
            {
                // Check conservative quality recovery (upgrade) with hysteresis & headroom safety margin.
                var requiredHeadroom = 1.35 + _oscillationPenaltyLevel * 0.20; // 1.35x -> 1.55x -> 1.75x -> 1.95x
                var requiredStableMs = BaseUpgradeStableWindowMs * (1 + _oscillationPenaltyLevel); // 60s -> 120s -> 180s -> 240s
                var bitrateReady = sample.NextHigherBitrateBytesPerSec <= 0 ||
                    throughput >= sample.NextHigherBitrateBytesPerSec * speed * requiredHeadroom;

                if (!sample.IsBuffering && sample.HasHigherQuality && throughput > 0 &&
                    buffered >= targetBuffer * 0.75 &&
                    stability >= 0.65 &&
                    bitrateReady &&
                    _bufferDrainVelocity >= -0.05)
                {
                    if (_stableSinceMs < 0) _stableSinceMs = sample.NowMs;
                    if (sample.NowMs - _stableSinceMs >= requiredStableMs && sample.NowMs >= _upgradeCooldownUntilMs)
                    {
                        raise = true;
                        action = AdaptiveAction.RaiseQuality;
                        _lastUpgradeMs = sample.NowMs;
                        _upgradeCooldownUntilMs = sample.NowMs + BaseUpgradeCooldownMs;
                        _stableSinceMs = sample.NowMs;
                    }
                }
                else
                {
                    _stableSinceMs = -1;
                }
            }
        }
        else
        {
            _bufferingSinceMs = -1;
            _deficitSinceMs = -1;
            _stableSinceMs = -1;
        }

        // Slowly decay oscillation penalty after 5 minutes of completely smooth playback without downgrades.
        if (_oscillationPenaltyLevel > 0 && sample.NowMs >= _downgradeCooldownUntilMs + 255_000 && !sample.IsBuffering)
        {
            _oscillationPenaltyLevel--;
            _downgradeCooldownUntilMs = sample.NowMs;
        }

        var hasHealthyBuffer = !sample.IsBuffering && buffered >= 6.0;
        IsWeakNetworkActive = !hasHealthyBuffer && (
            sample.IsBuffering ||
            action == AdaptiveAction.ProtectBuffer ||
            (throughputRatio > 0 && throughputRatio < 0.85 && buffered < 4.5) ||
            (rttMs > 600 && buffered < 4.5));

        return new(targetBytes, Math.Clamp(targetBuffer * speed, 8, 36), _enhancementScale, lower, raise, action, concurrency, preferSameResLowerBitrate);
    }

    internal void NotifyManualQualityChange(long nowMs)
    {
        _bufferingSinceMs = -1;
        _deficitSinceMs = -1;
        _stableSinceMs = -1;
        _oscillationPenaltyLevel = 0;
        _lastProcessedStallCount = 0;
        _lastUpgradeMs = -1;
        _downgradeCooldownUntilMs = nowMs + BaseDowngradeCooldownMs;
        _upgradeCooldownUntilMs = nowMs + BaseUpgradeCooldownMs;
    }
}
