using System.Text.Json;
using System.Text.Json.Serialization;

namespace TV.Models;

public sealed record ImportedRepository(string Url, string Name, ConfigDocument Document, string? GroupUrl = null, string? BackupUrl = null)
{
    public string AdapterIdentity { get; init; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResolvedUrl { get; init; }
    public string Summary => $"{Document.Sites.Count} 个点播站点 · {Document.Lives.Count} 个直播源" + Document.UzSummary;
    [JsonIgnore]
    public string Origin => Uri.TryCreate(Url, UriKind.Absolute, out var address) && address.Scheme is "https" or "http"
        ? address.IdnHost : "本地仓库";
    [JsonIgnore]
    public string Description => $"{Origin}   ·   {Document.Sites.Count} 点播   ·   {Document.Lives.Count} 直播" + Document.UzSummary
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
    public string Summary => $"{Document.Sites.Count} 个点播站点 · {Document.Lives.Count} 个直播源" + Document.UzSummary;
    public string MenuLabel => $"{Name}（{Document.Sites.Count} 站）";
    public override string ToString() => Name;
}

public sealed record UzModule(string Name, string Api, int Type, string Version);

public sealed class ConfigDocument
{
    [JsonPropertyName("uzExtensions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UzModule>? UzExtensions { get; set; }
    [JsonIgnore] internal int EntryCount => Sites.Count + Lives.Count + (UzExtensions?.Count ?? 0);
    [JsonIgnore] internal string UzSummary => UzExtensions is { Count: > 0 }
        ? $" · {UzExtensions.Count} 个扩展需 UZ 运行环境" : string.Empty;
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
        if (!api.StartsWith("CSP_", StringComparison.Ordinal)) return SourceTool.None;

        // Only a complete class name can redirect navigation to an application
        // tool. A movie provider may itself contain "Config", "Store" or "Local".
        var family = api[4..];
        if (family.EndsWith("GUARD", StringComparison.Ordinal)) family = family[..^5];
        else if (family.EndsWith("AMNS", StringComparison.Ordinal)) family = family[..^4];
        else if (family.EndsWith("CAT", StringComparison.Ordinal)) family = family[..^3];

        return family switch
        {
            "PUSH" or "PUSHAGENT" => SourceTool.Push,
            "CONFIG" or "CONFIGCENTER" or "SETTING" or "SETTINGS" or
                "FISHCONFIG" or "AACONFIG" or "PANCONFIG" => SourceTool.Settings,
            "MYDRIVE" or "MYCLOUD" or "MYPAN" or "MYALL" or "YUNDRIVE" or "CLOUDDRIVE" or
                "PANALI" or "PANQUARK" or "PANUC" or "PANBAIDU" or "PAN123" or "PANTIANYI" or
                "PANXUNLEI" or "PANGUANGYA" or "KKPAN" or "ALIPAN" => SourceTool.CloudDrive,
            "LOCAL" or "LOCALFILE" when site.Ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                site.Ext.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(site.Ext.GetString()) => SourceTool.Files,
            "ALIST" or "WEBDAV" or "FISHDRIVE" or "EMBY" or "EMBYDIY" or "JELLYFIN" => SourceTool.Files,
            "MARKET" or "PANMARKET" or "STORE" or "WALLPAPER" or "WPBZM" => SourceTool.Market,
            _ => SourceTool.None
        };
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
            else if (value.ValueKind == JsonValueKind.String)
            {
                var link = value.GetString()?.Trim();
                if (!string.IsNullOrEmpty(link)) result.Add(new LiveSource { Name = "直播", Url = link });
            }
            else if (value.ValueKind == JsonValueKind.Object && value.Deserialize<LiveSource>(options) is { } source)
            {
                if (!string.IsNullOrWhiteSpace(source.Url) ||
                    source.Channels.ValueKind == JsonValueKind.Array && source.Channels.GetArrayLength() != 0)
                    result.Add(source);
            }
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
