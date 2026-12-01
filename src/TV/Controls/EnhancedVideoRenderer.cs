using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using SharpDX;
using SharpDX.Direct3D;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using TV.Services;
using TV.Services.Playback;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
using D3DDevice = SharpDX.Direct3D11.Device;

namespace TV.Controls;

public sealed class EnhancedVideoRenderer : UserControl, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RenderSettings
    {
        internal float SourceX, SourceY, OutputX, OutputY, PeakNits, Enhancement;
        internal int InputMode, ColorMode, Clarity, FullRange;
        internal float Width, Height, Reserved0, Reserved1, Reserved2, Reserved3;
    }

    private sealed class FrameBuffer : IDisposable
    {
        internal unsafe FrameBuffer(int[] planeSizes)
        {
            Planes = new nint[planeSizes.Length];
            for (var i = 0; i < planeSizes.Length; i++)
                Planes[i] = (nint)NativeMemory.AlignedAlloc((nuint)Math.Max(32, planeSizes[i]), 32);
            Handle = GCHandle.Alloc(this);
        }

        internal nint[] Planes { get; }
        internal GCHandle Handle { get; }
        internal bool InUse;

        public unsafe void Dispose()
        {
            foreach (var plane in Planes) if (plane != 0) NativeMemory.AlignedFree((void*)plane);
            if (Handle.IsAllocated) Handle.Free();
        }
    }

    private readonly object _frameSync = new();
    private readonly object _renderSync = new();
    private readonly ManualResetEventSlim _callbacksIdle = new(true);
    private readonly VideoColorRestorer _restorer = new();
    private readonly SwapChainPanel _panel = new();
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoUnlockCb _unlock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
    private readonly MediaPlayer.LibVLCVideoFormatCb _format;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
    private readonly List<FrameBuffer> _frames = [];
    private MediaPlayer? _player;
    private GCHandle _opaque;
    private VideoColorKind _color;
    private bool _clarity = true;
    private double _enhancementScale = 1;
    private double _frameCostMs;
    private int _outputWidth = 1;
    private int _outputHeight = 1;
    private int _width;
    private int _height;
    private int _pitchY;
    private int _pitchUv;
    private int _linesY;
    private int _linesUv;
    private bool _disposed;
    private bool _swapChainBound;
    private int _activeDisplayCallbacks;
    private int _presentedFrames;
    private FrameBuffer? _pendingFrame;
    private string _initializationStage = "device";

    private D3DDevice? _device;
    private DeviceContext? _context;
    private SwapChain1? _swapChain;
    private RenderTargetView? _renderTarget;
    private VertexShader? _vertexShader;
    private PixelShader? _pixelShader;
    private SamplerState? _sampler;
    private RasterizerState? _rasterizer;
    private D3DBuffer? _settings;
    private Texture2D? _sourceTexture0;
    private Texture2D? _sourceTexture1;
    private ShaderResourceView? _sourceView0;
    private ShaderResourceView? _sourceView1;
    private ShaderResourceView[]? _sourceViews;

    internal event EventHandler? Failed;
    internal double FrameCostMs => Volatile.Read(ref _frameCostMs);
    internal bool IsReady => _device is not null && _swapChain is not null && _renderTarget is not null;
    internal UIElement VideoPanel => _panel;

    public EnhancedVideoRenderer()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        _panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        _panel.VerticalAlignment = VerticalAlignment.Stretch;
        Content = _panel;
        _lock = LockFrame;
        _unlock = UnlockFrame;
        _display = DisplayFrame;
        _format = ConfigureFormat;
        _cleanup = CleanupFormat;
        Loaded += (_, _) => Initialize();
        Unloaded += (_, _) => UnbindSwapChain();
        SizeChanged += (_, _) => Resize();
        _panel.CompositionScaleChanged += (_, _) => UpdateCompositionScale();
    }

    internal void Attach(MediaPlayer player, VideoColorKind color, bool clarity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _player = player;
        _color = color;
        _clarity = clarity;
        Interlocked.Exchange(ref _presentedFrames, 0);
        if (!_opaque.IsAllocated) _opaque = GCHandle.Alloc(this);
        Initialize();
        CompositionTarget.Rendering -= RenderPendingFrame;
        CompositionTarget.Rendering += RenderPendingFrame;
        player.Scale = 1f;
        player.SetVideoCallbacks(_lock, _unlock, _display);
        player.SetVideoFormatCallbacks(_format, _cleanup);
    }

    internal void SetEnhancementScale(double value) =>
        Volatile.Write(ref _enhancementScale, double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1);

    internal void SetClarity(bool enabled) => _clarity = enabled;

    private uint ConfigureFormat(ref nint opaque, nint chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        try
        {
            if (_disposed || _player is null) return 0;
            width = Math.Max(2, (width + 1) & ~1u);
            height = Math.Max(2, (height + 1) & ~1u);
            var hdr = _color is VideoColorKind.Hdr10 or VideoColorKind.Hlg;
            _width = (int)width;
            _height = (int)height;
            if (hdr)
            {
                WriteFourCc(chroma, "P010");
                _pitchY = Align(_width * 2);
                _pitchUv = Align(_width);
                _linesY = Align(_height);
                _linesUv = Align((_height + 1) / 2);
                pitches = (uint)_pitchY;
                lines = (uint)_linesY;
                var pitchPlanes = MemoryMarshal.CreateSpan(ref pitches, 2);
                var linePlanes = MemoryMarshal.CreateSpan(ref lines, 2);
                pitchPlanes[1] = (uint)_pitchUv;
                linePlanes[1] = (uint)_linesUv;
            }
            else
            {
                WriteFourCc(chroma, "RV32");
                _pitchY = Align(_width * 4);
                _linesY = Align(_height);
                pitches = (uint)_pitchY;
                lines = (uint)_linesY;
            }
            Diagnostics.Log($"增强视频格式: input={width}x{height}, pitch={_pitchY}, lines={_linesY}, hdr={hdr}");
            opaque = GCHandle.ToIntPtr(_opaque);
            AllocateFrames();
            return 1;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频帧格式配置失败: {ex.GetType().Name}");
            return 0;
        }
    }

    private static int Align(int value) => (value + 31) & ~31;

    private static void WriteFourCc(nint destination, string value)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(value);
        Marshal.Copy(bytes, 0, destination, 4);
    }

    private void AllocateFrames()
    {
        lock (_frameSync)
        {
            foreach (var frame in _frames) frame.Dispose();
            _frames.Clear();
            var sizes = _color is VideoColorKind.Hdr10 or VideoColorKind.Hlg
                ? new[] { _pitchY * _linesY, _pitchUv * _linesUv }
                : new[] { _pitchY * _linesY };
            for (var i = 0; i < 3; i++) _frames.Add(new FrameBuffer(sizes));
        }
        lock (_renderSync) ReleaseSources();
    }

    private nint LockFrame(nint opaque, nint planes)
    {
        lock (_frameSync)
        {
            if (_disposed) return 0;
            var frame = _frames.FirstOrDefault(item => !item.InUse);
            if (frame is null) return 0;
            frame.InUse = true;
            for (var i = 0; i < frame.Planes.Length; i++) Marshal.WriteIntPtr(planes, i * nint.Size, frame.Planes[i]);
            return GCHandle.ToIntPtr(frame.Handle);
        }
    }

    private void UnlockFrame(nint opaque, nint picture, nint planes) { }

    private void DisplayFrame(nint opaque, nint picture)
    {
        if (picture == 0 || GCHandle.FromIntPtr(picture).Target is not FrameBuffer frame) return;
        lock (_frameSync)
        {
            if (_disposed)
            {
                frame.InUse = false;
                return;
            }
            if (_pendingFrame is { } obsolete)
            {
                obsolete.InUse = false;
                _pendingFrame = null;
            }
            _pendingFrame = frame;
        }
    }

    private void RenderPendingFrame(object? sender, object e)
    {
        if (_disposed) return;
        FrameBuffer? frame;
        lock (_frameSync)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
        }
        if (frame is null) return;
        Interlocked.Increment(ref _activeDisplayCallbacks);
        _callbacksIdle.Reset();
        try { RenderFrame(frame); }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频渲染失败: {ex}");
            Failed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            lock (_frameSync) frame.InUse = false;
            if (Interlocked.Decrement(ref _activeDisplayCallbacks) == 0 && !_disposed) _callbacksIdle.Set();
        }
    }

    private void DropPendingFrame()
    {
        lock (_frameSync)
        {
            if (_pendingFrame is { } frame) frame.InUse = false;
            _pendingFrame = null;
        }
    }

    private void RenderFrame(FrameBuffer frame)
    {
        if (_disposed) return;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_renderSync)
        {
            if (_device is null || _context is null || _swapChain is null || _renderTarget is null || _settings is null) return;
            EnsureSources();
            var p010 = _color is VideoColorKind.Hdr10 or VideoColorKind.Hlg;
            if (_sourceView0 is null || _sourceViews is null || (p010 && _sourceView1 is null)) return;
            if (p010)
            {
                _context.UpdateSubresource(new DataBox(frame.Planes[0], _pitchY, 0), _sourceTexture0, 0);
                _context.UpdateSubresource(new DataBox(frame.Planes[1], _pitchUv, 0), _sourceTexture1, 0);
            }
            else _context.UpdateSubresource(new DataBox(frame.Planes[0], _pitchY, 0), _sourceTexture0, 0);
            var tone = p010
                ? _restorer.ObserveP010(frame.Planes[0], _pitchY, _width, _height, _color, Volatile.Read(ref _enhancementScale), Environment.TickCount64)
                : new VideoToneMapSettings(1000, 100, Volatile.Read(ref _enhancementScale));
            var outputWidth = Math.Max(1, Volatile.Read(ref _outputWidth));
            var outputHeight = Math.Max(1, Volatile.Read(ref _outputHeight));
            var sourceAspect = _width / (float)Math.Max(1, _height);
            var outputAspect = outputWidth / (float)outputHeight;
            var scaleX = sourceAspect < outputAspect ? sourceAspect / outputAspect : 1f;
            var scaleY = sourceAspect > outputAspect ? outputAspect / sourceAspect : 1f;
            var settings = new RenderSettings
            {
                SourceX = 1f / Math.Max(1, _width), SourceY = 1f / Math.Max(1, _height),
                OutputX = 1f / outputWidth, OutputY = 1f / outputHeight,
                PeakNits = (float)tone.PeakNits, Enhancement = (float)tone.EnhancementScale,
                InputMode = p010 ? 1 : 0, ColorMode = _color == VideoColorKind.Hlg ? 2 : 1,
                Clarity = _clarity ? 1 : 0, FullRange = 0, Width = outputWidth, Height = outputHeight,
                Reserved0 = _width, Reserved1 = _height, Reserved2 = scaleX, Reserved3 = scaleY
            };
            var mappedSettings = _context.MapSubresource(_settings, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { Marshal.StructureToPtr(settings, mappedSettings.DataPointer, false); }
            finally { _context.UnmapSubresource(_settings, 0); }
            _context.ClearRenderTargetView(_renderTarget, new RawColor4(0, 0, 0, 1));
            _context.Rasterizer.SetViewport(0, 0, outputWidth, outputHeight, 0, 1);
            _context.Rasterizer.State = _rasterizer;
            _context.OutputMerger.SetRenderTargets(_renderTarget);
            _context.VertexShader.Set(_vertexShader);
            _context.PixelShader.Set(_pixelShader);
            _context.PixelShader.SetConstantBuffer(0, _settings);
            _context.PixelShader.SetShaderResources(0, _sourceViews);
            _context.PixelShader.SetSampler(0, _sampler);
            _context.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;
            _context.Draw(3, 0);
            _swapChain.Present(1, PresentFlags.None);
            if (Interlocked.Increment(ref _presentedFrames) == 1)
                Diagnostics.Log($"增强视频首帧已提交: {_width}x{_height} -> {outputWidth}x{outputHeight}, mode={(p010 ? "P010" : "RV32")}");
            Volatile.Write(ref _frameCostMs, (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency);
        }
    }

    private void EnsureSources()
    {
        if (_device is null || _sourceView0 is not null || _width <= 0 || _height <= 0) return;
        var hdr = _color is VideoColorKind.Hdr10 or VideoColorKind.Hlg;
        _sourceTexture0 = CreateTexture(_device, hdr ? Format.R16_UNorm : Format.B8G8R8A8_UNorm, _width, _height);
        _sourceView0 = new ShaderResourceView(_device, _sourceTexture0);
        if (hdr)
        {
            _sourceTexture1 = CreateTexture(_device, Format.R16G16_UNorm, (_width + 1) / 2, (_height + 1) / 2);
            _sourceView1 = new ShaderResourceView(_device, _sourceTexture1);
        }
        _sourceViews = hdr ? [_sourceView0, _sourceView1!] : [_sourceView0];
    }

    private static Texture2D CreateTexture(D3DDevice device, Format format, int width, int height) =>
        new(device, new Texture2DDescription
        {
            Width = width, Height = height, ArraySize = 1, MipLevels = 1, Format = format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource, CpuAccessFlags = CpuAccessFlags.None, OptionFlags = ResourceOptionFlags.None
        });

    private void Initialize()
    {
        if (_disposed || XamlRoot is null) return;
        if (_device is not null)
        {
            if (_swapChain is null && IsLoaded && ActualWidth > 0 && ActualHeight > 0) CreateSwapChain();
            if (_swapChain is not null && IsLoaded && !_swapChainBound) BindSwapChain(_swapChain.NativePointer);
            return;
        }
        try
        {
            _initializationStage = "device";
            _device = new D3DDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport);
            _context = _device.ImmediateContext;
            _initializationStage = "shader";
            _vertexShader = new VertexShader(_device, NativeShaderCompiler.VertexShader);
            _pixelShader = new PixelShader(_device, NativeShaderCompiler.PixelShader);
            _initializationStage = "sampler";
            var sampler = SamplerStateDescription.Default();
            sampler.Filter = Filter.MinMagMipLinear;
            sampler.AddressU = sampler.AddressV = sampler.AddressW = TextureAddressMode.Clamp;
            _sampler = new SamplerState(_device, sampler);
            var rasterizer = RasterizerStateDescription.Default();
            rasterizer.CullMode = CullMode.None;
            _rasterizer = new RasterizerState(_device, rasterizer);
            _initializationStage = "constant-buffer";
            _settings = new D3DBuffer(_device, new BufferDescription
            {
                SizeInBytes = Marshal.SizeOf<RenderSettings>(), BindFlags = BindFlags.ConstantBuffer,
                Usage = ResourceUsage.Dynamic, CpuAccessFlags = CpuAccessFlags.Write, OptionFlags = ResourceOptionFlags.None
            });
            _initializationStage = "swapchain";
            if (IsLoaded && ActualWidth > 0 && ActualHeight > 0) CreateSwapChain();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频设备初始化失败 stage={_initializationStage}: {ex}");
            Failed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CreateSwapChain()
    {
        if (_device is null || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        UpdateOutputSize();
        var description = new SwapChainDescription1
        {
            Width = Volatile.Read(ref _outputWidth), Height = Volatile.Read(ref _outputHeight),
            Format = Format.B8G8R8A8_UNorm, Stereo = false, SampleDescription = new SampleDescription(1, 0),
            Usage = Usage.RenderTargetOutput, BufferCount = 2, SwapEffect = SwapEffect.FlipSequential,
            Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Unspecified, Flags = SwapChainFlags.None
        };
        using var dxgiDevice = _device.QueryInterface<SharpDX.DXGI.Device>();
        using var adapter = dxgiDevice.Adapter;
        using var factory = adapter.GetParent<Factory2>();
        _swapChain = new SwapChain1(CreateCompositionSwapChain(factory, dxgiDevice, in description));
        BindSwapChain(_swapChain.NativePointer);
        UpdateCompositionScale();
        CreateRenderTarget();
        Diagnostics.Log($"增强视频交换链已绑定: {description.Width}x{description.Height}");
    }

    private static nint CreateCompositionSwapChain(Factory2 factory, SharpDX.DXGI.Device device, in SwapChainDescription1 description)
    {
        var table = Marshal.ReadIntPtr(factory.NativePointer);
        var method = Marshal.GetDelegateForFunctionPointer<CreateSwapChainForComposition>(Marshal.ReadIntPtr(table, 24 * nint.Size));
        var result = method(factory.NativePointer, device.NativePointer, in description, 0, out var swapChain);
        if (result < 0) Marshal.ThrowExceptionForHR(result);
        return swapChain;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSwapChainForComposition(nint factory, nint device, in SwapChainDescription1 description,
        nint restrictToOutput, out nint swapChain);

    private void UpdateCompositionScale()
    {
        if (_swapChain is null) return;
        try
        {
            var scaleX = _panel.CompositionScaleX;
            var scaleY = _panel.CompositionScaleY;
            if (scaleX <= 0 || !float.IsFinite(scaleX)) scaleX = 1;
            if (scaleY <= 0 || !float.IsFinite(scaleY)) scaleY = 1;
            using var swapChain = _swapChain.QueryInterface<SwapChain2>();
            swapChain.MatrixTransform = new RawMatrix3x2 { M11 = 1f / scaleX, M22 = 1f / scaleY };
            Diagnostics.Log($"增强视频输出比例: composition={scaleX:0.###}x{scaleY:0.###}, matrix={swapChain.MatrixTransform.M11:0.###}x{swapChain.MatrixTransform.M22:0.###}");
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频输出比例更新失败: {ex.GetType().Name}");
            Failed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void BindSwapChain(nint swapChain)
    {
        if (_panel is not WinRT.IWinRTObject managed) throw new InvalidOperationException("WinUI 视频面板没有原生引用。");
        nint panel = 0;
        try
        {
            var iid = typeof(ISwapChainPanelNative).GUID;
            var query = Marshal.QueryInterface(managed.NativeObject.ThisPtr, in iid, out panel);
            if (query < 0) Marshal.ThrowExceptionForHR(query);
            var table = Marshal.ReadIntPtr(panel);
            var set = Marshal.GetDelegateForFunctionPointer<SetSwapChain>(Marshal.ReadIntPtr(table, 3 * nint.Size));
            var result = set(panel, swapChain);
            if (result < 0) Marshal.ThrowExceptionForHR(result);
            _swapChainBound = swapChain != 0;
        }
        finally
        {
            if (panel != 0) Marshal.Release(panel);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChain(nint panel, nint swapChain);


    private void UnbindSwapChain()
    {
        if (!_swapChainBound) return;
        _swapChainBound = false;
        try { BindSwapChain(0); }
        catch (Exception ex) { Diagnostics.Log("增强视频交换链解除绑定失败: " + ex.GetType().Name); }
    }

    private void CreateRenderTarget()
    {
        if (_device is null || _swapChain is null) return;
        using var backBuffer = _swapChain.GetBackBuffer<Texture2D>(0);
        _renderTarget = new RenderTargetView(_device, backBuffer);
    }

    private void UpdateOutputSize()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        Volatile.Write(ref _outputWidth, Math.Max(1, (int)(ActualWidth * scale)));
        Volatile.Write(ref _outputHeight, Math.Max(1, (int)(ActualHeight * scale)));
    }

    private void Resize()
    {
        if (_swapChain is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            Initialize();
            return;
        }
        UpdateOutputSize();
        var width = Volatile.Read(ref _outputWidth);
        var height = Volatile.Read(ref _outputHeight);
        if (_swapChain.Description1.Width == width && _swapChain.Description1.Height == height) return;
        lock (_renderSync)
        {
            _renderTarget?.Dispose();
            _renderTarget = null;
            _swapChain.ResizeBuffers(2, width, height, Format.Unknown, SwapChainFlags.None);
            UpdateCompositionScale();
            CreateRenderTarget();
        }
    }

    private void CleanupFormat(ref nint opaque)
    {
        lock (_frameSync)
        {
            foreach (var frame in _frames) frame.Dispose();
            _frames.Clear();
        }
        lock (_renderSync) ReleaseSources();
    }

    private void ReleaseSources()
    {
        _sourceView0?.Dispose();
        _sourceView1?.Dispose();
        _sourceTexture0?.Dispose();
        _sourceTexture1?.Dispose();
        _sourceView0 = _sourceView1 = null;
        _sourceTexture0 = _sourceTexture1 = null;
        _sourceViews = null;
    }

    internal void DetachCallbacks()
    {
        CompositionTarget.Rendering -= RenderPendingFrame;
        var player = _player;
        _player = null;
        if (player is not null)
        {
            try { player.Scale = 0f; } catch (Exception ex) { Diagnostics.Log("恢复原生视频缩放: " + ex.GetType().Name); }
            try { libvlc_video_set_callbacks(player.NativeReference, 0, 0, 0, 0); }
            catch (Exception ex) { Diagnostics.Log("增强视频回调分离: " + ex.GetType().Name); }
            try { libvlc_video_set_format_callbacks(player.NativeReference, 0, 0); }
            catch (Exception ex) { Diagnostics.Log("增强视频格式分离: " + ex.GetType().Name); }
        }
        if (!_callbacksIdle.Wait(TimeSpan.FromSeconds(2)))
            Diagnostics.Log("增强视频回调退出等待超时。");
        DropPendingFrame();
    }

    private void Detach()
    {
        DetachCallbacks();
        nint opaque = 0;
        CleanupFormat(ref opaque);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Diagnostics.Log("Enhanced video dispose: detach");
        Detach();
        UnbindSwapChain();
        lock (_renderSync)
        {
            ReleaseSources();
            _renderTarget?.Dispose();
            _settings?.Dispose();
            _rasterizer?.Dispose();
            _sampler?.Dispose();
            _vertexShader?.Dispose();
            _pixelShader?.Dispose();
            _swapChain?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _renderTarget = null;
            _swapChain = null;
            _context = null;
            _device = null;
        }
        if (_opaque.IsAllocated) _opaque.Free();
        if (Volatile.Read(ref _activeDisplayCallbacks) == 0) _callbacksIdle.Dispose();
        Diagnostics.Log("Enhanced video dispose: completed");
    }

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    private static extern void libvlc_video_set_callbacks(nint player, nint lockCallback, nint unlockCallback, nint displayCallback, nint opaque);

    [DllImport("libvlc", CallingConvention = CallingConvention.Cdecl)]
    private static extern void libvlc_video_set_format_callbacks(nint player, nint formatCallback, nint cleanupCallback);

    [ComImport]
    [Guid("63AAD0B8-7C24-40FF-85A8-640D944CC325")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        void SetSwapChain(nint swapChain);
    }
}
