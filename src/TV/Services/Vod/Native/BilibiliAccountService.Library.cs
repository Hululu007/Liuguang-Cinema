using System.Text.Json;
using TV.Models;

namespace TV.Services.Vod.Native;

internal sealed record BilibiliIdentity(long Mid, string Name, int Revision);
public sealed record BilibiliFolder(long Id, string Name, long Count)
{
    public override string ToString() => Count > 0 ? $"{Name}（{Count}）" : Name;
}

internal sealed record BilibiliListPage(IReadOnlyList<VodItem> Items, bool HasMore, int Unavailable);
internal sealed class BilibiliSessionExpiredException() : InvalidOperationException("B 站登录已过期，请重新扫码。");

public sealed partial class BilibiliAccountService
{
    internal async Task<BilibiliIdentity?> IdentifyAsync(CancellationToken token)
    {
        var revision = AccountRevision;
        var cookie = await GetPlaybackCookieAsync(token).ConfigureAwait(false);
        if (cookie is null) return null;
        var reply = await GetAsync(Api + "/x/web-interface/nav", cookie, token).ConfigureAwait(false);
        EnsureCurrent(revision, token);
        if (Code(reply.Json) == -101) return null;
        var data = RequireData(reply.Json);
        if (Value(data, "isLogin").ValueKind != JsonValueKind.True) return null;
        var mid = BilibiliVodProvider.Long(data, "mid");
        if (mid <= 0) throw new InvalidDataException("无法确认 B 站账号。");
        return new(mid, Text(data, "uname") is { Length: > 0 } name ? name : "B 站用户", revision);
    }

    internal async Task<IReadOnlyList<BilibiliFolder>> GetFoldersAsync(BilibiliIdentity user, CancellationToken token)
    {
        var path = FormattableString.Invariant($"/x/v3/fav/folder/created/list-all?up_mid={user.Mid}");
        var data = await ReadPersonalAsync(user, path, token).ConfigureAwait(false);
        return ParseFolders(data);
    }

    internal static IReadOnlyList<BilibiliFolder> ParseFolders(JsonElement data)
    {
        var list = Value(data, "list");
        if (list.ValueKind == JsonValueKind.Null) return [];
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("无法读取收藏夹列表。");
        return list.EnumerateArray()
            .Select(item => new BilibiliFolder(BilibiliVodProvider.Long(item, "id"), Text(item, "title").Trim(),
                Math.Max(0, BilibiliVodProvider.Long(item, "media_count"))))
            .Where(folder => folder.Id > 0 && folder.Name.Length > 0)
            .DistinctBy(folder => folder.Id).ToArray();
    }

    internal async Task<BilibiliListPage> ReadLibraryAsync(BilibiliIdentity user, int section, long folder,
        int page, string keyword, int favoriteOrder, int followStatus, CancellationToken token)
    {
        var path = LibraryPath(user, section, folder, page, keyword, favoriteOrder, followStatus);
        var data = await ReadPersonalAsync(user, path, token).ConfigureAwait(false);
        return BilibiliVodProvider.ParseLibraryPage(data, section, page, followStatus);
    }

    internal static string LibraryPath(BilibiliIdentity user, int section, long folder, int page,
        string keyword, int favoriteOrder, int followStatus)
    {
        if (page is < 1 or > 100000) throw new ArgumentOutOfRangeException(nameof(page));
        if (section is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(section));
        if (section == 0 && folder <= 0) throw new InvalidOperationException("请选择收藏夹。");
        if (section == 0)
        {
            var order = favoriteOrder switch { 1 => "pubtime", 2 => "view", _ => "mtime" };
            return FormattableString.Invariant($"/x/v3/fav/resource/list?media_id={folder}&pn={page}&ps=20&platform=web&order={order}") +
                (string.IsNullOrWhiteSpace(keyword) ? "" : "&keyword=" + Uri.EscapeDataString(keyword.Trim()));
        }
        var path = FormattableString.Invariant($"/x/space/bangumi/follow/list?vmid={user.Mid}&type={section}&pn={page}&ps=30");
        return followStatus is >= 1 and <= 3 ? path + FormattableString.Invariant($"&follow_status={followStatus}") : path;
    }

    // These are exclusively same-origin, fixed HTTPS endpoints. Never take a URL or a cookie
    // from a repository, a widget, a saved item, or the response itself.
    private async Task<JsonElement> ReadPersonalAsync(BilibiliIdentity user, string path, CancellationToken token)
    {
        var cookie = await GetPlaybackCookieAsync(token).ConfigureAwait(false);
        EnsureCurrent(user.Revision, token);
        if (cookie is null) throw new BilibiliSessionExpiredException();
        var reply = await GetAsync(Api + path, cookie, token).ConfigureAwait(false);
        EnsureCurrent(user.Revision, token);
        return Code(reply.Json) switch
        {
            -101 => throw new BilibiliSessionExpiredException(),
            -352 or -412 => throw new InvalidOperationException("B 站暂时限制了访问，请稍后再试。"),
            53013 or -403 => throw new InvalidOperationException("当前账号无权读取这个列表。"),
            _ => RequireData(reply.Json)
        };
    }

    private void EnsureCurrent(int revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (revision != AccountRevision) throw new BilibiliSessionExpiredException();
    }
}
