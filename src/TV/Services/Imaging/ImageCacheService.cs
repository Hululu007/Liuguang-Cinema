using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.Storage.Streams;
using TV.Services.Http;
using TV.Services.Persistence;

namespace TV.Services.Imaging;

/// <summary>
/// High-throughput, non-blocking poster and cover image cache.
/// Uses a dedicated HTTP/2 connection pool, negative caching for dead URLs,
/// bounded background normalization and UI-affine WIC decoding.
/// </summary>
public sealed partial class ImageCacheService : IDisposable
{
    private sealed class Entry(BitmapImage image, LinkedListNode<string> node, long pixels)
    {
        public BitmapImage Image { get; } = image;
        public LinkedListNode<string> Node { get; } = node;
        public long Pixels { get; } = pixels;
    }

    private sealed record DecodedImage(BitmapImage Image, long Pixels);

    private const int MaxMemoryItems = 240;
    private const long MaxMemoryPixels = 48_000_000;
    private const int MaxBytesPerImage = 8 * 1024 * 1024;
    private const int DefaultCardDecodeWidth = 352;
    private const int HighResDecodeWidth = 768;
    private const long MaxDiskCacheBytes = 200L * 1024 * 1024;
    private const int MaxDiskCacheAgeDays = 14;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(30);
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36";

    private readonly HttpClient _client;
    private readonly DispatcherQueue? _dispatcher;
    private readonly SemaphoreSlim _networkGate = new(24, 24);
    private readonly SemaphoreSlim _decodeGate = new(6, 6);
    private readonly SemaphoreSlim _diskGate = new(2, 2);
    private readonly ArtworkRequests<BitmapImage?> _pending = new();
    private readonly ArtworkRequests<ArtworkBytes?> _pendingBytes = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _memory = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();
    private readonly Lock _memoryLock = new();
    private long _memoryPixels;
    private int _downloads;
    private volatile bool _dirEnsured;
    private volatile bool _disposed;
    private long _generation;

    public ImageCacheService(DispatcherQueue? dispatcher = null, DnsResolverService? dns = null)
    {
        _dispatcher = dispatcher;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 32,
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        };
        handler.UseProxy = false; // PublicHttpRoute selects the system proxy after validation.
        handler.ConnectCallback = SourceHttpClient.ConnectPublicAsync;
        _client = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    // Keep image hints transient. Neither a cookie nor an arbitrary header can
    // enter this client. Distinct permitted variants cannot share cached bytes.
    private readonly record struct ArtworkSource(string Address, string Key, string? Referer = null, string? Agent = null)
    {
        public override string ToString() => "Artwork";
    }

    private static ArtworkSource? Identify(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 16384) return null;
        var address = Unwrap(raw);
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https"))
            return LocalArtworkPath(uri) is null ? null : new ArtworkSource(address, address);
        if (uri.UserInfo.Length != 0) return null;
        var start = FindInlineHeaderSuffix(raw);
        if (start < 0) return new ArtworkSource(address, address);

