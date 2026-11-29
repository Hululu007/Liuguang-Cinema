using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TV.Services.Casting;

internal sealed record CastInterface(IPAddress Address, int Index, int PrefixLength, string Name)
{
    public bool Contains(IPAddress? remote)
    {
        if (remote is null || !IsPrivateAddress(remote)) return false;
        var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
        var peer = BinaryPrimitives.ReadUInt32BigEndian(remote.GetAddressBytes());
        var hostMask = PrefixLength == 32 ? 0u : uint.MaxValue >> PrefixLength;
        var host = peer & hostMask;
        return (local & ~hostMask) == (peer & ~hostMask)
            && (PrefixLength >= 31 || host != 0 && host != hostMask);
    }

    public static CastInterface[] ReadAvailable() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
            adapter.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
        .Select(adapter => (Adapter: adapter, Properties: adapter.GetIPProperties()))
        .OrderByDescending(item => item.Properties.GatewayAddresses.Any(gateway =>
            gateway.Address.AddressFamily == AddressFamily.InterNetwork))
        .ThenByDescending(item => item.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
        .SelectMany(item => item.Properties.UnicastAddresses
            .Where(address => IsPrivateAddress(address.Address) && address.PrefixLength is > 0 and <= 32)
            .Select(address => new CastInterface(address.Address, item.Properties.GetIPv4Properties().Index,
                address.PrefixLength, item.Adapter.Name)))
        .DistinctBy(network => network.Address)
        .ToArray();

    private static bool IsPrivateAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168;
    }
}
