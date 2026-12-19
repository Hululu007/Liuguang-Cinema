using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LibVLCSharp.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using TV.Services;
using TV.Services.Playback;
using TV.Views;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
using D3DDevice = SharpDX.Direct3D11.Device;

namespace TV.Controls;

public sealed class EnhancedVideoRenderer : UserControl, IDisposable
{
    private const int InitialPoolFrames = 6;
    internal static string LastDetectedGpuAdapter { get; private set; } = string.Empty;
    internal static string LastTelemetrySummary { get; private set; } = string.Empty;
    private const double ClarityTransitionDurationMs = 650.0;
    private const int HrDeviceRemoved = unchecked((int)0x887A0005);
    private const int HrDeviceReset = unchecked((int)0x887A0007);
    private const int HrDeviceHung = unchecked((int)0x887A0006);
    // DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT (0x40), required before setting SwapChain2.MaximumFrameLatency.
    private const SwapChainFlags FrameLatencyWaitableFlag = (SwapChainFlags)0x40;

    private enum InputPixelFormat
    {
        Rv32 = 0,
        P010 = 1,
        Nv12 = 2
    }

    private enum FrameState
    {
        Free = 0,
        LockedByVlc = 1,
        PendingRender = 2,
        Rendering = 3,
        LastPresented = 4
    }

    private sealed class FrameBuffer : IDisposable
    {
        internal unsafe FrameBuffer(long id, int[] planeSizes, int generation)
        {
            Id = id;
            Generation = generation;
            Planes = new nint[planeSizes.Length];
            for (var i = 0; i < planeSizes.Length; i++)
                Planes[i] = (nint)NativeMemory.AlignedAlloc((nuint)Math.Max(64, planeSizes[i]), 64);
        }

        internal long Id { get; }
        internal int Generation { get; }
        internal nint[] Planes { get; }
        internal FrameState State;
        internal bool Unlocked;
        internal bool Retired;
        internal int ActiveReaders;
        internal long UnlockTick;
        private bool _disposed;

        public unsafe void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (var i = 0; i < Planes.Length; i++)
            {
                if (Planes[i] != 0)
                {
                    NativeMemory.AlignedFree((void*)Planes[i]);
                    Planes[i] = 0;
                }
            }
        }
    }

    private readonly object _frameSync = new();
    private readonly object _renderSync = new();
    private readonly ManualResetEventSlim _callbacksIdle = new(true);
    private readonly AutoResetEvent _renderSignal = new(false);
    private readonly VideoColorRestorer _restorer = new();
    private readonly SwapChainPanel _panel = new();
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoUnlockCb _unlock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
    private readonly MediaPlayer.LibVLCVideoFormatCb _format;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
    private readonly List<FrameBuffer> _frames = [];
    private readonly List<FrameBuffer> _retiredFrames = [];
    private readonly Dictionary<long, FrameBuffer> _frameMap = [];
    private long _nextFrameId;

    private Thread? _renderThread;
    private MediaPlayer? _player;
    private GCHandle _opaque;
    private VideoColorKind _color;
    private InputPixelFormat _inputFormat = InputPixelFormat.Nv12;
    private volatile bool _clarity = true;
    private volatile bool _outputHdrRequested;
    private bool _swapChainIsHdr;
    private int _swapChainBufferCount = 3;
    private SwapChainFlags _swapChainFlags = SwapChainFlags.None;
    private bool? _knownFullRange;
    private double? _masteringPeakNits;
    private double _enhancementScale = 1;
    private double _clarityBoost = 1.0;
    private volatile bool _motionAllowed = true;
    private volatile bool _clarityTransitionActive;
    private volatile bool _clarityPendingFirstFrameAnim;
    private long _clarityTransitionStartTick;
    private int _clarityTransitionDir = 1;
    private int _dynamicMaxPoolFrames = 12;
    private long _lastPoolGrowTick;
    private long _lastDisplayTick;
    private double _frameCostMs;
    private double _presentedFps;
    private long _droppedFrames;
    private long _fpsWindowStartTick;
    private int _fpsWindowFrames;
    private int _aspectModeIndex;
    private int _outputWidth = 1;
    private int _outputHeight = 1;
    private int _width;
    private int _height;
    private volatile bool _clarityEligible;
    private int _visibleWidth;
    private int _visibleHeight;
    private int _pitchY;
    private int _pitchUv;
    private int _linesY;
    private int _linesUv;
    private int[] _planeSizes = [];
    private int _formatGeneration;
    private int _redrawRequested;
    private int _seamlessTransition;
    private int _deviceRecoveries;
    private int _recoveryQueued;
    private volatile bool _disposed;
    private bool _swapChainBound;
    private int _activeRenderPasses;
    private int _presentedFrames;
    private FrameBuffer? _pendingFrame;
    private FrameBuffer? _lastPresentedFrame;
    private string _initializationStage = "device";
    private string _deviceKind = "D3D11";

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
    private int _sourceWidth;
    private int _sourceHeight;
    private InputPixelFormat _sourceFormat;

    internal event EventHandler? Failed;
    internal double FrameCostMs => Volatile.Read(ref _frameCostMs);
    internal double PresentedFps => Volatile.Read(ref _presentedFps);
#if WINUI_PLAYBACK_QA
    internal int RenderedForProbe => Volatile.Read(ref _presentedFrames);
    private long _lastQaLock, _lastQaUnlock, _lastQaDisplay;
    private void ObserveFrame(ref long stage, string name)
    {
        var tick = Environment.TickCount64;
        var last = Interlocked.Exchange(ref stage, tick);
        if (last > 0 && tick - last > 145)
            Diagnostics.Log($"QA output {name} gap={tick-last}ms lock={tick-_lastQaLock}ms unlock={tick-_lastQaUnlock}ms display={tick-_lastQaDisplay}ms");
    }
