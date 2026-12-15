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

internal sealed record CastOffer(Guid Id, string Title, IPAddress Sender, Uri? InternetMedia, string? LocalMedia, bool IsMusic = false, bool FromBrowser = false);
internal sealed record CastLaunch(CastOffer Offer, bool Paused, TimeSpan? Position, int? Volume, bool? Muted);
internal enum CastOperation { Play, Pause, Stop, Seek, Volume, Mute }
internal enum CastOfferResult { Ready, Busy, Unavailable }
internal sealed record CastControl(Guid Id, CastOperation Operation, double Value = 0, long Sequence = 0);
internal sealed record CastStatus(string State, TimeSpan Position, TimeSpan Duration, int Volume, bool Muted, bool CanSeek = false)
{
    public static readonly CastStatus Idle = new("NO_MEDIA_PRESENT", TimeSpan.Zero, TimeSpan.Zero, 100, false);
}
internal sealed record CastDiscovery(CastInterface[] Interfaces, bool IsDiscoverable);

internal sealed partial class CastNetwork : IAsyncDisposable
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
    private int _searches;
    private int _disposed;

    private readonly bool _loopbackOnly;

    internal CastNetwork(bool loopbackOnly = false)
    {
        _loopbackOnly = loopbackOnly;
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
            server.Listen(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, 0);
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
        if (_loopbackOnly)
        {
            UpdateDiscovery([new CastInterface(IPAddress.Loopback, 0, 8, "Local")], false);
            return;
        }
        UpdateDiscovery(await Task.Run(CastInterface.ReadAvailable, cancellationToken).ConfigureAwait(false), false);
        _discoveryTask = Task.Run(() => _ssdp.RunAsync(_lifetime.Token), CancellationToken.None);
    }

    internal void UpdateDiscovery(CastInterface[] networks, bool discoverable) =>
        Volatile.Write(ref _discovery, new CastDiscovery(networks, discoverable));

    internal void RefreshDiscovery() => _ssdp.Refresh();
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
                if (pending.Offer.FromBrowser || offer.FromBrowser ||
                    !pending.Offer.Sender.Equals(offer.Sender) || offer.LocalMedia is not null) return CastOfferResult.Busy;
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
        !first.FromBrowser && !second.FromBrowser &&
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
            if (_pending is { Offer.FromBrowser: false, Offer.InternetMedia: { } pendingMedia } pending && pending.Offer.Sender.Equals(sender))
                return (_status with { State = "TRANSITIONING", Position = TimeSpan.Zero, Duration = TimeSpan.Zero, CanSeek = false }, pendingMedia);
            if (_active is { FromBrowser: true }) return (CastStatus.Idle, null);
            return (_status, _active?.Sender.Equals(sender) == true ? _active.InternetMedia : null);
        }
    }

    internal bool Control(IPAddress sender, CastOperation operation, double value = 0)
    {
        Guid id;
        lock (_gate)
        {
            ExpireOffer();
            if (_pending is { Offer.FromBrowser: false, Offer.InternetMedia: not null } pending && pending.Offer.Sender.Equals(sender))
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
            if (_active is not { LocalMedia: null, FromBrowser: false } active || !active.Sender.Equals(sender))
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

        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        var path = context.Request.Path.Value;
        if (context.Request.Headers.Origin.Count > 0 &&
            context.Request.Headers.Origin.ToString() != $"http://{local}:{_port}")
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (context.Request.Method == "GET" && path == "/sender/" + _session)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            await context.Response.WriteAsync(SenderPage.Value, context.RequestAborted).ConfigureAwait(false);
        }
        else if (context.Request.Method == "POST" && path == "/control/" + _session)
            await BrowserControlAsync(context).ConfigureAwait(false);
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
        var offer = new CastOffer(Guid.NewGuid(), CleanTitle(title), context.Connection.RemoteIpAddress!,
            media, null, AudioMedia.IsAudio(media.AbsoluteUri), FromBrowser: true);
        RespondToOffer(context, Offer(offer), offer.Id);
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

    private static void RespondToOffer(HttpContext context, CastOfferResult result, Guid id)
    {
        if (result == CastOfferResult.Ready) context.Response.Headers["X-Cast-Offer"] = id.ToString("N");
        context.Response.StatusCode = result switch
        {
            CastOfferResult.Ready => 204,
            CastOfferResult.Busy => 409,
            _ => 503
        };
    }

    private async Task BrowserControlAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength is > 0 || !Guid.TryParseExact(request.Headers["X-Cast-Offer"], "N", out var id))
        {
            context.Response.StatusCode = 400;
            return;
        }
        var action = request.Headers["X-Cast-Control"].ToString();
        var sequence = 0L;
        if (action == "seek" && request.Headers.TryGetValue("X-Cast-Sequence", out var order) &&
            (!long.TryParse(order.ToString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out sequence) ||
             sequence <= 0))
        {
            context.Response.StatusCode = 400;
            return;
        }
        var sender = context.Connection.RemoteIpAddress;
        CastStatus status;
        CastControl? control = null;
        lock (_gate)
        {
            ExpireOffer();
            bool Matches(CastOffer? offer) => offer is { FromBrowser: true } && offer.Id == id && offer.Sender.Equals(sender);
            if (Matches(_pending?.Offer))
            {
                if (action == "stop")
                {
                    DeleteVideo(_pending!.Offer.LocalMedia);
                    _pending = null;
                    status = CastStatus.Idle;
                }
                else status = CastStatus.Idle with { State = "PENDING" };
            }
            else if (Matches(_active))
            {
                status = _status;
                control = action switch
                {
                    "play" => new(id, CastOperation.Play),
                    "pause" => new(id, CastOperation.Pause),
                    "stop" => new(id, CastOperation.Stop),
                    "seek" when status.CanSeek && long.TryParse(request.Headers["X-Cast-Position"], out var ms) &&
                        ms >= 0 && ms <= status.Duration.TotalMilliseconds => new(id, CastOperation.Seek, ms / 1000d, sequence),
                    _ => null
                };
                if (control == null && action != "status") { context.Response.StatusCode = 400; return; }
            }
            else { context.Response.StatusCode = 410; return; }
        }
        if (control != null) Controlled?.Invoke(control);
        await context.Response.WriteAsJsonAsync(new
        {
            state = status.State, position = (long)status.Position.TotalMilliseconds,
            duration = (long)status.Duration.TotalMilliseconds, seekable = status.CanSeek
        }, context.RequestAborted).ConfigureAwait(false);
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
            if (_uploadCleanup is not null) await _uploadCleanup.ConfigureAwait(false);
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

    private static readonly Lazy<string> SenderPage = new(() =>
    {
        using var stream = typeof(CastNetwork).Assembly.GetManifestResourceStream("TV.Cast.Sender.html")
            ?? throw new InvalidOperationException("投屏页面未安装。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });
}
