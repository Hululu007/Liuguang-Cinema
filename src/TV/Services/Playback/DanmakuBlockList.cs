using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TV.Models;

namespace TV.Services.Playback;

internal sealed record DanmakuBlockRule(string Text, bool IsRegex)
{
    [JsonIgnore] public string Kind => IsRegex ? "正则" : "关键词";
    public override string ToString() => $"[{Kind}] {Text}";
}

internal static class DanmakuBlockList
{
    internal const int MaxRules = 64;
    internal const int MaxImportBytes = 256 * 1024;

    internal static IReadOnlyList<string> ParseWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text.Contains('\n') || text.Contains('\r')
            ? text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : text.Split([' ', '，', ',', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    internal static List<DanmakuBlockRule> FromPreferences(DanmakuPreferences preferences)
    {
        var rules = ParseWords(preferences.BlockedWords).Select(text => new DanmakuBlockRule(text, false)).ToList();
        rules.AddRange((preferences.BlockedPatterns ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(text => new DanmakuBlockRule(text, true)));
        return rules;
    }

    internal static string Words(IEnumerable<DanmakuBlockRule> rules) =>
        string.Join('\n', rules.Where(rule => !rule.IsRegex).Select(rule => rule.Text));

    internal static string Patterns(IEnumerable<DanmakuBlockRule> rules) =>
        string.Join('\n', rules.Where(rule => rule.IsRegex).Select(rule => rule.Text));

    internal static bool TryNormalize(IEnumerable<DanmakuBlockRule> input, out List<DanmakuBlockRule> rules, out string error)
    {
        rules = [];
        error = string.Empty;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var regexCount = 0;
        var regexLength = 0;
        foreach (var rule in input)
        {
            var text = rule.Text.Trim();
            if (text.Length == 0 || text.Length > 256)
            {
                error = "每条屏蔽词长度须为 1–256 个字符。";
                return false;
            }
            if (!seen.Add($"{rule.IsRegex}|{text}")) continue;
            if (rules.Count >= MaxRules)
            {
                error = $"屏蔽规则最多 {MaxRules} 条。";
                return false;
            }
            if (rule.IsRegex)
            {
                if (regexCount >= DanmakuFilter.MaxRegexRules)
                {
                    error = $"正则表达式最多 {DanmakuFilter.MaxRegexRules} 条。";
                    return false;
                }
                regexLength += (regexCount > 0 ? 1 : 0) + text.Length;
                if (regexLength > DanmakuFilter.MaxPatternTextLength)
                {
                    error = $"正则表达式总长度不能超过 {DanmakuFilter.MaxPatternTextLength} 个字符。";
                    return false;
                }
                try { _ = new Regex(text, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20)); }
                catch (ArgumentException)
                {
                    error = $"第 {rules.Count + 1} 条正则表达式语法有误。";
                    return false;
                }
                regexCount++;
            }
            rules.Add(new DanmakuBlockRule(text, rule.IsRegex));
        }
        return true;
    }

    internal static string Serialize(IEnumerable<DanmakuBlockRule> rules) =>
        JsonSerializer.Serialize(new { version = 1, rules }, JsonUtil.Options);

    internal static List<DanmakuBlockRule> Deserialize(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var source = root.ValueKind == JsonValueKind.Array ? root :
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array
                ? rules : throw new InvalidDataException("文件必须包含屏蔽规则数组。");
        var result = new List<DanmakuBlockRule>();
        foreach (var item in source.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                result.Add(new DanmakuBlockRule(item.GetString() ?? string.Empty, false));
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object ||
                !(item.TryGetProperty("text", out var text) || item.TryGetProperty("Text", out text)) || text.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("每条规则必须包含文本。");
            var isRegex = (item.TryGetProperty("isRegex", out var regexFlag) || item.TryGetProperty("IsRegex", out regexFlag) ||
                item.TryGetProperty("regex", out regexFlag)) && regexFlag.ValueKind == JsonValueKind.True;
            result.Add(new DanmakuBlockRule(text.GetString() ?? string.Empty, isRegex));
        }
        return result;
    }
}
