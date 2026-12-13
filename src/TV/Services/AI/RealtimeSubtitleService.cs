using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace TV.Services.AI;

/// <summary>
/// Streams playback audio via WASAPI Process Loopback to DashScope qwen3-asr-flash-realtime WebSocket API
/// for low-latency live subtitles (with optional live translation via qwen-mt-flash / qwen-mt-plus).
/// </summary>
public sealed class RealtimeSubtitleService : IDisposable
{
    private readonly BailianSubtitleService _bailian;
    private readonly List<SubtitleCue> _recorded = [];
    private readonly object _recordSync = new();
    private CancellationTokenSource? _cts;
    private ClientWebSocket? _socket;
    private ProcessAudioLoopbackCapture? _capture;
    private Task? _runner;
    private Func<long>? _getMediaTimeMs;
    private long _currentTurnStartMs;
    private long _captionVersion;
    private readonly StringBuilder _partialTranscript = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _translateGate = new(2, 2);

    public RealtimeSubtitleService(BailianSubtitleService bailian)
    {
        _bailian = bailian;
    }

    public bool IsRunning => _runner is { IsCompleted: false };
    public event EventHandler<LiveCaptionUpdate>? CaptionUpdated;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string?>? SessionStopped;

    public IReadOnlyList<SubtitleCue> GetRecordedCues()
    {
        lock (_recordSync) return _recorded.ToArray();
    }

