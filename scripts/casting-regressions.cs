using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TV.Models;
using TV.Services.Casting;
using TV.Services.Cloud;
using TV.Services.Persistence;

internal static class CastingRegressions
{
    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var database = new DatabaseService();
        using var cloud = new CloudDriveService(database);
        const string playlist = "#EXTM3U\n#EXT-X-MAP:URI=\"http://127.0.0.1:24/media/init.mp4\"\n#EXTINF:8,private marker\nhttp://127.0.0.1:24/media/first.ts\n#EXT-X-ENDLIST";
        var rewritten = PairedMedia.RewriteManifest(playlist, uri => "/media/fixture/" + Path.GetFileName(uri.AbsolutePath));
        check(!rewritten.Contains("private") && !rewritten.Contains("127.0.0.1") && rewritten.Contains("URI=\"/media/fixture/init.mp4\"") &&
            rewritten.Contains("/media/fixture/first.ts"), "Browser playback rewrites both HLS initialization and media segments without exposing upstream details");
        bool Rejected(string input)
        {
            try { PairedMedia.RewriteManifest(input, uri => uri.Port == 24 ? "/media/fixture" : null); return false; }
            catch (InvalidDataException) { return true; }
        }
        check(Rejected(playlist.Replace(":24/", ":25/")) && Rejected(playlist.Replace("127.0.0.1", "example.invalid")) &&
            Rejected(playlist.Replace("#EXTINF:", "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:")) &&
            Rejected(playlist.Replace("first.ts", "first.ts?secret=1")), "Unrelated, authenticated and external playlist children never reach the browser");
        check(Rejected(playlist.Replace("URI=\"http://127.0.0.1:24/media/init.mp4\"", "URI=relative")) &&
              Rejected(playlist.Replace("URI=", "URI=\"file:/private\",URI=")) &&
              Rejected(playlist.Replace("URI=", "URI =")) &&
              Rejected(playlist.Replace("init.mp4\"", "init.mp4\"other")) &&
              Rejected(playlist.Replace("#EXT-X-MAP:", "#EXT-X-STREAM-INF:")),
              "Unquoted, duplicate and malformed URI attributes are refused before publishing a playlist");
        string Register(Dictionary<string, string> headers) => cloud.ProxyMedia(new CloudPlayResult("https://example.invalid/movie.mp4", headers));
        var one = new Uri(Register(new()));
        var two = new Uri(Register(new()));
        var secret = new Uri(Register(new() { ["Cookie"] = "private" }));
        check(cloud.CanShareMedia(one, one) && !cloud.CanShareMedia(one, two) && !cloud.CanShareMedia(secret, secret) &&
            !cloud.CanShareMedia(one, new Uri("http://127.0.0.1:20/media/file")), "Only the selected public media graph is shareable");
        cloud.ReleaseMedia(one.AbsoluteUri);
        cloud.ReleaseMedia(two.AbsoluteUri);
        cloud.ReleaseMedia(secret.AbsoluteUri);

