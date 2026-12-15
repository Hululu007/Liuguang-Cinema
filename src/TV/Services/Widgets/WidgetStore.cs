using System.Text;
using System.Text.Json;
using TV.Services.Persistence;

namespace TV.Services.Widgets;

internal static class WidgetStore
{
    private const string BaseUrl = "https://raw.githubusercontent.com/binchen6/Liuguang-Cinema/main/src/TV/Assets/Widgets/";
    private static readonly Dictionary<string,Queue<string>> Runs = new(StringComparer.Ordinal);
    internal static string[] Recent(WidgetPackage p)
    {
        lock (Runs) return Runs.TryGetValue(p.Digest, out var log) ? log.Reverse().ToArray() : [];
    }
    private static void Record(WidgetPackage p, WidgetModule module, string result)
    {
        lock (Runs)
        {
            if (!Runs.TryGetValue(p.Digest, out var log)) Runs[p.Digest] = log = new();
            while (log.Count >= 24) log.Dequeue();
            log.Enqueue($"{DateTime.Now:HH:mm:ss}  {module.Title}  ·  {result}");
        }
    }
    private static readonly string Root = Path.Combine(AppPaths.Root, "widgets");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Session-only values are scoped to one installation. Never persist input or share it across updates.
    private sealed class Session : IDisposable
    {
        public readonly SemaphoreSlim Serial = new(1, 1);
        public string State = "[]";
        public int Users;
        public void Dispose() => Serial.Dispose();

    }
    private static readonly Dictionary<string, Session> Sessions = new(StringComparer.Ordinal);
    private static void Discard(string id)
    {
        if (Sessions.Remove(id, out var session) && session.Users == 0) session.Dispose();
    }
    private static string Local(string id) => Path.Combine(Root, WidgetFormat.Hash(id) + ".json");

    internal static readonly WidgetListing[] Featured =
    [
        new("liuguang.calendar", "番剧日历", "每日放送、口碑与新番检索", BaseUrl + "calendar.js", "", "calendar"),
        new("liuguang.series", "环球剧集", "各地节目表与剧名搜索", BaseUrl + "series.js", "", "series"),
        new("liuguang.film", "光影年表", "从默片到数字电影", BaseUrl + "film.js", "", "film"),
        new("liuguang.double", "双片联映", "一个主题，两部电影", BaseUrl + "double.js", "", "double"),
        new("liuguang.sound", "声音放映室", "按环境声、节拍与配乐选片", BaseUrl + "sound.js", "", "sound"),
        new("liuguang.city", "银幕漫游", "在电影里逛一座城", BaseUrl + "city.js", "", "city")
    ];

