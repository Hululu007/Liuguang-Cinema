// Built only in the WinUI QA configuration. No URLs or private metadata in the report.
using System.Diagnostics;
using SkiaSharp;
using System.Text.Json;
using TV.Services.Imaging;

using System.Collections.Concurrent;
using System.Net;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Services.Persistence;
using TV.Views;

namespace TV
{

public sealed partial class MainWindow
{
    private async Task CheckCoversAsync(string root, bool localOnly)
    {
        var path = Path.Combine(root, "window.jsonl");
        void Write(object value) => File.AppendAllText(path, JsonSerializer.Serialize(value) + Environment.NewLine);
        string stage = "start";
        try
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException();
            stage = "fixture";
            await ImageCacheService.CheckCoverRequestsAsync(DispatcherQueue);
            Write(new { concurrency = true, retry = true, diskRepair = true });
            if (localOnly)
            {
                await ImageCacheService.CheckCoverReuseAsync(DispatcherQueue, Write);
                Write(new { completed = true, coverReuse = true });
                return;
            }
            var config = await App.Services.Config.LoadAsync();
            var samples = 0;
            string? firstSite = null;
            using var images = new ImageCacheService(DispatcherQueue);
            foreach (var site in config.Sites.Where(x => x.Key is "DMmodu" or "giri" or "JPian"))
            {
                stage = site.Key;
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var token = limit.Token;
                var feed = await App.Services.Vod.GetHomeAsync(site, token);
                if (feed.List.Count < 8 && feed.Categories.Count > 0)
                    feed = await App.Services.Vod.GetCategoryAsync(site, feed.Categories[0].Id, 1, token);
                var urls = feed.List.Select(item => item.BestPicture).Where(url => !string.IsNullOrWhiteSpace(url)).Distinct().Take(28).ToList();
                Write(new { source = stage, total = feed.List.Count, urls = urls.Count });
                if (urls.Count == 0) continue;
                var cards = urls.Take(12).ToArray();
                var watch = Stopwatch.StartNew();
                images.Prefetch(urls, 16);
                async Task<(int Count, long First, long Median, long Last)> LoadAsync()
                {
                    watch.Restart();
                    var times = await Task.WhenAll(cards.Select(async url =>
                    {
                        var poster = await images.GetImageAsync(url, token);
                        return poster is { PixelWidth: > 0, PixelHeight: > 0 } ? watch.ElapsedMilliseconds : -1;
                    }));
                    var ok = times.Where(ms => ms >= 0).Order().ToArray();
                    return (ok.Length, ok.FirstOrDefault(-1), ok.Length == 0 ? -1 : ok[ok.Length / 2], watch.ElapsedMilliseconds);
                }
                var cold = await LoadAsync();
                var warm = await LoadAsync();
                Write(new { site = stage, requested = cards.Length, decoded = cold.Count, cold.First, cold.Median, cold.Last,
                    warm = warm.Count, warmMs = warm.Last });
                if (warm.Count < cold.Count || cold.Count == 0) throw new InvalidDataException("No decoded covers");
                samples += cold.Count;
                firstSite ??= site.Key;
            }
            if (samples == 0) throw new InvalidDataException("No target site");
            stage = "grid";
            await CheckCoverGridAsync(firstSite!, Write);
            Write(new { completed = true, covers = samples });
        }
        catch (Exception ex)
        {
            Write(new { stage, error = ex.GetType().Name, ex.HResult, fixture = stage == "fixture" && ex is InvalidDataException ? ex.Message : "", method = ex.TargetSite?.Name,
                stack = ex.StackTrace?.Split('\n').Take(5).Select(s => s.Trim().Split(" in ")[0]).ToArray() });
        }
        finally { if (!_closing) await ShutdownAsync(); }
    }

    private async Task CheckCoverGridAsync(string key, Action<object> report)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        var vod = ViewModel.Vod;
        await NavigateAsync("vod", false);
        while (!vod.Sites.Any(site => site.Key == key)) await Task.Delay(50, token);
        vod.SelectedSite = vod.Sites.First(site => site.Key == key);
        while (vod.IsLoading || vod.ShelfItems.Count < 6 || vod.SelectedSite.Key != key)
            await Task.Delay(50, token);

