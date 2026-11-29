using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using TV.Models;

namespace TV.Services.Casting;

internal sealed class DlnaRenderer(CastNetwork receiver, string uuid) : IAsyncDisposable
{
    internal const string DeviceType = "urn:schemas-upnp-org:device:MediaRenderer:1";
    internal const string Protocols = "http-get:*:video/mp4:*,http-get:*:video/mpeg:*,http-get:*:video/mp2t:*," +
        "http-get:*:video/quicktime:*,http-get:*:video/x-matroska:*,http-get:*:video/webm:*," +
        "http-get:*:application/vnd.apple.mpegurl:*,http-get:*:application/x-mpegURL:*,http-get:*:video/*:*," +
        "http-get:*:audio/mpeg:*,http-get:*:audio/mp4:*,http-get:*:audio/flac:*,http-get:*:audio/wav:*";
    internal static readonly string[] Services = ["AVTransport", "RenderingControl", "ConnectionManager"];
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Device = "urn:schemas-upnp-org:device-1-0";
    private static readonly XNamespace Scpd = "urn:schemas-upnp-org:service-1-0";
    private static readonly XNamespace Dlna = "urn:schemas-dlna-org:device-1-0";
    private static readonly string[] TransportActions =
    [
        "SetAVTransportURI:InstanceID,CurrentURI=AVTransportURI,CurrentURIMetaData=AVTransportURIMetaData",
        "Play:InstanceID,Speed=TransportPlaySpeed", "Pause:InstanceID", "Stop:InstanceID",
        "Seek:InstanceID,Unit=A_ARG_TYPE_SeekMode,Target=A_ARG_TYPE_SeekTarget",
        "GetTransportInfo:InstanceID;CurrentTransportState=TransportState,CurrentTransportStatus=TransportStatus,CurrentSpeed=TransportPlaySpeed",
        "GetPositionInfo:InstanceID;Track=CurrentTrack,TrackDuration=CurrentTrackDuration,TrackMetaData=CurrentTrackMetaData,TrackURI=CurrentTrackURI,RelTime=RelativeTimePosition,AbsTime=AbsoluteTimePosition,RelCount=RelativeCounterPosition,AbsCount=AbsoluteCounterPosition",
        "GetMediaInfo:InstanceID;NrTracks=NumberOfTracks,MediaDuration=CurrentMediaDuration,CurrentURI=AVTransportURI,CurrentURIMetaData=AVTransportURIMetaData,NextURI=NextAVTransportURI,NextURIMetaData=NextAVTransportURIMetaData,PlayMedium=PlaybackStorageMedium,RecordMedium=RecordStorageMedium,WriteStatus=RecordMediumWriteStatus",
        "GetDeviceCapabilities:InstanceID;PlayMedia=PossiblePlaybackStorageMedia,RecMedia=PossibleRecordStorageMedia,RecQualityModes=PossibleRecordQualityModes",
        "GetTransportSettings:InstanceID;PlayMode=CurrentPlayMode,RecQualityMode=CurrentRecordQualityMode",
        "GetCurrentTransportActions:InstanceID;Actions=CurrentTransportActions"
    ];
    private static readonly string[] RenderingActions =
    [
        "ListPresets:InstanceID;CurrentPresetNameList=PresetNameList", "SelectPreset:InstanceID,PresetName=A_ARG_TYPE_PresetName",
        "GetVolume:InstanceID,Channel=A_ARG_TYPE_Channel;CurrentVolume=Volume", "SetVolume:InstanceID,Channel=A_ARG_TYPE_Channel,DesiredVolume=Volume",
        "GetMute:InstanceID,Channel=A_ARG_TYPE_Channel;CurrentMute=Mute", "SetMute:InstanceID,Channel=A_ARG_TYPE_Channel,DesiredMute=Mute"
    ];
    private static readonly string[] ConnectionActions =
    [
        "GetProtocolInfo:;Source=SourceProtocolInfo,Sink=SinkProtocolInfo", "GetCurrentConnectionIDs:;ConnectionIDs=CurrentConnectionIDs",
        "GetCurrentConnectionInfo:ConnectionID=A_ARG_TYPE_ConnectionID;RcsID=A_ARG_TYPE_RcsID,AVTransportID=A_ARG_TYPE_AVTransportID,ProtocolInfo=A_ARG_TYPE_ProtocolInfo,PeerConnectionManager=A_ARG_TYPE_ConnectionManager,PeerConnectionID=A_ARG_TYPE_ConnectionID,Direction=A_ARG_TYPE_Direction,Status=A_ARG_TYPE_ConnectionStatus"
    ];
    private readonly UpnpEventing _events = new(receiver);

