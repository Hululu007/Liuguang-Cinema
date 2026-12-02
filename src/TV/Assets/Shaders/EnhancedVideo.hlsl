cbuffer RenderSettings : register(b0)
{
    float2 SourceTexel;
    float2 OutputTexel;
    float PeakNits;
    float Enhancement;
    int InputMode;        // 0 = RV32 (BGRA), 1 = P010 (10-bit 4:2:0), 2 = NV12 (8-bit 4:2:0)
    int ColorMode;        // 0 = SDR, 1 = HDR10/DV8 (PQ BT.2020), 2 = HLG (BT.2020), 3 = Dolby Profile 5 (IPTPQc2), 4 = WideColor SDR (BT.2020)
    int ClarityEnabled;
    int FullRange;
    float2 OutputSize;
    float2 SourceSize;
    float2 ContentScale;
    float2 VisibleUvScale;
    float TargetNits;
    int OutputHdr;        // 0 = 8-bit sRGB, 1 = 10-bit PQ BT.2020 HDR
    float ClarityBlend;       // 0..1 active strength blend
    float ClarityBoost;       // 1.0 normal, up to 1.35 when adaptive bitrate/resolution steps down
    float TransitionProgress; // < 0 inactive; 0..1 active 650ms sweep frontier
    float TransitionDirection;// +1 turning ON (left=enhanced), -1 turning OFF (left=original)
};

Texture2D Source0 : register(t0);
Texture2D Source1 : register(t1);
SamplerState LinearClamp : register(s0);

struct VertexOutput
{
    float4 Position : SV_POSITION;
    float2 Uv : TEXCOORD0;
};

VertexOutput VSMain(uint vertexId : SV_VertexID)
{
    VertexOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.Position = float4(uv.x * 2 - 1, 1 - uv.y * 2, 0, 1);
    output.Uv = uv;
    return output;
}

static const float3 Luma709 = float3(0.2126, 0.7152, 0.0722);
static const float3 Luma2020 = float3(0.2627, 0.6780, 0.0593);

float PqInverseScalar(float value)
{
    float p = pow(saturate(value), 1.0 / 78.84375);
    float num = max(0.0, p - 0.8359375);
    float den = max(1e-6, 18.8515625 - 18.6875 * p);
    return pow(num / den, 1.0 / 0.1593017578125) * 10000.0;
}

float3 PqInverse3(float3 value)
{
    float3 p = pow(saturate(value), 1.0 / 78.84375);
    float3 num = max(0.0, p - 0.8359375);
    float3 den = max(1e-6, 18.8515625 - 18.6875 * p);
    return pow(num / den, 1.0 / 0.1593017578125) * 10000.0;
}

float PqForwardScalar(float nits)
{
    float y = saturate(nits * 0.0001);
    float ym = pow(y, 0.1593017578125);
    return pow((0.8359375 + 18.8515625 * ym) / (1.0 + 18.6875 * ym), 78.84375);
}

float3 PqForward3(float3 nits)
{
    float3 y = saturate(nits * 0.0001);
    float3 ym = pow(y, 0.1593017578125);
    return pow((0.8359375 + 18.8515625 * ym) / (1.0 + 18.6875 * ym), 78.84375);
}

float3 HlgSceneLinear(float3 value)
{
    value = saturate(value);
    float3 low = value * value * (1.0 / 3.0);
    float3 high = (exp((value - 0.55991073) / 0.17883277) + 0.28466892) * (1.0 / 12.0);
    return float3(
        value.r <= 0.5 ? low.r : high.r,
        value.g <= 0.5 ? low.g : high.g,
        value.b <= 0.5 ? low.b : high.b);
}

float3 SrgbToLinear(float3 value)
{
    value = saturate(value);
    float3 low = value * (1.0 / 12.92);
    float3 high = pow((value + 0.055) * (1.0 / 1.055), 2.4);
    return float3(
        value.r <= 0.04045 ? low.r : high.r,
        value.g <= 0.04045 ? low.g : high.g,
        value.b <= 0.04045 ? low.b : high.b);
}