        async Task InspectAsync(string label)
        {
            var elapsed = Stopwatch.StartNew();
            var page = (VodPage)ContentFrame.Content;
            var grid = (GridView)page.FindName("Posters");
            grid.ScrollIntoView(vod.ShelfItems[0], ScrollIntoViewAlignment.Leading);
            int bound, ready, mismatch;
            do
            {
                await Task.Delay(70, token);
                bound = ready = mismatch = 0;
                for (int i = 0; i < Math.Min(10, vod.ShelfItems.Count); i++)
                {
                    if (grid.ContainerFromIndex(i) is not GridViewItem item ||
                        item.ContentTemplateRoot is not FrameworkElement root ||
                        root.FindName("PosterArt") is not Image poster || !poster.IsLoaded ||
                        string.IsNullOrWhiteSpace(vod.ShelfItems[i].Item.BestPicture)) continue;
                    bound++;
                    if (!ReferenceEquals(poster.DataContext, vod.ShelfItems[i]) ||
                        !ReferenceEquals(poster.Source, vod.ShelfItems[i].Poster)) mismatch++;
                    if (poster.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 } &&
                        poster.ActualWidth > 0 && poster.ActualHeight > 0) ready++;
                }
                if (bound >= 3 && ready == bound && mismatch == 0) break;
            } while (elapsed.ElapsedMilliseconds < 9000);
            report(new { grid = label, bound, ready, mismatch, elapsed = elapsed.ElapsedMilliseconds });
            if (bound < 3 || ready != bound || mismatch != 0) throw new InvalidDataException("Cover grid");
        }

        await InspectAsync("first");
        var shelf = (GridView)((VodPage)ContentFrame.Content).FindName("Posters");
        for (int j = 0; j < 3; j++)
        {
            shelf.ScrollIntoView(vod.ShelfItems[^1], ScrollIntoViewAlignment.Leading);
            await Task.Delay(90, token);
            shelf.ScrollIntoView(vod.ShelfItems[0], ScrollIntoViewAlignment.Leading);
            await Task.Delay(50, token);
        }
        await InspectAsync("recycled");
        foreach (var pause in new[] { 200, 35, 500 })
        {
            await NavigateAsync("search", false);
            await Task.Delay(pause, token);
            await NavigateAsync("vod", true);
            await InspectAsync($"back-{pause}");
        }
    }

}
}

namespace TV.Services.Imaging
{
public sealed partial class ImageCacheService
{
    private ImageCacheService(DispatcherQueue queue, CoverFixture handler)
    {
        _dispatcher = queue;
        _client = new HttpClient(handler);
    }