    internal static string ServiceType(string name) => $"urn:schemas-upnp-org:service:{name}:1";

    public async Task<bool> RespondAsync(HttpContext context)
    {
        var path = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path is not ["upnp", _, ..]) return false;
        var method = context.Request.Method;
        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && path is ["upnp", "device.xml"])
            await XmlAsync(context, DeviceDescription(context.Connection.LocalIpAddress!, context.Connection.LocalPort)).ConfigureAwait(false);
        else if (path is ["upnp", var service, var route] && Services.Contains(service, StringComparer.Ordinal))
        {
            if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && route == "description.xml")
                await XmlAsync(context, ServiceDescription(service)).ConfigureAwait(false);
            else if (HttpMethods.IsPost(method) && route == "control")
                await ReadActionAsync(context, service).ConfigureAwait(false);
            else if (route == "events" && method is "SUBSCRIBE" or "UNSUBSCRIBE")
                _events.Respond(context, service);
            else return false;
        }
        else return false;
        return true;
    }

    private XElement DeviceDescription(IPAddress address, int port) => new(Device + "root", new XAttribute(XNamespace.Xmlns + "dlna", Dlna),
        Version(Device),
        new XElement(Device + "URLBase", new UriBuilder("http", address.ToString(), port).Uri.AbsoluteUri),
        new XElement(Device + "device",
            new XElement(Device + "deviceType", DeviceType), new XElement(Device + "friendlyName", receiver.DeviceName),
            new XElement(Device + "manufacturer", "Liuguang Cinema"), new XElement(Device + "modelName", "Liuguang Cinema"),
            new XElement(Device + "modelDescription", "DLNA Digital Media Renderer"), new XElement(Device + "modelNumber", "2"),
            new XElement(Dlna + "X_DLNADOC", "DMR-1.50"), new XElement(Device + "UDN", uuid),
            new XElement(Device + "serviceList", Services.Select(name => new XElement(Device + "service",
                new XElement(Device + "serviceType", ServiceType(name)),
                new XElement(Device + "serviceId", "urn:upnp-org:serviceId:" + name),
                new XElement(Device + "SCPDURL", $"/upnp/{name}/description.xml"),
                new XElement(Device + "controlURL", $"/upnp/{name}/control"),
                new XElement(Device + "eventSubURL", $"/upnp/{name}/events"))))));

    private static XElement Version(XNamespace ns) => new(ns + "specVersion", new XElement(ns + "major", 1), new XElement(ns + "minor", 0));

    private static XElement ServiceDescription(string service)
    {
        var actions = service switch
        {
            "AVTransport" => TransportActions,
            "RenderingControl" => RenderingActions,
            _ => ConnectionActions
        };
        var variables = new SortedSet<string>(StringComparer.Ordinal);
        if (service != "ConnectionManager") variables.Add("LastChange");
        var actionList = new XElement(Scpd + "actionList");
        foreach (var definition in actions)
        {
            var parts = definition.Split([':', ';']);
            var arguments = new XElement(Scpd + "argumentList");
            for (var index = 1; index < parts.Length; index++)
            {
                foreach (var descriptor in parts[index].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var pair = descriptor.Split('=', 2);
                    var variable = pair.Length > 1 ? pair[1] : pair[0] == "InstanceID" ? "A_ARG_TYPE_InstanceID" : pair[0];
                    variables.Add(variable);
                    arguments.Add(new XElement(Scpd + "argument", new XElement(Scpd + "name", pair[0]),
                        new XElement(Scpd + "direction", index == 1 ? "in" : "out"), new XElement(Scpd + "relatedStateVariable", variable)));
                }
            }
            var action = new XElement(Scpd + "action", new XElement(Scpd + "name", parts[0]));
            if (arguments.HasElements) action.Add(arguments);
            actionList.Add(action);
        }
        return new XElement(Scpd + "scpd", Version(Scpd), actionList, new XElement(Scpd + "serviceStateTable", variables.Select(StateVariable)));
    }

    private static XElement StateVariable(string name)
    {
        var evented = name is "LastChange" or "SourceProtocolInfo" or "SinkProtocolInfo" or "CurrentConnectionIDs";
        var type = name switch
        {
            "A_ARG_TYPE_InstanceID" or "CurrentTrack" or "NumberOfTracks" => "ui4",
            "A_ARG_TYPE_ConnectionID" or "A_ARG_TYPE_RcsID" or "A_ARG_TYPE_AVTransportID" or "RelativeCounterPosition" or "AbsoluteCounterPosition" => "i4",
            "Volume" => "ui2",
            "Mute" => "boolean",
            "AVTransportURI" or "NextAVTransportURI" or "CurrentTrackURI" => "uri",
            _ => "string"
        };
        var variable = new XElement(Scpd + "stateVariable", new XAttribute("sendEvents", evented ? "yes" : "no"),
            new XElement(Scpd + "name", name), new XElement(Scpd + "dataType", type));
        if (name == "Volume")
            variable.Add(new XElement(Scpd + "allowedValueRange", new XElement(Scpd + "minimum", 0),
                new XElement(Scpd + "maximum", 100), new XElement(Scpd + "step", 1)));
        string[] allowed = name switch
        {
            "A_ARG_TYPE_Channel" => ["Master"],
            "A_ARG_TYPE_SeekMode" => ["REL_TIME", "ABS_TIME"],
            "A_ARG_TYPE_PresetName" => ["FactoryDefaults"],
            "TransportPlaySpeed" => ["1"],
            _ => []
        };
        if (allowed.Length > 0)
            variable.Add(new XElement(Scpd + "allowedValueList", allowed.Select(value => new XElement(Scpd + "allowedValue", value))));
        return variable;
    }

    private async Task ReadActionAsync(HttpContext context, string service)
    {
        const int maxSoapBytes = 65_536;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limit) limit.MaxRequestBodySize = maxSoapBytes;
        var requestedAction = context.Request.Headers["SOAPAction"].ToString().Trim().Trim('"');
        var serviceType = ServiceType(service);
        if (context.Request.ContentLength is 0 or > maxSoapBytes || !requestedAction.StartsWith(serviceType + "#", StringComparison.OrdinalIgnoreCase))
        {
            await FaultAsync(context, 401, "Invalid Action").ConfigureAwait(false);
            return;
        }

        XElement? action;
        try
        {
            using var reader = XmlReader.Create(context.Request.Body, new XmlReaderSettings
            { Async = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = maxSoapBytes });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, context.RequestAborted).ConfigureAwait(false);
            action = document.Root?.Element(Soap + "Body")?.Elements().SingleOrDefault();
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or BadHttpRequestException)
        {
            await FaultAsync(context, 402, "Invalid Args").ConfigureAwait(false);
            return;
        }
        if (action is null || !action.Name.NamespaceName.Equals(serviceType, StringComparison.OrdinalIgnoreCase) ||
            !requestedAction.Equals(serviceType + "#" + action.Name.LocalName, StringComparison.OrdinalIgnoreCase))
        {
            await FaultAsync(context, 401, "Invalid Action").ConfigureAwait(false);
            return;
        }
        var reply = Invoke(service, action, context.Connection.RemoteIpAddress!);
        if (reply.Payload is { } payload)
            await XmlAsync(context, Envelope(payload)).ConfigureAwait(false);
        else await FaultAsync(context, reply.Error, reply.Description).ConfigureAwait(false);
    }

    private ActionReply Invoke(string service, XElement action, IPAddress sender)
    {
        var name = action.Name.LocalName;
        string Arg(string key) => action.Elements().FirstOrDefault(element => element.Name.LocalName == key)?.Value.Trim() ?? "";
        ActionReply Reply(params object[] values) => new(new XElement(ServiceTypeNamespace(service) + (name + "Response"), values));
        ActionReply Control(CastOperation operation, double value = 0) =>
            receiver.Control(sender, operation, value) ? Reply() : new(701, "Transition Not Available");
        var (state, media) = receiver.ReadStatus(sender);
        if (service == "ConnectionManager")
        {
            return name switch
            {
                "GetProtocolInfo" => Reply(Field("Source", ""), Field("Sink", Protocols)),
                "GetCurrentConnectionIDs" => Reply(Field("ConnectionIDs", "0")),
                "GetCurrentConnectionInfo" when Arg("ConnectionID") == "0" => Reply(Field("RcsID", 0), Field("AVTransportID", 0),
                    Field("ProtocolInfo", ""), Field("PeerConnectionManager", ""), Field("PeerConnectionID", -1), Field("Direction", "Input"), Field("Status", "OK")),
                "GetCurrentConnectionInfo" => new(706, "Invalid Connection Reference"),
                _ => new(401, "Invalid Action")
            };
        }

        if (Arg("InstanceID") is not ("" or "0")) return new(service == "RenderingControl" ? 702 : 718, "Invalid InstanceID");
        if (service == "RenderingControl")
        {
            if (Arg("Channel") is not ("" or "Master")) return new(402, "Invalid Channel");
            return name switch
            {
                "ListPresets" => Reply(Field("CurrentPresetNameList", "FactoryDefaults")),
                "SelectPreset" when Arg("PresetName") == "FactoryDefaults" => receiver.Control(sender, CastOperation.Volume, 100)
                    ? Control(CastOperation.Mute, 0) : Reply(),
                "GetVolume" => Reply(Field("CurrentVolume", state.Volume)),
                "GetMute" => Reply(Field("CurrentMute", state.Muted ? 1 : 0)),
                "SetMute" when Arg("DesiredMute") is "1" or "0" or "true" or "false" =>
                    Control(CastOperation.Mute, Arg("DesiredMute") is "true" or "1" ? 1 : 0),
                "SetVolume" when int.TryParse(Arg("DesiredVolume"), NumberStyles.None, CultureInfo.InvariantCulture, out var volume) =>
                    Control(CastOperation.Volume, Math.Clamp(volume, 0, 100)),
                "SetVolume" or "SetMute" or "SelectPreset" => new(402, "Invalid Args"),
                _ => new(401, "Invalid Action")
            };
        }

        var mediaUri = media?.AbsoluteUri ?? "";
        var track = state.State == "NO_MEDIA_PRESENT" ? 0 : 1;
        switch (name)
        {
            case "SetAVTransportURI":
                if (!CastNetwork.TryReadMediaUri(Arg("CurrentURI"), out var video)) return new(716, "Resource Not Found");
                var metadata = Arg("CurrentURIMetaData");
                var (title, music) = ReadMetadata(metadata);
                var offered = receiver.Offer(new CastOffer(Guid.NewGuid(), title, sender, video, null, music || AudioMedia.IsAudio(video.AbsoluteUri)));
                return offered == CastOfferResult.Ready ? Reply() : new(705, "Transport Locked");
            case "Play": return Arg("Speed") is "" or "1" ? Control(CastOperation.Play) : new(717, "Play Speed Not Supported");
            case "Pause": return Control(CastOperation.Pause);
            case "Stop": return Control(CastOperation.Stop);
            case "Seek":
                if (Arg("Unit") is not ("REL_TIME" or "ABS_TIME")) return new(710, "Seek Mode Not Supported");
                return TryReadTime(Arg("Target"), out var seconds) ? Control(CastOperation.Seek, seconds) : new(711, "Illegal Seek Target");
            case "GetTransportInfo":
                return Reply(Field("CurrentTransportState", state.State), Field("CurrentTransportStatus", "OK"), Field("CurrentSpeed", "1"));
            case "GetPositionInfo":
                return Reply(Field("Track", track), Field("TrackDuration", FormatTime(state.Duration)), Field("TrackMetaData", ""),
                    Field("TrackURI", mediaUri), Field("RelTime", FormatTime(state.Position)), Field("AbsTime", FormatTime(state.Position)),
                    Field("RelCount", int.MaxValue), Field("AbsCount", int.MaxValue));
            case "GetMediaInfo":
                return Reply(Field("NrTracks", track), Field("MediaDuration", FormatTime(state.Duration)), Field("CurrentURI", mediaUri),
                    Field("CurrentURIMetaData", ""), Field("NextURI", ""), Field("NextURIMetaData", ""), Field("PlayMedium", "NETWORK"),
                    Field("RecordMedium", "NOT_IMPLEMENTED"), Field("WriteStatus", "NOT_IMPLEMENTED"));
            case "GetDeviceCapabilities":
                return Reply(Field("PlayMedia", "NETWORK"), Field("RecMedia", "NOT_IMPLEMENTED"), Field("RecQualityModes", "NOT_IMPLEMENTED"));
            case "GetTransportSettings": return Reply(Field("PlayMode", "NORMAL"), Field("RecQualityMode", "NOT_IMPLEMENTED"));
            case "GetCurrentTransportActions":
                return Reply(Field("Actions", track == 0 ? "" : state.CanSeek ? "Play,Pause,Stop,Seek" : "Play,Pause,Stop"));
            default: return new(401, "Invalid Action");
        }
    }

    private static XNamespace ServiceTypeNamespace(string name) => ServiceType(name);
    private static XElement Field(string key, object value) => new(key, value);

    internal static string FormatTime(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}");

    internal static bool TryReadTime(string target, out double seconds)
    {
        seconds = 0;
        var parts = target.Split(':');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h) || h > 99999 ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m >= 60 ||
            !double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var s) || s is not (>= 0 and < 60))
            return false;
        seconds = h * 3600d + m * 60d + s;
        return true;
    }

    private static (string Title, bool Music) ReadMetadata(string metadata)
    {
        if (metadata.Length == 0) return (CastNetwork.CleanTitle(null), false);
        try
        {
            using var input = new StringReader(metadata);
            using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 32_768 });
            var elements = XDocument.Load(reader).Descendants();
            var title = elements.FirstOrDefault(item => item.Name.LocalName == "title")?.Value;
            var mediaClass = elements.FirstOrDefault(item => item.Name.LocalName == "class")?.Value;
            return (CastNetwork.CleanTitle(title), mediaClass?.StartsWith("object.item.audioItem", StringComparison.OrdinalIgnoreCase) == true);
        }
        catch (XmlException) { return (CastNetwork.CleanTitle(null), false); }
    }

    private static XElement Envelope(XElement payload) => new(Soap + "Envelope",
        new XAttribute(XNamespace.Xmlns + "s", Soap), new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
        new XElement(Soap + "Body", payload));

    private static Task FaultAsync(HttpContext context, int code, string reason)
    {
        context.Response.StatusCode = 500;
        XNamespace upnp = "urn:schemas-upnp-org:control-1-0";
        return XmlAsync(context, Envelope(new XElement(Soap + "Fault", new XElement("faultcode", "s:Client"),
            new XElement("faultstring", "UPnPError"), new XElement("detail", new XElement(upnp + "UPnPError",
                new XElement(upnp + "errorCode", code), new XElement(upnp + "errorDescription", reason))))));
    }

    private static Task XmlAsync(HttpContext context, XElement payload)
    {
        context.Response.ContentType = "text/xml; charset=utf-8";
        var data = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + payload.ToString(SaveOptions.DisableFormatting));
        context.Response.ContentLength = data.Length;
        return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask : context.Response.Body.WriteAsync(data, context.RequestAborted).AsTask();
    }

    public void NotifyChanged() => _events.NotifyChanged();
    public ValueTask DisposeAsync() => _events.DisposeAsync();

    private readonly record struct ActionReply(XElement? Payload, int Error = 0, string Description = "")
    {
        public ActionReply(int error, string description) : this(null, error, description) { }
    }
}
