using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Playback;

namespace TV.Services.Casting;

/// <summary>
/// One selected item. A browser never supplies a URL, filesystem path, upstream
/// header or proxy identifier. HLS children are confined to this item's graph.
/// </summary>
internal sealed partial class PairedMedia : IDisposable
{
    private const int ManifestBudget = 2 * 1024 * 1024;
    private const int MaxResources = 16_384;
    private static readonly HttpClient LocalMedia = new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(4), MaxConnectionsPerServer = 12
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _address;
    private readonly Func<Uri, Uri, bool> _allows;
    private readonly Action? _release;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, Uri> _resources = new(StringComparer.Ordinal);
    private readonly Dictionary<Uri, string> _paths = [];
    private readonly CancellationTokenSource _end = new();
    private readonly CancellationToken _token;
    private readonly string _prefix = "/media/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)) + "/";
    private int _disposed;

    internal string PathOnDevice { get; }
    internal string Title { get; }
    internal bool Music { get; }

    private PairedMedia(Uri address, PlaybackRequest item, Func<Uri, Uri, bool> allows, Action? release)
    {
        _address = address;
        _token = _end.Token;
        _allows = allows;
        _release = release;
        Title = CastNetwork.CleanTitle(item.IsMusic ? item.MusicTitle ?? item.Title : item.Title);
        Music = item.IsMusic;
        PathOnDevice = Register(address);
    }

