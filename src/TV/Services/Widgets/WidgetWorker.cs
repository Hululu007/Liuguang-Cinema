using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Jint;

namespace TV.Services.Widgets;

internal static class WidgetWorker
{
    internal const string Argument = "--widget-data";

    // Only forward fixed status categories. Never put the request URI or response in a notice.
    internal static string? ResponseIssue(int code, string address) => code switch
    {
        401 when Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            uri is { Scheme: "https", IsDefaultPort: true, IdnHost: "api.themoviedb.org" } => "tmdb-auth",
        401 => "auth",
        403 => "forbidden",
        429 => "rate",
        >= 500 and < 600 => "upstream",
        _ => null
    };
    internal const int MaxSource = 512 * 1024;
    private const int MaxResult = 2 * 1024 * 1024;
    private static readonly SemaphoreSlim Slots = new(2, 2);
    private sealed record Job(string Source, string? Function, string Parameters, string Storage, int TimeoutSeconds, string? Proxy);

    // A fresh child per request. Do not send any script until the OS limit is in force.
    internal static async Task<JsonElement> EvaluateAsync(string source, string? function, string parameters, CancellationToken token,
        string storage = "[]", Action<string>? onStorage = null, int timeoutSeconds = 22, string? proxy = null)
    {
        if (Encoding.UTF8.GetByteCount(source) is 0 or > MaxSource || parameters.Length > 32768 || storage.Length > 32768)
            throw new InvalidDataException("组件脚本或参数大小超出限制。");
        await Slots.WaitAsync(token).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            limit.CancelAfter(TimeSpan.FromSeconds(function is null ? 8 : Math.Clamp(timeoutSeconds, 1, 22) + 3));
            var ct = limit.Token;
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TV.exe"))
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add(Argument);
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
                start.Environment[name] = Environment.GetEnvironmentVariable(name);
            using var job = WorkerJob.CreateLimitedJob();
            using var process = Process.Start(start) ?? throw new IOException("无法启动组件进程。");
            if (!WorkerJob.AssignProcessToJobObject(job, process.SafeHandle))
            {
                var error = Marshal.GetLastPInvokeError();
                if (!process.HasExited) process.Kill();
                throw new Win32Exception(error, "无法设置组件资源上限。");
            }
            using var abort = ct.Register(static value => ((IDisposable)value!).Dispose(), job);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Job(source, function, parameters, storage, timeoutSeconds, proxy));
            await process.StandardInput.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
            process.StandardInput.Close();
            var output = process.StandardOutput.BaseStream;
            var header = new byte[4];
            await output.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > MaxResult) throw new InvalidDataException("组件结果过大或格式无效。");
            var payload = new byte[length];
            await output.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException("组件没有正常完成。");
            var result = JsonSerializer.Deserialize<JsonElement>(payload);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("__failure", out var code))
                throw new InvalidDataException(code.GetString() switch
                {
                    "network" => "无法连接数据源，请检查网络或组件代理后重试。",
                    "policy" => "地址、重定向或响应大小超出组件网络限制。",
                    "proxy" => "无法使用代理，请检查组件网络设置或系统代理。",
                    "tls" => "无法建立安全连接，请检查证书或代理。",
                    "dns" => "数据源域名解析失败，请检查 DNS。",
                    "tmdb-auth" => "TMDB 未接受请求（401）。此数据源需要有效的 TMDB 授权。",
                    "auth" => "数据源要求授权（401），组件不会共享客户端登录状态。",
                    "forbidden" => "数据源拒绝了请求（403）。",
                    "rate" => "数据源请求过于频繁（429），请稍后重试。",
                    "upstream" => "数据源服务暂不可用，请稍后重试。",
                    "timeout" => "组件响应超时。",
                    "metadata" => "未找到有效的 WidgetMetadata 或数据源函数。预览期间不能联网。",
                    "result" => "数据源应返回媒体数组，结果不能超过 2 MB。",
                    _ => "组件执行失败，可能需要未支持的接口，或已超过资源限制。"
                });
            if (function is null) return result;
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("rows", out var rows) ||
                rows.ValueKind != JsonValueKind.Array || !result.TryGetProperty("storage", out var session) ||
                session.ValueKind != JsonValueKind.String || session.GetString() is not { Length: <= 32768 } next)
                throw new InvalidDataException("组件返回格式有误或临时存储超过 32K。");
            token.ThrowIfCancellationRequested();
            onStorage?.Invoke(next);
            return rows;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException && token.IsCancellationRequested)
        { throw new OperationCanceledException(token); }
        catch (Exception e) when (e is IOException or OperationCanceledException && limit.IsCancellationRequested)
        { throw new TimeoutException("组件响应超时。"); }
        catch (EndOfStreamException) { throw new InvalidDataException("组件进程提前退出，可能超时或超出内存限制。"); }
        finally { Slots.Release(); }
    }

    internal static int Run()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var failure = "metadata";
        string? requestIssue = null;
        try
        {
            using var buffer = new MemoryStream();
            var block = new byte[16384];
            int count;
            while ((count = input.Read(block)) > 0)
            {
                if (buffer.Length + count > 4 * 1024 * 1024) return 2;
                buffer.Write(block, 0, count);
            }
            var job = JsonSerializer.Deserialize<Job>(buffer.ToArray())!;
            if (Encoding.UTF8.GetByteCount(job.Source) > MaxSource) return 2;
            if (job.Function != null && job.Proxy != null)
            {
                failure = "proxy";
                WidgetNetwork.WorkerProxy = WidgetProxy.Decode(job.Proxy);
            }
            using var engine = new Engine(o =>
            {
                o.DisableStringCompilation().LimitMemory(64 * 1024 * 1024).MaxStatements(400000)
                    .LimitRecursion(80).TimeoutInterval(TimeSpan.FromSeconds(20)).CancellationToken(deadline.Token);
                o.Constraints.MaxArraySize = 100000;
                o.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(150);
            });
            int remaining = 12;
            bool running = false;
            string Request(string json)
            {
                requestIssue = null;
                if (!running || --remaining < 0 || json.Length > 100000) return "null";
                try
                {
                    var args = JsonSerializer.Deserialize<JsonElement>(json);
                    var address = args.GetProperty("url").GetString()!;
                    var body = args.TryGetProperty("body", out var payload) ? payload.GetString() : null;
                    args.TryGetProperty("headers", out var headers);
                    using var requestLimit = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    if (args.TryGetProperty("timeout", out var timeout) && timeout.ValueKind == JsonValueKind.Number &&
                        timeout.TryGetDouble(out var millis) && millis > 0)
                        requestLimit.CancelAfter((int)Math.Clamp(millis < 1000 ? millis * 1000 : millis, 1, 20000));
                    var base64 = args.TryGetProperty("base64", out var b) && b.ValueKind == JsonValueKind.True;
                    var redirects = !args.TryGetProperty("redirects", out var r) || r.ValueKind != JsonValueKind.False;
                    var response = WidgetNetwork.SendAsync(address, body, headers, MaxResult, requestLimit.Token, base64, redirects)
                        .GetAwaiter().GetResult();
                    requestIssue = ResponseIssue(response.Code, address);
                    var text = !base64 && args.TryGetProperty("decode", out var d) && d.ValueKind == JsonValueKind.True
                        ? PreserveJsonIds(response.Body) : response.Body;
                    return JsonSerializer.Serialize(new { statusCode = response.Code, text,
                        headers = response.Headers.ToDictionary(x => x.Key, x => string.Join(", ", x.Value)) });
                }
                catch (Exception ex)
                {
                    requestIssue = ex switch
                    {
                        OperationCanceledException => "timeout",
                        InvalidDataException => "policy",
                        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "tls",
                        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => "proxy",
                        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "dns",
                        _ => job.Proxy != null ? "proxy" : "network"
                    };
                    return "null";
                }
            }
            var nodes = new List<INode?>();
            string Dom(string json)
            {
                try
                {
                    var p = JsonSerializer.Deserialize<JsonElement>(json);
                    var key = p[0].GetString();
                    var param = p[2].GetString() ?? "";
                    if (key == "parse" && nodes.Count < 5000 && param.Length <= MaxResult)
                    {
                        nodes.Add(new HtmlParser().ParseDocument(param));
                        return JsonSerializer.Serialize(nodes.Count - 1);
                    }
                    var index = p[1].GetInt32();
                    var node = nodes[index];
                    if (node == null) return "null";
                    if (key == "remove")
                    {
                        nodes[index] = null;
                        return "true";
                    }
                if (node is IElement element && param.Length <= 512)
                {
                    if (key == "matches") return element.Matches(param) ? "true" : "false";
                    if (key == "detach")
                    {
                        element.Parent?.RemoveChild(element);
                        return "true";
                    }
                    if (key is "parent" or "next" or "prev" or "closest")
                    {
                        var other = key switch
                        {
                            "parent" => element.ParentElement,
                            "next" => element.NextElementSibling,
                            "prev" => element.PreviousElementSibling,
                            _ => element.Closest(param)
                        };
                        if (other is null || nodes.Count >= 5000) return "null";
                        nodes.Add(other);
                        return JsonSerializer.Serialize(nodes.Count - 1);
                    }
                }
                    if (key == "node" && node is IElement el)
                    {
                        var attributes = el.Attributes.Take(64).ToDictionary(a => a.Name, a => a.Value);
                        return JsonSerializer.Serialize(new
                        {
                            tag = el.LocalName, id = el.Id ?? "", className = el.ClassName ?? "", attributes
                        });
                    }
                    if (key == "select" && node is IParentNode parent && param.Length <= 512)
                    {
                        int start = nodes.Count;
                        nodes.AddRange(parent.QuerySelectorAll(param).Take(Math.Min(500, 5000 - start)));
                        return JsonSerializer.Serialize(Enumerable.Range(start, nodes.Count - start));
                    }
                    return JsonSerializer.Serialize(key switch
                    {
                        "text" => node.TextContent,
                        "attr" => (node as IElement)?.GetAttribute(param),
                        "html" => (node as IElement)?.InnerHtml,
                        "outer" => (node as IElement)?.OuterHtml,
                        _ => null
                    });
                }
                catch (Exception) { return "null"; }
            }
            // The only host capabilities accept and return primitives. Never expose CLR objects.
            engine.SetValue("__request", (Func<string, string>)Request);
            engine.SetValue("__dom", (Func<string, string>)Dom);
            engine.SetValue("__storage", job.Storage);
            engine.Execute(ReadBridge());
            engine.Execute(job.Source);
            string result;
            if (job.Function is null)
            {
                result = engine.Evaluate("__widgetBridge.info(typeof WidgetMetadata === 'undefined' ? module.exports.WidgetMetadata : WidgetMetadata)").AsString();
            }
            else
            {
                failure = "execution";
                running = true;
                deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(job.TimeoutSeconds, 1, 22)));
                engine.SetValue("__fn", job.Function).SetValue("__params", job.Parameters);
                result = engine.Evaluate("__widgetBridge.run(__fn, __params)").UnwrapIfPromise(deadline.Token).AsString();
                deadline.Token.ThrowIfCancellationRequested();
            }
            failure = "result";
            if (result.Length == 0 || Encoding.UTF8.GetByteCount(result) > MaxResult) throw new InvalidDataException();
            Send(result);
        }
        catch (Exception)
        {
            Send(JsonSerializer.Serialize(new { __failure = deadline.IsCancellationRequested ? "timeout" :
                failure == "execution" && requestIssue is not null ? requestIssue : failure }));
        }
        return 0;

        void Send(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> header = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
            output.Write(header);
            output.Write(bytes);
            output.Flush();
        }
    }

    // A JSON ID outside JavaScript's exact integer range must keep every digit.
    // Only rewrite numeric tokens, never digits inside URLs or quoted values.
    internal static string PreserveJsonIds(string text)
    {
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..]) return text;
        var utf8 = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(utf8);
        using var output = new MemoryStream();
        int last = 0;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.Number || reader.ValueSpan.Length < 16 ||
                    reader.ValueSpan.IndexOfAny((byte)'.', (byte)'E', (byte)'e') >= 0 ||
                    (reader.TryGetInt64(out var value) && value is >= -9007199254740991 and <= 9007199254740991)) continue;
                output.Write(utf8, last, (int)reader.TokenStartIndex - last);
                output.WriteByte((byte)'"');
                output.Write(reader.ValueSpan);
                output.WriteByte((byte)'"');
                last = (int)reader.BytesConsumed;
            }
        }
        catch (JsonException) { return text; }
        if (last == 0) return text;
        output.Write(utf8, last, utf8.Length - last);
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    private static string ReadBridge()
    {
        using var stream = typeof(WidgetWorker).Assembly.GetManifestResourceStream("TV.WidgetBridge.js")
            ?? throw new InvalidDataException("组件运行环境不完整。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
