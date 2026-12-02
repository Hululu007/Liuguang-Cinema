using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using TV.Models;

namespace TV.Services.Playback;

public sealed record PlaybackTrack(int Id, string? Name);
internal sealed record PlaybackTrackSelection(PlaybackTrack? Audio, PlaybackTrack? Subtitle, bool Paused = false, float Rate = 1,
    long AudioDelayUs = 0);
public sealed record PlayerSnapshot(VLCState State, bool IsPlaying, long TimeMs, long LengthMs, bool CanSeek,
    float BufferingPercent, IReadOnlyList<PlaybackTrack> AudioTracks, IReadOnlyList<PlaybackTrack> SubtitleTracks,
    int AudioTrack, int SubtitleTrack, VideoFormat? VideoFormat, float Rate,
    long CapturedAtTimestamp = 0, string MediaInfo = "", long SeekGeneration = 0)
{
    internal bool AudioOnly { get; init; }
    internal bool PositionPending { get; init; }
    internal bool DecoderFailureReported { get; init; }
    internal string AudioInfo { get; init; } = string.Empty;
    public int Volume { get; init; }
    public long MediaGeneration { get; init; }
}

public sealed class PlayerService : IDisposable
{
    private static readonly int DecoderThreads = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
    private readonly SemaphoreSlim _nativeGate = new(1, 1);
    private readonly object _stopSync = new();
    private readonly object _commandSync = new();
    private readonly object _coreSync = new();
    private readonly HashSet<LibVLC> _customCallbackRuntimes = [];
    private readonly List<LibVLC> _processOwnedRuntimes = [];
    private Task _commandTail = Task.CompletedTask;
    private LibVLC? _libVLC;
    private MediaPlayer? _mediaPlayer;
    private Media? _currentMedia;
    private MediaInput? _currentInput;
    private MagnetPlayback? _currentMagnet;
    private long _pendingStartPosition;
    private PlaybackSeek? _pendingSeek;
    private bool _positionApplied;
    private readonly PlaybackPositionSync _positionSync = new();
    private readonly HlsVodClock _hlsClock = new();
    private HlsVodTimeline? _hlsTimeline;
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
    private int _videoWidth;
    private int _videoHeight;
    private bool _audioOnly;
    private int _audioOnlyReads;
    private PlaybackTrack? _lastStableAudioTrack;
    private bool _audioDisabledByUser;
    private int _missingAudioReads;
    private int _audioRecoveryAttempts;
    private long _nextAudioRecoveryMs;
    private long _audioEndpointFailureMs;
    private int _decoderFailureReported;
    private long _lastAudioStarvationLogMs;
    private long _lastHealthyAudioMs;
    private long _nextSoftAudioResetMs;
    private int _softAudioResets;
    private int _deadAudioOutputReads;
    private int _pendingSoftAudioRestoreTrack = -1;
    private long _pendingSoftAudioRestoreDueMs;
    private int _softAudioRestoreRetries;
    private readonly object _audioDriftSync = new();
    private long _audioDriftWindowStartMs;
    private int _audioDriftBurstCount;
    private int _audioDriftResyncPending;
    private int _audioClockResyncs;
    private long _nextAudioClockResyncMs;
    private long _playStartedTickMs;
    private long _firstReadyTickMs;
    private bool _useDirectSoundFallback;
    private long _playbackGeneration;
    private string _mediaInfo = string.Empty;
    private string _audioInfo = string.Empty;
    private bool _videoOutputReady;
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
    private bool _pendingGeometryUpdate;

