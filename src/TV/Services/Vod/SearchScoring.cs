using TV.Models;

namespace TV.Services.Vod;

public static class SearchScoring
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var chars = value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }

    public static double Score(string query, VodItem item) => new SearchRelevance(query).Score(item);

    public static string CanonicalType(VodItem item)
    {
        var value = $"{item.TypeName} {item.Remarks}";
        if (value.Contains("动漫", StringComparison.OrdinalIgnoreCase) || value.Contains("动画", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("番剧", StringComparison.OrdinalIgnoreCase) || item.TypeId is "4" or "24")
            return "动漫";
        if (value.Contains("综艺", StringComparison.OrdinalIgnoreCase) || value.Contains("真人秀", StringComparison.OrdinalIgnoreCase) ||
            item.TypeId is "3" or "23")
            return "综艺";
        if (value.Contains("纪录", StringComparison.OrdinalIgnoreCase))
            return "纪录片";
        if (value.Contains("短剧", StringComparison.OrdinalIgnoreCase))
            return "短剧";
        if (value.Contains('剧') || item.TypeId is "2" or "13" or "21")
            return "电视剧";
        if (value.Contains("电影", StringComparison.OrdinalIgnoreCase) || value.Contains('片') ||
            item.TypeId is "1" or "6" or "20")
            return "电影";
        return Normalize(item.TypeName);
    }

    public static string NormalizeArea(string? area)
    {
        var text = Normalize(area);
        if (text.Length == 0) return string.Empty;
        if (text is "中国大陆" or "中国内地" or "大陆" or "内地" or "中国") return "cn";
        if (text is "中国香港" or "香港" or "港剧") return "hk";
        if (text is "中国台湾" or "台湾" or "台剧") return "tw";
        if (text is "美国" or "欧美") return "us";
        if (text is "日本" or "日剧" or "日漫") return "jp";
        if (text is "韩国" or "韩剧") return "kr";
        return text;
    }

    public static bool ShareCompatibleDirector(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return true;
        var sep = new[] { '/', ',', '，', '、', ';', '；', ' ' };
        var leftParts = left.Split(sep, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
        var rightParts = right.Split(sep, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).Where(s => s.Length > 0).ToArray();
        if (leftParts.Count == 0 || rightParts.Length == 0) return true;
        return rightParts.Any(leftParts.Contains);
    }

    public static bool MatchesType(VodItem item, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter == "全部") return true;
        var value = $"{item.TypeName} {item.Remarks}";
        return filter switch
        {
            "电影" => value.Contains("电影") || item.TypeId is "1" or "6" or "20",
            "电视剧" => value.Contains("电视剧") || value.Contains("剧集") || item.TypeId is "2" or "13" or "21",
            "动漫" => value.Contains("动漫") || value.Contains("动画") || item.TypeId is "4" or "24",
            "综艺" => value.Contains("综艺") || item.TypeId is "3" or "23",
            _ => value.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
        };
    }
}
