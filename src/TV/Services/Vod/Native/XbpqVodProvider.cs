using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using TV.Models;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Spider;

namespace TV.Services.Vod.Native;

/// <summary>
/// Universal native C# interpreter for TVBox / CatVod XBPQ JSON rules
/// (csp_XBPQ, csp_XBPQGuard, csp_HBPQCAT, csp_XBPQCAT).
/// Supports inline JSON, external HTTP/file JSON rule definitions, `prefix&&suffix` extraction,
/// MacCMS/STUI automatic HTML fallbacks, cloud share expansion, and direct/player_aaaa playback resolution.
/// </summary>
public sealed partial class XbpqVodProvider(SourceHttpClient http, CloudDriveService? cloud = null) : INativePlaybackProvider
{
    private static readonly HtmlParser SharedParser = new();

    private static readonly HashSet<string> SupportedApis = new(StringComparer.OrdinalIgnoreCase)
    {
        "csp_XBPQ", "csp_XBPQGuard", "csp_HBPQCAT", "csp_XBPQCAT"
    };

    private sealed record XbpqRule(
        string HomeUrl,
        string CategoryUrl,
        string CategoriesRaw,
        string SearchUrl,
        string SearchPattern,
        string SecondCutRule,
        string SearchSecondCutRule,
        string SearchArrayRule,
        string SearchTitleRule,
        string SearchPictureRule,
        string SearchSubtitleRule,
        string SearchLinkRule,
        string SearchLinkSuffix,
        string ArrayRule,
        string TitleRule,
        string PictureRule,
        string SubtitleRule,
        string LinkRule,
        string LinkPrefix,
        string LinkSuffix,
        string DescriptionRule,
        string LineArrayRule,
        string LineTitleRule,
        string PlayArrayRule,
        string PlayListRule,
        string PlayTitleRule,
        string PlayLinkRule,
        string PlayLinkPrefix,
        string PlayLinkSuffix,
        string RedirectPlayRule,
        bool NoSniff,
        string EncodingName,
        Dictionary<string, string> Headers);

