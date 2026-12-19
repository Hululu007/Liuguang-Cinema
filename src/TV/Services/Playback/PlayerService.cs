using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using TV.Models;

namespace TV.Services.Playback;

internal enum VodSeekPhase { Draining, PausedTarget, Commit }

public sealed record PlaybackTrack(int Id, string? Name);
internal sealed record PlaybackTrackSelection(PlaybackTrack? Audio, PlaybackTrack? Subtitle, bool Paused = false, float Rate = 1,
    long AudioDelayUs = 0, long SubtitleDelayUs = 0);
public sealed record PlayerSnapshot(VLCState State, bool IsPlaying, long TimeMs, long LengthMs, bool CanSeek,
    float BufferingPercent, IReadOnlyList<PlaybackTrack> AudioTracks, IReadOnlyList<PlaybackTrack> SubtitleTracks,
    int AudioTrack, int SubtitleTrack, VideoFormat? VideoFormat, float Rate,
    long CapturedAtTimestamp = 0, string MediaInfo = "", long SeekGeneration = 0)
{
    internal bool AudioOnly { get; init; }
    internal bool AudioOutputUnavailable { get; init; }
    internal bool PositionPending { get; init; }
    internal AudioClockSample AudioClock { get; init; }
    internal bool DecoderFailureReported { get; init; }
    // The hardware decoder module itself failed, so libvlc silently fell back to software decoding while the
    // thread budget of the hardware path is still in effect. Only a software restart can fix the resulting starvation.
    internal bool HardwareDecoderUnavailable { get; init; }
    internal bool VideoConverterFailed { get; init; }
    internal double RawFrameRate { get; init; }
    internal string AudioInfo { get; init; } = string.Empty;
    public int Volume { get; init; }
    public long MediaGeneration { get; init; }
    internal bool CanControlTimeline => CanSeek && State is VLCState.Playing or VLCState.Paused or VLCState.Buffering;
}

public sealed record PlayerDiagnosticsSnapshot(
    string State,
    long Generation,
    string AudioBackend,
    bool HardwareDecoding,
    bool HardwareDecoderUnavailable,
    bool CustomVideoCallbacks,
    bool HasHdrSurface,
    int Volume,
    float Rate,
    int AudioTrack,
    int AudioTrackCount,
    int VideoWidth,
    int VideoHeight,
    double RawFrameRate,
    string MediaInfo,
    string AudioInfo,
    long AudioLateDrops,
    long AudioOutputFlushes,
    long AudioSilenceInserts,
    long AudioDriftCorrections,
    long AudioDeviceDisconnects,
    long AudioTrackRebinds,
    long PauseResumeCount,
    long PostPauseAudioAnomalies);

public sealed partial class PlayerService : IDisposable
{
    // Decoder workers are fixed for the lifetime of the input. Size them from
    // the source workload, never from the desktop refresh rate.
    internal static int DecoderThreads(PlaybackRequest request, bool hardware, int processors, double rate)
    {
        processors = Math.Max(1, processors);
        if (request.IsMusic) return 1;
        // Avoid queuing a second frame-thread behind a D3D11VA surface
        // on a high-rate, independently clocked video track.
        if (hardware && PreferSplitClock(request)) return 1;
        if (hardware) return Math.Min(processors, 2);
        var available = processors <= 2 ? processors : processors - (processors <= 6 ? 1 : 2);
        var height = Math.Max(request.MainVideoHeight, request.ResolvedQuality?.Height ?? 0);
        if (request.UsesNativeAdaptiveBitrate && request.AvailableVideoHeights is { Count: > 0 } heights)
            height = Math.Max(height, heights.Max());
        var fps = request.ResolvedQuality?.FrameRate is > 0 and var frames ? frames : 30;
        var speed = double.IsFinite(rate) && rate > 0 ? Math.Clamp(rate, 1, 4) : 1;
        var highRate = fps * speed > 40;
        // Codec workers also wait for reference frames. In the constrained
        // 1080p test, four workers started sooner and used less process CPU
        // than two, even with affinity limited to two logical processors.
        if (processors >= 2 && height is > 720 and <= 1080)
            available = Math.Max(available, 4);
        var target = height switch
        {
            <= 0 => 12, // Unknown direct files may be 4K. Avoid probing or reopening a live stream.
            <= 576 => highRate ? 3 : 2,
            <= 720 => highRate ? 4 : 3,
            <= 1080 => highRate ? 7 : 4,
            <= 1440 => highRate ? 10 : 7,
            _ => 12
        };
        if (VideoColorCompatibility.IsTenBitColor(request.ColorKind) || request.CurrentStreamBandwidthBps >= 20_000_000)
            target += 2;
        return Math.Min(available, Math.Min(12, target));
    }
    private readonly SemaphoreSlim _nativeGate = new(1, 1);
    private readonly object _stopSync = new();
    private readonly object _openingSync = new();
    private CancellationTokenSource? _openingCts;
    private readonly object _commandSync = new();
    private readonly object _coreSync = new();
    private readonly HashSet<LibVLC> _customCallbackRuntimes = [];
    // Callback runtimes never own a WinUI swap chain. Reuse the instance
    // when switching back, bounded by audio backend and live-frame mode.
    private readonly Dictionary<(int Audio, bool KeepDecodedFrames), LibVLC> _parkedCallbacks = [];
    private Task _commandTail = Task.CompletedTask;
    private LibVLC? _libVLC;
    private MediaPlayer? _mediaPlayer;
    private Media? _currentMedia;
    private MediaInput? _currentInput;
    private MagnetPlayback? _currentMagnet;
    private long _pendingStartPosition;
    private bool _startTimeOptionSet;
    private PlaybackSeek? _pendingSeek;
    private PlaybackSeek? _pausedHlsSeek;
    private bool _positionApplied;
    private readonly PlaybackPositionSync _positionSync = new();
    private readonly HlsVodClock _hlsClock = new();
    private HlsVodTimeline? _hlsTimeline;

    internal long GetRepeatTarget(PlaybackRequest? expected, long positionMs, long durationMs)
    {
        if (expected == null || !ReferenceEquals(expected, CurrentRequest)) return 0;
        var target = Volatile.Read(ref _hlsTimeline)?.SkipTarget(positionMs, durationMs) ?? 0;
        // The manifest may have been refreshed while the flyout was open.
        return target > 0 && expected.HlsVodTimelineProvider?.Invoke()?.SkipTarget(positionMs, durationMs) == target
            ? target : 0;
    }

    private long _nextHlsTimelineCheckMs;
    private bool _disposed;
    private string[]? _swapChainOptions;
    private nint _swapChain;
    private nint _deviceContext;
    private PlaybackTrackSelection? _pendingTracks;
    private int _trackAttempts;
    private Task? _stopTask;
    private int _stopping;
    private VideoFormat? _videoFormat;
    private double _rawFrameRate;
    private int _videoWidth;
    private int _videoHeight;
    private long _nextVideoInfoCheckMs;
    private int _videoInfoTrackId = -1;
    private bool _audioOnly;
    private int _audioOnlyReads;
    private PlaybackTrack? _lastStableAudioTrack;
    private bool _audioDisabledByUser;
    private long _audioTrackLostSinceMs;
    private long _nextAudioTrackRebindMs;
    private int _audioTrackRebindAttempts;
    private long _audioStableSinceMs;
    private long _audioRebindSuccessCount;
    private long _pausedAtTickMs;
    private int _pauseClockPrepared;
    private long _pauseSeekGeneration;
    private bool _startPausedOpen;
    private long _lastResumedAtTickMs;
    private long _lastAudioDeviceErrorTickMs;
    private long _lastOutputStoppedMs;
    private static readonly Task<AudioEndpoint.Readiness> NoWarmup = Task.FromResult(AudioEndpoint.Readiness.Unknown);
    private Task<AudioEndpoint.Readiness> _outputWarmup = NoWarmup;
    private AudioEndpoint.Handoff? _outputHandoff;
    private AudioEndpoint.DelayedOutput? _delayedOutput;

    internal bool TakeDelayedOutput(long generation) =>
        !IsStopping && !_disposed && AudioOutputMode == 0 &&
        generation == Volatile.Read(ref _playbackGeneration) &&
        Volatile.Read(ref _delayedOutput)?.TryTake(generation, Environment.TickCount64) == true;
    private bool _audioOutputUnavailable;
    private long _outputWarmupStartedMs;
    private int _warmupMode;
    private long _audioDeviceDisconnectCount;
    private long _pauseResumeCount;
    private long _postPauseAudioAnomalyCount;
    private int _audioOutputMode; // 0 = auto (WASAPI), 1 = compatibility (DirectSound via mmdevice)
    private int _coreAudioOutputMode;
    private volatile bool _keepDecodedFrames;
    private bool _coreKeepsDecodedFrames;
    private bool _initialVolumeApplied;
    private volatile bool _desiredPaused;
    private int _decoderFailureReported;
    private int _hardwareDecoderUnavailable;
    private int _videoConverterFailed;
    private long _lastAudioStarvationLogMs;
    private long _lastAudioPressureTickMs;
    private long _audioLateBurstWindowStartMs;
    private int _audioLateBurstCount;
    private const long NativeWarningWindowMs = 2_000;
    private readonly ConcurrentDictionary<string, NativeWarningThrottle> _nativeWarningWindows = new(StringComparer.Ordinal);
    private long _controlRevision;
    private long _firstReadyTickMs;
    private long _playbackGeneration;
    private string _mediaInfo = string.Empty;
    private string _audioInfo = string.Empty;
    private volatile bool _videoOutputReady;
    private int _bindingVideo;
    internal bool BindingVideoOutput => Volatile.Read(ref _bindingVideo) != 0;
    private int _snapshotReads;
    private int _volume = 85;
    private string? _aspectRatio;
    private string? _cropGeometry;
    private PlayerSnapshot _snapshot = new(VLCState.NothingSpecial, false, 0, 0, false, 100, [], [], -1, -1, null, 1);

    private readonly object _controlSync = new();
    private int _controlPumpScheduled;
    private int _pendingPauseState = -1; // -1 none, 0 play, 1 pause
    private PlaybackSeek? _pendingImmediateSeek;
    private long _seekGeneration;
    private long _appliedSeekGeneration;
    private long _nextImmediateSeekMs;
    private const long NativeSeekIntervalMs = 110;
    private int _pendingVolume = -1;
    private float _pendingRate = -1f;
    private long _pendingSubtitleDelayMs = long.MinValue;
    private long _pendingAudioDelayMs = long.MinValue;
    private long _audioDelayUs;
    private bool _audioDelayDirty;
    private long _subtitleDelayUs;
    private bool _subtitleDelayDirty;
    private bool _pendingGeometryUpdate;

    private static readonly object VlcInitSync = new();
    private static volatile bool _vlcRuntimeInitialized;
    // The first LibVLC instance sets the clock for the whole process, including preview and probe cores.
    internal const string PlaybackClockOption = "--clock-source=perf";
    // The nearest-neighbour resampler truncates every 1024-frame AAC block separately.
    // At 44.1 -> 48 kHz that discards ~0.9 s per half hour. Speex retains the fraction.
    internal const string ResamplerOption = "--audio-resampler=speex";

    private readonly MediaPlayer.LibVLCAudioPlayCb? _pcmOutput;

    // An in-process PCM consumer replaces the device for the whole lifetime of a player.
    // Keep the delegate rooted across native core changes. The desktop always uses the default constructor.
    internal PlayerService(MediaPlayer.LibVLCAudioPlayCb output) : this() =>
        _pcmOutput = output ?? throw new ArgumentNullException(nameof(output));

    public PlayerService()
    {
        // Defer LibVLC native initialization until EnsureInitializedAsync(swapChainOptions)
        // or first headless access, eliminating the redundant double-create startup cost & memory footprint.
    }

    internal static void EnsureVlcRuntimeInitialized()
    {
        if (_vlcRuntimeInitialized) return;
        lock (VlcInitSync)
        {
            if (_vlcRuntimeInitialized) return;
            // Always prefer the bundled libvlc runtime over any system-installed VLC to guarantee version compatibility across PCs.
            var bundledDir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
            if (Directory.Exists(bundledDir) && File.Exists(Path.Combine(bundledDir, "libvlc.dll")))
                Core.Initialize(bundledDir);
            else
                Core.Initialize();
            _vlcRuntimeInitialized = true;
        }
    }

    private (LibVLC libVLC, MediaPlayer player) CreateCore(string[]? swapChainOptions)
    {
#if WINUI_PLAYBACK_QA
        Diagnostics.Log("QA open runtime start");
#endif
        EnsureVlcRuntimeInitialized();
#if WINUI_PLAYBACK_QA
        Diagnostics.Log("QA open runtime loaded");
#endif
        var options = new List<string>
        {
            $"--network-caching={(App.PlayerOnly ? 1000 : NetworkCachingMs)}",
            $"--live-caching={(App.PlayerOnly ? 800 : LiveCachingMs)}",
            PlaybackClockOption,
            ResamplerOption,
            "--file-caching=300",
            "--disc-caching=300",
            "--no-osd",
            "--no-video-title-show",
            "--audio-replay-gain-mode=none",
            "--audio-filter=",
            "--mmdevice-passthrough=0",
#if WINUI_PLAYBACK_QA
            "--stats",
#else
            "--no-stats",
#endif
            "--no-snapshot-preview",
            "--no-metadata-network-access",
            "--no-lua"
        };
        // Keep the test-only PCM sink isolated even during libvlc construction.
        if (_pcmOutput is not null) options.Add("--aout=dummy");
#if WINUI_PLAYBACK_QA
        if (_pcmOutput != null && Environment.GetEnvironmentVariable("TV_QA_NATIVE_LOG") == "1")
            options.Add("--verbose=4");
#endif
        var backendMode = Volatile.Read(ref _audioOutputMode);
        if (backendMode == 1) options.Add("--mmdevice-backend=directsound");
        var keepDecodedFrames = _keepDecodedFrames;
        if (keepDecodedFrames) options.Add("--no-drop-late-frames");
        if (swapChainOptions is not null && !HasHdrSurface) options.Add("--d3d11-hdr-mode=never");
        if (swapChainOptions is not null) options.AddRange(swapChainOptions);
        var libVLC = swapChainOptions == null && _parkedCallbacks.Remove((backendMode, keepDecodedFrames), out var parked)
            ? parked : new LibVLC(options.ToArray());
#if WINUI_PLAYBACK_QA
        Diagnostics.Log("QA open instance loaded");
#endif
        libVLC.Log += OnNativeLog;
        _coreAudioOutputMode = backendMode;
        _coreKeepsDecodedFrames = keepDecodedFrames;
        var player = new MediaPlayer(libVLC) { EnableHardwareDecoding = HardwareDecoding, Volume = _volume };
#if WINUI_PLAYBACK_QA
        Diagnostics.Log("QA open player loaded");
#endif
        if (_pcmOutput is not null)
        {
            player.SetAudioFormat("S16N", 48000, 2);
            player.SetAudioCallbacks(_pcmOutput, null, null, null, null);
        }
        return (libVLC, player);
    }