float3 LinearToSrgb(float3 value)
{
    value = saturate(value);
    float3 low = value * 12.92;
    float3 high = 1.055 * pow(value, 1.0 / 2.4) - 0.055;
    return float3(
        value.r <= 0.0031308 ? low.r : high.r,
        value.g <= 0.0031308 ? low.g : high.g,
        value.b <= 0.0031308 ? low.b : high.b);
}

float3 Bt2020ToBt709GamutMapped(float3 linear2020)
{
    float3 rgb = float3(
        dot(linear2020, float3( 1.6604910, -0.5876411, -0.0728499)),
        dot(linear2020, float3(-0.1245505,  1.1328999, -0.0083494)),
        dot(linear2020, float3(-0.0181508, -0.1005789,  1.1187297)));
    float luma = max(1e-6, dot(rgb, Luma709));
    float minC = min(rgb.r, min(rgb.g, rgb.b));
    if (minC < 0.0)
    {
        float scale = luma / max(1e-6, luma - minC);
        rgb = luma + (rgb - luma) * scale;
    }
    return max(0.0, rgb);
}

float Bt2390EetfNits(float lumaNits, float peakNits, float targetNits)
{
    float peak = max(max(peakNits, targetNits * 1.1), 400.0);
    float maxPq = PqForwardScalar(peak);
    float tgtPq = PqForwardScalar(targetNits);
    float e1 = saturate(PqForwardScalar(lumaNits) / max(1e-5, maxPq));
    float maxLum = tgtPq / max(1e-5, maxPq);
    float ks = clamp(1.5 * maxLum - 0.5, 0.0, maxLum);
    float e2 = e1;
    if (e1 >= ks)
    {
        float t = saturate((e1 - ks) / max(1e-5, 1.0 - ks));
        float t2 = t * t;
        float t3 = t2 * t;
        e2 = (2.0 * t3 - 3.0 * t2 + 1.0) * ks +
             (t3 - 2.0 * t2 + t) * (1.0 - ks) +
             (-2.0 * t3 + 3.0 * t2) * maxLum;
    }
    return PqInverseScalar(e2 * maxPq);
}

float3 ToneMapBt2020NitsToSrgb(float3 linear2020)
{
    float3 rgb709 = Bt2020ToBt709GamutMapped(linear2020);
    float target = clamp(TargetNits, 100.0, 400.0);
    float luma = max(1e-6, dot(rgb709, Luma709));
    float mappedNits = Bt2390EetfNits(luma, PeakNits, target);
    float3 mapped = rgb709 * (mappedNits / (luma * target));

    // Smooth luminance-preserving highlight desaturation prevents channel clipping hue shifts (red->yellow / blue->cyan).
    float maxC = max(mapped.r, max(mapped.g, mapped.b));
    if (maxC > 1.0)
    {
        float mL = saturate(dot(mapped, Luma709));
        float desat = (1.0 - mL) / max(1e-6, maxC - mL);
        mapped = mL + (mapped - mL) * desat;
    }
    return LinearToSrgb(mapped);
}

float3 YCbCr2020ToRgb(float y, float2 cbcr)
{
    return float3(
        y + 1.47460 * cbcr.y,
        y - 0.16455 * cbcr.x - 0.57135 * cbcr.y,
        y + 1.88140 * cbcr.x);
}

float3 YCbCr709ToRgb(float y, float2 cbcr)
{
    return float3(
        y + 1.574800 * cbcr.y,
        y - 0.187324 * cbcr.x - 0.468124 * cbcr.y,
        y + 1.855600 * cbcr.x);
}

float3 YCbCr601ToRgb(float y, float2 cbcr)
{
    return float3(
        y + 1.402000 * cbcr.y,
        y - 0.344136 * cbcr.x - 0.714136 * cbcr.y,
        y + 1.772000 * cbcr.x);
}

