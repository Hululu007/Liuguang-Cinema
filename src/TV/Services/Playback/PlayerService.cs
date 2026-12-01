using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using TV.Models;

namespace TV.Services.Playback;

public sealed record PlaybackTrack(int Id, string? Name);
internal sealed record PlaybackTrackSelection(PlaybackTrack? Audio, PlaybackTrack? Subtitle, bool Paused = false, float Rate = 1);
public sealed record PlayerSnapshot(VLCState State, bool IsPlaying, long TimeMs, long LengthMs, bool CanSeek,
    float BufferingPercent, IReadOnlyList<PlaybackTrack> AudioTracks, IReadOnlyList<PlaybackTrack> SubtitleTracks,
    int AudioTrack, int SubtitleTrack, VideoFormat? VideoFormat, float Rate,
    long CapturedAtTimestamp = 0, string MediaInfo = "", long SeekGeneration = 0)
{
    internal bool AudioOnly { get; init; }
    public int Volume { get; init; }
    public long MediaGeneration { get; init; }
}

public sealed class PlayerService : IDisposable
{
    private static readonly int DecoderThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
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
    private long? _pendingSeekPosition;
    private bool _positionApplied;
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
    private int _audioOutputFaultPending;
    private int _hardAudioOutputFaults;
    private int _audioStarvationCount;
    private long _audioStarvationWindowStartMs;
    private long _lastHealthyAudioMs;
    private long _nextSoftAudioResetMs;
    private int _softAudioResets;
    private bool _useDirectSoundFallback;
    private long _playbackGeneration;
    private string _mediaInfo = string.Empty;
    private bool _videoOutputReady;
    private int _snapshotReads;
    private int _volume = 85;
    private string? _aspectRatio;
    private string? _cropGeometry;
    private PlayerSnapshot _snapshot = new(VLCState.NothingSpecial, false, 0, 0, false, 100, [], [], -1, -1, null, 1);

    private readonly object _controlSync = new();
    private int _controlPumpScheduled;
    private int _pendingPauseState = -1; // -1 none, 0 play, 1 pause
    private long _pendingImmediateSeekMs = -1;
    private long _seekGeneration;
    private long _appliedSeekGeneration;
    private int _pendingVolume = -1;
    private float _pendingRate = -1f;
    private long _pendingSubtitleDelayMs = long.MinValue;
    private long _pendingAudioDelayMs = long.MinValue;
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
        if (e.Module == "direct3d11" && e.Message.StartsWith("using colorspace ", StringComparison.Ordinal))
            Diagnostics.Log("LibVLC output " + e.Message);
        else if (e.Level >= LogLevel.Warning) Diagnostics.Log($"LibVLC {e.Level} {e.Module}: {e.Message}");

        if (IsHardwareDecodeFailureLog(e.Module, e.Message))
            CompatibilityRecoveryRequired?.Invoke(null, EventArgs.Empty);

        if (_disposed || _stopping != 0 || _audioDisabledByUser || _currentMedia is null) return;