    private MediaPlayer EnsurePlayerCore()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mediaPlayer is not null) return _mediaPlayer;
        lock (_coreSync)
        {
            if (_mediaPlayer is not null) return _mediaPlayer;
            (_libVLC, _mediaPlayer) = CreateCore(null);
            return _mediaPlayer;
        }
    }

    public async Task EnsureInitializedAsync(string[] swapChainOptions)
    {
        if (_disposed || _swapChainOptions is not null && _swapChainOptions.SequenceEqual(swapChainOptions)) return;
        _videoOutputReady = false;
        Diagnostics.Log("Video core reinitialization: query display");
        var hdrDisplay = VideoDisplay.IsHdrActive(App.Window.AppWindow.Id);
        var swapChain = VideoDisplay.RetainNativeReference(swapChainOptions, "winrt-swapchain");
        nint deviceContext = 0;
        Interlocked.Increment(ref _bindingVideo);
        Interlocked.Increment(ref _stopping);
        try
        {
            deviceContext = VideoDisplay.RetainNativeReference(swapChainOptions, "winrt-d3dcontext");
            Diagnostics.Log("Video core reinitialization: wait native queue");
            await RunNativeAsync(() =>
            {
                Diagnostics.Log("Video core reinitialization: stop old core");
                StopCore();
                Diagnostics.Log("Video core reinitialization: dispose media player");
                _mediaPlayer?.Dispose();
                Diagnostics.Log("Video core reinitialization: dispose libvlc");
                var retainVideoOutput = _libVLC is not null && _customCallbackRuntimes.Contains(_libVLC);
                DisposeLibVlcCore();
                _mediaPlayer = null;
                _libVLC = null;
                ReleaseVideoOutput(retainVideoOutput);
                Diagnostics.Log("Video core reinitialization: configure output");
                HasHdrSurface = _allowHdrSurface && hdrDisplay && VideoDisplay.TryEnableHdrOutput(swapChain);
                (_libVLC, _mediaPlayer) = CreateCore(swapChainOptions);
                _swapChainOptions = swapChainOptions;
                _swapChain = swapChain;
                _deviceContext = deviceContext;
                swapChain = deviceContext = 0;
                _mediaPlayer.EnableHardwareDecoding = HardwareDecoding;
                ApplyGeometryCore(_mediaPlayer);
            }, CancellationToken.None).ConfigureAwait(false);
            _videoOutputReady = true;
            Diagnostics.Log($"LibVLC initialized with VideoView swapchain, HDR surface={HasHdrSurface}");
        }
        catch
        {
            _swapChainOptions = null;
            _videoOutputReady = false;
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _stopping);
            Interlocked.Decrement(ref _bindingVideo);
            if (swapChain != 0) Marshal.Release(swapChain);
            if (deviceContext != 0) Marshal.Release(deviceContext);
        }
    }

#if WINUI_PLAYBACK_QA
    private int _qaFenceCalls;
