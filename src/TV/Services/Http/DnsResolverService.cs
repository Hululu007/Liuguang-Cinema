using System.Collections.Concurrent;
using System.Net;
using System.Globalization;
using System.Security.Cryptography;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TV.Services.Persistence;

namespace TV.Services.Http;

public sealed class DnsResolverService : IDisposable
{
    private sealed record Entry(Lazy<Task<IPAddress[]>> Task, DateTimeOffset ExpiresAt);
    private static readonly Dictionary<int, string[]> UdpProviders = new()
    {
        [3] = ["114.114.114.114", "114.114.115.115"],
        [4] = ["101.198.198.198", "101.198.199.200"],
        [5] = ["180.76.76.76"]
    };
    private readonly DatabaseService _database;
    private readonly bool _ownsDatabase;
    private readonly ConcurrentDictionary<string, Entry> _cache = new();
    private readonly HttpClient _doh = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private int _cachedProvider;
    private long _providerCachedAtTick;

    public DnsResolverService(DatabaseService database, bool ownsDatabase = false)
    {
        _database = database;
        _ownsDatabase = ownsDatabase;
    }

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        if (IPAddress.TryParse(host, out var address)) return await ConnectAsync(address, context.DnsEndPoint.Port, token).ConfigureAwait(false);
        var provider = IsLocalOrLanHost(host) ? 0 : await ProviderAsync(token).ConfigureAwait(false);
        if (provider != 0)
        {
            try
            {
                var addresses = await ResolveAsync(host, provider, token).ConfigureAwait(false);
                foreach (var item in addresses)
                {
                    token.ThrowIfCancellationRequested();
                    try { return await ConnectAsync(item, context.DnsEndPoint.Port, token).ConfigureAwait(false); }
                    catch (Exception) when (item != addresses[^1] && !token.IsCancellationRequested) { }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { Diagnostics.Log("DNS fallback: " + ex.Message); }
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, context.DnsEndPoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsLocalOrLanHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!host.Contains('.')) return true; // single-label NetBIOS / LAN hostnames
        return host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken token)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<int> ProviderAsync(CancellationToken token)
    {
        var now = Environment.TickCount64;
        var cachedAt = Volatile.Read(ref _providerCachedAtTick);
        if (cachedAt != 0 && now - cachedAt < 5_000)
            return Volatile.Read(ref _cachedProvider);
        var provider = int.TryParse(await _database.GetSettingAsync("network.dns", token).ConfigureAwait(false), out var value)
            ? Math.Clamp(value, 0, 5) : 0;
        Volatile.Write(ref _cachedProvider, provider);
        Volatile.Write(ref _providerCachedAtTick, Environment.TickCount64);
        return provider;
    }

    private Task<IPAddress[]> ResolveAsync(string host, int provider, CancellationToken token)
    {
        var key = $"{provider}:{host}";
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
            return cached.Task.Value.WaitAsync(token);

        if (_cache.Count >= 256)
        {
            foreach (var pair in _cache)
                if (pair.Value.ExpiresAt <= now) _cache.TryRemove(pair.Key, out _);
            if (_cache.Count >= 256)
                foreach (var pair in _cache.OrderBy(p => p.Value.ExpiresAt).Take(_cache.Count - 200))
                    _cache.TryRemove(pair.Key, out _);
        }

        var fresh = new Entry(new Lazy<Task<IPAddress[]>>(() => ResolveCoreAsync(host, provider), LazyThreadSafetyMode.ExecutionAndPublication), now.AddMinutes(10));
        var active = cached is not null
            ? (_cache.TryUpdate(key, fresh, cached) ? fresh : _cache.GetOrAdd(key, fresh))
            : _cache.GetOrAdd(key, fresh);
        return active.Task.Value.WaitAsync(token);
    }

    private async Task<IPAddress[]> ResolveCoreAsync(string host, int provider)
    {
        try
        {
            var addresses = provider is 1 or 2 ? await ResolveDohAsync(host, provider).ConfigureAwait(false) : await ResolveUdpAsync(host, provider).ConfigureAwait(false);
            if (addresses.Length == 0) throw new InvalidDataException("没有可用的 A 记录。");
            return addresses;
        }
        catch
        {
            _cache.TryRemove($"{provider}:{host}", out _);
            throw;
        }
    }

    private Task<IPAddress[]> ResolveDohAsync(string host, int provider) => QueryDohAsync(_doh, host, provider);

    internal static async Task<IPAddress[]> QueryDohAsync(HttpClient client, string host, int provider, CancellationToken token = default)
    {
        var endpoint = provider switch
        {
            1 => "https://dns.alidns.com/resolve",
            WidgetPublicDns => "https://cloudflare-dns.com/dns-query",
            _ => "https://doh.pub/dns-query"
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "?name=" + Uri.EscapeDataString(host) + "&type=A");
        request.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return ParseDohResponse(await ReadBoundedBytesAsync(response.Content, 64 * 1024, token).ConfigureAwait(false), host);
    }

    internal const int WidgetPublicDns = 10;

    internal static IPAddress[] ParseDohResponse(byte[] content, string host)
    {
        using var json = JsonDocument.Parse(content);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Status", out var status) ||
            status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code) || code != 0) return [];
        bool MatchesQuestion(JsonElement question) => question.ValueKind == JsonValueKind.Object &&
            question.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
            string.Equals(name.GetString()?.TrimEnd('.'), host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
        if (!root.TryGetProperty("Question", out var questions) || !(MatchesQuestion(questions) ||
            questions.ValueKind == JsonValueKind.Array && questions.EnumerateArray().Any(MatchesQuestion))) return [];
        if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array) return [];
        return answers.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.TryGetInt32(out var number) && number == 1)
            .Select(item => item.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String ? data.GetString() : null)
            .Where(value => IPAddress.TryParse(value, out _)).Select(value => IPAddress.Parse(value!)).ToArray();
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int limit, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return memory.ToArray();
            if (memory.Length + read > limit) throw new InvalidDataException("DoH 响应超过安全上限。");
            memory.Write(buffer, 0, read);
        }
    }

    private static async Task<IPAddress[]> ResolveUdpAsync(string host, int provider)
    {
        if (!UdpProviders.TryGetValue(provider, out var servers)) return [];
        var query = BuildQuery(host, out var id);
        foreach (var server in servers)
        {
            try
            {
                using var udp = new UdpClient();
                udp.Connect(IPAddress.Parse(server), 53);
                await udp.SendAsync(query, query.Length).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                var response = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                var addresses = ParseResponse(response.Buffer, id);
                if (addresses.Length > 0) return addresses;
            }
            catch (Exception ex) when (ex is TimeoutException or SocketException or IOException) { }
        }
        return [];
    }

    private static byte[] BuildQuery(string host, out ushort id)
    {
        Span<byte> random = stackalloc byte[2];
        RandomNumberGenerator.Fill(random);
        id = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(random);
        if (id == 0) id = 1;
        using var memory = new MemoryStream();
        void U16(ushort value) { memory.WriteByte((byte)(value >> 8)); memory.WriteByte((byte)value); }
        U16(id); U16(0x0100); U16(1); U16(0); U16(0); U16(0);
        var asciiHost = new IdnMapping().GetAscii(host.TrimEnd('.'));
        if (asciiHost.Length is 0 or > 255) throw new ArgumentException("DNS 主机名长度无效。", nameof(host));
        foreach (var label in asciiHost.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new ArgumentException("DNS 标签长度无效。", nameof(host));
            memory.WriteByte((byte)bytes.Length);
            memory.Write(bytes);
        }
        memory.WriteByte(0); U16(1); U16(1);
        return memory.ToArray();
    }

    private static IPAddress[] ParseResponse(byte[] data, ushort id)
    {
        if (data.Length < 12 || data[0] != id >> 8 || data[1] != (byte)id ||
            (data[2] & 0x80) == 0 || (data[3] & 0x0F) != 0) return [];
        var questions = data[4] << 8 | data[5];
        var answers = data[6] << 8 | data[7];
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            offset = SkipName(data, offset);
            if (offset < 0 || offset + 4 > data.Length) return [];
            offset += 4;
        }
        var result = new List<IPAddress>();
        for (var i = 0; i < answers; i++)
        {
            offset = SkipName(data, offset);
            if (offset < 0 || offset + 10 > data.Length) break;
            var type = data[offset] << 8 | data[offset + 1];
            var answerClass = data[offset + 2] << 8 | data[offset + 3];
            var length = data[offset + 8] << 8 | data[offset + 9];
            offset += 10;
            if (offset + length > data.Length) break;
            if (type == 1 && answerClass == 1 && length == 4) result.Add(new IPAddress(data[offset..(offset + 4)]));
            offset += length;
        }
        return result.ToArray();
    }

    private static int SkipName(byte[] data, int offset)
    {
        while (offset >= 0 && offset < data.Length)
        {
            var length = data[offset++];
            if (length == 0) return offset;
            if ((length & 0xC0) == 0xC0) return offset < data.Length ? offset + 1 : -1;
            if ((length & 0xC0) != 0 || length > 63 || offset + length > data.Length) return -1;
            offset += length;
        }
        return -1;
    }

    public void Dispose()
    {
        _doh.Dispose();
        if (_ownsDatabase) _database.Dispose();
    }
}
