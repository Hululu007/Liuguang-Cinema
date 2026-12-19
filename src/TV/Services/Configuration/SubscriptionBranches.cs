using TV.Models;
using TV.Services.Http;

namespace TV.Services.Configuration;

public sealed partial class SourceConfigService
{
    private sealed record SubscriptionEntry(Uri Uri, string Name, Uri? Parent)
    {
        internal List<Uri> Mirrors { get; } = [];
    }
    private sealed record SubscriptionList(SubscriptionEntry Source, List<SubscriptionEntry> Children);

    private static IEnumerable<SubscriptionEntry> ExpandSubscriptions(List<SubscriptionList> branches)
    {
        static bool Mirror(string name) => name.Contains("备用",StringComparison.Ordinal) ||
            name.Contains("备份",StringComparison.Ordinal) || name.Contains("镜像",StringComparison.Ordinal) ||
            name.Contains("備用",StringComparison.Ordinal) || name.Contains("後備",StringComparison.Ordinal) ||
            name.Contains("backup",StringComparison.OrdinalIgnoreCase) || name.Contains("mirror",StringComparison.OrdinalIgnoreCase);

        // Match unambiguous rows only within sibling lists explicitly labelled
        // as mirrors. Similar names in unrelated collections do not imply identity.
        var unique = branches.Select(branch => branch.Children.Where(child => child.Name.Length is > 0 and <= 256)
                .GroupBy(child => child.Name,StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key,group => group.Single(),StringComparer.OrdinalIgnoreCase)).ToList();
        var merged = new HashSet<Uri>();
        for (int i = 0; i < branches.Count; i++)
        {
            var mirror = branches[i];
            if (mirror.Source.Parent == null || !Mirror(mirror.Source.Name)) continue;
            var matches = Enumerable.Range(0,branches.Count).Where(index =>
            {
                var candidate = branches[index];
                if (candidate.Source.Parent != mirror.Source.Parent || Mirror(candidate.Source.Name)) return false;
                var common = unique[index].Keys.Count(unique[i].ContainsKey);
                return common >= 2 && common * 3 >= Math.Max(mirror.Children.Count,candidate.Children.Count) * 2;
            }).Take(2).ToList();
            if (matches.Count != 1) continue;
            var j = matches[0];
            foreach (var (label,alt) in unique[i])
            {
                if (!unique[j].TryGetValue(label,out var main) || main.Mirrors.Count >= 3 ||
                    main.Mirrors.Contains(alt.Uri) || branches[j].Children.Any(c => c.Uri == alt.Uri)) continue;
                main.Mirrors.Add(alt.Uri);
                merged.Add(alt.Uri);
            }
        }
        return branches.SelectMany(branch => branch.Children).Where(entry => !merged.Contains(entry.Uri));
    }

    /// <summary>Read each level in bounded batches. Retain subscription identity and resolve
    /// relative resources against the actual response, including when a mirror was used.</summary>
    private async Task<List<ImportedRepository>> FetchRepositoriesAsync(Uri root, CancellationToken token)
    {
        const int limit = 120;
        var results = new List<ImportedRepository>();
        var visited = new HashSet<Uri> { root };
        var completed = new HashSet<Uri>();
        var pending = new List<SubscriptionEntry> { new(root,root.Host,null) };
        var errors = new List<string>();
        long total = 0;
        using var publicRoute = _http.HasCustomHandler ? null : new SourceHttpClient(null,null,false,publicOnly:true);
        while (pending.Count > 0)
        {
            var branches = new List<SubscriptionList>();
            foreach (var batch in pending.Chunk(6))
            {
                token.ThrowIfCancellationRequested();
                var replies = await Task.WhenAll(batch.Select(ReadEntryAsync)).ConfigureAwait(false);
                foreach (var (entry,document,error,baseUri,backup) in replies)
                {
                    token.ThrowIfCancellationRequested();
                    if (document == null || baseUri == null)
                    {
                        if (error != null) errors.Add(error);
                        continue;
                    }
                    if (!completed.Add(baseUri)) continue;
                    total += System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document, JsonUtil.Options).LongLength;
                    if (total > 64L * 1024 * 1024) throw new InvalidDataException("仓库内容过多，请分批导入。");
                    var children = new List<SubscriptionEntry>();
                    void AddChild(string? address,string? name)
                    {
                        if (children.Count >= limit || TryHttpUri(baseUri,address) is not { } child ||
                            !child.IsFile && !SourceHttpClient.IsPublicHttpAddress(child) ||
                            children.Any(candidate => candidate.Uri == child)) return;
                        children.Add(new(child,name?.Trim() ?? string.Empty,entry.Uri));
                    }
                    foreach (var house in document.StoreHouse) AddChild(house.SourceUrl,house.SourceName);
                    foreach (var depot in document.Urls) AddChild(depot.Url,depot.Name);
                    if (children.Count != 0) branches.Add(new(entry,children));
                    if (document.EntryCount == 0) continue;
                    var displayName = string.IsNullOrWhiteSpace(entry.Name) ? baseUri.Host : entry.Name;
                    var groupUrl = entry.Parent == null ? null : root.AbsoluteUri;
                    HydrateDocument(document,entry.Uri.AbsoluteUri,groupUrl);
                    results.Add(new ImportedRepository(entry.Uri.AbsoluteUri,displayName,document,groupUrl,backup?.AbsoluteUri)
                    {
                        AdapterIdentity = Packs.RepoPackService.ComputeRepositoryFingerprint(document),
                        ResolvedUrl = baseUri == entry.Uri ? null : baseUri.AbsoluteUri
                    });
                }
            }
            pending.Clear();
            foreach (var child in ExpandSubscriptions(branches))
            {
                if (visited.Contains(child.Uri)) continue;
                if (visited.Count >= limit) { errors.Add("仓库清单超过读取上限"); break; }
                visited.Add(child.Uri);
                child.Mirrors.RemoveAll(mirror => visited.Count >= limit || !visited.Add(mirror));
                pending.Add(child);
            }
        }
        if (results.Count == 0)
            throw new InvalidDataException(errors.FirstOrDefault() ?? "配置中没有可用的点播或直播源。");
        if (errors.Count > 0) Diagnostics.Log($"多仓部分条目读取失败，共 {errors.Count} 条");
        return results;

        async Task<(SubscriptionEntry, ConfigDocument?, string?, Uri?, Uri?)> ReadEntryAsync(SubscriptionEntry entry)
        {
            string? failure = null;
            foreach (var target in entry.Mirrors.Prepend(entry.Uri))
            {
                token.ThrowIfCancellationRequested();
                var (document,error,final) = await ReadRepositoryEntryAsync(target,
                    entry.Name.Length == 0 ? entry.Uri.Host : entry.Name, token,
                    entry.Parent == null || target.IsFile ? null : publicRoute).ConfigureAwait(false);
                if (document != null && final != null)
                    return (entry,document,null,final,target != entry.Uri ? target : entry.Mirrors.FirstOrDefault());
                failure ??= error;
            }
            return (entry,null,failure,null,null);
        }
    }
}
