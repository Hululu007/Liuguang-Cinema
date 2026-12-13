namespace TV.Services.Playback;

internal readonly record struct VideoToneMapSettings(
    double PeakNits,
    double AverageNits,
    double EnhancementScale,
    double TargetNits = 203,
    bool FullRange = false);

internal static class VideoColorMath
{
    private const double PqM1 = 0.1593017578125;
    private const double PqM2 = 78.84375;
    private const double PqC1 = 0.8359375;
    private const double PqC2 = 18.8515625;
    private const double PqC3 = 18.6875;

    internal static double PqInverse(double value)
    {
        value = Math.Clamp(value, 0, 1);
        var p = Math.Pow(value, 1 / PqM2);
        var numerator = Math.Max(0, p - PqC1);
        var denominator = Math.Max(1e-6, PqC2 - PqC3 * p);
        return Math.Pow(numerator / denominator, 1 / PqM1) * 10_000;
    }

    internal static double PqForward(double nits)
    {
        var y = Math.Clamp(nits / 10_000d, 0, 1);
        var ym = Math.Pow(y, PqM1);
        return Math.Pow((PqC1 + PqC2 * ym) / (1 + PqC3 * ym), PqM2);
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

    /// <summary>ITU-R BT.2100 HLG OOTF: applies display system gamma (1.2 at 1000 nits) to scene-referred linear RGB.</summary>
    internal static (double R, double G, double B) HlgSceneToDisplayNits(double rScene, double gScene, double bScene, double peakNits = 1000)
    {
        var ys = Math.Max(1e-6, 0.2627 * rScene + 0.6780 * gScene + 0.0593 * bScene);
        var peak = Math.Clamp(peakNits, 200, 4000);
        var gamma = Math.Clamp(1.2 + 0.42 * Math.Log10(peak / 1000d), 1.0, 1.35);
        var gain = Math.Pow(ys, gamma - 1) * peak;
        return (rScene * gain, gScene * gain, bScene * gain);
    }

    /// <summary>ITU-R BT.2390-10 Hermite spline EETF in perceptual PQ domain: anchors 203-nit diffuse white without pumping dark scenes.</summary>
    internal static double ToneMap(double nits, double peakNits, double targetNits = 203)
    {
        if (nits <= 0) return 0;
        var target = Math.Clamp(targetNits, 100, 400);
        var peak = Math.Max(Math.Max(peakNits, target * 1.1), 400);
        var maxPq = PqForward(peak);
        var tgtPq = PqForward(target);
        var e1 = Math.Clamp(PqForward(nits) / Math.Max(1e-5, maxPq), 0, 1);
        var maxLum = tgtPq / Math.Max(1e-5, maxPq);
        var ks = Math.Clamp(1.5 * maxLum - 0.5, 0, maxLum);
        double e2;
        if (e1 < ks)
        {
            e2 = e1;
        }
        else
        {
            var t = Math.Clamp((e1 - ks) / Math.Max(1e-5, 1 - ks), 0, 1);
            var t2 = t * t;
            var t3 = t2 * t;
            e2 = (2 * t3 - 3 * t2 + 1) * ks + (t3 - 2 * t2 + t) * (1 - ks) + (-2 * t3 + 3 * t2) * maxLum;
        }
        return Math.Clamp(PqInverse(e2 * maxPq) / target, 0, 1);
    }

    /// <summary>Dolby Vision Profile 5 (IPTPQc2) to linear BT.2020 nits.</summary>
    internal static (double R, double G, double B) DolbyProfile5ToLinear2020(double iChannel, double pChannel, double tChannel)
    {
        var lp = iChannel + 0.097569 * pChannel + 0.205226 * tChannel;
        var mp = iChannel - 0.113880 * pChannel + 0.133217 * tChannel;
        var sp = iChannel + 0.032615 * pChannel - 0.676890 * tChannel;
        var l = PqInverse(lp);
        var m = PqInverse(mp);
        var s = PqInverse(sp);
        var r20 = 3.43660669 * l - 2.50645212 * m + 0.06984542 * s;
        var g20 = -0.79132956 * l + 1.98360045 * m - 0.19227090 * s;
        var b20 = -0.02594990 * l - 0.09891371 * m + 1.12486361 * s;
        return (r20, g20, b20);
    }

    /// <summary>Luminance-preserving BT.2020 linear -> BT.709 linear gamut mapping + BT.2390 tone mapping -> sRGB.</summary>
    internal static (double R, double G, double B) RestoreBt2020NitsToSrgb(double r20, double g20, double b20, double peakNits, double targetNits = 203)
    {
        var r709 = 1.6604910 * r20 - 0.5876411 * g20 - 0.0728499 * b20;
        var g709 = -0.1245505 * r20 + 1.1328999 * g20 - 0.0083494 * b20;
        var b709 = -0.0181508 * r20 - 0.1005789 * g20 + 1.1187297 * b20;

        var luma = Math.Max(1e-6, 0.2126 * r709 + 0.7152 * g709 + 0.0722 * b709);
        var minC = Math.Min(r709, Math.Min(g709, b709));
        const double gamutKnee = 0.92;
        var dGamut = (luma - minC) / luma;
        if (dGamut > gamutKnee)
        {
            var ex = dGamut - gamutKnee;
            var span = 1.0 - gamutKnee;
            var dMapped = gamutKnee + span * (ex / (ex + span));
            var scale = dMapped / Math.Max(1e-6, dGamut);
            r709 = luma + (r709 - luma) * scale;
            g709 = luma + (g709 - luma) * scale;
            b709 = luma + (b709 - luma) * scale;
        }
        r709 = Math.Max(0, r709);
        g709 = Math.Max(0, g709);
        b709 = Math.Max(0, b709);

        var l2 = Math.Max(1e-6, 0.2126 * r709 + 0.7152 * g709 + 0.0722 * b709);
        var mappedLuma = ToneMap(l2, peakNits, targetNits);
        var gain = mappedLuma * targetNits / l2 / targetNits;
        var mr = r709 * gain;
        var mg = g709 * gain;
        var mb = b709 * gain;

        var maxC = Math.Max(mr, Math.Max(mg, mb));
        var mL = Math.Clamp(0.2126 * mr + 0.7152 * mg + 0.0722 * mb, 0, 1);
        var headroom = Math.Max(1e-5, 1.0 - mL);
        var dHi = (maxC - mL) / headroom;
        const double hiKnee = 0.92;
        if (dHi > hiKnee)
        {
            var ex = dHi - hiKnee;
            var span = 1.0 - hiKnee;
            var dMapped = hiKnee + span * (ex / (ex + span));
            var desat = dMapped / Math.Max(1e-6, dHi);
            mr = mL + (mr - mL) * desat;
            mg = mL + (mg - mL) * desat;
            mb = mL + (mb - mL) * desat;
        }
        return (ToSrgb(mr), ToSrgb(mg), ToSrgb(mb));
    }

    internal static double ToSrgb(double value)
    {
        value = Math.Clamp(value, 0, 1);
        return value <= 0.0031308 ? value * 12.92 : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
    }
}

internal sealed class VideoColorRestorer
{
    private const int Bins = 64;
    private static readonly double[] PqInverseLut = BuildPqInverseLut();
    private static readonly double[] HlgNitsLut = BuildHlgNitsLut();
    private readonly int[] _histogram = new int[Bins];
    private readonly double[] _previousPdf = new double[Bins];
    private bool _hasPreviousHistogram;
    private double _peakNits = 1000;
    private double _averageNits = 100;
    private double _targetNits = 203;
    private bool _detectedFullRange;
    private int _fullRangeVotes;
    private long _lastSampleMs = -1000;

