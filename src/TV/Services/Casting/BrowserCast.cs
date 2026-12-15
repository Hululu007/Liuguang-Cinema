using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TV.Models;
using TV.Services.Playback;
using VLCState = LibVLCSharp.Shared.VLCState;

namespace TV.Services.Casting;

// Created only after the user chooses QR casting. A single paired peer can read
// the active item. It cannot browse files or control the desktop's local player.
internal sealed class BrowserCast(Func<PlaybackRequest, PairedMedia> prepare,
    Func<PlayerSnapshot>? localPlayback = null) : IPlaybackCast
{
    private static readonly Lazy<string> Page = new(() =>
    {
        using var stream = typeof(BrowserCast).Assembly.GetManifestResourceStream("TV.Cast.Receiver.html")
            ?? throw new InvalidOperationException("投屏页面未安装。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _end = new();
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private TaskCompletionSource _ready = NewWaiter();
    private readonly TaskCompletionSource _closedOutput = NewWaiter();
    private PairedMedia? _media;
    private WebApplication? _host;
    private Task<Uri>? _startup;
    private CastInterface? _network;
    private Uri? _origin;
    private IPAddress? _peer;
    private bool _online, _paired, _finished, _disconnecting, _paused;
    private long _lease, _position, _duration, _sampled, _version, _sequence, _seek, _pause, _level, _peerSession;
    private long _seekGeneration;
    private string _device = "浏览器";
    private int _volume;
    private float _rate = 1;
    private VLCState _state = VLCState.Opening;
    private bool _seekable;
    private int _disposed;
    private static TaskCompletionSource NewWaiter() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Connected { get { lock (_gate) return _paired && !_finished; } }
    public string DeviceName
    {
        get { lock (_gate) return _paired && !_online && !_disconnecting ? $"{_device} · 正在重连" : _device; }
    }
    public event Action? Disconnected;
    internal event Action<string>? DeviceChanged;

    internal async Task StartAsync(CastInterface network, PlaybackRequest item, long position, int volume, bool paused,
        Func<Uri, Task> onListening, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _network = network;
        var wait = ReplaceItem(item, position, volume, paused);
        Task<Uri> startup;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            if (_startup != null) throw new InvalidOperationException("此配对已经启动。");
            startup = _startup = Task.Run(() => ListenAsync(network, token), token);
        }
        // Keep the UI synchronization context for the QR image. Kestrel and
        // configuration providers are built on a worker, never in a click handler.
        var origin = await startup;
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            _lease = Environment.TickCount64 + 120_000;
            Volatile.Write(ref _origin, origin);
        }
        // The fragment never appears in the HTTP path or request logs.
        await onListening(new UriBuilder(origin) { Fragment = _secret }.Uri);
        await wait.WaitAsync(TimeSpan.FromMinutes(2), token).ConfigureAwait(false);
    }

    private async Task<Uri> ListenAsync(CastInterface network, CancellationToken external)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(external, _end.Token);
        var token = startup.Token;
        token.ThrowIfCancellationRequested();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(BrowserCast).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(network.Address, 0);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 24;
            options.Limits.MaxConcurrentUpgradedConnections = 1;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
        });
        var host = _host = builder.Build();
        host.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        host.Run(RespondAsync);
        await host.StartAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new Uri(host.Urls.Single());
    }

    public async Task FollowAsync(PlaybackRequest media, long position, int volume, IProgress<double> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Connected) throw new InvalidOperationException("接收设备已断开。");
        await ReplaceItem(media, position, volume, false).WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
    }

    private Task ReplaceItem(PlaybackRequest item, long position, int volume, bool paused)
    {
        var next = prepare(item);
        PairedMedia? previous;
        Task wait;
        lock (_gate)
        {
            if (_finished)
            {
                next.Dispose();
                throw new ObjectDisposedException(nameof(BrowserCast));
            }
            previous = _media;
            _media = next;
            _ready.TrySetCanceled();
            _ready = NewWaiter();
            wait = _ready.Task;
            _position = Math.Max(0, position);
            _sampled = Environment.TickCount64;
            _duration = 0;
            _seekable = false;
            _volume = Math.Clamp(volume, 0, 100);
            _paused = paused;
            _state = VLCState.Opening;
            _rate = 1;
            _version++;
            _seek = _pause = _level = ++_sequence;
            _seekGeneration = 0;
        }
        previous?.Dispose();
        _changes.Writer.TryWrite(true);
        return wait;
    }

    private async Task RespondAsync(HttpContext context)
    {
        var request = context.Request;
        var peer = context.Connection.RemoteIpAddress;
        var origin = Volatile.Read(ref _origin);
        var network = _network;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        if (network == null || origin == null || peer == null || !network.Address.Equals(context.Connection.LocalIpAddress) ||
            !network.Contains(peer) ||
            request.Host.Value != origin.Authority || request.QueryString.HasValue ||
            request.Headers.Origin.Count > 0 && request.Headers.Origin.ToString() != origin.GetLeftPart(UriPartial.Authority))
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (HttpMethods.IsGet(request.Method) && request.Path == "/")
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; " +
                $"connect-src ws://{origin.Authority}; media-src 'self'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'";
            await context.Response.WriteAsync(Page.Value, context.RequestAborted).ConfigureAwait(false);
            return;
        }
        if (request.Path == "/connect" && context.WebSockets.IsWebSocketRequest)
        {
            await PairAsync(context, peer).ConfigureAwait(false);
            return;
        }
        PairedMedia? current;
        lock (_gate) current = !_finished && _online && peer.Equals(_peer) ? _media : null;
        if (current == null || !(HttpMethods.IsHead(request.Method) || HttpMethods.IsGet(request.Method)))
        {
            context.Response.StatusCode = 404;
            return;
        }
        try { await current.ServeAsync(context).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = 502;
        }
    }

    private async Task PairAsync(HttpContext context, IPAddress peer)
    {
        var protocols = context.WebSockets.WebSocketRequestedProtocols;
        if (context.Request.Headers.Origin.Count != 1 || protocols.Count != 1 ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(protocols[0]), Encoding.ASCII.GetBytes("tv-" + _secret)))
        {
            context.Response.StatusCode = 403;
            return;
        }
        long session;
        lock (_gate)
        {
            if (_finished || _disconnecting || _online || _peer != null && !peer.Equals(_peer) || !_paired && Environment.TickCount64 > _lease)
            {
                context.Response.StatusCode = 409;
                return;
            }
            SyncHandoff(false);
            _peer = peer;
            _online = true;
            session = ++_peerSession;
        }

        var explicitEnd = false;
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(protocols[0]).ConfigureAwait(false);
            using var link = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _end.Token);
            _changes.Writer.TryWrite(true);
            var send = SendChangesAsync(socket, link.Token);
            var receive = ReceiveAsync(socket, link.Token);
            var first = await Task.WhenAny(send, receive).ConfigureAwait(false);
            if (first == send && send.IsCompletedSuccessfully)
            {
                // Canceling the read immediately can abort the TCP stream before
                // the end notice leaves Kestrel. Dispose bounds this wait, even
                // if the network goes away before the browser acknowledges.
                await ((Task)receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            await link.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(send, receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            explicitEnd = receive.IsCompletedSuccessfully && receive.Result;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            bool paired;
            lock (_gate)
            {
                _online = false;
                paired = _paired && !_finished;
                if (_finished) _closedOutput.TrySetResult();
                if (paired && !explicitEnd)
                {
                    _position = EstimatePosition();
                    _state = VLCState.Buffering;
                }
            }
            if (explicitEnd) SignalEnd(session, expired: false);
            else if (paired)
            {
                DeviceChanged?.Invoke("正在重新连接…");
                _ = ExpirePeerAsync(session);
            }
        }
    }

    private async Task ExpirePeerAsync(long session)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), _end.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
        SignalEnd(session, expired: true);
    }

    private void SignalEnd(long session, bool expired)
    {
        lock (_gate)
        {
            if (_online || session != _peerSession || _finished || _disconnecting) return;
            _disconnecting = true;
            // A phone losing Wi-Fi must never turn on desktop audio unexpectedly.
            if (expired) { _paused = true; _state = VLCState.Paused; }
            if (!_ready.Task.IsCompleted)
            {
                _ready.TrySetException(new NotSupportedException("设备未能播放该格式，请切换 MP4、HLS 或音频线路。"));
                return;
            }
        }
        Disconnected?.Invoke();
    }

    private async Task SendChangesAsync(WebSocket socket, CancellationToken token)
    {
        await foreach (var _ in _changes.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            byte[] change;
            lock (_gate)
            {
                if (_finished || _media == null) break;
                change = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = _version, sequence = _sequence, path = _media.PathOnDevice,
                    title = _media.Title, music = _media.Music,
                    position = EstimatePosition(), paused = _paused, volume = _volume,
                    seek = _seek, pause = _pause, level = _level
                });
            }
            await socket.SendAsync(change.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
        // Keep exactly one WebSocket writer. A graceful close lets the browser
        // distinguish a desktop takeover from a temporary Wi-Fi interruption.
        if (socket.State == WebSocketState.Open)
        {
            await socket.SendAsync("{\"type\":\"end\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token)
                .ConfigureAwait(false);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "desktop", token).ConfigureAwait(false);
        }
    }

    private async Task<bool> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[2048];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (socket.State == WebSocketState.Open)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(18));
            var used = 0;
            ValueWebSocketReceiveResult message;
            do
            {
                if (used >= buffer.Length) return true;
                message = await socket.ReceiveAsync(buffer.AsMemory(used), idle.Token).ConfigureAwait(false);
                if (message.MessageType == WebSocketMessageType.Close) return false;
                if (message.MessageType != WebSocketMessageType.Text) return true;
                used += message.Count;
            } while (!message.EndOfMessage);

            try
            {
                using var data = JsonDocument.Parse(buffer.AsMemory(0, used), new JsonDocumentOptions { MaxDepth = 3 });
                if (!AcceptFeedback(data.RootElement)) return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                return true;
            }
        }
        return false;
    }

    // A QR code may have been on screen for a while. Capture again when the
    // receiver joins, and once more at the actual playback gesture. A newer
    // sequence prevents the pre-seek acknowledgment from pausing the desktop.
    private void SyncHandoff(bool starting)
    {
        if (_paired || _version != 1 || _finished || localPlayback == null) return;
        var source = localPlayback();
        if (source.State is not (VLCState.Playing or VLCState.Paused)) return;
        _position = Math.Max(0, source.TimeMs);
        _sampled = Environment.TickCount64;
        _seek = ++_sequence;
        if (!starting) _paused = source.State == VLCState.Paused;
    }

    private bool AcceptFeedback(JsonElement data)
    {
        var kind = data.GetProperty("type").GetString();
        if (kind == "hello")
        {
            var name = data.GetProperty("device").GetString() switch
            {
                "iPhone" => "iPhone", "iPad" => "iPad", "Mac" => "Mac",
                "Android" => "Android", _ => "浏览器"
            };
            lock (_gate) _device = name;
            DeviceChanged?.Invoke(name);
            return true;
        }
        if (kind == "exit")
        {
            lock (_gate)
            {
                if (!_ready.Task.IsCompleted)
                    _ready.TrySetException(new NotSupportedException("接收端已取消播放。"));
            }
            return false;
        }
        if (kind == "idle") return true;
        lock (_gate)
        {
            if (_finished) return false;
            if (data.GetProperty("version").GetInt64() != _version ||
                data.GetProperty("sequence").GetInt64() != _sequence) return true;
            if (kind == "start")
            {
                if (!_paired)
                {
                    SyncHandoff(true);
                    _changes.Writer.TryWrite(true);
                }
                return true;
            }
            if (kind != "state") return false;
            var state = data.GetProperty("state").GetString();
            _state = state switch
            {
                "playing" => VLCState.Playing,
                "paused" => VLCState.Paused,
                "waiting" => VLCState.Buffering,
                "ended" => VLCState.Ended,
                _ => VLCState.Error
            };
            if (_state == VLCState.Error) return false;
            const long limit = 7L * 24 * 60 * 60 * 1000;
            _duration = Math.Clamp(data.GetProperty("duration").GetInt64(), 0, limit);
            _position = Math.Clamp(data.GetProperty("position").GetInt64(), 0, _duration > 0 ? _duration : limit);
            _seekable = _duration > 0 && data.GetProperty("seekable").GetBoolean();
            _sampled = Environment.TickCount64;
            if (_state is VLCState.Playing or VLCState.Paused)
            {
                _paused = _state == VLCState.Paused;
                _paired = true;
                _ready.TrySetResult();
            }
            if (data.TryGetProperty("rate", out var rate) && rate.TryGetSingle(out var speed) && float.IsFinite(speed))
                _rate = Math.Clamp(speed, .25f, 4f);
        }
        return true;
    }

    private long EstimatePosition()
    {
        var elapsed = _state == VLCState.Playing ? (long)(Math.Clamp(Environment.TickCount64 - _sampled, 0, 1500) * _rate) : 0;
        return Math.Min(_position + elapsed, _duration > 0 ? _duration : long.MaxValue);
    }

    public PlayerSnapshot Snapshot()
    {
        lock (_gate) return new PlayerSnapshot(_state, _state == VLCState.Playing, EstimatePosition(), _duration,
            _seekable, _state == VLCState.Buffering ? 0 : 100, [], [], -1, -1, null, _rate,
            Stopwatch.GetTimestamp(), SeekGeneration: _seekGeneration) { Volume = _volume };
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (!_paired || _finished) return;
            _position = EstimatePosition();
            _sampled = Environment.TickCount64;
            _paused = paused;
            _pause = ++_sequence;
            if (paused) _state = VLCState.Paused;
        }
        _changes.Writer.TryWrite(true);
    }

    public long Seek(long milliseconds)
    {
        lock (_gate)
        {
            if (!_paired || _finished || !_seekable) return _seekGeneration;
            _position = Math.Clamp(milliseconds, 0, _duration);
            _sampled = Environment.TickCount64;
            _seek = ++_sequence;
            _changes.Writer.TryWrite(true);
            return ++_seekGeneration;
        }
    }

    public void SetVolume(int volume)
    {
        lock (_gate)
        {
            if (!_paired || _finished) return;
            _volume = Math.Clamp(volume, 0, 100);
            _level = ++_sequence;
        }
        _changes.Writer.TryWrite(true);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool notify;
        lock (_gate)
        {
            notify = _online;
            _finished = true;
            _ready.TrySetCanceled();
        }
        _changes.Writer.TryComplete();
        if (notify)
        {
            await Task.WhenAny(_closedOutput.Task, Task.Delay(350)).ConfigureAwait(false);
        }
        await _end.CancelAsync().ConfigureAwait(false);
        _media?.Dispose();
        if (_startup != null) await ((Task)_startup).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_host != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _host.StopAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            await _host.DisposeAsync().ConfigureAwait(false);
        }
        _end.Dispose();
    }
}
