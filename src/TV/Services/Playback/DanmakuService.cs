using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using TV.Services.Http;

namespace TV.Services.Playback;

public enum DanmakuMode
{
    Scroll = 1,
    Bottom = 4,
    Top = 5,
    Reverse = 6,
    Special = 7
}

public sealed record DanmakuEntry(double Seconds, string Text, uint Rgb, DanmakuMode Mode = DanmakuMode.Scroll,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    PositionedComment? Position=null);

internal sealed class DanmakuNotMatchedException(string message) : Exception(message);

internal sealed class DanmakuSourceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record DanmakuPreferences(
    bool Enabled = false,
    double Size = 22,
    int Color = 0,
    bool BasicFilter = true,
    string BlockedWords = "",
    string Source = "auto",
    double Opacity = 0.85,
    double Speed = 1.0,
    double DisplayArea = 0.50,
    int Density = 1,
    bool TextOutline = true,
    bool Bold = true,
    bool ShowScroll = true,
    bool ShowTop = true,
    bool ShowBottom = true,
    bool ShowColor = true,
    double TimeOffsetSeconds = 0.0,
    string BlockedPatterns = "",
    bool ShowReverse = true,
    bool ShowSpecial = true,
    bool Shadow = true,
    bool Cache = true,
    double Stroke = 1,
    double Spacing = 1,
    int CustomColor = 0xffffff)
{
    public DanmakuPreferences Normalize() => this with
    {
        Size = double.IsFinite(Size) ? Math.Clamp(Size, 14, 36) : 22,
        Color = Math.Clamp(Color, 0, 4),
        CustomColor = Math.Clamp(CustomColor, 0, 0xffffff),
        Stroke = double.IsFinite(Stroke) ? Math.Clamp(Stroke, .35, 2.5) : 1,
        Spacing = double.IsFinite(Spacing) ? Math.Clamp(Spacing, .9, 1.8) : 1,
        Opacity = double.IsFinite(Opacity) ? Math.Clamp(Opacity, 0.15, 1.0) : 0.85,
        Speed = double.IsFinite(Speed) ? Math.Clamp(Speed, 0.5, 2.0) : 1.0,
        DisplayArea = double.IsFinite(DisplayArea) ? Math.Clamp(DisplayArea, 0.10, 1.0) : 0.50,
        Density = Math.Clamp(Density, 0, 3),
        TimeOffsetSeconds = double.IsFinite(TimeOffsetSeconds) ? Math.Clamp(TimeOffsetSeconds, -15.0, 15.0) : 0.0,
        BlockedWords = BlockedWords ?? string.Empty,
        BlockedPatterns = BlockedPatterns ?? string.Empty,
        Source = NormalizeSource(Source)
    };

    public static string NormalizeSource(string? source)
    {
        if (string.Equals(source, "dandanplay", StringComparison.OrdinalIgnoreCase)) return "dandanplay";
        if (string.Equals(source, "bilibili", StringComparison.OrdinalIgnoreCase)) return "bilibili";
        if (string.Equals(source, "aggregate", StringComparison.OrdinalIgnoreCase)) return "aggregate";
        if (string.Equals(source, "origin", StringComparison.OrdinalIgnoreCase)) return "origin";
        // 旧版本默认为 dandanplay；新默认改为智能匹配，未知值按智能匹配处理
        return "auto";
    }
}

/// <summary>智能弹幕匹配顺序（B站 / 其他聚合 / 弹弹Play 三类来源的尝试先后），持久化于 playback.danmakuOrder。</summary>
public static class DanmakuSourceOrder
{
    public const string SettingKey = "playback.danmakuOrder";
    public const string DefaultOrder = "bilibili,aggregate,dandanplay";

    // 注意静态初始化顺序：DefaultLabel 依赖 Describe/Parse，必须声明在 Categories 等字段之后，
    // 否则类型初始化器会在 Categories 尚未赋值时抛 NullReferenceException，导致设置页无法打开。
    public static readonly string[] Categories = ["bilibili", "aggregate", "dandanplay"];
    public static readonly string[] CategoryLabels = ["哔哩哔哩", "其他聚合", "弹弹play"];

