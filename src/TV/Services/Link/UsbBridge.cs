using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TV.Services.Link;

/// <summary>
/// Limited ADB smart-socket client. Only the physical USB transport of the local server is
/// eligible. The only device operation is one fixed reverse mapping. No shell, device picker,
/// network ADB, USB network adapter or change to another program's forwarding rules.
/// </summary>
internal sealed class UsbBridge
{
    private const string Device = "tcp:41767";
    private readonly string _computer;
    private readonly Func<CancellationToken,Task<Stream>> _select;
    private bool _owned;

    internal UsbBridge(Func<CancellationToken,Task<Stream>>? select = null, int port = LinkWire.CablePort)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _select = select ?? SelectUsbAsync;
        _computer = "tcp:" + port.ToString(CultureInfo.InvariantCulture);
    }

    internal sealed class NotReady(string reason) : IOException(reason);

    private static async Task<Stream> SelectUsbAsync(CancellationToken token)
    {
        var socket = new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback,5037,token).ConfigureAwait(false);
            var stream = new NetworkStream(socket,ownsSocket:true);
            await RequestAsync(stream,"host:transport-usb",token).ConfigureAwait(false);
            return stream;
        }
        catch { socket.Dispose(); throw; }
    }

    private static async Task<string> ReadAsync(Stream stream, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes,token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<string> DataAsync(Stream stream, CancellationToken token)
    {
        var header = await ReadAsync(stream,4,token).ConfigureAwait(false);
        if (!ushort.TryParse(header,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var length))
            throw new InvalidDataException();
        return await ReadAsync(stream,length,token).ConfigureAwait(false);
    }

    private static async Task AckAsync(Stream stream, CancellationToken token)
    {
        var ack = await ReadAsync(stream,4,token).ConfigureAwait(false);
        if (ack=="OKAY") return;
        if (ack!="FAIL") throw new InvalidDataException();
        var error = await DataAsync(stream,token).ConfigureAwait(false);
        // Device IDs and daemon error details do not go to the UI or diagnostics.
        bool Has(string word) => error.Contains(word,StringComparison.OrdinalIgnoreCase);
        throw new NotReady(Has("unauthorized") || Has("authenticating") ?
            "请解锁手机，确认这台电脑的 USB 调试授权" : Has("more than one") ?
            "请只保留一台通过 USB 线连接的安卓设备" : Has("offline") ?
            "手机暂时离线，请重新连接数据线" : Has("rebind") || Has("bind") || Has("in use") ?
            "手机端口 41767 正在使用，请先关闭占用它的连接" :
            "请用数据线连接手机，打开 USB 调试并确认授权");
    }

    private static async Task RequestAsync(Stream stream,string command,CancellationToken token)
    {
        var bytes=Encoding.ASCII.GetBytes(command.Length.ToString("x4",CultureInfo.InvariantCulture)+command);
        await stream.WriteAsync(bytes,token).ConfigureAwait(false);
        await AckAsync(stream,token).ConfigureAwait(false);
    }

    private async Task<bool> CheckAsync(CancellationToken token)
    {
        using var stream=await _select(token).ConfigureAwait(false);
        await RequestAsync(stream,"reverse:list-forward",token).ConfigureAwait(false);
        var listing=await DataAsync(stream,token).ConfigureAwait(false);
        var found=false;
        foreach (var line in listing.Split('\n',StringSplitOptions.RemoveEmptyEntries))
        {
            var parts=line.Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length!=3 || parts[1]!=Device) continue;
            if (parts[2]!=_computer || found)
                throw new NotReady("USB 端口已被其他服务占用，原连接已保留");
            found=true;
        }
        return found;
    }

    private async Task ChangeAsync(bool install,CancellationToken token)
    {
        using var stream=await _select(token).ConfigureAwait(false);
        var command=install ? $"reverse:forward:norebind:{Device};{_computer}" : $"reverse:killforward:{Device}";
        await RequestAsync(stream,command,token).ConfigureAwait(false);
        await AckAsync(stream,token).ConfigureAwait(false);
    }

    internal async Task EnsureAsync(CancellationToken token)
    {
        if (await CheckAsync(token).ConfigureAwait(false)) return;
        // Mark ownership before sending the install command so a cancellation that lands
        // after the server applied it still cleans up in the finally path.
        _owned=true;
        await ChangeAsync(true,token).ConfigureAwait(false);
        if (!await CheckAsync(token).ConfigureAwait(false))
            throw new NotReady("正在等待手机建立 USB 通道");
    }

    internal async Task RemoveAsync(CancellationToken token)
    {
        if (!_owned) return;
        _owned=false;
        if (await CheckAsync(token).ConfigureAwait(false))
            await ChangeAsync(false,token).ConfigureAwait(false);
    }
}
