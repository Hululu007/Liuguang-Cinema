using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace TV.Services.Casting;

internal sealed class UpnpEventing : IAsyncDisposable
{
    private const int SubscriptionLimit = 16;
    private static readonly XNamespace EventNamespace = "urn:schemas-upnp-org:event-1-0";
    private static readonly HttpMethod Notify = new("NOTIFY");
    private readonly object _gate = new();
    private readonly Dictionary<string, Subscription> _subscriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(2)
    };
    private readonly Task _pump;

    public UpnpEventing(CastNetwork receiver) =>
        _pump = Task.Run(() => RunAsync(receiver, _lifetime.Token));

    public void NotifyChanged() => _changes.Writer.TryWrite(true);

    public void Respond(HttpContext context, string service)
    {
        var remote = context.Connection.RemoteIpAddress!;
        var headers = context.Request.Headers;
        var sid = headers["SID"].ToString();
        var callback = headers["CALLBACK"].ToString().Trim();
        var nt = headers["NT"].ToString();
        var now = Environment.TickCount64;
        var requested = headers["TIMEOUT"].ToString();
        var seconds = requested.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(requested.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var duration)
            ? Math.Clamp(duration, 30, 300) : 300;
        lock (_gate)
        {
            RemoveExpired(now);
            if (sid.Length > 0)
            {
                if (callback.Length > 0 || nt.Length > 0) { context.Response.StatusCode = 400; return; }
                if (!_subscriptions.TryGetValue(sid, out var existing) || existing.Service != service || !existing.Sender.Equals(remote))
                { context.Response.StatusCode = 412; return; }
                if (context.Request.Method == "UNSUBSCRIBE")
                {
                    _subscriptions.Remove(sid);
                    return;
                }
                existing.ExpiresAt = now + seconds * 1000L;
            }
            else
            {
                if (context.Request.Method == "UNSUBSCRIBE" || !nt.Equals("upnp:event", StringComparison.OrdinalIgnoreCase) ||
                    !TryReadCallback(callback, remote, out var target))
                { context.Response.StatusCode = 412; return; }
                if (_subscriptions.Count >= SubscriptionLimit) { context.Response.StatusCode = 503; return; }
                sid = "uuid:" + Guid.NewGuid().ToString("D");
                var subscription = new Subscription(sid, service, remote, target, now + seconds * 1000L);
                _subscriptions.Add(sid, subscription);
                context.Response.OnCompleted(() =>
                {
                    Volatile.Write(ref subscription.Ready, true);
                    NotifyChanged();
                    return Task.CompletedTask;
                });
            }
        }
        context.Response.Headers["SID"] = sid;
        context.Response.Headers["TIMEOUT"] = "Second-" + seconds.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadCallback(string header, IPAddress sender,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? target)
    {
        target = null;
        var end = header.IndexOf('>');
        if (!header.StartsWith('<') || end < 2 || !Uri.TryCreate(header[1..end], UriKind.Absolute, out var uri) ||
            uri.Scheme != "http" || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || uri.Port <= 0 ||
            !IPAddress.TryParse(uri.Host, out var address) || !address.Equals(sender)) return false;
        target = uri;
        return true;
    }

    private void RemoveExpired(long now)
    {
        foreach (var item in _subscriptions.Values.Where(item => item.ExpiresAt <= now).ToArray())
            _subscriptions.Remove(item.Sid);
    }

    private async Task RunAsync(CastNetwork receiver, CancellationToken token)
    {
        try
        {
            await foreach (var _ in _changes.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                Subscription[] batch;
                lock (_gate)
                {
                    RemoveExpired(Environment.TickCount64);
                    batch = _subscriptions.Values.Where(item => Volatile.Read(ref item.Ready)).ToArray();
                }
                await Task.WhenAll(batch.Select(item => SendAsync(item, receiver, token))).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task SendAsync(Subscription item, CastNetwork receiver, CancellationToken token)
    {
        var body = EventBody(item.Service, receiver.ReadStatus(item.Sender));
        if (body == item.LastBody) return;
        using var message = new HttpRequestMessage(Notify, item.Callback) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };
        message.Headers.TryAddWithoutValidation("NT", "upnp:event");
        message.Headers.TryAddWithoutValidation("NTS", "upnp:propchange");
        message.Headers.TryAddWithoutValidation("SID", item.Sid);
        message.Headers.TryAddWithoutValidation("SEQ", item.Sequence.ToString(CultureInfo.InvariantCulture));
        try
        {
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            item.LastBody = body;
            item.Sequence = item.Sequence == uint.MaxValue ? 1 : item.Sequence + 1;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            Diagnostics.Log($"DLNA 事件订阅已断开 ({ex.GetType().Name})");
            lock (_gate) _subscriptions.Remove(item.Sid);
        }
    }

    private static string EventBody(string service, (CastStatus State, Uri? Media) snapshot)
    {
        var (status, media) = snapshot;
        XElement Value(XNamespace ns, string name, object value) => new(ns + name, new XAttribute("val", value));
        XElement Property(string name, string value) => new(EventNamespace + "property", new XElement(name, value));
        var property = service switch
        {
            "AVTransport" => LastChange("AVT",
                Value("urn:schemas-upnp-org:metadata-1-0/AVT/", "TransportState", status.State),
                Value("urn:schemas-upnp-org:metadata-1-0/AVT/", "TransportStatus", "OK"),
                Value("urn:schemas-upnp-org:metadata-1-0/AVT/", "AVTransportURI", media?.AbsoluteUri ?? ""),
                Value("urn:schemas-upnp-org:metadata-1-0/AVT/", "CurrentTrackDuration", DlnaRenderer.FormatTime(status.Duration))),
            "RenderingControl" => LastChange("RCS",
                new XElement(XName.Get("Volume", "urn:schemas-upnp-org:metadata-1-0/RCS/"), new XAttribute("channel", "Master"), new XAttribute("val", status.Volume)),
                new XElement(XName.Get("Mute", "urn:schemas-upnp-org:metadata-1-0/RCS/"), new XAttribute("channel", "Master"), new XAttribute("val", status.Muted ? 1 : 0))),
            _ => Property("SourceProtocolInfo", "")
        };
        var properties = new XElement(EventNamespace + "propertyset", new XAttribute(XNamespace.Xmlns + "e", EventNamespace), property);
        if (service == "ConnectionManager")
            properties.Add(Property("SinkProtocolInfo", DlnaRenderer.Protocols), Property("CurrentConnectionIDs", "0"));
        return properties.ToString(SaveOptions.DisableFormatting);
    }

    private static XElement LastChange(string kind, params XElement[] values)
    {
        XNamespace ns = $"urn:schemas-upnp-org:metadata-1-0/{kind}/";
        var change = new XElement(ns + "Event", new XElement(ns + "InstanceID", new XAttribute("val", 0), values));
        return new XElement(EventNamespace + "property", new XElement("LastChange", change.ToString(SaveOptions.DisableFormatting)));
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _pump.ConfigureAwait(false);
        _client.Dispose();
        _lifetime.Dispose();
    }

    private sealed class Subscription(string sid, string service, IPAddress sender, Uri callback, long expiresAt)
    {
        public string Sid { get; } = sid;
        public string Service { get; } = service;
        public IPAddress Sender { get; } = sender;
        public Uri Callback { get; } = callback;
        public long ExpiresAt { get; set; } = expiresAt;
        public bool Ready;
        public uint Sequence { get; set; }
        public string? LastBody { get; set; }
    }
}
