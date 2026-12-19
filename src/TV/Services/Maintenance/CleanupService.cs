using System.Runtime.InteropServices;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Maintenance;

public enum CleanupRiskLevel
{
    Safe,
    Caution,
    High
}

public sealed record CleanupDetailItem(
    string Name,
    string Detail,
    long Bytes,
    string KindLabel,
    DateTimeOffset? ModifiedAt = null)
{
    public bool HasBytes => Bytes > 0;
    public string SizeText => Bytes > 0 ? CleanupCategory.FormatSize(Bytes) : string.Empty;
    public string TimeText => ModifiedAt is { } dt ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
    public string MetaLine => string.IsNullOrEmpty(SizeText)
        ? (string.IsNullOrEmpty(TimeText) ? KindLabel : $"{KindLabel} · {TimeText}")
        : (string.IsNullOrEmpty(TimeText) ? $"{KindLabel} · {SizeText}" : $"{KindLabel} · {SizeText} · {TimeText}");
}

public sealed partial class CleanupCategory(
    string id,
    string name,
    string description,
    long bytes,
    int files,
    bool selected = false,
    CleanupRiskLevel risk = CleanupRiskLevel.Safe,
    IReadOnlyList<CleanupDetailItem>? items = null) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public long Bytes { get; } = bytes;
    public int Files { get; } = files;
    public CleanupRiskLevel Risk { get; } = risk;
    public IReadOnlyList<CleanupDetailItem> Items { get; } = items ?? [];
    public double ProportionPercent { get; internal set; }

    [ObservableProperty] private bool _selected = selected;
    [ObservableProperty] private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandButtonText));

    public bool IsHighRisk => Risk == CleanupRiskLevel.High;
    public bool IsSafe => Risk == CleanupRiskLevel.Safe;
    public bool HasItems => Items.Count > 0;
    public IReadOnlyList<CleanupDetailItem> PreviewItems => Items.Count <= 6 ? Items : [.. Items.Take(6)];
    public bool HasMoreItems => Items.Count > 6;
    public string MoreItemsHint => Items.Count > 6 ? $"仅展开前 6 项（共 {Items.Count} 项），点击「查看全部」浏览完整明细" : string.Empty;
    public string ExpandButtonText => IsExpanded ? "收起明细" : $"展开明细 ({Items.Count})";
    public string ProportionText => ProportionPercent >= 0.5 ? $"{ProportionPercent:0.#}%" : (Bytes > 0 ? "<0.5%" : "0%");
    public string RiskLabel => Risk switch
    {
        CleanupRiskLevel.Safe => "安全清理",
        CleanupRiskLevel.Caution => "按需清理",
        _ => "高风险 · 需确认"
    };
    public string Size => FormatSize(Bytes);
    public string DetailMeta => Files > 0 ? $"{Files} 项 · {Size}" : Size;

    internal static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024 / 1024:0.##} GB",
        >= 1024L * 1024 => $"{bytes / 1024d / 1024:0.##} MB",
        >= 1024L => $"{bytes / 1024d:0.#} KB",
        _ => $"{Math.Max(0, bytes)} B"
    };
}

public sealed record CleanupResult(long FreedBytes, int DeletedFiles, int FailedFiles)
{
    public string Summary => $"已释放 {CleanupCategory.FormatSize(FreedBytes)}，清理 {DeletedFiles} 项" +
        (FailedFiles > 0 ? $"；{FailedFiles} 项被占用或不可访问，已跳过" : string.Empty);
}

public sealed record StorageUsageSnapshot(
    long TotalRootBytes,
    long ImageCacheBytes,
    long DanmakuCacheBytes,
    long SubtitleCacheBytes,
    long UpdateCacheBytes,
    long WebView2CacheBytes,
    long SpiderCacheBytes,
    long LogsBytes,
    long OtherCacheBytes,
    long DatabaseBytes,
    long VideoCacheDiskBytes = 0,
    long VideoCacheMemoryBytes = 0)
{
    public long VideoCacheBytes => VideoCacheDiskBytes + VideoCacheMemoryBytes;
}

public sealed class CleanupService(DatabaseService database)
{
    public const string VideoCache = "video-cache";
    public const string Images = "images";
    public const string Danmaku = "danmaku";
    public const string Subtitles = "subtitles";
    public const string Metadata = "metadata";
    public const string Updates = "updates";
    public const string WebView2Cache = "webview2-cache";
    public const string SpiderCache = "spider-cache";
    public const string Logs = "logs";
    public const string AppTemporary = "app-temp";
    public const string PartialDownloads = "partial-downloads";
    public const string Downloads = "downloads";
    public const string UserTemporary = "user-temp";
    public const string RecycleBin = "recycle";

    private const int MaxDetailItems = 200;

    private static readonly string[] SafeQuickCleanIds =
    [
        VideoCache, Images, Danmaku, Subtitles, Metadata, Updates, WebView2Cache, Logs, AppTemporary
    ];

    private static readonly string[] WebView2CacheRelativeDirs =
    [
        Path.Combine("EBWebView", "Default", "Cache"),
        Path.Combine("EBWebView", "Default", "Code Cache"),
        Path.Combine("EBWebView", "Default", "GPUCache"),
        Path.Combine("EBWebView", "Default", "DawnGraphiteCache"),
        Path.Combine("EBWebView", "Default", "DawnWebGPUCache"),
        Path.Combine("EBWebView", "Default", "Service Worker", "CacheStorage"),
        Path.Combine("EBWebView", "GrShaderCache"),
        Path.Combine("EBWebView", "ShaderCache"),
        Path.Combine("EBWebView", "GraphiteDawnCache")
    ];