    internal static async Task<WidgetPackage> PreviewAsync(string source, string origin, CancellationToken token,
        string expectedId = "", string sha256 = "")
    {
        source = source.TrimStart('\uFEFF');
        if (origin.Length > 0 && (!WidgetNetwork.IsAllowed(origin, true) || origin.IndexOfAny(['?', '#']) >= 0))
            throw new InvalidDataException("在线组件需要无查询参数的 HTTPS 地址。");
        var digest = WidgetFormat.Hash(source);
        if (sha256.Length > 0 && !sha256.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("脚本与清单中的 SHA-256 不符。");
        if (source.TrimStart().StartsWith("FWENC1", StringComparison.Ordinal))
            throw new InvalidDataException("此组件使用 Forward 专用加密格式。请导入作者提供的明文 JavaScript 版本。");
        var result = await WidgetWorker.EvaluateAsync(source, null, "{}", token).ConfigureAwait(false);
        var info = WidgetFormat.Metadata(result, origin.Length > 0 ? origin : digest);
        if (expectedId.Length > 0 && info.Id != expectedId)
            throw new InvalidDataException("组件标识与原记录不一致，已停止安装。");
        if (Featured.Any(f => info.Id == f.Id && f.Url != origin))
            throw new InvalidDataException("此标识由流光内置组件保留。");
        return new(info, source, origin, digest);
    }

    internal static async Task<WidgetPackage> FromListingAsync(WidgetListing listing, CancellationToken token)
    {
        if (Featured.Any(f => f.Id == listing.Id && f.Url != listing.Url))
            throw new InvalidDataException("清单使用了内置组件标识，但来源不同。");
        string source;
        if (listing.Resource.Length > 0)
        {
            await using var stream = typeof(WidgetStore).Assembly.GetManifestResourceStream("TV.Widgets." + listing.Resource + ".js")
                ?? throw new InvalidDataException("内置脚本缺失，请重新安装客户端。");
            using var reader = new StreamReader(stream);
            source = await reader.ReadToEndAsync(token).ConfigureAwait(false);
        }
        else source = await WidgetNetwork.DownloadAsync(listing.Url, token).ConfigureAwait(false);
        return await PreviewAsync(source, listing.Url, token, listing.Id, listing.Digest).ConfigureAwait(false);
    }

    internal static async Task<WidgetPackage?> CheckUpdateAsync(WidgetPackage current, CancellationToken token)
    {
        if (!current.Online) throw new InvalidDataException("本地组件需重新导入文件。");
        var source = await WidgetNetwork.DownloadAsync(current.Origin, token).ConfigureAwait(false);
        if (WidgetFormat.Hash(source) == current.Digest ||
            source.ReplaceLineEndings("\n") == current.Source.ReplaceLineEndings("\n")) return null;
        var next = await PreviewAsync(source, current.Origin, token, current.Info.Id).ConfigureAwait(false);
        EnsureNewer(current, next);
        return next;
    }

    internal static void EnsureNewer(WidgetPackage current, WidgetPackage next)
    {
        static Version? Parse(string v)
        {
            v = v.TrimStart('v', 'V');
            if (!Version.TryParse(v.Contains('.') ? v : v + ".0", out var parsed)) return null;
            return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        }
        if (current.Info.Id != next.Info.Id || current.Origin != next.Origin ||
            Parse(next.Info.Version) is not { } updated || Parse(current.Info.Version) is not { } installed || updated <= installed)
            throw new InvalidDataException("只接受来自原地址、标识一致且版本更高的更新。已保留当前版本。");
    }

    internal static async Task<WidgetPackage[]> ReadAsync(CancellationToken token)
    {
        // A refresh can coincide with an atomic update or removal. Do not hold
        // a file open while the writer tries to replace it on Windows.
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(Root)) return [];
            var packages = new List<WidgetPackage>();
            foreach (var file in Directory.EnumerateFiles(Root, "*.json").Take(100))
            {
                token.ThrowIfCancellationRequested();
                try { packages.Add(await ReadFileAsync(file, token).ConfigureAwait(false)); }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                { Diagnostics.Log("组件记录损坏，未加载 " + e.GetType().Name); }
            }
            return [.. packages.OrderBy(p => p.Info.Title)];
        }
        finally { Gate.Release(); }
    }

    private static async Task<WidgetPackage> ReadFileAsync(string file, CancellationToken token)
    {
        if (new FileInfo(file).Length > 8 * 1024 * 1024) throw new InvalidDataException();
        await using var input = File.OpenRead(file);
        var p = await JsonSerializer.DeserializeAsync<WidgetPackage>(input, cancellationToken: token).ConfigureAwait(false);
        if (p?.Info?.Id is null || p.Source is null || p.Origin is null || p.Info.Title is null || p.Info.Description is null ||
            p.Info.Version is null || p.Info.Author is null || p.Info.Modules is not { Length: > 0 and <= 64 } ||
            p.Info.Modules.Any(m => m?.Id == null || m.Title == null || m.Function == null || m.Fields is not { Length: <= 33 } ||
                m.Fields.Any(f => f?.Name == null || f.Type == null || f.Label == null || f.Initial == null ||
                    f.Parent == null || f.Conditions is not { Length: <= 50 } || f.Options is not { Length: <= 100 } ||
                    f.Suggestions is not { Length: <= 100 } ||
                    f.Options.Concat(f.Suggestions).Any(o => o?.Value == null || o.Name == null)) ||
                m.Fields.DistinctBy(f => f.Name).Count() != m.Fields.Length) ||
            (p.Origin.Length > 0 && (!WidgetNetwork.IsAllowed(p.Origin, true) || p.Origin.IndexOfAny(['?', '#']) >= 0)) ||
            Encoding.UTF8.GetByteCount(p.Source) > WidgetWorker.MaxSource ||
            !StringComparer.OrdinalIgnoreCase.Equals(file, Local(p.Info.Id)) || p.Digest != WidgetFormat.Hash(p.Source))
            throw new InvalidDataException("组件文件校验失败。");
        return p;
    }

    internal static async Task SaveAsync(WidgetPackage next, WidgetPackage? previous, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Root);
            var path = Local(next.Info.Id);
            if (previous == null)
            {
                if (File.Exists(path)) throw new InvalidDataException("此组件已安装，请从已安装列表检查更新。");
                if (Directory.EnumerateFiles(Root, "*.json").Take(100).Count() == 100)
                    throw new InvalidDataException("已达到 100 个组件的上限。");
            }
            else
            {
                EnsureNewer(previous, next);
                if ((await ReadFileAsync(path, token).ConfigureAwait(false)).Digest != previous.Digest)
                    throw new InvalidDataException("组件已经变更，请重新检查。");
            }
            if (next.Digest != WidgetFormat.Hash(next.Source)) throw new InvalidDataException("组件校验失败。");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await JsonSerializer.SerializeAsync(output, next, cancellationToken: token).ConfigureAwait(false);
                    if (output.Length > 8 * 1024 * 1024)
                        throw new InvalidDataException("展开参数后组件体积超限，请精简脚本和候选项。");
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, previous is not null);
                Discard(next.Info.Id);
                if (previous != null)
                {
                    try { WidgetProxy.Clear(previous); }
                    catch (Exception ex) { Diagnostics.Log("旧组件网络配置清理失败 " + ex.GetType().Name); }
                }
            }
            finally { File.Delete(temp); }
        }
        finally { Gate.Release(); }
    }

    internal static async Task RemoveAsync(WidgetPackage current, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var file = Local(current.Info.Id);
            if ((await ReadFileAsync(file, token).ConfigureAwait(false)).Digest != current.Digest)
                throw new InvalidDataException("组件已经变更，请刷新。");
            token.ThrowIfCancellationRequested();
            WidgetProxy.Clear(current);
            File.Delete(file);
            lock (Runs) Runs.Remove(current.Digest);
            Discard(current.Info.Id);
        }
        finally { Gate.Release(); }
    }

    internal static async Task<WidgetMedia[]> RunAsync(WidgetPackage package, WidgetModule module,
        IReadOnlyDictionary<string, string> values, int page, CancellationToken token, WidgetCategory? category = null)
    {
        var id = package.Info.Id;
        var args = module.Arguments(values, page, category);
        Session session;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var fresh = await ReadFileAsync(Local(id), token).ConfigureAwait(false);
            if (fresh.Digest != package.Digest || WidgetFormat.Hash(package.Source) != fresh.Digest || fresh.Origin != package.Origin ||
                !fresh.Info.Modules.Any(x => x.Id == module.Id && x.Function == module.Function))
                throw new InvalidDataException("组件版本已变化，请刷新。");
            if (!Sessions.TryGetValue(id, out session!)) Sessions[id] = session = new();
            session.Users++;
        }
        finally { Gate.Release(); }
        bool acquired = false;
        try
        {
            await session.Serial.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            await CheckSessionAsync().ConfigureAwait(false);
            string? pending = null;
            var data = await WidgetWorker.EvaluateAsync(package.Source, module.Function, args, token, session.State,
                state => pending = state, module.TimeoutSeconds, WidgetProxy.Read(package)).ConfigureAwait(false);
            var rows = WidgetFormat.Media(data, module.IsCategory);
            await CheckSessionAsync().ConfigureAwait(false);
            if (pending is not null) session.State = pending;
            Record(package,module,$"{rows.Length} 条");
            return rows;
        }
        catch (Exception ex)
        {
            Record(package,module,token.IsCancellationRequested ? "已取消" :
                ex is InvalidDataException ? ex.Message : ex is TimeoutException ? "响应超时" : "运行失败");
            throw;
        }
        finally
        {
            if (acquired) session.Serial.Release();
            await Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (--session.Users == 0 && Sessions.GetValueOrDefault(id) != session) session.Dispose();
            }
            finally { Gate.Release(); }
        }

        async Task CheckSessionAsync()
        {
            await Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Sessions.GetValueOrDefault(id) != session) throw new InvalidDataException("组件版本已变化，请刷新。");
            }
            finally { Gate.Release(); }
        }
    }
}