float SamplePerceptualLuma(float2 uv)
{
    if (InputMode == 0)
        return dot(Source0.Sample(LinearClamp, uv).rgb, Luma709);
    if (InputMode == 2)
    {
        float y = Source0.Sample(LinearClamp, uv).r;
        return saturate(FullRange != 0 ? y : (y * 255.0 - 16.0) / 219.0);
    }
    float y10 = Source0.Sample(LinearClamp, uv).r * (65535.0 / 65472.0);
    return saturate(FullRange != 0 ? y10 : (y10 * 1023.0 - 64.0) / 876.0);
}

float3 ConvertColor(float2 uv)
{
    if (InputMode == 0)
        return Source0.Sample(LinearClamp, uv).rgb;

    float yr;
    float2 cr;
    if (InputMode == 2)
    {
        float y8 = Source0.Sample(LinearClamp, uv).r;
        float2 uv8 = Source1.Sample(LinearClamp, uv).rg;
        yr = FullRange != 0 ? y8 : (y8 * 255.0 - 16.0) / 219.0;
        cr = FullRange != 0 ? uv8 - 0.5 : (uv8 * 255.0 - 128.0) / 224.0;
    }
    else
    {
        float y10 = Source0.Sample(LinearClamp, uv).r * (65535.0 / 65472.0);
        float2 uv10 = Source1.Sample(LinearClamp, uv).rg * (65535.0 / 65472.0);
        yr = FullRange != 0 ? y10 : (y10 * 1023.0 - 64.0) / 876.0;
        cr = FullRange != 0 ? uv10 - 0.5 : (uv10 * 1023.0 - 512.0) / 896.0;
    }

    if (ColorMode == 3)
    {
        // Dolby Vision Profile 5: IPTPQc2 -> PQ LMS -> Linear LMS -> Linear BT.2020
        float3 lmsPq = float3(
            yr + 0.097569 * cr.x + 0.205226 * cr.y,
            yr - 0.113880 * cr.x + 0.133217 * cr.y,
            yr + 0.032615 * cr.x - 0.676890 * cr.y);
        float3 lms = PqInverse3(lmsPq);
        float3 linear2020 = float3(
            dot(lms, float3( 3.43660669, -2.50645212,  0.06984542)),
            dot(lms, float3(-0.79132956,  1.98360045, -0.19227090)),
            dot(lms, float3(-0.02594990, -0.09891371,  1.12486361)));
        linear2020 = max(0.0, linear2020);
        if (OutputHdr != 0)
            return PqForward3(linear2020);
        return ToneMapBt2020NitsToSrgb(linear2020);
    }

    if (ColorMode == 1)
    {
        float3 nonlinear = saturate(YCbCr2020ToRgb(yr, cr));
        if (OutputHdr != 0)
            return nonlinear;
        return ToneMapBt2020NitsToSrgb(PqInverse3(nonlinear));
    }

    if (ColorMode == 2)
    {
        float3 nonlinear = saturate(YCbCr2020ToRgb(yr, cr));
        float3 scene = HlgSceneLinear(nonlinear);
        float ys = max(1e-6, dot(scene, Luma2020));
        float3 linear2020 = scene * pow(ys, 0.2) * 1000.0;
        if (OutputHdr != 0)
            return PqForward3(linear2020);
        return ToneMapBt2020NitsToSrgb(linear2020);
    }

    if (ColorMode == 4)
    {
        // Wide-gamut BT.2020 SDR (帧彩 / 广色域 SDR) -> perceptual BT.709 gamut compression
        float3 nonlinear = saturate(YCbCr2020ToRgb(yr, cr));
        float3 linear2020 = SrgbToLinear(nonlinear);
        if (OutputHdr != 0)
            return PqForward3(linear2020 * 203.0);
        return LinearToSrgb(Bt2020ToBt709GamutMapped(linear2020));
    }

    float3 sdr = SourceSize.y < 600.0 ? YCbCr601ToRgb(yr, cr) : YCbCr709ToRgb(yr, cr);
    sdr = saturate(sdr);
    if (OutputHdr != 0)
        return PqForward3(SrgbToLinear(sdr) * 203.0);
    return sdr;
}

