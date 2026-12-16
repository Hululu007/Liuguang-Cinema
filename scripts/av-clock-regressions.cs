using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

internal static class SplitClockRegressions
{
    internal static async Task RunAsync(string mode, string profile, int seconds, bool memory, Action<bool,string> check)
    {
        if (profile is not ("steady" or "short" or "long" or "audio" or "early" or "jitter" or "outage") || seconds is < 20 or > 90)
            throw new ArgumentException("A 20–90 s isolated clock fixture is required.");
        var pause = mode is "proxy-pause" or "proxy-wake";
        bool compatible = mode is "proxy-compatible" or "proxy-wake", heal = mode == "proxy-recovery" || pause, reserve = mode == "proxy-reserve";
        if (compatible || heal || reserve)
        {
            if (memory || seconds < 35) throw new ArgumentException("Native output cases require at least 35 seconds.");
            Console.WriteLine($"System output experiment: {mode}");
            mode = "proxy";
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 115));
        var token = limit.Token;
        var source = $"http://127.0.0.1:41793/{profile}-{Guid.NewGuid().ToString("N")[..12]}/";
        using var dns = new DnsResolverService(new DatabaseService());
        using var proxy = new CloudMediaProxy(dns);
        if (mode == "proxy-hinted") proxy.SetAdaptiveProfile(16,2,3_250_000);
        string Track(string file)
        {
            if (mode is not ("proxy" or "proxy-hinted")) return source + file;
            var media = new CloudPlayResult(source + file, new Dictionary<string, string>(),
                file.EndsWith("mp4",StringComparison.Ordinal) ? "video/mp4" : "audio/mp4", Path.GetExtension(file))
                { UseBoundedRanges = true };
            return proxy.Register(media, null, CloudDriveService.ProxyRangeLimit(media), 2);
        }
        var dash = mode is "unified" or "proxy-dash";
        string[] audio = mode == "single" ? ["a192.m4a"] : ["a192.m4a","a128.m4a","a64.m4a"];
        var request = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "独立音轨时钟",
            Url = dash ? source + "main.mpd" : Track("video.mp4"),
            AudioTracks = dash ? [] : audio.Select(t=>new Uri(Track(t))).ToList(),
            SeekOnAudioTrackChange = !dash, MainVideoHeight = 1440 };
        if (mode == "proxy-dash")
        {
            using var client = new System.Net.Http.HttpClient();
            request.Url = proxy.Register(new CloudPlayResult(request.Url,new Dictionary<string,string>(),DashManifest.ContentType),
                null,3,2,await client.GetStringAsync(request.Url,token));
        }
        var pcm = new PlaybackStabilityRegressions.PcmMeter();
        using var player = pcm.CreatePlayer(memory);
        player.HardwareDecoding = false;
        player.NetworkCachingMs = reserve ? 9000 : 2500;
        if (compatible) player.AudioOutputMode = 1;
        PlaybackStabilityRegressions.ConfigureHeadlessVideo(player);
        if (!memory) player.SetVolume(0);
        var started = Stopwatch.StartNew();

        await player.PlayAsync(request,token);
        async Task<PlayerSnapshot> Wait(Func<PlayerSnapshot,bool> ready)
        {
            var tick = Stopwatch.StartNew();
            while (tick.ElapsedMilliseconds < 23000)
            {
                var snapshot = await player.ReadSnapshotAsync(token);
                if (mode == "proxy" && snapshot.LengthMs > 0)
                    proxy.GetPlaybackTelemetry(request.Url, snapshot.LengthMs);
                if (ready(snapshot)) return snapshot;
                if (snapshot.State == VLCState.Error) throw new IOException("Native playback failed.");
                await Task.Delay(80,token);
            }
            var last = player.LastSnapshot;
            throw new TimeoutException($"Clock did not reach expected state ({last.State}, {last.TimeMs}/{last.LengthMs}, audio={last.AudioTrack}, rate={last.Rate}).");
        }
        var initial = await Wait(s=>s.State == VLCState.Playing && s.AudioTrack >= 0 && s.TimeMs >= 400 && s.LengthMs > 100000);
        if (mode == "proxy")
        {
            var rate = proxy.GetPlaybackTelemetry(request.Url, initial.LengthMs).StreamBitrateBytesPerSec;
            check(rate is > 3_100_000 and < 3_400_000, "Selected video rate comes from the range size and duration");
        }
        using var observed = player.MediaPlayer.Media!;
        Console.WriteLine($"Begin {mode}/{profile}: {started.ElapsedMilliseconds} ms, {initial.AudioTracks.Count} options, {initial.TimeMs}/{initial.LengthMs}");
        var clock = Stopwatch.StartNew();
        long lastPosition = initial.TimeMs, lastTick = 0, maxGap = 0, previousFrames = pcm.Frames, maxPcmGap = 0, lastPcm = 0, report = 0;
        var frames = pcm.Frames;
        var tone = new PlaybackStabilityRegressions.PcmMeter.ToneMeter();
        if (memory) pcm.Tone = tone;
        var baseline = player.CaptureDiagnosticsSnapshot();
        var missing = 0;
        if (heal)
        {
            await ExerciseRecoveryAsync(player, request, seconds, token, check, pause);
            await player.StopAsync();
            return;
        }
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var s = await player.ReadSnapshotAsync(token);
            var tick = clock.ElapsedMilliseconds;
            if (s.State is VLCState.Ended or VLCState.Error || initial.MediaGeneration != s.MediaGeneration)
                throw new IOException("Unexpected input change or premature end.");
            maxGap = Math.Max(maxGap,tick-lastTick);
            maxPcmGap = Math.Max(maxPcmGap,tick-lastPcm);
            if (s.TimeMs > lastPosition) { lastTick = tick; lastPosition = s.TimeMs; }
            if (pcm.Frames > previousFrames) { lastPcm = tick; previousFrames = pcm.Frames; }
            if (s.AudioTrack < 0) missing++;
            if (tick >= report)
            {
                var d = player.CaptureDiagnosticsSnapshot();
                var telemetry = proxy.GetPlaybackTelemetry(request.Url, s.LengthMs);
                Console.WriteLine($"tick={tick} upstream={telemetry.BytesPerSecond:0} bitrate={telemetry.StreamBitrateBytesPerSec:0} ahead={telemetry.BufferedSeconds:0.00} position={s.TimeMs} pcm={pcm.Frames} played={observed.Statistics.PlayedAudioBuffers} dropped={d.AudioLateDrops} flush={d.AudioOutputFlushes} drift={d.AudioDriftCorrections} silence={d.AudioSilenceInserts} gap={maxGap} pcmGap={(memory ? maxPcmGap : 0)}");
                report += 5000;
            }
            await Task.Delay(90,token);
        }
        pcm.Tone = null;
        var diagnostic = player.CaptureDiagnosticsSnapshot();
        var stats = observed.Statistics;
        var drops = diagnostic.AudioLateDrops - baseline.AudioLateDrops;
        var flushes = diagnostic.AudioOutputFlushes - baseline.AudioOutputFlushes;
        var pcmMs = (pcm.Frames-frames)/48;
        Console.WriteLine(JsonSerializer.Serialize(new { mode,profile,memory,pcmMs,pcm.HasSignal,maxGap,maxPcmGap,missing,drops,flushes,
            diagnostic.AudioSilenceInserts,diagnostic.AudioDriftCorrections,stats.PlayedAudioBuffers,stats.LostAudioBuffers,stats.DecodedVideo,
            stats.DecodedAudio,stats.DisplayedPictures,stats.LostPictures,mediaMs = lastPosition - initial.TimeMs }));
        if (memory)
            Console.WriteLine(JsonSerializer.Serialize(new { tone.Periods, tone.Irregular, tone.Steps, tone.MaxSilence,
                tone.TimestampJumps, tone.LargestJumpUs }));
        var before = player.LastSnapshot.TimeMs;
        var stale = player.LastSnapshot;
        player.SetPause(true);
        check(await player.TryRepairAudioAsync(stale, request, AudioRepair.Reopen, token) == null,
            "A newer pause command vetoes an audio reopen");
        var paused = await Wait(s=>s.State == VLCState.Paused);
        await Task.Delay(1150,token);
        check(Math.Abs(player.MediaPlayer.Time-paused.TimeMs)<200,"Pause remains parked");
        player.SetPause(false);
        await Wait(s=>s.State == VLCState.Playing && s.TimeMs > before+500);
        stale = player.LastSnapshot;
        var ticket = player.Seek(72400);
        check(await player.TryRepairAudioAsync(stale, request, AudioRepair.Realign, token) == null,
            "A newer user seek vetoes an in-place audio repair");
        var landed = await Wait(s=>!s.PositionPending && s.SeekGeneration == ticket && Math.Abs(s.TimeMs-72400) < 2800);
        var after = pcm.Frames;
        await Wait(s=>s.TimeMs > landed.TimeMs+700 && s.AudioTrack>=0);
        check(!memory || pcm.Frames>after,"Audio resumes after manual seek");
        player.SetRate(3f);
        var fast = await Wait(s=>Math.Abs(s.Rate-3f)<.01f);
        var rateTimer = Stopwatch.StartNew();
        var fastEnd = await Wait(s=>s.TimeMs>fast.TimeMs+4900 && s.AudioTrack >= 0);
        Console.WriteLine($"3x progress={fastEnd.TimeMs-fast.TimeMs} ms elapsed={rateTimer.ElapsedMilliseconds} ms");
        check((fastEnd.TimeMs-fast.TimeMs) > rateTimer.ElapsedMilliseconds*2, "3x changes the native playback clock");
        player.SetRate(1f);
        await Wait(s=>Math.Abs(s.Rate-1f)<.01f);
        if (mode == "proxy" && profile == "steady")
        {
            var drag = await Wait(PlayerService.EligibleForAudioRepair);
            player.InvalidateAudioRepair();
            check(await player.TryRepairAudioAsync(drag, request, AudioRepair.Reopen, token) == null,
                "Dragging the seekbar vetoes pending audio repair before committing a seek");
            var adjust = await Wait(PlayerService.EligibleForAudioRepair);
            player.SetAudioDelayMs(35);
            check(await player.TryRepairAudioAsync(adjust, request, AudioRepair.Realign, token) == null,
                "A manual audio adjustment interrupts a scheduled clock repair");
            player.SetAudioDelayMs(0);
            var subtitle = new Uri(Path.Combine(AppPaths.Root, "clock-sidecar.srt"));
            await File.WriteAllTextAsync(subtitle.LocalPath,"1\n00:00:01,000 --> 00:02:05,500\nSignal\n",token);
            var beforeSidecar = await Wait(PlayerService.EligibleForAudioRepair);
            check(await player.AddSubtitleAsync(subtitle) &&
                await player.TryRepairAudioAsync(beforeSidecar, request, AudioRepair.Realign, token) == null,
                "An attached subtitle invalidates the queued clock action");
            var sync = await Wait(s=>PlayerService.EligibleForAudioRepair(s) && s.SubtitleTrack >= 0);
            var chosenTrack = sync.AudioTrack;
            var same = await player.TryRepairAudioAsync(sync, request, AudioRepair.Realign, token);
            var aligned = await Wait(s=>PlayerService.EligibleForAudioRepair(s) && s.TimeMs > sync.TimeMs + 800);
            check(ReferenceEquals(same,request) && aligned.MediaGeneration == sync.MediaGeneration &&
                aligned.AudioTrack == chosenTrack && aligned.TimeMs - sync.TimeMs < 3500,
                "Audio repair realigns the active split track at its actual position");
            var retry = await player.TryRepairAudioAsync(aligned, request, AudioRepair.Reopen, token);
            var reopened = await Wait(s=>PlayerService.EligibleForAudioRepair(s) && s.MediaGeneration > aligned.MediaGeneration &&
                s.TimeMs > aligned.TimeMs + 700);
            check(retry != null && retry.Url == request.Url && retry.AudioTracks.SequenceEqual(request.AudioTracks) &&
                reopened.AudioTrack == chosenTrack && reopened.TimeMs - aligned.TimeMs < 4000 &&
                reopened.MediaGeneration == aligned.MediaGeneration + 1, "Audio restart preserves tracks, address and position once");
            await Wait(s=>s.SubtitleTrack >= 0 && s.AudioTrack == chosenTrack);
            check(retry!.Subtitles.Contains(subtitle), "Audio recovery retains the active external subtitle");
            check(await player.TryRepairAudioAsync(aligned, request, AudioRepair.Reopen, token) == null,
                "An obsolete generation cannot reload a new input");
            var afterOpen = pcm.Frames;
            await Wait(s=>s.TimeMs>reopened.TimeMs+1000);
            check(!memory || pcm.Frames > afterOpen, "Audio is still decoded after the guarded reload");
            // A user decoder change shares the serialized reopen path but not the repair budget.
            // Exercise a real sidecar and nonzero delays. Superseded inputs must not touch the player.
            check(await player.TryChangeDecoderAsync(request, true, token) is null && !player.HardwareDecoding,
                "Decoder command for an obsolete source is ignored");
            player.SetAudioDelayMs(35);
            player.SetSubtitleDelayMs(-95);
            player.SetRate(1.5f);
            var running = await Wait(s => s.SubtitleTrack >= 0 && s.AudioTrack == chosenTrack && Math.Abs(s.Rate - 1.5) < .01);
            player.SetPause(true);
            var parked = await Wait(s => s.State == VLCState.Paused && !s.PositionPending);
            var liveTracks = await player.CaptureTrackSelectionAsync(token);
            check(liveTracks.Paused && liveTracks.AudioDelayUs == 35000 && liveTracks.SubtitleDelayUs == -95000 &&
                liveTracks.Audio is not null && liveTracks.Subtitle is not null, "Paused tracks and manual delays captured");
            var decoder = await player.TryChangeDecoderAsync(retry, true, token);
            check(decoder is not null && decoder.Url == retry.Url && decoder.Subtitles.Contains(subtitle) && player.HardwareDecoding,
                "User decoder switch reuses the media locator and attached subtitle");
            var held = await Wait(s => s.State == VLCState.Paused && s.MediaGeneration > running.MediaGeneration && !s.PositionPending);
            check(!held.IsPlaying && Math.Abs(held.TimeMs - parked.TimeMs) < 1300,
                "Changing the decoder preserves the paused playhead");
            player.SetPause(false);
            var advanced = await Wait(s => s.State == VLCState.Playing && s.AudioTrack == chosenTrack && s.SubtitleTrack >= 0 &&
                Math.Abs(s.Rate - 1.5) < .01 && s.TimeMs > held.TimeMs + 1500);
            var restored = await player.CaptureTrackSelectionAsync(token);
            check(restored.AudioDelayUs == 35000 && restored.SubtitleDelayUs == -95000 &&
                player.MediaPlayer.AudioDelay == 35000 && player.MediaPlayer.SpuDelay == -95000 &&
                restored.Audio?.Name == liveTracks.Audio?.Name && restored.Subtitle?.Name == liveTracks.Subtitle?.Name &&
                advanced.MediaGeneration == running.MediaGeneration + 1,
                "Reopened decoder restores track selection, 1.5x speed and both native delays");
        }
        await player.StopAsync();
        check(lastPosition-initial.TimeMs >= (seconds-(profile is "long" or "audio" or "early"?12:profile=="steady"?2:5))*1000L,"Clock progresses through the controlled source");
        check(stats.DecodedVideo>0 && stats.PlayedAudioBuffers>0 && missing==0,"Both streams decode without losing the selected audio track");
        if (memory)
        {
            check(pcm.HasSignal && Math.Abs(pcmMs-(lastPosition-initial.TimeMs))<1800,"PCM duration agrees with the clock");
            check(Math.Abs(tone.Periods - pcmMs * .375) < 8 && tone.MaxSilence < 480 &&
                tone.Irregular < 5 && tone.Steps < 5,"375 Hz audio cycles stay continuous");
        }
        check(drops<8 && flushes<3 && diagnostic.AudioSilenceInserts-baseline.AudioSilenceInserts<3,"No repeating late-buffer/flush/silence cycle");
    }

    private static async Task ExerciseRecoveryAsync(PlayerService player, PlaybackRequest input, int seconds,
        CancellationToken token, Action<bool,string> check, bool pause)
    {
        var policy = new AudioClockRecovery();
        var clock = Stopwatch.StartNew();
        var start = player.LastSnapshot;
        var tail = new Queue<(long time, PlayerSnapshot sample)>();
        int align = 0, reopens = 0, stale = 0;
        long next = 0, changed = 0;
        var paused = false;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var sample = await player.ReadSnapshotAsync(token);
            if (sample.State is VLCState.Ended or VLCState.Error)
                throw new IOException("Recovery lost the current video.");
            var tick = clock.ElapsedMilliseconds;
            if (pause && !paused && tick >= 6100 && PlayerService.EligibleForAudioRepair(sample))
            {
                player.SetPause(true);
                var parking = Stopwatch.StartNew();
                PlayerSnapshot parked;
                do
                {
                    await Task.Delay(45,token);
                    parked = await player.ReadSnapshotAsync(token);
                } while (parked.State != VLCState.Paused && parking.ElapsedMilliseconds < 7000);
                check(parked.State == VLCState.Paused, "Explicit pause before network jitter");
                var until = parking.ElapsedMilliseconds + 970;
                while (parking.ElapsedMilliseconds < until)
                {
                    await Task.Delay(135,token);
                    var hold = await player.ReadSnapshotAsync(token);
                    if (hold.State != VLCState.Paused || Math.Abs(hold.TimeMs - parked.TimeMs) > 200)
                        throw new IOException("An internal adjustment displaced the paused playhead.");
                    policy.Observe(clock.ElapsedMilliseconds, hold.AudioClock, false);
                }
                player.SetPause(false);
                Console.WriteLine($"native user pause at {parked.TimeMs} ms for {parking.ElapsedMilliseconds} ms");
                paused = true;
                continue;
            }
            var d = sample.AudioClock;
            var split = input.AudioTracks.Count > 0;
            var op = policy.Observe(tick, d,
                PlayerService.EligibleForAudioRepair(input) && PlayerService.EligibleForAudioRepair(sample), split);
            if (op == AudioRepair.Reopen && align == 0 && (!split || tick < 1000 ||
                d.Late < 24 || d.Flush < 12 || d.Drift < 8))
                throw new IOException("A direct reopen requires severe, sustained split-track faults.");
            if (tick >= next || op != AudioRepair.None)
            {
                Console.WriteLine($"native {tick} ms {sample.TimeMs}/{sample.LengthMs} track={sample.AudioTrack} lost={d.Late} flush={d.Flush} drift={d.Drift} buffer={sample.BufferingPercent} repair={op}");
                if (tick >= next) next += 5000;
            }
            if (op != AudioRepair.None)
            {
                var handled = await player.TryRepairAudioAsync(sample,input,op,token);
                policy.Complete(clock.ElapsedMilliseconds,op,handled != null);
                if (handled == null) stale++;
                else
                {
                    changed = clock.ElapsedMilliseconds;
                    input = handled;
                    if (op == AudioRepair.Realign) align++; else reopens++;
                }
            }
            while (tail.Count > 0 && tick - tail.Peek().time > 20_000) tail.Dequeue();
            tail.Enqueue((tick,sample));
            await Task.Delay(180,token);
        }
        var first = tail.Peek().sample;
        var end = tail.Last().sample;
        var late = end.AudioClock.Late - first.AudioClock.Late;
        var flush = end.AudioClock.Flush - first.AudioClock.Flush;
        Console.WriteLine($"native finished: align={align}, reopen={reopens}, vetoes={stale}, tailLost={late}, tailFlush={flush}, tailMs={end.TimeMs-first.TimeMs}");
        if (pause) check(paused,"The control path actually exercised pause and resume");
        check(align <= 1 && reopens <= 1 && stale <= 2, "Bounded repair on real output never loops");
        check(end.TimeMs-start.TimeMs > (seconds-15)*1000L && end.AudioTrack >= 0 && end.IsPlaying,
            "Video and selected audio still progress across jitter");
        check(clock.ElapsedMilliseconds - changed >= 20_000 && first.MediaGeneration == end.MediaGeneration &&
            end.TimeMs-first.TimeMs >= 17_000 && late is >= 0 and < 5 && flush is >= 0 and < 3,
            "Final 20 seconds stay clear of a native output reset loop");
    }
}
