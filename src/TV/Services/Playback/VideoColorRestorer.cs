using System.Runtime.InteropServices;

namespace TV.Services.Playback;

internal readonly record struct VideoToneMapSettings(double PeakNits, double AverageNits, double EnhancementScale);

internal static class VideoColorMath
{
    internal static double PqInverse(double value)
    {
        value = Math.Clamp(value, 0, 1);
        var p = Math.Pow(value, 1 / 78.84375);
        var numerator = Math.Max(0, p - 0.8359375);
        var denominator = Math.Max(1e-6, 18.8515625 - 18.6875 * p);
        return Math.Pow(numerator / denominator, 1 / 0.1593017578125) * 10_000;
    }

    internal static double HlgInverse(double value)
    {
        value = Math.Clamp(value, 0, 1);
        const double a = 0.17883277;
        const double b = 0.28466892;
        const double c = 0.55991073;
        var scene = value <= 0.5 ? value * value / 3 : (Math.Exp((value - c) / a) + b) / 12;
        return scene * 1000;
    }

    internal static double ToneMap(double nits, double peakNits)
    {
        if (nits <= 0) return 0;
        var peak = Math.Max(100, peakNits);
        var scaled = Math.Max(0, nits / peak) * 1.4;
        return Hable(scaled) / Hable(1.4);
    }

    internal static double ToSrgb(double value)
    {
        value = Math.Clamp(value, 0, 1);
        return value <= 0.0031308 ? value * 12.92 : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
    }

    private static double Hable(double value) =>
        value * (2.51 * value + 0.03) / Math.Max(1e-6, value * (2.43 * value + 0.59) + 0.14);
}

internal sealed class VideoColorRestorer
{
    private readonly int[] _histogram = new int[64];
    private double _peakNits = 1000;
    private double _averageNits = 100;
    private long _lastSampleMs = -1000;

    internal VideoToneMapSettings Current { get; private set; } = new(1000, 100, 1);

    internal VideoToneMapSettings ObserveP010(nint pixels, int pitchBytes, int width, int height,
        VideoColorKind color, double enhancementScale, long nowMs)
    {
        if (pixels == 0 || pitchBytes <= 0 || width <= 0 || height <= 0 || nowMs - _lastSampleMs < 200)
            return Current with { EnhancementScale = enhancementScale };
        _lastSampleMs = nowMs;
        Array.Clear(_histogram);
        var total = 0;
        var sum = 0d;
        var columns = Math.Min(48, width);
        var rows = Math.Min(27, height);
        for (var row = 0; row < rows; row++)
        {
            var y = (row + 1) * height / (rows + 1);
            for (var column = 0; column < columns; column++)
            {
                var x = (column + 1) * width / (columns + 1);
                var packed = (ushort)Marshal.ReadInt16(pixels + y * pitchBytes + x * 2);
                var normalized = (packed >> 6) / 1023d;
                var nits = color == VideoColorKind.Hlg ? VideoColorMath.HlgInverse(normalized) : VideoColorMath.PqInverse(normalized);
                var bin = Math.Clamp((int)(Math.Log2(nits + 1) / Math.Log2(10_001) * 63), 0, 63);
                _histogram[bin]++;
                sum += Math.Min(10_000, nits);
                total++;
            }
        }
        if (total == 0) return Current with { EnhancementScale = enhancementScale };
        var threshold = (int)(total * 0.95);
        var cumulative = 0;
        var percentileBin = 63;
        for (var i = 0; i < _histogram.Length; i++)
        {
            cumulative += _histogram[i];
            if (cumulative < threshold) continue;
            percentileBin = i;
            break;
        }
        var measuredPeak = Math.Clamp(Math.Pow(2, (percentileBin + 1) / 63d * Math.Log2(10_001)) - 1, 100, 10_000);
        var measuredAverage = Math.Clamp(sum / total, 1, 10_000);
        var sceneChange = measuredPeak > _peakNits * 2 || measuredPeak < _peakNits * 0.45;
        var blend = sceneChange ? 0.48 : 0.22;
        _peakNits += (measuredPeak - _peakNits) * blend;
        _averageNits += (measuredAverage - _averageNits) * blend;
        Current = new(_peakNits, _averageNits, enhancementScale);
        return Current;
    }
}