    internal Func<(long Bytes, int Items, IReadOnlyList<(string Name, string Detail, long Bytes)> Entries)>? ReadVideoMemoryCache { get; set; }
    internal Func<(long FreedBytes, int ClearedItems)>? ClearVideoMemoryCache { get; set; }
    internal Action? ClearDanmakuMemoryCache { get; set; }

    public Task<StorageUsageSnapshot> MeasureStorageSnapshotAsync(CancellationToken token = default) =>
        MeasureStorageCoreAsync(ReadVideoMemoryCache, token);

    public static Task<StorageUsageSnapshot> MeasureStorageAsync(CancellationToken token = default) =>
        MeasureStorageCoreAsync(null, token);

    private static async Task<StorageUsageSnapshot> MeasureStorageCoreAsync(
        Func<(long Bytes, int Items, IReadOnlyList<(string Name, string Detail, long Bytes)> Entries)>? readMemoryCache,
        CancellationToken token)
    {
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var videoDisk = MeasureFileSet(EnumerateDiskVideoCacheFiles()).Bytes;
            var videoMem = readMemoryCache?.Invoke().Bytes ?? 0L;
            var images = Measure(AppPaths.Images, path => Path.GetExtension(path) == ".img").Bytes;
            var danmaku = Measure(Playback.DanmakuCache.DirectoryPath, path => Path.GetExtension(path) == ".json").Bytes;
            var subtitlesDir = Path.Combine(AppPaths.Root, "cache", "subtitles");
            var aiSubtitlesDir = Path.Combine(AppPaths.Root, "cache", "ai-subtitles");
            var subtitles = Measure(subtitlesDir, _ => true).Bytes + Measure(aiSubtitlesDir, _ => true).Bytes;
            var updates = Measure(AppPaths.UpdateCache, _ => true).Bytes;
            var webView2 = MeasureWebView2Caches().Bytes;
            var spider = Measure(Path.Combine(AppPaths.Root, "spider"), _ => true, limit: 25_000).Bytes;
            var logs = MeasureLogFiles().Bytes;
            var otherCache = MeasureAppTemporaryFiles().Bytes;
            var databaseBytes = DatabaseService.MeasureDatabaseDiskBytes();
            var totalRoot = Measure(AppPaths.Root, _ => true, limit: 50_000).Bytes;
            return new StorageUsageSnapshot(
                totalRoot, images, danmaku, subtitles, updates, webView2, spider, logs, otherCache, databaseBytes,
                videoDisk, videoMem);
        }, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CleanupCategory>> ScanAsync(CancellationToken token)
    {
        var categories = new List<CleanupCategory>();

        var (videoBytes, videoItemsCount, videoDetails) = await Task.Run(BuildVideoCacheScan, token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(
            VideoCache,
            "视频与播放缓存",
            "流媒体分块/HLS 内存预读、预览缩略图、磁力与投屏转码视频缓存，可安全清理",
            videoBytes,
            videoItemsCount,
            selected: true,
            CleanupRiskLevel.Safe,
            videoDetails));

        var image = await Task.Run(() => MeasureWithDetails(AppPaths.Images, path => Path.GetExtension(path) == ".img", "图片缓存"), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(Images, "海报与图片缓存", "可安全重建，不影响收藏、历史与片源", image.Bytes, image.Files, selected: true, CleanupRiskLevel.Safe, image.Items));

        var danmaku = await Task.Run(() => MeasureWithDetails(Playback.DanmakuCache.DirectoryPath, path => Path.GetExtension(path) == ".json", "弹幕缓存"), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(Danmaku, "弹幕缓存", "清除已缓存的弹幕与无匹配记录，播放时自动重新拉取", danmaku.Bytes, danmaku.Files, selected: true, CleanupRiskLevel.Safe, danmaku.Items));

        var subtitlesDir = Path.Combine(AppPaths.Root, "cache", "subtitles");
        var aiSubtitlesDir = Path.Combine(AppPaths.Root, "cache", "ai-subtitles");
        var subtitle = await Task.Run(() =>
        {
            var a = Files(subtitlesDir, path => Path.GetExtension(path) is ".vtt" or ".srt" or ".tmp");
            var b = Files(aiSubtitlesDir, path => Path.GetExtension(path) is ".vtt" or ".srt" or ".ogg" or ".wav" or ".mp3" or ".tmp");
            return SummarizeFileDetails(a.Concat(b), "字幕缓存");
        }, token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(Subtitles, "在线与 AI 字幕缓存", "在线字幕、AI 生成/翻译字幕及临时提取音轨，可随时重新生成", subtitle.Bytes, subtitle.Files, selected: true, CleanupRiskLevel.Safe, subtitle.Items));

        var metaInspect = await InspectMetadataAsync(token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(Metadata, "元数据与网盘转存索引缓存", "站点详情/搜索缓存与网盘历史转存映射，清理后自动压缩数据库", metaInspect.Bytes, metaInspect.TotalCount, selected: true, CleanupRiskLevel.Safe, metaInspect.Items));

        var updates = await Task.Run(() => MeasureWithDetails(AppPaths.UpdateCache, _ => true, "更新包"), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(Updates, "软件更新安装包缓存", "历史下载的更新安装包与补丁缓存，升级完成后可安全删除", updates.Bytes, updates.Files, selected: true, CleanupRiskLevel.Safe, updates.Items));

        var webView2 = await Task.Run(() => SummarizeFileDetails(EnumerateWebView2CacheDirs().SelectMany(dir => Files(dir, _ => true, limit: 25_000)), "浏览器缓存"), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(WebView2Cache, "内置浏览器 (WebView2) 缓存", "仅清理网页与着色器缓存，完整保留登录态与 Cookie", webView2.Bytes, webView2.Files, selected: true, CleanupRiskLevel.Safe, webView2.Items));

        var logs = await Task.Run(() => SummarizeFileDetails(EnumerateLogFiles(), "诊断日志"), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(Logs, "诊断与运行日志", "清理诊断日志、错误日志及更新安装日志，正在写入的日志将安全截断", logs.Bytes, logs.Files, selected: true, CleanupRiskLevel.Safe, logs.Items));

        var temporary = await Task.Run(() => SummarizeFileDetails(EnumerateAppTemporaryFiles(), "临时文件"), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(AppTemporary, "应用杂项临时文件", "未归类的 .tmp/.partial 等残留临时文件", temporary.Bytes, temporary.Files, selected: true, CleanupRiskLevel.Safe, temporary.Items));

        var spider = await Task.Run(() => MeasureWithDetails(Path.Combine(AppPaths.Root, "spider"), _ => true, "扩展引擎", limit: 25_000), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(SpiderCache, "扩展引擎与爬虫缓存", "外部 JAR/DEX 转译与脚本缓存；清除后再次访问对应站点会自动重新拉取", spider.Bytes, spider.Files, selected: false, CleanupRiskLevel.Caution, spider.Items));

        var directory = await DownloadDirectoryAsync(token).ConfigureAwait(false);
        var partial = await Task.Run(() => MeasureWithDetails(directory, path => path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase), "未完成下载", recursive: false), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(PartialDownloads, "未完成下载残片", "仅删除默认下载目录中中断遗留的 .partial 文件", partial.Bytes, partial.Files, selected: false, CleanupRiskLevel.Caution, partial.Items));

