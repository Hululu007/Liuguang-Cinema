using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TV.Models;
using System.Threading;
using System.Threading.Tasks;
using TV.Services.Playback;
using TV.Services.Vod.Native;

internal static class DesktopRegressions
{
    internal static void Run(Action<bool, string> check)
    {
        check(new uint[] { 0x88890010, 0x800706CC, 0x80070490, 0x88890004 }
              .All(error => AudioEndpoint.ClassifyError(unchecked((int)error)) == AudioEndpoint.Readiness.Unavailable) &&
              AudioEndpoint.ClassifyError(unchecked((int)0x88890008)) == AudioEndpoint.Readiness.Unknown,
            "Only missing/blocked endpoints trigger video-only fallback, not a warm-up format mismatch");
        check(Enum.GetValues<AudioEndpoint.Readiness>().All(state => !AudioEndpoint.RequiresFallback(state, 1) &&
              AudioEndpoint.RequiresFallback(state, 0) == (state is AudioEndpoint.Readiness.Timeout or AudioEndpoint.Readiness.Unavailable)),
            "DirectSound still attempts playback on an unavailable WASAPI probe");
        var handoff = new AudioEndpoint.Handoff();
        handoff.Attach(7);
        handoff.Observe(6,4000,true,1);
        handoff.Observe(7,0,true,1);
        handoff.Observe(7,4000,false,1);
        handoff.Observe(7,4000,true,-1);
        check(!handoff.Released,"No cross-session, unstarted, paused or missing-track release of the shared audio device");
        handoff.Observe(7,200,true,1);
        handoff.Release();
        check(handoff.Released,"First active audio clock releases the warm-up without waiting for the full deadline");
        var pending = new TaskCompletionSource<AudioEndpoint.Readiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new AudioEndpoint.DelayedOutput(5, 5000, pending.Task);
        check(!delayed.TryTake(5, 5001), "No speculative restart while the original endpoint probe is pending");
        pending.SetResult(AudioEndpoint.Readiness.Ready);
        check(!delayed.TryTake(6, 6000) && delayed.TryTake(5, 6100) && !delayed.TryTake(5, 6150),
            "Late audio activation is consumed exactly once in its own media session");
        check(!new AudioEndpoint.DelayedOutput(5, 10, pending.Task).TryTake(5, 20011) &&
              !new AudioEndpoint.DelayedOutput(5, 10, Task.FromResult(AudioEndpoint.Readiness.Unavailable)).TryTake(5, 15) &&
              !new AudioEndpoint.DelayedOutput(5, 10, Task.FromCanceled<AudioEndpoint.Readiness>(new CancellationToken(true))).TryTake(5, 15),
            "No automatic restart on expired, disconnected or cancelled audio devices");
        var warming = new TaskCompletionSource<AudioEndpoint.Readiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        check(AudioEndpoint.WaitAsync(warming.Task, TimeSpan.FromMilliseconds(15), CancellationToken.None)
                  .GetAwaiter().GetResult() == AudioEndpoint.Readiness.Timeout && !warming.Task.IsCompleted,
            "An unresponsive endpoint cannot hold media startup; a waiter does not destroy the shared probe");
        var canceled = false;
        try { AudioEndpoint.WaitAsync(warming.Task, TimeSpan.FromSeconds(2), new CancellationToken(true)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { canceled = true; }
        warming.SetResult(AudioEndpoint.Readiness.Ready);
        check(canceled && AudioEndpoint.WaitAsync(warming.Task, TimeSpan.FromSeconds(2), CancellationToken.None)
                  .GetAwaiter().GetResult() == AudioEndpoint.Readiness.Ready,
            "Episode changes cancel their own waiter while a recovered endpoint remains reusable");
        check(!PageWindow.NeedsPage(500, 2400, 1400) && PageWindow.NeedsPage(500, 2400, 1475),
            "Begin fetching as the last 85% of a viewport approaches");
        check(PageWindow.NeedsPage(820, 289, 0) && PageWindow.NeedsPage(150, 390, 0) &&
            !PageWindow.NeedsPage(3200, 4301, 0), "Fill a short first page with bounded prefetch distance");
        check(!PageWindow.NeedsPage(0, 500, 0) && !PageWindow.NeedsPage(500, 0, 0) &&
            !PageWindow.NeedsPage(400, 400, -5) && !PageWindow.NeedsPage(540, double.NaN, 0),
            "Hidden and invalid viewports cannot start a page request");
        check(PageWindow.NewRows(new[] { 1, 2 }, new[] { 2, 3, 4, 3, 7, 2 }, id => id).SequenceEqual(new[] { 3, 4, 7 }),
            "Deduplicate overlapping pages without reordering subsequent episodes");

        var gallery = Enumerable.Range(0, 9).Select(_ => new object()).ToArray();
        var shelf = new System.Collections.ObjectModel.ObservableCollection<object>(gallery.Skip(3));
        var mutations = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        shelf.CollectionChanged += (_, args) => mutations.Add(args.Action);
        PageWindow.Reconcile(shelf, gallery, 3);
        check(mutations.Count == 0 && shelf.SequenceEqual(gallery.Skip(3)), "Do not reset the poster shelf when its contents have not changed");
        var next = gallery.ToArray();
        next[6] = new object();
        PageWindow.Reconcile(shelf, next, 3);
        check(mutations.SequenceEqual([System.Collections.Specialized.NotifyCollectionChangedAction.Replace]) && shelf.SequenceEqual(next.Skip(3)),
            "Replace one poster without evicting its neighbors or resetting the scroll viewer");
        PageWindow.Reconcile(shelf, next);
        check(shelf.SequenceEqual(next), "Restoring the hero posters to the grid preserves their order");
        PageWindow.Reconcile(shelf, next[..4], 3);
        check(shelf.Count == 1 && ReferenceEquals(shelf[0], next[3]), "Remove stale rows when refreshing a shorter shelf");
        PageWindow.Reconcile(shelf, Array.Empty<object>(), 3);
        check(shelf.Count == 0, "Clear the entire gallery on an empty replacement source");

        foreach (var dpi in new[] { 1, 1.25, 1.5, 1.75, 2.0, 2.25 })
        {
            var values = from width in new[] { 320.8, 540, 853.35, 1094, 1198, 1574.1, 1911.9, 2498, 3808 }
                         from wide in new[] { false, true }
                         from density in new[] { 0, 1, 2 }
                         select (width, layout: CoverLayout.Measure(width, wide, density, dpi));
            check(values.All(x => x.layout.Columns is >= 1 and <= 14 && x.layout.CellHeight > 100 &&
                x.layout.Columns * x.layout.CellWidth <= x.width - 7.99 &&
                Math.Abs(x.layout.CellWidth * dpi - Math.Round(x.layout.CellWidth * dpi)) < .0001), $"Snap poster rows to device pixels at {dpi * 100}%");
        }
        check(CoverLayout.Measure(1218, false, 0, 1.5).Columns == 5 &&
            CoverLayout.Measure(1218, false, 1).Columns > CoverLayout.Measure(1218, false, 2).Columns,
            "Larger portrait covers and separate compact and spacious density choices");
        check(CoverLayout.Measure(double.NaN, false, -1, 0) is { Columns: 1, CellWidth: 1 },
            "Ignore invalid sizes during layout handoff");

        var fonts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Segoe UI", "等线" };
        var names = new TypePreferences { Scale = 106.751, Body = "等线", Card = "Segoe UI", Display = "Missing type", Danmaku = "file:///font" };
        var restored = JsonSerializer.Deserialize<TypePreferences>(JsonSerializer.Serialize(names))!.Validated(fonts);
        check(restored.Scale == 106.75 && restored.Body == "等线" && restored.Card == "Segoe UI" &&
            restored.Display == TypePreferences.Inherit && restored.Danmaku == TypePreferences.Inherit,
            "Persist decimal type scale and resolve only available font families");
        check(TypePreferences.NormalizeScale(-200) == 90 && TypePreferences.NormalizeScale(175) == 125 &&
            TypePreferences.NormalizeScale(double.PositiveInfinity) == 100 && TypePreferences.NormalizeScale(double.NaN) == 100,
            "Bound numeric font input and discard non-finite values");
        check(!TypePreferences.IsFontName(@"D:\untrusted.ttf") && !TypePreferences.IsFontName("remote#Font") &&
            !TypePreferences.IsFontName("one,two") && !TypePreferences.IsFontName("name\n") &&
            (names with { Body = "absent", UseSystem = true }).Validated(fonts) is { UseSystem: true, Body: TypePreferences.BuiltIn },
            "Never interpret restored font preferences as paths, URIs or fallback lists");

        var line = new PlaybackLine { Name = "线路 A", Episodes = Enumerable.Range(1, 151).Select(i => new Episode { Name = $"EP{i:D3}", Url = $"episode:{i}" }).ToList() };
        var result = EpisodeCollection.Visible(line, " ep01 ", true);
        check(result.Count == 10 && ReferenceEquals(result[0], line.Episodes[18]) && ReferenceEquals(result[^1], line.Episodes[9]),
            "Episode filter composes with reverse order and retains the original objects");
        check(EpisodeCollection.Visible(line, "", true)[0].Name == "EP151" && line.Episodes[0].Name == "EP001" &&
            EpisodeCollection.Visible(line, "missing", true).Count == 0 && EpisodeCollection.Visible(null, null, false).Count == 0,
            "Presentation order cannot change playback order or invent an episode");
        var collection = new EpisodeCollection();
        int resets = 0;
        collection.CollectionChanged += (_, _) => resets++;
        collection.Replace(result);
        collection.Replace(result);
        collection.Replace(EpisodeCollection.Visible(line, null, false));
        check(resets == 2, "Replace a long playlist once and skip redundant list resets");
        var previous = new PlaybackLine { Name = "A", Episodes = [new() { Name = "EP01" }, new() { Name = "第1集" }] };
        var expanded = new PlaybackLine { Name = "A", Episodes = [new() { Name = "序章" }, new() { Name = "第1集" }, new() { Name = "E1" }] };
        check(ReferenceEquals(WatchedEpisode.Match(previous, previous.Episodes[1], expanded), expanded.Episodes[2]),
            "Keep the second equal-name episode when a cloud listing grows");
        expanded.Episodes.RemoveAt(2);
        check(WatchedEpisode.Match(previous, previous.Episodes[1], expanded) == null &&
            WatchedEpisode.Match(previous, new Episode { Name = "EP01" }, expanded) == null,
            "Never jump to an earlier duplicate or a stale episode");
        expanded.Name = "B";
        check(WatchedEpisode.Match(previous, previous.Episodes[0], expanded) == null, "Do not transfer the selected episode into another line");

        var localEntry = new HistoryEntry { Id = @"vod:local:C:\影片\样片.mp4", PositionMs = 90500, DurationMs = 3751000 };
        check(localEntry.ProgressLabel == "01:30 / 1:02:31" && localEntry.LocalMediaPath == @"C:\影片\样片.mp4",
            "Local history shows elapsed and total time instead of repeating the filename");
        localEntry.PositionMs = localEntry.DurationMs;
        check(localEntry.ProgressLabel.Length == 0 &&
            new[] { @"\\server\share\video.mp4", @"\\?\C:\video.mp4", @"C:\clip.mp4:sidecar", "file:///c:/video.mp4", "C:clip.mp4" }
                .All(p => new HistoryEntry { Id = "vod:local:" + p }.LocalMediaPath is null),
            "History art never follows remote paths, device paths, alternate streams or relative paths");

        var episodeRequest = new PlaybackRequest { Kind = PlaybackKind.Vod, SiteKey = "fixtures", Lines = [previous, expanded], EpisodeIndex = 1 };
        check(WatchedEpisode.EquivalentEpisode(episodeRequest, expanded) == -1,
            "A missing duplicate must not auto-switch to the same numeric index");
        expanded.Episodes.Add(new Episode { Name = "第一集" });
        check(WatchedEpisode.EquivalentEpisode(episodeRequest, expanded) == 2,
            "Auto-switch carries a duplicate occurrence across naming formats");
        var feature = new PlaybackLine { Name = "原画", Episodes = [new Episode { Name = "正片" }] };
        var alternate = new PlaybackLine { Name = "高清", Episodes = [new Episode { Name = "1080P 国语" }] };
        var film = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "样片", Lines = [feature, alternate] };
        check(WatchedEpisode.EquivalentEpisode(film, alternate) == 0,
            "Feature quality labels identify the same movie and retain progress on manual line switch");
        alternate.Name = "预告片";
        check(WatchedEpisode.EquivalentEpisode(film, alternate) == -1, "Never auto-select a trailer as the film");
        alternate.Name = "高清";
        feature.Episodes[0].Name = "S01E02";
        alternate.Episodes[0].Name = "S02E02";
        check(WatchedEpisode.EquivalentEpisode(film, alternate) == -1, "Two single-entry lines cannot bypass season matching");
        check(TV.Services.Vod.SourceRecoveryService.FindEpisode(film, [alternate]) == null,
            "Source recovery cannot carry progress across seasons");
        var wrong = new PlaybackLine { Name = previous.Name, Episodes =
            [new Episode { Name = "第8集" }, new Episode { Name = "第9集" }] };
        check(TV.Services.Vod.SourceRecoveryService.FindEpisode(episodeRequest, [wrong]) == null,
            "Known sources never reuse a numeric offset when episode labels disagree");
        check(TV.Services.Vod.SourceRecoveryService.FindEpisode(episodeRequest, [wrong, expanded]) == (1, 2),
            "Recovery checks every line for the same occurrence even when the former line name exists");

        static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
        var folders = BilibiliAccountService.ParseFolders(Parse("""
            {"list":[{"id":4200000000,"title":" 默认 ","media_count":5},{"id":1,"title":"追番"},
                     {"id":1,"title":"重复"},{"id":0,"title":"无效"}]}
            """));
        check(folders is [{ Id: 4200000000, Name: "默认", Count: 5 }, { Id: 1 }], "Keep 64-bit favorites folder IDs, names and order");
        var profile = new BilibiliIdentity(5678901234, "匿名", 1);
        var recent = BilibiliAccountService.LibraryPath(profile, 0, folders[0].Id, 1, " A & B ", 1, 3);
        var views = BilibiliAccountService.LibraryPath(profile, 0, folders[0].Id, 2, "", 2, 0);
        var fallback = BilibiliAccountService.LibraryPath(profile, 0, folders[0].Id, 1, "", -1, 0);
        check(recent.Contains("media_id=4200000000&pn=1") && recent.EndsWith("&order=pubtime&keyword=A%20%26%20B") &&
            views.EndsWith("&order=view") && fallback.EndsWith("&order=mtime"), "Favorite order and escaped search stay inside the current folder");
        var watching = BilibiliAccountService.LibraryPath(profile, 2, 0, 4, "本地查询", 1, 2);
        var all = BilibiliAccountService.LibraryPath(profile, 1, 0, 1, "", 0, 0);
        check(watching.EndsWith("?vmid=5678901234&type=2&pn=4&ps=30&follow_status=2") &&
            all.EndsWith("?vmid=5678901234&type=1&pn=1&ps=30"), "Separate follow types, local keyword privacy and status filters");
        var mixed = Parse("""{"total":61,"list":[{"season_id":3,"title":"在看","follow_status":2},{"season_id":4,"title":"看过","follow_status":3}]}""");
        check(BilibiliVodProvider.ParseLibraryPage(mixed, 1, 1, 2) is { HasMore: true, Unavailable: 0, Items: [{ Id: "ss3" }] } &&
            BilibiliVodProvider.ParseLibraryPage(mixed, 2, 1, 1) is { HasMore: true, Unavailable: 0, Items.Count: 0 },
            "Skip mixed follow statuses without counting them as expired or losing the next page");
        var favorites = BilibiliVodProvider.ParseLibraryPage(Parse("""
            {"has_more":true,"medias":[
                {"id":5,"type":2,"bvid":"BV1xx411c7mD","title":"<em>视频</em>","duration":3701,"upper":{"name":"作者"},"cover":"//i0.hdslb.com/example.jpg"},
                {"id":5,"type":2,"bvid":"BV1xx411c7mD","title":"重复视频"},
                {"id":5,"type":12,"title":"文章"},{"id":6,"type":2,"attr":9,"title":"已删除"},
                {"id":7,"type":2,"attr":1,"title":"不可看"},{"id":8,"type":2,"title":"已失效视频"},
                {"id":9,"type":2,"title":"旧版","cover":"https://i0.hdslb.com.invalid/bad"}]}
            """), 0, 1);
        check(favorites is { HasMore: true, Unavailable: 4 } &&
            favorites.Items is [{ Id: "BV1xx411c7mD", Name: "视频", Director: "作者", Remarks: "1:01:41", Picture: "https://i0.hdslb.com/example.jpg" },
                { Id: "9", Picture: "" }], "Discard non-video and expired favorites, retain authors, durations and trusted covers");
        var followPage = Parse("""
            {"total":31,"list":[{"season_id":123,"title":"剧集","new_ep":{"index_show":"更新至第12集"}},{"title":"无编号"}]}
            """);
        check(BilibiliVodProvider.ParseLibraryPage(followPage, 1, 1) is { HasMore: true, Unavailable: 1, Items: [{ Id: "ss123", TypeName: "番剧", Remarks: "更新至第12集" }] } &&
            BilibiliVodProvider.ParseLibraryPage(followPage, 2, 2) is { HasMore: false, Items: [{ TypeName: "电视剧" }] } &&
            !BilibiliVodProvider.ParseLibraryPage(Parse("""{"has_more":true,"medias":null}"""), 0, 1).HasMore, "Bilibili follow types, empty lists and end of paging");
        var seasonData = Parse("""
            {"title":"示例","season_id":123,"publish":{"pub_time":"2026-03-04"},"episodes":[
                {"id":12,"aid":345,"cid":678,"title":"1","long_title":"开篇"},
                {"id":12,"aid":345,"cid":678,"title":"1"},{"id":13,"aid":345,"cid":0,"title":"2"}]}
            """);
        var season = BilibiliVodProvider.ParseSeason("ss123", seasonData);
        check(season is { Year: "2026", SiteKey: BilibiliVodProvider.LibraryKey } &&
            season.PlayUrl.EndsWith("$345+678+ep12", StringComparison.Ordinal) && !season.PlayUrl.Contains('#'),
            "Native episode carries aid, cid and ep_id once per valid episode");
        var mixedSeason = BilibiliVodProvider.ParseSeason("ss15", Parse("""
            {"title":"剧集","season_id":15,"episodes":[
              {"id":1,"aid":4,"cid":7,"title":"1","section_type":0},
              {"id":2,"aid":5,"cid":8,"title":"2","badge":"预告","section_type":1},
              {"id":3,"aid":5,"cid":9,"title":"2","badge":"会员","section_type":0},
              {"id":4,"aid":5,"cid":10,"title":"3","show_title":"第3集预告","section_type":1},
              {"id":5,"aid":5,"cid":11,"title":"特别篇","long_title":"最后的预告","section_type":0}]}
            """));
        check(mixedSeason.PlayUrl == "第1集$4+7+ep1#第2集 会员$5+9+ep3#特别篇 最后的预告$5+11+ep5",
            "Keep genuine and subscriber episodes in order while removing interleaved previews");
        var wrongSeason = false;
        try { BilibiliVodProvider.ParseSeason("ss124", seasonData); } catch (InvalidDataException) { wrongSeason = true; }
        check(wrongSeason, "Do not present episodes from an unrelated Bilibili season");
        var restricted = 0;
        try { BilibiliVodProvider.CheckSeasonRights(Parse("""{"is_preview":true}""")); } catch (InvalidOperationException) { restricted++; }
        try { BilibiliVodProvider.CheckSeasonRights(Parse("""{"is_drm":1}""")); } catch (NotSupportedException) { restricted++; }
        BilibiliVodProvider.CheckSeasonRights(Parse("""{"is_preview":0,"is_drm":false}"""));
        check(!NativeVodProviderRouter.AllowsAutomaticTitleSearch(BilibiliVodProvider.LibraryKey, null) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch("", BilibiliVodProvider.NewLibrarySite()) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch("firstaid", new SourceSite { Type = 3, Api = "csp_FirstAidCAT" }) &&
            !NativeVodProviderRouter.AllowsAutomaticTitleSearch("local", null) &&
            NativeVodProviderRouter.AllowsAutomaticTitleSearch("cms", new SourceSite { Type = 1, Key = "cms" }),
            "Personal library, local files and non-movie entries avoid automatic movie metadata and cross-site queries");
        check(restricted == 2 && BilibiliVodProvider.NewLibrarySite() is { Searchable: 0, QuickSearch: 0 },
            "Never treat DRM or preview as full playback, never add the private site to public search");

        var repo = new ImportedRepository("https://example.invalid/private/path?credential=test", "QA", new ConfigDocument(),
            BackupUrl: "https://backup.invalid/private");
        check(repo.Description.StartsWith("example.invalid", StringComparison.Ordinal) &&
            !repo.Description.Contains("private") && !repo.Description.Contains("credential") &&
            (repo with { Url = "file:///private/config.json" }).Origin == "本地仓库", "Do not display private paths or query parameters on repository cards");
        foreach (var (name, marker) in new[] { ("Agreement", "用户协议"), ("Disclaimer", "免责声明"), ("License", "MIT License") })
        {
            using var stream = typeof(VodItem).Assembly.GetManifestResourceStream("TV.Legal." + name)
                ?? throw new InvalidDataException("Missing embedded notice: " + name);
            using var reader = new StreamReader(stream);
            check(reader.ReadToEnd().Contains(marker, StringComparison.Ordinal), "Offline about dialog resource " + name);
        }
    }
}
