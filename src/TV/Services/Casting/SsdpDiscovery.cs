using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace TV.Services.Casting;

internal sealed class SsdpDiscovery(CastNetwork receiver, string uuid)
{
    private const string Server = "Windows/10 UPnP/1.0 LiuguangCinema/3.0";
    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.255.250"), 1900);
    private readonly string[] _targets = [DlnaRenderer.DeviceType, "upnp:rootdevice", uuid,
        .. DlnaRenderer.Services.Select(DlnaRenderer.ServiceType)];
    private readonly Channel<bool> _networkChanges = Channel.CreateBounded<bool>(1);

    private readonly Channel<bool> _announce = Channel.CreateBounded<bool>(1);
    internal void Refresh()
    {
        _networkChanges.Writer.TryWrite(true);
        _announce.Writer.TryWrite(true);
    }

    public async Task RunAsync(CancellationToken token)
    {
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var networks = CastInterface.ReadAvailable();
                    receiver.UpdateDiscovery(networks, false);
                    if (networks.Length > 0) await ListenOnNetworksAsync(networks, token).ConfigureAwait(false);
                    else await WaitForChangeAsync(networks, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or NetworkInformationException)
                {
                    Diagnostics.Log($"DLNA 发现暂不可用，稍后重试 ({ex.GetType().Name} 0x{ex.HResult:X8})");
                    await WaitForSignalAsync(_networkChanges.Reader, TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                }
                // 一个网卡变动可能连续产生多个 Windows 地址通知。
                await Task.Delay(250, token).ConfigureAwait(false);
                while (_networkChanges.Reader.TryRead(out _)) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => _networkChanges.Writer.TryWrite(true);

    private static async Task WaitForSignalAsync(ChannelReader<bool> signal, TimeSpan delay, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(delay);
        try { await signal.ReadAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    }

    private async Task WaitForChangeAsync(CastInterface[] active, CancellationToken token)
    {
        // Recover after sleep even if Windows missed the address event. DNS and VPN
        // notifications alone need not tear down usable multicast memberships.
        while (true)
        {
            await WaitForSignalAsync(_networkChanges.Reader, TimeSpan.FromSeconds(active.Length == 0 ? 3 : 25), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!active.SequenceEqual(CastInterface.ReadAvailable())) return;
        }
    }

    private async Task ListenOnNetworksAsync(CastInterface[] networks, CancellationToken token)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        listener.Bind(new IPEndPoint(IPAddress.Any, Multicast.Port));
        var routes = new List<(CastInterface Network, Socket Socket)>();
        using var rebind = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            foreach (var network in networks)
            {
                var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    sender.Bind(new IPEndPoint(network.Address, 0));
                    sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, network.Address.GetAddressBytes());
                    sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                    listener.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                        new MulticastOption(Multicast.Address, network.Address));
                    routes.Add((network, sender));
                }
                catch (SocketException ex)
                {
                    sender.Dispose();
                    Diagnostics.Log($"DLNA 网卡未加入组播 ({ex.SocketErrorCode})");
                }
            }
            if (routes.Count == 0) throw new SocketException((int)SocketError.NetworkUnreachable);
            receiver.UpdateDiscovery(networks, true);
            var receiving = ReceiveAsync(listener, routes, rebind.Token);
            var announcing = AdvertiseAsync(routes, rebind.Token);
            var changed = WaitForChangeAsync(networks, rebind.Token);
            await Task.WhenAny(receiving, announcing, changed).ConfigureAwait(false);
            await rebind.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(receiving, announcing, changed).ConfigureAwait(false); }
            catch (OperationCanceledException) when (rebind.IsCancellationRequested) { }
        }
        finally
        {
            receiver.UpdateDiscovery(networks, false);
            foreach (var (network, sender) in routes)
            {
                Announce(network, sender, alive: false);
                sender.Dispose();
            }
        }
    }

    private async Task ReceiveAsync(Socket listener, List<(CastInterface Network, Socket Socket)> routes, CancellationToken token)
    {
        var buffer = new byte[4096];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult datagram;
            try { datagram = await listener.ReceiveMessageFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false); }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            { continue; }
            if (datagram.ReceivedBytes is 0 or > 2048 || datagram.RemoteEndPoint is not IPEndPoint remote) continue;
            var index = datagram.PacketInformation.Interface;
            var destination = datagram.PacketInformation.Address;
            var route = routes.Find(item => (index == 0 || item.Network.Index == index) && item.Network.Contains(remote.Address)
                && (destination.Equals(Multicast.Address) || destination.Equals(IPAddress.Any) || destination.Equals(item.Network.Address)));
            if (route.Socket is null) continue;
            var target = ReadSearchTarget(Encoding.ASCII.GetString(buffer, 0, datagram.ReceivedBytes));
            if (target is null) continue;
            var matches = target.Equals("ssdp:all", StringComparison.OrdinalIgnoreCase)
                ? _targets : _targets.Where(item => item.Equals(target, StringComparison.OrdinalIgnoreCase));
            var replied = false;
            foreach (var match in matches)
            {
                var response = $"HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=900\r\nDATE: {DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture)}\r\n" +
                    $"EXT:\r\nLOCATION: {receiver.DeviceDescriptionAddress(route.Network)}\r\nSERVER: {Server}\r\nST: {match}\r\nUSN: {Usn(match)}\r\n\r\n";
                try
                {
                    await route.Socket.SendToAsync(Encoding.ASCII.GetBytes(response), SocketFlags.None, remote, token).ConfigureAwait(false);
                    replied = true;
                }
                catch (SocketException ex) { Diagnostics.Log($"DLNA 搜索应答失败 ({ex.SocketErrorCode})"); break; }
            }
            if (replied) receiver.RecordSearch();
        }
    }

    internal static string? ReadSearchTarget(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.TrimEntries);
        if (!lines[0].Equals("M-SEARCH * HTTP/1.1", StringComparison.OrdinalIgnoreCase)) return null;
        var discover = false;
        string? target = null;
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) break;
            var separator = line.IndexOf(':');
            if (separator <= 0) continue;
            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("MAN", StringComparison.OrdinalIgnoreCase))
                discover = value.Trim('"').Equals("ssdp:discover", StringComparison.OrdinalIgnoreCase);
            if (name.Equals("ST", StringComparison.OrdinalIgnoreCase)) target = value;
        }
        return discover && !string.IsNullOrWhiteSpace(target) ? target : null;
    }

    private async Task AdvertiseAsync(List<(CastInterface Network, Socket Socket)> routes, CancellationToken token)
    {
        for (var burst = 0; ; burst++)
        {
            foreach (var (network, socket) in routes) Announce(network, socket, alive: true);
            var interval = burst switch { 0 => 200, 1 => 650, 2 => 2200, _ => 90_000 };
            await WaitForSignalAsync(_announce.Reader, TimeSpan.FromMilliseconds(interval), token).ConfigureAwait(false);
        }
    }

    private void Announce(CastInterface network, Socket socket, bool alive)
    {
        var status = alive ? "ssdp:alive" : "ssdp:byebye";
        var details = alive ? $"CACHE-CONTROL: max-age=900\r\nLOCATION: {receiver.DeviceDescriptionAddress(network)}\r\nSERVER: {Server}\r\n" : "";
        foreach (var target in _targets)
        {
            var message = $"NOTIFY * HTTP/1.1\r\nHOST: {Multicast}\r\nNT: {target}\r\nNTS: {status}\r\nUSN: {Usn(target)}\r\n{details}\r\n";
            try { socket.SendTo(Encoding.ASCII.GetBytes(message), Multicast); }
            catch (SocketException ex) { Diagnostics.Log($"DLNA 组播通告失败 ({ex.SocketErrorCode})"); break; }
        }
    }

    private string Usn(string target) => target == uuid ? uuid : $"{uuid}::{target}";
}
