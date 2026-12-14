using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Playback;

public sealed partial class VideoDownloadService : IDisposable
{
    private readonly HttpClient _client;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Dictionary<Uri, string>,
        System.Collections.Concurrent.ConcurrentDictionary<Uri, SemaphoreSlim>> _resourceLocks = new();
    private long _fileSequence;

    public VideoDownloadService(DnsResolverService dns) => _client = new HttpClient(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(12),
        ConnectCallback = dns.ConnectAsync,
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        MaxConnectionsPerServer = 6
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<string> GetExtensionAsync(PlaybackRequest request, CancellationToken token)
    {
        if (request.Magnet is { } magnet) return Path.GetExtension(magnet.FileName).ToLowerInvariant();
        using var response = await ProbeHeadersAsync(new Uri(request.Url), request.Headers, token).ConfigureAwait(false);
        var uri = response.RequestMessage!.RequestUri!;
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (HlsManifest.IsPlaylist(uri.AbsoluteUri, contentType)) return ".m3u8";
        var filename = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName ?? uri.AbsolutePath;
        var extension = Path.GetExtension(filename.Trim('"')).ToLowerInvariant();
        return extension switch
        {
            ".mp4" or ".mkv" or ".webm" or ".mov" or ".ts" or ".avi" or ".iso" or ".mp3" or ".m4a" or ".flv" => extension,
            _ => contentType switch
            {
                "video/mp4" => ".mp4", "video/webm" => ".webm", "video/x-matroska" => ".mkv",
                "video/quicktime" => ".mov", "video/mp2t" => ".ts", "application/x-iso9660-image" => ".iso", "audio/mpeg" => ".mp3",
                _ => ".media"
            }
        };
    }

    private async Task<HttpResponseMessage> ProbeHeadersAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        try
        {
            return await OpenAsync(uri, headers, token, method: HttpMethod.Head).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            return await OpenAsync(uri, headers, token, probeByteRange: true).ConfigureAwait(false);
        }
    }

    public Task SaveAsync(PlaybackRequest request, string destination, IProgress<double> progress, CancellationToken token) =>
        SaveCoreAsync(new Uri(request.Url), request, destination, progress, token);

    internal Task SaveLocalAsync(string source, string destination, IProgress<double> progress, CancellationToken token) =>
        SaveCoreAsync(new Uri(source, UriKind.Absolute), null, destination, progress, token);