    private static readonly object VlcInitSync = new();
    private static volatile bool _vlcRuntimeInitialized;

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
        EnsureVlcRuntimeInitialized();
        var options = new List<string>
        {
            $"--network-caching={(App.PlayerOnly ? 1000 : NetworkCachingMs)}",
            $"--live-caching={(App.PlayerOnly ? 800 : LiveCachingMs)}",
            "--file-caching=300",
            "--disc-caching=300",
            "--no-osd",
            "--no-video-title-show",
            "--audio-replay-gain-mode=none",
            "--audio-filter=",
            "--audio-resampler=speex,any",
            "--speex-resampler-quality=4",
            "--no-stats",
            "--no-snapshot-preview",
            "--no-metadata-network-access",
            "--no-lua"
        };
        if (_useDirectSoundFallback) options.Add("--aout=directsound");
        if (swapChainOptions is not null && !HasHdrSurface) options.Add("--d3d11-hdr-mode=never");
        if (swapChainOptions is not null) options.AddRange(swapChainOptions);
        var libVLC = new LibVLC(options.ToArray());
        libVLC.Log += OnNativeLog;
        var player = new MediaPlayer(libVLC) { EnableHardwareDecoding = HardwareDecoding, Volume = _volume };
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
        try
        {
            deviceContext = VideoDisplay.RetainNativeReference(swapChainOptions, "winrt-d3dcontext");
            Interlocked.Exchange(ref _stopping, 1);
            Diagnostics.Log("Video core reinitialization: wait native queue");
            await RunNativeAsync(() =>
            {
                Diagnostics.Log("Video core reinitialization: stop old core");
                StopCore();
                Diagnostics.Log("Video core reinitialization: dispose media player");
                _mediaPlayer?.Dispose();
                Diagnostics.Log("Video core reinitialization: dispose libvlc");
                DisposeLibVlcCore();
                _mediaPlayer = null;
                _libVLC = null;
                ReleaseVideoOutput();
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
        finally
        {
            Interlocked.Exchange(ref _stopping, 0);
            if (swapChain != 0) Marshal.Release(swapChain);
            if (deviceContext != 0) Marshal.Release(deviceContext);
        }
    }

    private void OnNativeLog(object? sender, LogEventArgs e)
    {
        var drift = IsAudioResampleDriftLog(e.Module, e.Message);
        if (e.Module == "direct3d11" && e.Message.StartsWith("using colorspace ", StringComparison.Ordinal))
            Diagnostics.Log("LibVLC output " + e.Message);
        else if (e.Level >= LogLevel.Warning)
        {
            var starvation = drift || IsAudioStarvationLog(e.Module, e.Message);
            var now = Environment.TickCount64;
            if (!starvation || now - Interlocked.Read(ref _lastAudioStarvationLogMs) >= 5000)
            {
                if (starvation) Interlocked.Exchange(ref _lastAudioStarvationLogMs, now);
                Diagnostics.Log($"LibVLC {e.Level} {e.Module}: {e.Message}");
            }
        }

        if (_disposed || _stopping != 0 || _currentMedia is null) return;

        if (drift && !_audioDisabledByUser)
        {
            var now = Environment.TickCount64;
            lock (_audioDriftSync)
            {
                if (_audioDriftWindowStartMs == 0 || now - _audioDriftWindowStartMs > 3000)
                {
                    _audioDriftWindowStartMs = now;
                    _audioDriftBurstCount = 1;
                }
                else if (++_audioDriftBurstCount >= 10)
                {
                    Interlocked.Exchange(ref _audioDriftResyncPending, 1);
                    _audioDriftWindowStartMs = 0;
                    _audioDriftBurstCount = 0;
                }
            }
        }

        if (IsHardwareDecodeFailureLog(e.Module, e.Message))
            Interlocked.Exchange(ref _decoderFailureReported, 1);
        if (!_audioDisabledByUser && IsAudioOutputFailureLog(e.Module, e.Message) &&
            IsFatalAudioOutputFailureLog(e.Module, e.Message))
            Interlocked.Exchange(ref _audioEndpointFailureMs, Environment.TickCount64);
    }

    internal static bool IsAudioOutputFailureLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module is "mmdevice" or "wasapi" or "directsound" or "waveout")
            return message.Contains("cannot start stream", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot create", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot negotiate", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot initialize", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot write", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot reset", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot flush", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot drain", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("stream invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("device invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("device changed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("deadlock", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("no audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x8889", StringComparison.OrdinalIgnoreCase);
        if (module == "main")
            return message.Contains("cannot open audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("audio output failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("no audio output", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("no suitable audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("failed to create audio output", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot start audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("module not functional", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static bool IsFatalAudioOutputFailureLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module is "mmdevice" or "wasapi")
            return message.Contains("device invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("stream invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_DEVICE_INVALIDATED", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_RESOURCES_INVALIDATED", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_SERVICE_NOT_RUNNING", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890004", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890026", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890010", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot initialize", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("cannot create", StringComparison.OrdinalIgnoreCase);
        if (module == "main")
            return message.Contains("cannot open audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("no suitable audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("failed to create audio output", StringComparison.OrdinalIgnoreCase);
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

    private void ResetAudioDriftTracking()
    {
        lock (_audioDriftSync)
        {
            _audioDriftWindowStartMs = 0;
            _audioDriftBurstCount = 0;
        }
        Interlocked.Exchange(ref _audioDriftResyncPending, 0);
    }

    internal static bool IsHardwareDecodeFailureLog(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module is "d3d11va" or "dxva2")
            return message.Contains("Unsupported bitdepth 10", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Failed to create video decoder", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("CreateDevice failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Could not get a valid video output", StringComparison.OrdinalIgnoreCase);
        if (module == "direct3d11")
            return message.Contains("Display creation failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("Could not get a valid video output", StringComparison.OrdinalIgnoreCase);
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
            _processOwnedRuntimes.Add(_libVLC);
#pragma warning disable CA1816 // Intentional: prevent LibVLC 3 GC finalizer crash on custom-callback native instance
            GC.SuppressFinalize(_libVLC);
#pragma warning restore CA1816
            Diagnostics.Log("LibVLC custom-callback runtime retained until process exit");
            return;
        }
        _libVLC.Dispose();
    }

    internal void ReleaseVideoOutput()
    {
        _videoOutputReady = false;
        var hasActiveCustomCallbacks = _libVLC is not null && _customCallbackRuntimes.Contains(_libVLC);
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
    public int NetworkCachingMs { get; set; } = 2000;
    public int LiveCachingMs { get; set; } = 1500;
    public bool HardwareDecoding { get; set; } = true;
    private bool _allowHdrSurface = true;
    internal bool HasHdrSurface { get; private set; }
    internal bool IsVideoOutputReady => _videoOutputReady;
    internal void AllowHdrOutput() => _allowHdrSurface = true;
    internal event EventHandler<long>? AudioOutputFallbackRequired;

    internal async Task EnableDirectSoundFallbackAsync(CancellationToken token)
    {
        if (_disposed || _useDirectSoundFallback) return;
        _useDirectSoundFallback = true;
        Interlocked.Exchange(ref _audioEndpointFailureMs, 0);
        var options = _swapChainOptions;
        _swapChainOptions = null;
        if (options is not null)
        {
            await EnsureInitializedAsync(options).ConfigureAwait(false);
        }
        else
        {
            await RunNativeAsync(() =>
            {
                StopCore();
                _mediaPlayer?.Dispose();
                DisposeLibVlcCore();
                ReleaseVideoOutput();
                _mediaPlayer = null;
                _libVLC = null;
            }, token).ConfigureAwait(false);
        }
        Diagnostics.Log("音频输出已自动切换至 DirectSound 兼容模式");
    }

    internal async Task DisableHdrOutputAsync(CancellationToken token)
    {
        if (!HasHdrSurface) return;
        var options = _swapChainOptions;
        _allowHdrSurface = false;
        HasHdrSurface = false;
        _swapChainOptions = null;
        if (options is not null) await EnsureInitializedAsync(options).ConfigureAwait(false);
    }
    internal void MarkCustomCallbackRuntime()
    {
        lock (_coreSync)
            if (_libVLC is not null) _customCallbackRuntimes.Add(_libVLC);
    }
    public bool IsStopping => _stopping != 0;
    public PlayerSnapshot LastSnapshot => _snapshot;
    public event EventHandler<float>? BufferingChanged;
    public event EventHandler? PlaybackChanged;
    internal event EventHandler<(int Width, int Height)>? VideoSizeDetected;

    public Task PlayAsync(PlaybackRequest request, CancellationToken cancellationToken = default) => PlayAsync(request, null, cancellationToken);

    internal Task PlayAsync(PlaybackRequest request, PlaybackTrackSelection? tracks, CancellationToken cancellationToken) =>
        RunNativeCoreAsync(async () => { await PlayCore(request, tracks, cancellationToken); return true; }, cancellationToken);

    private async Task PlayCore(PlaybackRequest request, PlaybackTrackSelection? tracks, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var player = EnsurePlayerCore();
        var libVLC = _libVLC!;
        Interlocked.Exchange(ref _stopping, 1);
        try { StopCore(); }
        finally { Interlocked.Exchange(ref _stopping, 0); }
        CurrentRequest = request;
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
        _pendingTracks = tracks;
        _trackAttempts = 0;
        _snapshotReads = 0;
        _videoFormat = null;
        _videoWidth = 0;
        _videoHeight = 0;
        _audioOnly = request.IsMusic;
        _audioOnlyReads = 0;
        _audioDisabledByUser = tracks?.Audio?.Id < 0;
        _lastStableAudioTrack = tracks?.Audio?.Id >= 0 ? tracks.Audio : null;
        _missingAudioReads = 0;
        _audioRecoveryAttempts = 0;
        _nextAudioRecoveryMs = 0;
        Interlocked.Exchange(ref _audioEndpointFailureMs, 0);
        Interlocked.Exchange(ref _decoderFailureReported, 0);
        Interlocked.Exchange(ref _lastAudioStarvationLogMs, 0);
        _lastHealthyAudioMs = 0;
        _nextSoftAudioResetMs = 0;
        _softAudioResets = 0;
        _deadAudioOutputReads = 0;
        _pendingSoftAudioRestoreTrack = -1;
        _pendingSoftAudioRestoreDueMs = 0;
        _softAudioRestoreRetries = 0;
        _audioClockResyncs = 0;
        _nextAudioClockResyncMs = 0;
        ResetAudioDriftTracking();
        _playStartedTickMs = Environment.TickCount64;
        _firstReadyTickMs = 0;
        _playbackGeneration++;
        _mediaInfo = string.Empty;
        _audioInfo = string.Empty;
        _snapshot = new(VLCState.Opening, false, request.StartPositionMs, 0, false, 0, [], [], -1, -1, null, tracks?.Rate ?? 1, Stopwatch.GetTimestamp(), string.Empty)
        { Volume = _volume, MediaGeneration = _playbackGeneration, PositionPending = !_positionApplied };
        BufferingPercent = 0;
        var isLocalFile = Uri.TryCreate(request.Url, UriKind.Absolute, out var parsed) && parsed.IsFile;
        var isLoopbackProxy = parsed is { IsLoopback: true };
        var isIso = request.IsDiscImage || IsoMediaReader.IsIsoPath(request.Url);
        try
        {
            _currentMagnet = request.Magnet;
            _currentInput = _currentMagnet?.CreateInput();
            var openedIsoDirect = false;
            if (_currentInput is null && isIso && isLocalFile && parsed is not null)
            {
                if (IsoMediaReader.InspectFile(parsed.LocalPath) is { } isoEntry)
                {
                    _currentInput = new IsoExtentMediaInput(parsed.LocalPath, isoEntry);
                    openedIsoDirect = true;
                    Diagnostics.Log($"ISO 本地镜像主影片直通: {isoEntry.DiscKind} -> {isoEntry.Path} ({isoEntry.Extents.Count} extents, {isoEntry.TotalLength} bytes)");
                }
            }
            else if (_currentInput is null && isIso && parsed is { Scheme: "http" or "https" })
            {
                var rangeStream = await HttpRangeIsoStream.TryOpenAsync(parsed, request.Headers, cancellationToken).ConfigureAwait(false);
                if (rangeStream is not null)
                {
                    if (IsoMediaReader.InspectStream(rangeStream) is { } isoEntry)
                    {
                        _currentInput = new IsoExtentMediaInput(rangeStream, isoEntry, ownsStream: true);
                        openedIsoDirect = true;
                        Diagnostics.Log($"ISO 远程分段主影片直通: {isoEntry.DiscKind} -> {isoEntry.Path} ({isoEntry.Extents.Count} extents, {isoEntry.TotalLength} bytes)");
                    }
                    else
                    {
                        await rangeStream.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            var media = _currentMedia = _currentInput is null
                ? new Media(libVLC, request.Url, FromType.FromLocation)
                : new Media(libVLC, _currentInput);
            if (tracks?.Paused == true) media.AddOption(":start-paused");
            if (request.IsMusic) media.AddOption(":no-video");
            player.EnableHardwareDecoding = HardwareDecoding;
            media.AddOption(HardwareDecoding ? ":avcodec-hw=any" : ":avcodec-hw=none");
            var isCustomRender = _customCallbackRuntimes.Contains(libVLC);
            var decodeThreads = (isCustomRender || !HardwareDecoding) ? DecoderThreads : 2;
            media.AddOption($":avcodec-threads={decodeThreads}");
            if (isIso && !openedIsoDirect)
            {
                media.AddOption(":no-bluray-menu");
                media.AddOption(":disc-caching=600");
            }
            if (isLocalFile || _currentInput is not null)
            {
                media.AddOption(isIso ? ":file-caching=600" : ":file-caching=300");
            }
            else if (isLoopbackProxy)
            {
                // Local loopback proxy already buffers 8-34s in RAM via CloudBlockCache / HLS prefetcher;
                // keep default VLC clock-jitter (5000ms) instead of 0 so HLS discontinuities, MPEG-TS PCR drift,
                // and dual-stream video+audio slaves never starve/drop audio output.
                var proxyNetworkCache = request.AudioTracks.Count > 0
                    ? Math.Clamp(NetworkCachingMs, 1200, 2500)
                    : Math.Clamp(NetworkCachingMs / 2, 900, 1600);
                media.AddOption(request.Kind == PlaybackKind.Live ? $":live-caching={Math.Min(LiveCachingMs, 1000)}" : $":network-caching={proxyNetworkCache}");
                media.AddOption(":file-caching=400");
                media.AddOption(":http-reconnect=true");
                media.AddOption(":adaptive-use-access=true");
            }
            else
            {
                media.AddOption(request.Kind == PlaybackKind.Live ? $":live-caching={LiveCachingMs}" : $":network-caching={NetworkCachingMs}");
                media.AddOption(":file-caching=400");
                media.AddOption(":http-reconnect=true");
                media.AddOption(":http-forward-cookies=true");
                media.AddOption(":adaptive-use-access=true");
            }
            if (request.UseAvformatDemuxer && !isIso) media.AddOption(":demux=avformat");
            foreach (var subtitle in request.Subtitles) media.AddSlave(MediaSlaveType.Subtitle, 3, subtitle);
            foreach (var audio in request.AudioTracks) media.AddSlave(MediaSlaveType.Audio, 3, audio);
            foreach (var (key, value) in request.Headers)
            {
                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-user-agent={value}");
                else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-referrer={value}");
            }
            if (ShouldProbeTracklessVideo(request, isLoopbackProxy))
            {
                try
                {
                    if (await media.Parse(MediaParseOptions.ParseNetwork, 1200, cancellationToken).ConfigureAwait(false) == MediaParsedStatus.Done &&
                        media.Tracks.Any(track => track.TrackType == TrackType.Video) &&
                        media.Tracks.All(track => track.TrackType != TrackType.Audio))
                    {
                        media.AddOption(":demux=avformat");
                        Diagnostics.Log("无音轨视频使用兼容解复用路径以保持真实进度");
                    }
                }
                catch (VLCException ex) { Diagnostics.Log($"媒体轨道预读失败，继续原生播放: {ex.GetType().Name}"); }
            }
            player.Buffering += OnBuffering;
            player.EndReached += OnPlaybackChanged;
            player.EncounteredError += OnPlaybackChanged;
            ApplyGeometryCore(player);
            if (_volume > 0 && player.Mute) player.Mute = false;
            player.Volume = _volume;
            if (!player.Play(media)) throw new InvalidOperationException("播放器无法启动该媒体，请尝试其他线路。");
            PlaybackChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            StopCore();
            throw;
        }
    }

    public void TogglePause() => SetPause(_snapshot.IsPlaying);

    /// <summary>
    /// Deterministic, high-priority pause/resume command that coalesces past queued volume/slider ticks
    /// and updates LastSnapshot immediately so UI & danmaku respond with minimal latency.
    /// </summary>
    public void SetPause(bool paused)
    {
        lock (_controlSync) _pendingPauseState = paused ? 1 : 0;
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
        var timeMs = _mediaPlayer.Time;
        var captured = Stopwatch.GetTimestamp();
        var rate = _mediaPlayer.Rate;
        var nowTick = Environment.TickCount64;
        var settling = _positionSync.AwaitingPosition(timeMs, state is VLCState.Playing or VLCState.Paused, rate, nowTick);
        var positionPending = settling || queuedSeek || !_positionApplied || _pendingSeek.HasValue;
        if (_hlsTimeline is null && CurrentRequest?.HlsVodTimelineProvider is { } readTimeline && nowTick >= _nextHlsTimelineCheckMs)
        {
            _nextHlsTimelineCheckMs = nowTick + 1000;
            _hlsTimeline = readTimeline();
        }
        if (!positionPending && state is VLCState.Playing or VLCState.Paused && _hlsTimeline is { } timeline)
            timeMs = _hlsClock.Observe(timeline, timeMs);
        var video = ReadVideoFormatCore(state);
        var audioTrack = _mediaPlayer.AudioTrack;
        var endpointFailureAt = Interlocked.Read(ref _audioEndpointFailureMs);
        var endpointFailure = endpointFailureAt > 0 && nowTick - endpointFailureAt < 10_000;
        var volume = _mediaPlayer.Volume;
        var canRecoverAudio = state == VLCState.Playing && !positionPending && BufferingPercent >= 99.5f &&
            nowTick - _playStartedTickMs >= 1200;

        // Complete phase 2 of a two-phase soft audio reset after giving LibVLC's audio output time to tear down.
        if (_pendingSoftAudioRestoreTrack >= 0 && state is VLCState.Playing or VLCState.Paused && nowTick >= _pendingSoftAudioRestoreDueMs)
        {
            var targetTrack = _pendingSoftAudioRestoreTrack;
            if (SelectAudioTrackCore(targetTrack))
            {
                _pendingSoftAudioRestoreTrack = -1;
                _softAudioRestoreRetries = 0;
                if (_volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                _mediaPlayer.Volume = _volume;
                audioTrack = _mediaPlayer.AudioTrack;
                volume = _mediaPlayer.Volume;
                Diagnostics.Log($"音频输出两阶段软重置已恢复音轨: generation={_playbackGeneration}, target={targetTrack}, actual={audioTrack}, volume={volume}, attempt={_softAudioResets}");
            }
            else if (++_softAudioRestoreRetries >= 3)
            {
                _pendingSoftAudioRestoreTrack = -1;
                _softAudioRestoreRetries = 0;
                Diagnostics.Log($"音频软重置未能重连音轨: generation={_playbackGeneration}, target={targetTrack}");
            }
        }

        var refreshTrackInfo = ++_snapshotReads <= 4 || _snapshotReads % 20 == 0 || audioTrack != previous.AudioTrack;
        var readTracks = refreshTrackInfo ||
            state == VLCState.Playing && !_audioDisabledByUser && (audioTrack < 0 || volume < 0);
        var audio = readTracks ? DescribeTracks(_mediaPlayer.AudioTrackDescription) : _snapshot.AudioTracks;
        var subtitles = readTracks ? DescribeTracks(_mediaPlayer.SpuDescription) : _snapshot.SubtitleTracks;
        var hasAudio = audio.Any(track => track.Id >= 0);
        var staleAudioTrackId = hasAudio && audioTrack >= 0 && !audio.Any(track => track.Id == audioTrack);
        var effectiveAudioTrack = staleAudioTrackId ? -1 : audioTrack;

        if (canRecoverAudio && !_audioDisabledByUser && hasAudio && volume < 0 && _pendingSoftAudioRestoreTrack < 0)
            _deadAudioOutputReads = Math.Min(8, _deadAudioOutputReads + 1);
        else
            _deadAudioOutputReads = 0;

        if (state is VLCState.Playing or VLCState.Paused && effectiveAudioTrack >= 0 && _pendingSoftAudioRestoreTrack < 0)
        {
            _missingAudioReads = 0;
            if (audio.FirstOrDefault(track => track.Id == effectiveAudioTrack) is { } matched)
                _lastStableAudioTrack = matched;
            if (volume < 0) _lastHealthyAudioMs = 0;
            else if (_lastHealthyAudioMs == 0) _lastHealthyAudioMs = nowTick;
            else if (nowTick - _lastHealthyAudioMs >= 60_000)
            {
                _audioRecoveryAttempts = 0;
                _softAudioResets = 0;
                _audioClockResyncs = 0;
                _lastHealthyAudioMs = nowTick;
            }
            var deadAoutTriggered = ShouldTriggerDeadAudioRecovery(_audioDisabledByUser, hasAudio, effectiveAudioTrack, volume, _deadAudioOutputReads);
            var softTrigger = canRecoverAudio && _pendingTracks is null && nowTick >= _nextSoftAudioResetMs && deadAoutTriggered;
            if (softTrigger)
            {
                if (_softAudioResets < 2 || (_useDirectSoundFallback && _softAudioResets < 4))
                {
                    _softAudioResets++;
                    _deadAudioOutputReads = 0;
                    _nextSoftAudioResetMs = nowTick + 6000;
                    _lastHealthyAudioMs = 0;
                    if (_mediaPlayer.SetAudioTrack(-1))
                    {
                        _pendingSoftAudioRestoreTrack = effectiveAudioTrack;
                        _pendingSoftAudioRestoreDueMs = nowTick + 250;
                        _softAudioRestoreRetries = 0;
                    }
                    audioTrack = _mediaPlayer.AudioTrack;
                    Diagnostics.Log($"音频输出连续不可用，启动音轨软重置: generation={_playbackGeneration}, target={effectiveAudioTrack}, attempt={_softAudioResets}, endpointFailure={endpointFailure}");
                }
                else if (!_useDirectSoundFallback)
                {
                    RequestAudioOutputFallbackCore("selected-track");
                }
            }
            else if (canRecoverAudio && _pendingTracks is null && _pendingSoftAudioRestoreTrack < 0 &&
                effectiveAudioTrack >= 0 && volume >= 0 && (CurrentRequest?.AudioTracks.Count ?? 0) == 0 &&
                Interlocked.Exchange(ref _audioDriftResyncPending, 0) != 0 &&
                nowTick >= _nextAudioClockResyncMs && _audioClockResyncs < 3)
            {
                _audioClockResyncs++;
                _nextAudioClockResyncMs = nowTick + 15_000;
                _lastHealthyAudioMs = 0;
                if (_mediaPlayer.SetAudioTrack(-1))
                {
                    _pendingSoftAudioRestoreTrack = effectiveAudioTrack;
                    _pendingSoftAudioRestoreDueMs = nowTick + 120;
                    _softAudioRestoreRetries = 0;
                    audioTrack = _mediaPlayer.AudioTrack;
                    Diagnostics.Log($"检测到跳转后音频时钟持续漂移，执行原地音频时钟重同步: generation={_playbackGeneration}, target={effectiveAudioTrack}, attempt={_audioClockResyncs}");
                }
            }
        }
        else if (canRecoverAudio && _pendingTracks is null && _pendingSoftAudioRestoreTrack < 0 && hasAudio && !_audioDisabledByUser)
        {
            _lastHealthyAudioMs = 0;
            if (ShouldRecoverAudioTrack(_audioDisabledByUser, hasAudio, effectiveAudioTrack, ++_missingAudioReads, _audioRecoveryAttempts) &&
                nowTick >= _nextAudioRecoveryMs)
            {
                _audioRecoveryAttempts++;
                _missingAudioReads = 0;
                _nextAudioRecoveryMs = nowTick + 3000;
                var preferred = SelectFallbackAudioTrack(audio, _lastStableAudioTrack);
                if (preferred is not null && SelectAudioTrackCore(preferred.Id))
                {
                    if (_volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                    _mediaPlayer.Volume = _volume;
                    audioTrack = _mediaPlayer.AudioTrack;
                    volume = _mediaPlayer.Volume;
                    Diagnostics.Log($"自动恢复播放中途丢失的音轨: generation={_playbackGeneration}, target={preferred.Id}, actual={audioTrack}, staleId={staleAudioTrackId}");
                }
            }
        }
        if (canRecoverAudio && !_useDirectSoundFallback && !_audioDisabledByUser && _pendingTracks is null &&
            effectiveAudioTrack < 0 && audioTrack < 0 && volume < 0 && _deadAudioOutputReads >= 6 &&
            (endpointFailure || _audioRecoveryAttempts >= 6) && nowTick >= _nextSoftAudioResetMs)
            RequestAudioOutputFallbackCore("missing-track");
        bool hasPendingVolume;
        lock (_controlSync) hasPendingVolume = _pendingVolume >= 0;
        if (state == VLCState.Playing && !hasPendingVolume && volume >= 0)
        {
            if (_volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
            if (volume != _volume)
            {
                _mediaPlayer.Volume = _volume;
                volume = _mediaPlayer.Volume;
            }
        }
        ApplyAudioDelayCore();
        if (audioTrack < 0) _audioInfo = string.Empty;
        else if ((refreshTrackInfo || audioTrack != previous.AudioTrack) && _currentMedia is not null)
            _audioInfo = ReadAudioInfo(_currentMedia.Tracks, audioTrack);
        var mediaInfo = _mediaInfo.Length == 0 ? _audioInfo
            : _audioInfo.Length == 0 ? _mediaInfo : $"{_mediaInfo} · {_audioInfo}";
        _snapshot = new PlayerSnapshot(state, _mediaPlayer.IsPlaying, Math.Max(0, timeMs), Math.Max(0, _mediaPlayer.Length),
            _mediaPlayer.IsSeekable, BufferingPercent, audio, subtitles, audioTrack, _mediaPlayer.Spu, video, rate,
            captured, mediaInfo, _appliedSeekGeneration)
        {
            AudioOnly = _audioOnly, Volume = volume, MediaGeneration = _playbackGeneration, PositionPending = positionPending,
            AudioInfo = _audioInfo, DecoderFailureReported = Volatile.Read(ref _decoderFailureReported) != 0
        };
        if (previous.State != state || previous.AudioTrack != audioTrack || previous.Volume != volume ||
            previous.Rate != _snapshot.Rate || previous.MediaGeneration != _playbackGeneration)
        {
            Diagnostics.Log($"Playback state: generation={_playbackGeneration}, {previous.State}->{state}, " +
                $"audio={previous.AudioTrack}->{audioTrack}, volume={previous.Volume}->{volume}, rate={previous.Rate}->{_snapshot.Rate}");
        }
        return _snapshot;
    }, token);

    private void RequestAudioOutputFallbackCore(string reason)
    {
        _nextSoftAudioResetMs = Environment.TickCount64 + 6000;
        Diagnostics.Log($"音频输出持续不可用，检查 DirectSound 回退: generation={_playbackGeneration}, reason={reason}");
        AudioOutputFallbackRequired?.Invoke(this, _playbackGeneration);
    }

    internal Task<bool> IsAudioOutputFallbackStillNeededAsync(long generation, CancellationToken token) => RunNativeCoreAsync(() =>
        generation == _playbackGeneration && !_useDirectSoundFallback && !_audioDisabledByUser &&
        _mediaPlayer is { State: VLCState.Playing, Volume: < 0 } &&
        !_snapshot.PositionPending && _pendingSoftAudioRestoreTrack < 0 && _deadAudioOutputReads >= 3, token);

    private VideoFormat? ReadVideoFormatCore(VLCState state)
    {
        if (_audioOnly || _videoFormat is not null || _currentMedia is null || _mediaPlayer is null ||
            state is not (VLCState.Playing or VLCState.Paused)) return _videoFormat;
        uint width = 0, height = 0;
        var allTracks = _currentMedia.Tracks;
        var videoTracks = allTracks.Where(track => track.TrackType == TrackType.Video && track.Data.Video.Height > 0).ToArray();
        if (videoTracks.Length == 0)
        {
            if (_mediaPlayer.Size(0, ref width, ref height) && height > 0)
            {
                _videoWidth = (int)width;
                _videoHeight = (int)height;
                _videoFormat = new VideoFormat((int)height, 0);
                _mediaInfo = $"{width}×{height} · {(HardwareDecoding ? "D3D11 硬解" : "软解")}";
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
        _videoWidth = (int)video.Width;
        _videoHeight = (int)video.Height;
        var fps = video.FrameRateDen == 0 ? 0d : (double)video.FrameRateNum / video.FrameRateDen;
        var frameRate = VideoFormat.HighFrameRate(fps);
        _videoFormat = new VideoFormat((int)video.Height, frameRate);
        VideoSizeDetected?.Invoke(this, (_videoWidth, _videoHeight));

        var vCodec = FormatFourCc(track.Codec);
        var parts = new List<string> { $"{video.Width}×{video.Height}" };
        if (fps is > 1 and < 240) parts.Add($"{fps:0.##} fps");
        if (vCodec.Length > 0) parts.Add(vCodec);
        parts.Add(HardwareDecoding ? "D3D11 硬解" : "软解");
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

    public long Seek(long positionMs)
    {
        long gen;
        lock (_controlSync)
        {
            gen = ++_seekGeneration;
            _pendingImmediateSeek = new(Math.Max(0, positionMs), gen, Environment.TickCount64 + 4500);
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
                            if (currentState != VLCState.Paused) _mediaPlayer.SetPause(true);
                        }
                        else
                        {
                            if (currentState == VLCState.Paused) _mediaPlayer.SetPause(false);
                            else if (currentState is not (VLCState.Playing or VLCState.Buffering or VLCState.Opening))
                                _mediaPlayer.Play();
                        }
                        PlaybackChanged?.Invoke(this, EventArgs.Empty);
                    }

                    // Establish the new playback rate before requesting the clock discontinuity.
                    if (rate > 0f) _mediaPlayer.SetRate(rate);

                    // Keep target and generation together until the seek can be issued.
                    if (pendingSeek is { } seek && _currentMedia is not null)
                    {
                        _pendingStartPosition = 0;
                        _pendingSeek = TryApplySeekCore(seek) || CurrentRequest?.Kind != PlaybackKind.Vod ? null : seek;
                    }

                    if (volume >= 0)
                    {
                        if (volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                        _mediaPlayer.Volume = volume;
                    }
                    if (subDelay != long.MinValue) _mediaPlayer.SetSpuDelay(subDelay * 1000L);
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

    private void StopCore()
    {
        ClearPendingControls();
        if (_currentMedia is null && _currentMagnet is null) return;
        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Buffering -= OnBuffering;
            _mediaPlayer.EndReached -= OnPlaybackChanged;
            _mediaPlayer.EncounteredError -= OnPlaybackChanged;
        }
        var current = _currentMedia;
        var magnet = _currentMagnet;
        magnet?.CancelReads();
        try { _mediaPlayer?.Stop(); }
        finally
        {
            current?.Dispose();
            _currentInput?.Dispose();
            _currentInput = null;
            _currentMagnet = null;
            if (magnet is not null) magnet.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _currentMedia = null;
            _pendingSeek = null;
            _positionSync.Reset();
            _positionApplied = true;
            _pendingTracks = null;
            _pendingSoftAudioRestoreTrack = -1;
            _softAudioRestoreRetries = 0;
            _audioClockResyncs = 0;
            _nextAudioClockResyncMs = 0;
            ResetAudioDriftTracking();
            _deadAudioOutputReads = 0;
            _videoFormat = null;
            _mediaInfo = string.Empty;
            BufferingPercent = 100;
            _snapshot = new(VLCState.Stopped, false, _snapshot.TimeMs, _snapshot.LengthMs, false, 100,
                [], [], -1, -1, null, _snapshot.Rate, Stopwatch.GetTimestamp(), string.Empty);
            PlaybackChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public Task StopAsync()
    {
        lock (_stopSync)
        {
            if (_stopTask is { IsCompleted: false } pending) return pending;
            Interlocked.Exchange(ref _stopping, 1);
            _currentMagnet?.CancelReads();
            var task = RunNativeAsync(StopCore, CancellationToken.None);
            _stopTask = ClearStoppingAsync(task);
            return _stopTask;
        }
    }

    private async Task ClearStoppingAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        finally { Interlocked.Exchange(ref _stopping, 0); }
    }

    private void ApplyPendingPositionCore()
    {
        if (_mediaPlayer is null || _positionApplied && !_pendingSeek.HasValue) return;
        var playingOrPaused = _mediaPlayer.State is VLCState.Playing or VLCState.Paused;
        if (_pendingSeek is { } seek)
        {
            if (TryApplySeekCore(seek) || Environment.TickCount64 >= seek.ExpiresAtMs)
            {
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
            _positionApplied = TryApplySeekCore(new(target, 0)) || readyElapsed >= 5000;
        }
    }

    private bool TryApplySeekCore(PlaybackSeek seek)
    {
        if (_mediaPlayer is not { Length: > 0 and var length, IsSeekable: true } player) return false;
        var target = Math.Clamp(seek.TargetMs, 0, length);
        var beforeMs = player.Time;
        ResetAudioDriftTracking();
        _hlsClock.Reset();
        player.Time = target;
        var afterSeekNow = Environment.TickCount64;
        var isRemote = !(Uri.TryCreate(CurrentRequest?.Url, UriKind.Absolute, out var uri) && uri.IsFile);
        var isInitialResume = seek.Generation == 0 && target > 5000 && beforeMs < 3000;
        var settleTimeoutMs = isRemote
            ? (isInitialResume ? PlaybackPositionSync.RemoteResumeSettleTimeoutMs : PlaybackPositionSync.RemoteSeekSettleTimeoutMs)
            : PlaybackPositionSync.DefaultSettleTimeoutMs;
        _positionSync.Begin(target, beforeMs, afterSeekNow, settleTimeoutMs);
        _positionApplied = true;
        if (seek.Generation > 0)
        {
            _appliedSeekGeneration = seek.Generation;
            _nextImmediateSeekMs = afterSeekNow + NativeSeekIntervalMs;
        }
        return true;
    }

    internal Task<PlaybackTrackSelection> CaptureTrackSelectionAsync(CancellationToken token) => RunNativeAsync(() =>
    {
        if (_mediaPlayer is null) return new PlaybackTrackSelection(null, null, false, 1);
        var currentId = _mediaPlayer.AudioTrack;
        var current = currentId >= 0 ? DescribeTrack(_mediaPlayer.AudioTrackDescription, currentId) : null;
        var audio = SelectAudioTrackForTransfer(currentId, current, _audioDisabledByUser, _lastStableAudioTrack);
        var subtitle = DescribeTrack(_mediaPlayer.SpuDescription, _mediaPlayer.Spu);
        lock (_controlSync)
        {
            var audioDelay = _pendingAudioDelayMs == long.MinValue ? _audioDelayUs : _pendingAudioDelayMs * 1000;
            var paused = _pendingPauseState < 0 ? _mediaPlayer.State == VLCState.Paused : _pendingPauseState == 1;
            var rate = _pendingRate > 0 ? _pendingRate : _mediaPlayer.Rate;
            return new PlaybackTrackSelection(audio, subtitle, paused, rate, audioDelay);
        }
    }, token);

    private void ApplyPendingTracksCore()
    {
        if (_mediaPlayer is null || _pendingTracks is not { } tracks || _mediaPlayer.State is not (VLCState.Playing or VLCState.Paused)) return;
        if (_trackAttempts == 0)
        {
            if (tracks.Rate > 0) _mediaPlayer.SetRate(tracks.Rate);
            if (tracks.Paused && _mediaPlayer.State != VLCState.Paused) _mediaPlayer.SetPause(true);
        }
        var allowFallback = _trackAttempts >= 3;
        var audio = tracks.Audio is { } a && !RestoreTrack(a, _mediaPlayer.AudioTrackDescription, SelectAudioTrackCore, allowFallback) ? a : null;
        var subtitle = tracks.Subtitle is { } s && !RestoreTrack(s, _mediaPlayer.SpuDescription, _mediaPlayer.SetSpu, allowFallback: false) ? s : null;
        _pendingTracks = ++_trackAttempts >= 8 || audio is null && subtitle is null ? null : tracks with { Audio = audio, Subtitle = subtitle };
    }

    internal Task<bool> SelectTrackAsync(bool subtitle, int id) => RunNativeAsync(() =>
    {
        if (_disposed || _mediaPlayer is null) return false;
        if (_pendingTracks is { } tracks) _pendingTracks = subtitle ? tracks with { Subtitle = null } : tracks with { Audio = null };
        if (subtitle) return _mediaPlayer.SetSpu(id);
        var changed = _mediaPlayer.AudioTrack != id;
        if (!SelectAudioTrackCore(id)) return false;
        _pendingSoftAudioRestoreTrack = -1;
        _deadAudioOutputReads = 0;
        Interlocked.Exchange(ref _audioEndpointFailureMs, 0);
        bool seekQueued;
        lock (_controlSync) seekQueued = _pendingImmediateSeek.HasValue;
        if (changed && id >= 0 && CurrentRequest?.SeekOnAudioTrackChange == true &&
            _mediaPlayer.Time is >= 0 and var position && _positionApplied && _pendingSeek is null && !seekQueued)
            TryApplySeekCore(new(position, 0));
        return true;
    }, CancellationToken.None);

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

    internal Task<bool> AddSubtitleAsync(Uri file) => RunNativeAsync(() =>
        _mediaPlayer is not null && _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, file.AbsoluteUri, true), CancellationToken.None);

    internal void SetRate(float rate)
    {
        if (rate <= 0f || !float.IsFinite(rate)) return;
        lock (_controlSync) _pendingRate = rate;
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
        lock (_controlSync) _pendingAudioDelayMs = delayMs;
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

    internal static PlaybackTrack? SelectAudioTrackForTransfer(int currentId, PlaybackTrack? current, bool disabledByUser,
        PlaybackTrack? lastStable)
    {
        if (currentId >= 0) return current;
        return disabledByUser ? new PlaybackTrack(-1, null) : lastStable;
    }

    internal static bool ShouldRecoverAudioTrack(bool disabledByUser, bool hasAudioTracks, int currentAudioTrack,
        int consecutiveMissingReads, int recoveryAttempts) =>
        !disabledByUser && hasAudioTracks && currentAudioTrack < 0 && consecutiveMissingReads >= 4 && recoveryAttempts < 6;

    internal static bool ShouldTriggerDeadAudioRecovery(bool disabledByUser, bool hasAudioTracks, int effectiveAudioTrack,
        int volume, int consecutiveDeadReads) =>
        !disabledByUser && hasAudioTracks && effectiveAudioTrack >= 0 && volume < 0 && consecutiveDeadReads >= 3;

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

    internal static PlaybackTrack? SelectFallbackAudioTrack(IReadOnlyList<PlaybackTrack> available, PlaybackTrack? lastStable)
    {
        if (available.Count == 0) return null;
        if (lastStable is { Id: >= 0 })
        {
            if (!string.IsNullOrWhiteSpace(lastStable.Name) &&
                available.FirstOrDefault(track => track.Id >= 0 && string.Equals(track.Name, lastStable.Name, StringComparison.Ordinal)) is { } byName)
                return byName;
            if (available.FirstOrDefault(track => track.Id == lastStable.Id) is { } byId)
                return byId;
        }
        return available.FirstOrDefault(track => track.Id >= 0);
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
        BufferingChanged?.Invoke(this, e.Cache);
    }

    private void OnPlaybackChanged(object? sender, EventArgs e) => PlaybackChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Diagnostics.Log("PlayerService dispose: stop core");
        _currentMagnet?.CancelReads();
        try { _nativeGate.Wait(); StopCore(); }
        catch (Exception ex) { Diagnostics.Log($"LibVLC dispose failed: {ex.GetType().Name}"); }
        finally { _nativeGate.Release(); }
        Diagnostics.Log("PlayerService dispose: media player");
        _mediaPlayer?.Dispose();
        Diagnostics.Log("PlayerService dispose: libvlc");
        DisposeLibVlcCore();
        _mediaPlayer = null;
        _libVLC = null;
        ReleaseVideoOutput();
        Diagnostics.Log("PlayerService dispose: completed");
    }
}