    public async Task StartAsync(Func<long> getMediaTimeMs, bool? translate = null, CancellationToken externalToken = default)
    {
        await _lifecycle.WaitAsync(externalToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            try { await StartCoreAsync(getMediaTimeMs, translate, externalToken).ConfigureAwait(false); }
            catch
            {
                await StopCoreAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StartCoreAsync(Func<long> getMediaTimeMs, bool? translate, CancellationToken externalToken)
    {
        var config = await _bailian.GetConfigAsync(externalToken).ConfigureAwait(false);
        if (translate is { } enabled) config = config with { RealtimeTranslate = enabled };
        if (!config.HasApiKey)
            throw new InvalidOperationException("尚未配置阿里云百炼 API Key，请前往“设置 → 弹幕与 AI”填入密钥。");

        lock (_recordSync) _recorded.Clear();
        _getMediaTimeMs = getMediaTimeMs;
        _currentTurnStartMs = Math.Max(0, getMediaTimeMs());

        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        var token = _cts.Token;

        var ws = new ClientWebSocket();
        _socket = ws;
        ws.Options.SetRequestHeader("Authorization", "Bearer " + config.ApiKey);
        ws.Options.SetRequestHeader("OpenAI-Beta", "realtime=v1");
        var endpoint = new Uri($"{config.WsBaseUrl}/api-ws/v1/realtime?model={AiSubtitleModels.Qwen3AsrFlashRealtime}");

        StatusChanged?.Invoke(this, "正在连接百炼实时字幕服务…");
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        await ws.ConnectAsync(endpoint, connectTimeout.Token).ConfigureAwait(false);

        // Configure Server VAD & PCM16 input format
        var sessionUpdate = new Dictionary<string, object>
        {
            ["type"] = "session.update",
            ["session"] = BuildSessionPayload(config)
        };
        await SendJsonAsync(ws, JsonSerializer.Serialize(sessionUpdate), connectTimeout.Token).ConfigureAwait(false);

        var audioChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _capture = new ProcessAudioLoopbackCapture(chunk => audioChannel.Writer.TryWrite(chunk));
        _capture.Start();

        StatusChanged?.Invoke(this, config.RealtimeTranslate ? "实时字幕 + 实时翻译已开启" : "实时字幕已开启（qwen3-asr-flash-realtime）");
        _runner = RunSessionAsync(ws, audioChannel.Reader, config, _cts, _capture);
    }

    private async Task RunSessionAsync(ClientWebSocket socket, ChannelReader<byte[]> audio, AiSubtitleConfig config,
        CancellationTokenSource lifetime, ProcessAudioLoopbackCapture capture)
    {
        var sender = SendAudioLoopAsync(socket, audio, lifetime.Token);
        var receiver = ReceiveLoopAsync(socket, config, lifetime.Token);
        string? stopReason = null;
        try
        {
            var finished = await Task.WhenAny(sender, receiver, capture.Completion).ConfigureAwait(false);
            if (!lifetime.IsCancellationRequested)
            {
                stopReason = ReferenceEquals(finished, capture.Completion)
                    ? "实时字幕音频采集已中断。"
                    : "实时字幕连接已断开。";
            }
        }
        finally
        {
            var unexpected = !lifetime.IsCancellationRequested;
            await lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "session ended", CancellationToken.None)
                        .WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (Exception ex) { Diagnostics.Log("实时字幕连接关闭失败: " + ex.GetType().Name); }
            try { await Task.WhenAll(sender, receiver).ConfigureAwait(false); }
            finally { capture.Dispose(); }
            if (unexpected)
                SessionStopped?.Invoke(this, stopReason);
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        Interlocked.Increment(ref _captionVersion);
        var cts = _cts;
        _cts = null;
        cts?.Cancel();

        var capture = _capture;
        _capture = null;
        capture?.Dispose();

        var task = _runner;
        _runner = null;
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false); }
            catch { }
        }

        var socket = _socket;
        _socket = null;
        if (socket is not null)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "stop", CancellationToken.None)
                        .WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
        }
        if (task is { IsCompleted: false } && cts is not null)
            _ = task.ContinueWith(completed => { _ = completed.Exception; cts.Dispose(); }, TaskScheduler.Default);
        else cts?.Dispose();
    }

    private static Dictionary<string, object> BuildSessionPayload(AiSubtitleConfig config)
    {
        var transcription = new Dictionary<string, object>
        {
            ["model"] = AiSubtitleModels.Qwen3AsrFlashRealtime
        };
        if (!string.Equals(config.SourceLanguage, "auto", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(config.SourceLanguage))
            transcription["language"] = config.SourceLanguage;

        return new Dictionary<string, object>
        {
            ["modalities"] = new[] { "text" },
            ["input_audio_format"] = "pcm16",
            ["sample_rate"] = 16000,
            ["input_audio_transcription"] = transcription,
            ["turn_detection"] = new Dictionary<string, object>
            {
                ["type"] = "server_vad",
                ["threshold"] = 0.4,
                ["silence_duration_ms"] = 450
            }
        };
    }

    private static async Task SendAudioLoopAsync(ClientWebSocket ws, ChannelReader<byte[]> reader, CancellationToken token)
    {
        try
        {
            await foreach (var pcm in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (ws.State != WebSocketState.Open) break;
                var json = JsonSerializer.Serialize(new
                {
                    type = "input_audio_buffer.append",
                    audio = Convert.ToBase64String(pcm)
                });
                await SendJsonAsync(ws, json, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diagnostics.Log($"Realtime ASR send loop ended: {ex.GetType().Name}"); }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, AiSubtitleConfig config, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (message.Length + result.Count > 1024 * 1024)
                        throw new InvalidDataException("实时字幕消息过大。");
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || message.Length == 0) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                await HandleServerEventAsync(text, config, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Diagnostics.Log($"Realtime ASR receive loop ended: {ex.GetType().Name} {ex.Message}");
            StatusChanged?.Invoke(this, "实时字幕连接已断开：" + ex.Message);
        }
        catch (Exception) { }
    }

    private async Task HandleServerEventAsync(string json, AiSubtitleConfig config, CancellationToken token)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? string.Empty : string.Empty;

            if (type == "input_audio_buffer.speech_started")
            {
                Interlocked.Increment(ref _captionVersion);
                _partialTranscript.Clear();
                _currentTurnStartMs = Math.Max(0, _getMediaTimeMs?.Invoke() ?? 0);
                return;
            }

            if (type is "conversation.item.input_audio_transcription.text" or "conversation.item.input_audio_transcription.delta")
            {
                var fragment = ReadTextField(root, "text", "stash", "delta");
                if (type.EndsWith(".delta", StringComparison.Ordinal)) _partialTranscript.Append(fragment);
                else _partialTranscript.Clear().Append(fragment);
                var partial = _partialTranscript.ToString();
                if (!string.IsNullOrWhiteSpace(partial))
                {
                    Interlocked.Increment(ref _captionVersion);
                    CaptionUpdated?.Invoke(this, new LiveCaptionUpdate(partial, null, IsFinal: false));
                }
                return;
            }

            if (type == "conversation.item.input_audio_transcription.completed")
            {
                var final = ReadTextField(root, "transcript", "text");
                _partialTranscript.Clear();
                if (string.IsNullOrWhiteSpace(final)) return;

                var startMs = _currentTurnStartMs;
                var endMs = Math.Max(startMs + 600, _getMediaTimeMs?.Invoke() ?? (startMs + 2000));
                _currentTurnStartMs = endMs;

                int cueIndex;
                lock (_recordSync)
                {
                    cueIndex = _recorded.Count;
                    _recorded.Add(new SubtitleCue(
                        TimeSpan.FromMilliseconds(startMs),
                        TimeSpan.FromMilliseconds(endMs),
                        final,
                        null));
                }

                var version = Interlocked.Increment(ref _captionVersion);
                CaptionUpdated?.Invoke(this, new LiveCaptionUpdate(final, null, IsFinal: true));
                if (config.RealtimeTranslate)
                {
                    // Offload HTTP translation so the WebSocket receive loop never stalls or shifts turn timestamps.
                    _ = TranslateCompletedCueAsync(cueIndex, startMs, endMs, final, config, version, token);
                }
                return;
            }

            if (type == "error")
            {
                var errMsg = root.TryGetProperty("error", out var err) && err.TryGetProperty("message", out var m)
                    ? m.GetString() ?? "服务端返回错误"
                    : "实时字幕服务端错误";
                StatusChanged?.Invoke(this, "实时字幕错误：" + errMsg);
            }
        }
        catch (JsonException) { }
    }

    private async Task TranslateCompletedCueAsync(int cueIndex, long startMs, long endMs, string final,
        AiSubtitleConfig config, long version, CancellationToken token)
    {
        var entered = false;
        try
        {
            await _translateGate.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            if (token.IsCancellationRequested) return;
            var translated = await _bailian.TranslateSingleLineAsync(final, config, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(translated)) return;
            lock (_recordSync)
            {
                if (cueIndex >= 0 && cueIndex < _recorded.Count &&
                    string.Equals(_recorded[cueIndex].Text, final, StringComparison.Ordinal))
                {
                    _recorded[cueIndex] = new SubtitleCue(
                        TimeSpan.FromMilliseconds(startMs),
                        TimeSpan.FromMilliseconds(endMs),
                        final,
                        translated);
                }
            }
            if (!token.IsCancellationRequested && version == Interlocked.Read(ref _captionVersion))
                CaptionUpdated?.Invoke(this, new LiveCaptionUpdate(final, translated, IsFinal: true));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Diagnostics.Log($"Realtime caption translation skipped: {ex.GetType().Name}");
        }
        finally
        {
            if (entered) _translateGate.Release();
        }
    }

    private static string ReadTextField(JsonElement root, params string[] names)
    {
        var sb = new StringBuilder();
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var val = prop.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    if (name == "transcript") return val.Trim();
                    sb.Append(val);
                }
            }
        }
        return sb.ToString().Trim();
    }

    private static Task SendJsonAsync(ClientWebSocket ws, string json, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token);
    }

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        var capture = Interlocked.Exchange(ref _capture, null);
        var socket = Interlocked.Exchange(ref _socket, null);
        var runner = Interlocked.Exchange(ref _runner, null);
        // Never block the UI thread synchronously for seconds during window teardown.
        _ = Task.Run(async () =>
        {
            try { capture?.Dispose(); } catch { }
            if (runner is not null)
            {
                try { await runner.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            try { socket?.Dispose(); } catch { }
            try { cts?.Dispose(); } catch { }
        });
    }
}