#endif
    private void OnNativeLog(object? sender, LogEventArgs e)
    {
#if WINUI_PLAYBACK_QA
        if (e.Module == "direct3d11" && e.Message.StartsWith("waited ", StringComparison.Ordinal) &&
            e.Message.EndsWith(" ms for the render fence", StringComparison.Ordinal) &&
            e.Message.AsSpan(7).IndexOf(' ') is > 0 and var separator &&
            int.TryParse(e.Message.AsSpan(7, separator), out var fenceMs))
        {
            if (Interlocked.Increment(ref _qaFenceCalls) == 1 || fenceMs > 12)
                Diagnostics.Log($"QA GPU fence={fenceMs}ms");
        }
        if (e.Module is "main" or "avcodec" or "direct3d11" && e.Level >= LogLevel.Warning &&
            e.Message.Length < 240 && e.Message.IndexOfAny(['/', '\\', '?', '=', ':']) == -1 &&
            (e.Message.Contains("late", StringComparison.OrdinalIgnoreCase) ||
             e.Message.Contains("drop", StringComparison.OrdinalIgnoreCase) ||
             e.Message.Contains("skip", StringComparison.OrdinalIgnoreCase) ||
             e.Message.Contains("buffer", StringComparison.OrdinalIgnoreCase)))
            Diagnostics.Log($"QA {e.Module} warning {e.Message}");
        if (e.Module is "mmdevice" or "wasapi" or "directsound" or "d3d11va" or "avcodec" or "main" &&
            (e.Message.StartsWith("Buffering ", StringComparison.Ordinal) && e.Message.Contains("100%") ||
             e.Message.StartsWith("using audio ", StringComparison.Ordinal) ||
             e.Message.StartsWith("using video decoder ", StringComparison.Ordinal) ||
             e.Message.StartsWith("using hw ", StringComparison.Ordinal) ||
             e.Message.Contains("D3D11VA", StringComparison.OrdinalIgnoreCase) ||
             e.Message.StartsWith("Stream buffering done", StringComparison.Ordinal) ||
             e.Message.StartsWith("Decoder wait done", StringComparison.Ordinal) ||
             e.Message.StartsWith("first picture", StringComparison.Ordinal) ||
             e.Message.StartsWith("flushing buffers", StringComparison.Ordinal)))
            Diagnostics.Log($"QA {e.Module} {e.Message}");
#endif
        if (e.Module == "direct3d11" && e.Message.StartsWith("using colorspace ", StringComparison.Ordinal))
            Diagnostics.Log("LibVLC output " + e.Message);
        else if (e.Level >= LogLevel.Warning)
        {
            var isDeviceError = IsAudioDeviceDisconnectLog(e.Module, e.Message);
            if (isDeviceError)
            {
                Interlocked.Exchange(ref _lastAudioDeviceErrorTickMs, Environment.TickCount64);
                Interlocked.Increment(ref _audioDeviceDisconnectCount);
                Interlocked.Exchange(ref _lastAudioPressureTickMs, Environment.TickCount64);
            }
            var starvation = IsAudioResampleDriftLog(e.Module, e.Message) || IsAudioStarvationLog(e.Module, e.Message);
            if (starvation)
            {
                CountAudioEvent(e.Message);
                var resumedAt = Interlocked.Read(ref _lastResumedAtTickMs);
                if (resumedAt > 0 && Environment.TickCount64 - resumedAt <= 6000 &&
                    (e.Message.Contains("playing silence", StringComparison.Ordinal) ||
                     e.Message.Contains("flushing buffers", StringComparison.Ordinal)))
                {
                    Interlocked.Increment(ref _postPauseAudioAnomalyCount);
                }
            }
            // LibVLC raises repeated decoder/audio warnings from native worker threads.
            // Diagnostics.Log flushes synchronously, so logging every repeat stalls those
            // threads behind disk I/O. Keep one line per module per window and report how
            // many identical-window repeats were suppressed on the next emitted line.
            var now = Environment.TickCount64;
            if (starvation)
            {
                if (now - Interlocked.Read(ref _lastAudioStarvationLogMs) >= 5000)
                {
                    Interlocked.Exchange(ref _lastAudioStarvationLogMs, now);
                    Diagnostics.Log($"LibVLC {e.Level} {e.Module}: {e.Message}");
                }
            }
            else if (ShouldLogNativeWarning(e.Module, now, out var suppressed))
            {
                Diagnostics.Log(suppressed == 0
                    ? $"LibVLC {e.Level} {e.Module}: {e.Message}"
                    : $"LibVLC {e.Level} {e.Module}: {e.Message}（{NativeWarningWindowMs / 1000} 秒窗口内已抑制 {suppressed} 条同类日志）");
            }
        }
        else if (e.Module == "main" && e.Message.Contains("flushing buffers", StringComparison.Ordinal))
            CountAudioEvent(e.Message);

        if (_disposed || _stopping != 0 || _currentMedia is null) return;

        if (IsHardwareDecodeFailureLog(e.Module, e.Message))
            Interlocked.Exchange(ref _decoderFailureReported, 1);
        if (IsHardwareDecoderUnavailableLog(e.Module, e.Message))
            Interlocked.Exchange(ref _hardwareDecoderUnavailable, 1);
        if (IsVideoConverterFailureLog(e.Module, e.Message))
            Interlocked.Exchange(ref _videoConverterFailed, 1);
    }

    private bool ShouldLogNativeWarning(string? module, long now, out int suppressed) =>
        _nativeWarningWindows.GetOrAdd(module ?? string.Empty, static _ => new NativeWarningThrottle())
            .ShouldLog(now, out suppressed);

    // Lock-free per-module window: upper bits hold the window start tick, lower 16 bits
    // hold the suppressed count. Warning callbacks only perform one interlocked CAS.
    private sealed class NativeWarningThrottle
    {
        private const int SuppressedMask = 0xFFFF;
        private long _state;

        public bool ShouldLog(long now, out int suppressed)
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                var windowStart = state >> 16;
                var count = (int)(state & SuppressedMask);
                if (windowStart != 0 && now - windowStart < NativeWarningWindowMs)
                {
                    if (count < SuppressedMask)
                        Interlocked.CompareExchange(ref _state, state + 1, state);
                    suppressed = 0;
                    return false;
                }
                suppressed = count;
                if (Interlocked.CompareExchange(ref _state, now << 16, state) == state) return true;
            }
        }
    }

    // Audio pipeline events per playback, reported periodically instead of one throttled line at a time:
    // a late block that libvlc drops, an output flush (the device stream is stopped and restarted), the
    // silence libvlc inserts to bridge a gap, and a drift correction (resampling started).
    private readonly long[] _audioEvents = new long[4];
    private readonly long[] _loggedAudioEvents = new long[4];
    private long _nextAudioEventLogMs;
    private const int AudioLateDrop = 0, AudioOutputFlush = 1, AudioSilenceInsert = 2, AudioDriftCorrection = 3;

    private void CountAudioEvent(string message)
    {
        if (message.Contains("buffer too late", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _audioEvents[AudioLateDrop]);
            var now = Environment.TickCount64;
            var windowStart = Interlocked.Read(ref _audioLateBurstWindowStartMs);
            if (windowStart == 0 || now - windowStart > 2_000)
            {
                Interlocked.Exchange(ref _audioLateBurstWindowStartMs, now);
                Interlocked.Exchange(ref _audioLateBurstCount, 1);
            }
            else if (Interlocked.Increment(ref _audioLateBurstCount) >= 3)
            {
                Interlocked.Exchange(ref _lastAudioPressureTickMs, now);
            }
        }
        else if (message.Contains("flushing buffers", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _audioEvents[AudioOutputFlush]);
            Interlocked.Exchange(ref _lastAudioPressureTickMs, Environment.TickCount64);
        }
        else if (message.Contains("playing silence", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _audioEvents[AudioSilenceInsert]);
            Interlocked.Exchange(ref _lastAudioPressureTickMs, Environment.TickCount64);
        }
        else
        {
            Interlocked.Increment(ref _audioEvents[AudioDriftCorrection]);
        }
    }

    /// <summary>
    /// True briefly (5s) when the audio pipeline actively experienced severe distress
    /// (device disconnect, buffer flush, silence insertion, or burst late drops).
    /// Does not permanently disable hover thumbnails on healthy 2K/4K streams.
    /// </summary>
    internal bool IsAudioPipelineUnderPressure
    {
        get
        {
            var lastPressure = Interlocked.Read(ref _lastAudioPressureTickMs);
            return lastPressure > 0 && Environment.TickCount64 - lastPressure < 5_000;
        }
    }

    private void LogAudioEvents()
    {
        var now = Environment.TickCount64;
        if (now < _nextAudioEventLogMs) return;
        _nextAudioEventLogMs = now + 30_000;
        var changed = false;
        for (var i = 0; i < _audioEvents.Length; i++)
        {
            var count = Interlocked.Read(ref _audioEvents[i]);
            if (count == Volatile.Read(ref _loggedAudioEvents[i])) continue;
            Volatile.Write(ref _loggedAudioEvents[i], count);
            changed = true;
        }
        if (!changed) return;
        Diagnostics.Log($"音频管线状态: generation={_playbackGeneration}, 迟到丢包={Volatile.Read(ref _audioEvents[AudioLateDrop])}, " +
            $"输出重置={Volatile.Read(ref _audioEvents[AudioOutputFlush])}, 补静音={Volatile.Read(ref _audioEvents[AudioSilenceInsert])}, " +
            $"漂移校正={Volatile.Read(ref _audioEvents[AudioDriftCorrection])}");
    }

    internal static bool IsAudioDeviceDisconnectLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module == "mmdevice")
            return message.Contains("session disconnected", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("device removed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot get default device", StringComparison.OrdinalIgnoreCase);
        if (module == "wasapi")
            return message.Contains("0x88890004", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890010", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x800706CC", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot get current padding", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static bool IsAudioStarvationLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message) || module != "main") return false;
        return message.Contains("audio output is starving", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("playback way too late", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("playback way too early", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("too many audio buffers", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("buffer too late", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAudioResampleDriftLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message) || module != "main") return false;
        return message.Contains("playback too late", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("playback too early", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("timing screwed", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsHardwareDecodeFailureLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module is "d3d11va" or "dxva2")
            return message.Contains("Failed to create video decoder", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("CreateDevice failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Could not get a valid video output", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Failed to open", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Using output format", StringComparison.OrdinalIgnoreCase) &&
                       message.Contains("failed", StringComparison.OrdinalIgnoreCase);
        if (module == "direct3d11")
            return message.Contains("Display creation failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Could not get a valid video output", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static bool IsHardwareDecoderUnavailableLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module is not ("d3d11va" or "dxva2")) return false;
        // Note: "Unsupported bitdepth 10 for HEVC Main profile" is a routine d3d11va profile-enumeration warning
        // logged right before LibVLC continues to HEVC Main10 (DX10) and succeeds. Only treat real decoder
        // creation/device failures as hardware-decoder unavailability.
        return message.Contains("Failed to create video decoder", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("CreateDevice failed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("No decoder found", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsVideoConverterFailureLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module == "main")
            return message.Contains("Failed to create video converter", StringComparison.OrdinalIgnoreCase);
        if (module == "chain")
            return message.Contains("Too high level of recursion", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private void DisposeLibVlcCore()
    {
        if (_libVLC is null) return;
        _libVLC.Log -= OnNativeLog;
        if (_customCallbackRuntimes.Contains(_libVLC))
        {
            // LibVLC 3 can crash while disposing an instance that used managed frame callbacks.
            // Keep that instance referenced until process exit, when Windows reclaims the runtime.
            _parkedCallbacks[(_coreAudioOutputMode, _coreKeepsDecodedFrames)] = _libVLC;
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            GC.SuppressFinalize(_libVLC);
#pragma warning restore CA1816
            Diagnostics.Log("LibVLC custom-callback runtime retained until process exit");
            return;
        }
        _libVLC.Dispose();
    }

    internal void ReleaseVideoOutput(bool keepNativeReferences = false)
    {
        _videoOutputReady = false;
        var hasActiveCustomCallbacks = keepNativeReferences || (_libVLC is not null && _customCallbackRuntimes.Contains(_libVLC));
        if (!hasActiveCustomCallbacks)
        {
            if (_swapChain != 0) Marshal.Release(_swapChain);
            if (_deviceContext != 0) Marshal.Release(_deviceContext);
        }
        _swapChain = _deviceContext = 0;
        _swapChainOptions = null;
    }

    internal void MarkVideoOutputDetached()
    {
        _videoOutputReady = false;
        _swapChainOptions = null;
    }

    public LibVLC LibVLC
    {
        get
        {
            EnsurePlayerCore();
            return _libVLC!;
        }
    }

    public MediaPlayer MediaPlayer => EnsurePlayerCore();
    public PlaybackRequest? CurrentRequest { get; private set; }
    public float BufferingPercent { get; private set; } = 100;
    internal const int DefaultNetworkCachingMs = 3600;
    public int NetworkCachingMs { get; set; } = DefaultNetworkCachingMs;
    public int LiveCachingMs { get; set; } = 1500;
    public bool HardwareDecoding { get; set; } = true;
    private bool _allowHdrSurface = true;
    internal bool HasHdrSurface { get; private set; }
    internal bool IsVideoOutputReady => _videoOutputReady;
    internal bool IsCurrentVideoOutput(MediaPlayer? player) =>
        _videoOutputReady && !BindingVideoOutput && player != null && ReferenceEquals(player, Volatile.Read(ref _mediaPlayer));
    internal void AllowHdrOutput() => _allowHdrSurface = true;

    internal async Task DisableHdrOutputAsync(CancellationToken token)
    {
        if (!HasHdrSurface) return;
        var options = _swapChainOptions;
        _allowHdrSurface = false;
        HasHdrSurface = false;
        _swapChainOptions = null;
        if (options is not null) await EnsureInitializedAsync(options).ConfigureAwait(false);
    }
    public int AudioOutputMode
    {
        get => Volatile.Read(ref _audioOutputMode);
        set => Volatile.Write(ref _audioOutputMode, Math.Clamp(value, 0, 1));
    }

    internal string AudioBackendLabel => _pcmOutput != null ? "PCM (memory)" :
        (_libVLC is null ? AudioOutputMode : _coreAudioOutputMode) == 1 ? "DirectSound (mmdevice)" : "WASAPI (mmdevice)";

    // LibVLC 3 reads drop-late-frames from the output core. A cold D3D11
    // surface and the first present after a pause can cost several vblanks.
    // Keep those already decoded frames on the measured split MP4 path.
    // Decoder skipping, the audio clock and the normal stall guard stay active.
    internal static bool PreferCompleteSplitFrames(PlaybackRequest media, bool hardware, double rate) =>
        hardware && !media.ForceSoftwareDecoding && !media.UseCustomColorRendering && rate == 1 &&
        Math.Max(media.MainVideoHeight, media.ResolvedQuality?.Height ?? 0) is > 0 and <= 1440 &&
        media.ResolvedQuality?.FrameRate is not > 60 && PreferSplitClock(media);

    internal bool PreferCompleteLiveFrames(PlaybackRequest media, double rate) =>
        (HardwareDecoding && !media.ForceSoftwareDecoding || Environment.ProcessorCount >= 8) &&
        !media.IsMusic && !media.UseCustomColorRendering &&
        rate == 1 && media.LiveReplayFrom is null && media.StartPositionMs == 0 &&
        string.Equals(media.SiteKey, "FeiqLive", StringComparison.OrdinalIgnoreCase) &&
        Uri.TryCreate(media.Url, UriKind.Absolute, out var uri) && uri.Scheme is "rtmp" or "rtmps";

    internal async Task EnsureOutputModeAsync(PlaybackRequest media, double rate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _keepDecodedFrames = PreferCompleteLiveFrames(media, rate) ||
            PreferCompleteSplitFrames(media, HardwareDecoding, rate);
        bool Matches() => _coreAudioOutputMode == AudioOutputMode && _coreKeepsDecodedFrames == _keepDecodedFrames;
        if (_libVLC is null || Matches()) return;
        var swapChainOptions = _swapChainOptions;
        if (swapChainOptions is not null)
        {
            _swapChainOptions = null;
            await EnsureInitializedAsync(swapChainOptions).ConfigureAwait(false);
            return;
        }
        await RunNativeAsync(() =>
        {
            if (_libVLC is null || Matches()) return;
            StopCore();
            _mediaPlayer?.Dispose();
            DisposeLibVlcCore();
            _mediaPlayer = null;
            _libVLC = null;
            (_libVLC, _mediaPlayer) = CreateCore(null);
            ApplyGeometryCore(_mediaPlayer);
        }, token).ConfigureAwait(false);
    }

    // VideoView gives LibVLC WinRT D3D11 pointers at construction. Removing the
    // panel cannot remove those options. Never install vmem callbacks on that core.
    internal Task PrepareCallbackOutputAsync(CancellationToken token) => RunNativeAsync(() =>
    {
        if (_swapChain != 0 || _deviceContext != 0)
        {
            StopCore();
            _mediaPlayer?.Dispose();
            DisposeLibVlcCore();
            _mediaPlayer = null;
            _libVLC = null;
            ReleaseVideoOutput();
            HasHdrSurface = false;
        }
        EnsurePlayerCore();
    }, token);

    internal void MarkCustomCallbackRuntime()
    {
        if (_swapChain != 0 || _deviceContext != 0 || BindingVideoOutput)
            throw new InvalidOperationException("原生视频输出仍在使用。");
        EnsurePlayerCore();
        lock (_coreSync)
            if (_libVLC is not null) _customCallbackRuntimes.Add(_libVLC);
    }

    public PlayerDiagnosticsSnapshot CaptureDiagnosticsSnapshot()
    {
        var snap = _snapshot;
        var customCallbacks = false;
        lock (_coreSync) customCallbacks = _libVLC is not null && _customCallbackRuntimes.Contains(_libVLC);
        return new PlayerDiagnosticsSnapshot(
            snap.State.ToString(),
            Volatile.Read(ref _playbackGeneration),
            AudioBackendLabel,
            HardwareDecoding,
            Volatile.Read(ref _hardwareDecoderUnavailable) != 0,
            customCallbacks,
            HasHdrSurface,
            snap.Volume,
            snap.Rate,
            snap.AudioTrack,
            snap.AudioTracks.Count,
            _videoWidth,
            CurrentVideoHeight,
            _rawFrameRate,
            _mediaInfo,
            _audioInfo,
            Interlocked.Read(ref _audioEvents[AudioLateDrop]),
            Interlocked.Read(ref _audioEvents[AudioOutputFlush]),
            Interlocked.Read(ref _audioEvents[AudioSilenceInsert]),
            Interlocked.Read(ref _audioEvents[AudioDriftCorrection]),
            Interlocked.Read(ref _audioDeviceDisconnectCount),
            Interlocked.Read(ref _audioRebindSuccessCount),
            Interlocked.Read(ref _pauseResumeCount),
            Interlocked.Read(ref _postPauseAudioAnomalyCount));
    }
    public bool IsStopping => Volatile.Read(ref _stopping) > 0;
    public PlayerSnapshot LastSnapshot => Volatile.Read(ref _snapshot);
    internal event EventHandler<(int Width, int Height)>? VideoSizeDetected;

    public Task PlayAsync(PlaybackRequest request, CancellationToken cancellationToken = default) => PlayAsync(request, null, cancellationToken);

    internal async Task PlayAsync(PlaybackRequest request, PlaybackTrackSelection? tracks, CancellationToken cancellationToken)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_openingSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _openingCts?.Cancel();
            _openingCts = owner;
        }
        var warmup = NoWarmup;
        var opened = false;
        try
        {
            owner.Token.ThrowIfCancellationRequested();
            warmup = tracks?.Paused == true && !_audioOutputUnavailable ? NoWarmup : PrepareAudioOutputAsync(request);
            using var prepared = await PlaybackInputPreparation.PrepareAsync(request, owner.Token).ConfigureAwait(false);
            var readiness = await WaitForOutputAsync(warmup, owner.Token).ConfigureAwait(false);
            var noOutput = AudioEndpoint.RequiresFallback(readiness, AudioOutputMode);
            if (noOutput)
            {
                Diagnostics.Log($"音频端点不可用: {readiness}，{(request.IsMusic ? "取消打开" : "仅播放画面")}");
                if (request.IsMusic) throw new NotSupportedException("系统音频输出暂不可用，检查设备后请重试。");
            }
            var pendingOutput = Volatile.Read(ref _outputHandoff);
            if (pendingOutput?.Ready != warmup) pendingOutput = null;
            await RunNativeCoreAsync(() =>
            {
                PlayCore(request, tracks, prepared, noOutput, owner.Token);
                if (noOutput && readiness == AudioEndpoint.Readiness.Timeout &&
                    request.Kind == PlaybackKind.Vod && !request.IsIncomingCast && tracks?.Audio?.Id is not < 0 &&
                    pendingOutput != null)
                    Volatile.Write(ref _delayedOutput, new AudioEndpoint.DelayedOutput(
                        _playbackGeneration, Environment.TickCount64, warmup));
                else if (noOutput || tracks?.Paused == true) pendingOutput?.Release();
                else pendingOutput?.Attach(_playbackGeneration);
            }, owner.Token).ConfigureAwait(false);
            opened = true;
        }
        finally
        {
            lock (_openingSync)
            {
                // A newer opener can reuse the same pending device. Only the last
                // owner may abandon it on cancellation, input failure or timeout.
                if (ReferenceEquals(_openingCts, owner))
                {
                    _openingCts = null;
                    if (!opened && _outputHandoff is { } handoff && handoff.Ready == warmup)
                        Interlocked.Exchange(ref _outputHandoff, null)?.Release();
                }
            }
        }
    }

    // Both outputs activate the shared device. A failed probe must never veto DirectSound.
    internal Task<AudioEndpoint.Readiness> WaitForOutputAsync(Task<AudioEndpoint.Readiness> warmup, CancellationToken token) =>
        AudioEndpoint.WaitAsync(warmup, TimeSpan.FromMilliseconds(AudioOutputMode == 0 ? 4000 : 2400), token);

    internal Task<AudioEndpoint.Readiness> PrepareAudioOutputAsync(PlaybackRequest request)
    {
        if (_pcmOutput is not null ||
            !Uri.TryCreate(request.Url, UriKind.Absolute, out var source) ||
            !(source.Scheme is "http" or "https" || source.IsFile && !request.IsDiscImage))
            return NoWarmup;
        lock (_openingSync)
        {
            var now = Environment.TickCount64;
            if (_disposed) return NoWarmup;
            var mode = AudioOutputMode;
            if (!_outputWarmup.IsCompleted) return mode == _warmupMode ? _outputWarmup : NoWarmup;
            if (mode != _warmupMode)
            {
                Interlocked.Exchange(ref _outputHandoff,null)?.Release();
                _outputWarmup = NoWarmup;
                _warmupMode = mode;
                _outputWarmupStartedMs = 0;
            }
            if (mode == 0 && _outputHandoff is { Released: false } ready &&
                ready.Ready == _outputWarmup && _outputWarmup.IsCompletedSuccessfully &&
                _outputWarmup.Result == AudioEndpoint.Readiness.Ready)
                return _outputWarmup;
            var elapsed = now - _outputWarmupStartedMs;
            // Cache a healthy render session briefly across episode changes. Failures must
            // be short-lived so the user can retry as soon as an output device reappears.
            if (_outputWarmup.IsCompletedSuccessfully && _outputWarmupStartedMs != 0 &&
                elapsed < (_outputWarmup.Result == AudioEndpoint.Readiness.Ready ? 15000 : 1000))
                return _outputWarmup;
            var stopped = Interlocked.Read(ref _lastOutputStoppedMs);
            if (!_audioOutputUnavailable && stopped != 0 && now - stopped < 15000 &&
                _outputWarmup.IsCompletedSuccessfully && _outputWarmup.Result == AudioEndpoint.Readiness.Ready)
                return NoWarmup;
            _outputWarmupStartedMs = now;
            if (mode == 1) return _outputWarmup = AudioEndpoint.PrepareForDirectSound();
            var handoff = new AudioEndpoint.Handoff();
            Interlocked.Exchange(ref _outputHandoff,handoff)?.Release();
            handoff.Start();
            return _outputWarmup = handoff.Ready;
        }
    }

    // Change only the decoder on the existing URL. Capture the user's latest track and
    // control state after preparing the input, on the same queue as Stop/Play.
    internal async Task<PlaybackRequest?> TryChangeDecoderAsync(PlaybackRequest media, bool hardware,
        CancellationToken token)
    {
        if (media.IsMusic || media.IsDiscImage || media.IsIncomingCast || media.Magnet is not null ||
            media.ForceSoftwareDecoding && hardware) return null;
        var generation = Volatile.Read(ref _playbackGeneration);
        var retry = media.Copy();
        using var input = await PlaybackInputPreparation.PrepareAsync(retry, token).ConfigureAwait(false);
        return await RunNativeCoreAsync<PlaybackRequest?>(() =>
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || IsStopping || generation != _playbackGeneration || !ReferenceEquals(CurrentRequest, media) ||
                _mediaPlayer is not { State: VLCState.Playing or VLCState.Paused } player ||
                _currentInput is not null || _pendingSeek.HasValue || _pausedHlsSeek.HasValue || !_positionApplied ||
                media.Kind == PlaybackKind.Vod && !player.IsSeekable) return null;
            var tracks = CaptureTrackSelectionCore();
            var position = media.Kind == PlaybackKind.Vod ? Math.Max(0, player.Time) : 0;
            var previous = HardwareDecoding;
            HardwareDecoding = hardware;
            try
            {
                return ReopenCurrentCore(retry, tracks, input, position, Math.Max(0, player.Length), repairing: false, token);
            }
            catch
            {
                HardwareDecoding = previous;
                throw;
            }
        }, token).ConfigureAwait(false);
    }

    private PlaybackRequest ReopenCurrentCore(PlaybackRequest retry, PlaybackTrackSelection tracks,
        PlaybackInputPreparation input, long position, long duration, bool repairing, CancellationToken token)
    {
        foreach (var subtitle in _addedSessionSubtitles)
            if (!retry.Subtitles.Contains(subtitle)) retry.Subtitles.Add(subtitle);
        retry.StartPositionMs = position;
        retry.KnownDurationMs = Math.Max(retry.KnownDurationMs, duration);
        retry.PreserveRequestedPosition = true;
        token.ThrowIfCancellationRequested();
        try
        {
            PlayCore(retry, tracks, input, _audioOutputUnavailable, token, repairing, keepControls: true);
            return retry;
        }
        finally
        {
            // SetPause/Seek may arrive while the native input thread is joining.
            ScheduleControlPump();
        }
    }

    private void PlayCore(PlaybackRequest request, PlaybackTrackSelection? tracks, PlaybackInputPreparation prepared, bool noOutput,
        CancellationToken cancellationToken, bool repairing = false, bool keepControls = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var player = EnsurePlayerCore();
        var libVLC = _libVLC!;
        Interlocked.Increment(ref _stopping);
        try { StopMedia(null, keepControls); }
        finally { Interlocked.Decrement(ref _stopping); }
        cancellationToken.ThrowIfCancellationRequested();
        CurrentRequest = request;
        _addedSessionSubtitles.Clear();
        Volatile.Write(ref _delayedOutput, null);
        _audioOutputUnavailable = noOutput;
        if (noOutput && tracks is not null) tracks = tracks with { Audio = null };
        _pendingStartPosition = request.StartPositionMs;
        _pendingSeek = null;
        _nextImmediateSeekMs = 0;
        _positionSync.Reset();
        _hlsClock.Reset();
        _hlsTimeline = null;
        _nextHlsTimelineCheckMs = 0;
        _positionApplied = request.StartPositionMs <= 0;
        _audioDelayUs = tracks?.AudioDelayUs ?? 0;
        _audioDelayDirty = _audioDelayUs != 0;
        _subtitleDelayUs = tracks?.SubtitleDelayUs ?? 0;
        _subtitleDelayDirty = _subtitleDelayUs != 0;
        lock (_controlSync)
        {
            _desiredPaused = keepControls && _pendingPauseState >= 0 ? _pendingPauseState == 1 : tracks?.Paused == true;
            _startPausedOpen = _desiredPaused;
        }
        _initialVolumeApplied = false;
        _pendingTracks = tracks;
        _trackAttempts = 0;
        _snapshotReads = 0;
        _videoFormat = null;
        _rawFrameRate = 0;
        _videoWidth = 0;
        _videoHeight = 0;
        _nextVideoInfoCheckMs = 0;
        _videoInfoTrackId = -1;
        _audioOnly = request.IsMusic;
        _audioOnlyReads = 0;
        _audioDisabledByUser = noOutput || tracks?.Audio?.Id < 0;
        _lastStableAudioTrack = tracks?.Audio?.Id >= 0 ? tracks.Audio : null;
        _audioTrackLostSinceMs = 0;
        _nextAudioTrackRebindMs = 0;
        _audioTrackRebindAttempts = 0;
        _audioStableSinceMs = 0;
        Interlocked.Exchange(ref _pausedAtTickMs, 0);
        Interlocked.Exchange(ref _pauseClockPrepared, 0);
        Interlocked.Exchange(ref _lastResumedAtTickMs, 0);
        Interlocked.Exchange(ref _lastAudioDeviceErrorTickMs, 0);
        Interlocked.Exchange(ref _decoderFailureReported, 0);
        Interlocked.Exchange(ref _hardwareDecoderUnavailable, 0);
        Interlocked.Exchange(ref _videoConverterFailed, 0);
        Interlocked.Exchange(ref _lastAudioStarvationLogMs, 0);
        Interlocked.Exchange(ref _lastAudioPressureTickMs, 0);
        Interlocked.Exchange(ref _audioLateBurstWindowStartMs, 0);
        Interlocked.Exchange(ref _audioLateBurstCount, 0);
        Array.Clear(_audioEvents);
        Array.Clear(_loggedAudioEvents);
        _nextAudioEventLogMs = Environment.TickCount64 + 15_000;
        _firstReadyTickMs = 0;
        _playbackGeneration++;
        _mediaInfo = string.Empty;
        _audioInfo = string.Empty;
        _snapshot = new(VLCState.Opening, false, request.StartPositionMs, 0, false, 0, [], [], -1, -1, null, tracks?.Rate ?? 1, Stopwatch.GetTimestamp(), string.Empty)
        { Volume = _volume, MediaGeneration = _playbackGeneration, PositionPending = !_positionApplied, AudioOutputUnavailable = noOutput };
        BufferingPercent = 0;
        var isLocalFile = Uri.TryCreate(request.Url, UriKind.Absolute, out var parsed) && parsed.IsFile;
        var isLoopbackProxy = parsed is { IsLoopback: true };
        var isIso = request.IsDiscImage || IsoMediaReader.IsIsoPath(request.Url);
        try
        {
            _currentMagnet = request.Magnet;
            _currentInput = prepared.TakeInput();
            var openedIsoDirect = prepared.OpenedIsoDirect;
            var media = _currentMedia = _currentInput is null
                ? new Media(libVLC, request.Url, FromType.FromLocation)
                : new Media(libVLC, _currentInput);
            // Seek before the first audio clock is established when resuming a known VOD.
            // A live set_time here would flush the output that just started playing at zero.
            var splitResume = IsSplitProxyResume(request);
            _startTimeOptionSet = request.Kind == PlaybackKind.Vod && request.StartPositionMs > 0 &&
                request.StartPositionMs <= request.KnownDurationMs - 1500 && tracks?.Paused != true &&
                _currentInput is null && !isIso && (request.AudioTracks.Count == 0 || splitResume);
            if (_startTimeOptionSet)
                media.AddOption(FormattableString.Invariant($":start-time={request.StartPositionMs / 1000d:F3}"));
            if (tracks?.Paused == true) media.AddOption(":start-paused");
            if (request.IsMusic) media.AddOption(":no-video");
            if (noOutput) media.AddOption(":no-audio");
            else if (request.Has48KhzSbr) media.AddOption(":avcodec-options={ar=48000}");
            var hardware = HardwareDecoding && !request.ForceSoftwareDecoding;
            player.EnableHardwareDecoding = hardware;
            media.AddOption(hardware ? ":avcodec-hw=any" : ":avcodec-hw=none");
            var decodeThreads = DecoderThreads(request, hardware, Environment.ProcessorCount, tracks?.Rate ?? 1);
            // The hardware decoder and the vmem output do not share a surface pool.
            // Parallel FFmpeg workers can keep the old pool full for over a second
            // during a demux reset or track switch. Keep D3D11VA enabled.
            if (hardware && request.Kind == PlaybackKind.Vod && !request.IsMusic)
            {
                lock (_coreSync)
                    if (_customCallbackRuntimes.Contains(libVLC)) decodeThreads = 1;
            }
            media.AddOption($":avcodec-threads={decodeThreads}");
            Diagnostics.Log($"播放解码预算: generation={_playbackGeneration}, hardware={hardware}, cpu={Environment.ProcessorCount}, threads={decodeThreads}, keepDecodedFrames={_coreKeepsDecodedFrames}");
            if (isIso && !openedIsoDirect)
            {
                media.AddOption(":no-bluray-menu");
                media.AddOption(":disc-caching=600");
            }
            if (isLocalFile || _currentInput is not null)
            {
                media.AddOption(isIso ? ":file-caching=600" : ":file-caching=300");
            }
            else
            {
                // The proxy caches bytes, while VLC buffers timestamped packets. After a
                // seek the proxy can be cold even though the HTTP endpoint is loopback.
                var networkCache = NetworkCacheFor(request, isLoopbackProxy, NetworkCachingMs, repairing);
                var effectiveCache = request.Kind == PlaybackKind.Live ? LiveCachingMs : networkCache;
                media.AddOption($":network-caching={effectiveCache}");
                if (SplitPrefetchKiB(request) is { } bytesAhead)
                {
                    // Do not drain the proxy's measured video reserve into
                    // a second opaque byte queue. The packet cache is unchanged.
                    media.AddOption($":prefetch-buffer-size={bytesAhead}");
                    media.AddOption(":prefetch-read-size=131072");
                }
                Diagnostics.Log($"播放输入缓冲: generation={_playbackGeneration}, kind={request.Kind}, loopback={isLoopbackProxy}, network={effectiveCache}ms, resume={_startTimeOptionSet}, audio={AudioBackendLabel}");
                if (request.Kind == PlaybackKind.Live) media.AddOption($":live-caching={LiveCachingMs}");
                media.AddOption(":file-caching=400");
                media.AddOption(":http-reconnect=true");
                if (!isLoopbackProxy) media.AddOption(":http-forward-cookies=true");
                // Let LibVLC's adaptive demuxer manage its own HTTP/TLS connections directly instead of
                // stacking the generic access/http + prefetch stream filter per segment (which causes
                // HTTP/2 teardown & >10s seek stalls on multi-track DASH/HLS streams). Only enable
                // adaptive-use-access when custom headers exist on a non-proxied direct stream.
                if (!isLoopbackProxy && request.Headers.Count > 0) media.AddOption(":adaptive-use-access=true");
            }
            // Use the same demuxer before and after a supported split-track
            // recovery. Preserve native metadata on HDR, DV and other sources.
            if (!isIso && (request.UseAvformatDemuxer || PreferSplitClock(request) ||
                _startTimeOptionSet && PreferMp4ResumeDemuxer(request)))
                media.AddOption(":demux=avformat");
            // The local library already matched the stem and language tags.
            // VLC directory guessing can select a neighboring episode.
            if (request.ManualSidecars || request.Subtitles.Any(u => u.IsFile)) media.AddOption(":no-sub-autodetect-file");
            if (!request.ManualSidecars)
                foreach (var subtitle in request.Subtitles) media.AddSlave(MediaSlaveType.Subtitle, 3, subtitle);
            // Alternative Bilibili encodings belong to the same soundtrack.
            // Do not have VLC read multiple high bitrate slaves in parallel.
            if (!noOutput)
            {
                foreach (var audio in request.AudioTracks)
                {
                    media.AddSlave(MediaSlaveType.Audio, 3, audio);
                    if (request.BiliAudioChoices.Count>0) break;
                }
            }
            foreach (var (key, value) in request.Headers)
            {
                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-referrer={value}");
            }
            if (prepared.NeedsAvformat) media.AddOption(":demux=avformat");
            player.Buffering += OnBuffering;
            ApplyGeometryCore(player);
            if (!noOutput)
            {
                if (_volume > 0 && player.Mute) player.Mute = false;
                player.Volume = _volume;
            }
            if (!player.Play(media)) throw new InvalidOperationException("播放器无法启动该媒体，请尝试其他线路。");
        }
        catch
        {
            StopCore();
            throw;
        }
    }

    /// <summary>
    /// Deterministic, high-priority pause/resume command that coalesces past queued volume/slider ticks
    /// and updates LastSnapshot immediately so UI & danmaku respond with minimal latency.
    /// </summary>
    public void SetPause(bool paused)
    {
        lock (_controlSync)
        {
            _controlRevision++;
            _desiredPaused = paused;
            _pendingPauseState = paused ? 1 : 0;
        }
        ScheduleControlPump();
    }

    internal int CurrentVideoWidth => _videoWidth;
    internal int CurrentVideoHeight => _videoHeight > 0 ? _videoHeight : (_videoFormat?.Height ?? 0);

    public Task<PlayerSnapshot> ReadSnapshotAsync(CancellationToken token) => RunNativeCoreAsync(() =>
    {
        if (_mediaPlayer is null) return _snapshot;
        bool queuedSeek;
        lock (_controlSync) queuedSeek = _pendingImmediateSeek.HasValue;
        ApplyPendingTracksCore();
        if (!queuedSeek) ApplyPendingPositionCore();
        var previous = _snapshot;
        var state = _mediaPlayer.State;
        if (_desiredPaused && state is VLCState.Playing or VLCState.Paused)
        {
            // Polling can win the native queue before the control pump.
            // Both paths must record the same first pause, exactly once.
            MarkPauseStarted();
            if (state == VLCState.Playing) _mediaPlayer.SetPause(true);
            state = _mediaPlayer.State;
        }
        if (state == VLCState.Playing || state == VLCState.Paused && _desiredPaused)
        {
            // The open intent (:start-paused) has been honored or no longer applies.
            _startPausedOpen = false;
        }
        else if (!_desiredPaused && state == VLCState.Paused && _startPausedOpen)
        {
            // `:start-paused` freezes the decoder before the resume command can reach
            // the native queue. Re-queue the deterministic resume; the control pump
            // applies any held HLS target before unpausing instead of leaving the
            // picture frozen behind a playing UI.
            _startPausedOpen = false;
            if (_pendingTracks is { Paused: true } pendingTracks)
                _pendingTracks = pendingTracks with { Paused = false };
            lock (_controlSync)
                if (_pendingPauseState < 0) _pendingPauseState = 0;
            ScheduleControlPump();
        }
        var timeMs = _mediaPlayer.Time;
        var captured = Stopwatch.GetTimestamp();
        var rate = _mediaPlayer.Rate;
        var nowTick = Environment.TickCount64;
        if (_hlsTimeline is null && CurrentRequest?.HlsVodTimelineProvider is { } readTimeline && nowTick >= _nextHlsTimelineCheckMs)
        {
            _nextHlsTimelineCheckMs = nowTick + 1000;
            _hlsTimeline = readTimeline();
        }
        if (!queuedSeek && _positionApplied && !_pendingSeek.HasValue && !_pausedHlsSeek.HasValue &&
            state is VLCState.Playing or VLCState.Paused && _hlsTimeline is { } timeline)
            timeMs = _hlsClock.Observe(timeline, timeMs);
        var clockReady = state == VLCState.Paused || state == VLCState.Playing && BufferingPercent >= 99.5f;
        var settling = _positionSync.AwaitingPosition(timeMs, clockReady, rate, nowTick);
        var positionPending = settling || queuedSeek || !_positionApplied || _pendingSeek.HasValue || _pausedHlsSeek.HasValue;
        var video = ReadVideoFormatCore(state);
        var audioTrack = _mediaPlayer.AudioTrack;
        var handoff = Volatile.Read(ref _outputHandoff);
        if (handoff != null)
        {
            handoff.Observe(_playbackGeneration, timeMs, !_desiredPaused && state == VLCState.Playing && clockReady && !positionPending, audioTrack);
            if (handoff.Released) Interlocked.CompareExchange(ref _outputHandoff,null,handoff);
        }
        var volume = _mediaPlayer.Volume;
        // Refill at the frozen position while the user is still paused. This goes
        // through the same native queue as seek/resume and never starts playback.
        if (state == VLCState.Paused && _desiredPaused && Volatile.Read(ref _pauseClockPrepared) == 0 &&
            !positionPending && _pendingTracks is null && !IsStopping &&
            _pausedAtTickMs > 0 && CanPrepareResumeClock(nowTick - _pausedAtTickMs,
                _pauseSeekGeneration, Volatile.Read(ref _seekGeneration), audioTrack, rate) &&
            CanRealignProgressiveVideo(timeMs) && _desiredPaused)
        {
            _mediaPlayer.Time = timeMs;
            Volatile.Write(ref _pauseClockPrepared, 1);
        }

        var refreshTrackInfo = ++_snapshotReads <= 4 || _snapshotReads % 20 == 0 || audioTrack != previous.AudioTrack;
        var readTracks = refreshTrackInfo || state == VLCState.Playing && !_audioDisabledByUser && audioTrack < 0 &&
            (_snapshotReads <= 6 || _snapshot.AudioTracks.Count > 0 || _lastStableAudioTrack is not null);
        var audio = readTracks ? DescribeTracks(_mediaPlayer.AudioTrackDescription) : _snapshot.AudioTracks;
        var subtitles = readTracks ? DescribeTracks(_mediaPlayer.SpuDescription) : _snapshot.SubtitleTracks;
        // An embedded default can be announced after playback or a quality
        // restart. Never render it on top of the user's text overlay.
        if (CurrentRequest?.CaptionOverlay == true && _mediaPlayer.Spu >= 0) _mediaPlayer.SetSpu(-1);
        var recentResumeOrDeviceErr =
            (Interlocked.Read(ref _lastResumedAtTickMs) is > 0 and var resAt && nowTick - resAt <= 15_000) ||
            (Interlocked.Read(ref _lastAudioDeviceErrorTickMs) is > 0 and var errAt && nowTick - errAt <= 15_000);
        if (audioTrack >= 0 && audio.FirstOrDefault(track => track.Id == audioTrack) is { } matched)
        {
            _lastStableAudioTrack = matched;
            _audioTrackLostSinceMs = 0;
            if (_audioStableSinceMs == 0) _audioStableSinceMs = nowTick;
            else if (_audioTrackRebindAttempts > 0 && nowTick - _audioStableSinceMs >= 15_000)
                _audioTrackRebindAttempts = 0;
        }
        else if (ShouldRebindDroppedAudioTrack(state, _audioDisabledByUser, audioTrack, _lastStableAudioTrack,
            audio.Count, _pendingTracks is not null, _audioTrackRebindAttempts, nowTick, ref _audioTrackLostSinceMs, _nextAudioTrackRebindMs,
            fastRecovery: recentResumeOrDeviceErr))
        {
            _audioStableSinceMs = 0;
            _audioTrackRebindAttempts++;
            _nextAudioTrackRebindMs = nowTick + 10_000;
            _audioTrackLostSinceMs = 0;
            if (RestoreTrack(_lastStableAudioTrack!, _mediaPlayer.AudioTrackDescription, SelectAudioTrackCore, allowFallback: true))
            {
                audioTrack = _mediaPlayer.AudioTrack;
                Interlocked.Increment(ref _audioRebindSuccessCount);
                Diagnostics.Log($"检测到播放中音轨静默丢失，已原地重绑音轨: generation={_playbackGeneration}, audio={audioTrack}, attempt={_audioTrackRebindAttempts}, fast={recentResumeOrDeviceErr}");
            }
        }
        bool hasPendingVolume;
        lock (_controlSync) hasPendingVolume = _pendingVolume >= 0;
        // Apply the user's configured volume ONCE when audio output first initializes for this media;
        // never write volume back on every 150ms tick (avoids fighting OS Volume Mixer / WASAPI lock contention).
        if (!_initialVolumeApplied && state == VLCState.Playing && audioTrack >= 0 && !hasPendingVolume && volume >= 0)
        {
            _initialVolumeApplied = true;
            if (_volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
            if (volume != _volume)
            {
                _mediaPlayer.Volume = _volume;
                volume = _mediaPlayer.Volume;
            }
        }
        ApplyAudioDelayCore();
        ApplySubtitleDelayCore();
        if (state == VLCState.Playing) LogAudioEvents();
        if (audioTrack < 0) _audioInfo = string.Empty;
        else if ((refreshTrackInfo || audioTrack != previous.AudioTrack) && _currentMedia is not null)
            _audioInfo = ReadAudioInfo(_currentMedia.Tracks, audioTrack);
        var mediaInfo = _mediaInfo.Length == 0 ? _audioInfo
            : _audioInfo.Length == 0 ? _mediaInfo : $"{_mediaInfo} · {_audioInfo}";
        _snapshot = new PlayerSnapshot(state, _mediaPlayer.IsPlaying, Math.Max(0, timeMs), Math.Max(0, _mediaPlayer.Length),
            _mediaPlayer.IsSeekable, BufferingPercent, audio, subtitles, audioTrack, _mediaPlayer.Spu, video, rate,
            captured, mediaInfo, _appliedSeekGeneration)
        {
            AudioOnly = _audioOnly, AudioOutputUnavailable = _audioOutputUnavailable, Volume = _audioOutputUnavailable ? _volume : volume, MediaGeneration = _playbackGeneration, PositionPending = positionPending,
            AudioInfo = _audioInfo, RawFrameRate = _rawFrameRate,
            AudioClock = new(_playbackGeneration, Volatile.Read(ref _controlRevision),
                Interlocked.Read(ref _audioEvents[AudioLateDrop]), Interlocked.Read(ref _audioEvents[AudioOutputFlush]),
                Interlocked.Read(ref _audioEvents[AudioSilenceInsert]), Interlocked.Read(ref _audioEvents[AudioDriftCorrection])),
            DecoderFailureReported = Volatile.Read(ref _decoderFailureReported) != 0,
            HardwareDecoderUnavailable = Volatile.Read(ref _hardwareDecoderUnavailable) != 0,
            VideoConverterFailed = Volatile.Read(ref _videoConverterFailed) != 0
        };
        if (previous.State != state || previous.AudioTrack != audioTrack || previous.Volume != volume ||
            previous.Rate != _snapshot.Rate || previous.MediaGeneration != _playbackGeneration)
        {
            Diagnostics.Log($"Playback state: generation={_playbackGeneration}, {previous.State}->{state}, " +
                $"audio={previous.AudioTrack}->{audioTrack}, volume={previous.Volume}->{volume}, rate={previous.Rate}->{_snapshot.Rate}");
        }
        return _snapshot;
    }, token);

    private VideoFormat? ReadVideoFormatCore(VLCState state)
    {
        if (_audioOnly || _currentMedia is null || _mediaPlayer is null ||
            state is not (VLCState.Playing or VLCState.Paused)) return _videoFormat;
        uint width = 0, height = 0;
        if (_videoFormat is not null)
        {
            var now = Environment.TickCount64;
            if (now < _nextVideoInfoCheckMs) return _videoFormat;
            _nextVideoInfoCheckMs = now + 1000;
            if (!_mediaPlayer.Size(0, ref width, ref height) || height == 0 ||
                width == _videoWidth && height == _videoHeight && _videoInfoTrackId == _mediaPlayer.VideoTrack) return _videoFormat;
        }
        _videoInfoTrackId = _mediaPlayer.VideoTrack;
        var allTracks = _currentMedia.Tracks;
        var videoTracks = allTracks.Where(track => track.TrackType == TrackType.Video && track.Data.Video.Height > 0).ToArray();
        if (videoTracks.Length == 0)
        {
            if (_mediaPlayer.Size(0, ref width, ref height) && height > 0)
            {
                _videoWidth = (int)width;
                _videoHeight = (int)height;
                _videoFormat = new VideoFormat((int)height, 0);
                _mediaInfo = $"{width}×{height} · {(HardwareDecoding && Volatile.Read(ref _hardwareDecoderUnavailable) == 0 ? "D3D11 硬解" : "软解")}";
                VideoSizeDetected?.Invoke(this, (_videoWidth, _videoHeight));
            }
            else
            {
                var hasDeclaredVideo = CurrentRequest?.Kind != PlaybackKind.Vod ||
                    CurrentRequest?.AudioTracks.Count > 0 ||
                    CurrentRequest?.AvailableVideoHeights is { Count: > 0 } ||
                    CurrentRequest?.AvailableQualities?.Any(q => q.Height > 0) == true ||
                    CurrentRequest?.ColorKind is not (null or VideoColorKind.Unknown) ||
                    _mediaPlayer.VideoTrack >= 0;
                if (ShouldConfirmAudioOnly(hasDeclaredVideo,
                    allTracks.Any(track => track.TrackType == TrackType.Audio),
                    allTracks.Any(track => track.TrackType == TrackType.Video), _mediaPlayer.Time, ++_audioOnlyReads))
                    _audioOnly = true;
                else if (!allTracks.Any(track => track.TrackType == TrackType.Audio) ||
                    allTracks.Any(track => track.TrackType == TrackType.Video)) _audioOnlyReads = 0;
            }
            return _videoFormat;
        }
        var track = videoTracks.FirstOrDefault(track => track.Id == _mediaPlayer.VideoTrack);
        if (track.Data.Video.Height == 0) track = videoTracks[0];
        var video = track.Data.Video;
        if (height == 0) { width = video.Width; height = video.Height; }
        _videoWidth = (int)width;
        _videoHeight = (int)height;
        var fps = video.FrameRateDen == 0 ? 0d : (double)video.FrameRateNum / video.FrameRateDen;
        _rawFrameRate = fps is > 1 and <= 240 ? fps : 0d;
        var frameRate = VideoFormat.HighFrameRate(fps);
        _videoFormat = new VideoFormat((int)height, frameRate);
        VideoSizeDetected?.Invoke(this, (_videoWidth, _videoHeight));

        var vCodec = FormatFourCc(track.Codec);
        var parts = new List<string> { $"{width}×{height}" };
        if (fps is > 1 and < 240) parts.Add($"{fps:0.##} fps");
        if (vCodec.Length > 0) parts.Add(vCodec);
        parts.Add(HardwareDecoding && Volatile.Read(ref _hardwareDecoderUnavailable) == 0 ? "D3D11 硬解" : "软解");
        if (HasHdrSurface) parts.Add("HDR");
        _mediaInfo = string.Join(" · ", parts);
        return _videoFormat;
    }

    private static string FormatFourCc(uint fourcc)
    {
        if (fourcc == 0) return string.Empty;
        Span<char> chars = stackalloc char[4];
        for (var i = 0; i < 4; i++)
        {
            var b = (byte)((fourcc >> (i * 8)) & 0xFF);
            if (b < 0x20 || b > 0x7E) return string.Empty;
            chars[i] = char.ToUpperInvariant((char)b);
        }
        return new string(chars).Trim();
    }

    private static string ReadAudioInfo(MediaTrack[] tracks, int id)
    {
        foreach (var track in tracks)
        {
            if (track.TrackType != TrackType.Audio || track.Id != id) continue;
            var audio = track.Data.Audio;
            var codec = FormatFourCc(track.Codec) switch
            {
                "MP4A" or "AAC" => "AAC",
                "MPGA" => "MPEG Audio",
                "A52" => "AC-3",
                "EAC3" => "E-AC-3",
                "ARAW" or "S16L" or "S24L" or "S32L" or "F32L" => "PCM",
                var name => name
            };
            var parts = new List<string>(4);
            if (codec.Length > 0) parts.Add(codec);
            if (audio.Rate is > 0 and <= 768_000) parts.Add($"{audio.Rate / 1000d:0.###} kHz");
            if (audio.Channels is > 0 and <= 32) parts.Add($"{audio.Channels} 声道");
            if (track.Bitrate >= 1000) parts.Add($"{track.Bitrate / 1000} kbps");
            return string.Join(" · ", parts);
        }
        return string.Empty;
    }

    private void MarkPauseStarted()
    {
        if (Interlocked.CompareExchange(ref _pausedAtTickMs, Environment.TickCount64, 0) != 0) return;
        Volatile.Write(ref _pauseClockPrepared, 0);
        _pauseSeekGeneration = Volatile.Read(ref _seekGeneration);
        // Keep the render endpoint active across a short pause. A same-time
        // seek can snap a fragmented MP4 back to the preceding keyframe.
        // No endpoint wait, seek or extra Play call on the control queue.
        if (_coreAudioOutputMode == 0 && !_audioDisabledByUser && _pcmOutput is null &&
            CurrentRequest is { } request && PreferSplitClock(request) &&
            _mediaPlayer is { State: VLCState.Playing, AudioTrack: >= 0 } &&
            Volatile.Read(ref _outputHandoff) is null)
        {
            var guard = new AudioEndpoint.Handoff();
            guard.Attach(_playbackGeneration);
            if (Interlocked.CompareExchange(ref _outputHandoff, guard, null) is null) guard.Start();
        }
    }

    private bool CanPrepareResumeClock(long elapsed, long initialSeek, long currentSeek, int track, float rate) =>
        _coreAudioOutputMode == 0 && !_audioDisabledByUser &&
        NeedsResumeClock(elapsed, initialSeek, currentSeek, track, rate, CurrentVideoHeight);

    // UHD progressive inputs can already insert a second stretch of silence
    // after a one-second pause. Never override a seek made while paused.
    internal static bool NeedsResumeClock(long elapsed, long initialSeek, long currentSeek, int track, float rate,
        int height = 0) =>
        elapsed >= (height >= 1440 ? 800 : 8000) && initialSeek == currentSeek && track >= 0 && rate == 1;

    private bool CanRealignProgressiveVideo(long positionMs)
    {
        if (CurrentRequest is not { Kind: PlaybackKind.Vod, IsMusic: false, IsDiscImage: false,
                UseAvformatDemuxer: false, AudioTracks.Count: 0, HlsVodTimelineProvider: null } request ||
            _currentInput is not null || _mediaPlayer is not { IsSeekable: true } player ||
            positionMs < 1000 || positionMs >= player.Length - 2000 ||
            !Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || !(uri.IsFile || uri.IsLoopback))
            return false;
        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m4v" or ".mkv" or ".mov" or ".webm";
    }

    internal static bool PreferSplitClock(PlaybackRequest request) =>
        request.BiliAudioChoices.Count > 0 && request.ColorKind is VideoColorKind.Unknown or VideoColorKind.Sdr &&
        (request.MainVideoHeight >= 1440 || request.ResolvedQuality?.Height >= 1440 ||
         request.CurrentStreamBandwidthBps >= 12_000_000 || request.ResolvedQuality?.FrameRate >= 50) &&
        IsSplitProxyMp4(request);

    internal static int? SplitPrefetchKiB(PlaybackRequest request)
    {
        // A resume scans only the cached header before jumping to the
        // playhead. For a cold high-rate start, allow one full video block.
        if (IsSplitProxyResume(request)) return 768;
        if (request.StartPositionMs == 0 && request.CurrentStreamBandwidthBps >= 20_000_000 &&
            IsSplitProxyMp4(request)) return 2048;
        return null;
    }

    internal static bool IsSplitProxyResume(PlaybackRequest request) =>
        request.StartPositionMs > 0 && request.StartPositionMs <= request.KnownDurationMs - 1500 &&
        IsSplitProxyMp4(request);

    private static bool IsSplitProxyMp4(PlaybackRequest request) =>
        request is { Kind: PlaybackKind.Vod, IsMusic: false, IsDiscImage: false,
            IsIncomingCast: false, AudioTracks.Count: > 0, HlsVodTimelineProvider: null,
            UsesNativeAdaptiveBitrate: false, Magnet: null, UseAvformatDemuxer: false } &&
        Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) &&
        uri.IsLoopback && uri.Scheme == "http" && uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal) &&
        uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) &&
        request.AudioTracks[0] is { IsAbsoluteUri: true, IsLoopback: true, Scheme: "http" } audio &&
        audio.Authority == uri.Authority && audio.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal);

    internal static bool PreferMp4ResumeDemuxer(PlaybackRequest request) =>
        request is { Kind: PlaybackKind.Vod, StartPositionMs: > 0, IsMusic: false, IsDiscImage: false,
            AudioTracks.Count: 0, HlsVodTimelineProvider: null, Magnet: null } &&
        Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) &&
        (uri.IsFile || uri.IsLoopback && uri.Scheme is "http" or "https") &&
        uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    internal static bool DeferPausedSeek(PlaybackRequest? request) =>
        request is { Kind: PlaybackKind.Vod, IsMusic: false, AudioTracks.Count: 0 } &&
        (request.HlsVodTimelineProvider is not null || HlsManifest.IsPlaylist(request.Url, null));

    public long Seek(long positionMs)
    {
        long gen;
        lock (_controlSync)
        {
            _controlRevision++;
            gen = ++_seekGeneration;
            var now = Environment.TickCount64;
            _pendingImmediateSeek = new(Math.Max(0, positionMs), gen, now + 4500);
            // Coalesce an input burst before the first HTTP demuxer flush, too.
            // Otherwise the worker can issue the first and last target only 110ms apart,
            // forcing HLS/DASH to tear down newly opened audio/video segments twice.
            if (Uri.TryCreate(CurrentRequest?.Url, UriKind.Absolute, out var source) && source.Scheme is "http" or "https")
                _nextImmediateSeekMs = Math.Max(_nextImmediateSeekMs, now + 45);
        }
        ScheduleControlPump();
        return gen;
    }

    private void ClearPendingControls()
    {
        lock (_controlSync)
        {
            _pendingPauseState = -1;
            _pendingImmediateSeek = null;
            _pendingVolume = -1;
            _pendingRate = -1f;
            _pendingSubtitleDelayMs = long.MinValue;
            _pendingAudioDelayMs = long.MinValue;
            _pendingGeometryUpdate = false;
        }
    }

    private void ScheduleControlPump()
    {
        if (_disposed || IsStopping) return;
        if (Interlocked.CompareExchange(ref _controlPumpScheduled, 1, 0) != 0) return;
        _ = Task.Run(DrainControlsLoopAsync);
    }

    private async Task DrainControlsLoopAsync()
    {
        try
        {
            while (!_disposed && !IsStopping)
            {
                var seekDelayMs = 0L;
                await _nativeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed || IsStopping || _mediaPlayer is null) break;
                    int pauseState;
                    PlaybackSeek? pendingSeek;
                    int volume;
                    float rate;
                    long subDelay;
                    long audDelay;
                    bool geometry;
                    lock (_controlSync)
                    {
                        pauseState = _pendingPauseState;
                        if (_pendingImmediateSeek.HasValue)
                            seekDelayMs = Math.Max(0, _nextImmediateSeekMs - Environment.TickCount64);
                        pendingSeek = seekDelayMs == 0 ? _pendingImmediateSeek : null;
                        volume = _pendingVolume;
                        rate = _pendingRate;
                        subDelay = _pendingSubtitleDelayMs;
                        audDelay = _pendingAudioDelayMs;
                        geometry = _pendingGeometryUpdate;
                        _pendingPauseState = -1;
                        if (pendingSeek.HasValue) _pendingImmediateSeek = null;
                        _pendingVolume = -1;
                        _pendingRate = -1f;
                        _pendingSubtitleDelayMs = long.MinValue;
                        _pendingAudioDelayMs = long.MinValue;
                        _pendingGeometryUpdate = false;
                    }
                    if (pauseState < 0 && pendingSeek is null && volume < 0 && rate <= 0f &&
                        subDelay == long.MinValue && audDelay == long.MinValue && !geometry && seekDelayMs == 0)
                        break;

                    // 1. Highest priority: deterministic play / pause (never invoke redundant Play() during Buffering/Opening!)
                    if (pauseState >= 0 && _currentMedia is not null)
                    {
                        var shouldPause = pauseState == 1;
                        var currentState = _mediaPlayer.State;
                        if (shouldPause)
                        {
                            MarkPauseStarted();
                            if (currentState != VLCState.Paused)
                            {
                                _mediaPlayer.SetPause(true);
                            }
                        }
                        else
                        {
                            // A paused HLS decoder has a frozen reference clock. Issue the
                            // latest target immediately before unpausing, never mid-pause.
                            if (_pausedHlsSeek is { } held)
                            {
                                _pausedHlsSeek = null;
                                if (held.Generation == Volatile.Read(ref _seekGeneration))
                                    _pendingSeek = TryApplySeekCore(held) ? null : held with { ExpiresAtMs = Environment.TickCount64 + 4500 };
                            }
                            var pausedAt = Interlocked.Exchange(ref _pausedAtTickMs, 0);
                            var resumeRequested = pausedAt > 0 || _pendingTracks is { Paused: true } ||
                                _snapshot.State == VLCState.Paused;
                            if (currentState == VLCState.Paused)
                            {
                                var nowTick = Environment.TickCount64;
                                var pausedForMs = pausedAt > 0 ? Math.Max(0, nowTick - pausedAt) : 0;
                                Interlocked.Exchange(ref _lastResumedAtTickMs, nowTick);
                                Interlocked.Increment(ref _pauseResumeCount);
                                // A background window may not have polled while paused.
                                var pausedPosition = _mediaPlayer.Time;
                                var realigned = Volatile.Read(ref _pauseClockPrepared) == 0 && pendingSeek is null &&
                                    seekDelayMs == 0 && _pendingSeek is null && _positionApplied && !_snapshot.PositionPending &&
                                    CanPrepareResumeClock(pausedForMs, _pauseSeekGeneration, Volatile.Read(ref _seekGeneration),
                                        _mediaPlayer.AudioTrack, _mediaPlayer.Rate) &&
                                    CanRealignProgressiveVideo(pausedPosition);
                                if (realigned) _mediaPlayer.Time = pausedPosition;
                                _mediaPlayer.SetPause(false);
                                Diagnostics.Log($"暂停恢复: generation={_playbackGeneration}, pausedFor={pausedForMs}ms, backend={AudioBackendLabel}, prepared={Volatile.Read(ref _pauseClockPrepared) == 1}, realigned={realigned}");
                            }
                            else if (currentState is VLCState.Buffering or VLCState.Opening or VLCState.Playing)
                            {
                                // An input read can still be holding our queued pause, even
                                // though LibVLC reports Playing. Queue the matching resume.
                                // A :start-paused open reports Buffering/Opening before the first
                                // Paused snapshot. Never silently drop the user's resume there.
                                if (resumeRequested)
                                {
                                    if (_pendingTracks is { Paused: true } pendingTracks)
                                        _pendingTracks = pendingTracks with { Paused = false };
                                    _mediaPlayer.SetPause(false);
                                }
                            }
                            else
                                _mediaPlayer.Play();
                        }
                    }

                    // Establish the new playback rate before requesting the clock discontinuity.
                    if (rate > 0f)
                    {
                        // An input can still be opening. Do not let its captured rate overwrite
                        // a newer request when track restoration gets its first snapshot.
                        if (_pendingTracks is { } pending) _pendingTracks = pending with { Rate = rate };
                        if (rate != _mediaPlayer.Rate) _mediaPlayer.SetRate(rate);
                    }

                    // Keep target and generation together until the seek can be issued.
                    if (pendingSeek is { } seek && _currentMedia is not null)
                    {
                        // Let the old video queue drain before libvlc resets its clock.
                        // Never resume a user pause, even if it arrived during this wait.
                        var hold = CurrentRequest is { Kind: PlaybackKind.Vod, IsMusic: false } && !_desiredPaused &&
                            _mediaPlayer is { IsSeekable: true, State: VLCState.Playing } &&
                            Math.Abs(_mediaPlayer.Time - seek.TargetMs) > 1500;
                        if (hold) _mediaPlayer.SetPause(true);
                        try
                        {
                            if (hold) await DrainForSeekAsync(_mediaPlayer, seek).ConfigureAwait(false);
                            if (!IsStopping && !_disposed && seek.Generation == Volatile.Read(ref _seekGeneration))
                            {
                                _pendingStartPosition = 0;
                                _pausedHlsSeek = _desiredPaused && DeferPausedSeek(CurrentRequest) ? seek : null;
                                // The user has released the thumb. Fetch only that segment while
                                // paused, leaving both the frozen VLC clock and old read intact.
                                if (_pausedHlsSeek.HasValue && CurrentRequest is { Kind: PlaybackKind.Vod } paused)
                                    _ = OnVodSeek?.Invoke(paused.Url, _mediaPlayer.Time, seek.TargetMs, VodSeekPhase.PausedTarget);
                                _pendingSeek = _pausedHlsSeek.HasValue || TryApplySeekCore(seek) ||
                                    CurrentRequest?.Kind != PlaybackKind.Vod ? null : seek;
                            }
                        }
                        finally
                        {
                            if (hold && !_desiredPaused && !IsStopping && !_disposed)
                                _mediaPlayer.SetPause(false);
                        }
                    }

                    if (volume >= 0)
                    {
                        if (volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                        _mediaPlayer.Volume = volume;
                        _initialVolumeApplied = true;
                    }
                    if (subDelay != long.MinValue)
                    {
                        _subtitleDelayUs = subDelay * 1000L;
                        _subtitleDelayDirty = true;
                        ApplySubtitleDelayCore();
                    }
                    if (audDelay != long.MinValue)
                    {
                        _audioDelayUs = audDelay * 1000;
                        _audioDelayDirty = true;
                        ApplyAudioDelayCore();
                    }
                    if (geometry) ApplyGeometryCore(_mediaPlayer);
                }
                catch (Exception ex)
                {
                    Diagnostics.Log($"LibVLC control failed: {ex.GetType().Name} {ex.Message}");
                }
                finally
                {
                    _nativeGate.Release();
                }
                if (seekDelayMs > 0) await Task.Delay((int)seekDelayMs).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _controlPumpScheduled, 0);
            // Re-check once after releasing flag so a concurrent enqueue is never lost.
            bool hasMore;
            lock (_controlSync)
            {
                hasMore = _mediaPlayer is not null && (_pendingPauseState >= 0 || _pendingImmediateSeek.HasValue || _pendingVolume >= 0 ||
                    _pendingRate > 0f || _pendingSubtitleDelayMs != long.MinValue ||
                    _pendingAudioDelayMs != long.MinValue || _pendingGeometryUpdate);
            }
            if (hasMore && !_disposed && !IsStopping) ScheduleControlPump();
        }
    }

    private void StopCore() => StopMedia(null);

    // Returns false when a bounded Stop() did not return in time. libvlc_media_player_stop() joins the
    // input thread while holding the player lock, and a read that is stuck on a dead connection keeps every
    // other native call waiting on that lock: at exit the call is then abandoned and its media and stream
    // stay alive with it, because the input thread may still be reading through them.
    private bool StopMedia(TimeSpan? stopTimeout, bool keepControls = false)
    {
        if (!keepControls) ClearPendingControls();
        if (_currentMedia is null && _currentMagnet is null && _currentInput is null) return true;
        if (_mediaPlayer is not null)
            _mediaPlayer.Buffering -= OnBuffering;
        var current = _currentMedia;
        var magnet = _currentMagnet;
        magnet?.CancelReads();
        if (CurrentRequest is { Kind: PlaybackKind.Vod } stopping)
            OnStoppingVod?.Invoke(stopping.Url);
        Diagnostics.Log($"Playback stop: generation={_playbackGeneration}, native begin");
        // An exception is not proof the input thread joined. Keep its source and
        // callback state alive until a confirmed stop, including on a failed retry.
        if (!StopNativeWithin(stopTimeout)) return false;
        Interlocked.Exchange(ref _lastOutputStoppedMs, Environment.TickCount64);
        Diagnostics.Log($"Playback stop: generation={_playbackGeneration}, native complete, release media");
        ReleaseStoppedInput(current, magnet);
        Diagnostics.Log($"Playback stop: generation={_playbackGeneration}, release complete");
        return true;
    }

    private bool StopNativeWithin(TimeSpan? stopTimeout)
    {
        var player = _mediaPlayer;
        if (player is null) return true;
        if (stopTimeout is not { } timeout)
        {
            player.Stop();
            return true;
        }
        var stop = Task.Run(() => player.Stop());
        if (!ReferenceEquals(Task.WhenAny(stop, Task.Delay(timeout)).GetAwaiter().GetResult(), stop))
        {
            Diagnostics.Log($"LibVLC 停止超过 {timeout.TotalSeconds:0} 秒未响应，保留其原生实例");
            return false;
        }
        stop.GetAwaiter().GetResult();
        return true;
    }

    private void ReleaseStoppedInput(Media? current, MagnetPlayback? magnet)
    {
        current?.Dispose();
        _currentInput?.Dispose();
        _currentInput = null;
        _currentMagnet = null;
        if (magnet is not null) magnet.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _currentMedia = null;
        _pausedHlsSeek = null;
        CurrentRequest = null;
        _pendingSeek = null;
        _positionSync.Reset();
        _positionApplied = true;
        _pendingTracks = null;
        _desiredPaused = false;
        _startPausedOpen = false;
        _videoFormat = null;
        _rawFrameRate = 0;
        _videoWidth = 0;
        _videoHeight = 0;
        _videoInfoTrackId = -1;
        _mediaInfo = string.Empty;
        BufferingPercent = 100;
        _snapshot = new(VLCState.Stopped, false, _snapshot.TimeMs, _snapshot.LengthMs, false, 100,
            [], [], -1, -1, null, _snapshot.Rate, Stopwatch.GetTimestamp(), string.Empty, _appliedSeekGeneration);
    }

    public Task StopAsync() => StopAsync(null);

    internal Task StopAsync(TimeSpan? stopTimeout)
    {
        lock (_openingSync)
        {
            _openingCts?.Cancel();
            Interlocked.Exchange(ref _outputHandoff,null)?.Release();
        }
        lock (_stopSync)
        {
            if (_stopTask is { IsCompleted: false } pending) return pending;
            Interlocked.Increment(ref _stopping);
            _currentMagnet?.CancelReads();
            var task = stopTimeout is { } timeout
                ? StopForExitAsync(timeout)
                : RunNativeAsync(StopCore, CancellationToken.None);
            _stopTask = ClearStoppingAsync(task);
            return _stopTask;
        }
    }

    internal bool HasActiveInput => _currentMedia is not null || _currentInput is not null || _currentMagnet is not null;

    private async Task StopForExitAsync(TimeSpan warningAfter)
    {
        // MainWindow enforces the hard 8s exit limit. Never complete this task
        // early or release _nativeGate while libvlc is still joining its thread.
        var stop = RunNativeCoreAsync(StopCore, CancellationToken.None);
        if (await Task.WhenAny(stop, Task.Delay(warningAfter)).ConfigureAwait(false) != stop)
            Diagnostics.Log($"PlayerService 等待原生停止超过 {warningAfter.TotalSeconds:0.#} 秒，保持回调和视频输出");
        await stop.ConfigureAwait(false);
    }

    private async Task ClearStoppingAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _stopping); }
    }

    private void ApplyPendingPositionCore()
    {
        if (_mediaPlayer is null || _positionApplied && !_pendingSeek.HasValue) return;
        var playingOrPaused = _mediaPlayer.State is VLCState.Playing or VLCState.Paused;
        if (_pendingSeek is { } seek)
        {
            if (TryApplySeekCore(seek))
            {
                _pendingSeek = null;
                _positionApplied = true;
            }
            else if (Environment.TickCount64 >= seek.ExpiresAtMs)
            {
                if (seek.Generation > _appliedSeekGeneration)
                    _appliedSeekGeneration = seek.Generation;
                _pendingSeek = null;
                _positionApplied = true;
            }
        }
        else if (!_positionApplied && _pendingStartPosition > 0 && playingOrPaused)
        {
            var now = Environment.TickCount64;
            if (_firstReadyTickMs == 0) _firstReadyTickMs = now;
            var readyElapsed = now - _firstReadyTickMs;
            var audioReady = _audioDisabledByUser || _mediaPlayer.AudioTrack >= 0 ||
                _mediaPlayer.State == VLCState.Paused || readyElapsed >= 1200;
            if (!audioReady) return;
            var length = _mediaPlayer.Length;
            var safeMax = length > 0 ? Math.Max(0, length - Math.Min(1500, length / 4)) : 0;
            var target = length > 0 ? Math.Min(_pendingStartPosition, safeMax) : _pendingStartPosition;
            if (_startTimeOptionSet && target == _pendingStartPosition)
            {
                var current = _mediaPlayer.Time;
                if (current > 0 && current >= Math.Max(target / 2, target - 1000) &&
                    current <= target + readyElapsed * Math.Max(1f, _mediaPlayer.Rate) + 2000)
                {
                    _positionApplied = true;
                    return;
                }
                // Some demuxers ignore start-time. Give a slow input its usual settle
                // window, then use the same bounded seek as other resume paths.
                if (readyElapsed < PlaybackPositionSync.RemoteResumeSettleTimeoutMs) return;
            }
            if ((_desiredPaused || _mediaPlayer.State == VLCState.Paused) && DeferPausedSeek(CurrentRequest))
            {
                // A paused HLS decoder has a frozen reference clock. Hold the initial
                // resume target and let the unpause path issue it instead of seeking now.
                _pausedHlsSeek = new PlaybackSeek(target, Volatile.Read(ref _seekGeneration),
                    Environment.TickCount64 + 4500);
                _positionApplied = true;
                return;
            }
            _positionApplied = TryApplySeekCore(new(target, 0)) || readyElapsed >= 5000;
        }
    }

    internal Action<string>? OnStoppingVod { get; set; }
    internal Func<string, long, long, VodSeekPhase, Task?>? OnVodSeek { get; set; }

    // SetPause queues a command. During an HLS GET the input thread can still
    // be feeding the old PCR well after the call returned. Give it a bounded
    // chance to acknowledge, without making local seeks wait for the network.
    private async Task DrainForSeekAsync(MediaPlayer player, PlaybackSeek seek)
    {
        var started = Environment.TickCount64;
        await Task.Delay(40).ConfigureAwait(false);
        while (!IsStopping && !_disposed && !_desiredPaused &&
            seek.Generation == Volatile.Read(ref _seekGeneration) &&
            CurrentRequest is { } item && DeferPausedSeek(item))
        {
            var released = OnVodSeek?.Invoke(item.Url, player.Time, seek.TargetMs, VodSeekPhase.Draining);
            if (released != null)
            {
                await Task.WhenAny(released, Task.Delay(80)).ConfigureAwait(false);
                await Task.Delay(90).ConfigureAwait(false);
                break;
            }
            if (player.State != VLCState.Playing || Environment.TickCount64 - started >= 390) break;
            await Task.Delay(42).ConfigureAwait(false);
        }
#if WINUI_PLAYBACK_QA
        Diagnostics.Log($"QA seek drain={Environment.TickCount64 - started}ms state={player.State}");
#endif
        if (seek.Generation == Volatile.Read(ref _seekGeneration)) await Task.Delay(30).ConfigureAwait(false);
    }

    private bool TryApplySeekCore(PlaybackSeek seek)
    {
        if (_mediaPlayer is not { Length: > 0 and var length, IsSeekable: true } player) return false;
        var target = Math.Clamp(seek.TargetMs, 0, length);
        var beforeMs = player.Time;
        _hlsClock.NotifySeek(_hlsTimeline, target);
#if WINUI_PLAYBACK_QA
        Diagnostics.Log($"QA native seek gen={seek.Generation} from={beforeMs} to={target}");
#endif
        player.Time = target;
        Task? destination = null;
        if (seek.Generation > 0 && CurrentRequest is { Kind: PlaybackKind.Vod } item &&
            DeferPausedSeek(item))
        {
            destination = OnVodSeek?.Invoke(item.Url, beforeMs, target, VodSeekPhase.Commit);
        }
        var afterSeekNow = Environment.TickCount64;
        var isRemote = !(Uri.TryCreate(CurrentRequest?.Url, UriKind.Absolute, out var uri) && uri.IsFile);
        var isInitialResume = seek.Generation == 0 && target > 5000 && beforeMs < 3000;
        var settleTimeoutMs = isRemote
            ? (isInitialResume ? PlaybackPositionSync.RemoteResumeSettleTimeoutMs : PlaybackPositionSync.RemoteSeekSettleTimeoutMs)
            : PlaybackPositionSync.DefaultSettleTimeoutMs;
        _positionSync.Begin(target, beforeMs, afterSeekNow, settleTimeoutMs, destination);
        _positionApplied = true;
        if (seek.Generation > 0)
        {
            _appliedSeekGeneration = seek.Generation;
            _nextImmediateSeekMs = afterSeekNow + NativeSeekIntervalMs;
        }
        return true;
    }

    internal Task<PlaybackTrackSelection> CaptureTrackSelectionAsync(CancellationToken token) =>
        RunNativeAsync(CaptureTrackSelectionCore, token);

    private PlaybackTrackSelection CaptureTrackSelectionCore()
    {
        if (_mediaPlayer is null) return new PlaybackTrackSelection(null, null, false, 1);
        var currentId = _mediaPlayer.AudioTrack;
        var current = currentId >= 0 ? DescribeTrack(_mediaPlayer.AudioTrackDescription, currentId) : null;
        var audio = SelectAudioTrackForTransfer(currentId, current, _audioDisabledByUser, _lastStableAudioTrack);
        var subtitle = DescribeTrack(_mediaPlayer.SpuDescription, _mediaPlayer.Spu);
        lock (_controlSync)
        {
            var audioDelay = _pendingAudioDelayMs == long.MinValue ? _audioDelayUs : _pendingAudioDelayMs * 1000;
            var subtitleDelay = _pendingSubtitleDelayMs == long.MinValue ? _subtitleDelayUs : _pendingSubtitleDelayMs * 1000;
            var paused = _pendingPauseState < 0 ? (_desiredPaused || _mediaPlayer.State == VLCState.Paused) : _pendingPauseState == 1;
            var rate = _pendingRate > 0 ? _pendingRate : _mediaPlayer.Rate;
            return new PlaybackTrackSelection(audio, subtitle, paused, rate, audioDelay, subtitleDelay);
        }
    }

    private void ApplyPendingTracksCore()
    {
        if (_mediaPlayer is null || _pendingTracks is not { } tracks || _mediaPlayer.State is not (VLCState.Playing or VLCState.Paused)) return;
        if (_trackAttempts == 0)
        {
            if (tracks.Rate > 0 && tracks.Rate != _mediaPlayer.Rate) _mediaPlayer.SetRate(tracks.Rate);
            // _desiredPaused is the latest user intent: a resume received while the
            // open state was still pending must not be undone by the captured tracks.
            if (tracks.Paused && _desiredPaused && _mediaPlayer.State != VLCState.Paused) _mediaPlayer.SetPause(true);
        }
        var allowFallback = _trackAttempts >= 3;
        var audio = tracks.Audio is { } a && !RestoreTrack(a, _mediaPlayer.AudioTrackDescription, SelectAudioTrackCore, allowFallback) ? a : null;
        var subtitle = tracks.Subtitle is { } s && !RestoreTrack(s, _mediaPlayer.SpuDescription, _mediaPlayer.SetSpu, allowFallback: false) ? s : null;
        _pendingTracks = ++_trackAttempts >= 8 || audio is null && subtitle is null ? null : tracks with { Audio = audio, Subtitle = subtitle };
    }

    private Task<bool> TrackCommandAsync(Func<bool> change)
    {
        InvalidateAudioRepair();
        var expected = CurrentRequest;
        return RunNativeAsync(() =>
        {
            if (_disposed || expected is null || !ReferenceEquals(CurrentRequest, expected)) return false;
            InvalidateAudioRepair();
            return change();
        }, CancellationToken.None);
    }

    internal Task<bool> SelectTrackAsync(bool subtitle, int id) => TrackCommandAsync(() =>
    {
        if (_disposed || _mediaPlayer is null) return false;
        if (_pendingTracks is { } tracks) _pendingTracks = subtitle ? tracks with { Subtitle = null } : tracks with { Audio = null };
        if (subtitle)
        {
            if (!_mediaPlayer.SetSpu(id) && _mediaPlayer.Spu != id) return false;
            if (CurrentRequest != null) CurrentRequest.CaptionOverlay = false;
            if (id >= 0 && _subtitleDelayUs != 0) _subtitleDelayDirty = true;
            return true;
        }
        var changed = _mediaPlayer.AudioTrack != id;
        if (!SelectAudioTrackCore(id)) return false;
        bool seekQueued;
        lock (_controlSync) seekQueued = _pendingImmediateSeek.HasValue;
        if (changed && id >= 0 && CurrentRequest?.SeekOnAudioTrackChange == true &&
            _mediaPlayer.Time is >= 0 and var position && _positionApplied && _pendingSeek is null && !seekQueued)
            TryApplySeekCore(new(position, 0));
        return true;
    });

    private bool SelectAudioTrackCore(int id)
    {
        if (_mediaPlayer is null) return false;
        if (_mediaPlayer.AudioTrack != id)
        {
            if (!_mediaPlayer.SetAudioTrack(id)) return false;
            _audioDelayDirty = true;
        }
        _audioDisabledByUser = id < 0;
        if (id >= 0) _lastStableAudioTrack = DescribeTrack(_mediaPlayer.AudioTrackDescription, id);
        return true;
    }

    private void ApplyAudioDelayCore()
    {
        if (_audioDelayDirty && _mediaPlayer is { AudioTrack: >= 0 } player && player.SetAudioDelay(_audioDelayUs))
            _audioDelayDirty = false;
    }

    private void ApplySubtitleDelayCore()
    {
        if (_subtitleDelayDirty && _mediaPlayer is { Spu: >= 0 } player && player.SetSpuDelay(_subtitleDelayUs))
            _subtitleDelayDirty = false;
    }

    internal Task<bool> UseCaptionOverlayAsync() => TrackCommandAsync(() =>
    {
        if (_mediaPlayer is null || CurrentRequest is null) return false;
        if (_mediaPlayer.Spu >= 0 && !_mediaPlayer.SetSpu(-1)) return false;
        if (_pendingTracks is { } tracks) _pendingTracks = tracks with { Subtitle=null };
        CurrentRequest.CaptionOverlay=true;
        return true;
    });

    private readonly HashSet<Uri> _addedSessionSubtitles = [];

    internal Task<bool> AddSubtitleAsync(Uri file) => TrackCommandAsync(() =>
    {
        if (_mediaPlayer is null || !_mediaPlayer.AddSlave(MediaSlaveType.Subtitle, file.AbsoluteUri, true)) return false;
        if (CurrentRequest!=null) CurrentRequest.CaptionOverlay=false;
        _addedSessionSubtitles.Add(file);
        return true;
    });

    internal void SetRate(float rate)
    {
        if (rate <= 0f || !float.IsFinite(rate)) return;
        lock (_controlSync)
        {
            _controlRevision++;
            _pendingRate = rate;
        }
        ScheduleControlPump();
    }

    internal void SetVolume(int volume)
    {
        _volume = Math.Clamp(volume, 0, 100);
        lock (_controlSync) _pendingVolume = _volume;
        ScheduleControlPump();
    }

    internal void SetVideoGeometry(string? aspectRatio, string? cropGeometry)
    {
        _aspectRatio = aspectRatio;
        _cropGeometry = cropGeometry;
        lock (_controlSync) _pendingGeometryUpdate = true;
        ScheduleControlPump();
    }

    private void ApplyGeometryCore(MediaPlayer player)
    {
        player.AspectRatio = _aspectRatio;
        player.CropGeometry = _cropGeometry;
    }

    internal void SetSubtitleDelayMs(long delayMs)
    {
        lock (_controlSync) _pendingSubtitleDelayMs = delayMs;
        ScheduleControlPump();
    }

    internal void SetAudioDelayMs(long delayMs)
    {
        lock (_controlSync)
        {
            _controlRevision++;
            _pendingAudioDelayMs = delayMs;
        }
        ScheduleControlPump();
    }
    internal void NextFrame() => RunFireAndForget(() => _mediaPlayer?.NextFrame());
    internal Task<bool> TakeSnapshotAsync(string filePath, CancellationToken token = default) => RunNativeAsync(() =>
        _mediaPlayer is not null && _currentMedia is not null && _mediaPlayer.TakeSnapshot(0, filePath, 0, 0), token);

    private static PlaybackTrack[] DescribeTracks(IEnumerable<TrackDescription> descriptions) =>
        descriptions.Where(track => track.Id >= 0).Select(track => new PlaybackTrack(track.Id, track.Name)).ToArray();

    private static PlaybackTrack? DescribeTrack(TrackDescription[] descriptions, int id)
    {
        if (id < 0) return descriptions.Any(track => track.Id >= 0) ? new PlaybackTrack(-1, null) : null;
        var track = descriptions.FirstOrDefault(track => track.Id == id);
        return new PlaybackTrack(id, track.Name);
    }

    internal static bool ShouldConfirmAudioOnly(bool hasFixedVideoTrack, bool hasAudio, bool hasVideo, long timeMs, int consecutiveReads) =>
        !hasFixedVideoTrack && hasAudio && !hasVideo && timeMs > 1000 && consecutiveReads >= 3;

    internal static bool ShouldRebindDroppedAudioTrack(
        VLCState state,
        bool audioDisabledByUser,
        int currentAudioTrack,
        PlaybackTrack? lastStableTrack,
        int availableAudioTrackCount,
        bool hasPendingTracks,
        int attempts,
        long nowTickMs,
        ref long lostSinceMs,
        long nextAllowedMs,
        bool fastRecovery = false)
    {
        if (state != VLCState.Playing || audioDisabledByUser || currentAudioTrack >= 0 ||
            lastStableTrack is not { Id: >= 0 } || availableAudioTrackCount <= 0 || hasPendingTracks || attempts >= 3)
        {
            if (currentAudioTrack >= 0 || state != VLCState.Playing) lostSinceMs = 0;
            return false;
        }
        if (lostSinceMs == 0)
        {
            lostSinceMs = nowTickMs;
            return false;
        }
        var delayMs = fastRecovery ? 800 : 2000;
        return nowTickMs - lostSinceMs >= delayMs && nowTickMs >= nextAllowedMs;
    }

    internal static PlaybackTrack? SelectAudioTrackForTransfer(int currentId, PlaybackTrack? current, bool disabledByUser,
        PlaybackTrack? lastStable)
    {
        if (currentId >= 0) return current;
        return disabledByUser ? new PlaybackTrack(-1, null) : lastStable;
    }

    internal static bool ShouldProbeTracklessVideo(PlaybackRequest request, bool isLoopbackProxy)
    {
        if (request.Kind != PlaybackKind.Vod || request.IsMusic || request.IsDiscImage ||
            IsoMediaReader.IsIsoPath(request.Url) || request.Magnet is not null ||
            request.IsIncomingCast || request.AudioTracks.Count > 0 || isLoopbackProxy)
            return false;
        if (request.UsesNativeAdaptiveBitrate ||
            request.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            request.Url.Contains(".mpd", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool RestoreTrack(PlaybackTrack previous, TrackDescription[] descriptions, Func<int, bool> select, bool allowFallback = false)
    {
        var valid = descriptions.Where(track => track.Id >= 0).ToArray();
        if (valid.Length == 0) return false;
        if (previous.Id < 0) return select(-1);
        if (string.IsNullOrWhiteSpace(previous.Name))
        {
            if (valid.Any(track => track.Id == previous.Id)) return select(previous.Id);
            return allowFallback && select(valid[0].Id);
        }
        var named = valid.Where(track => string.Equals(previous.Name, track.Name, StringComparison.Ordinal))
            .OrderByDescending(track => track.Id == previous.Id).Select(track => (int?)track.Id).FirstOrDefault();
        if (named is { } id) return select(id);
        if (allowFallback)
        {
            var fallbackId = valid.Any(track => track.Id == previous.Id) ? previous.Id : valid[0].Id;
            return select(fallbackId);
        }
        return false;
    }

    private async Task RunNativeAsync(Action action, CancellationToken token)
    {
        Task pending;
        lock (_commandSync) pending = _commandTail;
        await pending.WaitAsync(token).ConfigureAwait(false);
        await RunNativeCoreAsync(action, token).ConfigureAwait(false);
    }

    private async Task<T> RunNativeAsync<T>(Func<T> action, CancellationToken token)
    {
        Task pending;
        lock (_commandSync) pending = _commandTail;
        await pending.WaitAsync(token).ConfigureAwait(false);
        return await RunNativeCoreAsync(action, token).ConfigureAwait(false);
    }

#if WINUI_PLAYBACK_QA
    internal Task<SharpDX.DXGI.SwapChain1> RetainPresentationProbeAsync(CancellationToken token) =>
        RunNativeCoreAsync(() =>
        {
            if (_disposed || _swapChain == 0) throw new InvalidOperationException("No active video swap chain.");
            Marshal.AddRef(_swapChain);
            return new SharpDX.DXGI.SwapChain1(_swapChain);
        }, token);
#endif

    private async Task RunNativeCoreAsync(Action action, CancellationToken token) =>
        await RunNativeCoreAsync(() => { action(); return true; }, token).ConfigureAwait(false);

    private async Task<T> RunNativeCoreAsync<T>(Func<T> action, CancellationToken token) =>
        await Task.Run(async () =>
        {
            await _nativeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                return action();
            }
            finally { _nativeGate.Release(); }
        }, CancellationToken.None).ConfigureAwait(false);

    private async Task RunNativeCoreAsync(Func<Task> action, CancellationToken token) =>
        await Task.Run(async () =>
        {
            await _nativeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                await action().ConfigureAwait(false);
            }
            finally { _nativeGate.Release(); }
        }, CancellationToken.None).ConfigureAwait(false);

    private void RunFireAndForget(Action action)
    {
        lock (_commandSync) _commandTail = RunCommandAsync(_commandTail, action);
    }

    private async Task RunCommandAsync(Task previous, Action action)
    {
        await previous.ConfigureAwait(false);
        if (_disposed || IsStopping) return;
        try { await RunNativeCoreAsync(action, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { Diagnostics.Log($"LibVLC command failed: {ex.GetType().Name} {ex.Message}"); }
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        BufferingPercent = e.Cache;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_openingSync)
        {
            _openingCts?.Cancel();
            Interlocked.Exchange(ref _outputHandoff,null)?.Release();
        }
        Diagnostics.Log("PlayerService dispose: stop core");
        _currentMagnet?.CancelReads();
        // A native call that does not return (e.g. a network read inside libvlc) must not block exit:
        // its objects are then simply left to the operating system instead of being released under it.
        var gated = false;
        var released = true;
        try { gated = _nativeGate.Wait(TimeSpan.FromSeconds(3)); if (gated) released = StopMedia(TimeSpan.FromSeconds(3)); }
        catch (Exception ex)
        {
            released = false;
            Diagnostics.Log($"LibVLC dispose failed: {ex.GetType().Name}");
        }
        finally { if (gated) _nativeGate.Release(); }
        if (!gated || !released)
        {
            Diagnostics.Log(!gated
                ? "PlayerService dispose: 原生调用未结束，保留其原生实例"
                : "PlayerService dispose: 原生停止未结束，保留其原生实例");
            // Their finalizers would release libvlc objects that a native thread is still inside.
#pragma warning disable CA1816 // Intentional: these native instances are never released
            if (_mediaPlayer is not null) GC.SuppressFinalize(_mediaPlayer);
            if (_libVLC is not null) GC.SuppressFinalize(_libVLC);
#pragma warning restore CA1816
            _mediaPlayer = null;
            _libVLC = null;
            ReleaseVideoOutput(keepNativeReferences: true);
            Diagnostics.Log("PlayerService dispose: completed");
            return;
        }
        Diagnostics.Log("PlayerService dispose: media player");
        _mediaPlayer?.Dispose();
        Diagnostics.Log("PlayerService dispose: libvlc");
        var retainVideoOutput = _libVLC is not null && _customCallbackRuntimes.Contains(_libVLC);
        DisposeLibVlcCore();
        _mediaPlayer = null;
        _libVLC = null;
        ReleaseVideoOutput(retainVideoOutput);
        Diagnostics.Log("PlayerService dispose: completed");
    }
}
