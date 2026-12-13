using VLCState = LibVLCSharp.Shared.VLCState;
using Microsoft.UI.Dispatching;
using TV.Models;
using TV.Services.Persistence;
using TV.Services.Playback;
using Windows.Foundation;
using Windows.Media.Casting;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI.Popups;

namespace TV.Services.Casting;

internal sealed class OutgoingCast(DispatcherQueue dispatcher, Func<PlaybackRequest, PlaybackRequest>? prepareMedia = null,
    Action<string?>? releaseMedia = null) : IAsyncDisposable
{
    private CastingDevicePicker? _picker;
    private CastingConnection? _connection;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private string? _stagedFile;
    private string? _ownedProxyAddress;
    private long _pendingPosition;
    private long _seekGeneration;
    private bool _ended;
    private bool _started;

    public bool Connected => _started && _connection is not null;
    public string DeviceName => _connection?.Device.FriendlyName ?? "";
    public event Action<CastingDevice>? Selected;
    public event Action? Dismissed;
    public event Action? Disconnected;

    public void ShowPicker(nint window, Rect anchor, bool music)
    {
        HidePicker();
        var picker = new CastingDevicePicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, window);
        picker.Filter.SupportsAudio = music;
        picker.Filter.SupportsVideo = !music;
        picker.CastingDeviceSelected += OnSelected;
        picker.CastingDevicePickerDismissed += OnDismissed;
        _picker = picker;
        picker.Show(anchor, Placement.Above);
    }

    public void HidePicker()
    {
        if (_picker is not { } picker) return;
        _picker = null;
        picker.CastingDeviceSelected -= OnSelected;
        picker.CastingDevicePickerDismissed -= OnDismissed;
        picker.Hide();
    }

    private void OnSelected(CastingDevicePicker sender, CastingDeviceSelectedEventArgs args) => dispatcher.TryEnqueue(() =>
    {
        if (_picker == sender) Selected?.Invoke(args.SelectedCastingDevice);
    });

    private void OnDismissed(CastingDevicePicker sender, object args) => dispatcher.TryEnqueue(() =>
    {
        if (_picker == sender) Dismissed?.Invoke();
    });

    public async Task StartAsync(CastingDevice device, PlaybackRequest media, long position, int volume, bool paused,
        IProgress<double> progress, CancellationToken token)
    {
        HidePicker();
        try
        {
            var player = new MediaPlayer { AutoPlay = false, Volume = Math.Clamp(volume, 0, 100) / 100d };
            player.CommandManager.IsEnabled = false;
            player.MediaOpened += OnOpened;
            player.MediaEnded += OnEnded;
            player.MediaFailed += OnMediaFailed;
            _player = player;
            await ReplaceMediaAsync(media, position, progress, token);
            token.ThrowIfCancellationRequested();
            var connection = device.CreateCastingConnection();
            _connection = connection;
            connection.StateChanged += OnStateChanged;
            connection.ErrorOccurred += OnError;
            var result = await connection.RequestStartCastingAsync(player.GetAsCastingSource()).AsTask(token);
            if (result != CastingConnectionErrorStatus.Succeeded)
                throw new InvalidOperationException("设备未接受投送，请检查网络或媒体格式。");
            _started = true;
            if (!paused) player.Play();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task FollowAsync(PlaybackRequest media, long position, int volume, IProgress<double> progress, CancellationToken token)
    {
        if (!Connected || _player is not { } player || _connection is not { } connection)
            throw new InvalidOperationException("投送设备已断开。");
        player.Pause();
        player.Volume = Math.Clamp(volume, 0, 100) / 100d;
        await ReplaceMediaAsync(media, position, progress, token);
        token.ThrowIfCancellationRequested();
        if (connection != _connection) throw new InvalidOperationException("投送设备已断开。");
        var result = await connection.RequestStartCastingAsync(player.GetAsCastingSource()).AsTask(token);
        if (result != CastingConnectionErrorStatus.Succeeded)
            throw new InvalidOperationException("设备未接受新视频。");
        player.Play();
    }

    private async Task ReplaceMediaAsync(PlaybackRequest media, long position, IProgress<double> progress, CancellationToken token)
    {
        if (_player is not { } player) throw new InvalidOperationException("投送已经结束。");
        string? ownedProxy = null;
        string? staged = null;
        MediaSource? source = null;
        try
        {
            if (media.Headers.Keys.Any(key => key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("当前媒体需要登录凭据，无法分享给其他设备。");
            var prepared = prepareMedia?.Invoke(media) ?? media;
            if (prepared.Url != media.Url) ownedProxy = prepared.Url;
            var address = new Uri(prepared.Url);
            if (prepared.Headers.Keys.Any(key => key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("当前媒体需要登录凭据，无法分享给其他设备。");
            if (prepared.Magnet is { } magnet)
            {
                var directory = Path.Combine(AppPaths.Root, "cache", "outgoing-cast");
                Directory.CreateDirectory(directory);
                staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(magnet.FileName));
                await magnet.SaveSelectedFileAsync(staged, progress, token);
                address = new Uri(staged);
            }
            if (address.IsFile)
            {
                var file = await StorageFile.GetFileFromPathAsync(address.LocalPath).AsTask(token);
                source = MediaSource.CreateFromStorageFile(file);
            }
            else if (address.Scheme is "http" or "https") source = MediaSource.CreateFromUri(address);
            else throw new NotSupportedException("该媒体协议无法交给 Windows 投送。");
            token.ThrowIfCancellationRequested();
            if (player != _player) throw new OperationCanceledException(token);
            var previous = _source;
            var previousFile = _stagedFile;
            var previousProxy = _ownedProxyAddress;
            _pendingPosition = position;
            _ended = false;
            player.Source = source;
            _source = source;
            _stagedFile = staged;
            _ownedProxyAddress = ownedProxy;
            source = null;
            staged = null;
            ownedProxy = null;
            previous?.Dispose();
            DeleteStage(previousFile);
            releaseMedia?.Invoke(previousProxy);
        }
        finally
        {
            source?.Dispose();
            DeleteStage(staged);
            releaseMedia?.Invoke(ownedProxy);
        }
    }

    public void SetVolume(int volume)
    {
        if (_player is { } player) player.Volume = Math.Clamp(volume, 0, 100) / 100d;
    }

    public void SetPaused(bool paused)
    {
        if (_player is not { } player) return;
        if (paused) player.Pause();
        else player.Play();
    }

    public long Seek(long milliseconds)
    {
        if (_player?.PlaybackSession is { CanSeek: true } session)
        {
            var maxMs = Math.Max(0d, session.NaturalDuration.TotalMilliseconds);
            var targetMs = maxMs > 0 ? Math.Clamp(milliseconds, 0, maxMs) : Math.Max(0, milliseconds);
            session.Position = TimeSpan.FromMilliseconds(targetMs);
            _ended = false;
        }
        else _pendingPosition = milliseconds;
        return ++_seekGeneration;
    }

    public PlayerSnapshot Snapshot()
    {
        var session = _player!.PlaybackSession;
        var state = _ended ? VLCState.Ended : session.PlaybackState switch
        {
            MediaPlaybackState.Playing => VLCState.Playing,
            MediaPlaybackState.Paused => VLCState.Paused,
            MediaPlaybackState.Buffering => VLCState.Buffering,
            _ => VLCState.Opening
        };
        return new(state, state == VLCState.Playing, (long)session.Position.TotalMilliseconds,
            session.CanSeek ? (long)session.NaturalDuration.TotalMilliseconds : 0, session.CanSeek,
            (float)(session.BufferingProgress * 100), [], [], -1, -1, null, 1,
            System.Diagnostics.Stopwatch.GetTimestamp(), SeekGeneration: _seekGeneration);
    }

    private void OnOpened(MediaPlayer sender, object args) => dispatcher.TryEnqueue(() =>
    {
        if (sender != _player || _pendingPosition <= 0) return;
        var position = _pendingPosition;
        _pendingPosition = 0;
        Seek(position);
    });

    private void OnEnded(MediaPlayer sender, object args) => dispatcher.TryEnqueue(() =>
    {
        if (sender == _player) _ended = true;
    });

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => dispatcher.TryEnqueue(() =>
    {
        if (sender == _player && Connected) Disconnected?.Invoke();
    });

    private void OnStateChanged(CastingConnection sender, object args) => dispatcher.TryEnqueue(() =>
    {
        if (sender == _connection && Connected && sender.State == CastingConnectionState.Disconnected) Disconnected?.Invoke();
    });

    private void OnError(CastingConnection sender, CastingConnectionErrorOccurredEventArgs args) => dispatcher.TryEnqueue(() =>
    {
        if (sender == _connection && Connected) Disconnected?.Invoke();
    });

    public async ValueTask DisposeAsync()
    {
        HidePicker();
        _started = false;
        var connection = _connection;
        _connection = null;
        if (connection is not null)
        {
            connection.StateChanged -= OnStateChanged;
            connection.ErrorOccurred -= OnError;
            try { await connection.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) { Diagnostics.Log($"结束 Windows 投送失败 ({ex.GetType().Name})"); }
            finally { connection.Dispose(); }
        }
        if (_player is { } player)
        {
            _player = null;
            player.MediaOpened -= OnOpened;
            player.MediaEnded -= OnEnded;
            player.MediaFailed -= OnMediaFailed;
            player.Dispose();
        }
        _source?.Dispose();
        _source = null;
        releaseMedia?.Invoke(_ownedProxyAddress);
        _ownedProxyAddress = null;
        DeleteStage(_stagedFile);
        _stagedFile = null;
    }

    private static void DeleteStage(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Diagnostics.Log($"投送缓存清理失败 ({ex.GetType().Name})"); }
    }
}