float3 ApplyDualScaleClarity(float2 uv, float2 minUv, float2 maxUv, float3 color)
{
    // Single-pass EDSR-Lite + Dual-Scale Adaptive Clarity (luma-only, hue-invariant original color preservation).
    float2 texel = SourceTexel;
    float c = SamplePerceptualLuma(uv);
    float n = SamplePerceptualLuma(clamp(uv - float2(0.0, texel.y), minUv, maxUv));
    float s = SamplePerceptualLuma(clamp(uv + float2(0.0, texel.y), minUv, maxUv));
    float w = SamplePerceptualLuma(clamp(uv - float2(texel.x, 0.0), minUv, maxUv));
    float e = SamplePerceptualLuma(clamp(uv + float2(texel.x, 0.0), minUv, maxUv));
    float nw = SamplePerceptualLuma(clamp(uv + float2(-texel.x, -texel.y), minUv, maxUv));
    float ne = SamplePerceptualLuma(clamp(uv + float2( texel.x, -texel.y), minUv, maxUv));
    float sw = SamplePerceptualLuma(clamp(uv + float2(-texel.x,  texel.y), minUv, maxUv));
    float se = SamplePerceptualLuma(clamp(uv + float2( texel.x,  texel.y), minUv, maxUv));

    float minCard = min(c, min(min(n, s), min(w, e)));
    float maxCard = max(c, max(max(n, s), max(w, e)));
    float minDiag = min(min(nw, ne), min(sw, se));
    float maxDiag = max(max(nw, ne), max(sw, se));
    float minL = min(minCard, minDiag);
    float maxL = max(maxCard, maxDiag);
    float range = maxL - minL;

    // Directional edge tangent estimation to suppress jagged aliasing along diagonals.
    float gx = (e - w) * 0.5 + (ne - nw + se - sw) * 0.25;
    float gy = (s - n) * 0.5 + (sw - nw + se - ne) * 0.25;
    float gradMag = sqrt(gx * gx + gy * gy) + 1e-4;
    float2 tangent = float2(-gy, gx) / gradMag;
    float t1 = SamplePerceptualLuma(clamp(uv + tangent * texel * 0.75, minUv, maxUv));
    float t2 = SamplePerceptualLuma(clamp(uv - tangent * texel * 0.75, minUv, maxUv));
    float cAligned = lerp(c, (c * 2.0 + t1 + t2) * 0.25, saturate(gradMag * 3.0) * 0.38);

    // Upscale factor awareness + fractional sub-pixel edge crispness.
    float upscaleRatio = max(OutputSize.x / max(1.0, SourceSize.x), OutputSize.y / max(1.0, SourceSize.y));
    float upscaleGain = saturate((upscaleRatio - 1.0) * 0.85);
    float2 subPhase = abs(frac(uv * SourceSize - 0.5) - 0.5) * 2.0;
    float subPixelCrisp = dot(subPhase, float2(0.5, 0.5)) * upscaleGain * 0.22;

    // Fine 8-neighbor detail band.
    float avgFine = (n + s + w + e) * 0.175 + (nw + ne + sw + se) * 0.075;
    float lapFine = cAligned - avgFine;

    // Medium 2px texture detail band (automatically skipped under GPU load when Enhancement < 0.65).
    float lapMed = 0.0;
    if (Enhancement >= 0.65)
    {
        float2 medStep = texel * 1.75;
        float n2 = SamplePerceptualLuma(clamp(uv - float2(0.0, medStep.y), minUv, maxUv));
        float s2 = SamplePerceptualLuma(clamp(uv + float2(0.0, medStep.y), minUv, maxUv));
        float w2 = SamplePerceptualLuma(clamp(uv - float2(medStep.x, 0.0), minUv, maxUv));
        float e2 = SamplePerceptualLuma(clamp(uv + float2(medStep.x, 0.0), minUv, maxUv));
        float avgMed = (n2 + s2 + w2 + e2) * 0.25;
        lapMed = c - avgMed;
    }

    float detailRaw = lapFine * (1.15 + 0.35 * upscaleGain + subPixelCrisp) + lapMed * (0.38 + 0.22 * upscaleGain);

    // Perceptual noise floor gate, shadow/highlight protection lobe, and soft anti-ringing envelope.
    float noiseGate = smoothstep(0.010, 0.032, range);
    float lobe = smoothstep(0.015, 0.09, c) * smoothstep(0.015, 0.09, 1.0 - c);
    float edgeComp = 1.0 / (1.0 + range * 1.45);
    float boost = clamp(ClarityBoost, 0.85, 1.35);
    float gain = (0.92 + 0.36 * upscaleGain) * boost * Enhancement * noiseGate * (0.35 + 0.65 * lobe) * edgeComp;

    float overshoot = 0.18 * range * (1.0 - range);
    float delta = clamp(detailRaw * gain, (minCard - c) - overshoot, (maxCard - c) + overshoot);
    delta = clamp(delta, -0.16, 0.16);

    float outLuma = dot(color, OutputHdr != 0 ? Luma2020 : Luma709);
    float targetLuma = saturate(outLuma + delta);
    float ratio = clamp(targetLuma / max(outLuma, 0.025), 0.72, 1.32);
    float3 scaled = color * ratio;
    float3 additive = color + delta;
    float maxScaled = max(scaled.r, max(scaled.g, scaled.b));
    float ratioBlend = smoothstep(0.015, 0.08, outLuma) * (1.0 - smoothstep(0.90, 0.99, maxScaled));
    return saturate(lerp(additive, scaled, ratioBlend));
}

