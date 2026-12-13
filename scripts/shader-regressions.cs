using System;
using System.Linq;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using TV.Services.Playback;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
using D3DDevice = SharpDX.Direct3D11.Device;

internal static class ShaderRegressions
{
    internal static void Run(Action<bool, string> check)
    {
        using var device = new D3DDevice(DriverType.Warp, DeviceCreationFlags.None);
        using var context = device.ImmediateContext;
        using var vertex = new VertexShader(device, NativeShaderCompiler.VertexShader);
        using var pixel = new PixelShader(device, NativeShaderCompiler.PixelShader);
        using var y = Texture(device, Format.R8_UNorm, 8, 8, Enumerable.Repeat((byte)128, 64).ToArray(), 8);
        var chroma = Enumerable.Repeat((byte)128, 32).ToArray();
        for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
                if (row == 3 || column == 3) { chroma[(row * 4 + column) * 2] = 255; chroma[(row * 4 + column) * 2 + 1] = 0; }
        using var uv = Texture(device, Format.R8G8_UNorm, 4, 4, chroma, 8);
        using var yView = new ShaderResourceView(device, y);
        using var uvView = new ShaderResourceView(device, uv);
        var targetDesc = new Texture2DDescription { Width = 6, Height = 6, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget, CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.None };
        using var target = new Texture2D(device, targetDesc);
        using var targetView = new RenderTargetView(device, target);
        targetDesc.Usage = ResourceUsage.Staging; targetDesc.BindFlags = BindFlags.None; targetDesc.CpuAccessFlags = CpuAccessFlags.Read;
        using var staging = new Texture2D(device, targetDesc);
        var settings = new NativeShaderCompiler.VideoRenderSettings { SourceX = 1f / 8, SourceY = 1f / 8,
            OutputX = 1f / 6, OutputY = 1f / 6, OutputWidth = 6, OutputHeight = 6, SourceWidth = 6, SourceHeight = 6,
            VisibleUvX = .75f, VisibleUvY = .75f, ContentScaleX = 1, ContentScaleY = 1, InputMode = 2, FullRange = 1,
            TargetNits = 203, PeakNits = 1000, TransitionProgress = -1 };
        using var constants = D3DBuffer.Create(device, BindFlags.ConstantBuffer, ref settings);
        var samplerDesc = SamplerStateDescription.Default(); samplerDesc.Filter = Filter.MinMagMipLinear;
        samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW = TextureAddressMode.Clamp;
        using var sampler = new SamplerState(device, samplerDesc);
        var rasterDesc = RasterizerStateDescription.Default(); rasterDesc.CullMode = CullMode.None;
        using var raster = new RasterizerState(device, rasterDesc);
        context.Rasterizer.State = raster;
        context.Rasterizer.SetViewport(0, 0, 6, 6, 0, 1);
        context.OutputMerger.SetRenderTargets(targetView);
        context.VertexShader.Set(vertex); context.PixelShader.Set(pixel);
        context.PixelShader.SetConstantBuffer(0, constants);
        context.PixelShader.SetShaderResources(0, yView, uvView);
        context.PixelShader.SetSampler(0, sampler);
        context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        context.Draw(3, 0); context.CopyResource(target, staging);
        var mapped = context.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
        var maxSpread = 0;
        try
        {
            var rowBytes = new byte[6 * 4];
            for (var row = 0; row < 6; row++)
            {
                Marshal.Copy(mapped.DataPointer + row * mapped.RowPitch, rowBytes, 0, rowBytes.Length);
                for (var column = 0; column < 6; column++)
                {
                    var rgb = rowBytes.Skip(column * 4).Take(3).Select(value => (int)value).ToArray();
                    maxSpread = Math.Max(maxSpread, rgb.Max() - rgb.Min());
                }
            }
        }
        finally { context.UnmapSubresource(staging, 0); }
        check(maxSpread == 0, "WARP pixel readback keeps neutral NV12 gray neutral at padded edges (max RGB spread=" + maxSpread + ")");

        // Read the actual shader output, including dither. A soft edge should gain
        // contrast, but a single code step or a hard black/white edge must not ring.
        byte[] Render(byte[] row, float strength)
        {
            var samples = Enumerable.Range(0, 64).Select(i => row[Math.Min(i % 8, 5)]).ToArray();
            using var plane = Texture(device, Format.R8_UNorm, 8, 8, samples, 8);
            using var planeView = new ShaderResourceView(device, plane);
            settings.Clarity = 1;
            settings.ClarityBlend = settings.ClarityBoost = 1;
            settings.Enhancement = strength;
            context.UpdateSubresource(ref settings, constants);
            context.PixelShader.SetShaderResources(0, planeView, uvView);
            context.Draw(3, 0);
            context.CopyResource(target, staging);
            var read = context.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                return Enumerable.Range(0, 6).Select(i => Marshal.ReadByte(read.DataPointer, 2 * read.RowPitch + i * 4)).ToArray();
            }
            finally { context.UnmapSubresource(staging, 0); }
        }
        byte[] edge = [72, 72, 100, 156, 184, 184];
        byte[] noise = [99, 100, 101, 100, 99, 100];
        byte[] hard = [0, 0, 0, 255, 255, 255];
        foreach (float strength in new[] { 0.60f, 1f })
        {
            var result = Render(edge, strength);
            var slope = result[3] - result[2];
            check(slope > 56 && slope <= 100 && Render(noise, strength).SequenceEqual(noise) &&
                  Render(hard, strength).SequenceEqual(hard),
                $"WARP clarity {strength:0.00} increases soft edge contrast (56 -> {slope}) without lifting flat noise or ringing on hard edges");
        }
    }

    private static Texture2D Texture(D3DDevice device, Format format, int width, int height, byte[] bytes, int pitch)
    {
        using var data = new DataStream(bytes.Length, true, true);
        data.Write(bytes, 0, bytes.Length); data.Position = 0;
        return new Texture2D(device, new Texture2DDescription { Width = width, Height = height, MipLevels = 1, ArraySize = 1,
            Format = format, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource, CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.None }, new DataRectangle(data.DataPointer, pitch));
    }
}
