using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Persistence;
using TV.Services.Playback;

internal static class PlaybackStabilityRegressions
{
#if !WINUI_PLAYBACK_QA
    // Explicit headless path. Count actual PCM frames and sample part of each buffer while
    // libvlc owns it. Never save audio, call out to the UI or throw on a native callback.
    internal sealed class PcmMeter
    {
        private long _frames;
        private int _signal;
        public long Frames => Interlocked.Read(ref _frames);
        public bool HasSignal => Volatile.Read(ref _signal) != 0;
        internal volatile ToneMeter? Tone;

        // The generated clock fixture is a 375 Hz sine at 48 kHz, exactly 128 samples per cycle.
        // With a hysteresis gate, count periods rather than zero-crossing noise from the AAC codec.
        // No allocations, file writes, or callbacks into player control on the decoding thread.
        internal sealed class ToneMeter
        {
            private long _frame, _previousCrossing, _expected;
            private int _last;
            private bool _negative;
            internal long Periods, Irregular, SilenceFrames, MaxSilence, Steps, TimestampJumps, LargestJumpUs;
            internal void Observe(IntPtr samples, uint count, long pts)
            {
                if (pts > 0 && _expected > 0) {
                    var delta = pts - _expected;
                    var gap = delta < 0 ? -delta : delta;
                    if (gap > 4000) TimestampJumps++;
                    if (gap > LargestJumpUs) LargestJumpUs = gap;
                }
                _expected = pts > 0 ? pts + (count * 1000000L + 24000L) / 48000 : 0;
                for (var i = 0; i < count && i < 480000; i++)
                {
                    var s = (int)System.Runtime.InteropServices.Marshal.ReadInt16(samples, i * 4);
                    if (_frame > 0 && Math.Abs(s - _last) > 1200) Steps++;
                    _last = s;
                    if (s is > -8 and < 8) {
                        SilenceFrames++;
                        if (SilenceFrames > MaxSilence) MaxSilence = SilenceFrames;
                    } else SilenceFrames = 0;
                    if (s < -96) _negative = true;
                    else if (s > 96 && _negative)
                    {
                        if (_previousCrossing > 0)
                        {
                            var period = _frame - _previousCrossing;
                            Periods++;
                            if (period is < 124 or > 132) Irregular++;
                        }
                        _previousCrossing = _frame;
                        _negative = false;
                    }
                    _frame++;
                }
            }
        }

        private void Accept(IntPtr data, IntPtr samples, uint count, long pts)
        {
            if (samples == IntPtr.Zero || count == 0) return;
            Tone?.Observe(samples,count,pts);
            if (!HasSignal)
            {
                for (int i = 0; i < Math.Min(count, 128u); i++)
                {
                    if (Math.Abs((int)System.Runtime.InteropServices.Marshal.ReadInt16(samples, i * 4)) <= 2) continue;
                    Volatile.Write(ref _signal, 1);
                    break;
                }
            }
            Interlocked.Add(ref _frames, count);
        }

        public PlayerService CreatePlayer(bool memory)
        {
            if (memory)
            {
                Console.WriteLine("Audio output: decoded PCM to memory (S16N stereo 48000Hz). No device output is tested.");
                return new PlayerService(Accept);
            }
            var player = new PlayerService();
            player.SetVolume(0);
            return player;
        }
    }

