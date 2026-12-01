cbuffer RenderSettings : register(b0)
{
    float2 SourceTexel;
    float2 OutputTexel;
    float PeakNits;
    float Enhancement;
    int InputMode;
    int ColorMode;
    int ClarityEnabled;
    int FullRange;
    float2 OutputSize;
    float2 SourceSize;
    float2 ContentScale;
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

float Hable(float value)
{
    return value * (2.51 * value + 0.03) / max(0.000001, value * (2.43 * value + 0.59) + 0.14);
}

float ToneMap(float nits)
{
    float scaled = max(0, nits / max(100, PeakNits)) * 1.4;
    return Hable(scaled) / Hable(1.4);
}

float PqInverse(float value)
{
    float p = pow(saturate(value), 1.0 / 78.84375);
    float numerator = max(0, p - 0.8359375);
    float denominator = max(0.000001, 18.8515625 - 18.6875 * p);
    return pow(numerator / denominator, 1.0 / 0.1593017578125) * 10000;
}

float HlgInverse(float value)
{
    value = saturate(value);
    float scene = value <= 0.5 ? value * value / 3 : (exp((value - 0.55991073) / 0.17883277) + 0.28466892) / 12;
    return scene * 1000;
}

float3 PqToLinear(float3 value)
{
    return float3(PqInverse(value.r), PqInverse(value.g), PqInverse(value.b));
}

float3 HlgToLinear(float3 value)
{
    return float3(HlgInverse(value.r), HlgInverse(value.g), HlgInverse(value.b));
}

float3 LinearToSrgb(float3 value)
{
    value = saturate(value);
    float3 low = value * 12.92;
    float3 high = 1.055 * pow(value, 1.0 / 2.4) - 0.055;
    return float3(value.r <= 0.0031308 ? low.r : high.r,
        value.g <= 0.0031308 ? low.g : high.g,
        value.b <= 0.0031308 ? low.b : high.b);
}

float3 ConvertColor(float2 uv)
{
    if (InputMode == 0)
        return Source0.Sample(LinearClamp, uv).rgb;

    float y = Source0.Sample(LinearClamp, uv).r * (65535.0 / 65472.0);
    float2 chroma = Source1.Sample(LinearClamp, uv).rg * (65535.0 / 65472.0);
    float yr = FullRange != 0 ? y : (y * 1023 - 64) / 876;
    float2 cr = FullRange != 0 ? chroma - 0.5 : (chroma * 1023 - 512) / 896;
    float3 nonlinear = float3(yr + 1.4746 * cr.y,
        yr - 0.16455 * cr.x - 0.57135 * cr.y,
        yr + 1.8814 * cr.x);
    float3 linear2020 = ColorMode == 2 ? HlgToLinear(saturate(nonlinear)) : PqToLinear(saturate(nonlinear));
    float3 linear709 = float3(
        dot(linear2020, float3(1.6605, -0.5876, -0.0729)),
        dot(linear2020, float3(-0.1246, 1.1329, -0.0083)),
        dot(linear2020, float3(-0.0182, -0.1006, 1.1187)));
    float luma = dot(linear709, float3(0.2126, 0.7152, 0.0722));
    float mapped = ToneMap(luma);
    float3 mapped709 = linear709 * (mapped / max(0.0001, luma));
    float mappedLuma = dot(mapped709, float3(0.2126, 0.7152, 0.0722));
    float minimum = min(mapped709.r, min(mapped709.g, mapped709.b));
    mapped709 = lerp(mappedLuma, mapped709, saturate(1 + minimum * 3));
    return LinearToSrgb(mapped709);
}

float4 PSMain(VertexOutput input) : SV_TARGET
{
    float2 uv = (input.Position.xy / OutputSize - 0.5) * ContentScale + 0.5;
    if (uv.x < 0 || uv.x > 1 || uv.y < 0 || uv.y > 1)
        return float4(0, 0, 0, 1);
    float3 center = ConvertColor(uv);
    float3 color = center;
    if (ClarityEnabled != 0 && Enhancement > 0.001)
    {
        float3 left = ConvertColor(uv - float2(SourceTexel.x, 0));
        float3 right = ConvertColor(uv + float2(SourceTexel.x, 0));
        float3 up = ConvertColor(uv - float2(0, SourceTexel.y));
        float3 down = ConvertColor(uv + float2(0, SourceTexel.y));
        float3 average = (left + right + up + down) * 0.25;
        float3 low = min(left, min(right, min(up, down)));
        float3 high = max(left, max(right, max(up, down)));
        float3 contrast = high - low;
        float3 weight = (0.32 * Enhancement) / (1 + contrast * 8);
        color = center + (center - average) * weight;
    }
    float noise = frac(sin(dot(input.Position.xy, float2(12.9898, 78.233))) * 43758.5453) - 0.5;
    color = saturate(color) + noise / 255.0;
    return float4(saturate(color), 1);
}