    /// <summary>六种全排列预设，供设置页下拉选择。</summary>
    public static readonly (string Order, string Label)[] Presets =
    [
        ("bilibili,aggregate,dandanplay", "哔哩哔哩 → 其他聚合 → 弹弹play（推荐）"),
        ("bilibili,dandanplay,aggregate", "哔哩哔哩 → 弹弹play → 其他聚合"),
        ("aggregate,bilibili,dandanplay", "其他聚合 → 哔哩哔哩 → 弹弹play"),
        ("aggregate,dandanplay,bilibili", "其他聚合 → 弹弹play → 哔哩哔哩"),
        ("dandanplay,bilibili,aggregate", "弹弹play → 哔哩哔哩 → 其他聚合"),
        ("dandanplay,aggregate,bilibili", "弹弹play → 其他聚合 → 哔哩哔哩")
    ];

    public static readonly string DefaultLabel = Describe(DefaultOrder);

    public static string LabelOf(string category) => Array.FindIndex(Categories, c => c == category) is var i && i >= 0
        ? CategoryLabels[i] : category;

    public static string Describe(string? order) => string.Join(" → ",
        Parse(order).Select(LabelOf));

    /// <summary>解析持久化顺序，补齐缺失类别并去重；无法识别时返回默认顺序。</summary>
    public static IReadOnlyList<string> Parse(string? value)
    {
        var result = new List<string>();
        if (!string.IsNullOrWhiteSpace(value))
        {
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = part.Trim().ToLowerInvariant();
                if (Categories.Contains(normalized) && !result.Contains(normalized)) result.Add(normalized);
            }
        }
        foreach (var category in Categories)
            if (!result.Contains(category)) result.Add(category);
        return result;
    }

    public static int IndexOfPreset(string? value)
    {
        var normalized = string.Join(',', Parse(value));
        return Array.FindIndex(Presets, preset => preset.Order == normalized);
    }

    private static readonly TimeSpan HedgeDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan TotalMatchBudget = TimeSpan.FromSeconds(8);

    internal static async Task<(IReadOnlyList<DanmakuEntry>? Comments, string Message)> MatchAsync(
        IReadOnlyList<string> order,
        Func<string, CancellationToken, Task<(IReadOnlyList<DanmakuEntry> Comments, string Summary)>> fetch,
        CancellationToken token)
    {
        var (comments, message, _) = await MatchDetailedAsync(order, fetch, token).ConfigureAwait(false);
        return (comments, message);
    }

    internal static Task<(IReadOnlyList<DanmakuEntry>? Comments, string Message, bool HadTransientFailure)> MatchDetailedAsync(
        IReadOnlyList<string> order,
        Func<string, CancellationToken, Task<(IReadOnlyList<DanmakuEntry> Comments, string Summary)>> fetch,
        CancellationToken token) => MatchWithinAsync(order,fetch,HedgeDelay,TotalMatchBudget,token);

    internal static async Task<(IReadOnlyList<DanmakuEntry>? Comments, string Message, bool HadTransientFailure)> MatchWithinAsync(
        IReadOnlyList<string> order,
        Func<string, CancellationToken, Task<(IReadOnlyList<DanmakuEntry> Comments, string Summary)>> fetch,
        TimeSpan hedgeDelay,TimeSpan budget,CancellationToken token)
    {
        if (order.Count == 0) return (null, "未配置可用的弹幕来源。", false);

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        budgetCts.CancelAfter(budget);
        var groupToken = budgetCts.Token;

        var tasks = new Task<(IReadOnlyList<DanmakuEntry>? Comments, string Summary, string Failure, bool Transient)?>[order.Count];

        Task<(IReadOnlyList<DanmakuEntry>? Comments, string Summary, string Failure, bool Transient)?> StartSource(int index)
        {
            if (tasks[index] is { } existing) return existing;
            var category = order[index];
            var label = LabelOf(category);
            tasks[index] = RunOneAsync(category, label, fetch, groupToken, token);
            return tasks[index]!;
        }

        var failures = new List<string>(order.Count);
        var hadTransient = false;

        var launched=0;
        for (var i=0; i<order.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (i>=launched && groupToken.IsCancellationRequested) { hadTransient=true; break; }
            var currentTask = StartSource(i);
            launched=Math.Max(launched,i+1);

            // Stagger all three categories while a preferred one is still
            // pending. Never postpone the final category until a timeout.
            while (launched<order.Count && !currentTask.IsCompleted && !groupToken.IsCancellationRequested)
            {
                var timer=Task.Delay(hedgeDelay,groupToken);
                await Task.WhenAny(currentTask,timer).ConfigureAwait(false);
                if (currentTask.IsCompleted || groupToken.IsCancellationRequested ||
                    tasks.Take(launched).Any(t=>t.IsCompletedSuccessfully && t.Result is { Comments.Count:>0 })) break;
                _=StartSource(launched++);
            }

            var outcome = await currentTask.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (outcome is { Comments.Count: > 0 } hit)
            {
                await budgetCts.CancelAsync().ConfigureAwait(false);
                return (hit.Comments, $"已智能匹配（{LabelOf(order[i])}）：{hit.Summary}", false);
            }
            if (outcome is { } miss)
            {
                if (miss.Transient) hadTransient = true;
                if (!string.IsNullOrEmpty(miss.Failure)) failures.Add(miss.Failure);
            }
        }

        token.ThrowIfCancellationRequested();
        return (null, "智能匹配未找到可用弹幕。 " + string.Join("；", failures), hadTransient);
    }

    private static async Task<(IReadOnlyList<DanmakuEntry>? Comments, string Summary, string Failure, bool Transient)?> RunOneAsync(
        string category,
        string label,
        Func<string, CancellationToken, Task<(IReadOnlyList<DanmakuEntry> Comments, string Summary)>> fetch,
        CancellationToken groupToken,
        CancellationToken callerToken)
    {
        try
        {
            groupToken.ThrowIfCancellationRequested();
            var (comments,summary) = await fetch(category,groupToken).WaitAsync(groupToken).ConfigureAwait(false);
            if (comments.Count > 0) return (comments, summary, string.Empty, false);
            return (null, string.Empty, $"{label}：没有可显示的弹幕", false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (null, string.Empty, $"{label}：响应超时", true);
        }
        catch (DanmakuNotMatchedException ex)
        {
            return (null, string.Empty, $"{label}：{ex.Message}", false);
        }
        catch (Exception ex)
        {
            return (null, string.Empty, $"{label}：{ex.Message}", true);
        }
    }
}