        var bytes = Enumerable.Range(0, 9000).Select(x => (byte)(x % 251)).ToArray();
        var file = Path.GetFullPath(Path.Combine(root, "test paired file.mp4"));
        await File.WriteAllBytesAsync(file, bytes, token);
        var request = new PlaybackRequest { Title = "示例", Url = new Uri(file).AbsoluteUri };
        var code = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cast = new BrowserCast(item => PairedMedia.Create(item, static x => x, cloud));
        var opening = cast.StartAsync(new CastInterface(IPAddress.Loopback, 0, 8, "fixture"), request, 5900, 17, false,
            address => { code.SetResult(address); return Task.CompletedTask; }, token);
        var address = await code.Task.WaitAsync(token);
        var origin = address.GetLeftPart(UriPartial.Authority);
        var protocol = "tv-" + address.Fragment[1..];
        var endpoint = new Uri("ws://" + address.Authority + "/connect");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(origin) };
        var html = await http.GetStringAsync("/", token);
        check(html.Contains("playsinline") && html.Contains("WebSocket") && !html.Contains(address.Fragment[1..]) &&
            !html.Contains(file) && !html.Contains(request.Title), "The browser landing page has no pairing code, media path or private title");

        async Task<ClientWebSocket> JoinAsync(string from, string key)
        {
            var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Origin", from);
            socket.Options.AddSubProtocol(key);
            try { await socket.ConnectAsync(endpoint, token); return socket; }
            catch { socket.Dispose(); throw; }
        }
        async Task<bool> RejectedAsync(string from, string key)
        {
            try { using var socket = await JoinAsync(from, key); return false; }
            catch (WebSocketException) { return true; }
        }
        async Task<JsonElement> NextAsync(ClientWebSocket socket)
        {
            var b = new byte[4096];
            var result = await socket.ReceiveAsync(b.AsMemory(), token);
            if (!result.EndOfMessage || result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("missing playback change");
            using var json = JsonDocument.Parse(b.AsMemory(0, result.Count));
            return json.RootElement.Clone();
        }
        Task WriteAsync(ClientWebSocket socket, object data) =>
            socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(data).AsMemory(), WebSocketMessageType.Text, true, token).AsTask();
        Task StateAsync(ClientWebSocket socket, JsonElement command, long position, string state) =>
            WriteAsync(socket, new { type = "state", sequence = command.GetProperty("sequence").GetInt64(),
                version = command.GetProperty("version").GetInt64(), state, duration = 100000, seekable = true, position, rate = 1 });
        check(await RejectedAsync(origin, "tv-wrong") && await RejectedAsync("http://example.invalid", protocol),
            "An invalid pairing code or unrelated WebSocket origin is refused");

        using var first = await JoinAsync(origin, protocol);
        var initial = await NextAsync(first);
        var path = initial.GetProperty("path").GetString()!;
        check(initial.GetProperty("position").GetInt64() == 5900 && initial.GetProperty("volume").GetInt32() == 17 &&
            !path.Contains("file") && !path.Contains("127.0.0.1") && !opening.IsCompleted && await RejectedAsync(origin, protocol),
            "The paired browser starts at the selected timeline and a second simultaneous client is refused");
        await WriteAsync(first, new { type = "hello", device = "iPhone" });
        await StateAsync(first, initial, 6000, "playing");
        await opening;
        check(cast.Connected && cast.DeviceName == "iPhone" && cast.Snapshot().IsPlaying, "A receiver state confirms the handoff, not a TCP connection");
        using (var head = new HttpRequestMessage(HttpMethod.Head, path))
        using (var response = await http.SendAsync(head, token))
            check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == bytes.Length &&
                response.Headers.AcceptRanges.Contains("bytes"), "Paired HEAD exposes the actual file length and byte range support");
        foreach (var range in new[] { new RangeHeaderValue(0, 1), new RangeHeaderValue(8750, null), new RangeHeaderValue(null, 37) })
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, path);
            get.Headers.Range = range;
            using var response = await http.SendAsync(get, token);
            var interval = range.Ranges.Single();
            var start = interval.From ?? (bytes.Length - interval.To!.Value);
            var end = interval.From != null ? interval.To ?? (bytes.Length - 1) : bytes.Length - 1;
            check(response.StatusCode == HttpStatusCode.PartialContent &&
                (await response.Content.ReadAsByteArrayAsync(token)).SequenceEqual(bytes[(int)start..(int)(end + 1)]),
                "Paired file range returns exact bytes " + range);
        }
        using (var unknown = await http.GetAsync("/media/other", token))
            check(unknown.StatusCode == HttpStatusCode.NotFound, "No alternate local path can be supplied by a browser");

        cast.SetPaused(true);
        var paused = await NextAsync(first);
        await StateAsync(first, paused, 6300, "paused");
        var generation = cast.Seek(48170);
        var seek = await NextAsync(first);
        await StateAsync(first, initial, 8000, "playing");
        await StateAsync(first, seek, 48172, "paused");
        while (cast.Snapshot().TimeMs != 48172) await Task.Delay(15, token);
        check(seek.GetProperty("position").GetInt64() == 48170 && cast.Snapshot().SeekGeneration == generation &&
            !cast.Snapshot().IsPlaying, "Seek commits in command order without a stale playing update");
        var hls = request.Copy();
        hls.Title = "多轨母版";
        hls.Url = cloud.ProxyMedia(new CloudPlayResult("https://example.invalid/qa/master.m3u8", new Dictionary<string, string>()),
            "#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"原声\",DEFAULT=YES,URI=\"audio/index.m3u8?hidden=1\"\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=4800000,AUDIO=\"audio\"\nvideo/index.m3u8?hidden=2\n");
        try
        {
            var pairing = cast.FollowAsync(hls, 0, 21, new Progress<double>(), token);
            var playlistChange = await NextAsync(first);
            var route = playlistChange.GetProperty("path").GetString();
            using var response = await http.GetAsync(route, token);
            var master = await response.Content.ReadAsStringAsync(token);
            using var head = new HttpRequestMessage(HttpMethod.Head, route);
            using var description = await http.SendAsync(head, token);
            check(response.StatusCode == HttpStatusCode.OK && description.StatusCode == HttpStatusCode.OK &&
                description.Content.Headers.ContentLength == Encoding.UTF8.GetByteCount(master) &&
                response.Content.Headers.ContentType?.MediaType == "application/vnd.apple.mpegurl" &&
                master.Contains("URI=\"/media/") && master.Split('\n').Count(s => s.StartsWith("/media/")) == 1 &&
                !master.Contains("127.0.0.1") && !master.Contains("hidden") && !master.Contains("example.invalid"),
                "The real cloud proxy and paired receiver relay a master and its separate audio graph without leaking the source");
            await StateAsync(first, playlistChange, 0, "paused");
            await pairing;
        }
        finally { cloud.ReleaseMedia(hls.Url); }
        var next = request.Copy();
        next.Title = "第二集";
        var switching = cast.FollowAsync(next, 0, 23, new Progress<double>(), token);
        var change = await NextAsync(first);
        await StateAsync(first, seek, 81999, "playing");
        using (var retired = await http.GetAsync(path, token))
            check(!switching.IsCompleted && retired.StatusCode == HttpStatusCode.NotFound, "An old title cannot reopen its URL or confirm a later handoff");
        await StateAsync(first, change, 1250, "paused");
        await switching;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cast.DeviceChanged += name => { if (name.StartsWith("正在")) pending.TrySetResult(); };
        await first.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        await pending.Task.WaitAsync(token);
        await Task.Delay(100, token);
        using var again = await JoinAsync(origin, protocol);
        var resume = await NextAsync(again);
        check(resume.GetProperty("title").GetString() == next.Title && resume.GetProperty("position").GetInt64() == 1250 &&
            resume.GetProperty("paused").GetBoolean(), "The paired client can reconnect to the current item and paused position");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cast.Disconnected += () => closed.SetResult();
        await WriteAsync(again, new { type = "exit" });
        await closed.Task.WaitAsync(token);
        await cast.DisposeAsync();
        check(!cast.Connected, "Receiver exit terminates playback without leaving a live media session");
    }

    internal static async Task CheckDiscoveryAsync(CastNetwork receiver, CastInterface network, string udn,
        Action<bool, string> check, CancellationToken token)
    {
        // Target the freshly created fixture's exact identity. No enumeration
        // of other receivers and no play, configuration or pairing commands.
        if (!udn.StartsWith("uuid:", StringComparison.Ordinal) || !Guid.TryParse(udn[5..], out _))
            throw new InvalidDataException("Unexpected renderer identity");
        using var client = new System.Net.Sockets.UdpClient(new IPEndPoint(network.Address, 0));
        client.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.IP,
            System.Net.Sockets.SocketOptionName.MulticastInterface, network.Address.GetAddressBytes());
        client.Ttl = 1;
        client.MulticastLoopback = true;
        var target = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        var message = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: {target}\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: {udn}\r\n\r\n");
        var startup = Stopwatch.StartNew();
        while (!receiver.Discovery.IsDiscoverable && startup.ElapsedMilliseconds < 3500) await Task.Delay(20, token);
        check(receiver.Discovery.IsDiscoverable, "SSDP listener ready on a private interface");
        var delays = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            if (i == 2) receiver.RefreshDiscovery();
            var probe = Stopwatch.StartNew();
            await client.SendAsync(message, target, token);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
            window.CancelAfter(TimeSpan.FromMilliseconds(1350));
            while (!window.IsCancellationRequested)
            {
                var packet = await client.ReceiveAsync(window.Token);
                if (!packet.RemoteEndPoint.Address.Equals(network.Address)) continue;
                var text = Encoding.ASCII.GetString(packet.Buffer);
                if (!text.Contains($"USN: {udn}\r\n", StringComparison.Ordinal) ||
                    !text.Contains($"LOCATION: {receiver.DeviceDescriptionAddress(network)}\r\n", StringComparison.Ordinal)) continue;
                delays.Add(probe.ElapsedMilliseconds);
                break;
            }
            await Task.Delay(125, token);
        }
        check(delays.Count == 5 && receiver.SearchCount >= 5 && receiver.Discovery.IsDiscoverable,
            $"SSDP five replies for this fixture across refresh ({string.Join("/", delays)} ms)");
    }

    internal static async Task CheckSenderAsync(CastNetwork receiver, CastInterface network, HttpClient http,
        Action<bool, string> check, CancellationToken token)
    {
        var page = receiver.SenderAddress(network);
        var sender = await http.GetStringAsync(page, token);
        check(sender.Contains("X-Cast-Control") && sender.Contains("取消发送"), "The paired sender exposes transfer cancellation and playback controls");
        Uri Route(string name) => new(page.AbsoluteUri.Replace("/sender/", "/" + name + "/"));
        using var file = new HttpRequestMessage(HttpMethod.Post, Route("file"));
        file.Headers.Add("X-Video-Name", Uri.EscapeDataString("传送样本.MOV"));
        file.Content = new ByteArrayContent(new byte[] { 3, 0, 1, 2 });
        using var uploaded = await http.SendAsync(file, token);
        var ticket = uploaded.Headers.GetValues("X-Cast-Offer").Single();
        var offer = receiver.Pending!;
        check(uploaded.StatusCode == HttpStatusCode.NoContent && offer.FromBrowser && file.Content.Headers.ContentLength == 4 &&
            offer.LocalMedia != null && File.Exists(offer.LocalMedia), "A browser file is temporary and waits for desktop confirmation");
        async Task<int> ControlAsync(string action, string? key = null)
        {
            using var control = new HttpRequestMessage(HttpMethod.Post, Route("control"));
            control.Headers.Add("X-Cast-Offer", key ?? ticket);
            control.Headers.Add("X-Cast-Control", action);
            if (action == "seek") control.Headers.Add("X-Cast-Position", "14500");
            using var response = await http.SendAsync(control, token);
            return (int)response.StatusCode;
        }

        CastControl? last = null;
        receiver.Controlled += e => last = e;
        check(await ControlAsync("play") == 200 && last == null && receiver.Pending?.Id == offer.Id,
            "Remote playback cannot accept the desktop prompt");
        receiver.Accept(offer.Id);
        receiver.Publish(offer.Id, new("PLAYING", TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(50), 15, false, true));
        check(await ControlAsync("pause", Guid.NewGuid().ToString("N")) == 410 &&
            !receiver.Control(offer.Sender, CastOperation.Play) && last == null, "Unrelated sender tickets and DLNA cannot take control of a paired file");
        check(await ControlAsync("pause") == 200 && last?.Operation == CastOperation.Pause &&
            await ControlAsync("seek") == 200 && last is { Operation: CastOperation.Seek, Value: 14.5 },
            "An authorized browser can pause and seek its accepted file");
        receiver.Release(offer);
        check(!File.Exists(offer.LocalMedia) && await ControlAsync("play") == 410, "Releasing a file removes its temporary copy and invalidates its controls");

        var batch = Guid.NewGuid().ToString("N");
        async Task<(int Status, string Received, string Offer)> PartAsync(string key, int start,
            byte[]? content, long total = 6, string name = "海风.flac")
        {
            using var part = new HttpRequestMessage(HttpMethod.Post, Route("file"));
            part.Headers.Add("X-Cast-Transfer", key);
            if (content == null) part.Headers.Add("X-Cast-Cancel", "1");
            else
            {
                part.Headers.Add("X-Video-Name", Uri.EscapeDataString(name));
                part.Headers.Add("X-Cast-Offset", start.ToString(System.Globalization.CultureInfo.InvariantCulture));
                part.Headers.Add("X-Cast-Size", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
                part.Content = new ByteArrayContent(content);
            }
            using var response = await http.SendAsync(part, token);
            string Header(string field) => response.Headers.TryGetValues(field, out var values) ? values.Single() : "";
            return ((int)response.StatusCode, Header("X-Cast-Received"), Header("X-Cast-Offer"));
        }
        check((await PartAsync(batch, 0, [1], 2_147_483_649L)).Status == 413 &&
              (await PartAsync(batch, -1, [1])).Status == 400 &&
              (await PartAsync(batch, 1, [1])).Status == 410 &&
              (await PartAsync(batch, 0, [1], name: "不是媒体.cmd")).Status == 415 &&
              (await PartAsync("invalid", 0, [1])).Status == 400,
            "A resume needs a valid key, bounded extent and supported media");
        var prefix = await PartAsync(batch, 0, [1, 2, 3]);
        var other = Guid.NewGuid().ToString("N");
        check(prefix == (204, "3", "") && await PartAsync(batch, 0, [1, 2, 3]) == prefix &&
              receiver.Pending == null, "A duplicated prefix cannot be announced as a complete upload");
        check((await PartAsync(batch, 4, [5, 6])).Status == 409 &&
              (await PartAsync(batch, 2, [3, 4])).Status == 409 &&
              (await PartAsync(batch, 3, [4, 5, 6], 7)).Status == 409 &&
              (await PartAsync(batch, 3, [4, 5, 6], name: "另一首.flac")).Status == 409 &&
              (await PartAsync(other, 3, [4, 5, 6])).Status == 409 &&
              (await PartAsync(other, 0, null)).Status == 204 && receiver.Pending == null,
            "A second transfer, gap or overlapping suffix cannot mix two received files");
        var accepted = await PartAsync(batch, 3, [4, 5, 6]);
        var pending = receiver.Pending!;
        check(accepted == (204, "", pending.Id.ToString("N")) && pending.IsMusic && pending.FromBrowser &&
              await PartAsync(batch, 3, [4, 5, 6]) == accepted && pending.LocalMedia != null &&
              File.ReadAllBytes(pending.LocalMedia).SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6 }),
            "Losing the last acknowledgment does not duplicate bytes or create another offer");
        var directory = Path.GetDirectoryName(pending.LocalMedia!)!;
        check((await PartAsync(batch, 0, null)).Status == 204 && receiver.Pending == null &&
              !File.Exists(pending.LocalMedia) && (await PartAsync(batch, 3, [4, 5, 6])).Status == 410,
            "A withdrawn approval cannot be reactivated by a late upload retry");
        var partial = await PartAsync(other, 0, [7, 8, 9]);
        check(partial.Received == "3" && Directory.EnumerateFiles(directory).Count() == 1 &&
              (await PartAsync(other, 0, null)).Status == 204 && !Directory.EnumerateFiles(directory).Any() &&
              (await PartAsync(other, 3, [1, 2, 3])).Status == 410, "Cancel removes only unaccepted temporary bytes");
    }
}