        string? referer = null, agent = null;
        void Apply(string name, string value)
        {
            value = value.Trim();
            if (value.Length is < 1 or > 2048 || value.Any(x => x < 32 || x > 126)) return;
            if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) && value.Length is >= 3 and <= 256)
                agent = value;
            if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase) && !value.Contains(' ') &&
                Uri.TryCreate(value, UriKind.Absolute, out var origin) && origin.UserInfo.Length == 0 &&
                SourceHttpClient.IsPublicHttpAddress(origin))
                referer = origin.GetLeftPart(UriPartial.Path);
        }
        foreach (var part in raw[start..].Split('@', StringSplitOptions.RemoveEmptyEntries).Take(12))
        {
            var eq = part.IndexOf('=');
            if (eq < 1) continue;
            var name = part[..eq];
            var value = part[(eq+1)..];
            if (!name.Equals("Headers", StringComparison.OrdinalIgnoreCase)) { Apply(name,value); continue; }
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(value, new() { MaxDepth = 3 });
                if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                foreach (var property in json.RootElement.EnumerateObject())
                    if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                        Apply(property.Name, property.Value.GetString() ?? "");
            }
            catch (System.Text.Json.JsonException) { /* Malformed optional hints must not discard a valid URL. */ }
        }
        if (referer is null && agent is null) return new ArtworkSource(address, address);
        var variant = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(referer + "\0" + agent)));
        return new ArtworkSource(address, "V|" + variant + "|" + address, referer, agent);
    }

    public Task<BitmapImage?> GetImageAsync(string? url, CancellationToken cancellationToken = default) =>
        GetImageAsync(url, highRes: false, cancellationToken);

    internal Task<BitmapImage?> GetWidgetImageAsync(string? url, CancellationToken cancellationToken) =>
        Widgets.WidgetNetwork.IsAllowed(url, true)
            ? LoadImageAsync(new ArtworkSource("W|" + url, "W|" + url), false, cancellationToken)
            : Task.FromResult<BitmapImage?>(null);

    public Task<BitmapImage?> GetImageAsync(string? url, bool highRes, CancellationToken cancellationToken = default)
    {
        return Identify(url) is { } artwork ? LoadImageAsync(artwork, highRes, cancellationToken)
            : Task.FromResult<BitmapImage?>(null);
    }

    internal BitmapImage? TryGetPreview(string? url)
    {
        var key = Identify(url)?.Key;
        if (_disposed || string.IsNullOrWhiteSpace(key)) return null;
        lock (_memoryLock)
            return _memory.TryGetValue("H|" + key, out var high) ? high.Image :
                _memory.TryGetValue(key, out var preview) ? preview.Image : null;
    }

    private Task<BitmapImage?> LoadImageAsync(ArtworkSource artwork, bool highRes, CancellationToken cancellationToken)
    {
        var url = artwork.Key;
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed) return Task.FromResult<BitmapImage?>(null);

        var cacheKey = highRes ? "H|" + url : url;
        lock (_memoryLock)
        {
            // A cached high-res bitmap also satisfies card-resolution requests immediately.
            if (_memory.TryGetValue(cacheKey, out var entry) || (!highRes && _memory.TryGetValue("H|" + url, out entry)))
            {
                _lru.Remove(entry.Node);
                _lru.AddFirst(entry.Node);
                return Task.FromResult<BitmapImage?>(entry.Image);
            }
        }

        if (IsCoolingDown(url)) return Task.FromResult<BitmapImage?>(null);

        var dispatcher = _dispatcher ?? TryGetCurrentDispatcher();
        var decodeWidth = highRes ? HighResDecodeWidth : DefaultCardDecodeWidth;
        var generation = Interlocked.Read(ref _generation);
        return _pending.RunAsync(RequestKey(generation, cacheKey), token => GetCoreAsync(cacheKey, artwork, decodeWidth, dispatcher, generation, token), cancellationToken);
    }

    private static string RequestKey(long generation, string key) => generation == 0 ? key : $"{generation}|{key}";

    private readonly record struct ArtworkBytes(byte[] Data, bool FromDisk);
    private sealed record WarmItem(string Key, byte[] Data, long ValidUntil);

    // Keep recently fetched bytes briefly. Rendering and disk normalization
    // run in parallel, and a card can become visible before the write finishes.
    private const int WarmLimit = 20 * 1024 * 1024;
    private readonly LinkedList<WarmItem> _warm = new();
    private int _warmBytes;
    private readonly Queue<ArtworkSource> _lookahead = new();
    private int _warming;

    private byte[]? RecentlyFetched(string key)
    {
        lock (_memoryLock)
        {
            while (_warm.Last?.Value is { } item && item.ValidUntil <= Environment.TickCount64)
            {
                _warmBytes -= item.Data.Length;
                _warm.RemoveLast();
            }
            foreach (var candidate in _warm)
                if (candidate.Key == key) return candidate.Data;
        }
        return null;
    }

    private void Remember(string url, byte[] bytes, long generation)
    {
        lock (_memoryLock)
        {
            if (_disposed || generation != _generation || bytes.Length > WarmLimit) return;
            _warm.AddFirst(new WarmItem(url, bytes, Environment.TickCount64 + 30000));
            _warmBytes += bytes.Length;
            while (_warmBytes > WarmLimit || _warm.Count > 48)
            {
                _warmBytes -= _warm.Last!.Value.Data.Length;
                _warm.RemoveLast();
            }
        }
    }

    // Never queue an entire off-screen grid behind the network semaphore.
    // At most three speculative loads compete with visible covers. Replace
    // queued work when a new page or search group becomes current.
    public void Prefetch(IEnumerable<string?> urls, int maxCount = 16)
    {
        if (_disposed || maxCount <= 0) return;
        var next = new List<ArtworkSource>();
        foreach (var raw in urls)
        {
            if (next.Count >= Math.Min(maxCount, 32)) break;
            if (Identify(raw) is not { } item || !Uri.TryCreate(item.Address, UriKind.Absolute, out var uri) ||
                !SourceHttpClient.IsPublicHttpAddress(uri) || next.Contains(item)) continue;
            var url = item.Key;
            lock (_memoryLock)
                if (_memory.ContainsKey(url) || _memory.ContainsKey("H|" + url)) continue;
            if (IsCoolingDown(url) || RecentlyFetched(url) != null || _pendingBytes.Contains(RequestKey(Interlocked.Read(ref _generation), url))) continue;
            next.Add(item);
        }
        lock (_memoryLock)
        {
            if (_disposed) return;
            _lookahead.Clear();
            foreach (var url in next) _lookahead.Enqueue(url);
            while (_warming < Math.Min(4, _lookahead.Count))
            {
                _warming++;
                _ = Task.Run(WarmAsync);
            }
        }
    }

    private async Task WarmAsync()
    {
        while (true)
        {
            ArtworkSource key;
            lock (_memoryLock)
            {
                if (_disposed || _lookahead.Count == 0)
                {
                    _warming--;
                    return;
                }
                key = _lookahead.Dequeue();
            }
            try { await GetBytesCachedAsync(key, CancellationToken.None).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Diagnostics.Log($"封面预取失败 {ex.GetType().Name}"); }
        }
    }

    private async Task<BitmapImage?> GetCoreAsync(string key, ArtworkSource source, int width, DispatcherQueue? dispatcher,
        long generation, CancellationToken token)
    {
        var url = source.Key;
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed || generation != Interlocked.Read(ref _generation)) return null;
                if (await GetBytesCachedAsync(source, token).ConfigureAwait(false) is not { } response) return null;
                await _decodeGate.WaitAsync(token).ConfigureAwait(false);
                DecodedImage? decoded;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var size = BoundedWidth(response.Data, width);
                    decoded = await DecodeBitmapAsync(response.Data, size, dispatcher, token).ConfigureAwait(false);
                    if (decoded == null)
                    {
                        // Worker thread only: WIC may lack the codec installed for this image.
                        token.ThrowIfCancellationRequested();
                        var converted = ForceTranscodeJpeg(response.Data, size);
                        if (converted != null)
                            decoded = await DecodeBitmapAsync(converted, size, dispatcher, token).ConfigureAwait(false);
                    }
                }
                finally { _decodeGate.Release(); }

                token.ThrowIfCancellationRequested();
                if (_disposed || generation != Interlocked.Read(ref _generation)) return null;
                if (decoded == null)
                {
                    // Only evict the corrupt disk entry we actually tried to
                    // decode. A cancelled bind or a network miss is not one.
                    if (pass == 0 && response.FromDisk)
                    {
                        try { File.Delete(DiskCachePath(url)); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
                        continue;
                    }
                    RecordFailure(url);
                    return null;
                }

                lock (_memoryLock)
                {
                    if (_disposed || generation != _generation) return null;
                    if (_memory.TryGetValue(key, out var existing)) return existing.Image;
                    var node = _lru.AddFirst(key);
                    _memory[key] = new Entry(decoded.Image, node, decoded.Pixels);
                    _memoryPixels += decoded.Pixels;
                    while ((_memory.Count > MaxMemoryItems || _memoryPixels > MaxMemoryPixels) && _lru.Last is { } last)
                    {
                        _lru.RemoveLast();
                        if (_memory.Remove(last.Value, out var old)) _memoryPixels -= old.Pixels;
                    }
                }
                return decoded.Image;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (!_disposed && generation == Interlocked.Read(ref _generation) && !token.IsCancellationRequested)
            {
                RecordFailure(url);
                Diagnostics.Log($"封面加载失败 {ex.GetType().Name} 0x{ex.HResult:X8}");
            }
        }
        return null;
    }

    private static int BoundedWidth(byte[] bytes, int requested)
    {
        using var stream = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return requested;
        int width = codec.Info.Width, height = codec.Info.Height;
        if (width <= 0 || height <= 0 || (long)width * height > 40_000_000 || height > (long)width * 1440)
            throw new InvalidDataException("封面尺寸异常。");
        return Math.Clamp((int)Math.Min(width, 1440L * width / height), 1, requested);
    }

    private Task<ArtworkBytes?> GetBytesCachedAsync(ArtworkSource source, CancellationToken token)
    {
        var url = source.Key;
        token.ThrowIfCancellationRequested();
        if (RecentlyFetched(url) is { } data) return Task.FromResult<ArtworkBytes?>(new ArtworkBytes(data, false));
        if (_disposed || IsCoolingDown(url)) return Task.FromResult<ArtworkBytes?>(null);
        var generation = Interlocked.Read(ref _generation);
        return _pendingBytes.RunAsync(RequestKey(generation, url), ct => LoadOrFetchBytesCoreAsync(source, generation, ct), token);
    }

    private async Task<ArtworkBytes?> LoadOrFetchBytesCoreAsync(ArtworkSource source, long generation, CancellationToken token)
    {
        var url = source.Key;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || generation != Interlocked.Read(ref _generation)) return null;
            if (RecentlyFetched(url) is { } data) return new(data, false);
            if (Uri.TryCreate(source.Address, UriKind.Absolute, out var uri) && LocalArtworkPath(uri) is { } artwork)
            {
                var artworkFile = new FileInfo(artwork);
                if (!artworkFile.Exists || artworkFile.Length is <= 12 or > Library.LocalMediaArtwork.MaxPictureBytes) return null;
                return new(await File.ReadAllBytesAsync(artwork, token).ConfigureAwait(false), false);
            }

            if (!_dirEnsured)
            {
                AppPaths.EnsureCreated();
                _dirEnsured = true;
            }
            var path = DiskCachePath(url);
            var info = new FileInfo(path);
            if (info.Exists && info.Length is > 12 and <= MaxBytesPerImage &&
                info.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-MaxDiskCacheAgeDays))
            {
                try
                {
                    var cached = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                    if (LooksLikeImage(cached)) return new(cached, true);
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var started = Environment.TickCount64;
            byte[] raw;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await _networkGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (_disposed || generation != Interlocked.Read(ref _generation)) return null;
                        raw = await FetchImageBytesAsync(source, token).ConfigureAwait(false);
                    }
                    finally { _networkGate.Release(); }
                    break;
                }
                catch (Exception ex) when (attempt == 0 && !token.IsCancellationRequested && !_disposed &&
                    !url.StartsWith("W|", StringComparison.Ordinal) && IsTransient(ex) &&
                    Environment.TickCount64 - started < 2500)
                {
                    await Task.Delay(180, token).ConfigureAwait(false);
                }
            }
            if (!LooksLikeImage(raw)) throw new InvalidDataException("图片地址返回了非图片内容。");
            token.ThrowIfCancellationRequested();
            _failed.TryRemove(url, out _);
            Remember(url, raw, generation);
            _ = Task.Run(() => PersistNormalizedToDiskAsync(path, raw, generation), CancellationToken.None);
            return new(raw, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (!_disposed && generation == Interlocked.Read(ref _generation) && !token.IsCancellationRequested)
            {
                var transient = IsTransient(ex) || ex is OperationCanceledException;
                RecordFailure(url, transient);
                Diagnostics.Log($"封面下载失败 {ex.GetType().Name} {(int?)((ex as HttpRequestException)?.StatusCode)}");
            }
            return null;
        }
    }

    private static bool IsTransient(Exception error) => error is HttpRequestException
    {
        StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout or HttpStatusCode.InternalServerError
    } or HttpRequestException
    {
        StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded
            or HttpRequestError.NameResolutionError
    } or IOException;

    private async Task<byte[]> FetchImageBytesAsync(ArtworkSource source, CancellationToken token)
    {
        var url = source.Address;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(RequestTimeout);
        if (url.StartsWith("W|", StringComparison.Ordinal))
            return await Widgets.WidgetNetwork.FetchPosterAsync(url[2..], cts.Token).ConfigureAwait(false);
        var initial = new Uri(url);
        var uri = initial;
        var suppressReferer = false;
        var upgradedHttps = false;
        for (var hop = 0; hop <= 6; hop++)
        {
            if (!SourceHttpClient.IsPublicHttpAddress(uri)) throw new InvalidDataException("图片地址未通过公网安全校验。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var sameOrigin = string.Equals(uri.Authority, initial.Authority, StringComparison.OrdinalIgnoreCase) &&
                uri.Scheme == initial.Scheme;
            request.Headers.TryAddWithoutValidation("User-Agent", sameOrigin ? source.Agent ?? BrowserUserAgent : BrowserUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "image/webp,image/jpeg,image/png,image/gif,image/*;q=0.8");
            var referer = suppressReferer ? null : (sameOrigin ? source.Referer : null) ?? ResolveReferer(uri);
            if (referer is not null) request.Headers.TryAddWithoutValidation("Referer", referer);

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (!upgradedHttps && uri.Scheme == Uri.UriSchemeHttp && uri.IsDefaultPort)
            {
                upgradedHttps = true;
                var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
                uri = builder.Uri;
                continue;
            }
            using (response)
            {
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location && hop < 6)
                {
                    if (!Uri.TryCreate(uri, location, out var next) ||
                        next.Scheme is not ("https" or "http") || next.UserInfo.Length != 0)
                        throw new InvalidDataException("图片重定向地址无效。");
                    uri = next;
                    continue;
                }
                if ((int)response.StatusCode is 400 or 401 or 403 or 418 && !suppressReferer && referer is not null)
                {
                    suppressReferer = true;
                    continue;
                }
                if (!response.IsSuccessStatusCode && !upgradedHttps && uri.Scheme == Uri.UriSchemeHttp && uri.IsDefaultPort &&
                    (int)response.StatusCode is 403 or 404 or 418 or >= 500)
                {
                    upgradedHttps = true;
                    var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
                    uri = builder.Uri;
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxBytesPerImage)
                    throw new InvalidDataException("图片体积超过允许大小。");

                await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                var capacity = response.Content.Headers.ContentLength is > 0 and <= MaxBytesPerImage
                    ? (int)response.Content.Headers.ContentLength.Value
                    : 48 * 1024;
                using var memory = new MemoryStream(capacity);
                var buffer = new byte[32 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                {
                    if (memory.Length + read > MaxBytesPerImage)
                        throw new InvalidDataException("图片体积超过允许大小。");
                    memory.Write(buffer, 0, read);
                }
                return memory.ToArray();
            }
        }
        throw new InvalidDataException("图片重定向次数过多。");
    }

    private async Task PersistNormalizedToDiskAsync(string path, byte[] raw, long generation)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        await _diskGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || generation != Interlocked.Read(ref _generation)) return;
            var normalized = NormalizeForDisk(raw);
            await File.WriteAllBytesAsync(temp, normalized).ConfigureAwait(false);
            if (_disposed || generation != Interlocked.Read(ref _generation)) return;
            File.Move(temp, path, overwrite: true);
            if (Interlocked.Increment(ref _downloads) % 40 == 0) CleanupDisk();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        finally
        {
            _diskGate.Release();
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static async Task<DecodedImage?> DecodeBitmapAsync(byte[] bytes, int decodeWidth, DispatcherQueue? dispatcher, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (dispatcher is not null && !dispatcher.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<DecodedImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!dispatcher.TryEnqueue(async () =>
                {
                    if (token.IsCancellationRequested) { tcs.TrySetCanceled(token); return; }
                    try { tcs.TrySetResult(await SetSourceOnUiAsync(bytes, decodeWidth)); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                }))
                {
                    return null;
                }
                return await tcs.Task.WaitAsync(token).ConfigureAwait(false);
            }
            return await SetSourceOnUiAsync(bytes, decodeWidth).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Log($"图片解码失败 {ex.GetType().Name} 0x{ex.HResult:X8}");
            return null;
        }
    }

    private static async Task<DecodedImage> SetSourceOnUiAsync(byte[] bytes, int decodeWidth)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var image = new BitmapImage
        {
            DecodePixelWidth = decodeWidth,
            DecodePixelType = DecodePixelType.Physical
        };
        await image.SetSourceAsync(stream);
        var pixels = (long)image.PixelWidth * image.PixelHeight;
        if (pixels <= 0) throw new InvalidDataException("封面为空。");
        return new DecodedImage(image, pixels);
    }

    private bool IsCoolingDown(string url)
    {
        if (!_failed.TryGetValue(url, out var until)) return false;
        if (until > DateTimeOffset.UtcNow) return true;
        _failed.TryRemove(new KeyValuePair<string, DateTimeOffset>(url, until));
        return false;
    }

    private void RecordFailure(string url, bool transient = false)
    {
        if (_failed.Count >= 512)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in _failed)
                if (pair.Value <= now) _failed.TryRemove(pair.Key, out _);
            if (_failed.Count >= 512) _failed.Clear();
        }
        _failed[url] = transient ? DateTimeOffset.UtcNow.AddSeconds(3) : DateTimeOffset.UtcNow.Add(NegativeCacheTtl);
    }

    /// <summary>
    /// Evicts oldest decoded bitmaps from in-memory LRU (e.g. when entering video playback or minimizing to tray)
    /// to lower RAM footprint without deleting disk cache files.
    /// </summary>
    public int TrimMemory(int keepCount = 32)
    {
        if (_disposed) return 0;
        var target = Math.Max(0, keepCount);
        var evictedCount = 0;
        lock (_memoryLock)
        {
            _warm.Clear();
            _warmBytes = 0;
            _lookahead.Clear();
            while (_memory.Count > target && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                if (_memory.Remove(last.Value, out var evicted))
                {
                    _memoryPixels = Math.Max(0, _memoryPixels - evicted.Pixels);
                    evictedCount++;
                }
            }
        }
        return evictedCount;
    }

    public void ClearMemory()
    {
        lock (_memoryLock)
        {
            _generation++;
            _memory.Clear();
            _lru.Clear();
            _memoryPixels = 0;
            _warm.Clear();
            _warmBytes = 0;
            _lookahead.Clear();
        }
        _failed.Clear();
    }

    public async Task ClearAsync()
    {
        ClearMemory();
        if (!Directory.Exists(AppPaths.Images)) return;
        await Task.Run(() =>
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(AppPaths.Images, "*.img"))
                {
                    try { File.Delete(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
    }

    private static string DiskCachePath(string url) =>
        Path.Combine(AppPaths.Images, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".img");

    internal static string? ResolveReferer(Uri uri)
    {
        var host = uri.Host;
        static bool Matches(string host, string domain) => host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        if (Matches(host, "douban.com") || Matches(host, "doubanio.com")) return "https://movie.douban.com/";
        if (Matches(host, "baidu.com") || Matches(host, "bdstatic.com")) return "https://www.baidu.com/";
        if (Matches(host, "qpic.cn") || Matches(host, "gtimg.com")) return "https://v.qq.com/";
        if (Matches(host, "hdslb.com") || Matches(host, "biliimg.com")) return "https://www.bilibili.com/";
        if (Matches(host, "sinaimg.cn")) return "https://weibo.com/";
        if (Matches(host, "iqiyipic.com")) return "https://www.iqiyi.com/";
        if (Matches(host, "ykimg.com")) return "https://www.youku.com/";
        if (Matches(host, "mgtv.com")) return "https://www.mgtv.com/";
        if (Matches(host, "126.net") || Matches(host, "163.com")) return "https://music.163.com/";
        if (Matches(host, "xhscdn.com")) return "https://www.xiaohongshu.com/";
        if (Matches(host, "tmdb.org") || Matches(host, "themoviedb.org") || Matches(host, "byteimg.com") ||
            Matches(host, "pstatp.com") || Matches(host, "douyinpic.com")) return null;
        return uri.GetLeftPart(UriPartial.Authority) + "/";
    }

    private static byte[] NormalizeForDisk(byte[] bytes)
    {
        using var stream = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return bytes;
        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (width <= 0 || height <= 0 || (long)width * height > 40_000_000)
            throw new InvalidDataException("图片像素尺寸无效或过大。");
        var scale = Math.Min(1, Math.Min(520d / width, 1440d / height));
        if (scale >= 0.99 && bytes.Length <= 180 * 1024) return bytes;
        var info = new SKImageInfo(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)),
            SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var scaled = SKBitmap.Decode(codec, info);
        if (scaled is null) return bytes;
        using var image = SKImage.FromBitmap(scaled);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 84);
        return encoded is not null && encoded.Size < bytes.LongLength ? encoded.ToArray() : bytes;
    }

    private static byte[]? ForceTranscodeJpeg(byte[] bytes, int maxWidth)
    {
        try
        {
            using var stream = new SKMemoryStream(bytes);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            var width = codec.Info.Width;
            var height = codec.Info.Height;
            if (width <= 0 || height <= 0 || (long)width * height > 40_000_000) return null;
            var scale = Math.Min(1, Math.Min((double)maxWidth / width, 1440d / height));
            var info = new SKImageInfo(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)),
                SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var scaled = SKBitmap.Decode(codec, info);
            if (scaled is null) return null;
            using var image = SKImage.FromBitmap(scaled);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 86);
            return encoded?.ToArray();
        }
        catch { return null; }
    }

    internal static void CleanupDisk()
    {
        try
        {
            if (!Directory.Exists(AppPaths.Images)) return;
            var cutoff = DateTime.UtcNow.AddDays(-MaxDiskCacheAgeDays);
            var files = new DirectoryInfo(AppPaths.Images).EnumerateFiles("*.img").OrderByDescending(file => file.LastWriteTimeUtc).ToList();
            long size = 0;
            foreach (var file in files)
            {
                size += file.Length;
                if (size <= MaxDiskCacheBytes && file.LastWriteTimeUtc > cutoff) continue;
                try { file.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string? Unwrap(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        if (url.Contains("&amp;", StringComparison.OrdinalIgnoreCase))
            url = url.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);
        // Strip TVBox/CatVod inline image header suffixes such as `@Referer=...`, `@User-Agent=...`, `@Headers={...}`.
        var headerSuffixIndex = FindInlineHeaderSuffix(url);
        if (headerSuffixIndex > 0) url = url[..headerSuffixIndex].Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        string? nested = null;
        if (uri.Host.Equals("www.wogg.net", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.Equals("/db.php", StringComparison.OrdinalIgnoreCase))
            nested = System.Web.HttpUtility.ParseQueryString(uri.Query)["url"];
        else if (uri.Host.Equals("baidu.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".baidu.com", StringComparison.OrdinalIgnoreCase))
        {
            var rawNested = BaiduSrcPattern().Match(url).Groups[1].Value;
            if (!string.IsNullOrEmpty(rawNested))
            {
                try { nested = Uri.UnescapeDataString(rawNested); }
                catch (UriFormatException) { nested = rawNested; }
            }
        }
        if (!Uri.TryCreate(nested, UriKind.Absolute, out var target) || !SourceHttpClient.IsPublicHttpAddress(target)) return url;
        return nested;
    }

    private static readonly string[] HeaderSuffixes = ["@Referer=", "@User-Agent=", "@Headers=", "@Cookie=", "@Origin="];

    private static int FindInlineHeaderSuffix(string url)
    {
        var first = -1;
        foreach (var marker in HeaderSuffixes)
        {
            var idx = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx > 8 && (first < 0 || idx < first)) first = idx;
        }
        return first;
    }

    private static string? LocalArtworkPath(Uri uri)
    {
        if (uri.Scheme != "tv-artwork" || uri.IdnHost != "local" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath.Length != 65) return null;
        var key = uri.AbsolutePath[1..];
        return key.All(char.IsAsciiHexDigit) ? Library.LocalMediaArtwork.ImagePath(key) : null;
    }

    internal static bool LooksLikeImage(byte[] bytes) => bytes.Length > 12 &&
        ((bytes[0] == 0xFF && bytes[1] == 0xD8) || (bytes[0] == 0x89 && bytes[1] == 0x50)
        || (bytes[0] == 0x47 && bytes[1] == 0x49) || (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[8] == 0x57)
        || (bytes[0] == 0x42 && bytes[1] == 0x4D)
        || (bytes[4] == 0x66 && bytes[5] == 0x74 && bytes[6] == 0x79 && bytes[7] == 0x70));

    private static DispatcherQueue? TryGetCurrentDispatcher()
    {
        try { return DispatcherQueue.GetForCurrentThread(); }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearMemory();
        _client.Dispose();
        // In-flight loaders still release these managed gates after HttpClient cancellation.
    }

    [GeneratedRegex(@"[?&]src=([^&]+)", RegexOptions.CultureInvariant)]
    private static partial Regex BaiduSrcPattern();
}