        if (IsAudioOutputFailureLog(e.Module, e.Message))
        {
            Interlocked.Exchange(ref _audioOutputFaultPending, 1);
            var hard = Interlocked.Increment(ref _hardAudioOutputFaults);
            if (hard >= 2 && !_useDirectSoundFallback)
                AudioOutputFallbackRequired?.Invoke(this, EventArgs.Empty);
        }
        else if (IsAudioStarvationLog(e.Module, e.Message) && _snapshot.State == VLCState.Playing && _snapshot.TimeMs > 3000)
        {
            var now = Environment.TickCount64;
            var windowStart = Volatile.Read(ref _audioStarvationWindowStartMs);
            if (windowStart == 0 || now - windowStart > 5000)
            {
                Volatile.Write(ref _audioStarvationWindowStartMs, now);
                Interlocked.Exchange(ref _audioStarvationCount, 1);
            }
            else if (Interlocked.Increment(ref _audioStarvationCount) >= 10)
            {
                Interlocked.Exchange(ref _audioStarvationCount, 0);
                Volatile.Write(ref _audioStarvationWindowStartMs, now);
                Interlocked.Exchange(ref _audioOutputFaultPending, 1);
            }
        }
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
                   message.Contains("stream invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("device invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x8889", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("failed to", StringComparison.OrdinalIgnoreCase);
        if (module == "main")
            return message.Contains("cannot open audio", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("audio output failed", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("module not functional", StringComparison.OrdinalIgnoreCase);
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
        if (_customCallbackRuntimes.Count > 0)
        {
            _swapChain = _deviceContext = 0;
            _swapChainOptions = null;
            return;
        }
        if (_swapChain != 0) Marshal.Release(_swapChain);
        if (_deviceContext != 0) Marshal.Release(_deviceContext);
        _swapChain = _deviceContext = 0;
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
    internal bool IsDirectSoundFallbackActive => _useDirectSoundFallback;
    internal void AllowHdrOutput() => _allowHdrSurface = true;
    internal static event EventHandler? CompatibilityRecoveryRequired;
    internal event EventHandler? AudioOutputFallbackRequired;

    internal async Task EnableDirectSoundFallbackAsync(CancellationToken token)
    {
        if (_disposed || _useDirectSoundFallback) return;
        _useDirectSoundFallback = true;
        Interlocked.Exchange(ref _hardAudioOutputFaults, 0);
        Interlocked.Exchange(ref _audioOutputFaultPending, 0);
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
        _pendingSeekPosition = null;
        _positionApplied = request.StartPositionMs <= 0;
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
        Interlocked.Exchange(ref _audioOutputFaultPending, 0);
        Interlocked.Exchange(ref _hardAudioOutputFaults, 0);
        Interlocked.Exchange(ref _audioStarvationCount, 0);
        Volatile.Write(ref _audioStarvationWindowStartMs, 0);
        _lastHealthyAudioMs = 0;
        _nextSoftAudioResetMs = 0;
        _softAudioResets = 0;
        _playbackGeneration++;
        _mediaInfo = string.Empty;
        _snapshot = new(VLCState.Opening, false, request.StartPositionMs, 0, false, 0, [], [], -1, -1, null, tracks?.Rate ?? 1, Stopwatch.GetTimestamp(), string.Empty)
        { Volume = _volume, MediaGeneration = _playbackGeneration };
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
            if (request.IsMusic) media.AddOption(":no-video");
            player.EnableHardwareDecoding = HardwareDecoding;
            media.AddOption(HardwareDecoding ? ":avcodec-hw=any" : ":avcodec-hw=none");
            var decodeThreads = HardwareDecoding ? 2 : DecoderThreads;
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
            if (request.Kind == PlaybackKind.Vod && !request.IsMusic && !isIso && request.Magnet is null && !request.IsIncomingCast && request.AudioTracks.Count == 0)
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
        ApplyPendingPositionCore();
        ApplyPendingTracksCore();
        var previous = _snapshot;
        var state = _mediaPlayer.State;
        var video = ReadVideoFormatCore(state);
        var audioTrack = _mediaPlayer.AudioTrack;
        var audioFaultPending = Volatile.Read(ref _audioOutputFaultPending) != 0;
        var readTracks = ++_snapshotReads <= 4 || _snapshotReads % 20 == 0 ||
            state == VLCState.Playing && !_audioDisabledByUser && (audioTrack < 0 || audioFaultPending);
        var audio = readTracks ? DescribeTracks(_mediaPlayer.AudioTrackDescription) : _snapshot.AudioTracks;
        var subtitles = readTracks ? DescribeTracks(_mediaPlayer.SpuDescription) : _snapshot.SubtitleTracks;
        var staleAudioTrackId = readTracks && audio.Count > 0 && audioTrack >= 0 && !audio.Any(track => track.Id == audioTrack);
        var effectiveAudioTrack = staleAudioTrackId ? -1 : audioTrack;
        if (state is VLCState.Playing or VLCState.Paused && effectiveAudioTrack >= 0)
        {
            _missingAudioReads = 0;
            if (audio.FirstOrDefault(track => track.Id == effectiveAudioTrack) is { } matched)
                _lastStableAudioTrack = matched;
            var nowTick = Environment.TickCount64;
            if (_lastHealthyAudioMs == 0) _lastHealthyAudioMs = nowTick;
            else if (nowTick - _lastHealthyAudioMs >= 60_000 && !audioFaultPending)
            {
                _audioRecoveryAttempts = 0;
                _softAudioResets = 0;
                Interlocked.Exchange(ref _hardAudioOutputFaults, 0);
                _lastHealthyAudioMs = nowTick;
            }
            if (state == VLCState.Playing && _pendingTracks is null && !_audioDisabledByUser &&
                Interlocked.Exchange(ref _audioOutputFaultPending, 0) != 0 &&
                _softAudioResets < 3 && nowTick >= _nextSoftAudioResetMs)
            {
                _softAudioResets++;
                _nextSoftAudioResetMs = nowTick + 8000;
                _lastHealthyAudioMs = 0;
                var position = _mediaPlayer.Time;
                _ = _mediaPlayer.SetAudioTrack(-1);
                if (SelectAudioTrackCore(effectiveAudioTrack))
                {
                    if (position > 0 && (CurrentRequest?.SeekOnAudioTrackChange == true || CurrentRequest?.AudioTracks.Count > 0) && _mediaPlayer.IsSeekable)
                        _mediaPlayer.Time = position;
                    if (_volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                    _mediaPlayer.Volume = _volume;
                    audioTrack = _mediaPlayer.AudioTrack;
                    Diagnostics.Log($"音频输出异常已自动软重置音轨: generation={_playbackGeneration}, target={effectiveAudioTrack}, actual={audioTrack}, attempt={_softAudioResets}");
                }
            }
        }
        else if (state == VLCState.Playing && _pendingTracks is null && audio.Count > 0 && !_audioDisabledByUser)
        {
            _lastHealthyAudioMs = 0;
            if (ShouldRecoverAudioTrack(_audioDisabledByUser, audio.Count > 0, effectiveAudioTrack, ++_missingAudioReads, _audioRecoveryAttempts) &&
                Environment.TickCount64 >= _nextAudioRecoveryMs)
            {
                _audioRecoveryAttempts++;
                _missingAudioReads = 0;
                _nextAudioRecoveryMs = Environment.TickCount64 + 3000;
                Interlocked.Exchange(ref _audioOutputFaultPending, 0);
                var preferred = SelectFallbackAudioTrack(audio, _lastStableAudioTrack);
                if (preferred is not null && SelectAudioTrackCore(preferred.Id))
                {
                    if (_volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                    _mediaPlayer.Volume = _volume;
                    audioTrack = _mediaPlayer.AudioTrack;
                    Diagnostics.Log($"自动恢复播放中途丢失的音轨: generation={_playbackGeneration}, target={preferred.Id}, actual={audioTrack}, staleId={staleAudioTrackId}");
                }
            }
        }
        var volume = _mediaPlayer.Volume;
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
        _snapshot = new PlayerSnapshot(state, _mediaPlayer.IsPlaying, Math.Max(0, _mediaPlayer.Time), Math.Max(0, _mediaPlayer.Length),
            _mediaPlayer.IsSeekable, BufferingPercent, audio, subtitles, audioTrack, _mediaPlayer.Spu, video, _mediaPlayer.Rate,
            Stopwatch.GetTimestamp(), _mediaInfo, Volatile.Read(ref _appliedSeekGeneration))
        { AudioOnly = _audioOnly, Volume = volume, MediaGeneration = _playbackGeneration };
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
                var hasDeclaredVideo = CurrentRequest?.HasFixedVideoTrack == true ||
                    CurrentRequest?.Kind != PlaybackKind.Vod ||
                    CurrentRequest?.AvailableVideoHeights is { Count: > 0 } ||
                    CurrentRequest?.AvailableQualities?.Any(q => q.Height > 0) == true ||
                    CurrentRequest?.ColorKind is not (null or VideoColorKind.Unknown) ||
                    _mediaPlayer.VideoTrackCount > 0;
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
        var audioTrack = allTracks.FirstOrDefault(t => t.TrackType == TrackType.Audio);
        var aCodec = audioTrack.TrackType == TrackType.Audio ? FormatFourCc(audioTrack.Codec) : string.Empty;
        var parts = new List<string> { $"{video.Width}×{video.Height}" };
        if (fps is > 1 and < 240) parts.Add($"{fps:0.##} fps");
        if (vCodec.Length > 0) parts.Add(vCodec);
        if (aCodec.Length > 0) parts.Add(aCodec);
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

    public long Seek(long positionMs)
    {
        var gen = Interlocked.Increment(ref _seekGeneration);
        lock (_controlSync) _pendingImmediateSeekMs = Math.Max(0, positionMs);
        ScheduleControlPump();
        return gen;
    }

    private void ClearPendingControls()
    {
        lock (_controlSync)
        {
            _pendingPauseState = -1;
            _pendingImmediateSeekMs = -1;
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
                int pauseState;
                long seekMs;
                int volume;
                float rate;
                long subDelay;
                long audDelay;
                bool geometry;
                lock (_controlSync)
                {
                    pauseState = _pendingPauseState;
                    seekMs = _pendingImmediateSeekMs;
                    volume = _pendingVolume;
                    rate = _pendingRate;
                    subDelay = _pendingSubtitleDelayMs;
                    audDelay = _pendingAudioDelayMs;
                    geometry = _pendingGeometryUpdate;

                    _pendingPauseState = -1;
                    _pendingImmediateSeekMs = -1;
                    _pendingVolume = -1;
                    _pendingRate = -1f;
                    _pendingSubtitleDelayMs = long.MinValue;
                    _pendingAudioDelayMs = long.MinValue;
                    _pendingGeometryUpdate = false;
                }

                if (pauseState < 0 && seekMs < 0 && volume < 0 && rate <= 0f &&
                    subDelay == long.MinValue && audDelay == long.MinValue && !geometry)
                {
                    break;
                }

                await _nativeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_disposed || IsStopping || _mediaPlayer is null) break;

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
                        _snapshot = _snapshot with
                        {
                            IsPlaying = !shouldPause,
                            State = shouldPause ? VLCState.Paused : VLCState.Playing,
                            CapturedAtTimestamp = Stopwatch.GetTimestamp()
                        };
                        PlaybackChanged?.Invoke(this, EventArgs.Empty);
                    }

                    // 2. Seek (coalesced to latest target, stamped with monotonic generation)
                    if (seekMs >= 0)
                    {
                        var appliedGen = Volatile.Read(ref _seekGeneration);
                        if (_mediaPlayer.Length > 0 && _mediaPlayer.IsSeekable)
                        {
                            _pendingSeekPosition = null;
                            var target = Math.Clamp(seekMs, 0, _mediaPlayer.Length);
                            _mediaPlayer.Time = target;
                            _positionApplied = true;
                            Volatile.Write(ref _appliedSeekGeneration, appliedGen);
                            _snapshot = _snapshot with
                            {
                                TimeMs = target,
                                SeekGeneration = appliedGen,
                                CapturedAtTimestamp = Stopwatch.GetTimestamp()
                            };
                        }
                        else if (CurrentRequest?.Kind == PlaybackKind.Vod)
                        {
                            _pendingSeekPosition = seekMs;
                            Volatile.Write(ref _appliedSeekGeneration, appliedGen);
                        }
                    }

                    // 3. Continuous / secondary controls
                    if (rate > 0f)
                    {
                        _mediaPlayer.SetRate(rate);
                        _snapshot = _snapshot with { Rate = rate };
                    }
                    if (volume >= 0)
                    {
                        if (volume > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
                        _mediaPlayer.Volume = volume;
                    }
                    if (subDelay != long.MinValue) _mediaPlayer.SetSpuDelay(subDelay * 1000L);
                    if (audDelay != long.MinValue) _mediaPlayer.SetAudioDelay(audDelay * 1000L);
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
            }
        }
        finally
        {
            Interlocked.Exchange(ref _controlPumpScheduled, 0);
            // Re-check once after releasing flag so a concurrent enqueue is never lost.
            bool hasMore;
            lock (_controlSync)
            {
                hasMore = _pendingPauseState >= 0 || _pendingImmediateSeekMs >= 0 || _pendingVolume >= 0 ||
                    _pendingRate > 0f || _pendingSubtitleDelayMs != long.MinValue ||
                    _pendingAudioDelayMs != long.MinValue || _pendingGeometryUpdate;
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
            _pendingSeekPosition = null;
            _pendingTracks = null;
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
        if (_mediaPlayer is null || _positionApplied && !_pendingSeekPosition.HasValue) return;
        if (_mediaPlayer.Length <= 0 || !_mediaPlayer.IsSeekable) return;
        if (_pendingSeekPosition is { } seek)
        {
            _mediaPlayer.Time = Math.Clamp(seek, 0, _mediaPlayer.Length);
            _pendingSeekPosition = null;
            _positionApplied = true;
        }
        else if (!_positionApplied && _pendingStartPosition > 0)
        {
            _mediaPlayer.Time = Math.Min(_pendingStartPosition, Math.Max(0, _mediaPlayer.Length - 3000));
            _positionApplied = true;
        }
    }

    internal Task<PlaybackTrackSelection> CaptureTrackSelectionAsync(CancellationToken token) => RunNativeAsync(() =>
    {
        if (_mediaPlayer is null) return new PlaybackTrackSelection(null, null, false, 1);
        var currentId = _mediaPlayer.AudioTrack;
        var current = currentId >= 0 ? DescribeTrack(_mediaPlayer.AudioTrackDescription, currentId) : null;
        var audio = SelectAudioTrackForTransfer(currentId, current, _audioDisabledByUser, _lastStableAudioTrack);
        var subtitle = DescribeTrack(_mediaPlayer.SpuDescription, _mediaPlayer.Spu);
        return new PlaybackTrackSelection(audio, subtitle, _mediaPlayer.State == VLCState.Paused, _mediaPlayer.Rate);
    }, token);

    private void ApplyPendingTracksCore()
    {
        if (_mediaPlayer is null || _pendingTracks is not { } tracks || _mediaPlayer.State is not (VLCState.Playing or VLCState.Paused)) return;
        if (_trackAttempts == 0)
        {
            if (tracks.Rate > 0 && tracks.Rate != 1) _mediaPlayer.SetRate(tracks.Rate);
            if (tracks.Paused) _mediaPlayer.SetPause(true);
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
        return subtitle ? _mediaPlayer.SetSpu(id) : SelectAudioTrackCore(id);
    }, CancellationToken.None);

    private bool SelectAudioTrackCore(int id)
    {
        if (_mediaPlayer is null) return false;
        if (_mediaPlayer.AudioTrack != id)
        {
            var position = _mediaPlayer.Time;
            if (!_mediaPlayer.SetAudioTrack(id)) return false;
            if (id >= 0 && position >= 0 && CurrentRequest?.SeekOnAudioTrackChange == true && _mediaPlayer.IsSeekable) _mediaPlayer.Time = position;
        }
        _audioDisabledByUser = id < 0;
        if (id >= 0) _lastStableAudioTrack = DescribeTrack(_mediaPlayer.AudioTrackDescription, id);
        return true;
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