    private sealed class CoverFixture(byte[] content) : HttpMessageHandler
    {
        internal readonly ConcurrentDictionary<string, int> Hits = new();
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Shared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var key = request.RequestUri!.Segments.Last();
            var n = Hits.AddOrUpdate(key, 1, (_, count) => count + 1);
            if (key == "wait" && n == 1)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
                finally { Stopped.TrySetResult(); }
            }
            if (key == "shared")
            {
                Shared.TrySetResult();
                await Resume.Task.WaitAsync(token).ConfigureAwait(false);
            }
            if (key == "variant")
            {
                if (request.Headers.Contains("Cookie") || request.Headers.Contains("Authorization") ||
                    request.Headers.Referrer?.AbsoluteUri != "https://catalog.example.org/grid/" ||
                    request.Headers.UserAgent.ToString() is not ("Poster/1" or "Poster/2"))
                    return new(HttpStatusCode.Forbidden);
            }
            if (key == "redirect") return new(HttpStatusCode.Found)
                { Headers = { Location = new Uri("https://media.example.org/redirected") } };
            if (key == "redirected" && (request.Headers.UserAgent.ToString() == "Poster/1" ||
                request.Headers.Referrer?.Host == "catalog.example.org")) return new(HttpStatusCode.Forbidden);
            if (key.StartsWith("tile-", StringComparison.Ordinal)) await Task.Delay(85, token).ConfigureAwait(false);
            if (key == "missing") return new(HttpStatusCode.NotFound);
            if (key == "busy" && n == 1) return new(HttpStatusCode.ServiceUnavailable);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        }
    }

    internal static async Task CheckCoverReuseAsync(DispatcherQueue queue, Action<object> write)
    {
        using var picture = new SKBitmap(480, 720);
        picture.Erase(SKColors.CornflowerBlue);
        using var png = picture.Encode(SKEncodedImageFormat.Png, 100);
        var handler = new CoverFixture(png.ToArray());
        using var cache = new ImageCacheService(queue, handler);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = $"https://posters.example.org/{Guid.NewGuid():N}/";
        var tiles = Enumerable.Range(0, 16).Select(i => $"{server}tile-{i % 8}").ToArray();
        var watch = Stopwatch.StartNew();
        async Task<long> Load(string address)
        {
            if (await cache.GetImageAsync(address, limit.Token) is not { PixelWidth: > 0, PixelHeight: > 0 })
                throw new InvalidDataException("Cover decode");
            return watch.ElapsedMilliseconds;
        }

        var first = (await Task.WhenAll(tiles.Select(Load))).Order().ToArray();
        watch.Restart();
        var warm = await Task.WhenAll(tiles.Select(Load));
        var requests = handler.Hits.Values.Sum();
        write(new { images = first.Length, requests, firstMs = first[0], lastMs = first[^1], warmMs = warm.Max() });
        if (requests != 8) throw new InvalidDataException("Duplicate cover request");

        const string hint = "@Referer=https://catalog.example.org/grid/?sample=unused@User-Agent=Poster/1@Cookie=never";
        string variant = server + "variant" + hint;
        if (await cache.GetImageAsync(variant, limit.Token) is not { } small ||
            await cache.GetImageAsync(variant.Replace("Poster/1","Poster/2"), limit.Token) is not { } next ||
            small == next || handler.Hits["variant"] != 2 || cache.TryGetPreview(variant) != small ||
            cache.TryGetPreview(server+"variant") != null)
            throw new InvalidDataException("Isolated artwork hints");
        if (await cache.GetImageAsync(server + "redirect" + hint, limit.Token) is null ||
            handler.Hits.GetValueOrDefault("redirected") != 1) throw new InvalidDataException("Redirected hints");
    }

    internal static async Task CheckCoverRequestsAsync(DispatcherQueue queue)
    {
        using var picture = new SkiaSharp.SKBitmap(800, 900);
        picture.Erase(SkiaSharp.SKColors.CornflowerBlue);
        using var png = picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var fixture = new CoverFixture(png.ToArray());
        using var cache = new ImageCacheService(queue, fixture);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = limit.Token;
        string server = $"https://posters.example.org/{Guid.NewGuid():N}/";
        using var first = new CancellationTokenSource();
        var shared = server + "shared";
        cache.Prefetch([shared]);
        await fixture.Shared.Task.WaitAsync(token);
        var cancel = cache.GetImageAsync(shared, first.Token);
        var normal = cache.GetImageAsync(shared, token);
        var large = cache.GetImageAsync(shared, true, token);
        first.Cancel();
        try { await cancel; throw new InvalidOperationException("Stale cover"); }
        catch (OperationCanceledException) when (first.IsCancellationRequested) { }
        fixture.Resume.TrySetResult();
        if (await normal is not { PixelWidth: > 0 } small || await large is not { PixelWidth: > 0 } big ||
            big.DecodePixelWidth <= small.DecodePixelWidth || fixture.Hits["shared"] != 1) throw new InvalidDataException($"Coalescing transfers={fixture.Hits["shared"]} widths={normal.Result?.DecodePixelWidth}/{large.Result?.DecodePixelWidth}");

        using var only = new CancellationTokenSource();
        var pending = cache.GetImageAsync(server + "wait", only.Token);
        await fixture.Started.Task.WaitAsync(token);
        only.Cancel();
        try { await pending; throw new InvalidOperationException("Cancelled load"); }
        catch (OperationCanceledException) when (only.IsCancellationRequested) { }
        await fixture.Stopped.Task.WaitAsync(token);
        if (await cache.GetImageAsync(server + "wait", token) is null || fixture.Hits["wait"] != 2)
            throw new InvalidDataException("Reload after cancellation");
        if (await cache.GetImageAsync(server + "busy", token) is null || fixture.Hits["busy"] != 2)
            throw new InvalidDataException("Transient failure");
        if (await cache.GetImageAsync(server + "missing", token) != null ||
            await cache.GetImageAsync(server + "missing", token) != null || fixture.Hits["missing"] != 1)
            throw new InvalidDataException("Negative cache");
        var broken = server + "broken";
        Directory.CreateDirectory(AppPaths.Images);
        await File.WriteAllBytesAsync(DiskCachePath(broken), png.ToArray()[..20], token);
        if (await cache.GetImageAsync(broken, token) is null || fixture.Hits["broken"] != 1)
            throw new InvalidDataException("Corrupt disk entry");
    }
}
}
