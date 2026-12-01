namespace TV.Services.Playback;

internal readonly record struct ThroughputSample(double BytesPerSecond, double Stability);

internal sealed class NetworkThroughputMeter
{
    private readonly object _sync = new();
    private double _bytesPerSecond;
    private double _variance;

    internal void Record(long bytes, TimeSpan elapsed)
    {
        if (bytes <= 0 || elapsed <= TimeSpan.Zero) return;
        var sample = bytes / elapsed.TotalSeconds;
        if (!double.IsFinite(sample) || sample <= 0) return;
        lock (_sync)
        {
            if (_bytesPerSecond <= 0)
            {
                _bytesPerSecond = sample;
                return;
            }
            var difference = sample - _bytesPerSecond;
            _bytesPerSecond = Math.Max(1, _bytesPerSecond + difference * 0.22);
            var relative = difference / Math.Max(1, _bytesPerSecond);
            _variance += (relative * relative - _variance) * 0.16;
        }
    }

    internal ThroughputSample Snapshot()
    {
        lock (_sync)
            return new(_bytesPerSecond, 1 / (1 + Math.Sqrt(Math.Max(0, _variance))));
    }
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
    long NowMs);

internal readonly record struct AdaptivePlaybackDecision(
    double TargetBytesPerSecond,
    double TargetBufferSeconds,
    double EnhancementScale,
    bool SuggestLowerQuality,
    bool SuggestRaiseQuality);

internal sealed class AdaptivePlaybackController
{
    private double _enhancementScale = 1;
    private long _bufferingSinceMs = -1;
    private long _stableSinceMs = -1;
    private long _downgradeCooldownUntilMs;
    private long _upgradeCooldownUntilMs;

    internal AdaptivePlaybackDecision Evaluate(in AdaptivePlaybackSample sample)
    {
        var bufferHealth = Math.Clamp(sample.BufferedSeconds / 16, 0, 1);
        var stability = double.IsFinite(sample.Stability) ? Math.Clamp(sample.Stability, 0, 1) : 0;
        var targetBuffer = Math.Clamp(8 + (1 - stability) * 12 + (sample.IsBuffering ? 4 : 0) - bufferHealth * 2, 8, 28);
        var targetBytes = sample.BytesPerSecond > 0 && double.IsFinite(sample.BytesPerSecond)
            ? sample.BytesPerSecond * (0.68 + bufferHealth * 0.22)
            : 0;

        if (sample.FrameCostMs > 0 && sample.FrameBudgetMs > 0)
        {
            var ratio = sample.FrameCostMs / sample.FrameBudgetMs;
            var delta = ratio > 1.05 ? -Math.Clamp((ratio - 1) * 0.10, 0.015, 0.08)
                : ratio < 0.72 ? 0.015 : 0;
            _enhancementScale = Math.Clamp(_enhancementScale + delta, 0.35, 1);
        }

        var lower = false;
        var raise = false;
        var canAdapt = sample.IsAutomatic && sample.IsPlaying && sample.HasPlayed;
        if (canAdapt && sample.IsBuffering && sample.BufferedSeconds <= 2)
        {
            if (_bufferingSinceMs < 0) _bufferingSinceMs = sample.NowMs;
            if (sample.HasLowerQuality && sample.NowMs - _bufferingSinceMs >= 8000 && sample.NowMs >= _downgradeCooldownUntilMs)
            {
                lower = true;
                _downgradeCooldownUntilMs = sample.NowMs + 45_000;
                _upgradeCooldownUntilMs = sample.NowMs + 90_000;
                _bufferingSinceMs = -1;
            }
            _stableSinceMs = -1;
        }
        else
        {
            _bufferingSinceMs = -1;
            if (canAdapt && sample.HasHigherQuality && sample.BytesPerSecond > 0 &&
                sample.BufferedSeconds >= targetBuffer * 0.75 && stability >= 0.65)
            {
                if (_stableSinceMs < 0) _stableSinceMs = sample.NowMs;
                if (sample.NowMs - _stableSinceMs >= 60_000 && sample.NowMs >= _upgradeCooldownUntilMs)
                {
                    raise = true;
                    _upgradeCooldownUntilMs = sample.NowMs + 90_000;
                    _stableSinceMs = sample.NowMs;
                }
            }
            else _stableSinceMs = -1;
        }

        return new(targetBytes, targetBuffer, _enhancementScale, lower, raise);
    }
}
