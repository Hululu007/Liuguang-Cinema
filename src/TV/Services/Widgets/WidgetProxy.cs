using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Widgets;

// Configured by the application only. The script cannot read this object, set proxy
// headers or choose an endpoint. Both CONNECT and SOCKS use the checked IP literal.
internal sealed class WidgetProxy(string address, string username, string password)
{
    public string Address { get; } = address;
    public string Username { get; } = username;
    public string Password { get; } = password;

    internal Uri Endpoint()
    {
        if (!Uri.TryCreate(Address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5") || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port is <= 0 or > 65535 ||
            uri.Host.Length == 0 || Username.Contains(':') || Username.Any(char.IsControl) || Password.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(Username) > 255 || Encoding.UTF8.GetByteCount(Password) > 255 ||
            (Username.Length == 0) != (Password.Length == 0))
            throw new InvalidDataException("请填写代理地址和端口，账号与密码需成对填写。");
        if (Username.Length != 0 && !uri.IsLoopback && uri.Scheme != "https")
            throw new InvalidDataException("远程代理使用账号密码时请选择 HTTPS。");
        return uri;
    }

    private static string PathFor(WidgetPackage p) => Path.Combine(AppPaths.Root,"widget-network",
        WidgetFormat.Hash(p.Info.Id + "\n" + p.Digest) + ".bin");

    internal static string? Read(WidgetPackage p)
    {
        var path = PathFor(p);
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    internal static WidgetProxy Decode(string saved)
    {
        var proxy = JsonSerializer.Deserialize<WidgetProxy>(SecretStore.Unprotect(saved)) ?? throw new InvalidDataException("代理配置无效");
        proxy.Endpoint();
        return proxy;
    }
    internal static void Clear(WidgetPackage p)
    {
        var path = PathFor(p);
        if (File.Exists(path)) File.Delete(path);
    }
    internal void Save(WidgetPackage p)
    {
        Endpoint();
        var path = PathFor(p);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp,SecretStore.Protect(JsonSerializer.Serialize(this)));
            File.Move(tmp,path,true);
        }
        finally { File.Delete(tmp); }
    }

    internal async ValueTask<Stream> OpenAsync(IPEndPoint target, CancellationToken token)
    {
        var proxy = Endpoint();
        if (proxy.Scheme != "socks5")
        {
            var auth = Username.Length == 0 ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(Username+":"+Password));
            return await PublicHttpRoute.OpenTunnelAsync(proxy, target, token, auth).ConfigureAwait(false);
        }
        var socket = new Socket(SocketType.Stream,ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(proxy.IdnHost,proxy.Port,token).ConfigureAwait(false);
            var transport = new NetworkStream(socket, ownsSocket:true);
            var method = (byte)(Username.Length > 0 ? 2 : 0);
            await transport.WriteAsync(new byte[]{5,1,method},token).ConfigureAwait(false);
            var reply = new byte[4];
            await transport.ReadExactlyAsync(reply.AsMemory(0,2),token).ConfigureAwait(false);
            if (reply[0] != 5 || reply[1] != method) throw new HttpRequestException("代理认证方式不匹配");
            if (method == 2)
            {
                var user = Encoding.UTF8.GetBytes(Username);
                var pass = Encoding.UTF8.GetBytes(Password);
                byte[] auth = [1,(byte)user.Length,..user,(byte)pass.Length,..pass];
                await transport.WriteAsync(auth, token).ConfigureAwait(false);
                await transport.ReadExactlyAsync(reply.AsMemory(0,2),token).ConfigureAwait(false);
                if (reply[0]!=1 || reply[1]!=0) throw new HttpRequestException("代理认证失败");
            }
            var ip = target.Address.GetAddressBytes();
            byte[] request = [5,1,0,(byte)(ip.Length==4?1:4),..ip,(byte)(target.Port>>8),(byte)target.Port];
            await transport.WriteAsync(request,token).ConfigureAwait(false);
            await transport.ReadExactlyAsync(reply,token).ConfigureAwait(false);
            if (reply[0]!=5 || reply[1]!=0 || reply[2]!=0) throw new HttpRequestException("代理拒绝连接");
            var length = reply[3] switch { 1=>4, 4=>16, 3=>0, _=>throw new HttpRequestException("代理响应无效") };
            if (length == 0)
            {
                await transport.ReadExactlyAsync(reply.AsMemory(0,1),token).ConfigureAwait(false);
                length = reply[0];
            }
            await transport.ReadExactlyAsync(new byte[length+2],token).ConfigureAwait(false);
            return transport;
        }
        catch { socket.Dispose(); throw; }
    }
}