    internal static PairedMedia Create(PlaybackRequest item, Func<PlaybackRequest, PlaybackRequest> prepare, CloudDriveService cloud)
    {
        if (item.IsIncomingCast || item.IsDiscImage || item.Magnet != null || item.AudioTracks.Count != 0)
            throw new NotSupportedException("此媒体暂不支持扫码播放。");
        if (MediaRequestHeaders.MayContainCredentials(item.Headers) || !string.IsNullOrWhiteSpace(item.Item?.CloudProvider))
            throw new NotSupportedException("带账号凭据的媒体不能扫码分享。");
        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var original))
            throw new NotSupportedException("请先打开音视频。");
        if (original.IsFile)
        {
            if (original.IsUnc || original.Host.Length != 0 || FileType(original) == null || !File.Exists(original.LocalPath))
                throw new NotSupportedException("请选择本机 MP4、MOV 或常用音频文件。");
            return new PairedMedia(original, item, static (_, _) => false, null);
        }
        if (!original.IsLoopback && !SourceHttpClient.IsPublicHttpAddress(original))
            throw new NotSupportedException("此地址不支持扫码播放。");
        var prepared = prepare(item);
        Action? cleanup = prepared.Url == item.Url ? null : () => cloud.ReleaseMedia(prepared.Url);
        try
        {
            var address = new Uri(prepared.Url);
            if (!cloud.CanShareMedia(address, address) || MediaRequestHeaders.MayContainCredentials(prepared.Headers) ||
                address.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("此线路暂不支持扫码播放，请切换为公开的 MP4 或 HLS 线路。");
            return new PairedMedia(address, item, cloud.CanShareMedia, cleanup);
        }
        catch
        {
            cleanup?.Invoke();
            throw;
        }
    }

    private static string? FileType(Uri address) => Path.GetExtension(address.AbsolutePath).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".aac" => "audio/aac",
        ".flac" => "audio/flac",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".opus" => "audio/ogg",
        _ => null
    };

    private string Register(Uri resource)
    {
        lock (_sync)
        {
            if (_paths.TryGetValue(resource, out var existing)) return existing;
            if (_paths.Count >= MaxResources) throw new InvalidDataException("投屏清单过大。");
            var extension = Path.GetExtension(resource.AbsolutePath).ToLowerInvariant();
            if (extension is not (".m3u8" or ".ts" or ".m4s" or ".vtt") && FileType(resource) == null) extension = "";
            var path = _prefix + _paths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + extension;
            _paths.Add(resource, path);
            _resources.Add(path, resource);
            return path;
        }
    }

    internal async Task ServeAsync(HttpContext context)
    {
        Uri? target;
        lock (_sync) _resources.TryGetValue(context.Request.Path.Value ?? "", out target);
        if (target == null || _token.IsCancellationRequested)
        {
            context.Response.StatusCode = 404;
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_token, context.RequestAborted);
        var token = lifetime.Token;
        if (_address.IsFile)
        {
            // Read the selected file only, with proper HEAD, suffix and open-ended ranges.
            await using var stream = new FileStream(target.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var cancel = token.Register(static c => ((HttpContext)c!).Abort(), context);
            await Results.Stream(stream, FileType(target), enableRangeProcessing: true).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }
        if (!_allows(_address, target)) { context.Response.StatusCode = 410; return; }

        var head = HttpMethods.IsHead(context.Request.Method);
        var manifest = HlsManifest.IsPlaylist(target.AbsoluteUri, null);
        using var request = new HttpRequestMessage(head && !manifest ? HttpMethod.Head : HttpMethod.Get, target);
        if (!manifest && context.Request.Headers.Range.Count > 0)
        {
            if (!RangeHeaderValue.TryParse(context.Request.Headers.Range.ToString(), out var range) ||
                !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1)
            {
                context.Response.StatusCode = 416;
                return;
            }
            request.Headers.Range = range;
        }
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(token);
        headers.CancelAfter(TimeSpan.FromSeconds(32));
        using var response = await LocalMedia.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
        var content = response.Content;
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            context.Response.StatusCode = 416;
            if (content.Headers.ContentRange is { } limit) context.Response.Headers.ContentRange = limit.ToString();
            return;
        }
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
        {
            context.Response.StatusCode = 502;
            return;
        }
        var type = content.Headers.ContentType?.MediaType;
        if (manifest || HlsManifest.IsPlaylist(target.AbsoluteUri, type))
        {
            if (response.StatusCode != HttpStatusCode.OK || content.Headers.ContentLength > ManifestBudget)
            {
                context.Response.StatusCode = 502;
                return;
            }
            await content.LoadIntoBufferAsync(ManifestBudget, headers.Token).ConfigureAwait(false);
            var source = await content.ReadAsStringAsync(headers.Token).ConfigureAwait(false);
            var text = RewriteManifest(source, uri => _allows(_address, uri) ? Register(uri) : null);
            context.Response.ContentType = "application/vnd.apple.mpegurl";
            context.Response.ContentLength = Encoding.UTF8.GetByteCount(text);
            if (!head) await context.Response.WriteAsync(text, token).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = FileType(target) ?? (type is not null && (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
            type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type == "text/vtt") ? type : "application/octet-stream");
        if (content.Headers.ContentLength is { } size) context.Response.ContentLength = size;
        if (content.Headers.ContentRange is { } returnedRange) context.Response.Headers.ContentRange = returnedRange.ToString();
        if (response.Headers.AcceptRanges.Contains("bytes") || response.StatusCode == HttpStatusCode.PartialContent)
            context.Response.Headers.AcceptRanges = "bytes";
        if (!head) await content.CopyToAsync(context.Response.Body, token).ConfigureAwait(false);
    }

    [GeneratedRegex(@"(?<=[,:])URI=""([^""]+)""(?=,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UriField();

    [GeneratedRegex(@"(?<![a-z0-9])URI\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UriAssignment();

    internal static string RewriteManifest(string text, Func<Uri, string?> map)
    {
        string Resolve(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme == "http" &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && map(uri) is { } path
                ? path : throw new InvalidDataException("投屏分片不属于当前媒体。");

        if (text.Length > ManifestBudget || !text.TrimStart('\uFEFF', '\r', '\n', ' ').StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidDataException("投屏清单无效。");
        var result = new StringBuilder();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            if (line[0] != '#') result.AppendLine(Resolve(line));
            else
            {
                var tag = line.Split(':', 2)[0];
                switch (tag)
                {
                    case "#EXT-X-KEY" when line == "#EXT-X-KEY:METHOD=NONE": break;
                    case "#EXT-X-KEY" or "#EXT-X-SESSION-KEY" or "#EXT-X-DEFINE" or "#EXT-X-CONTENT-STEERING":
                        throw new InvalidDataException("此清单不支持转送。");
                    case "#EXTINF":
                        var comma = line.IndexOf(',');
                        if (comma >= 0) line = line[..(comma + 1)];
                        break;
                    case "#EXT-X-MAP" or "#EXT-X-MEDIA" or "#EXT-X-I-FRAME-STREAM-INF":
                        var assignments = UriAssignment().Count(line);
                        if (assignments != UriField().Count(line) || assignments > 1 ||
                            (assignments == 0 && tag != "#EXT-X-MEDIA"))
                            throw new InvalidDataException("投屏清单地址格式无效。");
                        line = UriField().Replace(line, m => "URI=\"" + Resolve(m.Groups[1].Value) + "\"");
                        break;
                    case "#EXTM3U" or "#EXT-X-STREAM-INF" or "#EXT-X-VERSION" or "#EXT-X-TARGETDURATION" or
                         "#EXT-X-MEDIA-SEQUENCE" or "#EXT-X-DISCONTINUITY-SEQUENCE" or "#EXT-X-DISCONTINUITY" or
                         "#EXT-X-PLAYLIST-TYPE" or "#EXT-X-BYTERANGE" or "#EXT-X-ENDLIST" or "#EXT-X-GAP" or
                         "#EXT-X-INDEPENDENT-SEGMENTS" or "#EXT-X-PROGRAM-DATE-TIME" or "#EXT-X-START": break;
                    default: continue;
                }
                if (tag is not ("#EXT-X-MAP" or "#EXT-X-MEDIA" or "#EXT-X-I-FRAME-STREAM-INF") &&
                    UriAssignment().IsMatch(line))
                    throw new InvalidDataException("投屏清单包含未知的媒体地址。");
                if (line.Contains("://", StringComparison.Ordinal) || line.Contains("//", StringComparison.Ordinal))
                    throw new InvalidDataException("投屏清单含外部地址。");
                result.AppendLine(line);
            }
        }
        return result.ToString();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _end.Cancel();
        _end.Dispose();
        _release?.Invoke();
    }
}
