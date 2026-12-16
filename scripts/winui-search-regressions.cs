// Compiled only into isolated -p:WinUIPlaybackQA=true builds.
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TV.Models;
using TV.ViewModels;

namespace TV;

public sealed partial class MainWindow
{
    private async Task CheckMatchedSourcesAsync(string root, string output)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var searches = 0;
        var details = 0;
        var path = Path.Combine(root, "matched.json");
        var servers = new [] { "a", "b", "c" };
        const string title = "流光列车";
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        var server = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen:true);
                var line = await reader.ReadLineAsync(token) ?? "";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                var target = new Uri($"http://127.0.0.1:{port}" + line.Split(' ')[1]);
                var site = target.Segments[1].Trim('/');
                var query = System.Web.HttpUtility.ParseQueryString(target.Query);
                var search = query["wd"] is not null;
                var detail = query["ids"] is not null;
                if (search) Interlocked.Increment(ref searches);
                if (detail) Interlocked.Increment(ref details);
                var full = site == "a" && search || detail;
                var body = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    page = 1, pagecount = 1, total = 1, limit = 20,
                    @class = new[] { new {type_id = "1", type_name = "电影"} },
                    list = new[] { new
                    {
                        vod_id = site, vod_name = title, type_name = "电影", vod_year = site == "c" ? "1993" : "2026",
                        vod_play_from = full ? "本地线路" : "",
                        vod_play_url = full ? $"第1集$http://127.0.0.1:{port}/{site}/one.mp4#第2集$http://127.0.0.1:{port}/{site}/two.mp4" : ""
                    }}
                });
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), token);
                await stream.WriteAsync(body, token);
            }
        }, token);
        var phase = "import";
        try
        {
            await App.Services.Database.SetSettingAsync("douban.enabled", "false");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                sites = servers.Select(id => new { key = $"match{id}", name = $"片源{id}", type = 1,
                    api = $"http://127.0.0.1:{port}/{id}/api.php/provide/vod", searchable = 1 })
            }), token);
            await App.Services.Config.ImportLocalAsync(path, cancellationToken:token);
            var search = ViewModel.Search;
            var vod = ViewModel.Vod;
            await NavigateAsync("search", false);
            await search.PrepareAsync();
            search.Query = title;
            phase = "search";
            var timer = Stopwatch.StartNew();
            await search.SubmitCommand.ExecuteAsync(null).WaitAsync(token);
            var searchMs = timer.ElapsedMilliseconds;
            var hits = search.Scopes.FirstOrDefault(scope => scope.Site?.Name == "片源a")?.Group?.Hits;
            var first = hits is { Count: > 0 } ? hits[0] : null;
            Write(new { phase, searches, details, searchMs, rows = search.Rows.Count, scopeCount = search.Scopes.Count,
                a = first?.SearchSourceCount });
            if (first is null || searches != 3 || !search.Rows.Any(hit => hit.Item.Year == "2026" && hit.SearchSourceCount == 2))
                throw new InvalidDataException("Search did not keep the year boundary.");
            var initialDetails = details;
            phase = "open";
            timer.Restart();
            search.OpenResultCommand.Execute(first);
            async Task WaitEpisodes(string id)
            {
                while (vod.Detail?.Id != id || vod.IsDetailLoading || vod.Episodes.Count != 2)
                    await Task.Delay(10, token);
            }
            await WaitEpisodes("a");
            var detailMs = timer.ElapsedMilliseconds;
            if (vod.DetailSources.Count != 2 || searches != 3 || details != initialDetails || vod.IsFindingSources)
                throw new InvalidDataException("A complete result must not query again.");
            var second = vod.DetailSources.Single(x => x.Item.Id == "b");
            var original = vod.SelectedCard;
            phase = "switch";
            timer.Restart();
            vod.SelectedCard = second;
            await WaitEpisodes("b");
            var switchMs = timer.ElapsedMilliseconds;
            var cachedLine = vod.Lines[0];
            phase = "return";
            vod.SelectedCard = original;
            await WaitEpisodes("a");
            vod.SelectedCard = second;
            await WaitEpisodes("b");
            await Task.Delay(250, token);
            if (searches != 3 || details != initialDetails + 1 || !ReferenceEquals(cachedLine, vod.Lines[0]))
                throw new InvalidDataException("The same episodes were fetched or parsed twice.");
            Write(new { phase, searchMs, detailMs, switchMs, searches, details = details - initialDetails,
                episodes = vod.Episodes.Count, sources = vod.DetailSources.Count, reusedLines = true });

            phase = "pack-reminder";
            var settings = ViewModel.Settings;
            async Task<string?> ImportPackAsync(string id, string fingerprint)
            {
                var archivePath = Path.Combine(root, id + ".zip");
                using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
                {
                    await using var file = archive.CreateEntry("pack.json").Open();
                    await JsonSerializer.SerializeAsync(file, new
                    {
                        id, name = "联动测试规则", version = "1.0.0", repositoryFingerprints = new[] { fingerprint },
                        sites = new[] { new { key = "fixture-only", api = "csp_Test", kind = "info", message = "仅供测试" } }
                    }, cancellationToken: token);
                }
                return await settings.ImportRepoPackAsync(archivePath);
            }
            var missing = await ImportPackAsync("unmatched-test", new string('a', 64));
            if (missing is null || !missing.Contains("不含视频资源", StringComparison.Ordinal) ||
                !missing.Contains("已安装", StringComparison.Ordinal) ||
                !settings.RepoPacks.Any(row => row is { Id: "unmatched-test", IsInstalled: true, CanDownload: false }))
                throw new InvalidDataException("Unmatched pack lost its local status or reminder.");
            var identity = Services.Packs.RepoPackService.ComputeRepositoryFingerprint(App.Services.Config.Current!);
            var matched = await ImportPackAsync("matched-test", identity);
            if (matched != null || !settings.RepoPacks.Any(row => row is { Id: "matched-test", IsInstalled: true, CanDownload: false }))
                throw new InvalidDataException("A matching local pack should install without a reminder.");
            Write(new { phase, retainedUnmatched = true, matchingSilent = true, localOnly = true });
        }
        catch
        {
            Write(new { phase, searches, details, server = server.Status.ToString(), selected = ViewModel.Vod.Detail?.Id,
                episodes = ViewModel.Vod.Episodes.Count, sources = ViewModel.Vod.DetailSources.Count });
            throw;
        }
        finally
        {
            await limit.CancelAsync();
            listener.Stop();
            try { await server; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