    internal static void ConfigureHeadlessVideo(PlayerService player)
    {
        // Dummy vout cannot provide the D3D11 device/output lifetime used by the real WinUI surface.
        // Software is the deterministic headless gate; hardware is an explicit driver diagnostic.
        var core = ((LibVLC Vlc, MediaPlayer Player))typeof(PlayerService)
            .GetMethod("CreateCore", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(player, new object[] { new[] { "--vout=dummy", "--stats" } })!;
        typeof(PlayerService).GetField("_libVLC", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, core.Vlc);
        typeof(PlayerService).GetField("_mediaPlayer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, core.Player);
    }

    internal static async Task CheckResamplingAsync(string directory, Action<bool, string> check)
    {
        // 44.1 kHz on input, 48 kHz at the isolated player sink. Confirm the actual
        // loaded VLC module too, so a missing or renamed plugin cannot silently fall back.
        const int rate = 44100;
        const int frames = 2 * rate;
        var path = Path.Combine(directory, "sample-clock.wav");
        using (var wave = new BinaryWriter(File.Create(path)))
        {
            wave.Write("RIFF"u8);
            wave.Write(36 + frames * 4);
            wave.Write("WAVEfmt "u8);
            wave.Write(16);
            wave.Write((short)1);
            wave.Write((short)2);
            wave.Write(rate);
            wave.Write(rate * 4);
            wave.Write((short)4);
            wave.Write((short)16);
            wave.Write("data"u8);
            wave.Write(frames * 4);
            for (int i = 0; i < frames; i++)
            {
                short sample = (short)(1000 * Math.Sin(2 * Math.PI * i * 440 / rate));
                wave.Write(sample);
                wave.Write(sample);
            }
        }
        var sink = new PcmMeter();
        using var player = sink.CreatePlayer(true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var speex = 0;
        player.LibVLC.Log += (_, log) =>
        {
            if (log.Message.Contains("using audio resampler module \"speex", StringComparison.Ordinal))
                Interlocked.Exchange(ref speex, 1);
        };
        player.MediaPlayer.EndReached += (_, _) => done.TrySetResult();
        await player.PlayAsync(new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Title = "PCM clock", IsMusic = true, Url = new Uri(path).AbsoluteUri
        }, deadline.Token);
        await done.Task.WaitAsync(deadline.Token);
        check(Volatile.Read(ref speex) == 1 && sink.HasSignal && Math.Abs(sink.Frames - 96000) <= 1,
            $"44.1 kHz stereo uses Speex for 48 kHz output ({sink.Frames} frames in two seconds)");
        await player.StopAsync();
    }

    internal static async Task RunAsync(string file, string output, int seconds, Action<bool, string> check, bool automaticQuality = false,
        bool hardwareDecoding = false, bool decodeToMemory = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds * 2 + 180));
        var token = deadline.Token;
        var metrics = new List<object>();
        var failedChecks = new List<string>();
        var finalCheck = check;
        check = (passed, label) =>
        {
            if (passed) finalCheck(true, label);
            else { failedChecks.Add(label); Console.WriteLine("FAIL " + label); }
        };
        var online = Uri.TryCreate(file, UriKind.Absolute, out var sourceUri) && sourceUri.Scheme is "http" or "https";
        using var services = online ? new AppServices(playerOnly: true) : null;
        using var origin = online ? null : new PacedMediaOrigin(file);
        using var dns = new DnsResolverService(new DatabaseService());
        using var proxy = new CloudMediaProxy(dns);
        var proxyUrl = proxy.Register(new CloudPlayResult(online ? file : origin!.Url, new Dictionary<string, string>(),
            online && file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp4")
            { UseBoundedRanges = true }, null, 3, 2);
        if (!online)
        {
            using var rangeClient = new System.Net.Http.HttpClient();
            var fileLength = new FileInfo(file).Length;
            foreach (var offset in new[] { 0L, fileLength / 2, Math.Max(0, fileLength - 65536) })
            {
                using var rangeRequest = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, proxyUrl);
                rangeRequest.Headers.UserAgent.ParseAdd(SeekThumbnailService.PreviewUserAgent);
                rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + 65535);
                using var rangeResponse = await rangeClient.SendAsync(rangeRequest, token);
                var actual = await rangeResponse.Content.ReadAsByteArrayAsync(token);
                var expected = new byte[65536];
                await using var sample = File.OpenRead(file);
                sample.Position = offset;
                sample.ReadExactly(expected);
                if (rangeResponse.StatusCode != HttpStatusCode.PartialContent || !actual.AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException($"Preview proxy returned non-byte-exact range at offset {offset}: status={rangeResponse.StatusCode}, length={actual.Length}");
            }
            Console.WriteLine("PASS Preview proxy bounded ranges are byte-exact against the source file");
        }
        foreach (var mode in online ? new[] { "online-direct", "online-resolved" } : new[] { "local", "paced-proxy" })
        {
            Console.WriteLine("## Playback and audio/video stability: " + mode);
            var pcm = new PcmMeter();
            using var player = pcm.CreatePlayer(decodeToMemory);
            player.HardwareDecoding = hardwareDecoding;
            Console.WriteLine("Decoder: " + (hardwareDecoding ? "hardware-preferred" : "software"));
            ConfigureHeadlessVideo(player);
            var faults = new ConcurrentQueue<string>();
            var timestampErrors = 0;
            var monitoring = false;
            player.LibVLC.Log += (_, log) =>
            {
                if (log.Message.Contains("Timestamp conversion failed", StringComparison.OrdinalIgnoreCase) ||
                    log.Message.Contains("Could not convert timestamp", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref timestampErrors);
                if (monitoring && IsFatalAudioFault(log.Module, log.Message)) faults.Enqueue(log.Message);
            };
            var request = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "Playback stress fixture", SiteKey = "qa-public-stream", VodId = file,
                Url = online ? file : mode == "local" ? new Uri(file).AbsoluteUri : proxyUrl };
            if (mode == "online-resolved")
            {
                var original = request.Copy();
                request = await services!.Playback.ResolveAsync(request, new QualityOption("自动", 0), _ => Task.FromResult(false), token);
                var quality = automaticQuality ? null : request.AvailableQualities?.Where(q => q.Height is > 0 and <= 1080).OrderByDescending(q => q.Height).FirstOrDefault();
                if (quality is not null)
                    request = await services.Playback.ResolveAsync(original, quality, _ => Task.FromResult(false), token);
                else if (!HlsManifest.IsPlaylist(file, null) && !DashManifest.IsPlaylist(file, null)) request.Url = proxyUrl;
                Console.WriteLine("Resolved quality: " + (quality?.Name ?? "automatic") + "; proxy=" + (new Uri(request.Url).IsLoopback));
            }
            var opened = Stopwatch.StartNew();
            await player.PlayAsync(request, token);
            async Task<PlayerSnapshot> WaitAsync(Func<PlayerSnapshot, bool> ready)
            {
                var wait = Stopwatch.StartNew();
                while (wait.Elapsed < TimeSpan.FromSeconds(35))
                {
                    var value = await player.ReadSnapshotAsync(token);
                    if (value.State == VLCState.Error) throw new IOException("Native playback entered Error.");
                    if (ready(value)) return value;
                    await Task.Delay(60, token);
                }
                throw new TimeoutException("Native player did not reach the requested state.");
            }
            var initial = await WaitAsync(s => s.State == VLCState.Playing && s.AudioTrack >= 0 && s.LengthMs > 10000 && s.TimeMs > 100);
            request.MainVideoHeight = initial.VideoFormat?.Height ?? 0;
            if (mode == "paced-proxy")
            {
                using var openClient = new System.Net.Http.HttpClient();
                using var openRequest = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, proxyUrl);
                openRequest.Headers.UserAgent.ParseAdd(SeekThumbnailService.PreviewUserAgent);
                openRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, null);
                using var openResponse = await openClient.SendAsync(openRequest, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, token);
                var actual = new byte[2 * 1024 * 1024];
                await using var responseStream = await openResponse.Content.ReadAsStreamAsync(token);
                await responseStream.ReadExactlyAsync(actual, token);
                var expected = new byte[actual.Length];
                await using var sample = File.OpenRead(file);
                await sample.ReadExactlyAsync(expected, token);
                if (openResponse.StatusCode != HttpStatusCode.PartialContent || !actual.AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("Preview proxy open-ended cached-prefix/tail response is not byte-exact.");
                Console.WriteLine("PASS Preview proxy open-ended cached-prefix/tail bytes are exact across a 2 MB read");
            }
            var startupMs = opened.ElapsedMilliseconds;
            monitoring = true;
            using var observed = player.MediaPlayer.Media!;
            var initialStats = observed.Statistics;
            var initialAudio = player.CaptureDiagnosticsSnapshot();
            check(initialStats.LostAudioBuffers == 0 && initialAudio.AudioLateDrops == 0,
                mode + " startup has no audio discards before continuous monitoring");
            check(initial.VideoFormat is not null && initial.AudioInfo.Length > 0, mode + " decodes both video and audio");
            using var thumbnails = new SeekThumbnailService();
            thumbnails.ActiveMainVideoHeight = request.MainVideoHeight;
            Console.WriteLine("## Seek thumbnail latency during playback (MainPlaybackActive=true): " + mode);
            var timings = new List<double>();
            var thumbnailWork = Task.Run(async () =>
            {
                thumbnails.MainPlaybackActive = true;
                var preparation = Stopwatch.StartNew();
                await thumbnails.PrepareAsync(request, initial.TimeMs, initial.LengthMs, token);
                Console.WriteLine("Preview playlist preparation ms: " + preparation.ElapsedMilliseconds);
                foreach (var fraction in new[] { 0.55, 0.15, 0.75, 0.35 })
                {
                    var at = (long)(initial.LengthMs * fraction);
                    var timer = Stopwatch.StartNew();
                    var frame = await thumbnails.CaptureAsync(request, at, initial.LengthMs, token);
                    timings.Add(timer.Elapsed.TotalMilliseconds);
                    if (frame is not null) WritePreviewBmp(frame, Path.Combine(output, $"preview-{mode}-{timings.Count}.bmp"));
                    check(frame is not null && HasVisiblePixels(frame), mode + " returns nonblank decoded pixels at " + at.ToString(CultureInfo.InvariantCulture) + "ms");
                    check(frame is not null && frame.TimestampMs >= at - 500 && frame.TimestampMs <= at + 2000,
                        mode + " playing-state thumbnail decodes within the precise target window at " + at.ToString(CultureInfo.InvariantCulture) + "ms");
                    timer.Restart();
                    var cached = await thumbnails.CaptureAsync(request, at, initial.LengthMs, token);
                    check(ReferenceEquals(frame, cached) && timer.ElapsedMilliseconds < 50, mode + " cached thumbnail returns within 50ms");
                }
            }, token);
            var watch = Stopwatch.StartNew();
            var clockAt = watch.ElapsedMilliseconds;
            var previous = initial.TimeMs;
            long maximumGap = 0;
            var baselineMode = mode is "local" or "online-direct";
            var total = baselineMode ? Math.Min(25, seconds / 3) : seconds;
            var nextSeek = baselineMode ? long.MaxValue : 15000L;
            var seeks = 0;
            var audioMissing = 0;
            var freezeReported = false;
            long maximumSeekSettleMs = 0;
            PlayerDiagnosticsSnapshot? continuousAudio = null;
            while (watch.Elapsed.TotalSeconds < total)
            {
                var sample = await player.ReadSnapshotAsync(token);
                if (sample.State == VLCState.Error || sample.MediaGeneration != initial.MediaGeneration)
                    throw new IOException(mode + " entered Error or unexpectedly reopened its media.");
                if (sample.State == VLCState.Ended || sample.TimeMs > initial.LengthMs - 2000 || watch.ElapsedMilliseconds >= nextSeek)
                {
                    continuousAudio ??= player.CaptureDiagnosticsSnapshot();
                    // Revisit the same session so short reproducible fixtures can soak beyond their duration.
                    var target = Math.Min(6000, initial.LengthMs / 4);
                    var seekTimer = Stopwatch.StartNew();
                    long generation = 0;
                    for (var i = 0; i < 8; i++) generation = player.Seek(i % 2 == 0 ? target + 3000 : target);
                    var landed = await WaitAsync(s => !s.PositionPending && s.SeekGeneration == generation && s.State == VLCState.Playing && Math.Abs(s.TimeMs - target) < 3000);
                    await WaitAsync(s => !s.PositionPending && s.SeekGeneration == generation && s.State == VLCState.Playing && s.TimeMs > landed.TimeMs + 150);
                    maximumSeekSettleMs = Math.Max(maximumSeekSettleMs, seekTimer.ElapsedMilliseconds);
                    seeks += 8;
                    nextSeek = watch.ElapsedMilliseconds + 15000;
                    previous = -1;
                    clockAt = watch.ElapsedMilliseconds;
                }
                else if (!sample.PositionPending && sample.State == VLCState.Playing)
                {
                    if (sample.AudioTrack < 0) audioMissing++;
                    if (sample.TimeMs > previous + 40) { previous = sample.TimeMs; clockAt = watch.ElapsedMilliseconds; freezeReported = false; }
                    maximumGap = Math.Max(maximumGap, watch.ElapsedMilliseconds - clockAt);
                    if (!freezeReported && watch.ElapsedMilliseconds - clockAt >= 1500)
                    {
                        freezeReported = true;
                        Console.WriteLine(JsonSerializer.Serialize(new { stalledAtSeconds = watch.Elapsed.TotalSeconds, sample.TimeMs,
                            nativeTimeMs = player.MediaPlayer.Time, sample.BufferingPercent, sample.AudioTrack,
                            telemetry = mode == "online-resolved" ? services!.Cloud.GetPlaybackTelemetry() : proxy.GetPlaybackTelemetry() }));
                    }
                }
                await Task.Delay(150, token);
            }
            await thumbnailWork;
            check(timings.Count > 0 && timings[0] <= 1000, mode + " prepared first hover finishes within 1 second");
            check(timings.Count == 4 && timings.All(value => value <= 1000), mode + " every uncached hover finishes within 1 second");
            check(player.LastSnapshot.MediaGeneration == initial.MediaGeneration, mode + " keeps its media session throughout the stress run");
            Console.WriteLine($"{mode} audioMissing={audioMissing}, faults={faults.Count}, maxGap={maximumGap}, thumbnails={JsonSerializer.Serialize(timings)}");
            check(audioMissing == 0 && faults.IsEmpty, mode + " has no missing audio track or fatal audio endpoint fault");
            check(maximumGap < 3000, mode + " playback clock never freezes for 3 seconds");
            check(maximumSeekSettleMs < 10000, mode + " seeks regain an advancing clock within 10 seconds");
            var beforeControls = observed.Statistics;
            check(timestampErrors == 0, mode + " rapid seeks produce no reference-clock conversion failures");
            continuousAudio ??= player.CaptureDiagnosticsSnapshot();
            var lateDrops = continuousAudio.AudioLateDrops - initialAudio.AudioLateDrops;
            var outputFlushes = continuousAudio.AudioOutputFlushes - initialAudio.AudioOutputFlushes;
            var silenceInserts = continuousAudio.AudioSilenceInserts - initialAudio.AudioSilenceInserts;
            check(lateDrops < 3 && outputFlushes < 2 && silenceInserts < 2,
                mode + " continuous playback avoids repeated audio drops, flushes and silence insertion before the first seek");
            player.SetPause(true);
            await WaitAsync(s => s.State == VLCState.Paused);
            var paused = player.MediaPlayer.Time;
            await Task.Delay(350, token);
            check(Math.Abs(player.MediaPlayer.Time - paused) < 150, mode + " pause holds its clock");
            player.SetRate(1.25f);
            player.SetPause(false);
            await WaitAsync(s => s.State == VLCState.Playing && Math.Abs(s.Rate - 1.25f) < 0.01f);
            player.SetRate(1);
            await WaitAsync(s => Math.Abs(s.Rate - 1) < 0.01f);
            var stats = observed.Statistics;
            uint liveWidth = 0, liveHeight = 0;
            player.MediaPlayer.Size(0, ref liveWidth, ref liveHeight);
            metrics.Add(new { mode, decodeToMemory, pcmFrames = pcm.Frames, pcm.HasSignal, startupMs, seconds = watch.Elapsed.TotalSeconds, seeks, maximumClockGapMs = maximumGap,
                missingAudioSamples = audioMissing, fatalAudioFaults = faults.Count, lateDrops, outputFlushes, silenceInserts, stats.DecodedAudio, stats.DecodedVideo,
                stats.PlayedAudioBuffers, stats.LostAudioBuffers, stats.DisplayedPictures, stats.LostPictures,
                beforeControlsLostAudio = beforeControls.LostAudioBuffers, beforeControlsLostPictures = beforeControls.LostPictures,
                initialLostAudio = initialStats.LostAudioBuffers, initialLostPictures = initialStats.LostPictures,
                thumbnailMs = timings, maximumSeekSettleMs, liveWidth, liveHeight, snapshotHeight = player.LastSnapshot.VideoFormat?.Height });
            Console.WriteLine(JsonSerializer.Serialize(metrics.Last()));
            if (decodeToMemory)
                check(pcm.Frames > 48000 * 5, mode + " delivered at least five seconds of actual PCM to the in-memory output");
            check(stats.DecodedAudio > 0 && stats.DecodedVideo > 0, mode + " native statistics confirm decoded audio and video frames");
            Console.WriteLine("## Resume and audio/video continuity: " + mode);
            var selection = await player.CaptureTrackSelectionAsync(token);
            Console.WriteLine("Resume phase: track selection captured");
            await player.StopAsync();
            Console.WriteLine("Resume phase: previous input stopped");
            request.StartPositionMs = initial.LengthMs / 3;
            request.KnownDurationMs = initial.LengthMs;
            var resumeTimer = Stopwatch.StartNew();
            Console.WriteLine("Resume phase: starting prepared request");
            await player.PlayAsync(request, selection with { Paused = false }, token);
            Console.WriteLine("Resume phase: play request accepted");
            var resumed = await WaitAsync(s => s.State == VLCState.Playing && !s.PositionPending &&
                s.AudioTrack >= 0 && s.TimeMs >= request.StartPositionMs + 1000 && s.TimeMs < request.StartPositionMs + 8000);
            check(resumed.AudioTrack >= 0 && resumed.TimeMs > request.StartPositionMs - 8000,
                mode + " resumes the requested timeline with its audio track available");
            using var resumedMedia = player.MediaPlayer.Media!;
            var resumeStats = resumedMedia.Statistics;
            check(resumeStats.PlayedAudioBuffers > 0 && resumeStats.LostAudioBuffers == 0 && timestampErrors == 0,
                mode + " resume advances with audio and no discarded preroll or invalid timestamps");
            metrics.Add(new { mode, resumeMs = resumeTimer.ElapsedMilliseconds, targetMs = request.StartPositionMs,
                actualMs = resumed.TimeMs, resumeStats.PlayedAudioBuffers, resumeStats.LostAudioBuffers, timestampErrors });
            await player.StopAsync();
        }
        Console.WriteLine("## Danmaku clock continuity at 240 Hz");
        var clock = new DanmakuClock();
        var epoch = Stopwatch.GetTimestamp();
        var rate = 1d;
        var media = 0d;
        var nextSample = 0d;
        var previousClock = 0d;
        var worstError = 0d;
        var resets = 0;
        for (var frame = 0; frame < 240 * 120; frame++)
        {
            var elapsed = frame / 240d;
            var stamp = epoch + (long)(elapsed * Stopwatch.Frequency);
            rate = elapsed < 40 ? 1 : elapsed < 80 ? 1.5 : 0.75;
            media += rate / 240;
            if (elapsed >= nextSample)
            {
                if (clock.Sync(media, stamp, rate, true, stamp)) resets++;
                nextSample = elapsed + (frame % 7 == 0 ? 0.40 : 0.15);
            }
            clock.Step(stamp);
            if (clock.Time < previousClock) throw new InvalidOperationException("Danmaku clock regressed.");
            worstError = Math.Max(worstError, Math.Abs(clock.Time - media));
            previousClock = clock.Time;
        }
        check(worstError < 0.6 && resets == 1, "240 Hz danmaku clock survives sparse observations and rate changes without resets or backward motion");
        metrics.Add(new { danmakuHz = 240, simulatedSeconds = 120, worstErrorSeconds = worstError, resets });
        await File.WriteAllTextAsync(Path.Combine(output, "playback-stress.json"), JsonSerializer.Serialize(metrics, new JsonSerializerOptions { WriteIndented = true }), token);
        finalCheck(failedChecks.Count == 0, failedChecks.Count == 0 ? "All playback stress gates passed" : string.Join("; ", failedChecks));
    }

    // The stress gate keeps watching for an endpoint that libvlc cannot recover from on its own. The app no
    // longer classifies these (its reactive strategies were removed in 2.1.8); the test keeps its own list.
    private static bool IsFatalAudioFault(string? module, string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (module is "mmdevice" or "wasapi")
            return message.Contains("device invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("stream invalidated", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_DEVICE_INVALIDATED", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_RESOURCES_INVALIDATED", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("AUDCLNT_E_SERVICE_NOT_RUNNING", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890004", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890026", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("0x88890010", StringComparison.OrdinalIgnoreCase);
        return module == "main" && (message.Contains("cannot open audio", StringComparison.OrdinalIgnoreCase) ||
                                    message.Contains("no suitable audio", StringComparison.OrdinalIgnoreCase) ||
                                    message.Contains("failed to create audio output", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasVisiblePixels(SeekThumbnail frame)
    {
        if (frame.Width != 288 || frame.Height != 162 || frame.Bgra.Length != 288 * 162 * 4) return false;
        uint? first = null;
        for (var offset = 0; offset < frame.Bgra.Length; offset += 1024)
        {
            var pixel = BitConverter.ToUInt32(frame.Bgra, offset);
            if (first.HasValue && pixel != first.Value) return true;
            first = pixel;
        }
        return false;
    }

    private static void WritePreviewBmp(SeekThumbnail frame, string path)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, false);
        writer.Write((ushort)0x4D42);
        writer.Write(54 + frame.Bgra.Length);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(frame.Width);
        writer.Write(-frame.Height);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(0);
        writer.Write(frame.Bgra.Length);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(0);
        writer.Write(0);
        writer.Write(frame.Bgra);
    }

#endif
    internal sealed class PacedMediaOrigin : IDisposable
    {
        private readonly string _file;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _loop;
        internal string Url { get; }
        private int _gone, _wrong;
        internal int GoneRequests => Volatile.Read(ref _gone);
        internal int WrongRequests => Volatile.Read(ref _wrong);
#if WINUI_PLAYBACK_QA
        private int _stalled, _target;
        internal bool StallInProgress => Volatile.Read(ref _stalled) == 1;
        internal bool TargetArrivedDuringStall => Volatile.Read(ref _target) == 1;
        internal bool SlowHls => _file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        // Exercise the real transport with a 200-second, closed, four-second TS
        // playlist. Never follow a URL, key declaration or path from the file.
        private async Task SendHlsAsync(string line, NetworkStream stream, CancellationToken token)
        {
            var parts = line.Split(' ');
            if (parts.Length < 2 || parts[0] is not ("GET" or "HEAD")) return;
            var path = parts[1];
            var head = parts[0] == "HEAD";
            if (path == "/index.m3u8")
            {
                var chunks = Enumerable.Range(0, 50).Select(i => $"#EXTINF:4.000000,\nchunk-{i:000}.ts\n");
                var text = "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
                    string.Concat(chunks) + "#EXT-X-ENDLIST\n";
                var bytes = Encoding.ASCII.GetBytes(text);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), token);
                if (!head) await stream.WriteAsync(bytes, token);
                return;
            }
            if (path.Length != "/chunk-000.ts".Length || !path.StartsWith("/chunk-", StringComparison.Ordinal) ||
                !path.EndsWith(".ts", StringComparison.Ordinal) ||
                !int.TryParse(path.AsSpan(7, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index is < 0 or >= 50) return;
            var file = new FileInfo(Path.Combine(Path.GetDirectoryName(_file)!, $"chunk-{index:000}.ts"));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is < 65536 or > 16 * 1024 * 1024) return;
            if (!head && index is 26 or 27 or 28 && StallInProgress) Interlocked.Exchange(ref _target, 1);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nContent-Length: {file.Length}\r\nConnection: close\r\n\r\n"), token);
            if (head) return;
            await using var source = file.OpenRead();
            if (index == 5)
            {
                var start = new byte[188 * 256];
                await source.ReadExactlyAsync(start, token);
                await stream.WriteAsync(start, token);
                Diagnostics.Log("QA stalled segment 5");
                Interlocked.Exchange(ref _stalled, 1);
                await Task.Delay(TimeSpan.FromSeconds(34), token);
                Interlocked.Exchange(ref _stalled, 2);
            }
            await source.CopyToAsync(stream, token);
        }
#endif
        internal PacedMediaOrigin(string file)
        {
            if (!File.Exists(file)) throw new FileNotFoundException("The paced media sample is missing.");
            _file = file;
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/sample.mp4";
#if WINUI_PLAYBACK_QA
            if (SlowHls) Url = new Uri(new Uri(Url), "index.m3u8").AbsoluteUri;
#endif
            _loop = Task.Run(AcceptAsync);
        }
        private async Task AcceptAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var connection = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                    _ = ServeAsync(connection);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
        private async Task ServeAsync(TcpClient connection)
        {
            try
            {
                using (connection)
                {
                    var token = _lifetime.Token;
                    var stream = connection.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
                    var request = await reader.ReadLineAsync(token) ?? "";
#if WINUI_PLAYBACK_QA
                    if (SlowHls)
                    {
                        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                        await SendHlsAsync(request, stream, token);
                        return;
                    }
#endif
                    var size = new FileInfo(_file).Length;
                    long from = 0, end = size - 1;
                    var partial = false;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                    {
                        if (!header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                        var value = header[13..].Trim();
                        if (value.Contains(',')) return;
                        var separator = value.IndexOf('-');
                        if (separator < 0) return;
                        if (separator == 0)
                        {
                            if (!long.TryParse(value.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0) return;
                            from = Math.Max(0, size - suffix);
                        }
                        else
                        {
                            if (!long.TryParse(value.AsSpan(0, separator), NumberStyles.Integer, CultureInfo.InvariantCulture, out from)) return;
                            if (separator + 1 < value.Length)
                            {
                                if (!long.TryParse(value.AsSpan(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestedEnd) || requestedEnd < 0) return;
                                end = Math.Min(end, requestedEnd);
                            }
                        }
                        partial = true;
                    }
                    if (request.StartsWith("GET /gone.mp4 ", StringComparison.Ordinal) ||
                        request.StartsWith("GET /wrong.mp4 ", StringComparison.Ordinal))
                    {
                        if (request.StartsWith("GET /wrong", StringComparison.Ordinal)) Interlocked.Increment(ref _wrong);
                        else Interlocked.Increment(ref _gone);
                        await stream.WriteAsync("HTTP/1.1 410 Gone\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                        return;
                    }
                    if (from >= size || end < from)
                    {
                        Diagnostics.Log($"QA 限速源非法 Range: {from}-{end}/{size}");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{size}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
                        return;
                    }
                    Diagnostics.Log($"QA 限速源 Range: {from}-{end}");
                    var range = partial ? $"Content-Range: bytes {from}-{end}/{size}\r\n" : "";
                    var head = $"HTTP/1.1 {(partial ? "206 Partial Content" : "200 OK")}\r\nContent-Type: video/mp4\r\nAccept-Ranges: bytes\r\n{range}Content-Length: {end - from + 1}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), token);
                    if (request.StartsWith("HEAD ", StringComparison.Ordinal)) return;
                    await using var file = File.OpenRead(_file);
                    file.Position = from;
                    var buffer = new byte[128 * 1024];
                    var chunks = 0;
                    while (file.Position <= end)
                    {
                        var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - file.Position + 1)), token);
                        if (read == 0) break;
                        await stream.WriteAsync(buffer.AsMemory(0, read), token);
                        await Task.Delay(++chunks % 64 == 0 ? 600 : 25, token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
        public void Dispose()
        {
            _lifetime.Cancel();
            _listener.Stop();
            try { _loop.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
