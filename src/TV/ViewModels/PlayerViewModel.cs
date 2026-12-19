using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TV.Models;
using TV.Services.Cloud;
using TV.Services;
using TV.Services.AI;
using TV.Services.Casting;
using TV.Services.Playback;
using TV.Services.Persistence;
using TV.Services.Vod.Native;

namespace TV.ViewModels;

public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueue _dispatcher;
    private PlaybackRequest? _request;
    private DateTime _lastSaved = DateTime.MinValue;
    private bool _suppressSelection;
    private bool _isLive;
    private bool _isLocalFile;
    private bool _autoNext = true;
    private bool _autoSwitchLine = true;
    private bool _lineRecoveryAttempted;
    private bool _hasPlayedMedia;
    private bool _softwareDecodeFallbackTried;
    private bool _disposed;
    private long _realtimeEpoch;
    private long _captionLoadGeneration;
    private TaskCompletionSource? _pendingHost;
    private TaskCompletionSource _viewReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _loadCts = new();
    private CancellationTokenSource? _cloudSubtitleCts;
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _realtimeEpoch);
        if (_services.HasRealtimeSubtitle)
        {
            _services.RealtimeSubtitle.CaptionUpdated -= OnLiveCaptionUpdated;
            _services.RealtimeSubtitle.StatusChanged -= OnRealtimeStatusChanged;
            _services.RealtimeSubtitle.SessionStopped -= OnRealtimeSessionStopped;
        }
        if (_services.HasCloud) _services.Cloud.AuthenticationRequired -= OnCloudAuthenticationRequired;
        _services.Player.VideoSizeDetected -= OnVideoSizeDetected;
        _services.Database.EpisodeOrderChanged -= OrderChanged;
        try { _timer.Stop(); } catch { }
        try { _loadCts.Cancel(); } catch (ObjectDisposedException) { }
        try { Interlocked.Exchange(ref _qualityCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
        try { Interlocked.Exchange(ref _cloudSubtitleCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
        Interlocked.Increment(ref _aiSubtitleGeneration);
        try { Interlocked.Exchange(ref _aiSubtitleCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
        try { Interlocked.Exchange(ref _castingOperation, null)?.Cancel(); } catch (ObjectDisposedException) { }
        // In-flight load/quality owners still release this managed semaphore after
        // cancellation. It has no WaitHandle; allow collection once those owners finish.
    }
    private long _loadGeneration;
    private int _tickRunning;
    private long _clockEpoch;
    private bool _hlsCleanupShown;
    private long _lastConfirmedPositionMs;
    private long _lastConfirmedDurationMs;
    private int _pendingLineIndex = -1;
    private int _pendingEpisodeIndex = -1;
    private int _recoveryRunning;
    private readonly AudioClockRecovery _audioClock = new();
    private readonly PlaybackRecoveryPolicy _recovery = new();
    private bool _endHandled;
    private bool _adaptiveQuality = true;
    private bool _automaticQualityIntent = true;
    private int _adaptiveDowngradeSteps;
    private AdaptivePlaybackController _adaptiveController = new();
    private long _lastAdaptiveEvaluationMs;
    private long? _activeMaxBandwidthBps;
    private string _adaptiveTelemetrySummary = string.Empty;
    private SmartPlaybackPlan _activeSmartPlan;
    private readonly PlaybackSeekCoordinator _seek = new();
    private readonly PlaybackHistoryWriter _historyWriter;
    private bool _refreshedSource;
    private bool _customRenderingFailed;
    private bool _customRenderingActive;
    private bool _pendingClarityRevealAnimation;
    private bool _nativeAdvancedColorFailed;
    private bool? _displayHdrCached;

    internal bool ConsumeClarityRevealAnimation()
    {
        var pending = _pendingClarityRevealAnimation;
        _pendingClarityRevealAnimation = false;
        return pending;
    }
    private readonly HashSet<string> _colorPromptHistory = [];
    private bool _introSkipped;
    private bool _outroSkipped;
    private string _timingKey = string.Empty;
    private PlaybackRequest? _resolvedMedia;
    private Uri? _selectedCloudSubtitleAddress;
    private CancellationTokenSource? _aiSubtitleCts;
    private long _aiSubtitleGeneration;
    private string? _activeExternalSubtitlePath;
    private string? _lastGeneratedAiSubtitlePath;
    private long _lastAppliedDynamicSpuDelay = long.MinValue;

    public PlayerViewModel(AppServices services, DispatcherQueue dispatcher)
    {
        _services = services;
        _dispatcher = dispatcher;
        _historyWriter = new(services.Database);
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(150);
        _timer.IsRepeating = true;
        _timer.Tick += OnTick;
        if (!services.PlayerOnly) _services.Cloud.AuthenticationRequired += OnCloudAuthenticationRequired;
        _services.Player.VideoSizeDetected += OnVideoSizeDetected;
        _services.Database.EpisodeOrderChanged += OrderChanged;
    }

    private void OnVideoSizeDetected(object? sender, (int Width, int Height) size) =>
        CustomVisibleSizeChanged?.Invoke(size.Width, size.Height);

    public ObservableCollection<PlaybackLine> Lines { get; } = [];
    public EpisodeCollection Episodes { get; } = [];
    [ObservableProperty] private string _title = "尚未播放";
    [ObservableProperty] private string _subtitle = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanOpenOfficialTrack))] private string? _officialTrackAddress;
    public bool CanOpenOfficialTrack => OfficialTrackAddress is not null;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private string _bufferingText = string.Empty;
    [ObservableProperty] private string _playPauseGlyph = "\uE768";
    [ObservableProperty] private double _positionMs;
    [ObservableProperty] private double _durationMs;
    [ObservableProperty] private bool _canSeekTimeline;
    [ObservableProperty] private string _positionText = "00:00";
    [ObservableProperty] private string _durationText = "00:00";
    [ObservableProperty] private int _volume = 85;
    private int _lastAudibleVolume = 85;
    private bool _volumeLoaded;
    public bool IsMuted => Volume == 0;
    public string MuteAction => IsMuted ? "恢复音量" : "静音";
    public string MuteShortcut => $"{MuteAction} (M)";

    internal void SetMuted(bool muted)
    {
        if (muted != IsMuted) Volume = muted ? 0 : _lastAudibleVolume;
    }
    [ObservableProperty] private bool _audioOutputUnavailable;
    [ObservableProperty] private double _rate = 1;
    [ObservableProperty] private string _rateText = "1.0x";
    [ObservableProperty] private PlaybackLine? _selectedLine;
    [ObservableProperty] private Episode? _selectedEpisode;
    [ObservableProperty] private bool _hasPlaylist;
    [ObservableProperty] private bool _canNext;
    [ObservableProperty] private bool _canPrevious;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRequiredLogin))] private CloudProviderKind? _requiredLoginProvider;
    public bool HasRequiredLogin => RequiredLoginProvider.HasValue;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(QualityButtonText))] private QualityOption _selectedQuality = new("自动", 0);
    public string QualityButtonText => SelectedQuality.RequestsOriginal ? "原画" : SelectedQuality.ProviderId switch
    {
        100 => "修复", 120 => "4K", 125 => "HDR", 126 => "杜比", 127 => "8K",
        _ => SelectedQuality.Height > 0 ? $"{SelectedQuality.Height}p" : SelectedQuality.Name
    };
    private static readonly IReadOnlyList<QualityOption> DefaultQualityOptions = [new("自动", 0), new("原画", -1), new("1080p", 1080), new("720p", 720), new("420p", 420)];
    public IReadOnlyList<QualityOption> QualityOptions =>
        _resolvedMedia?.AvailableQualities is { } options ? [DefaultQualityOptions[0], .. options] :
        _resolvedMedia is { UsesProviderVideoHeights: true, AvailableVideoHeights: { Count: > 0 } heights }
            ? DefaultQualityOptions.Take(2).Concat(heights.OrderDescending().Select(height => new QualityOption($"{height}p", height))).ToArray()
            : _request?.Kind == PlaybackKind.Live ? [DefaultQualityOptions[0]] : [DefaultQualityOptions[0], DefaultQualityOptions[1]];
    internal bool IsPersonalBilibili => _request?.SiteKey == BilibiliVodProvider.LibraryKey;
    internal bool IsBilibiliPlayback => !_services.PlayerOnly && _request is { Kind: PlaybackKind.Vod } request &&
        _services.Config.FindSite(request.SiteKey) is { } site && BilibiliVodProvider.Supports(site);
    [ObservableProperty] private string _qualityMessage = string.Empty;
    private CancellationTokenSource? _qualityCts;
    private bool _settingQuality;

    public event EventHandler? FullScreenRequested;
    public event EventHandler? CompactOverlayRequested;
    public event EventHandler<Uri?>? DanmakuChanged;
    public event EventHandler? DanmakuCleared;
    public event EventHandler<PlayerSnapshot>? SnapshotUpdated;
    public event EventHandler<long>? SeekPerformed;
    public event EventHandler<bool>? PlaybackStateChanged;
    public TV.Services.Playback.PlayerService Service => _services.Player;
    [ObservableProperty] private bool _loopCurrentEpisode;
    [ObservableProperty] private int _aspectModeIndex;
    [ObservableProperty] private long _subtitleDelayMs;
    [ObservableProperty] private double _subtitleSpeed = 1.0;
    [ObservableProperty] private long _audioDelayMs;
    [ObservableProperty] private string _mediaInfoText = "尚未打开媒体";
    [ObservableProperty] private bool _showMediaInfo;
    [ObservableProperty] private bool _isAiSubtitleBusy;
    [ObservableProperty] private string _aiSubtitleStatus = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLiveCaption))] private bool _isRealtimeSubtitleActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLiveCaption))] private string _liveCaptionOriginal = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLiveCaption))] private string _liveCaptionTranslated = string.Empty;
    public bool HasLiveCaption => IsRealtimeSubtitleActive &&
        (!string.IsNullOrWhiteSpace(LiveCaptionOriginal) || !string.IsNullOrWhiteSpace(LiveCaptionTranslated));
    internal string? ActiveExternalSubtitlePath => _activeExternalSubtitlePath;
    internal string? LastGeneratedAiSubtitlePath => _lastGeneratedAiSubtitlePath;
    internal string? CurrentLocalFilePath => _resolvedMedia is { Url: { Length: > 0 } u } && Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : null;
    public static readonly string[] AspectModeNames = ["默认比例", "16:9", "4:3", "21:9", "填充裁剪"];
    public string AspectModeName => AspectModeNames[Math.Clamp(AspectModeIndex, 0, AspectModeNames.Length - 1)];
    internal IReadOnlyList<CloudSubtitleTrack> CloudSubtitleTracks => _resolvedMedia?.CloudSubtitles ?? [];
    internal CloudSubtitleTrack? SelectedCloudSubtitle { get; private set; }
    public IReadOnlyList<PlaybackTrack> AudioTracks => Service.LastSnapshot.AudioTracks;
    public IReadOnlyList<PlaybackTrack> SubtitleTracks => Service.LastSnapshot.SubtitleTracks;
    public event EventHandler<IReadOnlyList<VodItem>>? SourceRecoveryOffered;
    [ObservableProperty] private EpisodeTiming _timing = new();
    [ObservableProperty] private bool _canSkipRepeat;
    [ObservableProperty] private bool _skipEnabled = true;
    [ObservableProperty] private string _timingMessage = string.Empty;
    public bool HasTiming => Timing.IntroEndMs > 0 || Timing.OutroStartMs > 0 || Timing.TailMs>0 || Timing.OutroStartPercent>0;
    partial void OnTimingChanged(EpisodeTiming value) => OnPropertyChanged(nameof(HasTiming));

    /// <summary>是否已请求媒体：供播放器页中央空态使用。</summary>
    public bool HasMedia => _request is not null;
    /// <summary>中央提示/错误态是否可见：缓冲中不叠加提示面板。</summary>
    public bool ShowStatusPanel => !IsBuffering && !string.IsNullOrWhiteSpace(StatusMessage);

    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(ShowStatusPanel));
    partial void OnIsBufferingChanged(bool value) => OnPropertyChanged(nameof(ShowStatusPanel));
    partial void OnIsPlayingChanged(bool value) => _services.KeepAwake.SetActive("player", value);

    public bool PreventSleepWhilePlaying
    {
        get => _services.KeepAwake.Enabled;
        set
        {
            if (_services.KeepAwake.Enabled == value) return;
            _services.KeepAwake.Enabled = value;
            OnPropertyChanged();
            _ = _services.Database.SetSettingAsync(PlaybackKeepAwakeService.SettingKey, value ? "true" : "false");
        }
    }

    /// <summary>播放器页面把 VideoView 挂好后调用，避免“先播后挂”导致黑屏无声。</summary>
    public void NotifyVideoReady() => _viewReady.TrySetResult();
    internal event EventHandler? VideoOutputRequested;
    internal void NotifyOutputHostReady() => Interlocked.Exchange(ref _pendingHost, null)?.TrySetResult();
    internal Action? DetachNativeVideoOutput { get; set; }
    internal Func<PlaybackRequest, bool>? CustomVideoOutputRequested { get; set; }
    internal Action? NativeVideoOutputRequested { get; set; }
    internal Action? CustomVideoOutputDetached { get; set; }
    internal Func<(double FrameCostMs, double FrameBudgetMs)>? CustomVideoMetrics { get; set; }
    internal Action<double>? CustomEnhancementScaleChanged { get; set; }
    internal Action<int>? CustomAspectModeChanged { get; set; }
    internal Action<int, int>? CustomVisibleSizeChanged { get; set; }
    internal Action<bool>? CustomClarityChanged { get; set; }
    internal Action<double>? CustomClarityBoostChanged { get; set; }
    internal Action? CustomSeamlessTransitionRequested { get; set; }
    internal Action? CustomSeamlessTransitionEnded { get; set; }
    internal Func<string?>? CustomTelemetryProvider { get; set; }
    internal Func<Task<bool>>? ColorRestorationPromptRequested { get; set; }
    internal TV.Controls.EnhancedVideoRenderer? ActiveVideoRenderer => _customRenderingActive ? RetainedEnhancedVideo : null;
    internal TV.Controls.EnhancedVideoRenderer? RetainedEnhancedVideo { get; set; }
    internal event EventHandler<string>? QualityChangeCompleted;
    internal event EventHandler<string>? HlsCleanupNoticeRaised;
    internal event EventHandler<(AdaptiveNoticeKind Kind, string Message)>? AdaptiveNoticeRaised;
    internal event EventHandler? SeekPreviewResetRequested;
    internal string AdaptiveTelemetrySummary => _adaptiveTelemetrySummary;
    internal bool NeedsVideoOutput { get; private set; }
    internal event EventHandler<PlaybackRequest?>? MusicPresentationRequested;
    [ObservableProperty] private bool _isMusicMode;
    internal PlaybackRequest? MusicRequest { get; private set; }
    internal PlaybackRequest? CurrentMusicMedia => _resolvedMedia is { IsMusic: true } media ? media : null;
    internal IReadOnlyList<QualityOption> AudioQualityOptions =>
        CurrentMusicMedia?.AvailableQualities?.Where(option => option.IsAvailable && option.Height <= 0).ToArray() ?? [];
    internal Task SelectAudioQualityAsync(QualityOption quality) => ApplyQualityAsync(quality, refresh: false);

    internal bool IsSeekThumbnailEligible() =>
        _request is { Kind: PlaybackKind.Vod, IsIncomingCast: false } && _resolvedMedia is { IsMusic: false, IsDiscImage: false, Magnet: null } &&
        !IsLivePlayback && !IsCasting && _services.Player.LastSnapshot.CanControlTimeline;

    internal bool IsSeekThumbnailDecodeDeferred() =>
        !IsSeekThumbnailEligible() || _resolvedMedia is not { } media || !_services.Thumbnails.IsLiveDecodeAllowed(media, userInitiated: true);

    internal int GetSeekThumbnailDwellMs()
    {
        if (_isLocalFile) return 0;
        return _resolvedMedia is { } media && _services.Thumbnails.IsHeavySingleRendition(media) ? 120 : 85;
    }

    internal void TryHarvestPassiveThumbnail(long positionMs, long durationMs, Func<byte[], int, int, bool> copyBgra)
    {
        if (!IsSeekThumbnailEligible() || _resolvedMedia is not { } media) return;
        _services.Thumbnails.TryIngestPassiveFrame(media, positionMs, durationMs, copyBgra);
    }

    internal SeekThumbnail? TryPeekSeekThumbnail(long positionMs, long durationMs)
    {
        if (!IsSeekThumbnailEligible() || _resolvedMedia is not { } media) return null;
        return _services.Thumbnails.TryPeekCached(media, positionMs, durationMs, out var frame) ? frame : null;
    }

    internal void CancelSeekThumbnailPrefetch() => _services.Thumbnails.CancelPrefetch();

    internal Task<SeekThumbnail?> GetSeekThumbnailAsync(long positionMs, long durationMs, CancellationToken token)
    {
        if (!IsSeekThumbnailEligible() || _resolvedMedia is not { } media) return Task.FromResult<SeekThumbnail?>(null);
        return _services.Thumbnails.CaptureAsync(media, positionMs, durationMs, token);
    }

    private long _nextThumbnailPreparationMs;

    private async Task PrepareSeekThumbnailsAsync(PlaybackRequest media, long position, long duration, CancellationToken token)
    {
        try { await _services.Thumbnails.PrepareAsync(media, position, duration, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log("缩略图预热失败: " + ex.GetType().Name); }
    }

    internal PlaybackRequest? GetResumeRequest()
    {
        var resume = _request?.Copy();
        if (resume is not null)
        {
            resume.StartPositionMs = ResumeCurrentPositionMs();
            resume.PreserveRequestedPosition = true;
        }
        return resume;
    }


    private void ResetVideoReady()
    {
        NeedsVideoOutput = false;
        if (_viewReady.Task.IsCompleted) _viewReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task LoadAsync(PlaybackRequest request) => LoadWithIntentAsync(request, startPaused: false);

    internal Task LoadReceivedAsync(PlaybackRequest request, Func<CastLaunch?> readLaunch) =>
        LoadWithIntentAsync(request, startPaused: false, readLaunch);

    private async Task LoadWithIntentAsync(PlaybackRequest request, bool startPaused, Func<CastLaunch?>? readLaunch = null)
    {
        if (_disposed) return;
        var (generation, cancellation) = BeginLoadOperation();
        if (!request.ForceSoftwareDecoding) _softwareDecodeFallbackTried = false;
        await _loadGate.WaitAsync();
        try
        {
            if (_disposed || generation != _loadGeneration) return;
            await LoadCoreAsync(request, generation, startPaused, readLaunch, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { _loadGate.Release(); }
    }

    private (long Generation, CancellationTokenSource Cancellation) BeginLoadOperation()
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCts, cancellation);
        // Cancel without eagerly calling Dispose(): concurrent tick/recovery/quality observers
        // may still hold a reference to previous.Token and would otherwise throw ObjectDisposedException.
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        try { Interlocked.Exchange(ref _qualityCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
        _settingQuality = false;
        return (generation, cancellation);
    }

    private bool IsCurrentLoad(long generation, CancellationToken token) =>
        generation == _loadGeneration && !token.IsCancellationRequested;

    private async Task LoadCoreAsync(PlaybackRequest request, long generation, bool startPaused, Func<CastLaunch?>? readLaunch, CancellationToken token)
    {
        ResetCloudSubtitles();
        CancelAiSubtitle();
        await StopRealtimeSubtitleAsync();
        ClearCaption();
        _lastGeneratedAiSubtitlePath = null;
        SubtitleSpeed = 1.0;
        RequiredLoginProvider = null;
        OfficialTrackAddress = null;
        QualityMessage = string.Empty;
        _hlsCleanupShown = false;
        StopTimerAndSave();
        DanmakuCleared?.Invoke(this, EventArgs.Empty);
        try
        {
            if (request.IsIncomingCast && _outgoingCast != null)
            {
                await StopCastingAsync(resume: false);
                if (!IsCurrentLoad(generation, token)) return;
            }
            if (_request is not null)
            {
                var previous = _resolvedMedia;
                await _services.StopPlayerAsync();
                CustomVideoOutputDetached?.Invoke();
                ReleaseMedia(previous);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) StatusMessage = "无法停止上一条视频：" + ex.Message;
            return;
        }
        if (token.IsCancellationRequested) return;
        request = request.Copy();
        _request = request;
        _recovery.Reset(PlaybackSeekCoordinator.NowMs());
        _audioClock.Reset();
        _endHandled = false;
        OnPropertyChanged(nameof(CanCastToDevice));
        IsMusicMode = request.IsMusic || AudioMedia.IsAudio(request.Url);
        MusicRequest = null;
        if (IsMusicMode) MusicPresentationRequested?.Invoke(this, null);
        OnPropertyChanged(nameof(HasMedia));
        _resolvedMedia = null;
        _isLive = request.Kind == PlaybackKind.Live;
        AudioOutputUnavailable = false;
        _isLocalFile = false;
        _liveWindowStart = null;
        _usingArchiveClock = false;
        OnPropertyChanged(nameof(IsLivePlayback));
        OnPropertyChanged(nameof(CanReturnToLive));
        _hasPlayedMedia = false;
        _softwareDecodeFallbackTried = false;
        _displayHdrCached = null;
        _lineRecoveryAttempted = false;
        _refreshedSource = false;
        _seek.Reset(PlaybackSeekCoordinator.NowMs(), currentSeekGeneration: _services.Player.LastSnapshot.SeekGeneration);
        SeekPreviewResetRequested?.Invoke(this, EventArgs.Empty);
        _lastConfirmedPositionMs = _lastConfirmedDurationMs = 0;
        _introSkipped = _outroSkipped = false;
        CanSkipRepeat = false;
        _timingKey = string.Empty;
        Timing = new();
        TimingMessage = string.Empty;
        _settingQuality = true;
        SelectedQuality = QualityOptions[0];
        _settingQuality = false;
        PositionMs = 0;
        DurationMs = 0;
        CanSeekTimeline = false;
        DurationText = string.Empty;
        UpdatePositionText(0);
        PlaybackRequest? pendingMedia = null;
        try
        {
            if (request.LinkedSiteDigest != null)
            {
                StatusMessage = "正在读取联动记录的分集…";
                await TV.Services.Link.LinkSync.ResolveResumeAsync(_services, request, token);
                if (!IsCurrentLoad(generation, token)) return;
            }
            var settings = _services.Database;
#if WINUI_PLAYBACK_QA
            Diagnostics.Log("QA open before settings");
#endif
            _services.KeepAwake.Enabled = !string.Equals(await settings.GetSettingAsync(PlaybackKeepAwakeService.SettingKey, token), "false", StringComparison.OrdinalIgnoreCase);
            OnPropertyChanged(nameof(PreventSleepWhilePlaying));
            _autoNext = !string.Equals(await settings.GetSettingAsync("playback.autoNext", token), "false", StringComparison.OrdinalIgnoreCase);
            _autoSwitchLine = !string.Equals(await settings.GetSettingAsync("playback.autoSwitchLine", token), "false", StringComparison.OrdinalIgnoreCase);
            var defaultQuality = request.Kind == PlaybackKind.Vod
                ? DefaultQualityOptions[Math.Clamp(await ReadIntAsync("playback.defaultQuality", 0, 0, 4), 0, DefaultQualityOptions.Count - 1)]
                : DefaultQualityOptions[0];
            if (IsBilibiliPlayback && !request.IsIncomingCast)
                defaultQuality=BilibiliPlayback.PreferredVideo(settings,defaultQuality);
            _settingQuality = true;
            SelectedQuality = defaultQuality;
            _settingQuality = false;
            _automaticQualityIntent = !defaultQuality.IsSpecific && !defaultQuality.RequestsOriginal;
            _adaptiveController = new();
            _services.Thumbnails.LimitBackgroundDecoding = false;
            if (_services.HasCloud) _services.Cloud.ResetPlaybackTelemetry();
            _adaptiveDowngradeSteps = 0;
            _lastAdaptiveEvaluationMs = 0;
            _activeMaxBandwidthBps = null;
            _adaptiveTelemetrySummary = string.Empty;
            SkipEnabled = !string.Equals(await settings.GetSettingAsync("playback.skipEnabled", token), "false", StringComparison.OrdinalIgnoreCase);
            if (request.Kind == PlaybackKind.Vod) await LoadTimingAsync(token);
            Rate = request.Kind == PlaybackKind.Vod && !request.IsIncomingCast ? PreferredRate() : 1;
            var announceResume = await ReadStartingPositionAsync(request, token);
            if (!IsCurrentLoad(generation, token)) return;
            SetInitialPosition(request.StartPositionMs);
            _services.Player.HardwareDecoding = !request.ForceSoftwareDecoding &&
                !string.Equals(await settings.GetSettingAsync(PlaybackFeatures.HardwareKey, token), "false", StringComparison.OrdinalIgnoreCase);
            _services.Player.NetworkCachingMs = await ReadIntAsync("playback.networkCache", PlayerService.DefaultNetworkCachingMs, 800, 12000);
            _services.Player.LiveCachingMs = await ReadIntAsync("playback.liveCache", 1500, 500, 8000);
            _services.Player.AudioOutputMode = await ReadIntAsync("playback.audioOutput", 0, 0, 1);
            _adaptiveQuality = await PlaybackFeatures.IsEnabledAsync(settings, PlaybackFeatures.AdaptiveQualityKey, token);
            if (!_volumeLoaded)
            {
                var (savedVolume, previousLevel) = await settings.GetSettingPairAsync(
                    "playback.volume", "playback.lastAudibleVolume", token);
                if (!IsCurrentLoad(generation, token)) return;
                var level = int.TryParse(savedVolume, out var selected) ? Math.Clamp(selected, 0, 100) : 85;
                // A legacy muted profile has no previous level. Never turn it up on load.
                _lastAudibleVolume = level > 0 ? level :
                    int.TryParse(previousLevel, out var prior) && prior is > 0 and <= 100 ? prior : 15;
                Volume = level;
                _volumeLoaded = true;
            }

            Title = request.Title;
            Subtitle = request.Subtitle;
            StatusMessage = "正在解析播放地址…";
            HasPlaylist = request.Kind == PlaybackKind.Vod && request.Lines.Count > 0;
            _suppressSelection = true;
            try
            {
            Lines.Clear();
            foreach (var line in request.Lines) Lines.Add(line);
            SelectedLine = request.Lines.ElementAtOrDefault(request.LineIndex) ?? request.Lines.FirstOrDefault();
            Episodes.Replace(SelectedLine?.Episodes ?? []);
            SelectedEpisode = SelectedLine?.Episodes.ElementAtOrDefault(request.EpisodeIndex) ?? SelectedLine?.Episodes.FirstOrDefault();
            if (_pendingLineIndex == request.LineIndex && _pendingEpisodeIndex == request.EpisodeIndex)
                _pendingLineIndex = _pendingEpisodeIndex = -1;
            }
            finally { _suppressSelection = false; }
            UpdateNavigationState();
            PlaybackRequest media;
#if WINUI_PLAYBACK_QA
            Diagnostics.Log("QA open before resolve");
#endif
            try { media = await _services.Playback.ResolveAsync(request, SelectedQuality, GetHdrOutputAsync, token); }
            catch (NotSupportedException) when (SelectedQuality.IsSpecific)
            {
                QualityMessage = $"默认 {SelectedQuality.Name} 不可用，已使用自动画质";
                _settingQuality = true;
                SelectedQuality = QualityOptions[0];
                _settingQuality = false;
                media = await _services.Playback.ResolveAsync(request, SelectedQuality, GetHdrOutputAsync, token);
            }
            pendingMedia = media;
            if (!IsCurrentLoad(generation, token)) return;
            // A splice after the saved position still changes the duration and outro.
            if (media.KnownDurationMs != request.KnownDurationMs && media.HlsVodTimelineProvider != null &&
                !request.PreserveRequestedPosition)
            {
                request.KnownDurationMs = media.KnownDurationMs;
                if (request.StartPositionMs != media.StartPositionMs)
                {
                    request.StartPositionMs = media.StartPositionMs;
                    SetInitialPosition(request.StartPositionMs);
                }
            }
            if (announceResume && request.StartPositionMs > 0 && string.IsNullOrWhiteSpace(media.Notice))
                media.Notice = request.Notice = $"已续播上次进度 {Format(request.StartPositionMs)}";
            _introSkipped = Timing.SkipIntroEnabled && Timing.IntroEndMs > 0 && request.StartPositionMs >= Math.Max(0, Timing.IntroEndMs - 750);
            var initialOutroMs = Timing.ResolveOutroStartMs(request.KnownDurationMs);
            _outroSkipped = Timing.SkipOutroEnabled && initialOutroMs > 0 && request.StartPositionMs >= initialOutroMs;

            if (await OfferColorRestorationAsync(media, token)) return;
            if (!await PrepareMagnetAsync(media, token)) return;
            IsMusicMode = media.IsMusic;
            _isLocalFile = Uri.TryCreate(media.Url, UriKind.Absolute, out var mediaUri) && mediaUri.IsFile;
            SubtitleDelayMs = 0;
            AudioDelayMs = 0;
            MediaInfoText = "正在获取媒体参数…";
            StatusMessage = "正在打开媒体…";
#if WINUI_PLAYBACK_QA
            Diagnostics.Log("QA open resolved");
#endif
            if (!await FollowCastAsync(media, token))
            {
                // DirectSound needs a freshly activated shared device after the video host is ready.
                if (_services.Player.AudioOutputMode == 0) _ = _services.Player.PrepareAudioOutputAsync(media);
#if WINUI_PLAYBACK_QA
                Diagnostics.Log("QA open plan");
#endif
                var plan = EvaluateSmartPlan(media, default);
                using var priming = media is { Kind: PlaybackKind.Vod, IsMusic: false, IsIncomingCast: false,
                    UsesNativeAdaptiveBitrate: false, StartPositionMs: 0, AudioTracks.Count: > 0 } &&
                    !startPaused && (!_services.Player.IsVideoOutputReady || media.CurrentStreamBandwidthBps >= 20_000_000) &&
                    _services.HasCloud &&
                    IsLoopbackProxyUrl(media.Url) && PlaybackFeatures.IsEnabled(_services.Database, PlaybackFeatures.SmartPrefetchKey)
                    ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
                priming?.CancelAfter(TimeSpan.FromMilliseconds(900));
                var head = priming == null ? Task.CompletedTask :
                    _services.Cloud.PrimeSplitStartAsync(media.Url, media.AudioTracks[0], priming.Token,media.CurrentStreamBandwidthBps);
                try
                {
                    // A local file can resolve before the page loads. Wait for the host,
                    // not for a native surface that the chosen renderer will discard.
                    if (!media.IsMusic && plan.SkipNativeVideoViewPreInit && !_customRenderingFailed && VideoOutputRequested == null)
                    {
                        var host = _pendingHost ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                        await host.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
                    }
                    if (!media.IsMusic && !_customRenderingActive &&
                        !(plan.SkipNativeVideoViewPreInit && !_customRenderingFailed && CustomVideoOutputRequested is not null))
                        await EnsureVideoOutputAsync(token);
#if WINUI_PLAYBACK_QA
                    Diagnostics.Log("QA open before configure");
#endif
                    await ConfigureVideoProcessingAsync(media, token);
                    if (!media.IsMusic && !_customRenderingActive && !_services.Player.IsVideoOutputReady)
                        await EnsureVideoOutputAsync(token);
                }
                finally
                {
                    if (priming != null)
                    {
                        if (!head.IsCompleted) await priming.CancelAsync();
                        try { await head; }
                        catch (OperationCanceledException) when (priming.IsCancellationRequested) { }
                    }
                }
                token.ThrowIfCancellationRequested();
                // Read the latest accepted device settings after preparing the output,
                // before LibVLC can start at the previous volume or play a paused item.
                if (request.IsIncomingCast && readLaunch != null)
                {
                    if (!IsCurrentLoad(generation, token) || readLaunch() is not { } launch) return;
                    if (launch.Volume is { } volume) Volume = Math.Clamp(volume, 0, 100);
                    if (launch.Muted is { } muted) SetMuted(muted);
                    if (launch.Position is { } cue)
                    {
                        media.StartPositionMs = request.StartPositionMs = Math.Max(0, (long)cue.TotalMilliseconds);
                        SetInitialPosition(request.StartPositionMs);
                    }
                    startPaused = launch.Paused;
                }
                PlaybackTrackSelection? initialTracks = startPaused || Math.Abs(Rate - 1.0) > 0.001 && Rate > 0
                    ? new PlaybackTrackSelection(null, null, Paused: startPaused, Rate: Rate > 0 ? (float)Rate : 1)
                    : null;
#if WINUI_PLAYBACK_QA
                Diagnostics.Log("QA open before play");
#endif
                media.ManualSidecars = !media.IsMusic && !request.IsIncomingCast &&
                    _services.Database.TryGetCachedSetting("subtitleAuto") == "false";
                media.CaptionOverlay = false;
                await _services.Player.PlayAsync(media, initialTracks, token);
                if (startPaused || request.StartPositionMs > 0)
                    _seek.Reset(PlaybackSeekCoordinator.NowMs(), request.StartPositionMs, paused: startPaused,
                        lockWindowMs: _isLocalFile ? 2600 : 9500, currentSeekGeneration: _services.Player.LastSnapshot.SeekGeneration);
            }
            if (!IsCurrentLoad(generation, token)) return;
            _resolvedMedia = media;
            if (SelectedQuality.PreferredBiliId is { } preferred)
            {
                _automaticQualityIntent = media.ResolvedQuality?.ProviderId != preferred;
                if (_automaticQualityIntent) QualityMessage = "当前片源未提供首选画质，已使用自动画质。";
            }
            if (!IsCasting && !media.ManualSidecars && !media.IsMusic && !media.IsIncomingCast &&
                media.Subtitles.FirstOrDefault(u => u.IsFile && !u.IsUnc) is { } sidecarSub)
                _ = AutoLoadCaptionAsync(sidecarSub,media,generation,token);
            SelectedQuality = DisplayQuality(media, SelectedQuality);
            if (!string.IsNullOrWhiteSpace(media.Notice)) QualityMessage = media.Notice;
            if (!media.IsMusic && !request.IsIncomingCast) DanmakuChanged?.Invoke(this, media.Danmaku);
            _timer.Start();
            if (media.IsMusic)
            {
                MusicRequest = media;
                MusicPresentationRequested?.Invoke(this, media);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (CloudAuthenticationException ex) when (IsCurrentLoad(generation, token))
        {
            RequiredLoginProvider = ex.Provider;
            StatusMessage = $"{CloudAccountInfo.DisplayName(ex.Provider)}需要登录后才能播放。登录成功将继续当前影片。";
            Diagnostics.Log($"Cloud authentication required: {ex.Provider}");
        }
        catch (UcPlaybackRestrictionException ex) when (IsCurrentLoad(generation, token))
        {
            StatusMessage = ex.Message;
        }
        catch (KugouMediaUnavailableException ex) when (IsCurrentLoad(generation, token))
        {
            StatusMessage = ex.Message;
            OfficialTrackAddress = ex.SourceAddress;
        }
        catch (Exception ex) when (IsCurrentLoad(generation, token) && IsPreconditionFailure(ex))
        {
            if (!_autoSwitchLine || !TryNextLine())
                StatusMessage = "上游拒绝了当前播放线路（412）。请检查站点登录状态或切换线路。";
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Diagnostics.Log("Play failed: " + ex);
            var isLocalRequest = _isLocalFile ||
                string.Equals(request.SiteKey, "local", StringComparison.OrdinalIgnoreCase) ||
                (Uri.TryCreate(request.Url, UriKind.Absolute, out var failedUri) && failedUri.IsFile);
            if (!isLocalRequest && ex is not NotSupportedException && request.Item is not null)
            {
                StatusMessage = "当前来源打开失败，正在尝试恢复…";
                _ = RecoverPlaybackAsync(PlaybackRecoveryReason.OpenFailure);
            }
            else StatusMessage = "播放失败：" + ex.Message;
        }
        finally
        {
            if (!ReferenceEquals(_resolvedMedia, pendingMedia)) ReleaseMedia(pendingMedia, _resolvedMedia);
        }
    }

    private static bool IsPreconditionFailure(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.PreconditionFailed }) return true;
        return false;
    }

    private void SetInitialPosition(long positionMs)
    {
        _lastConfirmedPositionMs = Math.Max(0, positionMs);
        _seek.Reset(PlaybackSeekCoordinator.NowMs(), _lastConfirmedPositionMs, currentSeekGeneration: _services.Player.LastSnapshot.SeekGeneration);
        PositionMs = _lastConfirmedPositionMs;
        UpdatePositionText(_lastConfirmedPositionMs);
    }

    private async Task<bool> ReadStartingPositionAsync(PlaybackRequest request, CancellationToken token)
    {
        if (request.IsIncomingCast || request.PreserveRequestedPosition || request.Kind != PlaybackKind.Vod) return false;
        var database = _services.Database;
        if (string.Equals(await database.GetSettingAsync("playback.resume", token), "false", StringComparison.OrdinalIgnoreCase))
        {
            request.StartPositionMs = 0;
            return false;
        }
        try
        {
            await _historyWriter.FlushAsync(token);
            var saved = await database.GetEpisodeProgressAsync(request, token);
            if (saved is not null)
            {
                request.KnownDurationMs = saved.DurationMs;
                if (EpisodeTiming.ShouldResetCompletedEpisodeStart(saved.PositionMs, saved.DurationMs, Timing, SkipEnabled))
                {
                    // Manual episode switch into an already-finished or outro-skipped episode restarts cleanly at 0
                    // so intro skip and normal playback trigger instead of landing 1s before EOF.
                    request.StartPositionMs = 0;
                    return false;
                }
                request.StartPositionMs = HistoryEntry.ResumePosition(saved.PositionMs, saved.DurationMs);
            }
            else if (request.SiteKey == "local" && request.StartPositionMs == 0 && !request.IsMusic &&
                await database.GetHistoryEntryAsync(DatabaseService.GetRequestId(request), token) is { PositionMs: > 5000 } local &&
                (local.DurationMs <= 0 || local.PositionMs < local.DurationMs - 15_000))
            {
                request.StartPositionMs = local.PositionMs;
                request.KnownDurationMs = local.DurationMs;
            }
            else
                return false;
            return request.StartPositionMs > 0 && string.IsNullOrWhiteSpace(request.Notice);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"读取分集续播进度失败: {ex.GetType().Name}");
            return false;
        }
    }

    private async Task<bool> PrepareMagnetAsync(PlaybackRequest media, CancellationToken token)
    {
        if (!MagnetPlayback.IsMagnet(media.Url)) return true;
        if (!media.MagnetApproved && !await App.PlaybackWindow.ConfirmMagnetPlaybackAsync(token))
        {
            if (!token.IsCancellationRequested) StatusMessage = "已取消连接磁力节点。";
            return false;
        }
        token.ThrowIfCancellationRequested();
        StatusMessage = "正在连接磁力节点并读取首段数据…";
        media.Magnet = await MagnetPlayback.OpenAsync(media.Url, token);
        media.IsMusic = AudioMedia.IsAudio(media.Magnet.FileName);
        return true;
    }

    public async Task ResumeAfterCloudLoginAsync()
    {
        if (_request is null) return;
        var request = _request.Copy();
        request.StartPositionMs = ResumeCurrentPositionMs();
        request.PreserveRequestedPosition = true;
        RequiredLoginProvider = null;
        await LoadAsync(request);
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (_request is null) return;
        if (TryReplayCompletedMedia()) return;
        var desiredPlaying = _seek.TogglePause(IsPlaying, PlaybackSeekCoordinator.NowMs());

        // Optimistic 0ms UI + Danmaku sync before LibVLC native lock finishes
        IsPlaying = desiredPlaying;
        PlayPauseGlyph = desiredPlaying ? "\uE769" : "\uE768";
        _services.Thumbnails.MainPlaybackActive = desiredPlaying;
        PlaybackStateChanged?.Invoke(this, desiredPlaying);

        SetTransportPause(!desiredPlaying);
        SaveHistory();
    }

    private bool TryReplayCompletedMedia()
    {
        if (_request is not { Kind: PlaybackKind.Vod, IsIncomingCast: false } request ||
            IsCasting || !_endHandled || _services.Player.LastSnapshot.State != VLCState.Ended) return false;
        // LibVLC's Play() on an ended input can leave the old clock and error panel in place.
        // Re-enter the normal serialized load path, including timeline, subtitle and danmaku reset.
        var replay = request.Copy();
        replay.StartPositionMs = 0;
        replay.PreserveRequestedPosition = true;
        _ = LoadAsync(replay);
        return true;
    }

    /// <summary>离开播放器页面前调用：停播并等解码线程退出，避免交换链被销毁后 VLC 写帧导致进程崩溃。</summary>
    public Task PrepareLeaveAsync() => PrepareLeaveAsync(forExit: false);

    internal async Task PrepareLeaveAsync(bool forExit)
    {
        var (generation, _) = BeginLoadOperation();
        _clockEpoch++;
        _timer.Stop();
        _services.Thumbnails.CancelPrefetch();
        _services.Thumbnails.MainPlaybackActive = false;
        _services.Thumbnails.ReleaseSession();
        _nextThumbnailPreparationMs = 0;
        await StopCastingAsync(resume: false);
        ResetVideoReady();
        ResetCloudSubtitles();
        CancelAiSubtitle();
        await StopRealtimeSubtitleAsync();
        SeekPreviewResetRequested?.Invoke(this, EventArgs.Empty);
        DanmakuCleared?.Invoke(this, EventArgs.Empty);
        var entered = false;
        if (forExit)
        {
            entered = await _loadGate.WaitAsync(TimeSpan.FromSeconds(2));
            if (!entered)
            {
                // A stuck recovery/load is holding _loadGate; still stop playback within a strict bound so exit never hangs.
                await _services.Player.StopAsync(TimeSpan.FromSeconds(3))
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                return;
            }
        }
        else
        {
            await _loadGate.WaitAsync();
            entered = true;
        }
        try
        {
            if (generation != _loadGeneration) return;
            if (_request is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                SaveHistory();
                var save = _historyWriter.FlushAsync(CancellationToken.None);
                var saveVolume = _volumeLoaded ? _services.Database.SetSettingPairAsync(
                    ("playback.volume", Volume.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("playback.lastAudibleVolume", _lastAudibleVolume.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    timeout.Token) : Task.CompletedTask;
                _request = null;
                OnPropertyChanged(nameof(HasMedia));
                _hasPlayedMedia = false;
                // Stop native decode threads BEFORE detaching custom video callbacks so vmem never dereferences torn-down state.
                var stopTask = forExit
                    ? _services.Player.StopAsync(TimeSpan.FromSeconds(3))
                    : _services.StopPlayerAsync();
                await Task.WhenAll(save, saveVolume, stopTask)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                if (!stopTask.IsCompletedSuccessfully)
                {
                    Diagnostics.Log("解码线程未确认停止，保留视频输出和媒体输入");
                    return;
                }
                CustomVideoOutputDetached?.Invoke();
                ReleaseMedia(_resolvedMedia);
                _resolvedMedia = null;
            }
            _seek.Reset(PlaybackSeekCoordinator.NowMs(), currentSeekGeneration: _services.Player.LastSnapshot.SeekGeneration);
            CanSeekTimeline = false;
            ClearCaption();
            Rate = 1.0;
            RateText = "1.0x";
            IsPlaying = false;
            _services.KeepAwake.SetActive("player", false);
            PlayPauseGlyph = "\uE768";
            IsBuffering = false;
            RequiredLoginProvider = null;
            OfficialTrackAddress = null;
            StatusMessage = string.Empty;
            _customRenderingFailed = false;
            _customRenderingActive = false;
            _nativeAdvancedColorFailed = false;
        }
        finally { _loadGate.Release(); }
    }

    [RelayCommand]
    private void FullScreen() => FullScreenRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task OpenOfficialTrackAsync()
    {
        if (OfficialTrackAddress is not { } address || !KugouPlayback.IsSongPage(address)) return;
        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(new Uri(address)))
                StatusMessage = "无法打开默认浏览器。";
        }
        catch (Exception ex)
        {
            Diagnostics.Log("打开曲目原站失败: " + ex.GetType().Name);
            StatusMessage = "无法打开默认浏览器。";
        }
    }

    [RelayCommand]
    private void CompactOverlay() => CompactOverlayRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void NextEpisode() => StepEpisode(1);

    [RelayCommand]
    private void PreviousEpisode() => StepEpisode(-1);

    private void StepEpisode(int delta, bool automatically = false)
    {
        if (SelectedLine is not { } line || _request is null) return;
        var lineIndex = Lines.IndexOf(line);
        if (lineIndex < 0) lineIndex = _request.LineIndex;
        var current = _request.EpisodeIndex;
        // Rapid next/previous clicks must keep stepping from the last requested target
        // instead of from the still-loading snapshot in _request.
        if (_pendingLineIndex == lineIndex && _pendingEpisodeIndex >= 0 && _pendingEpisodeIndex < line.Episodes.Count)
            current = _pendingEpisodeIndex;
        else if (SelectedEpisode is { } selected)
        {
            var selectedIndex = line.Episodes.IndexOf(selected);
            if (selectedIndex >= 0) current = selectedIndex;
        }
        var next = PlaylistOrder?.Neighbor(current,delta) ?? current+delta;
        if (next < 0 || next >= line.Episodes.Count) return;
        PlaySelection(lineIndex, next, line, line.Episodes[next], preserveStart: automatically);
    }

    public void SeekBy(double seconds)
    {
        if (_usingArchiveClock)
        {
            EndSeek(PositionMs + seconds * 1000);
            return;
        }
        var snapshot = CurrentTransportSnapshot();
        if (!CanSeekTimeline) return;
        var duration = snapshot.LengthMs > 0 ? snapshot.LengthMs : (long)DurationMs;
        if (duration <= 0) return;
        var nowMs = PlaybackSeekCoordinator.NowMs();
        var target = _seek.ComputeRelativeSeekTarget(seconds, snapshot.TimeMs, duration, nowMs);
        var gen = SeekTransport(target);
        _seek.CommitSeek(target, duration, gen, nowMs, lockWindowMs: _isLocalFile ? 2600 : 7500);
        PositionMs = target;
        UpdatePositionText(target);
        SeekPerformed?.Invoke(this, target);
        SaveHistory(positionMs: target);
    }

    public void SetAspectMode(int index)
    {
        AspectModeIndex = Math.Clamp(index, 0, AspectModeNames.Length - 1);
        OnPropertyChanged(nameof(AspectModeName));
        var (aspect, crop) = AspectModeIndex switch
        {
            1 => ("16:9", (string?)null),
            2 => ("4:3", (string?)null),
            3 => ("21:9", (string?)null),
            4 => ((string?)null, "16:9"),
            _ => ((string?)null, (string?)null)
        };
        _services.Player.SetVideoGeometry(aspect, crop);
        CustomAspectModeChanged?.Invoke(AspectModeIndex);
    }

    public void AdjustSubtitleDelay(long deltaMs) => SetSubtitleDelay(SubtitleDelayMs + deltaMs);

    public void SetSubtitleDelay(long totalMs)
    {
        SubtitleDelayMs = Math.Clamp(totalMs, -60_000, 60_000);
        ApplyEffectiveSubtitleDelay(_services.Player.LastSnapshot.TimeMs);
    }

    public void ResetSubtitleDelay()
    {
        SubtitleDelayMs = 0;
        ApplyEffectiveSubtitleDelay(_services.Player.LastSnapshot.TimeMs);
    }

    public void SetSubtitleSpeedLive(double speed)
    {
        if (!double.IsFinite(speed)) return;
        var clamped = Math.Clamp(Math.Round(speed,3),.5,1.5);
        if (Math.Abs(clamped-SubtitleSpeed)<.0005) return;
        SubtitleSpeed = clamped;
        _lastAppliedDynamicSpuDelay = long.MinValue;
        ApplyEffectiveSubtitleDelay(_services.Player.LastSnapshot.TimeMs);
    }

    public Task SetSubtitleSpeedAsync(double speed)
    {
        SetSubtitleSpeedLive(speed);
        return Task.CompletedTask;
    }

    public async Task ResetSubtitleTimingAsync()
    {
        SubtitleDelayMs = 0;
        await SetSubtitleSpeedAsync(1.0);
        ApplyEffectiveSubtitleDelay(_services.Player.LastSnapshot.TimeMs);
    }

    private void ApplyEffectiveSubtitleDelay(long mediaTimeMs)
    {
        if (HasTextOverlay) return;
        var effectiveMs = SubtitleDelayMs;
        if (Math.Abs(SubtitleSpeed - 1.0) > 0.0005 && mediaTimeMs > 0)
        {
            // speed > 1.0 makes subtitles appear earlier (negative delay); speed < 1.0 makes them later (positive delay)
            var driftMs = (long)Math.Round((mediaTimeMs - SubtitleDelayMs) * (1.0 - SubtitleSpeed));
            effectiveMs = Math.Clamp(SubtitleDelayMs + driftMs, -3_600_000, 3_600_000);
        }
        var isExactReset = effectiveMs == SubtitleDelayMs && _lastAppliedDynamicSpuDelay != effectiveMs;
        if (_lastAppliedDynamicSpuDelay == long.MinValue || isExactReset || Math.Abs(effectiveMs - _lastAppliedDynamicSpuDelay) >= 50)
        {
            _lastAppliedDynamicSpuDelay = effectiveMs;
            _services.Player.SetSubtitleDelayMs(effectiveMs);
        }
    }

    public void AdjustAudioDelay(long deltaMs) => SetAudioDelay(AudioDelayMs + deltaMs);

    public void SetAudioDelay(long delayMs)
    {
        AudioDelayMs = Math.Clamp(delayMs, -10_000, 10_000);
        _services.Player.SetAudioDelayMs(AudioDelayMs);
    }

    public void ResetAudioDelay() => SetAudioDelay(0);

    public void StepFrame()
    {
        if (IsPlaying) TogglePause();
        _services.Player.NextFrame();
    }

    public async Task<string?> TakeSnapshotAsync()
    {
        if (_request is null) return null;
        var folder = AppPaths.DefaultScreenshots;
        Directory.CreateDirectory(folder);
        var safeTitle = string.Concat(Title.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        if (safeTitle.Length > 40) safeTitle = safeTitle[..40];
        var file = Path.Combine(folder, $"{(safeTitle.Length > 0 ? safeTitle : "snapshot")}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        return await _services.Player.TakeSnapshotAsync(file) ? file : null;
    }

    partial void OnSelectedEpisodeChanged(Episode? value)
    {
        if (_suppressSelection || value is null || _request is null || SelectedLine is null) return;
        var index = SelectedLine.Episodes.IndexOf(value);
        if (index < 0 || index == _request.EpisodeIndex && _request.Url == value.Url) return;
        // The active line can differ from the request that is still loading.
        var lineIndex = Lines.IndexOf(SelectedLine);
        if (lineIndex < 0) lineIndex = _request.LineIndex;
        PlaySelection(lineIndex, index, SelectedLine, value);
    }

    partial void OnSelectedLineChanged(PlaybackLine? value)
    {
        if (_suppressSelection || value is null || _request is null) return;
        _suppressSelection = true;
        Episodes.Replace(value.Episodes);
        var currentIndex = WatchedEpisode.EquivalentEpisode(_request, value);
        var jumpIndex = Math.Max(0, currentIndex);
        SelectedEpisode = value.Episodes.ElementAtOrDefault(jumpIndex);
        _suppressSelection = false;
        if (SelectedEpisode is { } targetEpisode)
            PlaySelection(Lines.IndexOf(value), jumpIndex, value, targetEpisode, currentIndex < 0 ? 0 : ResumeCurrentPositionMs(),
                preserveStart: currentIndex >= 0);
    }

    private void PlaySelection(int lineIndex, int episodeIndex, PlaybackLine line, Episode episode, long startPositionMs = 0,
        bool preserveStart = false)
    {
        if (_request is not { } current) return;
        SeekPreviewResetRequested?.Invoke(this, EventArgs.Empty);
        var next = current.Copy();
        // Copy the live playlist so later line switches do not mutate the loading request.
        next.Lines = Lines.Count > 0 ? [.. Lines] : [.. current.Lines];
        next.LineIndex = lineIndex;
        next.EpisodeIndex = episodeIndex;
        _pendingLineIndex = lineIndex;
        _pendingEpisodeIndex = episodeIndex;
        next.Notice = null;
        if (!string.Equals(next.Url, episode.Url, StringComparison.Ordinal))
        {
            // Only an explicit same-episode transfer may hint the demuxer to start directly
            // at the old position. Never carry timing across episodes or near the old tail.
            var hint = _lastConfirmedDurationMs > 0 ? _lastConfirmedDurationMs : current.KnownDurationMs;
            next.KnownDurationMs = preserveStart && startPositionMs > 0 && current.Kind == PlaybackKind.Vod &&
                lineIndex != current.LineIndex && startPositionMs < hint - 15000 &&
                WatchedEpisode.EquivalentEpisode(current, line) == episodeIndex ? hint : 0;
            next.Subtitles.Clear();
            next.AudioTracks.Clear();
            next.Danmaku = null;
        }
        next.Url = episode.Url;
        if (next.SiteKey == "local" && Uri.TryCreate(episode.Url, UriKind.Absolute, out var localEpUri) && localEpUri.IsFile)
        {
            var filePath = localEpUri.LocalPath;
            next.Title = episode.Name;
            next.VodId = filePath;
            next.Subtitle = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty);
            next.IsMusic = AudioMedia.IsAudio(filePath);
            TV.Services.Library.LocalMediaService.RefreshLocalRequestSidecars(next, filePath);
        }
        else
        {
            next.Subtitle = $"{next.Item?.SiteName} · {line.Name} · {episode.Name}";
        }
        next.StartPositionMs = startPositionMs;
        next.PreserveRequestedPosition = preserveStart || startPositionMs > 0;
        _ = LoadAsync(next);
    }

    public Task ChangeQualityAsync(QualityOption quality)
    {
        _automaticQualityIntent = !quality.IsSpecific && !quality.RequestsOriginal;
        _adaptiveDowngradeSteps = 0;
        _adaptiveController.NotifyManualQualityChange(PlaybackSeekCoordinator.NowMs());
        return ApplyQualityAsync(quality, refresh: false);
    }

    internal IReadOnlyList<string> BiliAudioChoices => _resolvedMedia?.BiliAudioChoices ?? [];
    internal string? ResolvedQualityName => _resolvedMedia?.ResolvedQuality?.Name;
    internal async Task ChangeBiliAudioAsync(string key)
    {
        if (!IsBilibiliPlayback || _request is not { } current || _settingQuality ||
            !BilibiliPlayback.Audio.Contains(key) || key!="auto" && !BiliAudioChoices.Contains(key)) return;
        try
        {
            await _services.Database.SetSettingAsync("bili.audio",key);
            if (!ReferenceEquals(_request,current) || BiliAudioChoices.Count==0) return;
            var first=BiliAudioChoices[0];
            var preferred=key!="auto" ? key : BilibiliPlayback.Audio.Skip(1).FirstOrDefault(BiliAudioChoices.Contains);
            if (preferred!=first) await ApplyQualityAsync(SelectedQuality,refresh:true);
        }
        catch (Exception error) { Diagnostics.Log("首选音质保存失败 "+error.GetType().Name); QualityMessage="未能保存首选音质。"; }
    }

    internal Task RefreshBilibiliQualityAsync()
    {
        if (!IsBilibiliPlayback || _request is null) return Task.CompletedTask;
        _activeMaxBandwidthBps = null;
        var preferred=BilibiliPlayback.PreferredVideo(_services.Database,DefaultQualityOptions[0]);
        return _resolvedMedia is null ? LoadAsync(_request) : ApplyQualityAsync(preferred, refresh: true);
    }

    private static QualityOption DisplayQuality(PlaybackRequest media, QualityOption requested) =>
        requested.PreferredBiliId is { } preferred
            ? media.ResolvedQuality?.ProviderId == preferred ? media.ResolvedQuality : DefaultQualityOptions[0]
            : (requested.IsSpecific || requested.RequestsOriginal) && media.ResolvedQuality is { } actual ? actual : requested;

    private async Task ApplyQualityAsync(QualityOption quality, bool refresh, long? targetMaxBandwidthBps = null,
        AdaptiveNoticeKind? automaticNotice = null)
    {
        var bandwidthChanged = targetMaxBandwidthBps != _activeMaxBandwidthBps;
        if (_settingQuality || _request is not { } current || !refresh && !bandwidthChanged &&
            (SelectedQuality == quality || !CanSelectQuality(quality))) return;
        if (_resolvedMedia?.Magnet is not null) return;
        if (_resolvedMedia?.HasFixedVideoTrack == true && _services.Player.CurrentVideoHeight > 0 && !bandwidthChanged)
        {
            QualityMessage = string.Empty;
            SelectedQuality = quality;
            return;
        }
        _services.Player.InvalidateAudioRepair();
        _settingQuality = true;
        CancellationTokenSource switching;
        try { switching = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token); }
        catch (ObjectDisposedException) { _settingQuality = false; return; }
        var previousQualityCts = Interlocked.Exchange(ref _qualityCts, switching);
        try { previousQualityCts?.Cancel(); } catch (ObjectDisposedException) { }
        var token = switching.Token;
        if (automaticNotice is null) QualityMessage = string.Empty;
        PlaybackRequest? media = null;
        PlaybackRequest? previous = null;
        PlaybackTrackSelection? tracks = null;
        var entered = false;
        var interrupted = false;
        try
        {
            var resolveSource = current.Copy();
            resolveSource.TargetMaxBandwidthBps = targetMaxBandwidthBps;
            media = await _services.Playback.ResolveAsync(resolveSource, quality, GetHdrOutputAsync, token);
            if (MagnetPlayback.IsMagnet(media.Url)) return;
            token.ThrowIfCancellationRequested();

            // Pre-warm target quality playlist/initial segment into loopback RAM BEFORE stopping current playback
            // so the switch feels near-instant and avoids rebuffer stalls!
            var prewarmPosMs = current.Kind == PlaybackKind.Vod ? Math.Max(0, CurrentTransportSnapshot().TimeMs) : 0;
            if (_services.HasCloud && current.Kind == PlaybackKind.Vod && IsLoopbackProxyUrl(media.Url))
            {
                var plan = EvaluateSmartPlan(media, default);
                using var prewarmCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                prewarmCts.CancelAfter(TimeSpan.FromMilliseconds(plan.PrewarmTimeoutMs));
                var duration = (long)Math.Max(0, DurationMs);
                var videoPrewarm = _services.Cloud.PrewarmMediaAsync(media.Url, prewarmPosMs, duration, prewarmCts.Token);
                var audioPrewarm = media.AudioTracks.FirstOrDefault(track => track.IsLoopback) is { } audio
                    ? _services.Cloud.PrewarmMediaAsync(audio.AbsoluteUri, prewarmPosMs, duration, prewarmCts.Token)
                    : Task.CompletedTask;
                await Task.WhenAll(videoPrewarm, audioPrewarm);
            }
            await _loadGate.WaitAsync(token);
            entered = true;
            if (!ReferenceEquals(_request, current)) return;
            previous = _resolvedMedia;

            // Re-sample live playback timestamp right after pre-warm to eliminate backward jump on switch.
            tracks = await _services.Player.CaptureTrackSelectionAsync(token);
            if (media.BiliAudioChoices.Count>0 && (_resolvedMedia?.BiliAudioChoices is not { Count:>0 } originalAudio ||
                media.BiliAudioChoices[0]!=originalAudio[0]))
                tracks=tracks with { Audio=null };
            media.StartPositionMs = current.Kind == PlaybackKind.Vod
                ? ResumeCurrentPositionMs() : 0;
            media.KnownDurationMs = _lastConfirmedDurationMs;
            if (_resolvedMedia?.AvailableQualities?.FirstOrDefault(option => option.IsOriginal && option.Height > 0) is { } original &&
                media.AvailableQualities is { } available && available.Any(option => option.RequestsOriginal && option.Height < 0))
                media.AvailableQualities = available.Select(option => option.RequestsOriginal ? original : option).ToArray();
            CancelCloudSubtitleLoad();
            if (SelectedCloudSubtitle is { } currentSubtitle && _selectedCloudSubtitleAddress is { } address &&
                media.CloudSubtitles.Any(track => track.Source == currentSubtitle.Source))
            {
                if (!media.Subtitles.Contains(address)) media.Subtitles.Add(address);
            }
            else if (!HasTextOverlay) ClearCloudSubtitleSelection();
            StopTimerAndSave();
            interrupted = true;
            if (_customRenderingActive) CustomSeamlessTransitionRequested?.Invoke();
            await _services.StopPlayerAsync();
            if (_customRenderingActive) CustomVideoOutputDetached?.Invoke();
            token.ThrowIfCancellationRequested();
            _hasPlayedMedia = false;
            _seek.Reset(PlaybackSeekCoordinator.NowMs(), media.StartPositionMs, tracks.Paused,
                currentSeekGeneration: _services.Player.LastSnapshot.SeekGeneration);
            if (!media.IsMusic) SeekPerformed?.Invoke(this, media.StartPositionMs);
            if (await FollowCastAsync(media, token))
            {
                if (tracks?.Paused == true) SetTransportPause(true);
            }
            else
            {
                await ConfigureVideoProcessingAsync(media, token);
                media.CaptionOverlay = HasTextOverlay;
                media.ManualSidecars = _resolvedMedia?.ManualSidecars == true;
                await _services.Player.PlayAsync(media, tracks, token);
            }
            token.ThrowIfCancellationRequested();
            var previousBandwidthCap = _activeMaxBandwidthBps;
            _activeMaxBandwidthBps = targetMaxBandwidthBps;
            _resolvedMedia = media;
            if (media.IsMusic) MusicRequest = media;
            ReleaseMedia(previous, media);
            if (!media.IsMusic && !current.IsIncomingCast) DanmakuChanged?.Invoke(this, media.Danmaku);
            SelectedQuality = DisplayQuality(media, quality);
            if (quality.PreferredBiliId.HasValue) _automaticQualityIntent = !SelectedQuality.IsSpecific;
            if (automaticNotice is { } kind)
            {
                var toast = AdaptiveQualityLadder.FormatNotice(kind, SelectedQuality, targetMaxBandwidthBps, previousBandwidthCap);
                QualityMessage = toast;
                AdaptiveNoticeRaised?.Invoke(this, (kind, toast));
                Diagnostics.Log($"自适应画质/码率切换完成: kind={kind}, quality={SelectedQuality.Name}, capBps={targetMaxBandwidthBps?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}");
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(media.Notice)) QualityMessage = media.Notice;
                QualityChangeCompleted?.Invoke(this, $"已切换至 {SelectedQuality.Name}");
            }
            _timer.Start();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            if (interrupted && previous is not null && media is not null && !IsCasting)
            {
                try
                {
                    var rollback = previous.Copy();
                    rollback.StartPositionMs = media.StartPositionMs;
                    await ConfigureVideoProcessingAsync(rollback, token);
                    await _services.Player.PlayAsync(rollback, tracks, token);
                    if (!token.IsCancellationRequested) _timer.Start();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception retry) { Diagnostics.Log($"恢复原清晰度失败: {retry.GetType().Name} {retry.Message}"); }
            }
            if (!token.IsCancellationRequested && automaticNotice is null) QualityMessage = ex.Message;
        }
        finally
        {
            if (entered) _loadGate.Release();
            if (interrupted && _customRenderingActive) CustomSeamlessTransitionEnded?.Invoke();
            if (!ReferenceEquals(_resolvedMedia, media)) ReleaseMedia(media, _resolvedMedia);
            if (Interlocked.CompareExchange(ref _qualityCts, null, switching) == switching)
            {
                _settingQuality = false;
            }
            try { switching.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private static bool IsLoopbackProxyUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    internal bool CanSelectQuality(QualityOption quality)
    {
        if (_request is null || _resolvedMedia is null || _services.Player.IsStopping || !quality.IsAvailable ||
            _request.Kind == PlaybackKind.Live && _resolvedMedia?.AvailableQualities is null) return false;
        if (!quality.IsSpecific) return true;
        if (_resolvedMedia?.AvailableQualities is { } options) return options.Contains(quality);
        if (_resolvedMedia?.AvailableVideoHeights is { } heights) return heights.Contains(quality.Height);
        return _resolvedMedia?.HasFixedVideoTrack != true || _services.Player.CurrentVideoHeight == quality.Height;
    }

    private void ReleaseMedia(PlaybackRequest? media, PlaybackRequest? retained = null)
    {
        if (media is null) return;
        if (media.Url != retained?.Url)
        {
            _services.Thumbnails.ReleaseSession(media.Url);
            _nextThumbnailPreparationMs = 0;
            SeekPreviewResetRequested?.Invoke(this, EventArgs.Empty);
        }
        if (media.Magnet is { } magnet && !ReferenceEquals(magnet, retained?.Magnet)) _ = DisposeMagnetInBackgroundAsync(magnet);
        if (!_services.HasCloud) return;
        if (media.Url != retained?.Url) _services.Cloud.ReleaseMedia(media.Url);
        if (!string.IsNullOrWhiteSpace(media.PreviewUrl) && media.PreviewUrl != retained?.PreviewUrl)
            _services.Cloud.ReleaseMedia(media.PreviewUrl);
        foreach (var track in media.AudioTracks)
            if (retained?.AudioTracks.Contains(track) != true) _services.Cloud.ReleaseMedia(track.AbsoluteUri);
        foreach (var subtitle in media.Subtitles)
            if (retained?.Subtitles.Contains(subtitle) != true) _services.Cloud.ReleaseMedia(subtitle.AbsoluteUri);
    }

    // ValueTask 必须被消费一次：磁力会话的异步释放在后台任务中等待，避免丢弃 ValueTask 造成状态机泄漏或重复释放
    private static async Task DisposeMagnetInBackgroundAsync(MagnetPlayback magnet)
    {
        try { await magnet.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Diagnostics.Log("磁力会话释放: " + ex.GetType().Name); }
    }

    private void ReadFixedVideoQuality(VideoFormat? format)
    {
        if (_resolvedMedia is not { HasFixedVideoTrack: true } media || media.ResolvedQuality?.Height > 0 || format is not { } actual) return;
        var original = VideoFormat.ToOptions([actual])[0];
        media.AvailableQualities = media.AvailableQualities is { } options
            ? options.Select(option => option.RequestsOriginal ? original : option).ToArray() : [original];
        media.ResolvedQuality = original;
        SelectedQuality = DisplayQuality(media, SelectedQuality);
    }

    private async Task<bool> GetHdrOutputAsync(CancellationToken token)
    {
        if (_nativeAdvancedColorFailed) return false;
        if (!VideoDisplay.IsHdrActive(App.PlaybackWindow.AppWindow.Id)) return false;
        _services.Player.AllowHdrOutput();
        // Quality probing must not tear down a running custom surface. The
        // native surface is attached after stopping the old media below.
        if (_customRenderingActive) return true;
        await EnsureVideoOutputAsync(token);
        return _services.Player.HasHdrSurface && VideoDisplay.IsHdrActive(App.PlaybackWindow.AppWindow.Id);
    }

    private Task EnsureVideoOutputAsync(CancellationToken token)
    {
        NeedsVideoOutput = true;
        VideoOutputRequested?.Invoke(this, EventArgs.Empty);
        return WaitForVideoAttachmentAsync(token);
    }

    private async Task WaitForVideoAttachmentAsync(CancellationToken token)
    {
        var ready = _viewReady.Task;
        try { await ready.WaitAsync(TimeSpan.FromSeconds(8), token); }
        catch (TimeoutException) when (ReferenceEquals(ready, _viewReady.Task) &&
            (_services.Player.BindingVideoOutput || _services.Player.IsVideoOutputReady))
        {
            // Native setup can finish after the first deadline on a cold start.
            // Keep waiting for the same XAML attachment, never start a second core.
            token.ThrowIfCancellationRequested();
            Diagnostics.Log("视频核心仍在绑定输出，等待当前画面就绪");
            await ready.WaitAsync(TimeSpan.FromSeconds(12), token);
        }
    }

    private SmartPlaybackPlan EvaluateSmartPlan(PlaybackRequest media, (double FrameCostMs, double FrameBudgetMs) gpuMetrics)
    {
        var db = _services.Database;
        var flags = new PlaybackFeatureFlags(
            PlaybackFeatures.IsEnabled(db, PlaybackFeatures.NativeAdvancedColorKey),
            PlaybackFeatures.IsEnabled(db, PlaybackFeatures.ColorRestorationKey),
            PlaybackFeatures.IsEnabled(db, PlaybackFeatures.ClarityEnhancementKey),
            PlaybackFeatures.IsEnabled(db, PlaybackFeatures.SmartPrefetchKey),
            PlaybackFeatures.IsEnabled(db, PlaybackFeatures.AdaptiveQualityKey));
        var displayHdr = _displayHdrCached ??= VideoDisplay.IsHdrActive(App.PlaybackWindow.AppWindow.Id);
        // A new selection must not inherit the height of the preceding title.
        var current = ReferenceEquals(media, _resolvedMedia);
        var width = current ? _services.Player.CurrentVideoWidth : 0;
        var videoHeight = current && _services.Player.CurrentVideoHeight > 0
            ? _services.Player.CurrentVideoHeight : Math.Max(media.MainVideoHeight, media.ResolvedQuality?.Height ?? 0);
        if (media.UsesNativeAdaptiveBitrate && media.ResolvedQuality?.Height is not > 0)
            videoHeight = Math.Max(videoHeight, media.AvailableVideoHeights?.Max() ?? 0);
        var isHighRes = width > 0 && videoHeight > 0
            ? !SmartPlaybackOrchestrator.FitsClarity(width, videoHeight) : videoHeight > 1080;
        var isNetStream = !(Uri.TryCreate(media.Url, UriKind.Absolute, out var u) && u.IsFile);
        var ctx = new SmartPlaybackContext(
            flags,
            displayHdr,
            media.ColorKind,
            isHighRes,
            _adaptiveDowngradeSteps,
            _adaptiveController.IsWeakNetworkActive,
            gpuMetrics.FrameCostMs,
            gpuMetrics.FrameBudgetMs,
            isNetStream,
            PreferFrameQueue: media.Kind == PlaybackKind.Vod && !media.IsMusic && !media.ForceSoftwareDecoding &&
                !media.NativeHdrOutput && videoHeight is > 0 and <= 1080 &&
                Math.Max(media.MainVideoHeight, media.ResolvedQuality?.Height ?? 0) > 0 && VideoDisplay.PreferFrameQueue);
        return _activeSmartPlan = SmartPlaybackOrchestrator.Evaluate(in ctx);
    }

    private void ApplySmartPlanResources(in SmartPlaybackPlan plan)
    {
        _activeSmartPlan = plan;
        CustomClarityBoostChanged?.Invoke(plan.ClarityBoost);
        _services.Thumbnails.SuspendRemoteCapture = plan.PauseRemoteSeekThumbnails;
        if (_services.HasCloud)
            _services.Cloud.ApplyMemoryBudget(plan.ProxyGlobalCacheCapBytes, plan.ProxyOwnerCacheCapBytes);
    }

    private async Task ConfigureVideoProcessingAsync(PlaybackRequest media, CancellationToken token)
    {
        await _services.Player.EnsureOutputModeAsync(media, Rate, token);
        if (media.IsMusic) return;
        var plan = EvaluateSmartPlan(media, default);
        ApplySmartPlanResources(in plan);
        var clarityRequested = await PlaybackFeatures.IsEnabledAsync(_services.Database, PlaybackFeatures.ClarityEnhancementKey, token);
        var wantsCustom = plan.UseCustomRenderer &&
            (media.UseCustomColorRendering || plan.UseFrameQueue || (clarityRequested && !media.ForceSoftwareDecoding)) &&
            !_customRenderingFailed && CustomVideoOutputRequested is not null;
        if (!plan.UseCustomRenderer && clarityRequested && !media.UseCustomColorRendering)
            media.Notice ??= "超过 1080P，跳过清晰度增强";
        if (wantsCustom)
        {
            if (_resolvedMedia is not null) await _services.StopPlayerAsync();
            token.ThrowIfCancellationRequested();
            DetachNativeVideoOutput?.Invoke();
            ResetVideoReady();
            await _services.Player.PrepareCallbackOutputAsync(token);
            token.ThrowIfCancellationRequested();
            if (CustomVideoOutputRequested?.Invoke(media) == true)
            {
                _customRenderingActive = true;
                CustomClarityBoostChanged?.Invoke(plan.ClarityBoost);
                return;
            }
            _customRenderingFailed = true;
            await EnsureVideoOutputAsync(token);
        }
        if (media.UseCustomColorRendering)
        {
            media.UseCustomColorRendering = false;
            media.Notice = VideoColorCompatibility.NativeToneMapNotice;
        }
        if (!_customRenderingActive)
        {
            var nativeAdvanced = await PlaybackFeatures.IsEnabledAsync(_services.Database, PlaybackFeatures.NativeAdvancedColorKey, token);
            if (_services.Player.HasHdrSurface && (!nativeAdvanced || !VideoDisplay.IsHdrActive(App.PlaybackWindow.AppWindow.Id)))
                await _services.Player.DisableHdrOutputAsync(token);
            return;
        }
        await _services.StopPlayerAsync();
        _customRenderingActive = false;
        ResetVideoReady();
        if (NativeVideoOutputRequested is null) throw new InvalidOperationException("原生视频输出尚未准备好。");
        NativeVideoOutputRequested.Invoke();
        await WaitForVideoAttachmentAsync(token);
    }

    private bool _decoderSwitchPending;

    internal bool CanChooseDecoder => !_disposed && !_decoderSwitchPending && !IsMusicMode && !IsCasting &&
        !_settingQuality && _recoveryRunning == 0 && _request is { IsIncomingCast: false };
    internal string RendererName => _customRenderingActive ? "增强画面" : Service.HasHdrSurface ? "原生 HDR" : "原生 D3D11";

    internal async Task<string?> SetHardwareDecodingAsync(bool hardware)
    {
        if (!CanChooseDecoder) return null;
        var generation = _loadGeneration;
        var token = _loadCts.Token;
        var media = _resolvedMedia;
        var entered = false;
        var ownsRecovery = false;
        var label = hardware ? "硬件解码优先" : "软件解码";
        var deferred = label + "将在下次打开时生效";
        _decoderSwitchPending = true;
        Service.InvalidateAudioRepair();
        try
        {
            await _services.Database.SetSettingAsync(PlaybackFeatures.HardwareKey, hardware ? "true" : "false");
            if (App.Window.ViewModel.TryGetSettings() is { } settings) settings.HardwareDecoding = hardware;
            if (!IsCurrentLoad(generation, token) || _disposed) return null;
            if (media is null || !ReferenceEquals(_resolvedMedia, media) || IsCasting || _seek.IsDragging ||
                _settingQuality || _choosingSource is not null || Interlocked.CompareExchange(ref _recoveryRunning, 1, 0) != 0)
                return deferred;
            ownsRecovery = true;
            await _loadGate.WaitAsync(token);
            entered = true;
            if (!IsCurrentLoad(generation, token) || !ReferenceEquals(_resolvedMedia, media) || _disposed) return null;
            if (IsCasting || _seek.IsDragging || _settingQuality || _choosingSource is not null) return deferred;
            if (hardware && media.ForceSoftwareDecoding) return "当前片源需要软解，已保存硬解偏好";
            if (Service.HardwareDecoding == hardware) return label;
            var updated = await Service.TryChangeDecoderAsync(media, hardware, token);
            if (!IsCurrentLoad(generation, token) || _disposed) return null;
            if (updated is null) return deferred;
            _resolvedMedia = updated;
            _softwareDecodeFallbackTried = false;
            _endHandled = false;
            var now = PlaybackSeekCoordinator.NowMs();
            _recovery.RestartClock(now);
            if (!_seek.IsDragging && _seek.ActiveSeekTargetMs < 0)
            {
                _seek.Reset(now, updated.StartPositionMs, _seek.ManualPaused);
                SeekPerformed?.Invoke(this, updated.StartPositionMs);
            }
            _timer.Start();
            return label;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            Diagnostics.Log($"切换解码未完成: {ex.GetType().Name}");
            return IsCurrentLoad(generation, token) ? "解码切换未完成，可重新加载后重试" : null;
        }
        finally
        {
            if (entered) _loadGate.Release();
            if (ownsRecovery) Interlocked.Exchange(ref _recoveryRunning, 0);
            _decoderSwitchPending = false;
        }
    }

    internal async Task<bool> ToggleColorRestorationAsync()
    {
        var enabled = !await PlaybackFeatures.IsEnabledAsync(_services.Database, PlaybackFeatures.ColorRestorationKey, CancellationToken.None);
        await _services.Database.SetSettingAsync(PlaybackFeatures.ColorRestorationKey, enabled ? "true" : "false");
        if (App.Window.ViewModel.TryGetSettings() is { } settings) settings.ColorRestoration = enabled;
        if (_request is not null && !IsMusicMode && VideoColorCompatibility.IsEnhancedColor(_resolvedMedia?.ColorKind ?? VideoColorKind.Unknown))
            await ReloadFromCurrentPositionAsync(enabled ? "已开启智能色彩还原" : "已关闭智能色彩还原");
        return enabled;
    }

    internal bool ClarityAboveLimit
    {
        get
        {
            var width = _services.Player.CurrentVideoWidth;
            var height = _services.Player.CurrentVideoHeight;
            if (width > 0 && height > 0) return !SmartPlaybackOrchestrator.FitsClarity(width, height);
            return Math.Max(height, _resolvedMedia?.MainVideoHeight ?? 0) > 1080;
        }
    }

    internal async Task<bool> ToggleClarityEnhancementAsync()
    {
        var enabled = !await PlaybackFeatures.IsEnabledAsync(_services.Database, PlaybackFeatures.ClarityEnhancementKey, CancellationToken.None);
        return await SetClarityEnhancementAsync(enabled);
    }

    internal async Task<bool> SetClarityEnhancementAsync(bool enabled)
    {
        await _services.Database.SetSettingAsync(PlaybackFeatures.ClarityEnhancementKey, enabled ? "true" : "false");
        if (App.Window.ViewModel.TryGetSettings() is { } settings) settings.ClarityEnhancement = enabled;
        if (ClarityAboveLimit)
        {
            _pendingClarityRevealAnimation = false;
            if (_customRenderingActive) CustomClarityChanged?.Invoke(enabled);
            QualityMessage = enabled ? "超过 1080P，当前视频保持原画" : "已关闭清晰度增强";
            return enabled;
        }
        if (_customRenderingActive && CustomClarityChanged is not null)
        {
            CustomClarityChanged(enabled);
            QualityMessage = enabled ? "已开启清晰度增强" : "已关闭清晰度增强";
            return enabled;
        }
        if (_request is not null && !IsMusicMode)
        {
            if (enabled) _pendingClarityRevealAnimation = true;
            await ReloadFromCurrentPositionAsync(enabled ? "已开启画面清晰度增强" : "已关闭画面清晰度增强");
        }
        return enabled;
    }

    internal async Task<bool> ToggleNativeAdvancedColorAsync()
    {
        var enabled = !await PlaybackFeatures.IsEnabledAsync(_services.Database, PlaybackFeatures.NativeAdvancedColorKey, CancellationToken.None);
        await _services.Database.SetSettingAsync(PlaybackFeatures.NativeAdvancedColorKey, enabled ? "true" : "false");
        if (App.Window.ViewModel.TryGetSettings() is { } settings) settings.NativeAdvancedColor = enabled;
        _nativeAdvancedColorFailed = false;
        if (_request is not null && !IsMusicMode)
            await ReloadFromCurrentPositionAsync(enabled ? "已开启原生 HDR 与杜比色彩输出" : "已切换为兼容色彩输出");
        return enabled;
    }

    private async Task ReloadFromCurrentPositionAsync(string notice)
    {
        if (_request is null) return;
        var retry = _request.Copy();
        retry.StartPositionMs = ResumeCurrentPositionMs();
        retry.PreserveRequestedPosition = true;
        retry.Notice = notice;
        await LoadWithIntentAsync(retry, startPaused: _seek.ManualPaused || Service.LastSnapshot.State == VLCState.Paused);
    }

    internal void HandleCustomVideoFailure()
    {
        if (_customRenderingFailed || !_customRenderingActive || _request is not { } request) return;
        _customRenderingFailed = true;
        var retry = request.Copy();
        retry.StartPositionMs = ResumeCurrentPositionMs();
        retry.PreserveRequestedPosition = true;
        retry.Notice = "增强渲染暂不可用，已回退到兼容画面。";
        _ = LoadAsync(retry);
    }

    internal void DisposeRetainedVideoOutputs()
    {
        RetainedEnhancedVideo?.Dispose();
        RetainedEnhancedVideo = null;
        CustomVideoOutputRequested = null;
        NativeVideoOutputRequested = null;
        DetachNativeVideoOutput = null;
        CustomVideoOutputDetached = null;
        CustomVideoMetrics = null;
        CustomEnhancementScaleChanged = null;
        CustomAspectModeChanged = null;
        CustomVisibleSizeChanged = null;
        CustomClarityChanged = null;
        CustomClarityBoostChanged = null;
        CustomSeamlessTransitionRequested = null;
        CustomSeamlessTransitionEnded = null;
        CustomTelemetryProvider = null;
        ColorRestorationPromptRequested = null;
    }

    private async Task<bool> OfferColorRestorationAsync(PlaybackRequest media, CancellationToken token)
    {
        if (!PlaybackFeatures.ColorRestorationAvailable || !media.PromptForColorRestoration || ColorRestorationPromptRequested is null || _request is null) return false;
        var key = $"{media.SiteKey}:{media.VodId}:{media.Title}";
        if (!_colorPromptHistory.Add(key)) return false;
        var accepted = await ColorRestorationPromptRequested();
        token.ThrowIfCancellationRequested();
        if (!accepted) return false;
        await _services.Database.SetSettingAsync(PlaybackFeatures.ColorRestorationKey, "true", token);
        if (App.Window.ViewModel.TryGetSettings() is { } settings) settings.ColorRestoration = true;
        var retry = _request.Copy();
        retry.StartPositionMs = ResumeCurrentPositionMs();
        retry.PreserveRequestedPosition = true;
        _ = LoadAsync(retry);
        return true;
    }

    private MediaIdentity CommentIdentity(PlaybackRequest request,string episode) =>
        CommentEdition.FromPlayback(request,episode,_services.Player.LastSnapshot.LengthMs);

    internal async Task<DanDanPlayEpisode> MatchDanDanPlayAsync(CancellationToken token, bool bypassCache = false)
    {
        if (_request is not { } request) throw new InvalidOperationException("当前没有可匹配的视频。");
        var episode = SelectedEpisode?.Name ?? request.Subtitle;
        var durationSec = (int)Math.Round(Math.Max(0, _services.Player.LastSnapshot.LengthMs) / 1000.0);
        var match = await _services.DanDanPlay.MatchEditionAsync(CommentIdentity(request,episode),episode,request.EpisodeIndex,
            CurrentLocalFilePath,durationSec,bypassCache,token);
        token.ThrowIfCancellationRequested();
        return match;
    }

    internal string? DanmakuCacheKey(string source, Uri? origin, IReadOnlyList<string>? order)
    {
        if (_request is not { } request) return null;
        if (request.Kind == PlaybackKind.Live && origin is null) return null;
        var episode = SelectedEpisode?.Name ?? request.Subtitle;
        var mediaId = string.IsNullOrEmpty(request.VodId) ? request.Url : request.VodId;
        var originAddress = request.Kind == PlaybackKind.Live || source is "origin" or "auto" || IsBilibiliPlayback
            ? origin?.AbsoluteUri : null;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            source, request.Kind, request.SiteKey, mediaId, request.EpisodeIndex, episode, originAddress, order,
            edition=CommentIdentity(request,episode).CommentKey,
            providers=source is "auto" or "aggregate" ? _services.AggregateDanmaku.EnabledProviders : null
        });
    }

    internal async Task<OnlineMediaMatch> MatchOnlineMediaAsync(CancellationToken token, bool bypassCache = false)
    {
        if (_request is not { } request) throw new InvalidOperationException("当前没有可匹配的视频。");
        var title = request.Item?.Name ?? request.Title;
        var episode = SelectedEpisode?.Name ?? request.Subtitle;
        if (IsBilibiliPlayback && request.Url.Split('+', 3) is { Length: >= 2 } ids &&
            long.TryParse(ids[0], out var aid) && long.TryParse(ids[1], out var cid))
            return new OnlineMediaMatch(title, episode, aid, cid);
        var match = await _services.OnlineMedia.MatchEditionAsync(CommentIdentity(request,episode),episode,request.EpisodeIndex,
            bypassCache,_services.Database.TryGetCachedSetting("dm.cache")!="false",token);
        token.ThrowIfCancellationRequested();
        return match;
    }

    internal async Task<AggregateDanmakuResult> MatchAggregateAsync(CancellationToken token, bool bypassCache = false)
    {
        if (_request is not { } request) throw new InvalidOperationException("当前没有可匹配的视频。");
        var episode = SelectedEpisode?.Name ?? request.Subtitle;
        var result = await _services.AggregateDanmaku.MatchEditionAsync(CommentIdentity(request,episode),episode,request.EpisodeIndex,
            bypassCache,token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal async Task<IReadOnlyList<OnlineSubtitleTrack>> GetOnlineSubtitlesAsync(CancellationToken token)
    {
        var match = await MatchOnlineMediaAsync(token);
        return await _services.OnlineMedia.GetSubtitlesAsync(match, token);
    }

    internal async Task SelectOnlineSubtitleAsync(OnlineSubtitleTrack track)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        QualityMessage = "正在下载并转换在线字幕…";
        var file = await _services.OnlineMedia.SaveSubtitleAsync(track, timeout.Token);
        if (!await AddSubtitleAsync(file)) throw new InvalidOperationException("播放器无法加载在线字幕。");
        QualityMessage = $"已加载在线字幕：{track.Name}";
    }

    [RelayCommand]
    public void CancelAiSubtitle()
    {
        var cts = Interlocked.Exchange(ref _aiSubtitleCts, null);
        if (cts is null) return;
        // Invalidate callbacks/status of the cancelled task, but never dispose its CTS:
        // the worker may still be observing the token. Only the owning finally disposes it.
        Interlocked.Increment(ref _aiSubtitleGeneration);
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        IsAiSubtitleBusy = false;
        AiSubtitleStatus = string.Empty;
    }

    public async Task<bool> GenerateAiSubtitleAsync(bool translateAfter)
    {
        if (_resolvedMedia is not { Url: { Length: > 0 } mediaUrl } || _request is null)
        {
            QualityMessage = "当前没有正在播放的视频，无法生成 AI 字幕。";
            return false;
        }
        if (IsAiSubtitleBusy) return false;

        var generation = Interlocked.Increment(ref _aiSubtitleGeneration);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        var prev = Interlocked.Exchange(ref _aiSubtitleCts, cts);
        if (prev is not null)
        {
            // Retire the previous job without disposing its CTS; its owning finally does that.
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }

        bool IsCurrent() => generation == Volatile.Read(ref _aiSubtitleGeneration);
        IsAiSubtitleBusy = true;
        AiSubtitleStatus = "正在准备 AI 字幕生成任务…";
        try
        {
            var progress = new Progress<AiSubtitleProgress>(p => _dispatcher.TryEnqueue(() =>
            {
                if (generation == Volatile.Read(ref _aiSubtitleGeneration))
                    AiSubtitleStatus = p.Stage;
            }));
            TimeSpan? videoDuration = DurationMs > 1000 ? TimeSpan.FromMilliseconds(DurationMs) : null;
            var result = await _services.BailianSubtitle.GenerateSubtitleAsync(
                mediaUrl, _resolvedMedia.Headers, Title, translateAfter, progress, cts.Token, videoDuration);
            if (!IsCurrent() || cts.IsCancellationRequested) return false;

            _lastGeneratedAiSubtitlePath = result.FilePath;
            if (!await AddSubtitleAsync(new Uri(result.FilePath)))
                throw new InvalidOperationException("AI 字幕已生成，但播放器加载字幕轨失败。");
            if (!IsCurrent()) return false;

            QualityMessage = result.IsTranslated
                ? $"AI 双语/翻译字幕已生成并对齐时间轴（{result.CueCount} 条）"
                : $"AI 字幕已生成并对齐原视频时间轴（{result.CueCount} 条 · {result.ModelUsed}）";
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (IsCurrent()) QualityMessage = "已取消 AI 字幕任务";
            return false;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"AI subtitle generation failed: {ex.GetType().Name} {ex.Message}");
            if (IsCurrent()) QualityMessage = "AI 字幕生成失败：" + ex.Message;
            return false;
        }
        finally
        {
            if (ReferenceEquals(_aiSubtitleCts, cts))
                Interlocked.CompareExchange(ref _aiSubtitleCts, null, cts);
            cts.Dispose();
            if (IsCurrent())
            {
                IsAiSubtitleBusy = false;
                AiSubtitleStatus = string.Empty;
            }
        }
    }

    public async Task<bool> TranslateSubtitleAsync(string? sourceFilePath = null)
    {
        var targetPath = sourceFilePath ?? _activeExternalSubtitlePath ?? _lastGeneratedAiSubtitlePath;
        if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
        {
            QualityMessage = "当前没有可翻译的外部字幕文件，请先加载本地字幕或使用 AI 生成字幕。";
            return false;
        }
        if (IsAiSubtitleBusy) return false;

        var generation = Interlocked.Increment(ref _aiSubtitleGeneration);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        var prev = Interlocked.Exchange(ref _aiSubtitleCts, cts);
        if (prev is not null)
        {
            // Retire the previous job without disposing its CTS; its owning finally does that.
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }

        bool IsCurrent() => generation == Volatile.Read(ref _aiSubtitleGeneration);
        IsAiSubtitleBusy = true;
        AiSubtitleStatus = "正在准备 AI 字幕翻译任务…";
        try
        {
            var progress = new Progress<AiSubtitleProgress>(p => _dispatcher.TryEnqueue(() =>
            {
                if (generation == Volatile.Read(ref _aiSubtitleGeneration))
                    AiSubtitleStatus = p.Stage;
            }));
            var result = await _services.BailianSubtitle.TranslateSubtitleFileAsync(targetPath, progress, cts.Token);
            if (!IsCurrent() || cts.IsCancellationRequested) return false;

            _lastGeneratedAiSubtitlePath = result.FilePath;
            if (!await AddSubtitleAsync(new Uri(result.FilePath)))
                throw new InvalidOperationException("翻译字幕已生成，但播放器加载失败。");
            if (!IsCurrent()) return false;

            QualityMessage = $"AI 字幕翻译完成并已加载（{result.CueCount} 条 · {result.ModelUsed}）";
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (IsCurrent()) QualityMessage = "已取消字幕翻译";
            return false;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"AI subtitle translation failed: {ex.GetType().Name} {ex.Message}");
            if (IsCurrent()) QualityMessage = "AI 字幕翻译失败：" + ex.Message;
            return false;
        }
        finally
        {
            if (ReferenceEquals(_aiSubtitleCts, cts))
                Interlocked.CompareExchange(ref _aiSubtitleCts, null, cts);
            cts.Dispose();
            if (IsCurrent())
            {
                IsAiSubtitleBusy = false;
                AiSubtitleStatus = string.Empty;
            }
        }
    }

    public async Task ToggleRealtimeSubtitleAsync(bool? translate = null)
    {
        if (_disposed) return;
        if (IsRealtimeSubtitleActive)
        {
            await StopRealtimeSubtitleAsync();
            QualityMessage = "实时字幕已关闭";
            if (!translate.HasValue) return;
        }
        if (_request is null)
        {
            QualityMessage = "当前没有正在播放的视频。";
            return;
        }
        var epoch = Interlocked.Increment(ref _realtimeEpoch);
        var generation = _loadGeneration;
        var token = _loadCts.Token;
        _captionLoadGeneration = generation;
        try
        {
            _services.RealtimeSubtitle.CaptionUpdated -= OnLiveCaptionUpdated;
            _services.RealtimeSubtitle.CaptionUpdated += OnLiveCaptionUpdated;
            _services.RealtimeSubtitle.StatusChanged -= OnRealtimeStatusChanged;
            _services.RealtimeSubtitle.StatusChanged += OnRealtimeStatusChanged;
            _services.RealtimeSubtitle.SessionStopped -= OnRealtimeSessionStopped;
            _services.RealtimeSubtitle.SessionStopped += OnRealtimeSessionStopped;
            LiveCaptionOriginal = string.Empty;
            LiveCaptionTranslated = string.Empty;
            await _services.RealtimeSubtitle.StartAsync(() => _services.Player.LastSnapshot.TimeMs, translate, token);
            if (_disposed || epoch != _realtimeEpoch || generation != _loadGeneration || token.IsCancellationRequested) return;
            IsRealtimeSubtitleActive = true;
        }
        catch (Exception ex)
        {
            if (_disposed || epoch != _realtimeEpoch || generation != _loadGeneration) return;
            _services.RealtimeSubtitle.CaptionUpdated -= OnLiveCaptionUpdated;
            _services.RealtimeSubtitle.StatusChanged -= OnRealtimeStatusChanged;
            _services.RealtimeSubtitle.SessionStopped -= OnRealtimeSessionStopped;
            await _services.RealtimeSubtitle.StopAsync();
            IsRealtimeSubtitleActive = false;
            if (!token.IsCancellationRequested) QualityMessage = "实时字幕启动失败：" + ex.Message;
        }
    }

    public async Task StopRealtimeSubtitleAsync()
    {
        var epoch = Interlocked.Increment(ref _realtimeEpoch);
        if (!_services.HasRealtimeSubtitle) return;
        _services.RealtimeSubtitle.CaptionUpdated -= OnLiveCaptionUpdated;
        _services.RealtimeSubtitle.StatusChanged -= OnRealtimeStatusChanged;
        _services.RealtimeSubtitle.SessionStopped -= OnRealtimeSessionStopped;
        if (IsRealtimeSubtitleActive || _services.RealtimeSubtitle.IsRunning)
            await _services.RealtimeSubtitle.StopAsync();
        if (_disposed || epoch != _realtimeEpoch) return;
        IsRealtimeSubtitleActive = false;
        LiveCaptionOriginal = string.Empty;
        LiveCaptionTranslated = string.Empty;
    }

    private void OnLiveCaptionUpdated(object? sender, LiveCaptionUpdate update)
    {
        var epoch = _realtimeEpoch;
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || epoch != _realtimeEpoch || _captionLoadGeneration != _loadGeneration || !IsRealtimeSubtitleActive) return;
            LiveCaptionOriginal = update.OriginalText;
            LiveCaptionTranslated = update.TranslatedText ?? string.Empty;
        });
    }

    private void OnRealtimeStatusChanged(object? sender, string message)
    {
        var epoch = _realtimeEpoch;
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed && epoch == _realtimeEpoch && _captionLoadGeneration == _loadGeneration) QualityMessage = message;
        });
    }

    private void OnRealtimeSessionStopped(object? sender, string? reason)
    {
        var epoch = _realtimeEpoch;
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || epoch != _realtimeEpoch || _captionLoadGeneration != _loadGeneration) return;
            IsRealtimeSubtitleActive = false;
            LiveCaptionOriginal = string.Empty;
            LiveCaptionTranslated = string.Empty;
            if (!string.IsNullOrWhiteSpace(reason))
                QualityMessage = reason;
        });
    }

    internal async Task SelectTrackAsync(bool subtitle, int id)
    {
        if (subtitle) CancelCloudSubtitleLoad();
        var revision = subtitle ? ++_captionSelection : _captionSelection;
        var success = await _services.Player.SelectTrackAsync(subtitle, id);
        if (revision != _captionSelection) return;
        QualityMessage = success ? string.Empty : "无法切换该轨道。";
        if (subtitle && success)
        {
            ClearCaption();
            ClearCloudSubtitleSelection();
            SubtitleSpeed = 1;
            ApplyEffectiveSubtitleDelay(_services.Player.LastSnapshot.TimeMs);
        }
    }

    internal async Task SelectCloudSubtitleAsync(CloudSubtitleTrack track)
    {
        if (_resolvedMedia is not { } media || !media.CloudSubtitles.Contains(track) || SelectedCloudSubtitle == track) return;
        CancelCloudSubtitleLoad();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        var revision=++_captionSelection;
        Uri? pendingAddress=null;
        _cloudSubtitleCts = request;
        var token = request.Token;
        QualityMessage = "正在加载字幕…";
        try
        {
            var address = pendingAddress = await _services.Cloud.ResolveSubtitleAsync(track, token);
            var captions=await TryCloudCaptionsAsync(address,track.Name,token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_resolvedMedia, media) || revision!=_captionSelection) return;
            var loaded=captions!=null ? await _services.Player.UseCaptionOverlayAsync() :
                await _services.Player.AddSubtitleAsync(address);
            if (!loaded) throw new InvalidOperationException("无法加载字幕。");
            if (captions==null)
            {
                if (!media.Subtitles.Contains(address)) media.Subtitles.Add(address);
                pendingAddress=null;
            }
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_resolvedMedia,media) || revision!=_captionSelection) return;
            ShowCaption(null,captions);
            _selectedCloudSubtitleAddress = captions==null ? address : null;
            SelectedCloudSubtitle = track;
            QualityMessage = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) QualityMessage = $"字幕加载失败：{ex.Message}";
        }
        finally
        {
            if (pendingAddress!=null) _services.Cloud.ReleaseMedia(pendingAddress.AbsoluteUri);
            if (ReferenceEquals(_cloudSubtitleCts, request))
            {
                _cloudSubtitleCts = null;
                request.Dispose();
            }
        }
    }

    private void CancelCloudSubtitleLoad()
    {
        if (_cloudSubtitleCts is not { } pending) return;
        _cloudSubtitleCts = null;
        pending.Cancel();
        pending.Dispose();
        QualityMessage = string.Empty;
    }

    private void ClearCloudSubtitleSelection()
    {
        SelectedCloudSubtitle = null;
        _selectedCloudSubtitleAddress = null;
    }

    private void ResetCloudSubtitles()
    {
        CancelCloudSubtitleLoad();
        ClearCloudSubtitleSelection();
    }

    private async Task LoadTimingAsync(CancellationToken token)
    {
        if (_request is not { } request) return;
        var key=_timingKey=EpisodeTiming.SharedKey(request);
        try
        {
            var db=_services.Database;
            var json=await db.GetSettingAsync(key,token);
            var oldKey=EpisodeTiming.BuildTimingKey(request);
            if (json==null && oldKey!=key && db.TryGetCachedSetting("link.at."+key)==null &&
                db.TryGetCachedSetting(oldKey) is { Length:>0 } old)
            {
                // The old key omitted the year. Adopt it only for the first matching
                // work, and never resurrect an explicitly cleared remote override.
                json=EpisodeTiming.Decode(old).Encode();
                await db.PromoteTimingAsync(oldKey,key,json,token);
                json=await db.GetSettingAsync(key,token);
            }
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(request,_request)) Timing=EpisodeTiming.Decode(json ?? db.TryGetCachedSetting(EpisodeTiming.GlobalKey));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"片头片尾设置读取失败: {ex.GetType().Name}");
            Timing = new();
        }
    }

    internal async Task RestoreGlobalTimingAsync()
    {
        if (string.IsNullOrEmpty(_timingKey)) return;
        var key=_timingKey;
        await _services.Database.DeleteSettingAsync(key);
        if (key!=_timingKey) return;
        Timing=EpisodeTiming.Decode(_services.Database.TryGetCachedSetting(EpisodeTiming.GlobalKey));
        _introSkipped=_outroSkipped=false;
        TimingMessage="本节目已跟随通用设置。";
    }

    internal async Task SaveTimingAsync(double introSeconds, double outroSeconds, bool enabled, EpisodeTiming? bonuses = null,bool global=false)
    {
        if (!double.IsFinite(introSeconds) || !double.IsFinite(outroSeconds) || introSeconds < 0 || outroSeconds < 0)
            throw new InvalidDataException("片头片尾时间必须是有效的非负秒数。");
        bonuses ??= Timing;
        var duration = _services.Player.LastSnapshot.LengthMs;
        var intro = (long)Math.Round(introSeconds * 1000);
        var outro = (long)Math.Round(outroSeconds * 1000);
        var outroPct = double.IsFinite(bonuses.OutroStartPercent) ? Math.Round(Math.Clamp(bonuses.OutroStartPercent, 0, 100), 2) : 0;
        if (outroPct>=100) throw new InvalidDataException("片尾开始位置应小于 100%。");
        var tail=outroPct==0 && outro==0 ? bonuses.TailMs : 0;
        if (tail>0 && duration>0 && tail>=duration) throw new InvalidDataException("片尾长度应小于视频时长。");
        var effectiveOutro = outroPct > 0 && duration > 0 ? EpisodeTiming.OutroFromPercent(outroPct, duration)
            : tail>0 && duration>0 ? duration-tail : outro;
        if (duration > 0 && bonuses.SkipIntroEnabled && intro >= duration)
            throw new InvalidDataException("片头结束时间必须小于当前视频总时长。");
        if (duration > 0 && bonuses.SkipOutroEnabled && effectiveOutro >= duration)
            throw new InvalidDataException("片尾开始时间必须小于当前视频总时长。");
        if (bonuses.SkipIntroEnabled && bonuses.SkipOutroEnabled && effectiveOutro > 0 && effectiveOutro <= intro)
            throw new InvalidDataException("片尾开始时间必须晚于片头结束时间。");
        if (bonuses.PreserveOutroBonus && effectiveOutro>0 && duration>0 && bonuses.OutroBonusMs>=duration-effectiveOutro)
            throw new InvalidDataException("片尾彩蛋长度应短于片尾。");
        var next = EpisodeTiming.Normalize(new EpisodeTiming(intro, outroPct > 0 ? 0 : outro)
        {
            TailMs=tail,
            IntroPreserveMs = bonuses.IntroPreserveMs,
            OutroBonusMs = bonuses.OutroBonusMs,
            PreserveIntroBonus = bonuses.PreserveIntroBonus,
            PreserveOutroBonus = bonuses.PreserveOutroBonus,
            SkipIntroEnabled = bonuses.SkipIntroEnabled,
            SkipOutroEnabled = bonuses.SkipOutroEnabled,
            OutroStartPercent = outroPct
        });
        var key=_timingKey;
        var db=_services.Database;
        if (key.Length==0) return;
        await db.SetSettingsAsync([(global ? EpisodeTiming.GlobalKey : key,next.Encode()),
            ("playback.skipEnabled",enabled ? "true" : "false")],CancellationToken.None);
        if (global && key!=EpisodeTiming.GlobalKey) await db.DeleteSettingAsync(key);
        if (key!=_timingKey) return;
        Timing=next;
        SkipEnabled = enabled;
        _introSkipped = _outroSkipped = false;
        TimingMessage = global ? "通用设置已保存，本节目跟随通用设置。" : "已应用到本节目各集及相同版本的其他来源。";
    }

    internal Task SetTimingFromPositionAsync(bool intro)
    {
        var seconds = _services.Player.LastSnapshot.TimeMs / 1000d;
        var updated = intro
            ? Timing with { SkipIntroEnabled = true }
            : Timing with { SkipOutroEnabled = true, OutroStartPercent = 0, TailMs=0 };
        return SaveTimingAsync(intro ? seconds : Timing.IntroEndMs / 1000d, intro ? Timing.OutroStartMs / 1000d : seconds, SkipEnabled, updated);
    }

    internal Task SetOutroFromPercentAsync(double percent)
    {
        var duration = _services.Player.LastSnapshot.LengthMs;
        if (duration <= 0) throw new InvalidDataException("当前视频尚未读取到总时长。");
        var clamped = Math.Round(Math.Clamp(percent, 0, 100), 2);
        var seconds = EpisodeTiming.OutroFromPercent(clamped, duration) / 1000d;
        return SaveTimingAsync(Timing.IntroEndMs / 1000d, seconds, SkipEnabled,
            Timing with { SkipOutroEnabled = true, OutroStartPercent = clamped });
    }

    [RelayCommand]
    private void SkipIntro()
    {
        if (Timing.IntroEndMs <= 0) return;
        _introSkipped = true;
        var transport = CurrentTransportSnapshot();
        var duration = transport.LengthMs > 0 ? transport.LengthMs : (long)DurationMs;
        var gen = SeekTransport(Timing.IntroEndMs);
        _seek.CommitSeek(Timing.IntroEndMs, duration, gen, PlaybackSeekCoordinator.NowMs(), lockWindowMs: _isLocalFile ? 2600 : 7500);
        PositionMs = Timing.IntroEndMs;
        UpdatePositionText(Timing.IntroEndMs);
        SeekPerformed?.Invoke(this, Timing.IntroEndMs);
        SaveHistory(positionMs: Timing.IntroEndMs);
    }

    [RelayCommand]
    private void SkipRepeat()
    {
        if (!CanSkipRepeat || IsCasting || !CanSeekTimeline || _seek.ActiveSeekTargetMs >= 0) return;
        var snapshot = _services.Player.LastSnapshot;
        if (snapshot.PositionPending || snapshot.State is not (VLCState.Playing or VLCState.Paused)) return;
        var target = _services.Player.GetRepeatTarget(_resolvedMedia, snapshot.TimeMs, snapshot.LengthMs);
        if (target == 0) return;
        CanSkipRepeat = false;
        BeginSeek();
        EndSeek(target);
    }

    [RelayCommand]
    private void SkipOutro() => FinishOutro();

    private void FinishOutro()
    {
        if (_outroSkipped) return;
        _outroSkipped = true;
        var transport = CurrentTransportSnapshot();
        if (Timing.PreserveOutroBonus && Timing.OutroBonusMs > 0 && transport.LengthMs > Timing.OutroBonusMs)
        {
            var bonusStart = transport.LengthMs - Timing.OutroBonusMs;
            if (transport.TimeMs >= bonusStart) return;
            var gen = SeekTransport(bonusStart);
            _seek.CommitSeek(bonusStart, transport.LengthMs, gen, PlaybackSeekCoordinator.NowMs(), lockWindowMs: _isLocalFile ? 2600 : 7500);
            PositionMs = bonusStart;
            UpdatePositionText(bonusStart);
            SeekPerformed?.Invoke(this, bonusStart);
            SaveHistory(positionMs: bonusStart);
            TimingMessage = $"已保留片尾彩蛋，从 {Format(bonusStart)} 继续播放";
            return;
        }
        if (CanNext) StepEpisode(1, automatically: true);
        else
        {
            var end = Math.Max(0, transport.LengthMs);
            SeekTransport(end);
            SaveHistory(positionMs: end);
        }
    }

    private void ApplyEpisodeTiming(long position, long duration, bool canSeek)
    {
        if (!SkipEnabled || _seek.IsDragging || !canSeek || duration <= 0) return;
        if (EpisodeTiming.ShouldTriggerIntroSkip(Timing, SkipEnabled, _introSkipped, canSeek, position, duration))
        {
            _introSkipped = true;
            var gen = SeekTransport(Timing.IntroEndMs);
            _seek.CommitSeek(Timing.IntroEndMs, duration, gen, PlaybackSeekCoordinator.NowMs(), lockWindowMs: _isLocalFile ? 2600 : 7500);
            PositionMs = Timing.IntroEndMs;
            UpdatePositionText(Timing.IntroEndMs);
            SeekPerformed?.Invoke(this, Timing.IntroEndMs);
            TimingMessage = $"已跳过片头至 {Format(Timing.IntroEndMs)}";
        }
        if (EpisodeTiming.ShouldTriggerOutroSkip(Timing, SkipEnabled, _outroSkipped, canSeek, position, duration))
            FinishOutro();
    }

    private async Task<int> ReadIntAsync(string key, int fallback, int minimum, int maximum)
    {
        var value = await _services.Database.GetSettingAsync(key);
        return int.TryParse(value, out var result) ? Math.Clamp(result, minimum, maximum) : fallback;
    }

    partial void OnVolumeChanged(int oldValue, int newValue)
    {
        if (newValue > 0) _lastAudibleVolume = Math.Min(100, newValue);
        if ((oldValue == 0) != (newValue == 0))
        {
            OnPropertyChanged(nameof(IsMuted));
            OnPropertyChanged(nameof(MuteAction));
            OnPropertyChanged(nameof(MuteShortcut));
        }
        if (_outgoingCast is { Connected: true } cast) cast.SetVolume(newValue);
        else _services.Player.SetVolume(newValue);
    }

    private double PreferredRate() =>
        double.TryParse(_services.Database.TryGetCachedSetting("speed"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var rate) && rate is >= .5 and <= 3 ? rate : 1;

    internal int SeekStepSeconds => _services.Database.TryGetCachedSetting("seek") switch
    {
        "10" => 10, "15" => 15, "30" => 30, _ => 5
    };

    internal async Task ChooseRateAsync(double rate)
    {
        if (rate is not (>= .5 and <= 3)) return;
        Rate = rate;
        if (_request is not { Kind: PlaybackKind.Vod, IsIncomingCast: false } || IsCasting) return;
        try
        {
            await _services.Database.SetSettingAsync("speed", rate.ToString("0.0#######", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) { Diagnostics.Log("保存默认倍速失败 " + ex.GetType().Name); }
    }

    internal void RefreshPlaybackSettings(IReadOnlyList<string> keys)
    {
        if (_disposed || _request is not { IsIncomingCast:false } request) return;
        var db = _services.Database;
        bool Enabled(string key) => db.TryGetCachedSetting(key) != "false";
        if (keys.Contains("playback.autoNext")) _autoNext = Enabled("playback.autoNext");
        if (keys.Contains("playback.autoSwitchLine")) _autoSwitchLine = Enabled("playback.autoSwitchLine");
        if (keys.Contains(PlaybackFeatures.AdaptiveQualityKey)) _adaptiveQuality = Enabled(PlaybackFeatures.AdaptiveQualityKey);
        if (keys.Contains(PlaybackFeatures.ClarityEnhancementKey))
            CustomClarityChanged?.Invoke(PlaybackFeatures.IsEnabled(db, PlaybackFeatures.ClarityEnhancementKey));
        if (request.Kind != PlaybackKind.Vod) return;
        if (keys.Contains("speed") && !IsCasting) Rate = PreferredRate();
        if (keys.Contains("playback.skipEnabled")) SkipEnabled = Enabled("playback.skipEnabled");
        if (_timingKey.Length != 0 && (keys.Contains(_timingKey) || keys.Contains(EpisodeTiming.GlobalKey)))
        {
            var newTiming = EpisodeTiming.Decode(db.TryGetCachedSetting(_timingKey) ?? db.TryGetCachedSetting(EpisodeTiming.GlobalKey));
            if (Timing != newTiming)
            {
                Timing = newTiming;
                _introSkipped = _outroSkipped = false;
            }
        }
    }

    partial void OnRateChanged(double value)
    {
        if (value > 0)
        {
            _services.Player.SetRate((float)value);
            RateText = $"{value:0.##}x";
        }
    }

    private async void OnTick(object? sender, object e)
    {
        if (_disposed || _services.Player.IsStopping || Interlocked.CompareExchange(ref _tickRunning, 1, 0) != 0) return;
        var tickGeneration = _loadGeneration;
        var tickToken = _loadCts.Token;
        try
        {
            var generation = _loadGeneration;
            var clockEpoch = _clockEpoch;
            var request = _request;
            if (request is null) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var snapshot = _outgoingCast is { Connected: true } cast ? cast.Snapshot() : await _services.Player.ReadSnapshotAsync(deadline.Token);
            if (!IsCurrentLoad(generation, deadline.Token) || clockEpoch != _clockEpoch ||
                !ReferenceEquals(request, _request) || _services.Player.IsStopping) return;
            var nowMs = PlaybackSeekCoordinator.NowMs();
            if (snapshot.AudioOutputUnavailable != AudioOutputUnavailable)
            {
                AudioOutputUnavailable = snapshot.AudioOutputUnavailable;
                if (AudioOutputUnavailable) QualityMessage = "音频输出暂不可用，正在仅播放画面";
                else if (QualityMessage == "音频输出暂不可用，正在仅播放画面") QualityMessage = string.Empty;
            }
            _services.Thumbnails.MainPlaybackActive = snapshot.State == VLCState.Playing;
            _services.Thumbnails.AudioPipelineUnderPressure = _services.Player.IsAudioPipelineUnderPressure;
            var mainHeight = snapshot.VideoFormat?.Height ?? _services.Player.CurrentVideoHeight;
            _services.Thumbnails.ActiveMainVideoHeight = mainHeight;
            if (mainHeight > 0 && _resolvedMedia is not null) _resolvedMedia.MainVideoHeight = mainHeight;
            if (IsCasting && snapshot.State is VLCState.Playing or VLCState.Paused &&
                _seek.ManualPaused != (snapshot.State == VLCState.Paused))
                _seek.SyncPauseIntent(snapshot.State == VLCState.Paused);
            var decision = _seek.EvaluateTick(snapshot, (long)PositionMs, nowMs, _isLocalFile);
            var positionPending = snapshot.PositionPending || _seek.ActiveSeekTargetMs >= 0;
            CanSkipRepeat = !positionPending && CanSeekTimeline && !IsCasting && !IsLivePlayback && !IsMusicMode &&
                snapshot.State is VLCState.Playing or VLCState.Paused &&
                _services.Player.GetRepeatTarget(_resolvedMedia, snapshot.TimeMs, snapshot.LengthMs) > 0;
            if (request.Kind == PlaybackKind.Vod && snapshot.LengthMs > 0)
                _lastConfirmedDurationMs = snapshot.LengthMs;
            if (request.Kind == PlaybackKind.Vod && decision.ShouldUpdatePosition && !positionPending &&
                snapshot.State is VLCState.Playing or VLCState.Paused && (snapshot.TimeMs > 0 || _lastConfirmedPositionMs == 0))
                _lastConfirmedPositionMs = snapshot.TimeMs;

            if (snapshot.AudioOnly && !IsMusicMode && !_isLive && _resolvedMedia is { } audio)
            {
                audio.IsMusic = true;
                IsMusicMode = true;
                MusicRequest = audio;
                MusicPresentationRequested?.Invoke(this, audio);
            }

            if (IsPlaying != decision.EffectivePlaying)
            {
                IsPlaying = decision.EffectivePlaying;
                PlayPauseGlyph = decision.EffectivePlaying ? "\uE769" : "\uE768";
            }
            if (snapshot.State == VLCState.Playing)
            {
                var firstPlayback = !_hasPlayedMedia;
                _hasPlayedMedia = true;
                _endHandled = false;
                if (firstPlayback) SaveHistory();
                ReadFixedVideoQuality(snapshot.VideoFormat);
                if (!_hlsCleanupShown && _services.HasCloud && _resolvedMedia is { } active &&
                    _services.Cloud.GetHlsCleanupReport(active.Url) is { } cleanup)
                {
                    _hlsCleanupShown = true;
                    var duration = cleanup.RemovedSeconds >= 1 ? $" · 跳过 {cleanup.RemovedSeconds:0.#} 秒" : string.Empty;
                    HlsCleanupNoticeRaised?.Invoke(this, $"M3U8 已净化 {cleanup.Breaks} 段插播{duration}");
                }
            }
            if (!string.IsNullOrEmpty(snapshot.MediaInfo) && MediaInfoText != snapshot.MediaInfo)
                MediaInfoText = snapshot.MediaInfo;
            if (IsBuffering != decision.ShowBuffering) IsBuffering = decision.ShowBuffering;
            if (!decision.ShowBuffering && !positionPending && snapshot.CanControlTimeline &&
                snapshot.State is VLCState.Paused or VLCState.Playing && snapshot.TimeMs > 2400 && snapshot.LengthMs > 0 &&
                nowMs >= _nextThumbnailPreparationMs && !IsMusicMode && !IsCasting && !IsLivePlayback &&
                !request.IsIncomingCast && _resolvedMedia is { } previewMedia)
            {
                _nextThumbnailPreparationMs = nowMs + 60_000;
                _ = PrepareSeekThumbnailsAsync(previewMedia, snapshot.TimeMs, snapshot.LengthMs, _loadCts.Token);
            }
            if (decision.ShowBuffering)
            {
                var nextBufText = snapshot.State == VLCState.Buffering
                    ? $"正在缓冲 {Math.Clamp(snapshot.BufferingPercent, 0, 100):0}%"
                    : (_hasPlayedMedia ? "正在缓冲网络数据…" : "正在打开媒体…");
                if (BufferingText != nextBufText) BufferingText = nextBufText;
            }

            SnapshotUpdated?.Invoke(this, IsMusicMode
                ? snapshot with { IsPlaying = decision.EffectivePlaying, TimeMs = decision.DisplayPositionMs, PositionPending = positionPending }
                : snapshot with { IsPlaying = decision.EffectivePlaying, PositionPending = positionPending });

            if (request.Kind == PlaybackKind.Vod)
            {
                CanSeekTimeline = snapshot.CanControlTimeline || positionPending && CanSeekTimeline &&
                    snapshot.State is not (VLCState.Ended or VLCState.Stopped or VLCState.Error);
                if (snapshot.LengthMs > 0 && Math.Abs(DurationMs - snapshot.LengthMs) > 1)
                {
                    DurationMs = snapshot.LengthMs;
                    var durText = Format(snapshot.LengthMs);
                    if (DurationText != durText) DurationText = durText;
                }
                if (decision.ShouldUpdatePosition)
                {
                    PositionMs = decision.DisplayPositionMs;
                    UpdatePositionText(decision.DisplayPositionMs);
                }
                if (!positionPending && _seek.ActiveSeekTargetMs < 0 && snapshot.State == VLCState.Playing &&
                    !IsMusicMode)
                    ApplyEpisodeTiming(decision.DisplayPositionMs, snapshot.LengthMs, snapshot.CanSeek);
                if (!HasTextOverlay && Math.Abs(SubtitleSpeed - 1.0) > 0.0005)
                    ApplyEffectiveSubtitleDelay(decision.DisplayPositionMs);
                if (!positionPending && !IsMusicMode && !IsCasting && !request.IsIncomingCast)
                    EvaluateAdaptiveQuality(snapshot, decision, nowMs);
            }
            else
            {
                UpdateLiveClock(snapshot, decision);
                if (_customRenderingActive && !IsCasting && !request.IsIncomingCast)
                    EvaluateAdaptiveQuality(snapshot, decision, nowMs);
            }
            if (!IsBuffering && snapshot.State is VLCState.Playing or VLCState.Paused) StatusMessage = string.Empty;
            var seekGrace = _seek.IsInSeekGracePeriod(nowMs);
            var previousAttempts = _recovery.Attempts;
            var clockStalled = _recovery.ObserveStall(snapshot, nowMs, seekGrace || _seek.ManualPaused);
            if (previousAttempts > 0 && _recovery.Attempts == 0)
            {
                _refreshedSource = false;
                _lineRecoveryAttempted = false;
            }
            if (snapshot.VideoConverterFailed && _services.Player.HasHdrSurface && !_nativeAdvancedColorFailed &&
                !IsCasting && !request.IsIncomingCast && !_seek.ManualPaused)
            {
                _nativeAdvancedColorFailed = true;
                Diagnostics.Log("原生 HDR 表面视频转换器创建失败，自动回退标准输出表面");
                await _services.Player.DisableHdrOutputAsync(deadline.Token);
                var fallback = _request.Copy();
                fallback.StartPositionMs = ResumeCurrentPositionMs();
                fallback.PreserveRequestedPosition = true;
                fallback.Notice = "原生 HDR 表面不支持当前解码格式，已切换兼容输出。";
                _ = LoadAsync(fallback);
                return;
            }
            var decoderFailed = snapshot.DecoderFailureReported && _services.Player.HardwareDecoding;
            // libvlc keeps playing in software when the hardware decoder cannot be created, but with the two
            // decoder threads of the hardware path: a 4K HEVC 10-bit stream then starves the demuxer, audio
            // blocks arrive late and the output flushes. Restart once with the software thread budget instead.
            if (snapshot.HardwareDecoderUnavailable && _services.Player.HardwareDecoding && !request.ForceSoftwareDecoding &&
                !_softwareDecodeFallbackTried && _hasPlayedMedia && snapshot.State == VLCState.Playing && !IsBuffering &&
                !seekGrace && !_seek.ManualPaused && !_seek.IsDragging && !IsCasting && !request.IsIncomingCast)
            {
                _softwareDecodeFallbackTried = true;
                Diagnostics.Log("硬件解码器不可用，改用软件解码重开当前媒体");
                var software = _request.Copy();
                software.StartPositionMs = ResumeCurrentPositionMs();
                software.PreserveRequestedPosition = true;
                software.ForceSoftwareDecoding = true;
                software.Notice = "硬件解码不可用，已切换软件解码。";
                _ = LoadAsync(software);
                return;
            }
            var remote = !_isLocalFile && !IsCasting && !request.IsIncomingCast && _resolvedMedia is { Magnet: null };
            // A terminal response on the first media GET cannot settle a resume seek.
            // Only waive its grace period for an unopened, non-refreshable VOD session.
            if (seekGrace && remote && snapshot.State is VLCState.Ended or VLCState.Error &&
                !_seek.IsDragging && !_seek.ManualPaused && OpeningRejection(request) > 0)
                seekGrace = false;
            if (snapshot.State == VLCState.Error && !seekGrace && !_seek.ManualPaused)
            {
                if (_resolvedMedia?.ColorKind is VideoColorKind.DolbyVision or VideoColorKind.DolbyVisionProfile5)
                {
                    if (!_nativeAdvancedColorFailed)
                    {
                        _nativeAdvancedColorFailed = true;
                        Diagnostics.Log($"杜比原生播放触发回退，自动切换兼容色彩路径: kind={_resolvedMedia.ColorKind}");
                        var fallback = _request.Copy();
                        fallback.StartPositionMs = ResumeCurrentPositionMs();
                        fallback.PreserveRequestedPosition = true;
                        fallback.Notice = VideoColorCompatibility.DolbyCompatNotice;
                        _ = LoadAsync(fallback);
                        return;
                    }
                    StatusMessage = VideoColorCompatibility.DolbyOnlyMessage;
                    _timer.Stop();
                    return;
                }
                if (_request.IsIncomingCast)
                {
                    StatusMessage = "投屏媒体无法播放。";
                    _timer.Stop();
                    return;
                }
                if (_resolvedMedia?.Magnet is { } magnet)
                {
                    StatusMessage = magnet.ReadFailure ?? "磁力媒体解码失败，可重新打开链接重试。";
                    _timer.Stop();
                    await _services.StopPlayerAsync();
                    return;
                }
                if (IsCasting) return;
                if (_isLocalFile)
                {
                    if (decoderFailed && !_softwareDecodeFallbackTried && !request.ForceSoftwareDecoding)
                    {
                        _softwareDecodeFallbackTried = true;
                        Diagnostics.Log("本地文件硬解失败，切换软件解码重开");
                        var software = _request.Copy();
                        software.StartPositionMs = ResumeCurrentPositionMs();
                        software.PreserveRequestedPosition = true;
                        software.ForceSoftwareDecoding = true;
                        software.Notice = "硬件解码失败，已切换软件解码。";
                        _ = LoadAsync(software);
                        return;
                    }
                    StatusMessage = "本地媒体解码失败，文件可能已损坏或编码不受支持。";
                    _timer.Stop();
                    return;
                }
                _ = RecoverPlaybackAsync(decoderFailed ? PlaybackRecoveryReason.DecoderFailure : PlaybackRecoveryReason.MediaError,
                    snapshot.MediaGeneration);
            }
            else if (snapshot.State == VLCState.Ended && !seekGrace && _recoveryRunning == 0 && !_endHandled)
            {
                if (!IsCasting && !request.IsIncomingCast &&
                    (remote && (request.Kind == PlaybackKind.Live || !_hasPlayedMedia ||
                        !_outroSkipped && PlaybackRecoveryPolicy.IsPrematureEnd(
                            Math.Max(SavedPositionMs(), snapshot.TimeMs), _lastConfirmedDurationMs)) ||
                    decoderFailed && !_hasPlayedMedia && !_isLocalFile))
                {
                    if (!_seek.ManualPaused)
                        _ = RecoverPlaybackAsync(decoderFailed && !_hasPlayedMedia
                            ? PlaybackRecoveryReason.DecoderFailure : PlaybackRecoveryReason.PrematureEnd, snapshot.MediaGeneration);
                    return;
                }
                _endHandled = true;
                if (_hasPlayedMedia && _lastConfirmedDurationMs > 0)
                    SaveHistory(positionMs: _lastConfirmedDurationMs);
                if (request.Kind == PlaybackKind.Vod && _hasPlayedMedia && !request.IsIncomingCast && LoopCurrentEpisode)
                {
                    var replay = request.Copy();
                    replay.StartPositionMs = 0;
                    replay.PreserveRequestedPosition = true;
                    _ = LoadAsync(replay);
                    return;
                }
                if (_hasPlayedMedia && CanNext && _autoNext) StepEpisode(1, automatically: true);
                else if (!_hasPlayedMedia && !_isLocalFile && _autoSwitchLine && TryNextLine()) return;
                else if (_hasPlayedMedia) StatusMessage = "播放完毕";
                else if (_isLocalFile)
                {
                    if (decoderFailed && !_softwareDecodeFallbackTried && !request.ForceSoftwareDecoding)
                    {
                        _softwareDecodeFallbackTried = true;
                        var software = _request.Copy();
                        software.StartPositionMs = ResumeCurrentPositionMs();
                        software.PreserveRequestedPosition = true;
                        software.ForceSoftwareDecoding = true;
                        software.Notice = "硬件解码失败，已切换软件解码。";
                        _ = LoadAsync(software);
                        return;
                    }
                    StatusMessage = "本地媒体无法播放，文件可能已损坏或编码不受支持。";
                    _timer.Stop();
                }
                else
                {
                    _ = RecoverPlaybackAsync(PlaybackRecoveryReason.MediaError, snapshot.MediaGeneration);
                }
            }
            else if (clockStalled && !IsCasting && !request.IsIncomingCast && (remote || (decoderFailed && !_isLocalFile)))
            {
                _ = RecoverPlaybackAsync(decoderFailed ? PlaybackRecoveryReason.DecoderFailure : PlaybackRecoveryReason.StalledClock,
                    snapshot.MediaGeneration);
            }
            // Give terminal, stalled, decoder, output-device and adaptive recovery priority.
            if (!IsCurrentLoad(generation, tickToken) || !ReferenceEquals(_request, request)) return;
            if (snapshot.AudioOutputUnavailable && snapshot.State == VLCState.Playing && snapshot.TimeMs > 0 &&
                !clockStalled && !seekGrace && !positionPending && !IsBuffering && !_seek.ManualPaused &&
                !IsCasting && !request.IsIncomingCast && !_isLive && _choosingSource is null &&
                !_seek.IsDragging && !_settingQuality && _recoveryRunning == 0 &&
                !RetryAudioOutputCommand.IsRunning && _services.Player.TakeDelayedOutput(snapshot.MediaGeneration))
            {
                Diagnostics.Log($"静音起播后音频设备已就绪，按原进度恢复一次: generation={snapshot.MediaGeneration}");
                await RetryAudioOutputCommand.ExecuteAsync(null);
                return;
            }
            var audioRepair = _audioClock.Observe(nowMs, snapshot.AudioClock,
                _hasPlayedMedia && !clockStalled && !seekGrace && !positionPending && !IsBuffering &&
                !IsCasting && !request.IsIncomingCast && _choosingSource is null &&
                PlayerService.EligibleForAudioRepair(_resolvedMedia) &&
                !_seek.ManualPaused && !_seek.IsDragging && !_settingQuality && _recoveryRunning == 0 &&
                PlayerService.EligibleForAudioRepair(snapshot), split: _resolvedMedia is { AudioTracks.Count: > 0 });
            if (audioRepair != AudioRepair.None)
            {
                await RepairAudioAsync(snapshot, audioRepair, generation, tickToken);
                return;
            }
            if (snapshot.State == VLCState.Playing)
            {
                if (snapshot.TimeMs > 0 && string.Equals(QualityMessage, "已切换兼容解码模式，正在恢复播放。", StringComparison.Ordinal))
                    QualityMessage = string.Empty;
                if (DateTime.UtcNow - _lastSaved > TimeSpan.FromSeconds(2)) SaveHistory();
            }
        }
        catch (OperationCanceledException) when (!_disposed && tickGeneration == _loadGeneration && !tickToken.IsCancellationRequested && !_services.Player.IsStopping)
        {
            BufferingText = "播放器响应较慢，正在等待解码器恢复；界面仍可操作。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log($"Player state read failed: {ex.GetType().Name}"); }
        finally { Interlocked.Exchange(ref _tickRunning, 0); }
    }

    private long? FindLowerSameResolutionBitrateCap(double budgetBytes = 0)
    {
        if (_resolvedMedia?.SameResolutionBitratesBps is not { Count: > 1 } rates) return null;
        var currentBps = _activeMaxBandwidthBps ?? (_resolvedMedia.CurrentStreamBandwidthBps > 0 ? _resolvedMedia.CurrentStreamBandwidthBps : rates[0]);
        return AdaptiveQualityLadder.LowerBitrate(rates, currentBps, budgetBytes);
    }

    private (bool CanRaise, long? NextCapBps, long NextBandwidthBps) FindHigherSameResolutionBitrateCap()
    {
        if (_activeMaxBandwidthBps is not { } cap || _resolvedMedia?.SameResolutionBitratesBps is not { Count: > 1 } rates)
            return default;
        for (var i = rates.Count - 1; i >= 0; i--)
        {
            if (rates[i] > cap * 1.10)
            {
                var isTop = i == 0;
                return (true, isTop ? null : rates[i], rates[i]);
            }
        }
        return (true, null, rates[0]);
    }

    private void EvaluateAdaptiveQuality(PlayerSnapshot snapshot, PlaybackSeekCoordinator.TickDecision decision, long nowMs)
    {
        if (nowMs - _lastAdaptiveEvaluationMs < 1000) return;
        _lastAdaptiveEvaluationMs = nowMs;
        _adaptiveController.CpuBudget.Observe(nowMs, Environment.CpuUsage.TotalTime.TotalMilliseconds,
            Environment.ProcessorCount, snapshot.State == VLCState.Playing && !_seek.ManualPaused);
        _services.Thumbnails.LimitBackgroundDecoding = _adaptiveController.CpuBudget.Busy;

        // Keep local and magnet playback completely isolated from online ABR, weak-network states,
        // and proxy cache budgets — only govern GPU frame-budget enhancement scale if custom rendering is active.
        if (_isLocalFile || _resolvedMedia?.Magnet is not null || _request?.Kind == PlaybackKind.Live)
        {
            if (_customRenderingActive)
            {
                var localFrame = CustomVideoMetrics?.Invoke() ?? default;
                var localScale = _adaptiveController.UpdateEnhancement(localFrame.FrameCostMs, localFrame.FrameBudgetMs,
                    _services.Player.IsAudioPipelineUnderPressure);
                CustomEnhancementScaleChanged?.Invoke(localScale);
            }
            _adaptiveTelemetrySummary = string.Empty;
            return;
        }

        var ladder = AdaptiveQualityLadder.Order(QualityOptions);
        var effectiveCurrent = SelectedQuality.IsSpecific ? SelectedQuality : _resolvedMedia?.ResolvedQuality;
        var lowerSameResBitrate = FindLowerSameResolutionBitrateCap();
        var (lowerOpt, lowerOptSameRes) = AdaptiveQualityLadder.FindNextLower(ladder, effectiveCurrent, _services.Player.CurrentVideoHeight);
        var hasSameResLower = lowerSameResBitrate.HasValue || (lowerOpt is not null && lowerOptSameRes && CanSelectQuality(lowerOpt));
        var hasLowerQuality = lowerOpt is not null && !lowerOptSameRes && CanSelectQuality(lowerOpt);

        var (canRaiseBitrate, _, nextHigherSameResBps) = FindHigherSameResolutionBitrateCap();
        var (higherOpt, _) = _automaticQualityIntent ? AdaptiveQualityLadder.FindNextHigher(ladder, effectiveCurrent) : default;
        var hasHigher = _automaticQualityIntent && (canRaiseBitrate || (higherOpt is not null && CanSelectQuality(higherOpt)));

        var address = _resolvedMedia?.Url;
        var telemetry = _services.HasCloud ? _services.Cloud.GetPlaybackTelemetry(address, snapshot.LengthMs) : default;
        var declaredRate = _resolvedMedia?.CurrentStreamBandwidthBps > 0 ? _resolvedMedia.CurrentStreamBandwidthBps / 8.0 : 0;
        var streamBitrateBytes = declaredRate > 0 ? declaredRate : telemetry.StreamBitrateBytesPerSec;
        var nextHigherBitrateBytes = canRaiseBitrate && nextHigherSameResBps > 0
            ? nextHigherSameResBps / 8.0
            : (higherOpt?.BandwidthBps is > 0 ? higherOpt.BandwidthBps.Value / 8.0 : 0);

        var frame = CustomVideoMetrics?.Invoke() ?? default;
        var canSwitch = _automaticQualityIntent && _adaptiveQuality && !_settingQuality && _recoveryRunning == 0 &&
            _resolvedMedia is { HasFixedVideoTrack: false } && !_seek.ManualPaused &&
            !_seek.IsInSeekGracePeriod(nowMs) && !snapshot.PositionPending &&
            !IsCasting && _request?.IsIncomingCast != true;
        var adaptive = _adaptiveController.Evaluate(new(
            telemetry.BytesPerSecond, telemetry.Stability, telemetry.BufferedSeconds,
            decision.ShowBuffering, decision.EffectivePlaying, _hasPlayedMedia,
            canSwitch, hasLowerQuality, hasHigher,
            frame.FrameCostMs, frame.FrameBudgetMs, nowMs,
            StreamBitrateBytesPerSec: streamBitrateBytes,
            NextHigherBitrateBytesPerSec: nextHigherBitrateBytes,
            HasSameResolutionLowerBitrate: hasSameResLower,
            StallEventsInWindow: decision.StallEventsInWindow,
            AverageRttMs: telemetry.AverageRttMs, PlaybackRate: snapshot.Rate,
            ThroughputStale: telemetry.ThroughputStale));

        var smartPlan = _resolvedMedia is { } resolvedMedia
            ? EvaluateSmartPlan(resolvedMedia, frame)
            : _activeSmartPlan;
        ApplySmartPlanResources(in smartPlan);

        var effectiveScale = Math.Min(adaptive.EnhancementScale, smartPlan.EnhancementScaleCap);
        if (_customRenderingActive && _services.Player.IsAudioPipelineUnderPressure)
            effectiveScale = _adaptiveController.UpdateEnhancement(0, 0, true);
        var effectiveBuffer = Math.Max(adaptive.TargetBufferSeconds, smartPlan.TargetBufferSeconds);
        var effectiveConcurrency = Math.Min(adaptive.RecommendedConcurrency, smartPlan.PreferredConcurrencyCap);

        CustomEnhancementScaleChanged?.Invoke(effectiveScale);
        if (_services.HasCloud && address != null)
            _services.Cloud.SetAdaptiveProfile(effectiveBuffer, effectiveConcurrency, declaredRate, address);

        if (telemetry.BytesPerSecond > 0 || telemetry.BufferedSeconds > 0)
        {
            var mbps = telemetry.BytesPerSecond * 8.0 / 1_000_000.0;
            _adaptiveTelemetrySummary = $"吞吐 {mbps:0.#} Mbps · 缓冲 {telemetry.BufferedSeconds:0.#}s/{effectiveBuffer:0}s · 预取 {effectiveConcurrency} · {smartPlan.SynergySummary}";
        }
        else if (!string.IsNullOrEmpty(smartPlan.SynergySummary))
        {
            _adaptiveTelemetrySummary = smartPlan.SynergySummary;
        }

        // Allow unified controller to govern BOTH discrete multi-quality streams AND loopback-proxied multi-variant HLS
        // (where LibVLC native ABR is blinded by 127.0.0.1 loopback speed!).
        var delegatedToNativeRemoteAbr = _resolvedMedia?.UsesNativeAdaptiveBitrate == true && !IsLoopbackProxyUrl(_resolvedMedia.Url);
        if (!canSwitch || delegatedToNativeRemoteAbr) return;

        if (adaptive.SuggestLowerQuality)
            _ = ApplyAdaptiveStepDownAsync(adaptive, FindLowerSameResolutionBitrateCap(adaptive.TargetBytesPerSecond), lowerOpt, lowerOptSameRes);
        else if (adaptive.SuggestRaiseQuality && !_services.Player.IsAudioPipelineUnderPressure)
            _ = ApplyAdaptiveStepUpAsync(canRaiseBitrate, higherOpt);
    }

    private async Task ApplyAdaptiveStepDownAsync(
        AdaptivePlaybackDecision decision, long? lowerSameResBitrate, QualityOption? lowerOption, bool lowerOptionSameRes)
    {
        if (_resolvedMedia?.HasFixedVideoTrack == true || _settingQuality) return;

        // Priority 1: Stepless same-resolution bitrate reduction (preserves 100% resolution & sharpness!)
        if (decision.PreferSameResolutionLowerBitrate && lowerSameResBitrate is > 0)
        {
            _adaptiveDowngradeSteps = Math.Max(_adaptiveDowngradeSteps, 1);
            var stayQuality = SelectedQuality.IsSpecific ? SelectedQuality : DefaultQualityOptions[0];
            await ApplyQualityAsync(stayQuality, refresh: false, targetMaxBandwidthBps: lowerSameResBitrate,
                automaticNotice: AdaptiveNoticeKind.BitrateLowered);
            return;
        }

        // Priority 2: Ordered ladder step-down (same-resolution lower fps/bitrate first, then 1 resolution tier down)
        if (lowerOption is null || !CanSelectQuality(lowerOption)) return;
        _adaptiveDowngradeSteps = lowerOptionSameRes ? Math.Max(_adaptiveDowngradeSteps, 1) : 2;
        var kind = lowerOptionSameRes ? AdaptiveNoticeKind.BitrateLowered : AdaptiveNoticeKind.QualityLowered;
        await ApplyQualityAsync(lowerOption, refresh: false, targetMaxBandwidthBps: null, automaticNotice: kind);
    }

    private async Task ApplyAdaptiveStepUpAsync(bool canRaiseSameResBitrate, QualityOption? higherOption)
    {
        if (_resolvedMedia?.HasFixedVideoTrack == true || _settingQuality) return;

        // Priority 1: Restore capped bitrate within the current resolution first
        if (canRaiseSameResBitrate)
        {
            _adaptiveDowngradeSteps = Math.Max(0, _adaptiveDowngradeSteps - 1);
            var (_, nextCap, _) = FindHigherSameResolutionBitrateCap();
            var stayQuality = SelectedQuality.IsSpecific ? SelectedQuality : DefaultQualityOptions[0];
            await ApplyQualityAsync(stayQuality, refresh: false, targetMaxBandwidthBps: nextCap,
                automaticNotice: AdaptiveNoticeKind.QualityRestored);
            return;
        }

        // Priority 2: Step up one tier on the ordered quality ladder
        if (higherOption is null || !CanSelectQuality(higherOption)) return;
        _adaptiveDowngradeSteps = Math.Max(0, _adaptiveDowngradeSteps - 1);
        await ApplyQualityAsync(higherOption, refresh: false, targetMaxBandwidthBps: null,
            automaticNotice: AdaptiveNoticeKind.QualityRestored);
    }

#if WINUI_PLAYBACK_QA
    internal Task ExerciseSplitRecoveryAsync(PlayerSnapshot snapshot, CancellationToken token) =>
        RepairAudioAsync(snapshot, AudioRepair.Reopen, _loadGeneration, token);
#endif

    private async Task RepairAudioAsync(PlayerSnapshot snapshot, AudioRepair action, long generation, CancellationToken token)
    {
        if (_resolvedMedia is not { } current || Interlocked.CompareExchange(ref _recoveryRunning, 1, 0) != 0) return;
        var entered = false;
        var applied = false;
        var failed = false;
        try
        {
            entered = await _loadGate.WaitAsync(0, token);
            if (!entered || !IsCurrentLoad(generation, token) || !ReferenceEquals(_resolvedMedia, current) ||
                _settingQuality || _choosingSource is not null || IsCasting || _seek.IsDragging || _seek.ManualPaused ||
                _seek.IsInSeekGracePeriod(PlaybackSeekCoordinator.NowMs())) return;
            var player = _services.Player;
            var repaired = await player.TryRepairAudioAsync(snapshot, current, action, token);
            if (repaired is null || !IsCurrentLoad(generation, token) || !ReferenceEquals(_resolvedMedia, current)) return;
            applied = true;
            var now = PlaybackSeekCoordinator.NowMs();
            _recovery.RestartClock(now);
            if (action == AudioRepair.Reopen)
            {
                _resolvedMedia = repaired;
                _endHandled = false;
                if (!_seek.IsDragging && _seek.ActiveSeekTargetMs < 0 && !_seek.IsInSeekGracePeriod(now))
                {
                    _seek.Reset(now, repaired.StartPositionMs, _seek.ManualPaused,
                        lockWindowMs: _isLocalFile ? 2600 : 9500, currentSeekGeneration: snapshot.SeekGeneration);
                    SeekPerformed?.Invoke(this, repaired.StartPositionMs);
                }
            }
            var sample = snapshot.AudioClock;
            Diagnostics.Log($"音频时钟自愈: generation={sample.Media}, action={action}, late={sample.Late}, flush={sample.Flush}, drift={sample.Drift}, split={current.AudioTracks.Count}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsCurrentLoad(generation, token)) return;
            failed = true;
            Diagnostics.Log($"音频时钟恢复未完成: action={action}, {ex.GetType().Name}");
            QualityMessage = "未能重新同步音频，可手动重新加载";
        }
        finally
        {
            if (IsCurrentLoad(generation, token)) _audioClock.Complete(PlaybackSeekCoordinator.NowMs(), action, applied, failed);
            if (entered) _loadGate.Release();
            Interlocked.Exchange(ref _recoveryRunning, 0);
        }
    }

    [RelayCommand]
    private async Task RetryAudioOutputAsync()
    {
        if (_disposed || !AudioOutputUnavailable || IsCasting || _seek.IsDragging || _resolvedMedia is not { } media) return;
        var generation = _loadGeneration;
        var token = _loadCts.Token;
        var entered = false;
        try
        {
            var player = _services.Player;
            var state = await player.WaitForOutputAsync(player.PrepareAudioOutputAsync(media), token);
            if (!IsCurrentLoad(generation, token) || !ReferenceEquals(_resolvedMedia, media)) return;
            if (AudioEndpoint.RequiresFallback(state, player.AudioOutputMode))
            {
                QualityMessage = "音频设备仍不可用";
                return;
            }
            await _loadGate.WaitAsync(token);
            entered = true;
            if (!IsCurrentLoad(generation, token) || !ReferenceEquals(_resolvedMedia, media) ||
                IsCasting || _seek.IsDragging || !player.LastSnapshot.AudioOutputUnavailable) return;
            var tracks = await player.CaptureTrackSelectionAsync(token);
            if (!IsCurrentLoad(generation, token) || !ReferenceEquals(_resolvedMedia, media) ||
                IsCasting || _seek.IsDragging || _settingQuality || _services.Player.IsStopping ||
                !player.LastSnapshot.AudioOutputUnavailable) return;
            var retry = media.Copy();
            retry.StartPositionMs = _isLive ? 0 : ResumeCurrentPositionMs();
            retry.KnownDurationMs = Math.Max(retry.KnownDurationMs, (long)DurationMs);
            retry.PreserveRequestedPosition = true;
            await RestartMediaForRecoveryAsync(retry, tracks with { Audio = null }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsCurrentLoad(generation, token)) return;
            Diagnostics.Log($"重试音频输出失败: {ex.GetType().Name}");
            QualityMessage = "音频输出未恢复，请检查设备";
        }
        finally { if (entered) _loadGate.Release(); }
    }

    private int OpeningRejection(PlaybackRequest request) =>
        !_hasPlayedMedia && _autoSwitchLine && !_isLocalFile && request.Kind == PlaybackKind.Vod &&
        !request.IsMusic && request.Item is not null && _resolvedMedia is { Magnet: null } initial &&
        _services.HasCloud ? _services.Cloud.GetOpeningFailure(initial.Url) : 0;

    private async Task RecoverPlaybackAsync(PlaybackRecoveryReason reason, long? mediaGeneration = null)
    {
        if (_request is not { } request || Interlocked.CompareExchange(ref _recoveryRunning, 1, 0) != 0) return;
        var generation = _loadGeneration;
        var token = _loadCts.Token;
        var entered = false;
        try
        {
            await _loadGate.WaitAsync(token);
            entered = true;
            if (!IsCurrentLoad(generation, token) || !ReferenceEquals(_request, request) || IsCasting || request.IsIncomingCast ||
                _seek.IsDragging || _seek.ManualPaused ||
                mediaGeneration is { } expected && _services.Player.LastSnapshot.MediaGeneration != expected)
                return;
            if (reason is PlaybackRecoveryReason.MediaError or PlaybackRecoveryReason.PrematureEnd &&
                OpeningRejection(request) is > 0 and var failure && TryNextLine())
            {
                Diagnostics.Log($"媒体首个请求返回 HTTP {failure}，切换同一集的可用线路。");
                return;
            }
            if (_recovery.IsExhausted)
            {
                StatusMessage = "当前来源多次中断，播放进度已保留。可重试或更换线路。";
                return;
            }
            if (!_recovery.TryBeginAttempt(PlaybackSeekCoordinator.NowMs())) return;
            _qualityCts?.Cancel();
            var resume = ResumeCurrentPositionMs();
            var decoderFallback = reason == PlaybackRecoveryReason.DecoderFailure && _services.Player.HardwareDecoding;
            Diagnostics.Log($"播放恢复: reason={reason}, attempt={_recovery.Attempts}, local={_isLocalFile}, resume={resume}ms");
            StatusMessage = reason switch
            {
                PlaybackRecoveryReason.StalledClock => "播放时钟已长时间停止，正在从断点续接…",
                PlaybackRecoveryReason.PrematureEnd => "远程媒体提前结束，正在从断点续接…",
                PlaybackRecoveryReason.DecoderFailure => "解码器无法继续播放，正在切换兼容模式…",
                _ => "当前媒体无法继续播放，正在尝试恢复…"
            };
            StopTimerAndSave();
            var tracks = await _services.Player.CaptureTrackSelectionAsync(token);
            if (_resolvedMedia is { Magnet: null } direct && (decoderFallback ||
                !_isLocalFile && (_recovery.Attempts == 1 || request.Item is null || _refreshedSource && _recovery.Attempts <= 3)))
            {
                var retry = direct.Copy();
                retry.StartPositionMs = resume;
                if (decoderFallback) _services.Player.HardwareDecoding = false;
                try
                {
                    await RestartMediaForRecoveryAsync(retry, tracks, token);
                    if (decoderFallback) QualityMessage = "已切换兼容解码模式，正在恢复播放。";
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Diagnostics.Log($"重开当前媒体失败: reason={reason}, error={ex.GetType().Name}");
                }
            }
            if (_isLocalFile || request.Item is null)
            {
                StatusMessage = _isLocalFile
                    ? "本地媒体无法继续播放，文件可能已损坏或编码不受支持。"
                    : "无法读取可播放的视频。请检查文件或播放地址后重试。";
                return;
            }
            if (!_refreshedSource)
            {
                _refreshedSource = true;
                var copy = request.Copy();
                copy.StartPositionMs = resume;
                copy.PreserveRequestedPosition = true;
                PlaybackRequest? refreshed = null;
                try
                {
                    var requestedQuality = _automaticQualityIntent ? QualityOptions[0] : SelectedQuality;
                    refreshed = await _services.Playback.ResolveAsync(copy, requestedQuality, GetHdrOutputAsync, token);
                    if (!await PrepareMagnetAsync(refreshed, token)) return;
                    refreshed.StartPositionMs = resume;
                    var previous = _resolvedMedia;
                    await RestartMediaForRecoveryAsync(refreshed, tracks, token);
                    if (!string.IsNullOrWhiteSpace(refreshed.Notice)) QualityMessage = refreshed.Notice;
                    ReleaseMedia(previous, refreshed);
                    DanmakuChanged?.Invoke(this, refreshed.Danmaku);
                    StatusMessage = "正在使用刷新后的媒体地址恢复播放…";
                    return;
                }
                catch (UcPlaybackRestrictionException ex) when (IsCurrentLoad(generation, token))
                {
                    StatusMessage = ex.Message;
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Diagnostics.Log($"原来源刷新失败: {ex.GetType().Name}");
                }
                finally
                {
                    if (!ReferenceEquals(_resolvedMedia, refreshed)) ReleaseMedia(refreshed, _resolvedMedia);
                }
            }
            if (!IsCurrentLoad(generation, token)) return;
            if (_autoSwitchLine && TryNextLine()) return;
            if (!NativeVodProviderRouter.AllowsAutomaticTitleSearch(request.SiteKey,
                    _services.PlayerOnly ? null : _services.Config.FindSite(request.SiteKey)))
            {
                StatusMessage = "当前来源暂时不可用，进度已保留。请稍后重试。";
                return;
            }
            // Offer the existing matches before considering a new cross-site search.
            if (!request.RecoverMissingSource && KnownSources is { Count: > 0 } matches)
            {
                StatusMessage = "当前线路无法播放。请从已匹配的片源中选择。";
                SourceRecoveryOffered?.Invoke(this, matches.Select(source => source.Item).ToArray());
                return;
            }
            StatusMessage = request.RecoverMissingSource ? "历史来源失效，正在自动获取最新资源…" : "当前来源可能失效，正在查找可用来源…";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(24));
            var candidates = await _services.SourceRecovery.FindAsync(request.Item, timeout.Token);
            if (!IsCurrentLoad(generation, token) || !ReferenceEquals(_request, request)) return;
            if (candidates.Count == 0)
            {
                StatusMessage = "暂未找到有效的新来源，原播放记录已保留。可稍后重试。";
                return;
            }
            if (request.RecoverMissingSource)
            {
                var selected = candidates.FirstOrDefault(candidate =>
                    TV.Services.Vod.SourceRecoveryService.FindEpisode(request, PlaybackParsing.ParseLines(candidate)) != null);
                if (selected is null)
                {
                    StatusMessage = "尚未找到相同分集，已保留进度。请回到详情手动选集。";
                    return;
                }
                var next = _services.SourceRecovery.Switch(request, selected);
                next.RecoverMissingSource = false;
                next.StartPositionMs = resume;
                next.PreserveRequestedPosition = true;
                QualityMessage = $"已自动切换到 {selected.SiteName}";
                _ = LoadAsync(next);
                return;
            }
            StatusMessage = "当前线路无法播放。请选择可用来源重试。";
            SourceRecoveryOffered?.Invoke(this, candidates);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrentLoad(generation, token)) StatusMessage = "恢复播放失败：" + ex.Message + "。可返回详情页更换来源。";
        }
        finally
        {
            if (entered) _loadGate.Release();
            Interlocked.Exchange(ref _recoveryRunning, 0);
        }
    }

    private async Task RestartMediaForRecoveryAsync(PlaybackRequest media, PlaybackTrackSelection tracks, CancellationToken token)
    {
        await ConfigureVideoProcessingAsync(media, token);
        var selection = tracks with { Paused = _seek.ManualPaused || tracks.Paused };
        await _services.Player.PlayAsync(media, selection, token);
        token.ThrowIfCancellationRequested();
        _resolvedMedia = media;
        _isLocalFile = Uri.TryCreate(media.Url, UriKind.Absolute, out var address) && address.IsFile;
        _endHandled = false;
        var now = PlaybackSeekCoordinator.NowMs();
        _seek.Reset(now, media.StartPositionMs, selection.Paused);
        _recovery.RestartClock(now);
        if (!media.IsMusic) SeekPerformed?.Invoke(this, media.StartPositionMs);
        _timer.Start();
    }

    private CancellationTokenSource? _choosingSource;

    internal long SourceDialogGeneration => _loadGeneration;
    internal IReadOnlyList<PlaybackSource> KnownSources =>
        _request is { Kind: PlaybackKind.Vod, IsMusic: false, IsIncomingCast: false, Sources.Count: > 1 } current &&
        !_services.PlayerOnly && !IsCasting ? current.Sources
            .Where(candidate => candidate.Item.SiteKey != current.SiteKey && _services.SourceRecovery.IsCurrent(candidate))
            .ToArray() : [];

    internal async Task SwitchKnownSourceAsync(PlaybackSource source)
    {
        if (_disposed || _request is not { } current || !KnownSources.Contains(source)) return;
        var generation = _loadGeneration;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        owner.CancelAfter(TimeSpan.FromSeconds(16));
        _services.Player.InvalidateAudioRepair();
        _choosingSource?.Cancel();
        _choosingSource = owner;
        QualityMessage = $"正在读取 {source.Site.Name} 的剧集…";
        try
        {
            var detail = await _services.SourceRecovery.ReadKnownSourceAsync(source, owner.Token);
            if (!ReferenceEquals(_choosingSource, owner) || !IsCurrentLoad(generation, owner.Token) ||
                !ReferenceEquals(_request, current) || IsCasting || _seek.IsDragging) return;
            var next = _services.SourceRecovery.Switch(current, detail);
            next.StartPositionMs = ResumeCurrentPositionMs();
            next.PreserveRequestedPosition = true;
            next.RecoverMissingSource = false;
            QualityMessage = "";
            await LoadWithIntentAsync(next, startPaused: _seek.ManualPaused);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_choosingSource, owner) && ReferenceEquals(_request, current) && !_disposed)
                QualityMessage = "读取片源超时，原播放已保留";
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_choosingSource, owner) && ReferenceEquals(_request, current) && !_disposed)
                QualityMessage = ex is InvalidDataException ? "新来源缺少可确认的分集，请回到详情选集" : "该片源暂不可用，原播放已保留";
            Diagnostics.Log($"切换已匹配片源失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_choosingSource, owner)) _choosingSource = null;
        }
    }

    internal async Task SwitchSourceAsync(VodItem source)
    {
        if (_request is null) return;
        if (KnownSources.FirstOrDefault(candidate => ReferenceEquals(candidate.Item, source)) is { } known)
        {
            await SwitchKnownSourceAsync(known);
            return;
        }
        if (IsCasting || _seek.IsDragging) return;
        var next = _services.SourceRecovery.Switch(_request, source);
        next.StartPositionMs = ResumeCurrentPositionMs();
        next.PreserveRequestedPosition = true;
        next.RecoverMissingSource = false;
        await LoadAsync(next);
    }

    public void BeginSeek()
    {
        _services.Player.InvalidateAudioRepair();
        _seek.BeginDrag();
    }

    public void PreviewSeek(double value)
    {
        var clamped = Math.Max(0, (long)value);
        UpdatePositionText(clamped);
    }

    internal void CancelSeek()
    {
        _services.Player.InvalidateAudioRepair();
        _seek.CancelDrag();
        UpdatePositionText((long)PositionMs);
    }

    public void EndSeek(double value)
    {
        if (_usingArchiveClock)
        {
            _seek.Reset(PlaybackSeekCoordinator.NowMs());
            _ = SeekArchiveAsync(value);
            return;
        }
        var transport = CurrentTransportSnapshot();
        if (!CanSeekTimeline)
        {
            CancelSeek();
            return;
        }
        var duration = transport.LengthMs > 0 ? transport.LengthMs : (long)DurationMs;
        var target = duration > 0 ? Math.Clamp((long)value, 0, duration) : Math.Max(0, (long)value);
        var gen = SeekTransport(target);
        _seek.CommitSeek(target, duration, gen, PlaybackSeekCoordinator.NowMs(), lockWindowMs: _isLocalFile ? 2600 : 7500);
        PositionMs = target;
        UpdatePositionText(target);
        SeekPerformed?.Invoke(this, target);
        SaveHistory(positionMs: target);
    }

    private void UpdatePositionText(long milliseconds)
    {
        var formatted = Format(milliseconds);
        if (!string.Equals(PositionText, formatted, StringComparison.Ordinal))
            PositionText = formatted;
    }

    private bool TryNextLine()
    {
        if (_lineRecoveryAttempted || SelectedLine is null || _request is null) return false;
        _lineRecoveryAttempted = true;
        var index = Lines.IndexOf(SelectedLine);
        if (index < 0 || index + 1 >= Lines.Count) return false;
        for (var nextIndex = index + 1; nextIndex < Lines.Count; nextIndex++)
        {
            var line = Lines[nextIndex];
            var episodeIndex = WatchedEpisode.EquivalentEpisode(_request, line);
            if (episodeIndex < 0 && _request.Kind == PlaybackKind.Live) episodeIndex = _request.EpisodeIndex;
            if (line.Episodes.ElementAtOrDefault(episodeIndex) is not { } episode) continue;
            QualityMessage = "正在从下一线路恢复当前剧集";
            PlaySelection(nextIndex, episodeIndex, line, episode, ResumeCurrentPositionMs(), preserveStart: true);
            return true;
        }
        return false;
    }

    internal EpisodeOrderTarget? OrderTarget { get; private set; }
    internal EpisodeOrder? PlaylistOrder { get; private set; }
    private void OrderChanged(string key) => _dispatcher.TryEnqueue(() =>
    {
        if (!_disposed && OrderTarget?.Work==key) UpdateNavigationState();
    });

    private void UpdateNavigationState()
    {
        var item=_request;
        var line=SelectedLine;
        OrderTarget=null;
        if (item is { Kind:PlaybackKind.Vod } && line is { Episodes.Count:>1 })
        {
            var digest=item.LinkedSiteDigest ?? item.Item?.LinkedSiteDigest;
            if (digest==null && !_services.PlayerOnly && _services.Config.FindSite(item.SiteKey) is { } site)
                digest=Services.Link.LinkIdentity.Digest(site);
            OrderTarget=EpisodeOrderTarget.Create(digest,item.SiteKey,item.VodId,Lines,line);
        }
        PlaylistOrder=OrderTarget?.Read(_services.Database);
        var position=item==null ? -1 : PlaylistOrder?.Position(item.EpisodeIndex) ?? item.EpisodeIndex;
        CanNext = line is not null && position>=0 && position < line.Episodes.Count-1;
        CanPrevious = line is not null && position>0;
        OnPropertyChanged(nameof(PlaylistOrder));
    }

    private void StopTimerAndSave()
    {
        _clockEpoch++;
        _timer.Stop();
        SaveHistory();
    }

    private void SaveHistory(long? positionMs = null)
    {
        if (_request is not { IsIncomingCast: false } request || !_hasPlayedMedia && positionMs is null) return;
        _lastSaved = DateTime.UtcNow;
        if (positionMs is { } requested) _lastConfirmedPositionMs = Math.Max(0, requested);
        _historyWriter.Queue(request, positionMs is null ? SavedPositionMs() : _lastConfirmedPositionMs,
            _lastConfirmedDurationMs, _loadGeneration);
    }

    private long SavedPositionMs() => _seek.ActiveSeekTargetMs >= 0 ? _seek.ActiveSeekTargetMs : _lastConfirmedPositionMs;

    private long ResumeCurrentPositionMs() => _request?.Kind == PlaybackKind.Vod
        ? HistoryEntry.ResumePosition(SavedPositionMs(), _lastConfirmedDurationMs) : 0;

    /// <summary>
    /// Synchronously persists the active playback position on minimize-to-tray, unhandled exception, or abrupt process exit.
    /// </summary>
    internal void FlushHistoryOnExit()
    {
        try
        {
            if (_request is { IsIncomingCast: false } request && (_hasPlayedMedia || PositionMs > 0))
            {
                _historyWriter.Queue(request, SavedPositionMs(), _lastConfirmedDurationMs, _loadGeneration);
            }
            _historyWriter.FlushSynchronously(TimeSpan.FromMilliseconds(1200));
            _services.Database.CheckpointWalSynchronously();
        }
        catch (Exception) { }
    }

    private void OnCloudAuthenticationRequired(object? sender, CloudProviderKind provider)
    {
        var generation = Interlocked.Read(ref _loadGeneration);
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || generation != Interlocked.Read(ref _loadGeneration)) return;
            if (_request is not { } request) return;
            // A released proxy session can report an old provider after the user has
            // switched media. Only surface the login prompt when the active request
            // (or its resolved media) actually targets the failing provider.
            if (!RequestUsesCloudProvider(request, provider) &&
                !(_resolvedMedia is { } resolved && RequestUsesCloudProvider(resolved, provider)))
                return;
            RequiredLoginProvider = provider;
            StatusMessage = $"{CloudAccountInfo.DisplayName(provider)}登录已过期，重新登录后将继续播放。";
        });
    }

    private static bool RequestUsesCloudProvider(PlaybackRequest request, CloudProviderKind provider)
    {
        if (TryParseCloudProvider(request.Item?.CloudProvider, out var advertised))
            return advertised == provider;
        if (TryResolveCloudProvider(request.Url, out var direct))
            return direct == provider;
        // The resolver replaces cloud:// with the loopback media proxy URL; the
        // playlist lines still carry the original cloud address of this episode.
        return request.Lines.ElementAtOrDefault(request.LineIndex)?.Episodes
                   .ElementAtOrDefault(request.EpisodeIndex)?.Url is { } episodeUrl &&
               TryResolveCloudProvider(episodeUrl, out var episodeProvider) && episodeProvider == provider;
    }

    private static bool TryResolveCloudProvider(string? value, out CloudProviderKind provider)
    {
        if (CloudShareLink.TryParse(value ?? string.Empty, out var share))
        {
            provider = share.Provider;
            return true;
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme.Equals("cloud", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<CloudProviderKind>(uri.Host, true, out provider) && Enum.IsDefined(provider))
            return true;
        provider = default;
        return false;
    }

    private static bool TryParseCloudProvider(string? value, out CloudProviderKind provider)
    {
        provider = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        // Spider routes advertise providers as csp_Quark / csp_UC / csp_Ali.
        if (value.Contains("Quark", StringComparison.OrdinalIgnoreCase)) { provider = CloudProviderKind.Quark; return true; }
        if (value.Contains("Baidu", StringComparison.OrdinalIgnoreCase)) { provider = CloudProviderKind.Baidu; return true; }
        if (value.Contains("Ali", StringComparison.OrdinalIgnoreCase)) { provider = CloudProviderKind.Ali; return true; }
        if (value.Contains("UC", StringComparison.OrdinalIgnoreCase)) { provider = CloudProviderKind.UC; return true; }
        return Enum.TryParse(value, true, out provider) && Enum.IsDefined(provider);
    }

    private static string Format(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }
}
