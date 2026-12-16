using System.Text.Json;
using System.Text.Json.Serialization;

namespace TV.Models;

public sealed record ImportedRepository(string Url, string Name, ConfigDocument Document, string? GroupUrl = null, string? BackupUrl = null)
{
    public string AdapterIdentity { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResolvedUrl { get; init; }
    public string Summary => $"{Document.Sites.Count} 个点播站点 · {Document.Lives.Count} 个直播源";
    [JsonIgnore]
    public string Origin => Uri.TryCreate(Url, UriKind.Absolute, out var address) && address.Scheme is "https" or "http"
        ? address.IdnHost : "本地仓库";
    [JsonIgnore]
    public string Description => $"{Origin}   ·   {Document.Sites.Count} 点播   ·   {Document.Lives.Count} 直播"
        + (string.IsNullOrWhiteSpace(BackupUrl) ? "" : "   ·   已设备用地址");
}

/// <summary>
/// A selectable source repository (either the built-in default repo or an imported single/sub repository).
/// </summary>
public sealed record SourceRepository(
    string Id,
    string Name,
    string Url,
    bool IsBuiltIn,
    ConfigDocument Document,
    string? GroupUrl = null)
{
    public string Summary => $"{Document.Sites.Count} 个点播站点 · {Document.Lives.Count} 个直播源";
    public string MenuLabel => $"{Name}（{Document.Sites.Count} 站）";
    public override string ToString() => Name;
}

public sealed class ConfigDocument
{
    [JsonPropertyName("urls")] public List<ConfigDepot> Urls { get; set; } = [];
    [JsonPropertyName("storeHouse")] public List<StoreHouseEntry> StoreHouse { get; set; } = [];
    [JsonPropertyName("sites")] public List<SourceSite> Sites { get; set; } = [];
    [JsonPropertyName("lives"), JsonConverter(typeof(LiveSourceListConverter))] public List<LiveSource> Lives { get; set; } = [];
    [JsonPropertyName("parses")] public List<ParseSource> Parses { get; set; } = [];
    [JsonPropertyName("flags")] public List<string> Flags { get; set; } = [];
    [JsonPropertyName("ads")] public List<string> Ads { get; set; } = [];
    [JsonPropertyName("rules"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Rules { get; set; }
    [JsonPropertyName("msg")] public string? Message { get; set; }
    [JsonPropertyName("spider")] public string? Spider { get; set; }
}

public sealed class ConfigDepot
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
}

public sealed class StoreHouseEntry
{
    [JsonPropertyName("sourceName")] public string SourceName { get; set; } = string.Empty;
    [JsonPropertyName("sourceUrl")] public string SourceUrl { get; set; } = string.Empty;
}

public sealed class SourceSite
{
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("type")] public int Type { get; set; }
    [JsonPropertyName("api")] public string Api { get; set; } = string.Empty;
    [JsonPropertyName("desktopApi"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DesktopApi { get; set; }
    [JsonPropertyName("ext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Ext { get; set; }
    [JsonPropertyName("jar")] public string Jar { get; set; } = string.Empty;
    [JsonPropertyName("playUrl")] public string PlayUrl { get; set; } = string.Empty;
    [JsonPropertyName("click")] public string Click { get; set; } = string.Empty;
    [JsonPropertyName("searchable"), JsonConverter(typeof(FlexibleIntConverter))] public int Searchable { get; set; } = 1;
    [JsonPropertyName("changeable"), JsonConverter(typeof(FlexibleIntConverter))] public int Changeable { get; set; } = 1;
    [JsonPropertyName("quickSearch"), JsonConverter(typeof(FlexibleIntConverter))] public int QuickSearch { get; set; } = 1;
    [JsonPropertyName("filterable"), JsonConverter(typeof(FlexibleIntConverter))] public int Filterable { get; set; } = 1;
    [JsonPropertyName("timeout")] public int Timeout { get; set; } = 30;
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];
    [JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Header { get; set; }

    /// <summary>
    /// Repository-level spider JAR fallback populated when loading a repository, used when site.Jar is empty.
    /// </summary>
    [JsonIgnore] public string RepositorySpider { get; set; } = string.Empty;
    [JsonIgnore] internal string RepositoryUrl { get; set; } = string.Empty;
    [JsonIgnore] internal string LocalLinkIdentity { get; set; } = string.Empty;
    [JsonIgnore] internal string? RepositoryGroupUrl { get; set; }
    [JsonIgnore] internal string RepositoryFingerprint { get; set; } = string.Empty;
    [JsonIgnore] internal IReadOnlyList<string> RepositorySignature { get; set; } = [];

    [JsonIgnore] public string EffectiveJar => !string.IsNullOrWhiteSpace(Jar) ? Jar.Trim() : RepositorySpider.Trim();

    [JsonIgnore] public bool IsSupported => Type is 0 or 1 or 4 || Tool != SourceTool.None
        || Services.Vod.Native.HttpSpiderProvider.Supports(this)
        || Services.Vod.Native.XbpqVodProvider.Supports(this)
        || Services.Vod.Native.HtmlVodProvider.Supports(this)
        || Services.Vod.Native.WoggNativeProvider.Supports(this)
        || Services.Vod.Native.PublicIndexProvider.Supports(this)
        || Services.Vod.Native.RenderedFeedProvider.Supports(this)
        || Services.Vod.Native.ShortDramaCatalogProvider.Supports(this)
        || Services.Vod.Native.HuaziCatalogProvider.Supports(this)
        || Services.Vod.Native.PublishedMacCmsProvider.Supports(this)
        || Services.Vod.Native.ModuAnimeProvider.Supports(this)
        || Services.Vod.Native.GiriVodProvider.Supports(this)
        || Services.Vod.Native.DjMusicProvider.Supports(this)
        || Services.Vod.Native.BilibiliVodProvider.Supports(this)
        || Services.Vod.Native.DiyVodProvider.Supports(this)
        || Services.Vod.Native.KanqiuVodProvider.Supports(this)
        || Services.Vod.Native.NativeVodProviderRouter.IsLiveRoom(this)
        || Services.Vod.Native.AcFunVodProvider.Supports(this)
        || Services.Vod.Native.LocalCmsCatalogProvider.Supports(this)
        || Services.Vod.Native.GuaziVodProvider.Supports(this)
        || Services.Vod.Native.ReboVodProvider.Supports(this)
        || Services.Vod.Native.DoubanVodProvider.Supports(this)
        || Services.Vod.Native.ChangZhangVodProvider.Supports(this)
        || Services.Vod.Native.LibvioVodProvider.Supports(this)
        || Services.Vod.Native.SeedhubVodProvider.Supports(this)
        || Services.Vod.Native.ShortDramaVodProvider.Supports(this)
        || Services.Vod.Native.UniversalProtocolVodProvider.Supports(this)
        || Services.Vod.Native.AndroidAppVodProvider.Supports(this)
        || Services.Vod.Native.AmnsVodProvider.Supports(this)
        || Services.Vod.Native.JianpianVodProvider.Supports(this)
        || Services.Vod.Native.TuXiaoBeiVodProvider.Supports(this)
        || Services.Vod.Native.App99VodProvider.Supports(this)
        || Services.Vod.Native.UniversalAutoHtmlVodProvider.Supports(this)
        || Services.Vod.Native.NativeVodProviderRouter.IsSearchOnly(this)
        || Services.Vod.Native.MyDriveVodProvider.Supports(this)
        || Services.Vod.Native.PushVodProvider.Supports(this)
        || Services.Spider.JsSpiderClient.Supports(this)
        || Services.Spider.PySpiderClient.Supports(this)
        || Type == 3 && Services.Spider.SpiderCatalog.IsAvailable(Api, Ext, EffectiveJar);

    [JsonIgnore] internal SourceTool Tool => ClassifyTool(this);

    internal static SourceTool ClassifyTool(SourceSite site)
    {
        if (site.Type != 3) return SourceTool.None;
        var api = site.Api.Trim().ToUpperInvariant();
        if (api.Length == 0) return SourceTool.None;

        // 1. Push / Cast receiver sites across all repos (csp_Push, csp_PushGuard, csp_PushAmns, csp_PushCAT, etc.)
        if (api is "CSP_PUSH" or "CSP_PUSHGUARD" or "CSP_PUSHAGENT" or "CSP_PUSHAMNS" or "CSP_PUSHCAT" ||
            api.StartsWith("CSP_PUSH", StringComparison.Ordinal))
            return SourceTool.Push;

        // 2. Settings / Config center sites across all repos (csp_Config, csp_FishConfig, csp_ConfigCAT, csp_AAConfigAmns, csp_PanConfigGuard, etc.)
        if (api is "CSP_CONFIG" or "CSP_FISHCONFIG" or "CSP_CONFIGCAT" or "CSP_AACONFIGAMNS" or "CSP_PANCONFIGGUARD" or "CSP_CONFIGCENTER" ||
            (api.StartsWith("CSP_", StringComparison.Ordinal) &&
             (api.Contains("CONFIG", StringComparison.Ordinal) || api.Contains("SETTING", StringComparison.Ordinal))))
            return SourceTool.Settings;

        // 3. Personal Cloud Drive sites across all repos (csp_MyDrive*, csp_MyCloud*, csp_MyPan*, csp_MyAll*, csp_PanAli/123/UC/Quark/Baidu/Tianyi/Xunlei/Guangya, etc.)
        if (api is "CSP_MYDRIVE" or "CSP_MYDRIVEGUARD" or "CSP_MYCLOUDCAT" or "CSP_MYCLOUD" or
            "CSP_PANALI" or "CSP_PANQUARK" or "CSP_PANUC" or "CSP_PANBAIDU" or "CSP_PAN123" or
            "CSP_PANTIANYI" or "CSP_PANXUNLEI" or "CSP_PANGUANGYA" or "CSP_KKPAN" or "CSP_ALIPAN" ||
            api.StartsWith("CSP_MYDRIVE", StringComparison.Ordinal) ||
            api.StartsWith("CSP_MYCLOUD", StringComparison.Ordinal) ||
            api.StartsWith("CSP_MYPAN", StringComparison.Ordinal) ||
            api.StartsWith("CSP_MYALL", StringComparison.Ordinal) ||
            api.StartsWith("CSP_YUNDRIVE", StringComparison.Ordinal) ||
            api.StartsWith("CSP_CLOUDDRIVE", StringComparison.Ordinal))
            return SourceTool.CloudDrive;

        // 4. Local files / AList / WebDAV / Emby / self-hosted media library sites
        if (api is "CSP_LOCAL" or "CSP_LOCALFILE" or "CSP_ALIST" or "CSP_ALISTGUARD" or
            "CSP_WEBDAV" or "CSP_WEBDAVGUARD" or "CSP_FISHDRIVE" ||
            api.StartsWith("CSP_LOCAL", StringComparison.Ordinal) ||
            api.StartsWith("CSP_ALIST", StringComparison.Ordinal) ||
            api.StartsWith("CSP_WEBDAV", StringComparison.Ordinal) ||
            api.StartsWith("CSP_EMBY", StringComparison.Ordinal))
            return SourceTool.Files;

        // 5. Cloud market / app store / wallpaper utility sites
        if (api is "CSP_MARKET" or "CSP_MARKETCAT" or "CSP_PANMARKET" or "CSP_WALLPAPER" or "CSP_WPBZMAMNS" ||
            api.StartsWith("CSP_MARKET", StringComparison.Ordinal) ||
            api.StartsWith("CSP_PANMARKET", StringComparison.Ordinal) ||
            api.StartsWith("CSP_STORE", StringComparison.Ordinal) ||
            api.StartsWith("CSP_WALLPAPER", StringComparison.Ordinal))
            return SourceTool.Market;

        return SourceTool.None;
    }

    // A declared JAR is not proof that the current desktop routing policy can open it.
    // The picker takes a fresh, non-persisted snapshot after each repository load.
    [JsonIgnore] internal CatalogAccess PickerAccess { get; set; }
    [JsonIgnore] internal bool PickerAvailable => PickerAccess == CatalogAccess.Unknown ? IsSupported : PickerAccess == CatalogAccess.Ready;
    [JsonIgnore] public string DisplayName => Tool switch
    {
        SourceTool.Settings => string.IsNullOrWhiteSpace(Name) ? "设置中心" : Name,
        SourceTool.CloudDrive => string.IsNullOrWhiteSpace(Name) ? "我的网盘" : Name,
        SourceTool.Files => string.IsNullOrWhiteSpace(Name) ? "文件浏览" : Name,
        SourceTool.Market => string.IsNullOrWhiteSpace(Name) ? "网盘市场" : Name,
        SourceTool.Push => string.IsNullOrWhiteSpace(Name) ? "推送接收" : Name,
        _ when PickerAccess == CatalogAccess.Pending => $"{Name}（待适配）",
        _ when PickerAccess == CatalogAccess.Information => $"{Name}（说明）",
        _ => PickerAvailable ? Name : $"{Name}（受限）"
    };

    public IReadOnlyDictionary<string, string> GetHeaders() => HeaderValueParser.Parse(Header);
}

internal enum CatalogAccess { Unknown, Ready, Pending, Information, Restricted }

internal enum SourceTool { None, Settings, CloudDrive, Files, Market, Push }

public sealed class LiveSource
{
    [JsonPropertyName("channels"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Channels { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("type")] public int Type { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("ua")] public string UserAgent { get; set; } = string.Empty;
    [JsonPropertyName("epg")] public string Epg { get; set; } = string.Empty;
    [JsonPropertyName("logo")] public string Logo { get; set; } = string.Empty;
    [JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Header { get; set; }
    [JsonIgnore] public bool IsBuiltIn { get; set; } = true;

    public IReadOnlyDictionary<string, string> GetHeaders() => HeaderValueParser.Parse(Header);
}

public sealed class LiveSourceListConverter : JsonConverter<List<LiveSource>>
{
    public override List<LiveSource> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var result = new List<LiveSource>();
        void Add(JsonElement value, int depth)
        {
            if (depth > 8) throw new JsonException("直播配置嵌套过深。");
            if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Add(item, depth + 1);
            else if (value.ValueKind == JsonValueKind.Object && value.Deserialize<LiveSource>(options) is { } source) result.Add(source);
            else if (value.ValueKind != JsonValueKind.Null) throw new JsonException("直播配置格式无效。");
        }
        Add(document.RootElement, 0);
        return result;
    }
    public override void Write(Utf8JsonWriter writer, List<LiveSource> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var source in value) JsonSerializer.Serialize(writer, source, options);
        writer.WriteEndArray();
    }
}

public sealed class ParseSource
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("type")] public int Type { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("ext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Ext { get; set; }
    [JsonPropertyName("header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Header { get; set; }
}

public static class HeaderValueParser
{
    public static IReadOnlyDictionary<string, string> Parse(JsonElement element) => Parse(element, 0);

    private static IReadOnlyDictionary<string, string> Parse(JsonElement element, int depth)
    {
        if (depth > 16) return new Dictionary<string, string>();
        try
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var text = element.GetString();
                if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 * 1024) return new Dictionary<string, string>();
                using var document = JsonDocument.Parse(text);
                return Parse(document.RootElement, depth + 1);
            }

            if (element.ValueKind != JsonValueKind.Object) return new Dictionary<string, string>();
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                result[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }
            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }
}
