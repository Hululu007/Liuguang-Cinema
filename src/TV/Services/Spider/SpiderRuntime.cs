using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Spider;

public sealed class SpiderRuntime : IDisposable
{
    private sealed record PendingRequest(Process Process, TaskCompletionSource<JsonElement> Completion, TaskCompletionSource<bool> Prepared);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingRequest> _pending = new();
    private readonly ExternalSpiderPolicy _externalCode;
    private readonly bool _allowLoopbackForTests;
    private Process? _process;
    private bool _reportsPreparation;
    private long _requestId;
    private bool _disposed;
    private static string? _javaPath;

    public SpiderRuntime(DatabaseService database) : this(database, false) { }

    internal SpiderRuntime(DatabaseService database, bool allowLoopbackForTests)
    {
        _externalCode = new ExternalSpiderPolicy(database);
        _allowLoopbackForTests = allowLoopbackForTests;
    }

    public async Task<JsonElement> SendAsync(SourceSite site, string action, Dictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Catalog compatibility is optional; playback must never start or reuse the Java bridge.
        if (action.Equals("play", StringComparison.OrdinalIgnoreCase) || action.Equals("proxy", StringComparison.OrdinalIgnoreCase))
            throw new TV.Services.Vod.SiteUnavailableException("此播放请求尚未映射到 C#。", "csharp-playback-unavailable");
        var alias = SpiderCatalog.BuiltInAlias(site.Api, site.Ext);
        var jar = alias is null ? site.EffectiveJar : string.Empty;
        var externalAllowed = jar.Length > 0 &&
            ExternalSpiderPolicy.TryExecutableUri(jar.Split(';', 2)[0].Trim(), out _) &&
            await _externalCode.IsEnabledAsync(cancellationToken).ConfigureAwait(false);
        var request = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase)
        {
            ["api"] = alias ?? site.Api,
            ["key"] = site.Key,
            ["action"] = action,
            ["jar"] = externalAllowed ? jar : string.Empty,
            ["externalBlocked"] = !externalAllowed && jar.Length > 0,
            ["ext"] = site.Ext.ValueKind switch
            {
                JsonValueKind.String => site.Ext.GetString() ?? string.Empty,
                JsonValueKind.Object or JsonValueKind.Array => site.Ext.GetRawText(),
                _ => string.Empty
            }
        };
        var id = Interlocked.Increment(ref _requestId);
        request["requestId"] = id;
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Process process;
        bool reportsPreparation;
        (process, reportsPreparation) = await Task.Run(() =>
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                EnsureStarted();
                var started = _process!;
                _pending[id] = new PendingRequest(started, completion, prepared);
                return (started, _reportsPreparation);
            }
        }, cancellationToken).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var requestTimeout = TimeSpan.FromSeconds(Math.Clamp(site.Timeout, 5, 60));
        var phase = reportsPreparation ? "preparation" : "request";
        timeout.CancelAfter(reportsPreparation ? TimeSpan.FromMinutes(2) : requestTimeout);
        try
        {
            if (reportsPreparation) request["reportPreparation"] = true;
            var json = JsonSerializer.Serialize(request, JsonUtil.Options);
            await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            var restart = false;
            try
            {
                await process.StandardInput.WriteLineAsync(json.AsMemory(), timeout.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                restart = true;
                throw;
            }
            finally
            {
                _writeLock.Release();
                if (restart) Restart(process);
            }
            if (reportsPreparation)
            {
                var ready = await Task.WhenAny(completion.Task, prepared.Task).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (ReferenceEquals(ready, prepared.Task))
                {
                    phase = "request";
                    timeout.CancelAfter(requestTimeout);
                }
            }
            return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            var failure = new TimeoutException(phase == "preparation" ? "片源准备超时，请重试。" : "站点响应超时，请稍后重试。", error);
            failure.Data["adapterPhase"] = phase;
            throw failure;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Restart(process);
            throw;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private sealed class BoundedLineReader(StreamReader reader)
    {
        private readonly char[] _buffer = new char[8192];
        private readonly StringBuilder _line = new();
        private int _offset;
        private int _count;

        public async Task<string?> ReadLineAsync()
        {
            _line.Clear();
            while (true)
            {
                if (_offset >= _count)
                {
                    _count = await reader.ReadAsync(_buffer.AsMemory(0, _buffer.Length)).ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0) return _line.Length == 0 ? null : _line.ToString();
                }
                var start = _offset;
                while (_offset < _count && _buffer[_offset] != '\n') _offset++;
                if (_offset > start)
                {
                    _line.Append(_buffer, start, _offset - start);
                    if (_line.Length > 16 * 1024 * 1024) throw new InvalidDataException("爬虫响应超过大小限制。");
                }
                if (_offset < _count && _buffer[_offset] == '\n')
                {
                    _offset++;
                    if (_line.Length > 0 && _line[^1] == '\r') _line.Length--;
                    return _line.ToString();
                }
            }
        }
    }

    private async Task ReadResponsesAsync(Process process)
    {
        try
        {
            var lines = new BoundedLineReader(process.StandardOutput);
            while (await lines.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > 16 * 1024 * 1024) throw new InvalidDataException("爬虫响应超过大小限制。");
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("requestId", out var idElement)) continue;
                    long id;
                    if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out id)) { }
                    else if (idElement.ValueKind == JsonValueKind.String && long.TryParse(idElement.GetString(), out id)) { }
                    else continue;
                    if (!_pending.TryGetValue(id, out var pending) || !ReferenceEquals(pending.Process, process)) continue;
                    if (root.TryGetProperty("event", out var phaseEvent) && phaseEvent.ValueKind == JsonValueKind.String &&
                        phaseEvent.GetString() == "prepared")
                    {
                        pending.Prepared.TrySetResult(true);
                        continue;
                    }
                    if (!_pending.TryRemove(id, out _)) continue;
                    if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True)
                        pending.Completion.TrySetResult(root.TryGetProperty("data", out var data) ? data.Clone() : default);
                    else
                    {
                        var kind = root.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
                        var errorType = root.TryGetProperty("errorType", out var type) && type.ValueKind == JsonValueKind.String &&
                            System.Text.RegularExpressions.Regex.IsMatch(type.GetString()!, "^[A-Za-z][A-Za-z0-9_$]{0,79}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
                            ? type.GetString() : null;
                        var errorSymbol = root.TryGetProperty("errorSymbol", out var symbol) && symbol.ValueKind == JsonValueKind.String &&
                            System.Text.RegularExpressions.Regex.IsMatch(symbol.GetString()!, "^(android|androidx|dalvik|com|org|java|javax|kotlin|kotlinx|okio|okhttp3)[/.][A-Za-z0-9_$/.]{1,220}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
                            ? symbol.GetString() : null;
                        var errorMember = root.TryGetProperty("errorMember", out var member) && member.ValueKind == JsonValueKind.String && member.GetString() is { Length: <= 360 } memberText &&
                            System.Text.RegularExpressions.Regex.IsMatch(memberText,
                                @"^(?:[A-Za-z_$][A-Za-z0-9_.$\[\]]* )?(?:android|androidx|dalvik|com|org|java|javax|kotlin|kotlinx|okio|okhttp3)(?:\.[A-Za-z_$][A-Za-z0-9_$]*)+\.[A-Za-z_$<>][A-Za-z0-9_$<>]*(?:\((?:[A-Za-z_$][A-Za-z0-9_.$\[\]]*(?:, ?[A-Za-z_$][A-Za-z0-9_.$\[\]]*)*)?\))?$",
                                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) ? memberText : null;
                        var errorSite = root.TryGetProperty("errorSite", out var siteElement) && siteElement.ValueKind == JsonValueKind.String &&
                            siteElement.GetString() is { Length: <= 320 } siteText &&
                            Regex.IsMatch(siteText, @"^(?:com|org|tv)(?:\.[A-Za-z_$][A-Za-z0-9_$]*)+\.[A-Za-z_$<>][A-Za-z0-9_$<>]*(?::[0-9]{1,6})?$",
                                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) ? siteText : null;
                        Diagnostics.Log($"Spider error (req {id}): {kind ?? "adapter-error"} {errorType} {errorSymbol} {errorMember} {errorSite}");
                        Exception failure = kind switch
                        {
                            "adapter-error" when errorType == "IOException" && errorSite?.Split(':')[0] is
                                "com.github.catvod.spider.AppUn.init" or "com.github.catvod.spider.NiuLai.r" =>
                                new Vod.SiteUnavailableException("请稍后重试，并检查仓库资源是否可读。", "catalog-read-failed"),
                            "adapter-error" when errorType == "IllegalArgumentException" &&
                                errorSite?.Split(':')[0].EndsWith(".init", StringComparison.Ordinal) == true =>
                                new Vod.SiteUnavailableException("请更新仓库和对应适配包后重试，或切换其他站点。", "catalog-init-failed"),
                            "android-native-library" => new Vod.SiteUnavailableException("此站点依赖 Android 原生组件，当前桌面运行时无法执行。请切换站点，或使用站点提供的桌面接口。", "android-native-library"),
                            "native-crypto-unverified" => new Vod.SiteUnavailableException("当前站点调用了尚未移植或验证的原生解密函数。为避免返回错误内容，当前运行时不会执行该函数；请更新对应仓库与适配包，或切换站点。", "native-crypto-unverified"),
                            "external-code-disabled" => new Vod.SiteUnavailableException("此站点需要受信任的外部 Java 适配器。可在「设置 → 片源」查看外部适配器选项。", "external-code-disabled"),
                            "external-operation-blocked" => new Vod.SiteUnavailableException("此适配器尝试启动附加程序或加载本地原生库，已被桌面安全策略阻止。请使用对应的 C# 原生规则或更新适配包。", "external-operation-blocked"),
                            _ => new InvalidOperationException("站点适配器请求失败。")
                        };
                        if (errorType is not null) failure.Data["adapterErrorType"] = errorType;
                        if (errorSymbol is not null) failure.Data["adapterErrorSymbol"] = errorSymbol;
                        if (errorMember is not null) failure.Data["adapterErrorMember"] = errorMember;
                        if (errorSite is not null) failure.Data["adapterErrorSite"] = errorSite;
                        pending.Completion.TrySetException(failure);
                    }
                }
            }
            throw new InvalidOperationException("爬虫进程已退出。");
        }
        catch (Exception ex)
        {
            Restart(process);
            foreach (var pair in _pending.ToArray())
                if (ReferenceEquals(pair.Value.Process, process) && _pending.TryRemove(pair.Key, out var pending))
                    pending.Completion.TrySetException(new InvalidOperationException("爬虫进程连接中断，请重试。", ex));
        }
    }

    private void EnsureStarted()
    {
        if (_process is { HasExited: false }) return;
        _process?.Dispose();
        _process = null;
        AppPaths.EnsureCreated();
        var jar = FindJar();
        var executable = FindJava();
        if (JavaWindowsPaths.NeedsStaging(executable, jar))
            (executable, jar) = JavaWindowsPaths.Stage(executable, jar);
        _reportsPreparation = ReportsPreparation(jar);
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(jar)!
        };
        // Strip host-global JVM option overrides that could break the bundled Java 17 runtime on other PCs.
        start.Environment.Remove("_JAVA_OPTIONS");
        start.Environment.Remove("JAVA_TOOL_OPTIONS");
        start.Environment.Remove("JDK_JAVA_OPTIONS");
        var spiderDataDir = Path.Combine(AppPaths.Root, "spider");
        Directory.CreateDirectory(spiderDataDir);
        start.Environment["TV_SPIDER_DATA_DIR"] = spiderDataDir;
        start.Environment["TV_REPOSITORY_ROOT"] = AppPaths.LocalRepositories;
        if (_allowLoopbackForTests) start.ArgumentList.Add("-Dtv.engine.allowLoopbackHttp=true");
        foreach (var argument in new[] { "-Xms16m", "-Xmx512m", "-XX:MaxMetaspaceSize=256m", "-XX:+UseG1GC", "-XX:MaxGCPauseMillis=100", "-Dfile.encoding=UTF-8", "-jar", Path.GetFileName(jar) }) start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动爬虫运行时。");
        var stderrLogged = 0;
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not { Length: > 0 } error) return;
            if ((error.StartsWith("Error", StringComparison.Ordinal) ||
                 error.Contains("OutOfMemoryError", StringComparison.Ordinal) ||
                 error.Contains("Exception", StringComparison.Ordinal) ||
                 error.StartsWith("[Bridge]", StringComparison.Ordinal)) &&
                Interlocked.Increment(ref stderrLogged) <= 100)
            {
                Diagnostics.Log("Spider Java stderr: " + (error.Length > 240 ? error[..240] : error));
            }
        };
        process.BeginErrorReadLine();
        _process = process;
        _ = ReadResponsesAsync(process);
    }

    private const int MinJavaMajor = 17;

    private static bool ReportsPreparation(string jar)
    {
        try
        {
            using var archive = System.IO.Compression.ZipFile.OpenRead(jar);
            var entry = archive.GetEntry("META-INF/MANIFEST.MF");
            if (entry is null || entry.Length > 16 * 1024) return false;
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            while (reader.ReadLine() is { } line)
                if (line.Equals("TV-Bridge-Preparation: 1", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (IOException) { }
        catch (InvalidDataException) { }
        return false;
    }

    private static string FindJava()
    {
        if (_javaPath is not null && File.Exists(_javaPath)) return _javaPath;
        var candidates = new List<string>();
        var packaged = Path.Combine(AppContext.BaseDirectory, "runtime", "java", "bin", "java.exe");
        if (File.Exists(packaged))
        {
            if (JavaWindowsPaths.NeedsStaging(packaged, FindJar())) return packaged;
            candidates.Add(packaged);
        }
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var fromHome = Path.Combine(javaHome, "bin", "java.exe");
            if (File.Exists(fromHome)) candidates.Add(fromHome);
        }
        var jdks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jdks");
        if (Directory.Exists(jdks)) candidates.AddRange(Directory.GetDirectories(jdks).Select(dir => Path.Combine(dir, "bin", "java.exe")).Where(File.Exists));
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            foreach (var vendor in new[] { "Microsoft", "Eclipse Adoptium", "Java" })
            {
                var vendorDir = Path.Combine(programFiles, vendor);
                if (Directory.Exists(vendorDir))
                    candidates.AddRange(Directory.GetDirectories(vendorDir).Select(dir => Path.Combine(dir, "bin", "java.exe")).Where(File.Exists));
            }
        }
        candidates.Add("java");

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var major = ProbeJavaMajor(candidate);
            if (major >= MinJavaMajor)
            {
                Diagnostics.Log($"Spider java: {candidate} (major {major})");
                return _javaPath = candidate;
            }
        }
        throw new Vod.SiteUnavailableException("请使用带 Java 运行时的流光影院完整安装包，或安装 Java 17 及以上版本后重试。", "runtime-missing");
    }

    private static int ProbeJavaMajor(string javaExe)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = javaExe,
                Arguments = "-version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            start.Environment.Remove("_JAVA_OPTIONS");
            start.Environment.Remove("JAVA_TOOL_OPTIONS");
            start.Environment.Remove("JDK_JAVA_OPTIONS");
            using var process = Process.Start(start);
            if (process is null) return -1;
            var errTask = process.StandardError.ReadToEndAsync();
            var outTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(3000)) { try { process.Kill(); } catch { } }
            Task.WhenAll(errTask, outTask).GetAwaiter().GetResult();
            var text = errTask.Result + outTask.Result;
            var match = Regex.Match(text, "version \"(\\d+)(?:\\.(\\d+))?");
            if (!match.Success) return -1;
            var major = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (major == 1 && match.Groups[2].Success) major = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            return major;
        }
        catch { return -1; }
    }

    private static string FindJar()
    {
        var packaged = Path.Combine(AppContext.BaseDirectory, "runtime", "catvod-engine.jar");
        if (File.Exists(packaged)) return packaged;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 10; depth++, directory = directory.Parent!)
        {
            var candidate = Path.Combine(directory.FullName, "engine", "catvod", "target", "catvod-engine-1.0.0.jar");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("找不到 CatVod 运行时 JAR。", packaged);
    }

    private void Restart(Process? expected = null)
    {
        _writeLock.Wait();
        try
        {
            lock (_sync)
            {
                if (expected is not null && !ReferenceEquals(_process, expected)) return;
                try { if (_process is { HasExited: false }) _process.Kill(true); } catch { }
                _process?.Dispose();
                _process = null;
            }
        }
        finally { _writeLock.Release(); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            Restart();
        }
        foreach (var pair in _pending.ToArray())
            if (_pending.TryRemove(pair.Key, out var pending)) pending.Completion.TrySetException(new ObjectDisposedException(nameof(SpiderRuntime)));
    }
}