    public static bool Supports(SourceSite site)
    {
        if (site.Type != 3 || !SupportedApis.Contains(site.Api)) return false;
        if (site.Ext.ValueKind == JsonValueKind.Object) return true;
        if (site.Ext.ValueKind == JsonValueKind.String)
        {
            var raw = site.Ext.GetString()?.Trim() ?? string.Empty;
            return raw.StartsWith('{') || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                   raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                   raw.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public bool CanHandle(SourceSite site) => Supports(site);

    public async Task<CmsResponse> GetHomeAsync(SourceSite site, CancellationToken cancellationToken = default)
    {
        var rule = await LoadRuleAsync(site, cancellationToken).ConfigureAwait(false);
        var categories = ParseCategories(rule.CategoriesRaw);
        var targetUrl = ResolveHomeUrl(rule, categories);
        if (string.IsNullOrWhiteSpace(targetUrl))
            throw new InvalidDataException("XBPQ 规则缺少主页或分类地址。");

        var (html, finalUri) = await FetchHtmlAsync(targetUrl, rule, site, cancellationToken).ConfigureAwait(false);
        if (categories.Count == 0)
            categories = ExtractFallbackCategories(html);

        var items = ExtractCards(html, finalUri, rule, site);
        var firstCatUrl = categories.Count > 0 && !string.IsNullOrWhiteSpace(rule.CategoryUrl)
            ? BuildCategoryUrl(rule.CategoryUrl, categories[0].Id, 1) : null;
        var firstCategory = firstCatUrl != null && string.Equals(firstCatUrl, targetUrl, StringComparison.Ordinal);
        if (items.Count == 0 && firstCatUrl != null)
        {
            if (!firstCategory)
            {
                var (catHtml, catUri) = await FetchHtmlAsync(firstCatUrl, rule, site, cancellationToken).ConfigureAwait(false);
                items = ExtractCards(catHtml, catUri, rule, site);
                firstCategory = true;
            }
        }

        return new CmsResponse
        {
            HomeCategoryId = firstCategory ? categories[0].Id : null,
            HomeCategoryName = firstCategory ? categories[0].Name : "推荐",
            Categories = categories,
            List = items,
            Page = 1,
            PageCount = firstCategory && items.Count > 0 &&
                BuildCategoryUrl(rule.CategoryUrl, categories[0].Id, 2) != firstCatUrl ? 2 : 1,
            Total = items.Count
        };
    }

    public async Task<CmsResponse> GetCategoryAsync(SourceSite site, string categoryId, int page, CancellationToken cancellationToken = default)
    {
        var rule = await LoadRuleAsync(site, cancellationToken).ConfigureAwait(false);
        page = Math.Max(1, page);
        var template = !string.IsNullOrWhiteSpace(rule.CategoryUrl) ? rule.CategoryUrl : rule.HomeUrl;
        if (string.IsNullOrWhiteSpace(template))
            throw new InvalidDataException("XBPQ 规则未配置分类地址。");

        var url = BuildCategoryUrl(template, categoryId, page);
        var (html, finalUri) = await FetchHtmlAsync(url, rule, site, cancellationToken).ConfigureAwait(false);
        var items = ExtractCards(html, finalUri, rule, site);
        return new CmsResponse
        {
            List = items,
            Page = page,
            PageCount = items.Count > 0 ? page + 1 : page,
            Total = items.Count
        };
    }

    public async Task<CmsResponse> SearchAsync(SourceSite site, string keyword, int page, CancellationToken cancellationToken = default)
    {
        keyword = keyword.Trim();
        if (keyword.Length == 0) return new CmsResponse { Page = page, PageCount = 1 };
        var rule = await LoadRuleAsync(site, cancellationToken).ConfigureAwait(false);
        page = Math.Max(1, page);

        var origin = ResolveOrigin(rule);
        var (searchUrl, postFields) = BuildSearchRequest(rule, origin, keyword, page);
        if (string.IsNullOrWhiteSpace(searchUrl))
            return new CmsResponse { Page = page, PageCount = 1 };

        var (html, finalUri) = postFields is not null
            ? await PostHtmlAsync(searchUrl, postFields, rule, site, cancellationToken).ConfigureAwait(false)
            : await FetchHtmlAsync(searchUrl, rule, site, cancellationToken).ConfigureAwait(false);
        var items = ExtractCards(html, finalUri, rule, site, isSearch: true);
        return new CmsResponse
        {
            List = items,
            Page = page,
            PageCount = items.Count > 0 ? page + 1 : page,
            Total = items.Count
        };
    }

    public async Task<VodItem> GetDetailAsync(SourceSite site, string id, CancellationToken cancellationToken = default)
    {
        var rule = await LoadRuleAsync(site, cancellationToken).ConfigureAwait(false);
        var origin = ResolveOrigin(rule);
        var detailUrl = ResolveUrl(id, origin, rule.LinkPrefix, rule.LinkSuffix);
        if (string.IsNullOrWhiteSpace(detailUrl))
            throw new InvalidDataException("无效的 XBPQ 详情地址。");

        var (html, finalUri) = await FetchHtmlAsync(detailUrl, rule, site, cancellationToken).ConfigureAwait(false);
        using var doc = await SharedParser.ParseDocumentAsync(html, cancellationToken).ConfigureAwait(false);

        var title = NativeSiteToolkit.FirstNonEmpty(
            ExtractFirst(html, rule.TitleRule),
            doc.QuerySelector("h1.title, .stui-content__detail h1, .module-info-heading h1, h1")?.TextContent,
            doc.Title);
        var pic = NativeSiteToolkit.FirstNonEmpty(
            NativeSiteToolkit.ResolveUrl(finalUri, ExtractFirst(html, rule.PictureRule)),
            NativeSiteToolkit.ExtractImageUrl(doc.QuerySelector(".stui-content__thumb img, .module-item-pic img, .lazyload"), finalUri));
        var desc = NativeSiteToolkit.CollapseSpaces(NativeSiteToolkit.FirstNonEmpty(
            PlaybackParsing.StripHtml(ExtractFirst(html, rule.DescriptionRule)),
            doc.QuerySelector(".detail-content, .stui-content__desc, .module-info-introduction-content, .vod_content")?.TextContent));

        var (lineNames, lineUrls) = ExtractPlaylists(html, doc, finalUri, rule);
        if (cloud is not null && lineUrls.Count == 0)
            await NativeSiteToolkit.AppendCloudShareLinesAsync(cloud, doc, lineNames, lineUrls, cancellationToken, allowMultiplePerProvider: false).ConfigureAwait(false);

        return new VodItem
        {
            Id = detailUrl,
            Name = title.Length > 0 ? title : "未知影片",
            Picture = pic,
            Content = desc,
            PlayFrom = string.Join("$$$", lineNames),
            PlayUrl = string.Join("$$$", lineUrls),
            SiteKey = site.Key,
            SiteName = site.Name
        };
    }

    public async Task<SpiderPlayResult> ResolvePlayAsync(SourceSite site, string flag, string id, CancellationToken token)
    {
        var rule = await LoadRuleAsync(site, token).ConfigureAwait(false);
        var origin = ResolveOrigin(rule);
        var playUrl = ResolveUrl(id, origin, rule.PlayLinkPrefix, rule.PlayLinkSuffix);
        if (string.IsNullOrWhiteSpace(playUrl))
            throw new InvalidDataException("无效的播放地址。");

        var headers = new Dictionary<string, string>(rule.Headers, StringComparer.OrdinalIgnoreCase);
        if (PlayUrlResolver.IsDirectMediaUrl(playUrl))
            return new SpiderPlayResult(playUrl, headers, 0, 0) { ReplaceHeaders = true };

        var (html, finalUri) = await FetchHtmlAsync(playUrl, rule, site, token).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(rule.RedirectPlayRule))
        {
            var extracted = ExtractFirst(html, rule.RedirectPlayRule);
            var resolved = NativeSiteToolkit.ResolveUrl(finalUri, extracted);
            if (!string.IsNullOrWhiteSpace(resolved) && PlayUrlResolver.IsDirectMediaUrl(resolved))
            {
                headers["Referer"] = finalUri.AbsoluteUri;
                return new SpiderPlayResult(resolved, headers, 0, 0) { ReplaceHeaders = true };
            }
        }

        if (NativeSiteToolkit.TryParsePlayerAaaa(html, out var playerInfo) && !string.IsNullOrWhiteSpace(playerInfo.DecodedUrl))
        {
            var resolved = NativeSiteToolkit.FirstNonEmpty(NativeSiteToolkit.ResolveUrl(finalUri, playerInfo.DecodedUrl), playerInfo.DecodedUrl);
            headers["Referer"] = finalUri.AbsoluteUri;
            if (PlayUrlResolver.IsDirectMediaUrl(resolved))
                return new SpiderPlayResult(resolved, headers, 0, 0) { ReplaceHeaders = true };
        }

        var mediaMatch = DirectMediaInHtmlRegex().Match(html);
        if (mediaMatch.Success)
        {
            var mediaUrl = mediaMatch.Value.Replace("\\/", "/");
            headers["Referer"] = finalUri.AbsoluteUri;
            return new SpiderPlayResult(mediaUrl, headers, 0, 0) { ReplaceHeaders = true };
        }

        headers["Referer"] = finalUri.AbsoluteUri;
        return new SpiderPlayResult(finalUri.AbsoluteUri, headers, rule.NoSniff ? 0 : 1, 0) { ReplaceHeaders = true };
    }

    private async Task<XbpqRule> LoadRuleAsync(SourceSite site, CancellationToken token)
    {
        JsonElement root;
        JsonDocument? ownedDoc = null;
        try
        {
            if (site.Ext.ValueKind == JsonValueKind.Object)
            {
                root = site.Ext;
            }
            else if (site.Ext.ValueKind == JsonValueKind.String)
            {
                var raw = (site.Ext.GetString() ?? string.Empty).Trim();
                string jsonText;
                if (raw.StartsWith('{'))
                {
                    jsonText = raw;
                }
                else if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    var bytes = await Configuration.LocalRepositoryStorage.ReadAsync(uri, 1024 * 1024, token).ConfigureAwait(false);
                    jsonText = SourceHttpClient.DecodeText(bytes);
                }
                else if (Uri.TryCreate(raw, UriKind.Absolute, out var httpUri) && httpUri.Scheme is "http" or "https")
                {
                    if (!SourceHttpClient.IsPublicHttpAddress(httpUri)) throw new InvalidDataException("XBPQ 规则地址未通过公网安全校验。");
                    var payload = await http.GetTrustedBytesAsync(httpUri, null, 1024 * 1024,
                        destination => SourceHttpClient.IsPublicHttpAddress(destination), token).ConfigureAwait(false);
                    jsonText = SourceHttpClient.DecodeText(payload.Content);
                }
                else if (raw.Contains("://", StringComparison.Ordinal) || Path.IsPathRooted(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("XBPQ 规则仅允许已导入仓库内的文件。");
                }
                else
                {
                    throw new InvalidDataException("无法读取 XBPQ 规则文件。");
                }
                ownedDoc = JsonDocument.Parse(jsonText.TrimStart('\uFEFF'), new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                root = ownedDoc.RootElement;
            }
            else
            {
                throw new InvalidDataException("XBPQ 站点缺少有效规则配置。");
            }

            var headers = ParseHeaders(ReadStr(root, "请求头"));
            return new XbpqRule(
                HomeUrl: ReadStr(root, "主页url"),
                CategoryUrl: ReadStr(root, "分类url"),
                CategoriesRaw: ReadStr(root, "分类"),
                SearchUrl: ReadStr(root, "搜索url"),
                SearchPattern: ReadStr(root, "搜索模式"),
                SecondCutRule: ReadStr(root, "二次截取"),
                SearchSecondCutRule: ReadStr(root, "搜索二次截取"),
                SearchArrayRule: ReadStr(root, "搜索数组"),
                SearchTitleRule: ReadStr(root, "搜索标题"),
                SearchPictureRule: ReadStr(root, "搜索图片"),
                SearchSubtitleRule: ReadStr(root, "搜索副标题"),
                SearchLinkRule: ReadStr(root, "搜索链接"),
                SearchLinkSuffix: ReadStr(root, "搜索后缀"),
                ArrayRule: ReadStr(root, "数组"),
                TitleRule: ReadStr(root, "标题"),
                PictureRule: ReadStr(root, "图片"),
                SubtitleRule: ReadStr(root, "副标题"),
                LinkRule: ReadStr(root, "链接"),
                LinkPrefix: ReadStr(root, "链接前缀"),
                LinkSuffix: ReadStr(root, "链接后缀"),
                DescriptionRule: ReadStr(root, "简介"),
                LineArrayRule: ReadStr(root, "线路数组"),
                LineTitleRule: ReadStr(root, "线路标题"),
                PlayArrayRule: ReadStr(root, "播放数组"),
                PlayListRule: ReadStr(root, "播放列表"),
                PlayTitleRule: ReadStr(root, "播放标题"),
                PlayLinkRule: ReadStr(root, "播放链接"),
                PlayLinkPrefix: ReadStr(root, "播放链接前缀"),
                PlayLinkSuffix: ReadStr(root, "播放链接后缀"),
                RedirectPlayRule: ReadStr(root, "跳转播放链接"),
                NoSniff: ReadStr(root, "免嗅") == "1",
                EncodingName: ReadStr(root, "编码"),
                Headers: headers);
        }
        finally
        {
            ownedDoc?.Dispose();
        }
    }

    private async Task<(string Html, Uri FinalUri)> FetchHtmlAsync(string url, XbpqRule rule, SourceSite site, CancellationToken token)
    {
        var headers = new Dictionary<string, string>(rule.Headers, StringComparer.OrdinalIgnoreCase);
        if (!headers.ContainsKey("User-Agent")) headers["User-Agent"] = NativeSiteToolkit.BrowserUserAgent;
        if (!headers.ContainsKey("Accept")) headers["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
        var exchange = await http.GetExchangeAsync(url, headers, maxBytes: 4 * 1024 * 1024, cancellationToken: token).ConfigureAwait(false);
        return DecodeAndValidateExchange(exchange, rule, site);
    }

    private async Task<(string Html, Uri FinalUri)> PostHtmlAsync(
        string url,
        IEnumerable<KeyValuePair<string, string>> fields,
        XbpqRule rule,
        SourceSite site,
        CancellationToken token)
    {
        var headers = new Dictionary<string, string>(rule.Headers, StringComparer.OrdinalIgnoreCase);
        if (!headers.ContainsKey("User-Agent")) headers["User-Agent"] = NativeSiteToolkit.BrowserUserAgent;
        if (!headers.ContainsKey("Accept")) headers["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
        var exchange = await http.PostFormAsync(url, fields, headers, maxBytes: 4 * 1024 * 1024, followRedirects: true, cancellationToken: token).ConfigureAwait(false);
        return DecodeAndValidateExchange(exchange, rule, site);
    }

    private static (string Html, Uri FinalUri) DecodeAndValidateExchange(HttpExchangeResult exchange, XbpqRule rule, SourceSite site)
    {
        string text;
        if (rule.EncodingName.Contains("gb", StringComparison.OrdinalIgnoreCase))
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding("GB18030").GetString(exchange.Payload.Content);
        }
        else
        {
            text = SourceHttpClient.DecodeText(exchange.Payload.Content);
        }

        if (NativeSiteToolkit.IsBrowserChallenge(exchange, text))
            throw new SiteVerificationRequiredException(
                site.Key,
                site.Name,
                exchange.Payload.FinalUri,
                SiteVerificationKind.BrowserChallenge,
                "站点启用了安全验证，请先完成浏览器验证。");
        if ((int)exchange.StatusCode is < 200 or >= 300)
            throw new HttpRequestException($"站点返回 HTTP {(int)exchange.StatusCode}。", null, exchange.StatusCode);
        return (text, exchange.Payload.FinalUri);
    }

    private static List<VodItem> ExtractCards(string html, Uri baseUri, XbpqRule rule, SourceSite site, bool isSearch = false)
    {
        var items = new List<VodItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var secondCut = isSearch
            ? NativeSiteToolkit.FirstNonEmpty(rule.SearchSecondCutRule, rule.SecondCutRule)
            : rule.SecondCutRule;
        var scopeHtml = !string.IsNullOrWhiteSpace(secondCut)
            ? NativeSiteToolkit.FirstNonEmpty(ExtractFirst(html, secondCut), html)
            : html;

        var arrayRule = isSearch ? NativeSiteToolkit.FirstNonEmpty(rule.SearchArrayRule, rule.ArrayRule) : rule.ArrayRule;
        var titleRule = isSearch ? NativeSiteToolkit.FirstNonEmpty(rule.SearchTitleRule, rule.TitleRule) : rule.TitleRule;
        var pictureRule = isSearch ? NativeSiteToolkit.FirstNonEmpty(rule.SearchPictureRule, rule.PictureRule) : rule.PictureRule;
        var subtitleRule = isSearch ? NativeSiteToolkit.FirstNonEmpty(rule.SearchSubtitleRule, rule.SubtitleRule) : rule.SubtitleRule;
        var linkRule = isSearch ? NativeSiteToolkit.FirstNonEmpty(rule.SearchLinkRule, rule.LinkRule) : rule.LinkRule;
        var linkSuffix = isSearch ? NativeSiteToolkit.FirstNonEmpty(rule.SearchLinkSuffix, rule.LinkSuffix) : rule.LinkSuffix;

        if (!string.IsNullOrWhiteSpace(arrayRule))
        {
            foreach (var block in ExtractAll(scopeHtml, arrayRule))
            {
                var rawLink = ExtractFirst(block, linkRule);
                if (string.IsNullOrWhiteSpace(rawLink))
                    rawLink = HrefRegex().Match(block).Groups[1].Value;
                var link = ResolveUrl(rawLink, baseUri, rule.LinkPrefix, linkSuffix);
                if (string.IsNullOrWhiteSpace(link) || !seen.Add(link)) continue;

                var title = CleanText(ExtractFirst(block, titleRule));
                if (string.IsNullOrWhiteSpace(title))
                    title = CleanText(TitleAttrRegex().Match(block).Groups[1].Value);
                if (string.IsNullOrWhiteSpace(title)) continue;

                var pic = NativeSiteToolkit.ResolveUrl(baseUri, ExtractFirst(block, pictureRule));
                var sub = CleanText(ExtractFirst(block, subtitleRule));
                items.Add(new VodItem
                {
                    Id = link,
                    Name = title,
                    Picture = pic,
                    Remarks = sub,
                    SiteKey = site.Key,
                    SiteName = site.Name
                });
                if (items.Count >= 60) break;
            }
        }

        if (items.Count > 0) return items;

        // Automatic MacCMS / STUI / Bootstrap card fallback when rule omits explicit HTML array selectors.
        using var doc = SharedParser.ParseDocument(html);
        foreach (var card in doc.QuerySelectorAll(".module-item, .stui-vodlist__box, .myui-vodlist__box, .vodlist_item, .hl-list-item, .public-list-box, .card"))
        {
            var anchor = card.QuerySelector("a[href*='detail'], a[href*='vod'], a[href*='/v/'], a[href*='/i/'], a[title][href]") ?? card.QuerySelector("a[href]");
            var href = anchor?.GetAttribute("href")?.Trim() ?? string.Empty;
            var link = ResolveUrl(href, baseUri, rule.LinkPrefix, rule.LinkSuffix);
            if (string.IsNullOrWhiteSpace(link) || !seen.Add(link)) continue;

            var title = NativeSiteToolkit.FirstNonEmpty(
                anchor?.GetAttribute("title"),
                card.QuerySelector(".module-item-title, .stui-vodlist__detail .title, .title, .card-title, h4, h3")?.TextContent,
                card.QuerySelector("img")?.GetAttribute("alt"));
            if (string.IsNullOrWhiteSpace(title)) continue;

            var pic = NativeSiteToolkit.ExtractImageUrl(card.QuerySelector("img, .lazyload"), baseUri);
            var remarks = CleanText(card.QuerySelector(".module-item-note, .pic-text, .remarks, .badge")?.TextContent ?? string.Empty);
            items.Add(new VodItem
            {
                Id = link,
                Name = title,
                Picture = pic,
                Remarks = remarks,
                SiteKey = site.Key,
                SiteName = site.Name
            });
            if (items.Count >= 60) break;
        }
        return items;
    }

    private static (List<string> Names, List<string> Urls) ExtractPlaylists(string html, IDocument doc, Uri baseUri, XbpqRule rule)
    {
        var names = new List<string>();
        var urls = new List<string>();

        if (!string.IsNullOrWhiteSpace(rule.PlayArrayRule))
        {
            var rawLineNames = new List<string>();
            if (!string.IsNullOrWhiteSpace(rule.LineArrayRule))
            {
                foreach (var lb in ExtractAll(html, rule.LineArrayRule))
                {
                    var name = CleanText(!string.IsNullOrWhiteSpace(rule.LineTitleRule) ? ExtractFirst(lb, rule.LineTitleRule) : lb);
                    if (name.Length > 0) rawLineNames.Add(name);
                }
            }

            var playBlocks = ExtractAll(html, rule.PlayArrayRule);
            var itemPattern = !string.IsNullOrWhiteSpace(rule.PlayListRule) ? rule.PlayListRule : "<a&&/a>";
            for (var i = 0; i < playBlocks.Count; i++)
            {
                var episodes = new List<string>();
                foreach (var epBlock in ExtractAll(playBlocks[i], itemPattern))
                {
                    var rawHref = !string.IsNullOrWhiteSpace(rule.PlayLinkRule)
                        ? ExtractFirst(epBlock, rule.PlayLinkRule)
                        : HrefRegex().Match(epBlock).Groups[1].Value;
                    var epUrl = ResolveUrl(rawHref, baseUri, rule.PlayLinkPrefix, rule.PlayLinkSuffix);
                    if (string.IsNullOrWhiteSpace(epUrl)) continue;
                    var epTitle = CleanText(!string.IsNullOrWhiteSpace(rule.PlayTitleRule)
                        ? ExtractFirst(epBlock, rule.PlayTitleRule)
                        : PlaybackParsing.StripHtml(epBlock));
                    if (string.IsNullOrWhiteSpace(epTitle)) epTitle = $"第{episodes.Count + 1}集";
                    episodes.Add($"{epTitle.Replace('$', ' ').Replace('#', ' ')}${epUrl}");
                }
                if (episodes.Count == 0) continue;
                var lineName = i < rawLineNames.Count && rawLineNames[i].Length > 0 ? rawLineNames[i] : $"线路{names.Count + 1}";
                names.Add(lineName);
                urls.Add(string.Join('#', episodes));
            }
        }

        if (urls.Count > 0) return (names, urls);

        // Fallback to standard STUI / MacCMS playlist extraction.
        var (stuiNames, stuiUrls) = NativeSiteToolkit.ExtractStuiPlaylists(
            doc, baseUri,
            ".module-tab-item, .nav-tabs li a, .stui-pannel__head h3, .myui-panel__head h3, .playlist-tab a",
            ".module-play-list-content, .stui-content__playlist, .myui-content__list, .anthology-list-play, ul.playlist");
        return (stuiNames, stuiUrls);
    }

    private static List<VodCategory> ParseCategories(string raw)
    {
        var result = new List<VodCategory>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        foreach (var part in raw.Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('$');
            if (idx <= 0 || idx >= part.Length - 1) continue;
            var name = part[..idx].Trim();
            var id = part[(idx + 1)..].Trim();
            if (name.Length > 0 && id.Length > 0)
                result.Add(new VodCategory { Id = id, Name = name });
        }
        return result;
    }

    private static List<VodCategory> ExtractFallbackCategories(string html)
    {
        var result = new List<VodCategory>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var doc = SharedParser.ParseDocument(html);
        foreach (var link in doc.QuerySelectorAll("header a[href], nav a[href], .nav-menu-item a[href], .stui-header__menu a[href]"))
        {
            var href = link.GetAttribute("href")?.Trim() ?? string.Empty;
            var name = CleanText(link.TextContent);
            if (name.Length is < 2 or > 8) continue;
            var m = FallbackCategoryIdRegex().Match(href);
            if (m.Success && seen.Add(m.Groups[1].Value))
                result.Add(new VodCategory { Id = m.Groups[1].Value, Name = name });
            if (result.Count >= 12) break;
        }
        return result;
    }

    private static string ResolveHomeUrl(XbpqRule rule, List<VodCategory> categories)
    {
        if (!string.IsNullOrWhiteSpace(rule.HomeUrl)) return rule.HomeUrl;
        if (!string.IsNullOrWhiteSpace(rule.CategoryUrl) && categories.Count > 0)
            return BuildCategoryUrl(rule.CategoryUrl, categories[0].Id, 1);
        return ResolveOrigin(rule)?.AbsoluteUri ?? string.Empty;
    }

    private static Uri? ResolveOrigin(XbpqRule rule)
    {
        foreach (var candidate in new[] { rule.HomeUrl, rule.CategoryUrl, rule.SearchUrl })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var clean = candidate.Split('[', 2)[0].Split(';', 2)[0].Trim();
            if (Uri.TryCreate(clean, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
        }
        return null;
    }

    private static string BuildCategoryUrl(string template, string categoryId, int page)
    {
        var primary = template.Split('[', 2)[0].Split(';', 2)[0].Trim();
        var url = primary
            .Replace("{cateId}", Uri.EscapeDataString(categoryId), StringComparison.OrdinalIgnoreCase)
            .Replace("{catePg}", page.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{area}", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{by}", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{class}", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{lang}", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{letter}", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{year}", string.Empty, StringComparison.OrdinalIgnoreCase);
        return PlaceholderRegex().Replace(url, string.Empty);
    }

    private static (string Url, List<KeyValuePair<string, string>>? PostFields) BuildSearchRequest(XbpqRule rule, Uri? origin, string keyword, int page)
    {
        var encoded = Uri.EscapeDataString(keyword);
        var pg = page.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(rule.SearchUrl))
        {
            var segments = rule.SearchUrl.Split(';', 3, StringSplitOptions.TrimEntries);
            var isPost = segments.Length >= 2 && segments[1].Equals("post", StringComparison.OrdinalIgnoreCase);
            var rawUrl = segments[0]
                .Replace("{wd}", encoded, StringComparison.OrdinalIgnoreCase)
                .Replace("{pg}", pg, StringComparison.OrdinalIgnoreCase)
                .Replace("**", encoded, StringComparison.Ordinal);
            if (isPost)
            {
                var bodyTemplate = segments.Length >= 3 ? segments[2] : string.Empty;
                var fields = new List<KeyValuePair<string, string>>();
                var actionRaw = rawUrl;
                if (string.IsNullOrWhiteSpace(bodyTemplate) && rawUrl.Contains('?'))
                {
                    var qIdx = rawUrl.IndexOf('?');
                    actionRaw = rawUrl[..qIdx];
                    bodyTemplate = rawUrl[(qIdx + 1)..];
                }
                bodyTemplate = bodyTemplate
                    .Replace("{wd}", encoded, StringComparison.OrdinalIgnoreCase)
                    .Replace("{pg}", pg, StringComparison.OrdinalIgnoreCase)
                    .Replace("**", encoded, StringComparison.Ordinal);
                foreach (var pair in bodyTemplate.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0)
                        fields.Add(KeyValuePair.Create(Uri.UnescapeDataString(pair[..eq].Replace('+', ' ')),
                            Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '))));
                }
                if (fields.Count == 0)
                    fields.Add(KeyValuePair.Create("wd", keyword));
                return (ResolveUrl(actionRaw, origin, string.Empty, string.Empty), fields);
            }
            return (ResolveUrl(rawUrl, origin, string.Empty, string.Empty), null);
        }
        if (origin is null) return (string.Empty, null);
        return (new Uri(origin, $"/index.php/vod/search/page/{page}/wd/{encoded}.html").AbsoluteUri, null);
    }

    private static string ResolveUrl(string raw, Uri? baseUri, string prefix, string suffix)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var value = raw.Trim();
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(prefix) && !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                value = prefix + value;
            if (!string.IsNullOrEmpty(suffix) && !value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                value += suffix;
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
            return abs.AbsoluteUri;
        return baseUri is not null ? NativeSiteToolkit.ResolveUrl(baseUri, value) ?? string.Empty : string.Empty;
    }

    internal static List<string> ExtractAll(string input, string ruleExpression)
    {
        var results = new List<string>();
        if (string.IsNullOrEmpty(input) || string.IsNullOrWhiteSpace(ruleExpression)) return results;

        foreach (var branch in ruleExpression.Split("||", StringSplitOptions.RemoveEmptyEntries))
        {
            var expr = branch.Trim();
            if (expr.StartsWith('+')) expr = expr[1..];
            var idx = expr.IndexOf("&&", StringComparison.Ordinal);
            if (idx < 0) continue;
            var startMarker = expr[..idx];
            var endMarker = expr[(idx + 2)..];
            if (startMarker.Length == 0 || endMarker.Length == 0) continue;

            var startHasWildcard = startMarker.Contains('*');
            var endHasWildcard = endMarker.Contains('*');
            if (!startHasWildcard && !endHasWildcard)
            {
                var pos = 0;
                while (pos < input.Length)
                {
                    var s = input.IndexOf(startMarker, pos, StringComparison.Ordinal);
                    if (s < 0) break;
                    var contentStart = s + startMarker.Length;
                    var e = input.IndexOf(endMarker, contentStart, StringComparison.Ordinal);
                    if (e < 0) break;
                    results.Add(input[contentStart..e]);
                    pos = e + endMarker.Length;
                }
            }
            else
            {
                var pattern = WildcardToRegex(startMarker) + "(.*?)" + WildcardToRegex(endMarker);
                foreach (Match m in Regex.Matches(input, pattern, RegexOptions.Singleline, TimeSpan.FromSeconds(1)))
                    results.Add(m.Groups[1].Value);
            }

            if (results.Count > 0) break;
        }
        return results;
    }

    internal static string ExtractFirst(string input, string ruleExpression)
    {
        if (string.IsNullOrEmpty(input) || string.IsNullOrWhiteSpace(ruleExpression)) return string.Empty;
        var parts = ruleExpression.Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1 && !ruleExpression.Contains("||", StringComparison.Ordinal))
        {
            var sb = new StringBuilder();
            foreach (var p in parts)
            {
                var seg = ExtractAll(input, p).FirstOrDefault();
                if (!string.IsNullOrEmpty(seg)) sb.Append(seg);
            }
            if (sb.Length > 0) return sb.ToString();
        }
        return ExtractAll(input, ruleExpression).FirstOrDefault() ?? string.Empty;
    }

    private static string WildcardToRegex(string marker) =>
        Regex.Escape(marker).Replace("\\*", ".*?");

    private static Dictionary<string, string> ParseHeaders(string raw)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return headers;
        foreach (var pair in raw.Split('#', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = pair.IndexOf('$');
            if (idx <= 0 || idx >= pair.Length - 1) continue;
            var key = pair[..idx].Trim();
            var val = pair[(idx + 1)..].Trim();
            if (val.Equals("MOBILE_UA", StringComparison.OrdinalIgnoreCase))
                val = "Mozilla/5.0 (Linux; Android 13; Pixel 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Mobile Safari/537.36";
            else if (val.Equals("PC_UA", StringComparison.OrdinalIgnoreCase))
                val = NativeSiteToolkit.BrowserUserAgent;
            headers[key] = val;
        }
        return headers;
    }

    private static string ReadStr(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string CleanText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : NativeSiteToolkit.CollapseSpaces(WebUtility.HtmlDecode(PlaybackParsing.StripHtml(value)));

    [GeneratedRegex(@"href=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrefRegex();

    [GeneratedRegex(@"title=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TitleAttrRegex();

    [GeneratedRegex(@"\{[^}]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"(?:/vodtype/|/vodshow/|/type/|/list/|/i/|/show/)([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FallbackCategoryIdRegex();

    [GeneratedRegex(@"https?:\\?/\\?/[^""'\s<>]+\.(?:m3u8|mp4)(?:\?[^""'\s<>]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectMediaInHtmlRegex();
}
