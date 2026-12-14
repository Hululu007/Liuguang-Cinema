using System.Text.Json;

namespace TV.Services.Spider;

public static class SpiderCatalog
{
    private static readonly HashSet<string> Available = new(StringComparer.OrdinalIgnoreCase)
    {
        "AiDj", "Ali", "AList", "Alllive", "Appgz", "AppTT", "AppYsV2", "Auete", "Bili", "BpanSo", "Bttwoo", "CZ", "DJHub", "Dm84", "Doll", "Douban", "Doubao", "DouDou",
        "Eighteen", "FirstAid", "FishCloud", "Guazi", "Hanime", "Hanquan", "Jable", "JavDb", "Jianpian", "JPJ", "Jpys", "JumiTv", "JustLive", "Kan360", "Kanqiu", "KkSs", "Kugou",
        "Libvio", "LiveGz", "Local", "Miss", "Music", "MyDrive", "NewCz", "NiNi", "Nmyswv", "PanSearch", "PanSou", "PianDan", "Push", "Rebo", "S_zps", "Seedhub", "ShortDrama", "Sir88", "SixV",
        "Sssp", "Star", "TuXiaoBei", "UpYun", "UuSs", "WenCai", "Wogg", "Wwys", "Xb6v", "XiaoZhiTiao", "XPath", "XPathFilter", "XPathMac", "XPathMacFilter", "YGP", "Ying",
        "Yingshiche", "YiSo", "YpanSo", "Ysj", "YueTing", "Zhaozy", "Quark", "UC", "Cloud"
    };

    private static readonly HashSet<string> NonPlayablePlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Notice", "LocalFile", "Config", "ConfigCenter", "Danmu", "PushAgent"
    };

    private static readonly string[] BuiltInDrpyScripts = ["虎牙.js", "斗鱼直播.js", "兔小贝.js"];
    private static volatile HashSet<string> _packAvailable = new(StringComparer.OrdinalIgnoreCase);

    // An explicit catalogue-only alias. Never strip CAT or HB from arbitrary names,
    // or run a repository JAR when the user only needs the bundled public index.
    internal static string? BuiltInAlias(string api, JsonElement ext) =>
        string.Equals(api, "csp_Dm84CAT", StringComparison.OrdinalIgnoreCase) &&
        ext.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "csp_Dm84" : null;

    internal static bool IsBuiltIn(string api, JsonElement ext = default)
    {
        if (string.IsNullOrWhiteSpace(api) || !api.StartsWith("csp_", StringComparison.OrdinalIgnoreCase)) return false;
        var name = (BuiltInAlias(api, ext) ?? api)[4..];
        if (name.EndsWith("Guard", StringComparison.OrdinalIgnoreCase) && name.Length > 5) name = name[..^5];
        if (NonPlayablePlaceholders.Contains(name)) return false;
        if (name.StartsWith("XPath", StringComparison.OrdinalIgnoreCase) || name.StartsWith("XYQ", StringComparison.OrdinalIgnoreCase))
        {
            var hasExt = ext.ValueKind switch
            {
                JsonValueKind.String => !string.IsNullOrWhiteSpace(ext.GetString()),
                JsonValueKind.Object => ext.EnumerateObject().Any(),
                _ => false
            };
            if (!hasExt) return false;
        }
        return Available.Contains(name);
    }

    public static bool IsAvailable(string api, JsonElement ext = default, string? effectiveJar = null, bool includePacks = true)
    {
        if (string.IsNullOrWhiteSpace(api)) return false;
        if (api.Contains("drpy2", StringComparison.OrdinalIgnoreCase) && ext.ValueKind == JsonValueKind.String)
        {
            var script = Uri.UnescapeDataString(ext.GetString() ?? string.Empty);
            if (BuiltInDrpyScripts.Any(name => script.Contains(name, StringComparison.Ordinal)))
                return true;
        }
        if (!api.StartsWith("csp_", StringComparison.OrdinalIgnoreCase)) return false;
        var name = (BuiltInAlias(api, ext) ?? api)[4..];
        if (name.EndsWith("Guard", StringComparison.OrdinalIgnoreCase) && name.Length > 5) name = name[..^5];
        if (NonPlayablePlaceholders.Contains(name)) return false;

        // XPath spiders require a rule JSON or rule URL in ext; empty-ext entries (e.g. notice banners) cannot be queried.
        if (name.StartsWith("XPath", StringComparison.OrdinalIgnoreCase) || name.StartsWith("XYQ", StringComparison.OrdinalIgnoreCase))
        {
            var hasExt = ext.ValueKind switch
            {
                JsonValueKind.String => !string.IsNullOrWhiteSpace(ext.GetString()),
                JsonValueKind.Object => ext.EnumerateObject().Any(),
                _ => false
            };
            if (!hasExt) return false;
        }

        if (Available.Contains(name) || includePacks && _packAvailable.Contains(name)) return true;

        // Any external TVBox repository supplying a spider JAR (Android DEX or JVM JAR) can be dynamically loaded.
        if (!string.IsNullOrWhiteSpace(effectiveJar))
        {
            var jarUrl = effectiveJar.Split(';', 2)[0].Trim();
            if (jarUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                jarUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                jarUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static void SetPackApis(IEnumerable<string> apis)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var api in apis)
        {
            if (api?.StartsWith("csp_", StringComparison.OrdinalIgnoreCase) != true) continue;
            var name = api[4..];
            if (name.EndsWith("Guard", StringComparison.OrdinalIgnoreCase) && name.Length > 5) name = name[..^5];
            names.Add(name);
        }
        _packAvailable = names;
    }
}