        var entries = await database.GetDownloadsAsync(token).ConfigureAwait(false);
        var downloadItems = new List<CleanupDetailItem>();
        long bytes = 0;
        var count = 0;
        foreach (var entry in entries)
        {
            try
            {
                if (!File.Exists(entry.FilePath)) continue;
                var info = new FileInfo(entry.FilePath);
                long entryBytes = info.Length;
                var entryFiles = 1;
                foreach (var assetDir in await CollectM3u8AssetDirectoriesAsync(entry.FilePath, token).ConfigureAwait(false))
                {
                    var measured = Measure(assetDir, _ => true, limit: 20_000);
                    entryBytes += measured.Bytes;
                    entryFiles += measured.Files;
                }
                bytes += entryBytes;
                count += entryFiles;
                if (downloadItems.Count < MaxDetailItems)
                {
                    var label = string.IsNullOrWhiteSpace(entry.Episode) ? entry.Title : $"{entry.Title} · {entry.Episode}";
                    downloadItems.Add(new CleanupDetailItem(label, entry.FilePath, entryBytes, "已下载媒体", info.LastWriteTime));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        categories.Add(new CleanupCategory(Downloads, "已下载媒体文件", "将永久删除下载记录对应的本地视频文件，请先确认已备份", bytes, count, selected: false, CleanupRiskLevel.High,
            downloadItems.OrderByDescending(i => i.Bytes).ToArray()));

        var temp = await Task.Run(() => MeasureWithDetails(Path.GetTempPath(), path => !IsUnder(path, AppPaths.Root) && IsExpired(path), "系统临时文件", limit: 5000), token).ConfigureAwait(false);
        categories.Add(new CleanupCategory(UserTemporary, "系统用户临时目录过期文件", "仅清理七天前的文件；被占用或无权限的文件自动跳过", temp.Bytes, temp.Files, selected: false, CleanupRiskLevel.High, temp.Items));

        if (QueryRecycleBin(out var recycleBytes, out var recycleFiles))
        {
            IReadOnlyList<CleanupDetailItem> recycleDetails = recycleFiles > 0
                ? [new CleanupDetailItem($"Windows 回收站共有 {recycleFiles} 项", "由系统回收站托管；勾选后将不可恢复清空", recycleBytes, "系统回收站")]
                : [];
            categories.Add(new CleanupCategory(RecycleBin, "Windows 回收站", "清空后无法从回收站恢复，需单独勾选确认", recycleBytes, (int)Math.Min(int.MaxValue, recycleFiles), selected: false, CleanupRiskLevel.High, recycleDetails));
        }

        var totalBytes = categories.Sum(c => Math.Max(0, c.Bytes));
        if (totalBytes > 0)
        {
            foreach (var category in categories)
                category.ProportionPercent = Math.Clamp(category.Bytes * 100.0 / totalBytes, 0, 100);
        }

        return categories;
    }

    public async Task<(string Title, string Summary, IReadOnlyList<CleanupDetailItem> Items)> InspectDetailsAsync(
        string key,
        CancellationToken token = default)
    {
        switch (key)
        {
            case VideoCache:
            {
                var (bytes, count, items) = await Task.Run(BuildVideoCacheScan, token).ConfigureAwait(false);
                var mem = ReadVideoMemoryCache?.Invoke() ?? (0L, 0, []);
                var disk = Math.Max(0, bytes - mem.Bytes);
                return ("视频缓存明细", $"共 {count} 项，合计 {CleanupCategory.FormatSize(bytes)}（磁盘 {CleanupCategory.FormatSize(disk)} · 内存 {CleanupCategory.FormatSize(mem.Bytes)}）", items);
            }
            case Images:
            {
                var res = await Task.Run(() => MeasureWithDetails(AppPaths.Images, path => Path.GetExtension(path) == ".img", "图片缓存"), token).ConfigureAwait(false);
                return ("海报与图片缓存明细", $"共 {res.Files} 个缓存文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case Danmaku:
            {
                var res = await Task.Run(() => MeasureWithDetails(Playback.DanmakuCache.DirectoryPath, path => Path.GetExtension(path) == ".json", "弹幕缓存"), token).ConfigureAwait(false);
                return ("弹幕缓存明细", $"共 {res.Files} 个弹幕文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case Subtitles:
            {
                var res = await Task.Run(() =>
                {
                    var a = Files(Path.Combine(AppPaths.Root, "cache", "subtitles"), path => Path.GetExtension(path) is ".vtt" or ".srt" or ".tmp");
                    var b = Files(Path.Combine(AppPaths.Root, "cache", "ai-subtitles"), path => Path.GetExtension(path) is ".vtt" or ".srt" or ".ogg" or ".wav" or ".mp3" or ".tmp");
                    return SummarizeFileDetails(a.Concat(b), "字幕缓存");
                }, token).ConfigureAwait(false);
                return ("在线与 AI 字幕缓存明细", $"共 {res.Files} 个字幕与音频文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case Metadata:
            {
                var meta = await InspectMetadataAsync(token).ConfigureAwait(false);
                return ("元数据与转存索引缓存明细", $"共 {meta.TotalCount} 条记录，估算占用 {CleanupCategory.FormatSize(meta.Bytes)}", meta.Items);
            }
            case Updates:
            {
                var res = await Task.Run(() => MeasureWithDetails(AppPaths.UpdateCache, _ => true, "更新包"), token).ConfigureAwait(false);
                return ("软件更新安装包明细", $"共 {res.Files} 个文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case WebView2Cache:
            {
                var res = await Task.Run(() => SummarizeFileDetails(EnumerateWebView2CacheDirs().SelectMany(dir => Files(dir, _ => true, limit: 25_000)), "WebView2 缓存"), token).ConfigureAwait(false);
                return ("内置浏览器缓存明细", $"共 {res.Files} 个缓存文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case SpiderCache:
            {
                var res = await Task.Run(() => MeasureWithDetails(Path.Combine(AppPaths.Root, "spider"), _ => true, "扩展引擎", limit: 25_000), token).ConfigureAwait(false);
                return ("扩展引擎与爬虫缓存明细", $"共 {res.Files} 个文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case Logs:
            {
                var res = await Task.Run(() => SummarizeFileDetails(EnumerateLogFiles(), "诊断日志"), token).ConfigureAwait(false);
                return ("诊断与运行日志明细", $"共 {res.Files} 个日志文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case "logs-and-updates":
            {
                var res = await Task.Run(() =>
                {
                    var files = Files(AppPaths.UpdateCache, _ => true)
                        .Concat(EnumerateLogFiles())
                        .Concat(EnumerateAppTemporaryFiles());
                    return SummarizeFileDetails(files, "日志/更新与临时");
                }, token).ConfigureAwait(false);
                return ("更新包、日志与临时文件明细", $"共 {res.Files} 个文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case AppTemporary:
            {
                var res = await Task.Run(() => SummarizeFileDetails(EnumerateAppTemporaryFiles(), "临时文件"), token).ConfigureAwait(false);
                return ("应用杂项临时文件明细", $"共 {res.Files} 个临时文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case PartialDownloads:
            {
                var dir = await DownloadDirectoryAsync(token).ConfigureAwait(false);
                var res = await Task.Run(() => MeasureWithDetails(dir, path => path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase), "未完成下载", recursive: false), token).ConfigureAwait(false);
                return ("未完成下载残片明细", $"共 {res.Files} 个残片文件，占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case Downloads:
            {
                var entries = await database.GetDownloadsAsync(token).ConfigureAwait(false);
                var list = new List<CleanupDetailItem>();
                long total = 0;
                foreach (var entry in entries)
                {
                    long size = 0;
                    DateTimeOffset? mtime = null;
                    try
                    {
                        if (File.Exists(entry.FilePath))
                        {
                            var fi = new FileInfo(entry.FilePath);
                            size = fi.Length;
                            mtime = fi.LastWriteTime;
                            foreach (var assetDir in await CollectM3u8AssetDirectoriesAsync(entry.FilePath, token).ConfigureAwait(false))
                                size += Measure(assetDir, _ => true, limit: 20_000).Bytes;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    total += size;
                    var title = string.IsNullOrWhiteSpace(entry.Episode) ? entry.Title : $"{entry.Title} · {entry.Episode}";
                    list.Add(new CleanupDetailItem(title, entry.FilePath, size, File.Exists(entry.FilePath) ? "本地视频" : "文件缺失", mtime));
                }
                return ("已下载媒体文件明细", $"共 {entries.Count} 条下载记录，磁盘文件占用 {CleanupCategory.FormatSize(total)}", list);
            }
            case UserTemporary:
            {
                var res = await Task.Run(() => MeasureWithDetails(Path.GetTempPath(), path => !IsUnder(path, AppPaths.Root) && IsExpired(path), "系统临时文件", limit: 5000), token).ConfigureAwait(false);
                return ("系统过期临时文件明细", $"共 {res.Files} 个过期文件（7 天前），占用 {CleanupCategory.FormatSize(res.Bytes)}", res.Items);
            }
            case RecycleBin:
            {
                if (!QueryRecycleBin(out var rbBytes, out var rbFiles) || rbFiles == 0)
                    return ("Windows 回收站明细", "回收站当前为空", []);
                return ("Windows 回收站明细", $"共 {rbFiles} 项，占用 {CleanupCategory.FormatSize(rbBytes)}",
                    [new CleanupDetailItem($"系统回收站（{rbFiles} 项）", "由 Windows 系统管理，清理选中项时将直接清空", rbBytes, "回收站")]);
            }
            case "history":
            {
                var history = await database.GetHistoryAsync(token).ConfigureAwait(false);
                var items = history.Take(MaxDetailItems).Select(h => new CleanupDetailItem(
                    string.IsNullOrWhiteSpace(h.Title) ? h.Id : h.Title,
                    $"{h.Kind} · {h.Subtitle} · 进度 {FormatDuration(h.PositionMs)}/{FormatDuration(h.DurationMs)}",
                    0,
                    h.WatchedEpisodeLabel is { Length: > 0 } ep ? ep : "播放记录",
                    h.UpdatedAt)).ToArray();
                return ("播放历史记录明细", $"共 {history.Count} 条记录（展示最近 {items.Length} 条）", items);
            }
            case "favorites":
            {
                var favorites = await database.GetFavoritesAsync(token).ConfigureAwait(false);
                var items = favorites.Take(MaxDetailItems).Select(f => new CleanupDetailItem(
                    string.IsNullOrWhiteSpace(f.Title) ? f.Id : f.Title,
                    string.IsNullOrWhiteSpace(f.Subtitle) ? f.Kind : $"{f.Kind} · {f.Subtitle}",
                    0,
                    "影视收藏",
                    f.AddedAt)).ToArray();
                return ("收藏列表明细", $"共 {favorites.Count} 个收藏条目", items);
            }
            case "search-history":
            {
                var json = await database.GetSettingAsync("search.history", token).ConfigureAwait(false);
                string[] terms = [];
                if (!string.IsNullOrWhiteSpace(json) && json.Length > 2)
                {
                    try { terms = JsonSerializer.Deserialize<string[]>(json) ?? []; }
                    catch (JsonException) { }
                }
                var items = terms.Select((t, idx) => new CleanupDetailItem(t, $"最近搜索 #{idx + 1}", 0, "搜索词")).ToArray();
                return ("搜索历史明细", $"共 {terms.Length} 条最近搜索词", items);
            }
            case "skip-timings":
            {
                var rows = await database.GetSettingsByPrefixAsync("timing.show.", MaxDetailItems, token).ConfigureAwait(false);
                if (rows.Count<MaxDetailItems)
                    rows.AddRange(await database.GetSettingsByPrefixAsync("playback.timing.", MaxDetailItems-rows.Count, token).ConfigureAwait(false));
                var items = rows.Select(r => new CleanupDetailItem(
                    r.Key.StartsWith("playback.",StringComparison.Ordinal) ? r.Key["playback.timing.".Length..] : r.Key["timing.".Length..],
                    FormatTimingValue(r.Value),
                    r.Value.Length,
                    "片头/片尾跳过")).ToArray();
                return ("分集片头片尾跳过记录明细", $"共 {rows.Count} 条跳过配置", items);
            }
            case "local-index":
            {
                var files = await database.GetLocalFilesAsync(token).ConfigureAwait(false);
                var items = files.Take(MaxDetailItems).Select(f => new CleanupDetailItem(
                    f.Title,
                    f.Path,
                    f.Size,
                    string.IsNullOrWhiteSpace(f.Folder) ? "手动导入" : f.Folder,
                    f.ModifiedAt)).ToArray();
                return ("本地媒体库索引明细", $"共 {files.Count} 个已索引文件（删除索引不影响原文件）", items);
            }
            case "media-servers":
            {
                var json = await database.GetSettingAsync("mediaserver.configs", token).ConfigureAwait(false);
                var list = new List<MediaServerConfig>();
                if (!string.IsNullOrWhiteSpace(json))
                {
                    try { list = JsonSerializer.Deserialize<List<MediaServerConfig>>(json, JsonUtil.Options) ?? []; }
                    catch (JsonException) { }
                }
                var items = list.Select(s => new CleanupDetailItem(
                    s.Name,
                    $"{s.Address}（{s.Kind} · 凭据已加密保护）",
                    0,
                    s.Kind.ToString())).ToArray();
                return ("自建影视库配置明细", $"共 {list.Count} 个自建服务配置（已自动隐藏敏感凭据）", items);
            }
            case "download-records":
            {
                var entries = await database.GetDownloadsAsync(token).ConfigureAwait(false);
                var items = entries.Take(MaxDetailItems).Select(e =>
                {
                    long len = 0;
                    try { if (File.Exists(e.FilePath)) len = new FileInfo(e.FilePath).Length; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return new CleanupDetailItem(
                        string.IsNullOrWhiteSpace(e.Episode) ? e.Title : $"{e.Title} · {e.Episode}",
                        e.FilePath,
                        len,
                        File.Exists(e.FilePath) ? "已下载" : "文件不存在");
                }).ToArray();
                return ("下载记录列表明细", $"共 {entries.Count} 条记录（清理仅移除记录，保留磁盘文件）", items);
            }
            default:
                return ("明细", "暂无可用明细", []);
        }
    }

    private static string FormatDuration(long ms)
    {
        if (ms <= 0) return "00:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
            : ts.ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FormatTimingValue(string json)
    {
        try
        {
            var timing = EpisodeTiming.Decode(json);
            var outro=timing.TailMs>0 ? "倒数 "+FormatDuration(timing.TailMs) : timing.FormatOutroInput();
            return $"片头 {FormatDuration(timing.IntroEndMs)} · 片尾 {outro}";
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return "时间设置不可用"; }
    }

    private async Task<(long Bytes, int TotalCount, IReadOnlyList<CleanupDetailItem> Items)> InspectMetadataAsync(CancellationToken token)
    {
        var metadataRows = await database.CountRowsAsync("metadata", token).ConfigureAwait(false);
        var cloudSaveMappings = await database.CountSettingsByPrefixAsync("cloud.saved.", token).ConfigureAwait(false);
        var totalMetaItems = metadataRows + cloudSaveMappings;
        var estimatedMetaBytes = (metadataRows * 2048L) + (cloudSaveMappings * 256L);

        var items = new List<CleanupDetailItem>();
        foreach (var row in await database.GetMetadataSummaryAsync(120, token).ConfigureAwait(false))
        {
            items.Add(new CleanupDetailItem(
                row.Key,
                row.ExpiresAt <= DateTimeOffset.UtcNow ? "已过期元数据缓存" : "有效元数据缓存",
                row.ValueBytes,
                "站点/索引缓存",
                row.ExpiresAt));
        }
        foreach (var saved in await database.GetSettingsByPrefixAsync("cloud.saved.", 80, token).ConfigureAwait(false))
        {
            items.Add(new CleanupDetailItem(
                saved.Key,
                saved.Value.Length > 80 ? saved.Value[..80] + "…" : saved.Value,
                saved.Value.Length,
                "网盘转存映射"));
        }
        return (estimatedMetaBytes, totalMetaItems, items.Take(MaxDetailItems).ToArray());
    }

    private (long Bytes, int ItemsCount, IReadOnlyList<CleanupDetailItem> Items) BuildVideoCacheScan()
    {
        var diskSummary = SummarizeFileDetails(EnumerateDiskVideoCacheFiles(), "磁盘视频缓存");
        var memory = ReadVideoMemoryCache?.Invoke() ?? (0L, 0, []);

        var combined = new List<CleanupDetailItem>(memory.Entries.Count + diskSummary.Items.Count);
        foreach (var mem in memory.Entries)
            combined.Add(new CleanupDetailItem(mem.Name, mem.Detail, mem.Bytes, "内存缓存"));
        combined.AddRange(diskSummary.Items);

        var sorted = combined
            .OrderByDescending(item => item.Bytes)
            .ThenByDescending(item => item.ModifiedAt ?? DateTimeOffset.MinValue)
            .Take(MaxDetailItems)
            .ToArray();

        return (diskSummary.Bytes + memory.Bytes, diskSummary.Files + memory.Items, sorted);
    }

    public Task<CleanupResult> CleanSafeCachesAsync(IProgress<string>? progress, CancellationToken token) =>
        CleanAsync(SafeQuickCleanIds, progress, token);

    public async Task<CleanupResult> CleanAsync(IEnumerable<string> selected, IProgress<string>? progress, CancellationToken token)
    {
        var ids = selected.ToHashSet(StringComparer.Ordinal);
        long freed = 0;
        var deleted = 0;
        var failed = 0;

        async Task DeleteFilesAsync(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var length = new FileInfo(path).Length;
                    await Task.Run(() => File.Delete(path), token).ConfigureAwait(false);
                    freed += length;
                    deleted++;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
            }
        }

        if (ids.Contains(VideoCache))
        {
            progress?.Report("正在清理视频与播放缓存…");
            await DeleteFilesAsync(EnumerateDiskVideoCacheFiles()).ConfigureAwait(false);
            PruneEmptySubdirectories(AppPaths.VideoCache);
            PruneEmptySubdirectories(Path.Combine(AppPaths.Root, "cache", "magnet"));
            PruneEmptySubdirectories(Path.Combine(AppPaths.Root, "cache", "outgoing-cast"));
            var cacheRoot = Path.Combine(AppPaths.Root, "cache");
            if (Directory.Exists(cacheRoot))
            {
                try
                {
                    foreach (var castDir in Directory.EnumerateDirectories(cacheRoot, "cast-*"))
                    {
                        PruneEmptySubdirectories(castDir);
                        try
                        {
                            if (Directory.Exists(castDir) && !Directory.EnumerateFileSystemEntries(castDir).Any())
                                Directory.Delete(castDir);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (ClearVideoMemoryCache is { } clearMem)
            {
                var (memFreed, memItems) = clearMem();
                freed += memFreed;
                deleted += memItems;
            }
        }
        if (ids.Contains(Images))
        {
            progress?.Report("正在清理图片缓存…");
            await DeleteFilesAsync(Files(AppPaths.Images, path => Path.GetExtension(path) == ".img")).ConfigureAwait(false);
        }
        if (ids.Contains(Danmaku))
        {
            progress?.Report("正在清理弹幕缓存…");
            await DeleteFilesAsync(Files(Playback.DanmakuCache.DirectoryPath, path => Path.GetExtension(path) == ".json")).ConfigureAwait(false);
            ClearDanmakuMemoryCache?.Invoke();
        }
        if (ids.Contains(Subtitles))
        {
            progress?.Report("正在清理在线与 AI 字幕缓存…");
            var folder = Path.Combine(AppPaths.Root, "cache", "subtitles");
            var aiFolder = Path.Combine(AppPaths.Root, "cache", "ai-subtitles");
            await DeleteFilesAsync(Files(folder, path => Path.GetExtension(path) is ".vtt" or ".srt" or ".tmp")).ConfigureAwait(false);
            await DeleteFilesAsync(Files(aiFolder, path => Path.GetExtension(path) is ".vtt" or ".srt" or ".ogg" or ".wav" or ".mp3" or ".tmp")).ConfigureAwait(false);
            PruneEmptySubdirectories(folder);
            PruneEmptySubdirectories(aiFolder);
        }
        if (ids.Contains(Metadata))
        {
            progress?.Report("正在清理元数据与转存索引缓存…");
            var metaRows = await database.CountRowsAsync("metadata", token).ConfigureAwait(false);
            await database.ClearTableAsync("metadata", token).ConfigureAwait(false);
            var cloudSaved = await database.DeleteSettingsByPrefixAsync("cloud.saved.", token).ConfigureAwait(false);
            deleted += metaRows + cloudSaved;
            var (beforeDb, afterDb) = await database.CompactDatabaseAsync(token).ConfigureAwait(false);
            if (beforeDb > afterDb) freed += beforeDb - afterDb;
        }
        if (ids.Contains(Updates))
        {
            progress?.Report("正在清理更新安装包缓存…");
            await DeleteFilesAsync(Files(AppPaths.UpdateCache, _ => true)).ConfigureAwait(false);
            PruneEmptySubdirectories(AppPaths.UpdateCache);
        }
        if (ids.Contains(WebView2Cache))
        {
            progress?.Report("正在清理内置浏览器缓存…");
            foreach (var dir in EnumerateWebView2CacheDirs())
            {
                await DeleteFilesAsync(Files(dir, _ => true, limit: 25_000)).ConfigureAwait(false);
                PruneEmptySubdirectories(dir);
            }
        }
        if (ids.Contains(Logs))
        {
            progress?.Report("正在清理诊断与运行日志…");
            Diagnostics.ResetWriter();
            foreach (var logPath in EnumerateLogFiles())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!File.Exists(logPath)) continue;
                    var length = new FileInfo(logPath).Length;
                    await Task.Run(() => File.Delete(logPath), token).ConfigureAwait(false);
                    freed += length;
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try
                    {
                        var length = new FileInfo(logPath).Length;
                        using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        stream.SetLength(0);
                        freed += length;
                        deleted++;
                    }
                    catch (Exception) { failed++; }
                }
            }
        }
        if (ids.Contains(AppTemporary))
        {
            progress?.Report("正在清理应用临时文件…");
            await DeleteFilesAsync(EnumerateAppTemporaryFiles()).ConfigureAwait(false);
        }
        if (ids.Contains(SpiderCache))
        {
            progress?.Report("正在清理扩展引擎与爬虫缓存…");
            var spiderRoot = Path.Combine(AppPaths.Root, "spider");
            await DeleteFilesAsync(Files(spiderRoot, _ => true, limit: 25_000)).ConfigureAwait(false);
            PruneEmptySubdirectories(spiderRoot);
        }
        var directory = await DownloadDirectoryAsync(token).ConfigureAwait(false);
        if (ids.Contains(PartialDownloads))
        {
            progress?.Report("正在清理未完成下载…");
            await DeleteFilesAsync(Files(directory, path => path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase), recursive: false)).ConfigureAwait(false);
        }
        if (ids.Contains(Downloads))
        {
            progress?.Report("正在删除已下载媒体…");
            foreach (var entry in await database.GetDownloadsAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                await DeleteDownloadAssetsAsync(entry.FilePath, DeleteFilesAsync).ConfigureAwait(false);
                await DeleteFilesAsync([entry.FilePath]).ConfigureAwait(false);
                if (!File.Exists(entry.FilePath)) await database.RemoveDownloadAsync(entry, token).ConfigureAwait(false);
            }
        }
        if (ids.Contains(UserTemporary))
        {
            progress?.Report("正在清理七天前的系统临时文件…");
            await DeleteFilesAsync(Files(Path.GetTempPath(), path => !IsUnder(path, AppPaths.Root) && IsExpired(path), limit: 5000)).ConfigureAwait(false);
        }
        if (ids.Contains(RecycleBin))
        {
            progress?.Report("正在清空回收站…");
            var hadRecycleInfo = QueryRecycleBin(out var beforeBytes, out var beforeItems);
            var result = SHEmptyRecycleBin(0, null, 1 | 2 | 4);
            if (result == 0)
            {
                if (hadRecycleInfo)
                {
                    freed += Math.Max(0, beforeBytes);
                    deleted += (int)Math.Min(int.MaxValue - deleted, Math.Max(0, beforeItems));
                }
            }
            else if (QueryRecycleBin(out _, out var remaining) && remaining > 0)
            {
                failed += (int)Math.Min(int.MaxValue, remaining);
            }
        }
        return new CleanupResult(freed, deleted, failed);
    }

    private static IEnumerable<string> EnumerateDiskVideoCacheFiles()
    {
        foreach (var path in Files(AppPaths.VideoCache, _ => true)) yield return path;
        foreach (var path in Files(Path.Combine(AppPaths.Root, "cache", "magnet"), _ => true)) yield return path;
        foreach (var path in Files(Path.Combine(AppPaths.Root, "cache", "outgoing-cast"), _ => true)) yield return path;

        var cacheRoot = Path.Combine(AppPaths.Root, "cache");
        if (!Directory.Exists(cacheRoot)) yield break;
        string[] castDirs = [];
        try { castDirs = Directory.GetDirectories(cacheRoot, "cast-*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var dir in castDirs)
        {
            foreach (var path in Files(dir, _ => true)) yield return path;
        }
    }

    private static IEnumerable<string> EnumerateWebView2CacheDirs()
    {
        var webViewRoot = Path.Combine(AppPaths.Root, "webview2");
        if (!Directory.Exists(webViewRoot)) yield break;
        foreach (var rel in WebView2CacheRelativeDirs)
        {
            var full = Path.Combine(webViewRoot, rel);
            if (Directory.Exists(full)) yield return full;
        }
    }

    private static (long Bytes, int Files) MeasureWebView2Caches()
    {
        long bytes = 0;
        var count = 0;
        foreach (var dir in EnumerateWebView2CacheDirs())
        {
            var m = Measure(dir, _ => true, limit: 25_000);
            bytes += m.Bytes;
            count += m.Files;
        }
        return (bytes, count);
    }

    private static IEnumerable<string> EnumerateLogFiles()
    {
        var names = new[] { "diagnostic.log", "diagnostic.log.1", "last-error.log", "update-install.log" };
        foreach (var name in names)
        {
            var full = Path.Combine(AppPaths.Root, name);
            if (File.Exists(full)) yield return full;
        }
    }

    private static (long Bytes, int Files) MeasureLogFiles() => MeasureFileSet(EnumerateLogFiles());

    private static IEnumerable<string> EnumerateAppTemporaryFiles()
    {
        var cacheRoot = Path.Combine(AppPaths.Root, "cache");
        var images = AppPaths.Images;
        var video = AppPaths.VideoCache;
        var subtitles = Path.Combine(cacheRoot, "subtitles");
        var aiSubtitles = Path.Combine(cacheRoot, "ai-subtitles");
        var updates = AppPaths.UpdateCache;
        var magnet = Path.Combine(cacheRoot, "magnet");
        var outgoingCast = Path.Combine(cacheRoot, "outgoing-cast");
        var castPrefix = Path.GetFullPath(cacheRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar + "cast-";
        return Files(cacheRoot, path =>
            !IsUnder(path, images) &&
            !IsUnder(path, video) &&
            !IsUnder(path, subtitles) &&
            !IsUnder(path, aiSubtitles) &&
            !IsUnder(path, updates) &&
            !IsUnder(path, magnet) &&
            !IsUnder(path, outgoingCast) &&
            !path.StartsWith(castPrefix, StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(path) is ".tmp" or ".partial");
    }

    private static (long Bytes, int Files) MeasureAppTemporaryFiles() => MeasureFileSet(EnumerateAppTemporaryFiles());

    private static (long Bytes, int Files) MeasureFileSet(IEnumerable<string> paths)
    {
        long bytes = 0;
        var count = 0;
        foreach (var path in paths)
        {
            try { bytes += new FileInfo(path).Length; count++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return (bytes, count);
    }

    private static (long Bytes, int Files, IReadOnlyList<CleanupDetailItem> Items) MeasureWithDetails(
        string root, Func<string, bool> predicate, string kindLabel, bool recursive = true, int limit = 10000) =>
        SummarizeFileDetails(Files(root, predicate, recursive, limit), kindLabel);

    private static (long Bytes, int Files, IReadOnlyList<CleanupDetailItem> Items) SummarizeFileDetails(
        IEnumerable<string> paths, string kindLabel)
    {
        long totalBytes = 0;
        var count = 0;
        var items = new List<CleanupDetailItem>();
        foreach (var path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                totalBytes += info.Length;
                count++;
                items.Add(new CleanupDetailItem(info.Name, path, info.Length, kindLabel, info.LastWriteTime));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var top = items
            .OrderByDescending(item => item.Bytes)
            .ThenByDescending(item => item.ModifiedAt ?? DateTimeOffset.MinValue)
            .Take(MaxDetailItems)
            .ToArray();
        return (totalBytes, count, top);
    }

    private static void PruneEmptySubdirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                     }).OrderByDescending(static d => d.Length))
            {
                try
                {
                    if (Directory.Exists(dir) &&
                        !new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                        !Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<HashSet<string>> CollectM3u8AssetDirectoriesAsync(string manifest, CancellationToken token = default)
    {
        var assets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!manifest.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || !File.Exists(manifest) || new FileInfo(manifest).Length > 16 * 1024 * 1024) return assets;
        var folder = Path.GetDirectoryName(manifest);
        if (folder is null) return assets;
        string[] lines;
        try { lines = await File.ReadAllLinesAsync(manifest, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return assets; }
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            string[] candidates;
            if (trimmed.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var match = System.Text.RegularExpressions.Regex.Match(trimmed, "(?:^|,|:)\\s*URI=\"([^\"]+)\"",
                    System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100));
                if (!match.Success) continue;
                candidates = [match.Groups[1].Value];
            }
            else if (trimmed.StartsWith('#')) continue;
            else candidates = [trimmed];
            foreach (var candidate in candidates)
            {
                var start = candidate.IndexOf("media-", StringComparison.OrdinalIgnoreCase);
                if (start < 0) continue;
                var relative = candidate[start..].TrimEnd('"');
                var name = relative.Split('/', '\\')[0];
                if (name.Length is < 7 or > 40 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')) continue;
                var path = Path.GetFullPath(Path.Combine(folder, name));
                if (IsUnder(path, folder) && Directory.Exists(path) && !new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint)) assets.Add(path);
            }
        }
        return assets;
    }

    private static async Task DeleteDownloadAssetsAsync(string manifest, Func<IEnumerable<string>, Task> delete)
    {
        var assets = await CollectM3u8AssetDirectoriesAsync(manifest).ConfigureAwait(false);
        foreach (var directory in assets)
        {
            await delete(Files(directory, _ => true, limit: 20_000)).ConfigureAwait(false);
            try { if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<string> DownloadDirectoryAsync(CancellationToken token)
    {
        var configured = await database.GetSettingAsync("downloads.defaultFolder", token).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(configured) ? AppPaths.DefaultDownloads : configured;
    }

    private static (long Bytes, int Files) Measure(string root, Func<string, bool> predicate, bool recursive = true, int limit = 10000) =>
        MeasureFileSet(Files(root, predicate, recursive, limit));

    private static IEnumerable<string> Files(string root, Func<string, bool> predicate, bool recursive = true, int limit = 10000)
    {
        if (!Directory.Exists(root)) yield break;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            ReturnSpecialDirectories = false
        };
        IEnumerator<string>? enumerator = null;
        try { enumerator = Directory.EnumerateFiles(root, "*", options).GetEnumerator(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        using (enumerator)
        {
            var matched = 0;
            var visited = 0;
            var maxVisited = Math.Max(limit * 10, 100_000);
            while (matched < limit && visited < maxVisited)
            {
                string path;
                try
                {
                    if (!enumerator.MoveNext()) yield break;
                    path = Path.GetFullPath(enumerator.Current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { yield break; }
                visited++;
                if (predicate(path))
                {
                    matched++;
                    yield return path;
                }
            }
        }
    }

    private static bool IsExpired(string path)
    {
        try { return DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(7); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsUnder(string path, string root)
    {
        var full = Path.GetFullPath(path);
        var parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }

    private static bool QueryRecycleBin(out long bytes, out long files)
    {
        bytes = files = 0;
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        if (SHQueryRecycleBin(null, ref info) != 0) return false;
        bytes = info.i64Size;
        files = info.i64NumItems;
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? root, ref SHQUERYRBINFO info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(nint window, string? root, uint flags);
}
