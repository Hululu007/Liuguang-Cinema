using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TV.Services.Casting;

internal sealed record CastInterface(IPAddress Address, int Index, int PrefixLength, string Name)
{
    // Tethering adapters are Ethernet to Windows. Use the driver name only to suggest
    // a candidate in the picker, never to broaden interface or address permissions.
    private static readonly string[] TetherDrivers = ["Remote NDIS", "RNDIS", "UsbNcm", "USB NCM", "USB Tethering"];
    public bool UsbTether { get; init; }
#if WINUI_PLAYBACK_QA
    internal bool SameMachineOnly { get; init; }
#endif

    public bool Contains(IPAddress? remote)
    {
        // Loopback can only be selected by an isolated test listener. Production
        // enumeration only returns physical LAN addresses, never loopback.
#if WINUI_PLAYBACK_QA
        if (SameMachineOnly) return Address.Equals(remote);
#endif
        if (Address.Equals(IPAddress.Loopback)) return Address.Equals(remote);
        if (remote is null || !IsPrivateAddress(remote)) return false;
        var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
        var peer = BinaryPrimitives.ReadUInt32BigEndian(remote.GetAddressBytes());
        var hostMask = PrefixLength == 32 ? 0u : uint.MaxValue >> PrefixLength;
        var host = peer & hostMask;
        return (local & ~hostMask) == (peer & ~hostMask)
            && (PrefixLength >= 31 || host != 0 && host != hostMask);
    }

    public static CastInterface[] ReadAvailable()
    {
        var items = new List<(NetworkInterface Adapter, IPInterfaceProperties Properties, int Ipv4Index)>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet))
                continue;
            try
            {
                var props = adapter.GetIPProperties();
                var ipv4 = props.GetIPv4Properties();
                if (ipv4 is null) continue;
                items.Add((adapter, props, ipv4.Index));
            }
            catch (NetworkInformationException) { }
            catch (PlatformNotSupportedException) { }
        }
        return items
            .OrderByDescending(item => item.Properties.GatewayAddresses.Any(gateway =>
                gateway.Address.AddressFamily == AddressFamily.InterNetwork))
            .ThenByDescending(item => item.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .SelectMany(item => item.Properties.UnicastAddresses
                .Where(address => IsPrivateAddress(address.Address) && address.PrefixLength is > 0 and < 32)
                .Select(address => new CastInterface(address.Address, item.Ipv4Index,
                    address.PrefixLength, item.Adapter.Name)
                {
                    UsbTether = TetherDrivers
                        .Any(tag => item.Adapter.Description.Contains(tag, StringComparison.OrdinalIgnoreCase))
                }))
            .DistinctBy(network => network.Address)
            .ToArray();
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168;
    }
}
