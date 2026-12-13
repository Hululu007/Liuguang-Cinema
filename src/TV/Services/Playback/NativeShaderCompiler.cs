using System.Runtime.InteropServices;
using System.Text;

namespace TV.Services.Playback;

internal static class NativeShaderCompiler
{
    private const uint Strict = 1 << 1;
    private const uint OptimizationLevel3 = 1 << 15;
    private static readonly Lazy<byte[]> Vertex = new(() => Compile("VSMain", "vs_4_0"));
    private static readonly Lazy<byte[]> Pixel = new(() => Compile("PSMain", "ps_4_0"));

    internal static byte[] VertexShader => Vertex.Value;
    internal static byte[] PixelShader => Pixel.Value;

    [StructLayout(LayoutKind.Sequential)]
    internal struct VideoRenderSettings
    {
        internal float SourceX, SourceY, OutputX, OutputY;
        internal float PeakNits, Enhancement;
        internal int InputMode, ColorMode;
        internal int Clarity, FullRange;
        internal float OutputWidth, OutputHeight;
        internal float SourceWidth, SourceHeight, ContentScaleX, ContentScaleY;
        internal float VisibleUvX, VisibleUvY, TargetNits;
        internal int OutputHdr;
        internal float ClarityBlend, ClarityBoost, TransitionProgress, TransitionDirection;
    }

    internal static int RenderSettingsByteSize => Marshal.SizeOf<VideoRenderSettings>();

    private static byte[] Compile(string entryPoint, string profile)
    {
        using var stream = typeof(NativeShaderCompiler).Assembly.GetManifestResourceStream("TV.Assets.Shaders.EnhancedVideo.hlsl")
            ?? throw new InvalidOperationException("找不到内嵌的视频着色器。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var source = Encoding.UTF8.GetBytes(reader.ReadToEnd());
        var result = D3DCompile(source, (nuint)source.Length, "EnhancedVideo.hlsl", 0, 0,
            entryPoint, profile, Strict | OptimizationLevel3, 0, out var code, out var errors);
        try
        {
            if (result < 0)
                throw new InvalidOperationException("视频着色器编译失败：" + ReadBlob(errors));
            return ReadBlobBytes(code);
        }
        finally
        {
            if (errors != 0) Marshal.Release(errors);
            if (code != 0) Marshal.Release(code);
        }
    }

    private static string ReadBlob(nint blob)
    {
        if (blob == 0) return string.Empty;
        var size = GetBlobSize(blob);
        if (size == 0 || size > 1024 * 1024) return string.Empty;
        var bytes = new byte[(int)size];
        Marshal.Copy(GetBlobPointer(blob), bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        var size = GetBlobSize(blob);
        if (size == 0 || size > 16 * 1024 * 1024) throw new InvalidOperationException("视频着色器字节码无效。");
        var bytes = new byte[(int)size];
        Marshal.Copy(GetBlobPointer(blob), bytes, 0, bytes.Length);
        return bytes;
    }

    private static nint GetBlobPointer(nint blob) => InvokeBlob<GetBufferPointer>(blob, 3)(blob);
    private static nuint GetBlobSize(nint blob) => InvokeBlob<GetBufferSize>(blob, 4)(blob);

    private static T InvokeBlob<T>(nint instance, int slot) where T : Delegate
    {
        var table = Marshal.ReadIntPtr(instance);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, slot * nint.Size));
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint GetBufferPointer(nint instance);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSize(nint instance);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int D3DCompile(byte[] source, nuint sourceSize,
        [MarshalAs(UnmanagedType.LPStr)] string sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out nint code, out nint errors);
}