float4 PSMain(VertexOutput input) : SV_TARGET
{
    float2 normUv = (input.Position.xy / OutputSize - 0.5) * ContentScale + 0.5;
    if (normUv.x < 0.0 || normUv.x > 1.0 || normUv.y < 0.0 || normUv.y > 1.0)
        return float4(0.0, 0.0, 0.0, 1.0);

    float2 minUv = 0.5 * SourceTexel;
    float2 maxUv = VisibleUvScale - 0.5 * SourceTexel;
    float2 uv = clamp(normUv * VisibleUvScale, minUv, maxUv);

    float3 original = ConvertColor(uv);
    float3 color = original;

    bool hasTransition = TransitionProgress >= 0.0 && TransitionProgress <= 1.0;
    if ((ClarityEnabled != 0 && ClarityBlend > 0.001 || hasTransition) && Enhancement > 0.001)
    {
        float3 enhanced = ApplyDualScaleClarity(uv, minUv, maxUv, original);
        if (hasTransition)
        {
            float sweepPos = normUv.x - (normUv.y - 0.5) * 0.06;
            float frontier = lerp(-0.08, 1.08, TransitionProgress);
            float dist = sweepPos - frontier;
            float leftMask = 1.0 - smoothstep(-0.0125, 0.0125, dist);
            float enhanceMask = TransitionDirection >= 0.0 ? leftMask : (1.0 - leftMask);
            color = lerp(original, enhanced, enhanceMask);

            // Restrained Shiro architectural optical sheen along the sweep frontier.
            float env = sin(TransitionProgress * 3.14159265);
            float sheen = exp(-(dist * dist) / (0.0055 * 0.0055)) * env * 0.22;
            float3 sheenTint = TransitionDirection >= 0.0 ? float3(0.92, 0.96, 1.0) : float3(1.0, 0.94, 0.90);
            color = saturate(color + sheenTint * sheen);
        }
        else
        {
            color = lerp(original, enhanced, saturate(ClarityBlend));
        }
    }

    // Interleaved Gradient Noise (IGN) dithering — blue-noise spectrum, zero moire, gated off at pure black/white.
    float ign = frac(52.9829189 * frac(dot(input.Position.xy, float2(0.06711056, 0.00583715))));
    float quantStep = OutputHdr != 0 ? (1.0 / 1023.0) : (1.0 / 255.0);
    float3 ditherMask = quantStep * (ign - 0.5) * step(0.0005, color) * step(color, 0.9995);
    return float4(saturate(color + ditherMask), 1.0);
}