public sealed class DanmakuService(SourceHttpClient http)
{
    private const int MaxContentBytes = 8 * 1024 * 1024;
    internal const int MaxCommentCount = 30_000;
    private const int MaxRawParsedCount = 120_000;
    private const int MaxCommentLength = 100;

    public async Task<IReadOnlyList<DanmakuEntry>> LoadAsync(Uri uri, CancellationToken token)
    {
        byte[] bytes;
        if (uri.IsFile)
        {
            using var file = new FileStream(uri.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = file.Length;
            if (length > MaxContentBytes) throw new InvalidDataException("本地弹幕超过 8 MB。");
            bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        }
        else
        {
            try
            {
                bytes = (await http.GetBytesAsync(uri.AbsoluteUri, maxBytes: MaxContentBytes, cancellationToken: token).ConfigureAwait(false)).Content;
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("弹幕文件下载超时，请稍后重试。", ex);
            }
        }
        using var payload = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(payload, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var content = await reader.ReadToEndAsync(token).ConfigureAwait(false);
        return ParseContent(content, token);
    }

    public static DanmakuEntry[] ParseContent(string raw) => ParseContent(raw, CancellationToken.None);

    internal static DanmakuEntry[] ParseContent(string raw, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var content = raw.TrimStart('\uFEFF', '\r', '\n', ' ', '\t');
        var comments = new List<DanmakuEntry>();
        if (content.StartsWith('<'))
        {
            using var input = new StringReader(content);
            using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, CheckCharacters = false, MaxCharactersInDocument = MaxContentBytes });
            while (!xml.EOF && comments.Count < MaxRawParsedCount)
            {
                token.ThrowIfCancellationRequested();
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "d")
                {
                    var fields = (xml.GetAttribute("p") ?? "").Split(',');
                    Add(comments, fields.ElementAtOrDefault(0), xml.ReadElementContentAsString(),
                        fields.ElementAtOrDefault(3), fields.ElementAtOrDefault(1));
                }
                else if (!xml.Read()) break;
            }
        }
        else
        {
            using var json = JsonDocument.Parse(content);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
                root = root.TryGetProperty("comments", out var items) || root.TryGetProperty("data", out items) ? items : default;
            if (root.ValueKind != JsonValueKind.Array) throw new InvalidDataException("无法识别弹幕格式。");
            foreach (var item in root.EnumerateArray().Take(MaxRawParsedCount))
            {
                token.ThrowIfCancellationRequested();
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var pAttr = Read(item, "p");
                    var fields = pAttr.Length > 0 ? pAttr.Split(',') : [];
                    var time = Read(item, "time");
                    var text = Read(item, "text");
                    if (text.Length == 0) text = Read(item, "m");
                    if (text.Length == 0) text = Read(item, "content");
                    var mode = Read(item, "mode");
                    if (mode.Length == 0) mode = Read(item, "type");
                    if (mode.Length == 0) mode = fields.ElementAtOrDefault(1) ?? string.Empty;
                    // DanDanPlay JSON p format has 4 fields: "time,mode,color,userId" (color at index 2).
                    // Bilibili-like p format has 5-8 fields: "time,mode,size,color,..." (color at index 3).
                    var color = Read(item, "color");
                    if (color.Length == 0)
                        color = fields.Length >= 5 ? fields[3] : fields.ElementAtOrDefault(2) ?? string.Empty;
                    Add(comments, time.Length > 0 ? time : fields.ElementAtOrDefault(0), text, color, mode);
                }
                else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 5)
                    Add(comments, item[0].ToString(), item[4].ToString(), item[2].ToString(), item[1].ToString());
            }
        }
        return NormalizeAndDownsample(comments);
    }

    internal static DanmakuEntry[] NormalizeAndDownsample(List<DanmakuEntry> comments, int limit = MaxCommentCount)
    {
        if (comments.Count == 0) return [];
        comments.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
        if (comments.Count <= limit) return [.. comments];

        // Evenly stride across the sorted timeline so high-density shows keep coverage through the finale
        // instead of dropping the entire second half of an episode.
        var sampled = new DanmakuEntry[limit];
        var step = (double)(comments.Count - 1) / (limit - 1);
        for (var i = 0; i < limit; i++)
            sampled[i] = comments[(int)Math.Round(i * step)];
        return sampled;
    }

    private static string Read(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) ? value.ToString() : string.Empty;

    private static void Add(List<DanmakuEntry> target, string? time, string text, string? color, string? mode)
    {
        if (!double.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds < 0 || seconds > 24 * 60 * 60 || string.IsNullOrWhiteSpace(text)) return;

        if (!TryResolveModeAndText(mode, text, out var parsedMode, out var resolvedText,out var position))
            return;

        var clean = resolvedText.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return;
        var rgb = color?.StartsWith('#') == true
            ? (uint.TryParse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : 0xFFFFFF)
            : (uint.TryParse(color, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) ? dec : 0xFFFFFF);
        if (clean.Length > MaxCommentLength)
        {
            var length = char.IsSurrogatePair(clean, MaxCommentLength - 1) ? MaxCommentLength - 1 : MaxCommentLength;
            clean = clean[..length];
        }
        target.Add(new DanmakuEntry(seconds, clean, rgb & 0xFFFFFF, parsedMode,position));
    }

    private static bool TryResolveModeAndText(string? mode, string rawText, out DanmakuMode parsedMode, out string resolvedText,out PositionedComment? position)
    {
        position=null;
        parsedMode = DanmakuMode.Scroll;
        resolvedText = rawText;

        if (string.IsNullOrWhiteSpace(mode))
            return !LooksLikeRawSpecialScript(rawText);

        if (int.TryParse(mode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            switch (num)
            {
                case 4:
                    parsedMode = DanmakuMode.Bottom;
                    return true;
                case 5:
                    parsedMode = DanmakuMode.Top;
                    return true;
                case 6:
                    parsedMode = DanmakuMode.Reverse;
                    return true;
                case 7:
                    // Mode 7 (Bilibili advanced positioned danmaku) stores a JSON array whose index 4 is text.
                    // Decode bounded numeric fields only. Keep the label pinned if the coordinates cannot be used.
                    if (TryExtractMode7Text(rawText, out var extracted,out position))
                    {
                        parsedMode = position==null ? DanmakuMode.Top : DanmakuMode.Special;
                        resolvedText = extracted;
                        return true;
                    }
                    return false;
                case 8:
                case 9:
                    // Mode 8 (code danmaku) and mode 9 (BAS script) are executable payloads, never scroll raw source.
                    return false;
                default:
                    parsedMode = DanmakuMode.Scroll;
                    return !LooksLikeRawSpecialScript(rawText);
            }
        }

        if (mode.Equals("top", StringComparison.OrdinalIgnoreCase)) { parsedMode = DanmakuMode.Top; return true; }
        if (mode.Equals("bottom", StringComparison.OrdinalIgnoreCase)) { parsedMode = DanmakuMode.Bottom; return true; }
        if (mode.Equals("reverse", StringComparison.OrdinalIgnoreCase)) { parsedMode = DanmakuMode.Reverse; return true; }
        if (mode.Equals("code", StringComparison.OrdinalIgnoreCase) || mode.Equals("bas", StringComparison.OrdinalIgnoreCase))
            return false;
        return !LooksLikeRawSpecialScript(rawText);
    }

    private static bool TryExtractMode7Text(string rawText, out string extracted,out PositionedComment? position)
    {
        position=null;
        if (rawText.Length>8192) { extracted=string.Empty; return false; }
        extracted = string.Empty;
        var trimmed = rawText.Trim();
        if (trimmed.Length < 2) return false;
        if (trimmed[0] == '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed,new JsonDocumentOptions { MaxDepth=4 });
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 5 &&
                    doc.RootElement[4].ValueKind == JsonValueKind.String)
                {
                    var candidate = doc.RootElement[4].GetString()?.Trim() ?? string.Empty;
                    if (candidate.Length > 0 && !LooksLikeRawSpecialScript(candidate))
                    {
                        extracted = candidate;
                        position=PositionedComment.Parse(doc.RootElement);
                        return true;
                    }
                }
            }
            catch (JsonException) { }
            return false;
        }
        if (!LooksLikeRawSpecialScript(trimmed))
        {
            extracted = trimmed;
            return true;
        }
        return false;
    }

    private static bool LooksLikeRawSpecialScript(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith("def ", StringComparison.Ordinal) ||
            trimmed.StartsWith("set ", StringComparison.Ordinal) ||
            trimmed.StartsWith("let ", StringComparison.Ordinal) ||
            trimmed.StartsWith("function(", StringComparison.Ordinal) ||
            trimmed.StartsWith("$.", StringComparison.Ordinal))
            return true;
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') &&
            trimmed.Contains("\",\"", StringComparison.Ordinal) && trimmed.Length > 24)
            return true;
        return false;
    }
}