    private async Task SaveCoreAsync(Uri uri, PlaybackRequest? request, string destination, IProgress<double> progress, CancellationToken token)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        string? assets = null;
        var previousAssets = FindReferencedHlsAssetDirectories(destination);
        var committed = false;
        try
        {
            if (request is null)
            {
                await using var source = new FileStream(uri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await CopyToFileAsync(source, source.Length, temporary, progress, token).ConfigureAwait(false);
            }
            else if (request.Magnet is { } magnet)
            {
                await magnet.SaveSelectedFileAsync(temporary, progress, token).ConfigureAwait(false);
            }
            else
            {
                using var response = await OpenAsync(uri, request.Headers, token).ConfigureAwait(false);
                if (HlsManifest.IsPlaylist(response.RequestMessage!.RequestUri!.AbsoluteUri, response.Content.Headers.ContentType?.MediaType))
                {
                    assets = Path.Combine(Path.GetDirectoryName(destination)!, "media-" + Guid.NewGuid().ToString("N")[..12]);
                    Directory.CreateDirectory(assets);
                    var files = new Dictionary<Uri, string>();
                    var lines = await ReadPlaylistAsync(response, token).ConfigureAwait(false);
                    var updated = await MaterializeAsync(lines, response.RequestMessage.RequestUri, uri, assets, files, request.Headers, progress, 0, true,
                        new HashSet<Uri> { response.RequestMessage.RequestUri }, token).ConfigureAwait(false);
                    await File.WriteAllLinesAsync(temporary, updated, new UTF8Encoding(false), token).ConfigureAwait(false);
                }
                else await CopyAsync(response, temporary, progress, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
            committed = true;
            foreach (var staleDir in previousAssets)
            {
                if (!string.Equals(staleDir, assets, StringComparison.OrdinalIgnoreCase) && Directory.Exists(staleDir))
                {
                    try { Directory.Delete(staleDir, true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.Log($"旧分片目录清理失败: {ex.GetType().Name}"); }
                }
            }
            progress.Report(100);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.Log($"下载临时文件清理失败: {ex.GetType().Name}"); }
            try { if (!committed && assets is not null && Directory.Exists(assets)) Directory.Delete(assets, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.Log($"下载资源目录清理失败: {ex.GetType().Name}"); }
        }
    }

    private async Task<string[]> MaterializeAsync(string[] lines, Uri baseUri, Uri origin, string assets, Dictionary<Uri, string> files,
        IReadOnlyDictionary<string, string> headers, IProgress<double> progress, int depth, bool root, IReadOnlySet<Uri> ancestors, CancellationToken token)
    {
        if (depth > 4 || lines.Length > 40_000) throw new InvalidDataException("播放列表超出离线下载范围。");
        var master = lines.Any(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal));
        if (master)
        {
            var selected = HlsManifest.SelectVariant(string.Join('\n', lines), -1)
                ?? throw new InvalidDataException("未识别到可下载的画质。");
            lines = selected.Split('\n');
        }
        else if (!lines.Contains("#EXT-X-ENDLIST", StringComparer.Ordinal))
            throw new NotSupportedException("当前直播或仍在更新的视频无法下载。");

        var prefix = root ? Path.GetFileName(assets) + "/" : "";
        var segmentExtension = lines.Any(line => line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal)) ? ".m4s" : ".ts";
        var jobs = new List<(int LineIndex, string RawUri, string DefaultExt, int AttrStart, int AttrLen)>();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0) continue;
            if (!line.StartsWith('#'))
            {
                jobs.Add((index, line, master ? ".m3u8" : segmentExtension, -1, 0));
                continue;
            }
            var uriAttribute = UriAttribute().Match(line);
            if (!uriAttribute.Success) continue;
            var uri = uriAttribute.Groups[1].Value;
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var extension = line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal) ? ".m3u8"
                : line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal) ? ".mp4" : ".key";
            jobs.Add((index, uri, extension, uriAttribute.Groups[1].Index, uri.Length));
        }
        var resourceCount = Math.Max(1, jobs.Count);
        var completedResources = 0;
        void ReportProgress()
        {
            if (!master) progress.Report(Math.Min(99, Interlocked.Increment(ref completedResources) * 100d / resourceCount));
        }

        if (master)
        {
            foreach (var job in jobs)
            {
                var local = await SaveResourceWithRetryAsync(job.RawUri, job.DefaultExt, baseUri, origin, assets, files, headers, progress, depth, ancestors, token).ConfigureAwait(false);
                lines[job.LineIndex] = job.AttrStart < 0
                    ? prefix + local
                    : lines[job.LineIndex].Remove(job.AttrStart, job.AttrLen).Insert(job.AttrStart, prefix + local);
                ReportProgress();
            }
            return lines;
        }

        if (jobs.Any(job => job.DefaultExt == ".m3u8"))
            throw new InvalidDataException("媒体播放列表不能包含子播放列表。");
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = jobs.Select(async job =>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var local = await SaveResourceWithRetryAsync(job.RawUri, job.DefaultExt, baseUri, origin, assets, files, headers, progress, depth, ancestors, token).ConfigureAwait(false);
                lines[job.LineIndex] = job.AttrStart < 0
                    ? prefix + local
                    : lines[job.LineIndex].Remove(job.AttrStart, job.AttrLen).Insert(job.AttrStart, prefix + local);
                ReportProgress();
            }
            finally { gate.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return lines;
    }

    private async Task<string> SaveResourceWithRetryAsync(string value, string defaultExtension, Uri baseUri, Uri origin, string assets, Dictionary<Uri, string> files,
        IReadOnlyDictionary<string, string> headers, IProgress<double> progress, int depth, IReadOnlySet<Uri> ancestors, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await SaveResourceAsync(value, defaultExtension, baseUri, origin, assets, files, headers, progress, depth, ancestors, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 2 && !token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or TaskCanceledException)
            {
                await Task.Delay(attempt == 0 ? 500 : 1500, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> SaveResourceAsync(string value, string defaultExtension, Uri baseUri, Uri origin, string assets, Dictionary<Uri, string> files,
        IReadOnlyDictionary<string, string> headers, IProgress<double> progress, int depth, IReadOnlySet<Uri> ancestors, CancellationToken token)
    {
        var uri = new Uri(baseUri, value);
        if (ancestors.Contains(uri)) throw new InvalidDataException("播放列表包含循环引用。");
        var resourceLock = _resourceLocks.GetOrCreateValue(files).GetOrAdd(uri, _ => new SemaphoreSlim(1, 1));
        await resourceLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (files)
            {
                if (files.TryGetValue(uri, out var cached)) return cached;
                if (files.Count >= 20_000) throw new InvalidDataException("播放列表包含过多文件。");
            }
            using var response = await OpenAsync(uri, headers, token, origin).ConfigureAwait(false);
            var effective = response.RequestMessage!.RequestUri!;
            var playlist = defaultExtension == ".m3u8" || HlsManifest.IsPlaylist(effective.AbsoluteUri, response.Content.Headers.ContentType?.MediaType);
            if (ancestors.Contains(effective)) throw new InvalidDataException("播放列表重定向形成循环引用。");
            if (playlist && defaultExtension != ".m3u8") throw new InvalidDataException("媒体分片不能引用播放列表。");
            var extension = playlist ? ".m3u8" : Path.GetExtension(effective.AbsolutePath);
            if (extension.Length is 0 or > 8 || extension.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.')) extension = defaultExtension;
            var filename = $"{Interlocked.Increment(ref _fileSequence) - 1:D6}{extension}";
            var path = Path.Combine(assets, filename);
            if (playlist)
            {
                var lines = await ReadPlaylistAsync(response, token).ConfigureAwait(false);
                var updated = await MaterializeAsync(lines, effective, origin, assets, files, headers, progress, depth + 1, false,
                    new HashSet<Uri>(ancestors) { effective }, token).ConfigureAwait(false);
                await File.WriteAllLinesAsync(path, updated, new UTF8Encoding(false), token).ConfigureAwait(false);
            }
            else
            {
                var partPath = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    await CopyAsync(response, partPath, null, token).ConfigureAwait(false);
                    File.Move(partPath, path, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                    throw;
                }
            }
            lock (files) files[uri] = filename;
            return filename;
        }
        finally { resourceLock.Release(); }
    }

    private static List<string> FindReferencedHlsAssetDirectories(string m3u8Path)
    {
        var dirs = new List<string>();
        if (!m3u8Path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || !File.Exists(m3u8Path)) return dirs;
        try
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(m3u8Path));
            if (string.IsNullOrEmpty(root)) return dirs;
            var rootPrefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in File.ReadLines(m3u8Path).Take(100))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var slash = line.IndexOf('/');
                if (slash <= 0) continue;
                var folder = line[..slash];
                if (!folder.StartsWith("media-", StringComparison.OrdinalIgnoreCase)) continue;
                var full = Path.GetFullPath(Path.Combine(root, folder));
                if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && seen.Add(full))
                    dirs.Add(full);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return dirs;
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token, Uri? origin = null, HttpMethod? method = null, bool probeByteRange = false)
    {
        origin ??= uri;
        method ??= HttpMethod.Get;
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0) throw new NotSupportedException("当前地址不支持另存。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var target = uri;
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(method, target);
            foreach (var (key, value) in MediaRequestHeaders.ForTarget(headers, origin, target))
                if (!key.Equals("Host", StringComparison.OrdinalIgnoreCase)) request.Headers.TryAddWithoutValidation(key, value);
            if (probeByteRange)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is not null)
            {
                using (response)
                {
                    if (redirects >= 7 || !Uri.TryCreate(target, response.Headers.Location, out var next) ||
                        next.Scheme is not ("http" or "https") || next.UserInfo.Length > 0 ||
                        target.Scheme == "https" && next.Scheme != "https")
                        throw new InvalidDataException("下载重定向无效。");
                    target = next;
                }
                continue;
            }
            if (!probeByteRange && method == HttpMethod.Get && response.StatusCode == HttpStatusCode.PartialContent && !CoversEntireMedia(response))
            {
                response.Dispose();
                throw new EndOfStreamException("服务器只返回了部分媒体内容，无法保存完整文件。");
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (response.IsSuccessStatusCode && mediaType is not ("text/html" or "application/json" or "application/xml" or "text/xml"))
                return response;
            using (response)
            {
                response.EnsureSuccessStatusCode();
                throw new InvalidDataException("服务器返回的内容不是媒体文件。");
            }
        }
    }

    private static bool CoversEntireMedia(HttpResponseMessage response) =>
        response.Content.Headers.ContentRange is { From: 0, To: { } end, Length: { } length } range &&
        string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) && length > 0 && end == length - 1 &&
        (response.Content.Headers.ContentLength is null || response.Content.Headers.ContentLength == length);

    private static async Task<string[]> ReadPlaylistAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            // A CDN can accept the request and send headers, then stall mid-body.
            // Reset a 30s idle timeout before every read, matching media downloads.
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var read = await source.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            if (buffer.Length + read > 2 * 1024 * 1024) throw new InvalidDataException("HLS 播放列表超出大小限制。");
            buffer.Write(chunk, 0, read);
        }
        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
        if (!text.StartsWith("#EXTM3U", StringComparison.Ordinal)) throw new InvalidDataException("无效的 HLS 播放列表。");
        return text.Split('\n', StringSplitOptions.TrimEntries);
    }

    private static async Task CopyAsync(HttpResponseMessage response, string destination, IProgress<double>? progress, CancellationToken token)
    {
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var expected = response.StatusCode == HttpStatusCode.PartialContent
            ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength;
        await CopyToFileAsync(source, expected, destination, progress, token).ConfigureAwait(false);
    }

    private static async Task CopyToFileAsync(Stream source, long? expected, string destination, IProgress<double>? progress, CancellationToken token)
    {
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[128 * 1024];
        var lastUpdate = Environment.TickCount64;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            if (progress is not null && expected > 0 && Environment.TickCount64 - lastUpdate >= 200)
            {
                progress.Report(Math.Clamp(output.Length * 100d / expected.Value, 0, 99));
                lastUpdate = Environment.TickCount64;
            }
        }
        if (output.Length == 0 || expected is > 0 && output.Length != expected.Value) throw new EndOfStreamException("媒体文件下载不完整。");
    }

    [GeneratedRegex("(?:^|,|:)\\s*URI=\"([^\"]+)\"")]
    private static partial Regex UriAttribute();

    public void Dispose() => _client.Dispose();
}
