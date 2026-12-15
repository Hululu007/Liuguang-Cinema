using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;
using TV.Models;

namespace TV.Services.Casting;

internal sealed partial class CastNetwork
{
    // One writer per receiver. A retry acknowledges an exact completed prefix,
    // never appends it twice. No filenames or resume keys are accepted as paths.
    private const int MaximumPartBytes = 4 * 1024 * 1024;
    private const long IdleUploadMs = 120_000;
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    private PendingFile? _transfer;
    private CompletedFile? _receipt;
    private Task? _uploadCleanup;

    private sealed record UploadKey(Guid Id, IPAddress Sender, string Name, long Length);
    private sealed record CompletedFile(UploadKey Key, Guid Offer);
    private sealed class PendingFile(UploadKey key, string path)
    {
        public UploadKey Key { get; } = key;
        public string Path { get; } = path;
        public long Received, Touched = Environment.TickCount64;
    }

    private void DiscardPartial()
    {
        var transfer = _transfer;
        _transfer = null;
        DeleteVideo(transfer?.Path);
    }

    private async Task RemoveIdleUploadsAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_uploadGate.Wait(0, token)) continue;
                try
                {
                    if (_transfer is { } file && Environment.TickCount64 - file.Touched >= IdleUploadMs)
                        DiscardPartial();
                }
                finally { _uploadGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ReceiveFileAsync(HttpContext context)
    {
        var request = context.Request;
        var headers = request.Headers;
        var response = context.Response;
        var peer = context.Connection.RemoteIpAddress!;
        var segmented = headers.ContainsKey("X-Cast-Transfer");
        var cancel = headers.ContainsKey("X-Cast-Cancel");
        var id = Guid.Empty;
        if (segmented && (!Guid.TryParseExact(headers["X-Cast-Transfer"], "N", out id) || id == Guid.Empty) ||
            !segmented && (cancel || headers.ContainsKey("X-Cast-Offset") || headers.ContainsKey("X-Cast-Size")))
        {
            response.StatusCode = 400;
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _lifetime.Token);
        deadline.CancelAfter(segmented ? TimeSpan.FromSeconds(85) : TimeSpan.FromMinutes(30));
        var token = deadline.Token;
        try
        {
            if (!await _uploadGate.WaitAsync(cancel ? 3000 : 0, token).ConfigureAwait(false))
            {
                response.StatusCode = segmented ? 429 : 409;
                return;
            }
            try
            {
                if (cancel)
                {
                    if (request.ContentLength is > 0 || headers["X-Cast-Cancel"] != "1") { response.StatusCode = 400; return; }
                    if (_transfer?.Key is { } key && key.Id == id && key.Sender.Equals(peer)) DiscardPartial();
                    if (_receipt is { } last && last.Key.Id == id && last.Key.Sender.Equals(peer)) Reject(last.Offer);
                    response.StatusCode = 204;
                    return;
                }
                var header = headers["X-Video-Name"].ToString();
                if (header.Length is 0 or > 1600) { response.StatusCode = 400; return; }
                var filename = Path.GetFileName(Uri.UnescapeDataString(header));
                var extension = Path.GetExtension(filename);
                var music = AudioMedia.Extensions.Contains(extension);
                if (request.ContentLength > MaximumVideoBytes) { response.StatusCode = 413; return; }
                if ((!VideoExtensions.Contains(extension) && !music) || request.ContentLength is 0)
                {
                    response.StatusCode = 415;
                    return;
                }
                if (segmented)
                {
                    await ReceivePartAsync(context, peer, id, filename, music, token).ConfigureAwait(false);
                    return;
                }

                // Older sender pages and small files can still use one POST.
                if (_transfer != null || Pending != null) { response.StatusCode = 409; return; }
                var file = NewTemporaryPath(extension);
                var complete = false;
                try
                {
                    var length = await WritePartAsync(request, file, 0, token).ConfigureAwait(false);
                    if (length == 0 || request.ContentLength is { } expected && length != expected)
                    {
                        response.StatusCode = 400;
                        return;
                    }
                    complete = Announce(context, filename, file, music) != null;
                }
                finally { if (!complete) DeleteVideo(file); }
            }
            finally { _uploadGate.Release(); }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || _lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { response.StatusCode = 408; }
        catch (UriFormatException) { response.StatusCode = 400; }
        catch (BadHttpRequestException ex) { response.StatusCode = ex.StatusCode; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log($"保存投屏文件失败 ({ex.GetType().Name} 0x{ex.HResult:X8})");
            response.StatusCode = 507;
        }
    }

    private async Task ReceivePartAsync(HttpContext context, IPAddress peer, Guid id, string name, bool music, CancellationToken token)
    {
        var request = context.Request;
        var response = context.Response;
        if (!long.TryParse(request.Headers["X-Cast-Offset"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            !long.TryParse(request.Headers["X-Cast-Size"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ||
            request.ContentLength is not { } length || length <= 0 || size <= 0)
        {
            response.StatusCode = 400;
            return;
        }
        if (size > MaximumVideoBytes || length > MaximumPartBytes) { response.StatusCode = 413; return; }
        if (offset > size - length) { response.StatusCode = 400; return; }
        var key = new UploadKey(id, peer, name, size);
        // A lost response after the last part must never prompt for approval twice.
        if (_receipt is { } receipt && receipt.Key == key)
        {
            lock (_gate)
            {
                ExpireOffer();
                if (_active?.Id != receipt.Offer && _pending?.Offer.Id != receipt.Offer)
                { response.StatusCode = 410; return; }
            }
            RespondToOffer(context, CastOfferResult.Ready, receipt.Offer);
            return;
        }
        if (Pending != null) { response.StatusCode = 409; return; }
        if (_transfer is { } old && Environment.TickCount64 - old.Touched >= IdleUploadMs) DiscardPartial();
        if (_transfer == null)
        {
            if (offset != 0) { response.StatusCode = 410; return; }
            _transfer = new PendingFile(key, NewTemporaryPath(Path.GetExtension(name)));
            _uploadCleanup ??= RemoveIdleUploadsAsync(_lifetime.Token);
        }
        var file = _transfer;
        if (file.Key != key || offset > file.Received || offset < file.Received && offset + length > file.Received)
        {
            response.StatusCode = 409;
            return;
        }
        if (offset == file.Received)
        {
            try
            {
                if (await WritePartAsync(request, file.Path, offset, token).ConfigureAwait(false) != offset + length)
                { DiscardPartial(); response.StatusCode = 400; return; }
                file.Received = offset + length;
                file.Touched = Environment.TickCount64;
            }
            catch
            {
                // Leave only confirmed bytes on disk when the connection drops.
                if (offset == 0) DiscardPartial();
                else
                {
                    try { using var partial = File.Open(file.Path, FileMode.Open, FileAccess.Write); partial.SetLength(offset); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiscardPartial(); }
                }
                throw;
            }
        }
        if (file.Received < size)
        {
            response.Headers["X-Cast-Received"] = file.Received.ToString(CultureInfo.InvariantCulture);
            response.StatusCode = 204;
            return;
        }
        if (Announce(context, name, file.Path, music) is { } offer)
        {
            _receipt = new CompletedFile(key, offer);
            _transfer = null;
        }
        else DiscardPartial();
    }

    private string NewTemporaryPath(string extension)
    {
        Directory.CreateDirectory(_directory);
        return Path.Combine(_directory, Guid.NewGuid().ToString("N") + extension.ToLowerInvariant());
    }

    private static async Task<long> WritePartAsync(HttpRequest request, string file, long offset, CancellationToken token)
    {
        await using var target = new FileStream(file, offset == 0 ? FileMode.CreateNew : FileMode.Open,
            FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        if (target.Length < offset) throw new IOException("已接收的内容不完整。");
        if (target.Length != offset) target.SetLength(offset);
        target.Position = offset;
        await request.Body.CopyToAsync(target, token).ConfigureAwait(false);
        await target.FlushAsync(token).ConfigureAwait(false);
        return target.Length;
    }

    private Guid? Announce(HttpContext context, string name, string file, bool music)
    {
        var title = CleanTitle(Path.GetFileNameWithoutExtension(name));
        var offer = new CastOffer(Guid.NewGuid(), title, context.Connection.RemoteIpAddress!, null, file, music, FromBrowser: true);
        var result = Offer(offer);
        RespondToOffer(context, result, offer.Id);
        return result == CastOfferResult.Ready ? offer.Id : null;
    }
}
