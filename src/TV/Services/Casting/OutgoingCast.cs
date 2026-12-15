using VLCState = LibVLCSharp.Shared.VLCState;
using Microsoft.UI.Dispatching;
using TV.Models;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Services.Http;
using Windows.Media.Casting;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace TV.Services.Casting;

internal sealed class OutgoingCast(DispatcherQueue dispatcher, Func<PlaybackRequest, PlaybackRequest>? prepareMedia = null,
    Action<string?>? releaseMedia = null) : IPlaybackCast
{
    private CastingConnection? _connection;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private string? _stagedFile;
    private string? _ownedProxyAddress;
    private long _pendingPosition;
    private long _seekGeneration;
    private bool _ended, _disconnecting, _disposed, _openingFailed;
    private CancellationTokenSource? _opening;
    private PlayerSnapshot? _lastSnapshot;
    private bool _started;
    private string _deviceName = "";

    public bool Connected => _started && _connection is not null;
    public string DeviceName => _deviceName;
    public event Action? Disconnected;

    public async Task StartAsync(CastingDevice device, PlaybackRequest media, long position, int volume, bool paused,
        IProgress<double> progress, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var player = _player = new MediaPlayer { AutoPlay = false };
            player.CommandManager.IsEnabled = false;
            player.MediaOpened += OnOpened;
            player.MediaEnded += OnEnded;
            player.MediaFailed += OnMediaFailed;
            _deviceName = device.FriendlyName;
            var connection = _connection = device.CreateCastingConnection();
            connection.StateChanged += OnStateChanged;
            connection.ErrorOccurred += OnError;
            await SendAsync(media, position, volume, paused, progress, token);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public Task FollowAsync(PlaybackRequest media, long position, int volume, IProgress<double> progress, CancellationToken token) =>
        SendAsync(media, position, volume, false, progress, token);

    private async Task SendAsync(PlaybackRequest media, long position, int volume, bool paused,
        IProgress<double> progress, CancellationToken token)
    {
        if (_disconnecting || _player is not { } player || _connection is not { } connection)
            throw new InvalidOperationException("投送设备已断开。");
        if (_opening != null) throw new InvalidOperationException("正在投送其他内容。");
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
        _opening = opening;
        try
        {
            opening.Token.ThrowIfCancellationRequested();
            if (_started) player.Pause();
            player.Volume = Math.Clamp(volume, 0, 100) / 100d;
            await ReplaceMediaAsync(media, position, progress, opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            // Cancel the underlying WinRT operation too. A timeout must not let a
            // previous receiver start playing after a different device is selected.
            opening.CancelAfter(TimeSpan.FromSeconds(18));
            var result = await connection.RequestStartCastingAsync(player.GetAsCastingSource())
                .AsTask(opening.Token).WaitAsync(opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            if (player != _player || connection != _connection) throw new OperationCanceledException(token);
            if (result != CastingConnectionErrorStatus.Succeeded ||
                connection.State is CastingConnectionState.Disconnected or CastingConnectionState.Disconnecting)
                throw new InvalidOperationException("设备未接受投送，请检查网络或媒体格式。");
            _started = true;
            if (!paused) player.Play();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && _opening == opening)
        {
            if (_openingFailed) throw new NotSupportedException("设备无法播放此媒体，请切换线路或格式。");
            throw new TimeoutException();
        }
        finally
        {
            if (_opening == opening) _opening = null;
            _openingFailed = false;
        }
    }

    private async Task ReplaceMediaAsync(PlaybackRequest media, long position, IProgress<double> progress, CancellationToken token)
    {
        if (_player is not { } player) throw new InvalidOperationException("投送已经结束。");
        string? ownedProxy = null;
        string? staged = null;
        MediaSource? source = null;
        try
        {
            if (media.IsIncomingCast) throw new NotSupportedException("接收中的媒体不能再次投送。");
            if (MediaRequestHeaders.MayContainCredentials(media.Headers))
                throw new NotSupportedException("当前媒体需要登录凭据，无法分享给其他设备。");
            var prepared = prepareMedia?.Invoke(media) ?? media;
            if (prepared.Url != media.Url) ownedProxy = prepared.Url;
            var address = new Uri(prepared.Url);
            if (MediaRequestHeaders.MayContainCredentials(prepared.Headers))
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
            _lastSnapshot = null;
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
        if (_disconnecting || _player is not { } player) return;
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
            _pendingPosition = 0;
        }
        else _pendingPosition = milliseconds;
        return ++_seekGeneration;
    }

    public PlayerSnapshot Snapshot()
    {
        if (!_disconnecting)
        {
            try { return _lastSnapshot = ReadSnapshot(); }
            catch (Exception ex)
            {
                Diagnostics.Log($"读取 Windows 投送状态失败 (0x{ex.HResult:X8})");
                FailOrDisconnect();
            }
        }
        return _lastSnapshot is { } last
            ? last with { State = VLCState.Paused, IsPlaying = false }
            : new(VLCState.Paused, false, _pendingPosition, 0, false, 0, [], [], -1, -1, null, 1);
    }

    private PlayerSnapshot ReadSnapshot()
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
        if (sender == _player) FailOrDisconnect();
    });

    private void OnStateChanged(CastingConnection sender, object args) => dispatcher.TryEnqueue(() =>
    {
        if (sender == _connection && _started && sender.State == CastingConnectionState.Disconnected) FailOrDisconnect();
    });

    private void OnError(CastingConnection sender, CastingConnectionErrorOccurredEventArgs args) => dispatcher.TryEnqueue(() =>
    {
        if (sender == _connection) FailOrDisconnect();
    });

    private void FailOrDisconnect()
    {
        if (_opening is { } pending)
        {
            _openingFailed = true;
            pending.Cancel();
            return;
        }
        if (!Connected || _disconnecting) return;
        _disconnecting = true;
        PauseBeforeDisconnect();
        Disconnected?.Invoke();
    }

    private void PauseBeforeDisconnect()
    {
        // Releasing the remote endpoint can reroute the Windows player to the PC.
        try { _player?.Pause(); }
        catch (Exception ex) { Diagnostics.Log($"暂停 Windows 投送失败 (0x{ex.HResult:X8})"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _started = false;
        var pending = _opening;
        _opening = null;
        pending?.Cancel();
        var connection = _connection;
        _connection = null;
        PauseBeforeDisconnect();
        var player = _player;
        _player = null;
        try
        {
            if (connection is not null)
            {
                connection.StateChanged -= OnStateChanged;
                connection.ErrorOccurred -= OnError;
                using var end = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await connection.DisconnectAsync().AsTask(end.Token).WaitAsync(end.Token);
            }
        }
        catch (Exception ex) { Diagnostics.Log($"结束 Windows 投送失败 ({ex.GetType().Name})"); }
        finally
        {
            if (player != null)
            {
                player.MediaOpened -= OnOpened;
                player.MediaEnded -= OnEnded;
                player.MediaFailed -= OnMediaFailed;
                player.Dispose();
            }
            connection?.Dispose();
            _source?.Dispose();
            _source = null;
            releaseMedia?.Invoke(_ownedProxyAddress);
            _ownedProxyAddress = null;
            DeleteStage(_stagedFile);
            _stagedFile = null;
        }
    }

    private static void DeleteStage(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Diagnostics.Log($"投送缓存清理失败 ({ex.GetType().Name})"); }
    }
}