#endif
    internal long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    internal UIElement VideoPanel => _panel;

    internal string TelemetrySummary
    {
        get
        {
            var fmt = _inputFormat switch
            {
                InputPixelFormat.P010 => "P010",
                InputPixelFormat.Nv12 => "NV12",
                _ => "RV32"
            };
            var hdrOut = _swapChainIsHdr ? "10-bit PQ" : "sRGB";
            var fps = PresentedFps;
            var cost = FrameCostMs;
            var dropped = DroppedFrames;
            var colorLabel = VideoColorCompatibility.DescribeColorKind(_color);
            var clarityLabel = _clarity && _clarityEligible ? " · 清晰度增强" : "";
            var fpsLabel = fps > 0.5 ? $" · {fps:0.#}fps" : "";
            var dropLabel = dropped > 0 ? $" · 丢帧 {dropped}" : "";
            return $"自研渲染({fmt}->{hdrOut}·{_deviceKind}) · {cost:0.00}ms{fpsLabel}{dropLabel} · {colorLabel}{clarityLabel}";
        }
    }

    public EnhancedVideoRenderer()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Margin = new Thickness(0);
        Padding = new Thickness(0);
        _panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        _panel.VerticalAlignment = VerticalAlignment.Stretch;
        _panel.Margin = new Thickness(0);
        Content = _panel;
        _lock = LockFrame;
        _unlock = UnlockFrame;
        _display = DisplayFrame;
        _format = ConfigureFormat;
        _cleanup = CleanupFormat;
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (IsLoaded) Resize();
        };
        Loaded += (_, _) => { Initialize(); ScheduleResize(); };
        Unloaded += (_, _) => { _resizeTimer.Stop(); UnbindSwapChain(); };
        SizeChanged += (_, _) => ScheduleResize();
        _panel.CompositionScaleChanged += (_, _) => ScheduleResize();
    }

    internal void Attach(
        MediaPlayer player,
        VideoColorKind color,
        bool clarity,
        bool outputHdr = false,
        bool? fullColorRange = null,
        double? masteringPeakNits = null,
        int aspectModeIndex = 0,
        int visibleWidth = 0,
        int visibleHeight = 0,
        bool animateClarityOnFirstFrame = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _player = player;
        lock (_renderSync)
        {
            _color = color;
            _knownFullRange = fullColorRange;
            _masteringPeakNits = masteringPeakNits;
            _restorer.Reset(masteringPeakNits, fullColorRange ?? (color == VideoColorKind.DolbyVisionProfile5 ? true : null));
        }
        _clarityEligible = false;
        _clarity = clarity;
        _motionAllowed = MotionService.CanAnimate;
        _clarityTransitionActive = false;
        _clarityPendingFirstFrameAnim = animateClarityOnFirstFrame && clarity && _motionAllowed;
        Volatile.Write(ref _aspectModeIndex, Math.Clamp(aspectModeIndex, 0, 4));
        Volatile.Write(ref _visibleWidth, Math.Max(0, visibleWidth));
        Volatile.Write(ref _visibleHeight, Math.Max(0, visibleHeight));
        Interlocked.Exchange(ref _presentedFrames, 0);
        Interlocked.Exchange(ref _droppedFrames, 0);
        Volatile.Write(ref _frameCostMs, 0);
        Volatile.Write(ref _presentedFps, 0);
        _fpsWindowStartTick = 0;
        _fpsWindowFrames = 0;
        if (!_opaque.IsAllocated) _opaque = GCHandle.Alloc(this);

        var wantHdr = outputHdr && VideoColorCompatibility.IsTenBitColor(color);
        var hdrChanged = _outputHdrRequested != wantHdr;
        _outputHdrRequested = wantHdr;

        Initialize();
        if (hdrChanged && _device is not null && _swapChain is not null && IsLoaded && ActualWidth > 0 && ActualHeight > 0)
            RecreateSwapChain();

        EnsureRenderThread();
        player.Scale = 1f;
        player.SetVideoCallbacks(_lock, _unlock, _display);
        player.SetVideoFormatCallbacks(_format, _cleanup);
    }

    internal void BeginSeamlessTransition() => Volatile.Write(ref _seamlessTransition, 1);

    internal void EndSeamlessTransition() => Volatile.Write(ref _seamlessTransition, 0);

    internal void SetEnhancementScale(double value) =>
        Volatile.Write(ref _enhancementScale, double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1);

    internal void SetClarityBoost(double boost)
    {
        var clamped = double.IsFinite(boost) ? Math.Clamp(boost, 0.85, 1.35) : 1.0;
        var prev = Volatile.Read(ref _clarityBoost);
        if (Math.Abs(prev - clamped) < 0.02) return;
        Volatile.Write(ref _clarityBoost, clamped);
        if (_clarity) RequestRedraw();
    }

    internal void SetClarity(bool enabled, bool animate = true)
    {
        _motionAllowed = MotionService.CanAnimate;
        if (_clarity == enabled) return;
        _clarity = enabled;
        _clarityPendingFirstFrameAnim = false;
        if (animate && _clarityEligible && _motionAllowed && _lastPresentedFrame is not null)
        {
            _clarityTransitionDir = enabled ? 1 : -1;
            _clarityTransitionStartTick = Stopwatch.GetTimestamp();
            _clarityTransitionActive = true;
        }
        else
        {
            _clarityTransitionActive = false;
        }
        RequestRedraw();
    }

    internal void SetAspectMode(int aspectModeIndex)
    {
        var clamped = Math.Clamp(aspectModeIndex, 0, 4);
        if (Interlocked.Exchange(ref _aspectModeIndex, clamped) == clamped) return;
        RequestRedraw();
    }

    internal void SetVisibleVideoSize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        var prevW = Interlocked.Exchange(ref _visibleWidth, width);
        var prevH = Interlocked.Exchange(ref _visibleHeight, height);
        if (prevW != width || prevH != height) RequestRedraw();
    }

    private void RequestRedraw()
    {
        if (_disposed) return;
        Volatile.Write(ref _redrawRequested, 1);
        _renderSignal.Set();
    }

    private void EnsureRenderThread()
    {
        if (_renderThread is not null || _disposed) return;
        _renderThread = new Thread(RenderLoop)
        {
            Name = "EnhancedVideoRender",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _renderThread.Start();
    }

    private void RenderLoop()
    {
        while (!_disposed)
        {
            // New frames, resize, explicit redraw and disposal all signal this event.
            // Only the short clarity transition needs timed wakeups while paused.
            var animationTick = !_renderSignal.WaitOne(_clarityTransitionActive ? 16 : Timeout.Infinite);
            if (_disposed) break;

            while (!_disposed)
            {
                FrameBuffer? frame = null;
                var isRedraw = false;
                lock (_frameSync)
                {
                    if (_pendingFrame is not null)
                    {
                        frame = _pendingFrame;
                        _pendingFrame = null;
                        frame.State = FrameState.Rendering;
                        Volatile.Write(ref _redrawRequested, 0);
                    }
                    else if ((Interlocked.Exchange(ref _redrawRequested, 0) != 0 || (animationTick && _clarityTransitionActive)) &&
                             _lastPresentedFrame is not null)
                    {
                        frame = _lastPresentedFrame;
                        frame.State = FrameState.Rendering;
                        isRedraw = true;
                    }
                    if (frame is not null)
                    {
                        Interlocked.Increment(ref _activeRenderPasses);
                        _callbacksIdle.Reset();
                    }
                }
                if (frame is null) break;
                animationTick = false;

                var rendered = false;
                try
                {
                    rendered = RenderFrame(frame);
                }
                catch (SharpDXException ex) when (IsDeviceLost(ex.HResult))
                {
                    Diagnostics.Log($"增强视频 GPU 设备丢失 (0x{ex.HResult:X8})，尝试自动重建管线");
                    TriggerDeviceRecovery();
                }
                catch (Exception ex)
                {
                    Diagnostics.Log($"增强视频渲染失败: {ex}");
                    NotifyFailure();
                }
                finally
                {
                    lock (_frameSync)
                    {
                        if (frame.Retired || _disposed)
                        {
                            if (ReferenceEquals(_lastPresentedFrame, frame)) _lastPresentedFrame = null;
                            _retiredFrames.Remove(frame);
                            DisposeFrameLocked(frame);
                        }
                        else if (isRedraw)
                        {
                            frame.State = ReferenceEquals(_lastPresentedFrame, frame)
                                ? FrameState.LastPresented
                                : FrameState.Free;
                        }
                        else
                        {
                            // Keep latest frame retained (even if swapchain wasn't ready yet) so first Resize/Loaded paints immediately.
                            if (_lastPresentedFrame is { } previous && !ReferenceEquals(previous, frame))
                            {
                                if (previous.Retired)
                                {
                                    _retiredFrames.Remove(previous);
                                    DisposeFrameLocked(previous);
                                }
                                else if (previous.State == FrameState.LastPresented)
                                {
                                    previous.State = FrameState.Free;
                                }
                            }
                            _lastPresentedFrame = frame;
                            frame.State = FrameState.LastPresented;
                        }
                        if (Interlocked.Decrement(ref _activeRenderPasses) == 0 && !_disposed)
                            _callbacksIdle.Set();
                    }
                }

                // Animation-only redraws are paced by the timer. Real frames wake the worker independently.
                if (!rendered || isRedraw) break;
            }
        }
    }

    private static bool IsDeviceLost(int hr) => hr is HrDeviceRemoved or HrDeviceReset or HrDeviceHung;

    private void TriggerDeviceRecovery()
    {
        if (_disposed || Interlocked.CompareExchange(ref _recoveryQueued, 1, 0) != 0) return;
        if (Interlocked.Increment(ref _deviceRecoveries) > 2)
        {
            NotifyFailure();
            return;
        }
        if (!DispatcherQueue.TryEnqueue(RecoverDeviceOnUiThread))
            NotifyFailure();
    }

    private void RecoverDeviceOnUiThread()
    {
        try
        {
            if (_disposed) return;
            UnbindSwapChain();
            lock (_renderSync) ReleaseDeviceResources();
            Initialize();
            RequestRedraw();
            Diagnostics.Log($"增强视频 D3D11 管线重建完成 (attempt={_deviceRecoveries}, device={_deviceKind})");
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频管线重建失败: {ex.GetType().Name} 0x{ex.HResult:X8}");
            NotifyFailure();
        }
        finally
        {
            Interlocked.Exchange(ref _recoveryQueued, 0);
        }
    }

    private void NotifyFailure()
    {
        if (_disposed) return;
        Failed?.Invoke(this, EventArgs.Empty);
    }

    private uint ConfigureFormat(ref nint opaque, nint chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        try
        {
            if (_disposed || _player is null) return 0;
            width = Math.Max(2, (width + 1) & ~1u);
            height = Math.Max(2, (height + 1) & ~1u);

            var incomingFourCc = ReadFourCc(chroma);
            var useP010 = VideoColorCompatibility.IsTenBitColor(_color) || IsTenBitFourCc(incomingFourCc);
            var format = useP010 ? InputPixelFormat.P010 : InputPixelFormat.Nv12;

            lock (_frameSync)
            {
                _width = (int)width;
                _height = (int)height;
                _inputFormat = format;
                if (format == InputPixelFormat.P010)
                {
                    WriteFourCc(chroma, "P010");
                    _pitchY = Align(_width * 2);
                    // P010 UV plane is interleaved 16-bit U + 16-bit V = 4 bytes per 2 luma pixels (2 bytes per luma pixel).
                    _pitchUv = Align(((_width + 1) / 2) * 4);
                    _linesY = Align(_height);
                    _linesUv = Align((_height + 1) / 2);
                    pitches = (uint)_pitchY;
                    lines = (uint)_linesY;
                    var pitchPlanes = MemoryMarshal.CreateSpan(ref pitches, 2);
                    var linePlanes = MemoryMarshal.CreateSpan(ref lines, 2);
                    pitchPlanes[1] = (uint)_pitchUv;
                    linePlanes[1] = (uint)_linesUv;
                    _planeSizes = [_pitchY * _linesY, _pitchUv * _linesUv];
                }
                else
                {
                    WriteFourCc(chroma, "NV12");
                    _pitchY = Align(_width);
                    // NV12 UV plane is interleaved 8-bit U + 8-bit V = 2 bytes per 2 luma pixels (= width bytes).
                    _pitchUv = Align(((_width + 1) / 2) * 2);
                    _linesY = Align(_height);
                    _linesUv = Align((_height + 1) / 2);
                    pitches = (uint)_pitchY;
                    lines = (uint)_linesY;
                    var pitchPlanes = MemoryMarshal.CreateSpan(ref pitches, 2);
                    var linePlanes = MemoryMarshal.CreateSpan(ref lines, 2);
                    pitchPlanes[1] = (uint)_pitchUv;
                    linePlanes[1] = (uint)_linesUv;
                    _planeSizes = [_pitchY * _linesY, _pitchUv * _linesUv];
                }
                AllocateFramesLocked();
            }

            Diagnostics.Log($"增强视频格式: input={width}x{height}, src={incomingFourCc}, format={format}, color={_color}, pitchY={_pitchY}, pitchUv={_pitchUv}, lines={_linesY}/{_linesUv}");
            opaque = GCHandle.ToIntPtr(_opaque);
            lock (_renderSync) ReleaseSources();
            return 1;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频帧格式配置失败: {ex.GetType().Name}");
            return 0;
        }
    }

    private static int Align(int value) => (value + 63) & ~63;

    private static string ReadFourCc(nint source)
    {
        if (source == 0) return string.Empty;
        Span<byte> bytes = stackalloc byte[4];
        for (var i = 0; i < 4; i++) bytes[i] = Marshal.ReadByte(source, i);
        Span<char> chars = stackalloc char[4];
        for (var i = 0; i < 4; i++)
        {
            var b = bytes[i];
            chars[i] = b is >= 0x20 and <= 0x7E ? (char)b : '?';
        }
        return new string(chars);
    }

    internal static bool IsTenBitFourCc(string fourCc) => fourCc switch
    {
        "P010" or "P016" or "I0AL" or "I0AB" or "I2AL" or "I2AB" or "I4AL" or "I4AB" or "Y210" or "Y410" or "DX10" => true,
        _ => false
    };

    private static void WriteFourCc(nint destination, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        Marshal.Copy(bytes, 0, destination, 4);
    }

    private FrameBuffer CreateFrameLocked()
    {
        var frame = new FrameBuffer(Interlocked.Increment(ref _nextFrameId), _planeSizes, _formatGeneration);
        _frameMap[frame.Id] = frame;
        return frame;
    }

    private void DisposeFrameLocked(FrameBuffer frame)
    {
        if (frame.ActiveReaders > 0 || frame.State == FrameState.Rendering ||
            frame.State == FrameState.LockedByVlc && !frame.Unlocked)
        {
            frame.Retired = true;
            if (!_retiredFrames.Contains(frame)) _retiredFrames.Add(frame);
            return;
        }
        _retiredFrames.Remove(frame);
        _frameMap.Remove(frame.Id);
        frame.Dispose();
    }

    private void AllocateFramesLocked()
    {
        RetireAllFramesLocked();
        _formatGeneration++;
        long frameBytes = 0;
        for (var i = 0; i < _planeSizes.Length; i++) frameBytes += _planeSizes[i];
        _dynamicMaxPoolFrames = frameBytes >= 12L * 1024 * 1024 ? 12 : 16;
        _lastPoolGrowTick = Environment.TickCount64;
        _lastDisplayTick = 0;
        for (var i = 0; i < InitialPoolFrames; i++) _frames.Add(CreateFrameLocked());
    }

    private void RetireAllFramesLocked()
    {
        _pendingFrame = null;
        _lastPresentedFrame = null;
        foreach (var frame in _frames)
        {
            frame.Retired = true;
            if (frame.State == FrameState.Rendering || frame.State == FrameState.LockedByVlc && !frame.Unlocked || frame.ActiveReaders > 0)
            {
                if (!_retiredFrames.Contains(frame)) _retiredFrames.Add(frame);
            }
            else
                DisposeFrameLocked(frame);
        }
        _frames.Clear();
    }

    private nint LockFrame(nint opaque, nint planes)
    {
        try
        {
#if WINUI_PLAYBACK_QA
            ObserveFrame(ref _lastQaLock, "lock");
#endif
            lock (_frameSync)
            {
                if (_disposed || _planeSizes.Length == 0 || planes == 0) return 0;

                FrameBuffer? frame = null;
                for (var i = 0; i < _frames.Count; i++)
                {
                    if (_frames[i].State == FrameState.Free)
                    {
                        frame = _frames[i];
                        break;
                    }
                }

                // Trim excess transient pool frames back to InitialPoolFrames after 10s of steady playback.
                var tickNow = Environment.TickCount64;
                if (_frames.Count > InitialPoolFrames && tickNow - _lastPoolGrowTick > 10_000)
                {
                    for (var i = _frames.Count - 1; i >= 0 && _frames.Count > InitialPoolFrames; i--)
                    {
                        var candidate = _frames[i];
                        if (candidate.State == FrameState.Free && !ReferenceEquals(candidate, frame))
                        {
                            _frames.RemoveAt(i);
                            DisposeFrameLocked(candidate);
                            break;
                        }
                    }
                }

                // Grow pool dynamically up to _dynamicMaxPoolFrames BEFORE reclaiming unlocked pictures
                // so future-PTS queued frames in LibVLC's FIFO are never overwritten prematurely.
                if (frame is null && _frames.Count < _dynamicMaxPoolFrames)
                {
                    frame = CreateFrameLocked();
                    _frames.Add(frame);
                    _lastPoolGrowTick = tickNow;
                }

                // Reclaim a picture only when LibVLC unlocked it >1500ms ago AND newer frames have already
                // been displayed since (proving it was dropped during seek/flush, never a paused/0.5x FIFO frame).
                if (frame is null && _lastDisplayTick > 0)
                {
                    for (var i = 0; i < _frames.Count; i++)
                    {
                        var candidate = _frames[i];
                        if (!candidate.Retired &&
                            candidate.Generation == _formatGeneration &&
                            candidate.State == FrameState.LockedByVlc &&
                            candidate.Unlocked &&
                            candidate.UnlockTick < _lastDisplayTick - 1000 &&
                            tickNow - candidate.UnlockTick >= 1500)
                        {
                            frame = candidate;
                            break;
                        }
                    }
                }

                // Drop oldest unrendered pending frame before allocating transient overflow.
                if (frame is null && _pendingFrame is { } pending)
                {
                    _pendingFrame = null;
                    frame = pending;
                    Interlocked.Increment(ref _droppedFrames);
                }

                // Never return 0 with uninitialized planes (LibVLC 3 vmem crashes with 0xC0000005 on null plane writes):
                // allocate a one-shot retired overflow frame that frees itself immediately after unlock/display.
                if (frame is null)
                {
                    frame = CreateFrameLocked();
                    frame.Retired = true;
                    _retiredFrames.Add(frame);
                }

                frame.State = FrameState.LockedByVlc;
                frame.Unlocked = false;
                for (var i = 0; i < frame.Planes.Length; i++)
                    Marshal.WriteIntPtr(planes, i * nint.Size, frame.Planes[i]);
                return checked((nint)frame.Id);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频 LockFrame 异常: {ex.GetType().Name}");
            return 0;
        }
    }

    private void UnlockFrame(nint opaque, nint picture, nint planes)
    {
        if (picture == 0) return;
        try
        {
#if WINUI_PLAYBACK_QA
            ObserveFrame(ref _lastQaUnlock, "unlock");
#endif
            var id = picture.ToInt64();
            lock (_frameSync)
            {
                if (!_frameMap.TryGetValue(id, out var frame)) return;
                frame.Unlocked = true;
                frame.UnlockTick = Environment.TickCount64;
                if (frame.Retired && frame.State == FrameState.LockedByVlc)
                {
                    _retiredFrames.Remove(frame);
                    DisposeFrameLocked(frame);
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频 UnlockFrame 异常: {ex.GetType().Name}");
        }
    }

    private void DisplayFrame(nint opaque, nint picture)
    {
        if (picture == 0) return;
        try
        {
#if WINUI_PLAYBACK_QA
            ObserveFrame(ref _lastQaDisplay, "display");
#endif
            var id = picture.ToInt64();
            var shouldSignal = false;
            lock (_frameSync)
            {
                if (!_frameMap.TryGetValue(id, out var frame)) return;
                if (_disposed || frame.Retired || frame.Generation != _formatGeneration)
                {
                    if (frame.Retired)
                    {
                        _retiredFrames.Remove(frame);
                        DisposeFrameLocked(frame);
                    }
                    else
                    {
                        frame.State = FrameState.Free;
                    }
                    return;
                }
                if (_pendingFrame is { } obsolete && !ReferenceEquals(obsolete, frame))
                {
                    obsolete.State = FrameState.Free;
                    Interlocked.Increment(ref _droppedFrames);
                }
                _lastDisplayTick = Environment.TickCount64;
                frame.State = FrameState.PendingRender;
                _pendingFrame = frame;
                shouldSignal = true;
            }
            if (shouldSignal) _renderSignal.Set();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频 DisplayFrame 异常: {ex.GetType().Name}");
        }
    }

    private void DropPendingFrame()
    {
        lock (_frameSync)
        {
            if (_pendingFrame is { } frame)
            {
                if (frame.Retired)
                {
                    _retiredFrames.Remove(frame);
                    DisposeFrameLocked(frame);
                }
                else
                {
                    frame.State = FrameState.Free;
                }
                _pendingFrame = null;
            }
            Volatile.Write(ref _redrawRequested, 0);
        }
    }

    private bool RenderFrame(FrameBuffer frame)
    {
        if (_disposed) return false;
        int width, height, pitchY, pitchUv;
        InputPixelFormat inputFormat;
        lock (_frameSync)
        {
            if (frame.Retired || frame.Generation != _formatGeneration || _width <= 0 || _height <= 0)
                return false;
            width = _width;
            height = _height;
            pitchY = _pitchY;
            pitchUv = _pitchUv;
            inputFormat = _inputFormat;
        }

        var started = Stopwatch.GetTimestamp();
        lock (_renderSync)
        {
            if (_device is null || _context is null || _swapChain is null || _renderTarget is null || _settings is null)
                return false;

#if WINUI_PLAYBACK_QA
            var upload = Stopwatch.GetTimestamp();
#endif
            EnsureSources(width, height, inputFormat);
            if (_sourceView0 is null || _sourceViews is null || (inputFormat != InputPixelFormat.Rv32 && _sourceView1 is null))
                return false;

            if (inputFormat == InputPixelFormat.P010)
            {
                UploadPlane(_sourceTexture0!, frame.Planes[0], pitchY, width * 2, height);
                UploadPlane(_sourceTexture1!, frame.Planes[1], pitchUv, ((width + 1) / 2) * 4, (height + 1) / 2);
            }
            else if (inputFormat == InputPixelFormat.Nv12)
            {
                UploadPlane(_sourceTexture0!, frame.Planes[0], pitchY, width, height);
                UploadPlane(_sourceTexture1!, frame.Planes[1], pitchUv, ((width + 1) / 2) * 2, (height + 1) / 2);
            }
            else
            {
                UploadPlane(_sourceTexture0!, frame.Planes[0], pitchY, width * 4, height);
            }

#if WINUI_PLAYBACK_QA
            var settingsStart = Stopwatch.GetTimestamp();
#endif
            var visW = Volatile.Read(ref _visibleWidth);
            var visH = Volatile.Read(ref _visibleHeight);
            if (visW <= 0 || visW > width) visW = width;
            if (visH <= 0 || visH > height) visH = height;

            var enhancementScale = Volatile.Read(ref _enhancementScale);
            var color = _color;
            VideoToneMapSettings tone;
            if (inputFormat == InputPixelFormat.P010 &&
                color is VideoColorKind.Hdr10 or VideoColorKind.Hlg or VideoColorKind.DolbyVision or VideoColorKind.DolbyVisionProfile5)
            {
                tone = _restorer.ObserveP010(frame.Planes[0], pitchY, visW, visH, color, enhancementScale,
                    Environment.TickCount64, _knownFullRange, _masteringPeakNits);
            }
            else
            {
                tone = new VideoToneMapSettings(_masteringPeakNits ?? 1000, 100, enhancementScale, 203, _knownFullRange == true);
            }

            var outputWidth = Volatile.Read(ref _outputWidth);
            var outputHeight = Volatile.Read(ref _outputHeight);
            if (outputWidth <= 1 || outputHeight <= 1) return false;
            var aspectMode = Volatile.Read(ref _aspectModeIndex);
            var sourceAspect = aspectMode switch
            {
                1 => 16f / 9f,
                2 => 4f / 3f,
                3 => 21f / 9f,
                _ => visW / (float)Math.Max(1, visH)
            };
            var outputAspect = outputWidth / (float)outputHeight;
            float scaleX, scaleY;
            if (aspectMode == 4)
            {
                // 填充裁剪 (Fill & Crop): zoom along the shorter fit axis (< 1.0 magnifies UV window).
                scaleX = sourceAspect > outputAspect ? outputAspect / sourceAspect : 1f;
                scaleY = sourceAspect < outputAspect ? sourceAspect / outputAspect : 1f;
            }
            else
            {
                // 保持比例 (Letterbox / Pillarbox): ContentScale > 1.0 shrinks frame cleanly inside viewport.
                scaleX = sourceAspect < outputAspect ? outputAspect / sourceAspect : 1f;
                scaleY = sourceAspect > outputAspect ? sourceAspect / outputAspect : 1f;
            }

            var colorMode = color switch
            {
                VideoColorKind.DolbyVisionProfile5 => 3,
                VideoColorKind.Hdr10 or VideoColorKind.DolbyVision => 1,
                VideoColorKind.Hlg => 2,
                VideoColorKind.WideColorSdr => 4,
                _ => 0
            };

            // A previous visible size can outlive a track change by a few frames.
            // Allow decoder alignment padding only for a matching visible frame.
            var eligible = SmartPlaybackOrchestrator.FitsClarity(visW, visH) &&
                width - visW < 16 && height - visH < 16;
            _clarityEligible = eligible;
            if (!eligible) _clarityTransitionActive = false;
            var sharpen = eligible && _clarity;
            if (_clarityPendingFirstFrameAnim)
            {
                _clarityPendingFirstFrameAnim = false;
                if (sharpen && _motionAllowed)
                {
                    _clarityTransitionDir = 1;
                    _clarityTransitionStartTick = Stopwatch.GetTimestamp();
                    _clarityTransitionActive = true;
                }
            }

            float clarityBlend = sharpen ? 1f : 0f;
            float transitionProgress = -1f;
            float transitionDirection = sharpen ? 1f : -1f;
            if (eligible && _clarityTransitionActive)
            {
                var elapsedMs = (Stopwatch.GetTimestamp() - _clarityTransitionStartTick) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs >= ClarityTransitionDurationMs)
                {
                    _clarityTransitionActive = false;
                    transitionProgress = -1f;
                }
                else
                {
                    var t = Math.Clamp(elapsedMs / ClarityTransitionDurationMs, 0.0, 1.0);
                    var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                    transitionProgress = (float)eased;
                    transitionDirection = _clarityTransitionDir;
                }
            }

            var settings = new NativeShaderCompiler.VideoRenderSettings
            {
                SourceX = 1f / Math.Max(1, width),
                SourceY = 1f / Math.Max(1, height),
                OutputX = 1f / outputWidth,
                OutputY = 1f / outputHeight,
                PeakNits = (float)tone.PeakNits,
                Enhancement = (float)tone.EnhancementScale,
                InputMode = (int)inputFormat,
                ColorMode = colorMode,
                Clarity = sharpen ? 1 : 0,
                FullRange = tone.FullRange ? 1 : 0,
                OutputWidth = outputWidth,
                OutputHeight = outputHeight,
                SourceWidth = visW,
                SourceHeight = visH,
                ContentScaleX = scaleX,
                ContentScaleY = scaleY,
                VisibleUvX = Math.Clamp(visW / (float)Math.Max(1, width), 0.1f, 1f),
                VisibleUvY = Math.Clamp(visH / (float)Math.Max(1, height), 0.1f, 1f),
                TargetNits = (float)tone.TargetNits,
                OutputHdr = _swapChainIsHdr ? 1 : 0,
                ClarityBlend = clarityBlend,
                ClarityBoost = (float)Math.Clamp(Volatile.Read(ref _clarityBoost), 0.85, 1.35),
                TransitionProgress = transitionProgress,
                TransitionDirection = transitionDirection
            };

#if WINUI_PLAYBACK_QA
            var update = Stopwatch.GetTimestamp();
#endif
            var mappedSettings = _context.MapSubresource(_settings, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { Marshal.StructureToPtr(settings, mappedSettings.DataPointer, false); }
            finally { _context.UnmapSubresource(_settings, 0); }

            // Skip full-viewport clear when video fills the entire swapchain without letterbox/pillarbox bars.
            if (scaleX > 1.0005f || scaleY > 1.0005f)
                _context.ClearRenderTargetView(_renderTarget, new RawColor4(0, 0, 0, 1));
            _context.Rasterizer.SetViewport(0, 0, outputWidth, outputHeight, 0, 1);
            _context.Rasterizer.State = _rasterizer;
            _context.OutputMerger.SetRenderTargets(_renderTarget);
            _context.VertexShader.Set(_vertexShader);
            _context.PixelShader.Set(_pixelShader);
            _context.PixelShader.SetConstantBuffer(0, _settings);
            _context.PixelShader.SetShaderResources(0, _sourceViews);
            _context.PixelShader.SetSampler(0, _sampler);
            _context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            _context.Draw(3, 0);

            // DWM already synchronizes SwapChainPanel composition to monitor VSync; syncInterval=0 avoids 16ms stall.
#if WINUI_PLAYBACK_QA
            var submit = Stopwatch.GetTimestamp();
#endif
            _swapChain.Present(0, PresentFlags.None);

            var costMs = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
#if WINUI_PLAYBACK_QA
            if (costMs > 60)
            {
                static double Ms(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
                var done = Stopwatch.GetTimestamp();
                Diagnostics.Log($"QA output render={costMs:F1}ms mutex={Ms(started, upload):F1} " +
                    $"upload={Ms(upload, settingsStart):F1} setup={Ms(settingsStart, update):F1} " +
                    $"draw={Ms(update, submit):F1} present={Ms(submit, done):F1}");
            }
#endif
            var prevCost = Volatile.Read(ref _frameCostMs);
            Volatile.Write(ref _frameCostMs, prevCost <= 0.001 ? costMs : prevCost * 0.8 + costMs * 0.2);

            UpdateFpsCounter();

            if (Interlocked.Increment(ref _presentedFrames) == 1)
            {
                Volatile.Write(ref _seamlessTransition, 0);
                LastTelemetrySummary = TelemetrySummary;
                Diagnostics.Log($"增强视频首帧已提交: {visW}x{visH} (coded {width}x{height}) -> {outputWidth}x{outputHeight}, " +
                    $"mode={inputFormat}, color={color}(mode={colorMode}), hdrOut={_swapChainIsHdr}, cost={costMs:0.00}ms");
            }
            return true;
        }
    }

    private void UpdateFpsCounter()
    {
        var now = Environment.TickCount64;
        if (_fpsWindowStartTick == 0)
        {
            _fpsWindowStartTick = now;
            _fpsWindowFrames = 1;
            return;
        }
        _fpsWindowFrames++;
        var elapsed = now - _fpsWindowStartTick;
        if (elapsed >= 1000)
        {
            Volatile.Write(ref _presentedFps, _fpsWindowFrames * 1000d / elapsed);
            _fpsWindowStartTick = now;
            _fpsWindowFrames = 0;
        }
    }

    private void UploadPlane(Texture2D texture, nint sourcePtr, int sourcePitch, int rowBytes, int rows)
    {
        if (_context is null || sourcePtr == 0 || rows <= 0 || rowBytes <= 0) return;
        var box = _context.MapSubresource(texture, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                var src = (byte*)sourcePtr;
                var dst = (byte*)box.DataPointer;
                if (box.RowPitch == sourcePitch)
                {
                    var total = (long)sourcePitch * rows;
                    System.Buffer.MemoryCopy(src, dst, total, total);
                }
                else
                {
                    var copyBytes = Math.Min(rowBytes, Math.Min(sourcePitch, box.RowPitch));
                    for (var row = 0; row < rows; row++)
                        System.Buffer.MemoryCopy(src + (nint)row * sourcePitch, dst + (nint)row * box.RowPitch, box.RowPitch, copyBytes);
                }
            }
        }
        finally
        {
            _context.UnmapSubresource(texture, 0);
        }
    }

    private void EnsureSources(int width, int height, InputPixelFormat format)
    {
        if (_device is null || width <= 0 || height <= 0) return;
        if (_sourceView0 is not null && _sourceWidth == width && _sourceHeight == height && _sourceFormat == format) return;

        Texture2D? texture0 = null, texture1 = null;
        ShaderResourceView? view0 = null, view1 = null;
        try
        {
            if (format == InputPixelFormat.P010)
            {
                texture0 = CreateDynamicTexture(_device, Format.R16_UNorm, width, height);
                view0 = new ShaderResourceView(_device, texture0);
                texture1 = CreateDynamicTexture(_device, Format.R16G16_UNorm, (width + 1) / 2, (height + 1) / 2);
                view1 = new ShaderResourceView(_device, texture1);
            }
            else if (format == InputPixelFormat.Nv12)
            {
                texture0 = CreateDynamicTexture(_device, Format.R8_UNorm, width, height);
                view0 = new ShaderResourceView(_device, texture0);
                texture1 = CreateDynamicTexture(_device, Format.R8G8_UNorm, (width + 1) / 2, (height + 1) / 2);
                view1 = new ShaderResourceView(_device, texture1);
            }
            else
            {
                texture0 = CreateDynamicTexture(_device, Format.B8G8R8A8_UNorm, width, height);
                view0 = new ShaderResourceView(_device, texture0);
            }
            ReleaseSources();
            _sourceTexture0 = texture0;
            _sourceTexture1 = texture1;
            _sourceView0 = view0;
            _sourceView1 = view1;
            _sourceViews = view1 is null ? [view0!] : [view0!, view1];
            _sourceWidth = width;
            _sourceHeight = height;
            _sourceFormat = format;
        }
        catch
        {
            view1?.Dispose();
            view0?.Dispose();
            texture1?.Dispose();
            texture0?.Dispose();
            ReleaseSources();
            throw;
        }
    }

    private static Texture2D CreateDynamicTexture(D3DDevice device, Format format, int width, int height) =>
        new(device, new Texture2DDescription
        {
            Width = width,
            Height = height,
            ArraySize = 1,
            MipLevels = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CpuAccessFlags = CpuAccessFlags.Write,
            OptionFlags = ResourceOptionFlags.None
        });

    private void Initialize()
    {
        if (_disposed || XamlRoot is null) return;
        D3DDevice? device = null;
        DeviceContext? context = null;
        VertexShader? vertexShader = null;
        PixelShader? pixelShader = null;
        SamplerState? sampler = null;
        RasterizerState? rasterizer = null;
        D3DBuffer? settings = null;
        try
        {
            if (_device is not null)
            {
                if (_swapChain is not null && IsLoaded && ActualWidth > 0 && ActualHeight > 0 &&
                    _swapChainIsHdr != _outputHdrRequested)
                {
                    RecreateSwapChain();
                    return;
                }
                if (_swapChain is null && IsLoaded && ActualWidth > 0 && ActualHeight > 0) CreateSwapChain();
                if (_swapChain is not null && IsLoaded && !_swapChainBound) BindSwapChain(_swapChain.NativePointer);
                return;
            }
            _initializationStage = "device";
            device = CreateDeviceWithFallback(out var deviceKind);
            context = device.ImmediateContext;
            _initializationStage = "shader";
            vertexShader = new VertexShader(device, NativeShaderCompiler.VertexShader);
            pixelShader = new PixelShader(device, NativeShaderCompiler.PixelShader);
            _initializationStage = "sampler";
            var samplerDesc = SamplerStateDescription.Default();
            samplerDesc.Filter = Filter.MinMagMipLinear;
            samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW = TextureAddressMode.Clamp;
            sampler = new SamplerState(device, samplerDesc);
            var rasterizerDesc = RasterizerStateDescription.Default();
            rasterizerDesc.CullMode = CullMode.None;
            rasterizer = new RasterizerState(device, rasterizerDesc);
            _initializationStage = "constant-buffer";
            settings = new D3DBuffer(device, new BufferDescription
            {
                SizeInBytes = NativeShaderCompiler.RenderSettingsByteSize,
                BindFlags = BindFlags.ConstantBuffer,
                Usage = ResourceUsage.Dynamic,
                CpuAccessFlags = CpuAccessFlags.Write,
                OptionFlags = ResourceOptionFlags.None
            });
            lock (_renderSync)
            {
                _device = device;
                _deviceKind = deviceKind;
                _context = context;
                _vertexShader = vertexShader;
                _pixelShader = pixelShader;
                _sampler = sampler;
                _rasterizer = rasterizer;
                _settings = settings;
            }
            _initializationStage = "swapchain";
            if (IsLoaded && ActualWidth > 0 && ActualHeight > 0) CreateSwapChain();
        }
        catch (Exception ex)
        {
            if (_device is not null) lock (_renderSync) ReleaseDeviceResources();
            else
            {
                settings?.Dispose();
                rasterizer?.Dispose();
                sampler?.Dispose();
                pixelShader?.Dispose();
                vertexShader?.Dispose();
                context?.Dispose();
                device?.Dispose();
            }
            Diagnostics.Log($"增强视频设备初始化失败 stage={_initializationStage}: {ex}");
            NotifyFailure();
        }
    }

    private static D3DDevice CreateDeviceWithFallback(out string kind)
    {
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        try
        {
            kind = "D3D11";
            return new D3DDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, levels);
        }
        catch (SharpDXException) { }

        try
        {
            kind = "D3D11-Compat";
            return new D3DDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels);
        }
        catch (SharpDXException) { }

        kind = "WARP";
        return new D3DDevice(DriverType.Warp, DeviceCreationFlags.BgraSupport, levels);
    }

    private void RecreateSwapChain()
    {
        UnbindSwapChain();
        lock (_renderSync)
        {
            _renderTarget?.Dispose();
            _renderTarget = null;
            _swapChain?.Dispose();
            _swapChain = null;
            _swapChainIsHdr = false;
        }
        CreateSwapChain();
    }

    private void CreateSwapChain()
    {
        if (_device is null || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        UpdateOutputSize();
        var width = Volatile.Read(ref _outputWidth);
        var height = Volatile.Read(ref _outputHeight);

        using var dxgiDevice = _device.QueryInterface<SharpDX.DXGI.Device>();
        using var adapter = dxgiDevice.Adapter;
        try { LastDetectedGpuAdapter = adapter.Description.Description?.Trim('\0', ' ') ?? string.Empty; }
        catch { }
        using var factory = adapter.GetParent<Factory2>();

        SwapChain1? swapChain = null;
        var isHdr = false;
        var bufferCount = 3;
        var flags = SwapChainFlags.None;

        if (_outputHdrRequested)
        {
            var (hdrSc, hdrFlags) = TryCreateCompositionSwapChainWithLatency(factory, dxgiDevice, width, height, Format.R10G10B10A2_UNorm, 3, SwapEffect.FlipDiscard, AlphaMode.Ignore);
            if (hdrSc is not null)
            {
                if (TryEnablePqColorSpace(hdrSc))
                {
                    swapChain = hdrSc;
                    isHdr = true;
                    bufferCount = 3;
                    flags = hdrFlags;
                }
                else
                {
                    _outputHdrRequested = false;
                    hdrSc.Dispose();
                }
            }
        }

        if (swapChain is null)
        {
            _outputHdrRequested = false;
            (swapChain, flags) = TryCreateCompositionSwapChainWithLatency(factory, dxgiDevice, width, height, Format.B8G8R8A8_UNorm, 3, SwapEffect.FlipDiscard, AlphaMode.Ignore);
            bufferCount = 3;
        }
        if (swapChain is null)
        {
            (swapChain, flags) = TryCreateCompositionSwapChainWithLatency(factory, dxgiDevice, width, height, Format.B8G8R8A8_UNorm, 2, SwapEffect.FlipSequential, AlphaMode.Unspecified);
            bufferCount = 2;
        }
        if (swapChain is null)
            throw new InvalidOperationException("无法创建合成视频交换链。");

        // Cap DXGI frame queue latency to 2 frames only when the swapchain was created with FrameLatencyWaitableObject;
        // calling MaximumFrameLatency without that flag throws DXGI_ERROR_INVALID_CALL on every playback.
        if ((flags & FrameLatencyWaitableFlag) != 0)
        {
            try
            {
                using var swapChain2 = swapChain.QueryInterface<SwapChain2>();
                swapChain2.MaximumFrameLatency = 2;
            }
            catch (Exception ex) { Diagnostics.Log($"设置交换链最大帧延迟失败: {ex.GetType().Name}"); }
        }

        lock (_renderSync)
        {
            _swapChain = swapChain;
            _swapChainIsHdr = isHdr;
            _swapChainBufferCount = bufferCount;
            _swapChainFlags = flags;
            CreateRenderTarget();
        }
        BindSwapChain(swapChain.NativePointer);
        UpdateCompositionScale();
        RequestRedraw();
        Diagnostics.Log($"增强视频交换链已绑定: {width}x{height}, buffers={bufferCount}, hdr={isHdr}, device={_deviceKind}");
    }

    private static (SwapChain1? SwapChain, SwapChainFlags Flags) TryCreateCompositionSwapChainWithLatency(
        Factory2 factory,
        SharpDX.DXGI.Device device,
        int width,
        int height,
        Format format,
        int bufferCount,
        SwapEffect swapEffect,
        AlphaMode alphaMode)
    {
        if (TryCreateCompositionSwapChain(factory, device, width, height, format, bufferCount, swapEffect, alphaMode, FrameLatencyWaitableFlag) is { } waitable)
            return (waitable, FrameLatencyWaitableFlag);
        return (TryCreateCompositionSwapChain(factory, device, width, height, format, bufferCount, swapEffect, alphaMode, SwapChainFlags.None), SwapChainFlags.None);
    }

    private static SwapChain1? TryCreateCompositionSwapChain(
        Factory2 factory,
        SharpDX.DXGI.Device device,
        int width,
        int height,
        Format format,
        int bufferCount,
        SwapEffect swapEffect,
        AlphaMode alphaMode,
        SwapChainFlags flags = SwapChainFlags.None)
    {
        var description = new SwapChainDescription1
        {
            Width = width,
            Height = height,
            Format = format,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            Usage = Usage.RenderTargetOutput,
            BufferCount = bufferCount,
            SwapEffect = swapEffect,
            Scaling = Scaling.Stretch,
            AlphaMode = alphaMode,
            Flags = flags
        };
        try
        {
            var ptr = CreateCompositionSwapChain(factory, device, in description);
            return new SwapChain1(ptr);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryEnablePqColorSpace(SwapChain1 swapChain)
    {
        try
        {
            using var swapChain3 = swapChain.QueryInterfaceOrNull<SwapChain3>();
            if (swapChain3 is null) return false;
            var support = swapChain3.CheckColorSpaceSupport(ColorSpaceType.RgbFullG2084NoneP2020);
            if ((support & SwapChainColorSpaceSupportFlags.Present) == 0) return false;
            swapChain3.ColorSpace1 = ColorSpaceType.RgbFullG2084NoneP2020;
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"10-bit PQ 交换链色彩空间设置回退至 sRGB: {ex.GetType().Name}");
            return false;
        }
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

    private (float ScaleX, float ScaleY) ReadCompositionScale()
    {
        var fallback = (float)(XamlRoot?.RasterizationScale ?? 1.0);
        if (fallback <= 0 || !float.IsFinite(fallback)) fallback = 1f;
        var sx = _panel.CompositionScaleX;
        var sy = _panel.CompositionScaleY;
        if (sx <= 0 || !float.IsFinite(sx)) sx = fallback;
        if (sy <= 0 || !float.IsFinite(sy)) sy = fallback;
        return (sx, sy);
    }

    private void UpdateCompositionScale()
    {
        try
        {
            var (scaleX, scaleY) = ReadCompositionScale();
            lock (_renderSync)
            {
                if (_swapChain is null) return;
                using var swapChain = _swapChain.QueryInterface<SwapChain2>();
                swapChain.MatrixTransform = new RawMatrix3x2 { M11 = 1f / scaleX, M22 = 1f / scaleY };
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频输出比例更新失败: {ex.GetType().Name}");
            NotifyFailure();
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
        var (scaleX, scaleY) = ReadCompositionScale();
        Volatile.Write(ref _outputWidth, Math.Max(1, (int)Math.Ceiling(ActualWidth * scaleX)));
        Volatile.Write(ref _outputHeight, Math.Max(1, (int)Math.Ceiling(ActualHeight * scaleY)));
    }

    // Coalesce DPI and layout notifications. Never queue stale dimensions or block layout
    // behind an in-flight Present. The final tick reads the current panel size on the UI thread.
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };

    private void ScheduleResize()
    {
        if (!_disposed && IsLoaded && !_resizeTimer.IsEnabled) _resizeTimer.Start();
    }

    private void Resize()
    {
        if (_disposed) return;
        if (_swapChain is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            Initialize();
            return;
        }
        try
        {
            var resized = false;
            if (!Monitor.TryEnter(_renderSync))
            {
                ScheduleResize();
                return;
            }
            try
            {
                if (_swapChain is null) return;
                UpdateOutputSize();
                UpdateCompositionScale();
                var width = Volatile.Read(ref _outputWidth);
                var height = Volatile.Read(ref _outputHeight);
                if (_swapChain.Description1.Width != width || _swapChain.Description1.Height != height)
                {
                    _context?.OutputMerger.ResetTargets();
                    _renderTarget?.Dispose();
                    _renderTarget = null;
                    _swapChain.ResizeBuffers(_swapChainBufferCount, width, height, Format.Unknown, _swapChainFlags);
                    CreateRenderTarget();
                    resized = true;
                }
            }
            finally { Monitor.Exit(_renderSync); }
            if (resized || Volatile.Read(ref _seamlessTransition) == 0) RequestRedraw();
        }
        catch (SharpDXException ex) when (IsDeviceLost(ex.HResult))
        {
            Diagnostics.Log($"增强视频尺寸调整时 GPU 设备丢失 (0x{ex.HResult:X8})，触发重建");
            TriggerDeviceRecovery();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频交换链尺寸调整失败: {ex.GetType().Name} 0x{ex.HResult:X8}");
            NotifyFailure();
        }
    }

    private void CleanupFormat(ref nint opaque)
    {
        try
        {
            lock (_frameSync)
            {
                RetireAllFramesLocked();
                _planeSizes = [];
            }
            lock (_renderSync) ReleaseSources();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"增强视频 CleanupFormat 异常: {ex.GetType().Name}");
        }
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
        _sourceWidth = _sourceHeight = 0;
    }

    private void ReleaseDeviceResources()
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
        _settings = null;
        _rasterizer = null;
        _sampler = null;
        _vertexShader = null;
        _pixelShader = null;
        _swapChain = null;
        _context = null;
        _device = null;
        _swapChainIsHdr = false;
    }

    internal void DetachCallbacks()
    {
        var player = _player;
        _player = null;
        if (player is not null)
        {
            try
            {
                if (player.NativeReference != 0)
                {
                    try { player.Scale = 0f; } catch (Exception ex) { Diagnostics.Log("恢复原生视频缩放: " + ex.GetType().Name); }
                    try { libvlc_video_set_callbacks(player.NativeReference, 0, 0, 0, 0); }
                    catch (Exception ex) { Diagnostics.Log("增强视频回调分离: " + ex.GetType().Name); }
                    try { libvlc_video_set_format_callbacks(player.NativeReference, 0, 0); }
                    catch (Exception ex) { Diagnostics.Log("增强视频格式分离: " + ex.GetType().Name); }
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { Diagnostics.Log("增强视频分离异常: " + ex.GetType().Name); }
        }
        DropPendingFrame();
        if (!_callbacksIdle.Wait(TimeSpan.FromSeconds(2)))
            Diagnostics.Log("增强视频渲染退出等待超时。");
        // Release unmanaged frame buffers & GPU source textures between sessions so 150 MB of 4K planes
        // never lingers while the user browses other pages or switches back to native rendering.
        nint opaque = 0;
        CleanupFormat(ref opaque);
    }

    /// <summary>
    /// Passively harvests a downscaled BGRA preview frame from the most recently presented CPU plane
    /// (zero extra decoder, zero network, <0.3ms) so already-watched timeline buckets populate the
    /// seek thumbnail cache with zero audio/4K contention.
    /// </summary>
    internal unsafe bool TryCaptureCurrentFrameBgra(byte[] destination, int targetWidth, int targetHeight)
    {
        if (_disposed || destination.Length < targetWidth * targetHeight * 4 || targetWidth <= 0 || targetHeight <= 0)
            return false;
        FrameBuffer? frame;
        int srcW, srcH, pitchY, pitchUv;
        InputPixelFormat format;
        bool fullRange;
        lock (_frameSync)
        {
            frame = _lastPresentedFrame;
            if (frame is null || frame.Retired || frame.State == FrameState.Free || frame.Planes.Length < 2 ||
                frame.Planes[0] == 0 || frame.Planes[1] == 0)
                return false;
            srcW = Volatile.Read(ref _visibleWidth);
            srcH = Volatile.Read(ref _visibleHeight);
            if (srcW <= 0 || srcW > _width) srcW = _width;
            if (srcH <= 0 || srcH > _height) srcH = _height;
            pitchY = _pitchY;
            pitchUv = _pitchUv;
            format = _inputFormat;
            fullRange = _knownFullRange ?? false;
            if (srcW <= 0 || srcH <= 0 || pitchY <= 0 || pitchUv <= 0 || format == InputPixelFormat.Rv32)
                return false;
            Interlocked.Increment(ref _activeRenderPasses);
            frame.ActiveReaders++;
            _callbacksIdle.Reset();
        }
        try
        {
            var yPlane = (byte*)frame.Planes[0];
            var uvPlane = (byte*)frame.Planes[1];
            var isP010 = format == InputPixelFormat.P010;
            var dst = 0;
            for (var ty = 0; ty < targetHeight; ty++)
            {
                var sy = (ty * srcH) / targetHeight;
                var yRow = yPlane + (long)sy * pitchY;
                var uvRow = uvPlane + (long)(sy >> 1) * pitchUv;
                for (var tx = 0; tx < targetWidth; tx++)
                {
                    var sx = (tx * srcW) / targetWidth;
                    int yVal, cbVal, crVal;
                    if (isP010)
                    {
                        // P010 stores 10-bit samples in the upper bits of 16-bit LE words; high byte = 8-bit preview approx.
                        yVal = yRow[(sx << 1) + 1];
                        var uvIdx = (sx & ~1) << 1;
                        cbVal = uvRow[uvIdx + 1];
                        crVal = uvRow[uvIdx + 3];
                    }
                    else
                    {
                        yVal = yRow[sx];
                        var uvIdx = sx & ~1;
                        cbVal = uvRow[uvIdx];
                        crVal = uvRow[uvIdx + 1];
                    }
                    int c = fullRange ? yVal : ((yVal - 16) * 298) >> 8;
                    int d = cbVal - 128;
                    int e = crVal - 128;
                    int r = c + ((409 * e + 128) >> 8);
                    int g = c - ((100 * d + 208 * e - 128) >> 8);
                    int b = c + ((516 * d + 128) >> 8);
                    destination[dst] = (byte)Math.Clamp(b, 0, 255);
                    destination[dst + 1] = (byte)Math.Clamp(g, 0, 255);
                    destination[dst + 2] = (byte)Math.Clamp(r, 0, 255);
                    destination[dst + 3] = 255;
                    dst += 4;
                }
            }
            return true;
        }
        finally
        {
            lock (_frameSync)
            {
                frame.ActiveReaders--;
                if (frame.ActiveReaders == 0 && frame.Retired) DisposeFrameLocked(frame);
                if (Interlocked.Decrement(ref _activeRenderPasses) == 0 && !_disposed) _callbacksIdle.Set();
            }
        }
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
        _renderSignal.Set();
        Detach();
        var threadExited = true;
        if (_renderThread is { IsAlive: true } thread && thread != Thread.CurrentThread)
        {
            threadExited = thread.Join(TimeSpan.FromSeconds(2));
            if (!threadExited) Diagnostics.Log("增强视频渲染线程退出等待超时。");
        }
        _renderThread = null;
        UnbindSwapChain();
        lock (_frameSync)
        {
            foreach (var retired in _retiredFrames.ToArray()) DisposeFrameLocked(retired);
            _retiredFrames.Clear();
            foreach (var frame in _frames) DisposeFrameLocked(frame);
            _frames.Clear();
            _frameMap.Clear();
            _pendingFrame = null;
            _lastPresentedFrame = null;
        }
        lock (_renderSync) ReleaseDeviceResources();
        if (_opaque.IsAllocated) _opaque.Free();
        if (Volatile.Read(ref _activeRenderPasses) == 0) _callbacksIdle.Dispose();
        if (threadExited) _renderSignal.Dispose();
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
