using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using TV.Models;
using TV.Services.Http;

namespace TV.Services.Vod;

public sealed class CmsClient
{
    private readonly SourceHttpClient _http;

    public CmsClient(SourceHttpClient http) => _http = http;

    internal bool PublicDirectory { get; init; }

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        EnsureSupported(site);
        var response = await FetchAsync(site, BuildUrl(site.Api, ("ac", "class")), cancellationToken).ConfigureAwait(false);
        if (response.Categories.Count == 0 && site.Categories.Count > 0)
        {
            response.Categories = site.Categories.Select((name, index) => new VodCategory { Id = (index + 1).ToString(CultureInfo.InvariantCulture), Name = name }).ToList();
        }
        return Prepare(response, site);
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        EnsureSupported(site);
        var parameters = new List<(string Key, string Value)> { ("ac", "videolist"), ("pg", page.ToString(CultureInfo.InvariantCulture)) };
        if (!string.IsNullOrWhiteSpace(categoryId)) parameters.Add(("t", categoryId));
        return Prepare(await FetchAsync(site, BuildUrl(site.Api, parameters), cancellationToken).ConfigureAwait(false), site);
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page = 1, CancellationToken cancellationToken = default)
    {
        EnsureSupported(site);
        return Prepare(await FetchAsync(site, BuildUrl(site.Api, ("ac", "videolist"), ("wd", keyword), ("pg", page.ToString(CultureInfo.InvariantCulture))), cancellationToken).ConfigureAwait(false), site);
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        EnsureSupported(site);
        var response = await FetchAsync(site, BuildUrl(site.Api, ("ac", "videolist"), ("ids", id)), cancellationToken).ConfigureAwait(false);
        var item = CmsPayload.MatchDetail(Prepare(response, site).List, id);
        if (item is null)
        {
            // Some MacCMS variants treat videolist as the latest list and
            // only honour ids on detail. Never fall through to the first row.
            cancellationToken.ThrowIfCancellationRequested();
            response = await FetchAsync(site, BuildUrl(site.Api, ("ac", "detail"), ("ids", id)), cancellationToken).ConfigureAwait(false);
            item = CmsPayload.MatchDetail(Prepare(response, site).List, id)
                ?? throw new InvalidDataException("详情接口没有返回该资源。");
        }
        item.Content = PlaybackParsing.StripHtml(item.Content);
        item.Blurb = PlaybackParsing.StripHtml(item.Blurb);
        return item;
    }

    private async Task<CmsResponse> FetchAsync(SourceSite site, string url, CancellationToken cancellationToken)
    {
        var content = PublicDirectory
            ? await Native.PublicCatalog.ReadAsync(_http, new Uri(url), cancellationToken).ConfigureAwait(false)
            : await _http.GetStringAsync(url, site.GetHeaders(), cancellationToken).ConfigureAwait(false);
        var text = content.Trim().Trim('\uFEFF').TrimStart();
        try
        {
            if (text.StartsWith('<')) return ParseXml(text);
            if (text.StartsWith("callback(", StringComparison.OrdinalIgnoreCase) || text.StartsWith("jsonp(", StringComparison.OrdinalIgnoreCase))
            {
                var open = text.IndexOf('(');
                var close = text.LastIndexOf(')');
                if (open < 0 || close <= open) throw new InvalidDataException("站点返回了不完整的 JSONP 响应。");
                text = text[(open + 1)..close].Trim();
            }
            if (!text.StartsWith('{') && !text.StartsWith('[')) throw new InvalidDataException("站点返回了非 JSON/XML 内容。");
            return CmsPayload.ReadJson(text) ?? throw new InvalidDataException("站点未返回有效的 CMS 目录。");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or System.Xml.XmlException)
        {
            throw new InvalidDataException($"站点 {site.Name} 的响应格式无法解析。", ex);
        }
    }

    private static CmsResponse Prepare(CmsResponse response, SourceSite site)
    {
        response.List.RemoveAll(item => item is null);
        response.Categories.RemoveAll(category => category is null);
        foreach (var item in response.List)
        {
            item.SiteKey = site.Key;
            item.SiteName = site.Name;
            item.Picture = NormalizeUrl(item.Picture, site.Api);
            item.WidePicture = NormalizeUrl(item.WidePicture, site.Api);
            item.Content = PlaybackParsing.StripHtml(item.Content);
            item.Blurb = PlaybackParsing.StripHtml(item.Blurb);
        }
        return response;
    }

    internal static CmsResponse ParseXml(string xml)
    {
        using var text = new StringReader(xml);
        using var reader = System.Xml.XmlReader.Create(text, new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 12 * 1024 * 1024
        });
        var document = XDocument.Load(reader);
        var root = document.Root ?? throw new InvalidDataException("XML 根节点为空。");
        var ns = root.Name.Namespace;
        var list = root.Element(ns + "list");
        var classes = root.Element(ns + "class");
        if (list == null && classes == null) throw new InvalidDataException("XML 缺少 CMS 目录。");
        int Number(string key) => ParseInt(list?.Attribute(key)?.Value ?? root.Element(ns + key)?.Value ?? root.Attribute(key)?.Value);
        var response = new CmsResponse
        {
            Page = Number("page"),
            PageCount = Number("pagecount"),
            Total = Number("total"),
            Limit = Number("limit") is > 0 and var size ? size : Number("pagesize")
        };
        CmsPayload.CompletePaging(response);
        response.Categories = classes?.Elements(ns + "ty").Select(element => new VodCategory
        {
            Id = element.Attribute("id")?.Value ?? string.Empty,
            Name = element.Value.Trim()
        }).Where(item => item.Name.Length > 0).ToList() ?? [];
        response.List = list?.Elements(ns + "video").Select(ParseXmlVideo).ToList() ?? [];
        return response;
    }

    private static VodItem ParseXmlVideo(XElement video)
    {
        var ns = video.Name.Namespace;
        var type = video.Element(ns + "type");
        var item = new VodItem
        {
            Id = Value(video, "id"), Name = Value(video, "name"), Picture = Value(video, "pic"),
            Remarks = Value(video, "note"), Year = Value(video, "year"), Area = Value(video, "area"),
            Director = Value(video, "director"), Actor = Value(video, "actor"), Content = Value(video, "des"),
            TypeId = Value(video, "tid") is { Length: > 0 } categoryId ? categoryId : type?.Attribute("id")?.Value ?? Value(video, "type"),
            TypeName = type?.Attribute("name")?.Value ?? (Value(video, "tid").Length > 0 ? Value(video, "type") : "")
        };
        var lines = video.Element(ns + "dl")?.Elements(ns + "dd").Where(line => !string.IsNullOrWhiteSpace(line.Value)).ToList() ?? [];
        item.PlayFrom = string.Join("$$$", lines.Select(line => line.Attribute("flag")?.Value ?? "默认"));
        item.PlayUrl = string.Join("$$$", lines.Select(line => line.Value.Trim()));
        return item;
    }

    private static string Value(XElement element, string name) => element.Element(element.Name.Namespace + name)?.Value.Trim() ?? string.Empty;
    private static int ParseInt(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static string NormalizeUrl(string value, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (value.StartsWith("//", StringComparison.Ordinal)) return "https:" + value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute))
            return absolute.Scheme is "http" or "https" && absolute.UserInfo.Length == 0 ? absolute.AbsoluteUri : string.Empty;
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) &&
               Uri.TryCreate(baseUri, value, out var resolved) &&
               resolved.Scheme is "http" or "https" && resolved.UserInfo.Length == 0
            ? resolved.AbsoluteUri
            : string.Empty;
    }

    internal static bool HasEndpoint(SourceSite site) =>
        Uri.TryCreate(site.Api, UriKind.Absolute, out var api) && api.Scheme is "http" or "https" && api.UserInfo.Length == 0;

    private static void EnsureSupported(SourceSite site)
    {
        if (!site.IsSupported) throw new NotSupportedException($"{site.Name} 依赖专用爬虫，当前版本无法直接运行。");
        if (!HasEndpoint(site))
            throw new InvalidDataException($"{site.Name} 的 API 地址无效。");
    }

    private static string BuildUrl(string api, params (string Key, string Value)[] parameters) => BuildUrl(api, (IEnumerable<(string Key, string Value)>)parameters);

    private static string BuildUrl(string api, IEnumerable<(string Key, string Value)> parameters) =>
        CmsPayload.WithQuery(new Uri(api), parameters).AbsoluteUri;
}
