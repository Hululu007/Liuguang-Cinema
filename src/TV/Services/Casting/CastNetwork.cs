using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using TV.Models;
using TV.Services.Persistence;
using TV.Services.Playback;

namespace TV.Services.Casting;

internal sealed record CastOffer(Guid Id, string Title, IPAddress Sender, Uri? InternetMedia, string? LocalMedia, bool IsMusic = false);
internal sealed record CastLaunch(CastOffer Offer, bool Paused, TimeSpan? Position, int? Volume, bool? Muted);
internal enum CastOperation { Play, Pause, Stop, Seek, Volume, Mute }
internal enum CastOfferResult { Ready, Busy, Unavailable }
internal sealed record CastControl(Guid Id, CastOperation Operation, double Value = 0);
internal sealed record CastStatus(string State, TimeSpan Position, TimeSpan Duration, int Volume, bool Muted, bool CanSeek = false)
{
    public static readonly CastStatus Idle = new("NO_MEDIA_PRESENT", TimeSpan.Zero, TimeSpan.Zero, 100, false);
}
internal sealed record CastDiscovery(CastInterface[] Interfaces, bool IsDiscoverable);

internal sealed class CastNetwork : IAsyncDisposable
{
    private const long MaximumVideoBytes = 2L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".wmv", ".mpeg", ".mpg", ".3gp", ".iso" };
    private readonly string _session = Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
    private readonly object _gate = new();
    private readonly WebApplication _host;
    private readonly DlnaRenderer _dlna;
    private readonly SsdpDiscovery _ssdp;
    private readonly string _directory;
    private readonly CancellationTokenSource _lifetime = new();
    private CastDiscovery _discovery = new([], false);
    private CastLaunch? _pending;
    private long _pendingUntil;
    private CastOffer? _active;
    private CastStatus _status = CastStatus.Idle;
    private Task? _discoveryTask;
    private int _port;
    private int _uploading;
    private int _searches;
    private int _disposed;

    internal CastNetwork()
    {
        DeviceName = $"流光影院 · {Environment.MachineName}";
        var identity = SHA256.HashData(Encoding.UTF8.GetBytes("LiuguangCinema:Dlna:" + Environment.MachineName + ":" + AppPaths.Root));
        var uuid = "uuid:" + new Guid(identity.AsSpan(0, 16)).ToString("D");
        _directory = Path.Combine(AppPaths.Root, "cache", "cast-" + Guid.NewGuid().ToString("N"));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ApplicationName = typeof(CastNetwork).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Any, 0);
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 24;
            server.Limits.MaxRequestBodySize = MaximumVideoBytes;
        });
        _host = builder.Build();
        _dlna = new DlnaRenderer(this, uuid);
        _ssdp = new SsdpDiscovery(this, uuid);
        _host.Run(RespondAsync);
    }

    public string DeviceName { get; }
    public CastDiscovery Discovery => Volatile.Read(ref _discovery);
    public int SearchCount => Volatile.Read(ref _searches);
    public event Action<CastOffer>? Offered;
    public event Action<CastControl>? Controlled;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _host.StartAsync(cancellationToken).ConfigureAwait(false);
        _port = new Uri(_host.Urls.Single()).Port;
        UpdateDiscovery(CastInterface.ReadAvailable(), false);
        _discoveryTask = Task.Run(() => _ssdp.RunAsync(_lifetime.Token), CancellationToken.None);
    }

    internal void UpdateDiscovery(CastInterface[] networks, bool discoverable) =>
        Volatile.Write(ref _discovery, new CastDiscovery(networks, discoverable));

    internal void RecordSearch() => Interlocked.Increment(ref _searches);
    public Uri SenderAddress(CastInterface network) => Address(network, "sender/" + _session);
    internal Uri DeviceDescriptionAddress(CastInterface network) => Address(network, "upnp/device.xml");
    private Uri Address(CastInterface network, string path) => new UriBuilder("http", network.Address.ToString(), _port, path).Uri;

    public CastOffer? Pending
    {
        get { lock (_gate) { ExpireOffer(); return _pending?.Offer; } }
    }

    internal CastOfferResult Offer(CastOffer offer)
    {
        lock (_gate)
        {
            if (_lifetime.IsCancellationRequested) return CastOfferResult.Unavailable;
            ExpireOffer();
            if (_pending is { } pending)
            {
                // 手机重试同一个 SetAVTransportURI 时保留原来的确认卡和已收到的控制状态。
                if (SameStream(pending.Offer, offer)) return CastOfferResult.Ready;
                if (!pending.Offer.Sender.Equals(offer.Sender) || offer.LocalMedia is not null) return CastOfferResult.Busy;
                DeleteVideo(pending.Offer.LocalMedia);
            }
            else if (_active is { } active && SameStream(active, offer)) return CastOfferResult.Ready;
            _pending = new(offer, false, null, null, null);
            _pendingUntil = Environment.TickCount64 + 90_000;
        }
        _dlna.NotifyChanged();
        Offered?.Invoke(offer);
        return CastOfferResult.Ready;
    }

    private static bool SameStream(CastOffer first, CastOffer second) =>
        first.InternetMedia is not null && first.InternetMedia.Equals(second.InternetMedia) && first.Sender.Equals(second.Sender);

    private void ExpireOffer()
    {
        if (_pending is not { } pending || Environment.TickCount64 < _pendingUntil) return;
        _pending = null;
        DeleteVideo(pending.Offer.LocalMedia);
        _dlna.NotifyChanged();
    }

    public CastLaunch? Accept(Guid id)
    {
        CastLaunch pending;
        lock (_gate)
        {
            ExpireOffer();
            if (_pending is null || _pending.Offer.Id != id) return null;
            pending = _pending;
            _pending = null;
            _active = pending.Offer;
            _status = CastStatus.Idle with { State = "TRANSITIONING" };
        }
        _dlna.NotifyChanged();
        return pending;
    }

    public void Reject(Guid id)
    {
        lock (_gate)
        {
            if (_pending?.Offer.Id != id) return;
            DeleteVideo(_pending.Offer.LocalMedia);
            _pending = null;
        }
        _dlna.NotifyChanged();
    }

    public void Release(CastOffer offer)
    {
        lock (_gate)
        {
            if (_active?.Id == offer.Id)
            {
                _active = null;
                _status = CastStatus.Idle;
            }
        }
        DeleteVideo(offer.LocalMedia);
        _dlna.NotifyChanged();
    }

    public void Publish(Guid id, CastStatus status)
    {
        bool changed;
        lock (_gate)
        {
            if (_active?.Id != id) return;
            changed = _status with { Position = status.Position } != status;
            _status = status;
        }
        if (changed) _dlna.NotifyChanged();
    }

    internal (CastStatus Status, Uri? Media) ReadStatus(IPAddress sender)
    {
        lock (_gate)
        {
            ExpireOffer();
            if (_pending is { Offer.InternetMedia: { } pendingMedia } pending && pending.Offer.Sender.Equals(sender))
                return (_status with { State = "TRANSITIONING", Position = TimeSpan.Zero, Duration = TimeSpan.Zero, CanSeek = false }, pendingMedia);
            return (_status, _active?.Sender.Equals(sender) == true ? _active.InternetMedia : null);
        }
    }

    internal bool Control(IPAddress sender, CastOperation operation, double value = 0)
    {
        Guid id;
        lock (_gate)
        {
            ExpireOffer();
            if (_pending is { Offer.InternetMedia: not null } pending && pending.Offer.Sender.Equals(sender))
            {
                _pending = operation switch
                {
                    CastOperation.Play => pending with { Paused = false },
                    CastOperation.Pause => pending with { Paused = true },
                    CastOperation.Seek => pending with { Position = TimeSpan.FromSeconds(value) },
                    CastOperation.Volume => pending with { Volume = (int)value },
                    CastOperation.Mute => pending with { Muted = value != 0 },
                    _ => null
                };
                if (_pending is null) _dlna.NotifyChanged();
                return true;
            }
            if (_active is not { LocalMedia: null } active || !active.Sender.Equals(sender))
                return operation == CastOperation.Stop && _active is null && _pending is null;
            id = active.Id;
        }
        Controlled?.Invoke(new CastControl(id, operation, value));
        return true;
    }

    private async Task RespondAsync(HttpContext context)
    {
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var local = context.Connection.LocalIpAddress;
        var localHost = IPAddress.TryParse(context.Request.Host.Host, out var host) && host.Equals(local);
        if (!context.Request.Host.HasValue && context.Request.Protocol == "HTTP/1.0") localHost = true;
        if (_lifetime.IsCancellationRequested || !localHost || !Discovery.Interfaces.Any(network => network.Address.Equals(local) &&
                network.Contains(context.Connection.RemoteIpAddress)))
        {
            context.Response.StatusCode = 403;
            return;
        }

        var path = context.Request.Path.Value;
        if (context.Request.Method == "GET" && path == "/sender/" + _session)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            await context.Response.WriteAsync(SenderPage).ConfigureAwait(false);
        }
        else if (context.Request.Method == "POST" && path == "/file/" + _session)
            await ReceiveFileAsync(context).ConfigureAwait(false);
        else if (context.Request.Method == "POST" && path == "/link/" + _session)
            await ReceiveLinkAsync(context).ConfigureAwait(false);
        else if (!await _dlna.RespondAsync(context).ConfigureAwait(false))
            context.Response.StatusCode = 404;
    }

    private async Task ReceiveLinkAsync(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit) limit.MaxRequestBodySize = 8192;
        if (context.Request.Headers["X-Cast-Link"] != "1" || context.Request.ContentLength is null or <= 0 or > 8192)
        {
            context.Response.StatusCode = 400;
            return;
        }
        using var input = new StreamReader(context.Request.Body, Encoding.UTF8);
        var text = (await input.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false)).Trim();
        if (!TryReadMediaUri(text, out var media))
        {
            context.Response.StatusCode = 400;
            return;
        }
        var title = MagnetPlayback.TryParse(media.AbsoluteUri, out var magnet) ? magnet.Name : null;
        RespondToOffer(context, Offer(new CastOffer(Guid.NewGuid(), CleanTitle(title), context.Connection.RemoteIpAddress!,
            media, null, AudioMedia.IsAudio(media.AbsoluteUri))));
    }

    internal static bool TryReadMediaUri(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out uri))
        {
            if (uri.Scheme == "magnet") return MagnetPlayback.TryParse(text, out _);
            if (uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 &&
                !uri.IsLoopback && !uri.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
                !uri.Host.Trim('[', ']').Equals(IPAddress.IPv6Any.ToString(), StringComparison.Ordinal) &&
                !uri.Host.Equals(IPAddress.Any.ToString(), StringComparison.Ordinal)) return true;
        }
        uri = null;
        return false;
    }

    private static void RespondToOffer(HttpContext context, CastOfferResult result) =>
        context.Response.StatusCode = result switch
        {
            CastOfferResult.Ready => 204,
            CastOfferResult.Busy => 409,
            _ => 503
        };

    private async Task ReceiveFileAsync(HttpContext context)
    {
        var header = context.Request.Headers["X-Video-Name"].ToString();
        if (header.Length is 0 or > 1600)
        {
            context.Response.StatusCode = 400;
            return;
        }
        string filename;
        try { filename = Path.GetFileName(Uri.UnescapeDataString(header)); }
        catch (UriFormatException)
        {
            context.Response.StatusCode = 400;
            return;
        }
        var extension = Path.GetExtension(filename);
        var isMusic = AudioMedia.IsAudio(filename);
        if ((!VideoExtensions.Contains(extension) && !isMusic) || context.Request.ContentLength is 0 or > MaximumVideoBytes)
        {
            context.Response.StatusCode = 415;
            return;
        }
        if (Pending is not null || Interlocked.CompareExchange(ref _uploading, 1, 0) != 0)
        {
            context.Response.StatusCode = 409;
            return;
        }

        var file = Path.Combine(_directory, Guid.NewGuid().ToString("N") + extension.ToLowerInvariant());
        var complete = false;
        try
        {
            Directory.CreateDirectory(_directory);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(30));
            await using (var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                await context.Request.Body.CopyToAsync(target, deadline.Token).ConfigureAwait(false);
                if (target.Length == 0 || context.Request.ContentLength is { } expected && target.Length != expected)
                {
                    context.Response.StatusCode = 400;
                    return;
                }
            }
            var title = CleanTitle(Path.GetFileNameWithoutExtension(filename));
            var result = Offer(new CastOffer(Guid.NewGuid(), title, context.Connection.RemoteIpAddress!, null, file, isMusic));
            complete = result == CastOfferResult.Ready;
            RespondToOffer(context, result);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || _lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { context.Response.StatusCode = 408; }
        catch (BadHttpRequestException ex) { context.Response.StatusCode = ex.StatusCode; }
        catch (IOException ex)
        {
            Diagnostics.Log($"保存手机上传视频失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            context.Response.StatusCode = 507;
        }
        finally
        {
            if (!complete) DeleteVideo(file);
            Volatile.Write(ref _uploading, 0);
        }
    }

    internal static string CleanTitle(string? title)
    {
        var result = new string((title ?? "").Where(character => !char.IsControl(character)).Take(120).ToArray()).Trim();
        return result.Length > 0 ? result : "投送媒体";
    }

    private static void DeleteVideo(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Diagnostics.Log($"投屏临时视频清理失败 ({ex.GetType().Name} 0x{ex.HResult:X8})"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_discoveryTask is not null) await _discoveryTask.ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _host.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            await _host.DisposeAsync().ConfigureAwait(false);
            await _dlna.DisposeAsync().ConfigureAwait(false);
            _lifetime.Dispose();
            if (Directory.Exists(_directory))
            {
                foreach (var path in Directory.EnumerateFiles(_directory)) DeleteVideo(path);
                try { Directory.Delete(_directory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private const string SenderPage = """
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="color-scheme" content="light dark"><title>投屏 · 流光影院</title><style>
        body{font:16px system-ui,sans-serif;margin:0}main{max-width:30rem;margin:12vh auto;padding:0 24px}h1{font-size:2rem;margin-bottom:2rem}
        input,button,progress{box-sizing:border-box;width:100%;margin:8px 0;font:inherit}button,input[type=url]{padding:12px;border-radius:8px}
        button{font-weight:650;border:0;color:white;background:#9e3026}button:disabled{opacity:.55}section{margin-bottom:24px}
        </style></head><body><main><h1>投屏到流光影院</h1>
        <section><label for="video">相册或文件中的音视频</label><input id="video" type="file" accept="video/*,audio/*,.mkv,.avi,.flac">
        <button id="send" disabled>发送文件</button><progress id="progress" max="100" value="0" hidden></progress></section>
        <section><form id="linkForm"><label for="link">音视频、直播或磁力直链</label><input id="link" type="text" inputmode="url" placeholder="https://… 或 magnet:…" required>
        <button id="sendLink">发送链接</button></form></section><p id="status" role="status"></p></main><script>
        const files=document.querySelector('#video'), send=document.querySelector('#send'), status=document.querySelector('#status'),
          bar=document.querySelector('#progress'), link=document.querySelector('#link'), sendLink=document.querySelector('#sendLink');
        let busy=false;
        const update=()=>{files.disabled=sendLink.disabled=link.disabled=busy;send.disabled=busy||!files.files.length;};
        files.onchange=update;
        function post(route,header,value,data){
          busy=true;update();bar.hidden=route!=='file';bar.value=0;status.textContent='正在发送…';
          const request=new XMLHttpRequest();
          request.open('POST',location.pathname.replace('/sender/','/'+route+'/'));
          request.setRequestHeader(header,value);
          request.upload.onprogress=e=>{if(e.lengthComputable)bar.value=e.loaded/e.total*100;};
          request.onloadend=()=>{
            busy=false;update();bar.hidden=true;
            const messages={204:'已发送，请在电脑上确认接收。',400:'请检查视频或直链格式。',409:'电脑还有一条投屏请求待处理，请稍后重试。',
              413:'视频大小不能超过 2 GB。',415:'请选择受支持的视频，大小不能超过 2 GB。',507:'电脑无法保存视频，请检查磁盘空间。'};
            status.textContent=messages[request.status]||'发送失败，请确认电脑仍在接收。';
          };
          request.send(data);
        }
        send.onclick=()=>{const video=files.files[0];if(!video||busy)return;
          if(video.size>2147483648){status.textContent='视频大小不能超过 2 GB。';return;}
          post('file','X-Video-Name',encodeURIComponent(video.name),video);
        };
        document.querySelector('#linkForm').onsubmit=e=>{e.preventDefault();if(!busy)post('link','X-Cast-Link','1',link.value.trim());};
        </script></body></html>
        """;
}