    internal VideoToneMapSettings Current { get; private set; } = new(1000, 100, 1, 203, false);

    private static double[] BuildPqInverseLut()
    {
        var table = new double[1024];
        for (var i = 0; i < table.Length; i++)
            table[i] = VideoColorMath.PqInverse(i / 1023.0);
        return table;
    }

    private static double[] BuildHlgNitsLut()
    {
        var table = new double[1024];
        for (var i = 0; i < table.Length; i++)
        {
            var scene = VideoColorMath.HlgInverse(i / 1023.0) / 1000.0;
            table[i] = Math.Pow(Math.Max(1e-6, scene), 1.2) * 1000.0;
        }
        return table;
    }

    internal static double LookupPqInverseNits(int code10) => PqInverseLut[Math.Clamp(code10, 0, 1023)];
    internal static double LookupHlgNits(int code10) => HlgNitsLut[Math.Clamp(code10, 0, 1023)];

    internal void Reset(double? masteringPeakNits = null, bool? knownFullRange = null)
    {
        Array.Clear(_histogram);
        Array.Clear(_previousPdf);
        _hasPreviousHistogram = false;
        _peakNits = masteringPeakNits is >= 400 and <= 10_000 ? masteringPeakNits.Value : 1000;
        _averageNits = 100;
        _targetNits = 203;
        _detectedFullRange = knownFullRange == true;
        _fullRangeVotes = 0;
        _lastSampleMs = -1000;
        Current = new(_peakNits, _averageNits, 1, _targetNits, _detectedFullRange);
    }

