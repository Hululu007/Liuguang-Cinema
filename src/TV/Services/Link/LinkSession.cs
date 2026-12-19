using System.Collections.Concurrent;
using System.Text.Json;
using TV.Services.Vod;

namespace TV.Services.Link;

internal enum LinkMedium { Lan, Usb, Bluetooth }

/// <summary>One authenticated connection. Pending operations never cross a reconnect.</summary>
internal sealed class LinkSession(Stream stream, CancellationToken lifetime, LinkMedium medium = LinkMedium.Lan) : IDisposable
{
    internal LinkMedium Medium { get; } = medium;
    internal bool Bluetooth => Medium==LinkMedium.Bluetooth;
    internal bool Usb => Medium==LinkMedium.Usb;
    internal object CatalogStamp { get; } = new();
    internal CancellationToken Lifetime => _stop.Token;
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _capacity = medium==LinkMedium.Bluetooth ? new(3, 3) : new(6, 6);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _sequence;
    private volatile Dictionary<string, bool> _sites = new(StringComparer.Ordinal);
    private int _closed;
    internal volatile bool Ready;
    private readonly SemaphoreSlim _syncSignal = new(0, 1);
    private volatile TaskCompletionSource<JsonElement>? _syncReply;
    private long _syncId;
    internal LinkScope RemoteScopes { get; set; }
    internal volatile string SyncStatus = "";

    internal void RequestSync()
    {
        if (_syncSignal.CurrentCount == 0)
            try { _syncSignal.Release(); } catch (SemaphoreFullException) { }
    }

    internal async Task SynchronizeAsync(LinkSync sync, LinkScope scopes, string binding)
    {
        var token = _stop.Token;
        if (scopes == 0) { SyncStatus = "在电脑上选择同步内容"; return; }
        scopes &= RemoteScopes;
        if (scopes == 0) { SyncStatus = "请在安卓端也开启对应类别"; return; }
        var sendRows = true;
        var requestRows = true;
        var previousPending = int.MaxValue;
        var burst = 0;
        int updatedDesktop = 0, updatedPhone = 0, waiting = 0;
        while (!token.IsCancellationRequested)
        {
            var advance = false;
            try
            {
                SyncStatus = "正在核对两台设备的记录…";
                var rows = sendRows ? await sync.SnapshotAsync(scopes, token).ConfigureAwait(false) : new List<SyncItem>();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(Bluetooth ? 45 : 25));
                var id = Interlocked.Increment(ref _syncId);
                var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _syncReply = reply;
                await SendAsync(new { kind = "sync", id, scopes = (int)scopes, clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), skipReplyRows = !requestRows, rows }, timeout.Token).ConfigureAwait(false);
                var frame = await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (frame.String("error") != "") throw new InvalidDataException("手机同步处理失败，将重新核对。");
                if (frame.GetProperty("scopes").GetInt32() != (int)scopes) throw new InvalidDataException("同步范围已变化。");
                var phone = Math.Clamp(frame.GetProperty("applied").GetInt32(), 0, LinkSyncPolicy.Limit);
                var phoneDeferred = Math.Clamp(frame.GetProperty("deferred").GetInt32(), 0, LinkSyncPolicy.Limit);
                var phonePending = frame.TryGetProperty("remaining", out var remaining) && remaining.TryGetInt32(out var n) ? Math.Clamp(n,0,100_000) : 0;
                var phoneExcluded = frame.TryGetProperty("excluded", out var excluded) && excluded.TryGetInt32(out var e) ? Math.Clamp(e,0,100_000) : 0;
                var paged = frame.TryGetProperty("paged", out var flag) && flag.ValueKind == JsonValueKind.True;
                var (count, deferred) = await sync.MergeAsync(scopes, rows, frame, token, binding).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (sendRows) sync.Delivered(rows);
                updatedDesktop += count;
                updatedPhone += phone;
                waiting += deferred + phoneDeferred;
                var pending = sync.PendingBatch + phonePending;
                SyncStatus = $"{DateTime.Now:HH:mm:ss} 已同步 · 电脑更新 {updatedDesktop} 条 · 手机更新 {updatedPhone} 条" +
                    (waiting == 0 ? "" : $" · {waiting} 条等待仓库匹配、网络或容量恢复") +
                    (pending == 0 ? "" : $" · {pending} 条待后续分批核对") +
                    (sync.Excluded + phoneExcluded == 0 ? "" : $" · {sync.Excluded + phoneExcluded} 条不符合安全同步范围");
                // Older peers report a rotating queue. Only drain bounded, shrinking
                // sweeps, and stop asking a finished side to repeat its first page.
                advance = paged && pending > 0 && pending < previousPending && ++burst < 32;
                previousPending = pending;
                sendRows = sync.PendingBatch > 0;
                requestRows = phonePending > 0;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                SyncStatus = "同步超时，将自动重试";
                Diagnostics.Log("联动同步超时");
            }
            catch (InvalidDataException ex)
            {
                SyncStatus = ex.Message.Contains("范围") ? "同步范围已变化，正在重新协商" : "同步数据需要重新核对";
                Diagnostics.Log($"联动同步校验失败: {ex.Message}");
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
            {
                SyncStatus = "同步数据格式异常，将自动重试";
                Diagnostics.Log($"联动同步数据异常: {ex.GetType().Name}");
            }
            catch (IOException ex)
            {
                SyncStatus = "连接中断，恢复后继续同步";
                Diagnostics.Log($"联动同步连接中断: {ex.GetType().Name}");
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                SyncStatus = "暂时无法完成同步，将自动重试";
                Diagnostics.Log($"联动同步失败: {ex.GetType().Name}");
            }
            finally { _syncReply = null; }
            if (advance)
            {
                await Task.Delay(Bluetooth ? 500 : 250, token).ConfigureAwait(false);
                continue;
            }
            sendRows = requestRows = true;
            previousPending = int.MaxValue;
            burst = updatedDesktop = updatedPhone = waiting = 0;
            if (await _syncSignal.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false))
                await Task.Delay(250, token).ConfigureAwait(false);
        }
    }

    internal int Count => _sites.Count;

    internal bool Supports(string digest, bool search) => Ready && !_stop.IsCancellationRequested &&
        _sites.TryGetValue(digest, out var available) && (!search || available);

    internal void SetSites(JsonElement frame)
    {
        var list = frame.GetProperty("sites");
        if (list.GetArrayLength() > 4096) throw new InvalidDataException("站点数量超限。");
        var sites = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            var digest = item.String("hash");
            if (!LinkWire.IsKey(digest) || !sites.TryAdd(digest, item.GetProperty("search").GetBoolean()))
                throw new InvalidDataException("站点标识重复或无效。");
        }
        _sites = sites;
    }

    private async Task SendAsync(object message, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Never abandon half a frame on a live stream if just one caller leaves the page.
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Bluetooth ? 24 : 6));
            try { await LinkWire.WriteAsync(stream, message, timeout.Token).ConfigureAwait(false); }
            catch { Dispose(); throw; }
        }
        finally { _writer.Release(); }
    }

    internal async Task RunAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(48));
            var frame = await LinkWire.ReadAsync(stream, idle.Token).ConfigureAwait(false);
            switch (frame.String("kind"))
            {
                case "syncNow":
                    RequestSync();
                    break;
                case "synced":
                    if (frame.GetProperty("id").GetInt64() == Interlocked.Read(ref _syncId)) _syncReply?.TrySetResult(frame);
                    break;
                case "ping":
                    await SendAsync(new { kind = "pong" }, token).ConfigureAwait(false);
                    break;
                case "result":
                    var id = frame.GetProperty("id").GetInt64();
                    if (_pending.TryGetValue(id, out var pending)) pending.TrySetResult(frame);
                    break;
                default: throw new InvalidDataException("未知联动消息。");
            }
        }
    }

    internal async Task<JsonElement> QueryAsync(string hash, string op, string value, int page,
        IReadOnlyDictionary<string, string>? filters, CancellationToken token)
    {
        if (!Supports(hash, op == "search")) throw Unavailable();
        if (value.Length > 8192 || page is <= 0 or > 100000 || filters?.Count > 32)
            throw new InvalidDataException("联动请求参数超限。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Bluetooth ? 40 : 24));
        var id = Interlocked.Increment(ref _sequence);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = false;
        try
        {
            await _capacity.WaitAsync(timeout.Token).ConfigureAwait(false);
            held = true;
            _pending[id] = reply;
            await SendAsync(new { kind = "query", id, hash, op, value, page, filters }, timeout.Token).ConfigureAwait(false);
            var response = await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (response.String("hash") != hash || !Supports(hash, op == "search")) throw Unavailable();
            if (response.String("error").Length != 0)
                throw Unavailable(response.String("error") switch
                {
                    "unsupported" => "手机暂时无法读取这个站点，请在手机上检查仓库和目录权限。",
                    "timeout" => "手机读取超时，请检查站点网络后重试。",
                    "large" => "站点单页数据过大，请换一个分类或缩小搜索范围。",
                    "permission" => "手机未授予读取权限，请在手机上允许后重试。",
                    "debug" => "手机数据线调试未授权或已断开，请核对 USB 调试授权。",
                    "bluetooth" => "手机蓝牙未就绪，请重新配对或切换连接方式。",
                    "certificate" => "证书校验失败，请重新核对绑定关系。",
                    _ => "手机未能读取目录，请先在手机上检查该站点。"
                });
            return response.GetProperty("data");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Unavailable(_stop.IsCancellationRequested ? "手机已断开，请恢复连接后重试。" : "手机读取超时，请重试。");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { throw Unavailable(); }
        finally
        {
            if (_pending.TryRemove(id, out _) && !reply.Task.IsCompleted && !_stop.IsCancellationRequested)
                _ = CancelAsync(id);
            if (held) _capacity.Release();
        }
    }

    private async Task CancelAsync(long id)
    {
        try { await SendAsync(new { kind = "cancel", id }, _stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    internal static SiteUnavailableException Unavailable(string message = "手机未连接或仓库已变化，请确认两端使用同一来源后重试。") =>
        new(message, "android-link-unavailable");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Ready = false;
        _stop.Cancel();
        stream.Dispose();
    }
}