    internal VideoToneMapSettings ObserveP010(nint pixels, int pitchBytes, int width, int height,
        VideoColorKind color, double enhancementScale, long nowMs,
        bool? knownFullRange = null, double? masteringPeakNits = null)
    {
        if (pixels == 0 || width <= 0 || pitchBytes / 2 < width || height <= 0 || nowMs - _lastSampleMs < 150)
            return Current with { EnhancementScale = enhancementScale };
        _lastSampleMs = nowMs;

        Array.Clear(_histogram);
        var total = 0;
        var sumLog = 0d;
        var outOfLimitedCount = 0;
        var columns = Math.Min(48, width);
        var rows = Math.Min(27, height);
        var isHlg = color == VideoColorKind.Hlg;
        var effectiveKnownFullRange = knownFullRange ?? (color == VideoColorKind.DolbyVisionProfile5 ? true : (bool?)null);
        var useFullRange = effectiveKnownFullRange ?? _detectedFullRange;
        var logScale = (Bins - 1) / Math.Log2(10_001);

        var blackCeiling = useFullRange ? 8 : 68;
        unsafe
        {
            var basePtr = (byte*)pixels;
            // Detect top/bottom cinemascope letterbox bars (entire row at/below black level)
            // so 2.39:1 black bars never depress average luminance or skew 99.5th-percentile peaks.
            Span<bool> rowIsBlack = stackalloc bool[rows];
            var activeStart = 0;
            var activeEnd = rows - 1;
            for (var row = 0; row < rows; row++)
            {
                var y = (row + 1) * height / (rows + 1);
                var rowPtr = (ushort*)(basePtr + (nint)y * pitchBytes);
                var allBlack = true;
                for (var column = 0; column < columns; column++)
                {
                    var x = (column + 1) * width / (columns + 1);
                    if ((rowPtr[x] >> 6) > blackCeiling)
                    {
                        allBlack = false;
                        break;
                    }
                }
                rowIsBlack[row] = allBlack;
            }
            while (activeStart < rows && rowIsBlack[activeStart]) activeStart++;
            while (activeEnd > activeStart && rowIsBlack[activeEnd]) activeEnd--;
            // Black leaders and fades carry no useful range or peak information.
            if (activeStart > activeEnd) return Current with { EnhancementScale = enhancementScale };

            for (var row = activeStart; row <= activeEnd; row++)
            {
                var y = (row + 1) * height / (rows + 1);
                var rowPtr = (ushort*)(basePtr + (nint)y * pitchBytes);
                for (var column = 0; column < columns; column++)
                {
                    var x = (column + 1) * width / (columns + 1);
                    var code10 = rowPtr[x] >> 6;
                    if (code10 < 44 || code10 > 964) outOfLimitedCount++;

                    var normalizedIndex = useFullRange
                        ? code10
                        : Math.Clamp((int)((code10 - 64) * 1023.0 / 876.0 + 0.5), 0, 1023);

                    var nits = isHlg ? HlgNitsLut[normalizedIndex] : PqInverseLut[normalizedIndex];
                    var logNits = Math.Log2(nits + 1);

                    var bin = Math.Clamp((int)(logNits * logScale), 0, Bins - 1);
                    _histogram[bin]++;
                    sumLog += logNits;
                    total++;
                }
            }
        }

        if (total == 0) return Current with { EnhancementScale = enhancementScale };

        if (!effectiveKnownFullRange.HasValue)
        {
            // Confirm full-range only on repeated evidence (>1.5% of samples outside limited [44..964]) so single noise pixels never flip range.
            if (outOfLimitedCount * 1000 >= total * 15) _fullRangeVotes = Math.Min(6, _fullRangeVotes + 1);
            else if (_fullRangeVotes > 0) _fullRangeVotes--;
            // A midtone-only scene provides no evidence that an established full-range
            // stream became limited. Keep it until a stream reset or explicit metadata.
            if (!_detectedFullRange && _fullRangeVotes >= 3)
            {
                _detectedFullRange = true;
                _hasPreviousHistogram = false;
                // This histogram was normalized using the previous range.
                Current = Current with { FullRange = true, EnhancementScale = enhancementScale };
                return Current;
            }
        }

        // Compute 99.5th percentile highlight peak + L1 histogram scene-cut distance
        var threshold = (int)Math.Ceiling(total * 0.995);
        var cumulative = 0;
        var percentileBin = Bins - 1;
        var histDiff = 0d;
        var invTotal = 1d / total;
        for (var i = 0; i < Bins; i++)
        {
            var pdf = _histogram[i] * invTotal;
            if (_hasPreviousHistogram) histDiff += Math.Abs(pdf - _previousPdf[i]);
            _previousPdf[i] = pdf;

            if (percentileBin == Bins - 1)
            {
                cumulative += _histogram[i];
                if (cumulative >= threshold) percentileBin = i;
            }
        }
        _hasPreviousHistogram = true;

        var rawPeak = Math.Pow(2, (percentileBin + 1) / logScale) - 1;
        var floorPeak = isHlg ? 1000d : masteringPeakNits is >= 400 and <= 10_000 ? Math.Min(masteringPeakNits.Value, 1000d) : 500d;
        var ceilingPeak = masteringPeakNits is >= 400 and <= 10_000 ? Math.Max(floorPeak, masteringPeakNits.Value) : 10_000d;
        var measuredPeak = Math.Clamp(Math.Max(rawPeak, floorPeak), floorPeak, ceilingPeak);
        var measuredAverage = Math.Clamp(Math.Pow(2, sumLog * invTotal) - 1, 1, 10_000);

        var sceneChange = histDiff > 0.55 || measuredPeak > _peakNits * 1.9 || measuredPeak < _peakNits * 0.5;
        // Protect new highlights quickly, but release slowly after a flash or cut.
        var peakBlend = measuredPeak > _peakNits ? (sceneChange ? 0.62 : 0.22) : (sceneChange ? 0.18 : 0.06);
        _peakNits += (measuredPeak - _peakNits) * peakBlend;
        _averageNits += (measuredAverage - _averageNits) * (sceneChange ? 0.42 : 0.14);

        // Keep SDR reference diffuse white rock-steady at ~203 nits (ITU-R BT.2408);
        // only gently nudge up to 220 nits for very bright HDR scenes to preserve highlight sparkle without darkening midtones.
        var desiredTarget = Math.Clamp(203 + Math.Max(0, _averageNits - 140) * 0.08, 203, 224);
        var targetBlend = sceneChange ? 0.18 : 0.025;
        _targetNits += (desiredTarget - _targetNits) * targetBlend;

        Current = new(_peakNits, _averageNits, enhancementScale, _targetNits, useFullRange);
        return Current;
    }
}
