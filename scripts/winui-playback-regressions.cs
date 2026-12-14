// Compiled only for -p:WinUIPlaybackQA=true. Requires a disposable fixture profile.
using System.Diagnostics;
using System.Text.Json;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services;
using TV.Services.Persistence;
using TV.Services.Playback;
using TV.Views;

namespace TV
{

// Applies only to the marked, isolated QA build. The production window
// always opens the user's selected device through the normal player.
internal static class WindowPlaybackAudio
{
    internal static bool ToMemory { get; } = Environment.GetEnvironmentVariable("TV_QA_PCM") == "1" &&
        Environment.GetEnvironmentVariable("TV_QA_SITE") == "CloudFixture" &&
        Environment.GetEnvironmentVariable("TV_QA_EXPECT_UNAVAILABLE") != "1" &&
        Environment.GetEnvironmentVariable("TV_DATA_ROOT") is { Length: > 0 } root &&
        File.Exists(Path.Combine(root, "winui-qa.fixture"));
    internal static Action<ReadOnlySpan<short>>? Read;
    internal static PlayerService CreatePlayer() => ToMemory ? new PlayerService(Receive) : new PlayerService();

    private static unsafe void Receive(IntPtr data, IntPtr samples, uint count, long pts)
    {
        if (samples == IntPtr.Zero || count is 0 or > 480000) return;
        try { Volatile.Read(ref Read)?.Invoke(new ReadOnlySpan<short>(samples.ToPointer(), (int)count * 2)); }
        catch (Exception ex) { Diagnostics.Log("QA PCM reader " + ex.GetType().Name); }
    }
}

public sealed partial class MainWindow
{
    private async Task CheckDesktopLifecycleAsync(string root)
    {
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        try
        {
            await Task.Delay(1200);
            foreach (var tag in new[] { "live", "library", "cloud", "cast", "widgets", "search", "settings",
                                       "vod", "library", "cloud", "widgets", "vod" })
            {
                if (_closing) throw new OperationCanceledException();
                var watch = Stopwatch.StartNew();
                await NavigateAsync(tag, false);
                await Task.Delay(340);
                if (_currentTag != tag || ContentFrame.Content is not Microsoft.UI.Xaml.FrameworkElement { IsLoaded: true } view ||
                    view.ActualWidth < 300 || view.ActualHeight < 150)
                    throw new InvalidOperationException(tag);
                Write(new { tag, page = view.GetType().Name, view.ActualWidth, view.ActualHeight, elapsed = watch.ElapsedMilliseconds });
            }
            Write(new { completed = true });
        }
        catch (Exception ex) { Write(new { error = ex.GetType().Name, _currentTag }); }
        finally { if (!_closing) await ShutdownAsync(); }
    }

    private async Task ExerciseWindowPlaybackAsync()
    {
        var root = Environment.GetEnvironmentVariable("TV_DATA_ROOT");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "winui-qa.fixture"))) return;
        var key = Environment.GetEnvironmentVariable("TV_QA_SITE");
        if (key == "DesktopLayout")
        {
            await CheckDesktopLayoutAsync(root);
            return;
        }
        if (key == "DesktopRoundTrip")
        {
            await CheckDesktopLifecycleAsync(root);
            return;
        }
        var outputLoss = Environment.GetEnvironmentVariable("TV_QA_EXPECT_UNAVAILABLE") == "1" && key == "CloudFixture";
        var playerLayout = Environment.GetEnvironmentVariable("TV_QA_PLAYER_LAYOUT") == "1" && key == "CloudFixture" && WindowPlaybackAudio.ToMemory;
        var lineRecovery = Environment.GetEnvironmentVariable("TV_QA_LINE_RECOVERY") == "1" && key == "CloudFixture" && WindowPlaybackAudio.ToMemory;
        var id = key switch { "Qmdj" => "29027", "AiGua" => "2@185233", "Aiyf" => "33763_0,1,6,52", "CloudFixture" => "qa-range", _ => null };
        if (id is null) return;
        var software = Environment.GetEnvironmentVariable("TV_QA_MODE") == "software";
        var longPause = Environment.GetEnvironmentVariable("TV_QA_LONG_PAUSE") == "1";
        var hover = Environment.GetEnvironmentVariable("TV_QA_HOVER") == "1";
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        var observe = key == "CloudFixture" && int.TryParse(Environment.GetEnvironmentVariable("TV_QA_STEADY"),
            out var seconds) && seconds is >= 12 and <= 120 ? seconds : 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100 + observe));
        var token = limit.Token;
        var clock = Stopwatch.StartNew();
        var services = App.Services;
        try
        {
            var memory = WindowPlaybackAudio.ToMemory;
            Write(new { key, software, App.PlayerOnly, processors = Environment.ProcessorCount, memory });
            await services.Database.InitializeAsync();
            await services.Database.SetSettingAsync("playback.hardware", software ? "false" : "true", token);
            var cloud = key == "CloudFixture";
            var measureAudio = !outputLoss && (cloud || longPause || hover);
            await services.Database.SetSettingAsync("playback.volume", measureAudio ? "35" : "0", token);
            using var origin = cloud ? new PlaybackStabilityRegressions.PacedMediaOrigin(
                Environment.GetEnvironmentVariable("TV_QA_MEDIA") ?? throw new InvalidOperationException()) : null;
            long lastSignal = 0, resume = 0, firstSignal = 0;
            int audioChunks = 0;
            int measuring = 0, quietSamples = 0, longestQuiet = 0;
            var samplesPerMs = memory ? 96 : 16;
            long signalFrames = 0;
            void ReadAudio(ReadOnlySpan<short> samples)
            {
                Interlocked.Increment(ref audioChunks);
                if (Volatile.Read(ref measuring) != 0)
                {
                    foreach (var value in samples)
                    {
                        quietSamples = Math.Abs((int)value) <= 2 ? quietSamples + 1 : 0;
                        if (quietSamples > longestQuiet) Volatile.Write(ref longestQuiet, quietSamples);
                    }
                }
                for (var i = 0; i < samples.Length; i++)
                {
                    if (Math.Abs((int)samples[i]) <= 2) continue;
                    // Timestamp the sample inside the 100 ms, 16 kHz mono buffer.
                    Interlocked.Add(ref signalFrames, samples.Length / (memory ? 2 : 1));
                    var at = clock.ElapsedMilliseconds - (samples.Length - i) / samplesPerMs;
                    Interlocked.Exchange(ref lastSignal, at);
                    var start = Volatile.Read(ref resume);
                    if (start > 0 && at >= start) Interlocked.CompareExchange(ref firstSignal, at, 0);
                    break;
                }
            }
            if (memory) WindowPlaybackAudio.Read = ReadAudio;
            using var capture = measureAudio && !memory ? new Services.AI.ProcessAudioLoopbackCapture(bytes =>
                ReadAudio(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(bytes)), processOnly: true) : null;
            if (origin is not null)
            {
                var url = services.Cloud.ProxyMedia(new CloudPlayResult(origin.Url, new Dictionary<string, string>(), "video/mp4")
                    { UseBoundedRanges = true });
                var request = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "QA Range", Url = url,
                    SiteKey = "CloudFixture", VodId = id };
                if (playerLayout)
                {
                    request.Title = "沿着海岸向北 · 极光与星空的漫长冬夜（第 42 集）";
                    request.Lines = [new() { Name = "原画", Episodes = Enumerable.Range(1, 122)
                        .Select(i => new Episode { Name = $"第{i:D3}集", Url = url }).ToList() }];
                    request.EpisodeIndex = 41;
                }
                if (lineRecovery)
                {
                    string Register(string path) => services.Cloud.ProxyMedia(new CloudPlayResult(
                        new Uri(new Uri(origin.Url), path).AbsoluteUri, new Dictionary<string, string>(), "video/mp4")
                        { UseBoundedRanges = true });
                    var gone = Register("gone.mp4");
                    var wrong = Register("wrong.mp4");
                    request.Item = new VodItem { Name = request.Title, Id = id, SiteName = "本地样本", SiteKey = request.SiteKey };
                    request.Url = gone;
                    request.Lines =
                    [
                        new() { Name = "失效", Episodes = [new() { Name = "第2集", Url = gone }] },
                        new() { Name = "花絮", Episodes = [new() { Name = "第2集", Url = wrong }] },
                        new() { Name = "缺集", Episodes = [new() { Name = "第1集", Url = wrong }] },
                        new() { Name = "备用", Episodes = [new() { Name = "第1集", Url = wrong }, new() { Name = "第2集", Url = url }] }
                    ];
                    request.StartPositionMs = 42000;
                    request.PreserveRequestedPosition = true;
                    request.KnownDurationMs = 200000;
                    await services.Database.SetSettingAsync("playback.autoSwitchLine", "true", token);
                }
                ViewModel.Play(request);
            }
            else
            {
                var config = await services.Config.LoadAsync();
                var site = config.Sites.Single(x => x.Key == key);
                await services.Vod.GetHomeAsync(site, token);
                var item = await services.Vod.GetDetailAsync(site, id, token);
                var lines = PlaybackParsing.ParseLines(item).ToList();
                var line = lines.First(x => x.Episodes.Count > 0);
                ViewModel.Play(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, Title = item.Name, Url = line.Episodes[0].Url, SiteKey = site.Key,
                    VodId = id, Item = item, Lines = lines, LineIndex = lines.IndexOf(line), EpisodeIndex = 0,
                    Headers = site.GetHeaders().ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase)
                });
            }
            var player = services.Player;
            var vm = ViewModel.Player;
            async Task WaitFor(Func<PlayerSnapshot, bool> ready, int maximumMs)
            {
                var start = clock.ElapsedMilliseconds;
                while (!ready(player.LastSnapshot))
                {
                    if (_closing || clock.ElapsedMilliseconds - start > maximumMs)
                        throw new TimeoutException("Playback did not settle");
                    await Task.Delay(60, token);
                }
            }
            void Sample(string phase)
            {
                var snap = player.LastSnapshot;
                var diag = player.CaptureDiagnosticsSnapshot();
                using var media = player.MediaPlayer.Media!;
                var stats = media.Statistics;
                Write(new { phase, elapsed = clock.ElapsedMilliseconds, winui = ContentFrame.Content is PlayerPage,
                    state = snap.State.ToString(), vm.IsPlaying, vm.PositionMs,
                    snap.TimeMs, snap.LengthMs, snap.SeekGeneration, snap.PositionPending, snap.AudioTrack,
                    diag.HardwareDecoding, diag.HardwareDecoderUnavailable, diag.AudioLateDrops,
                    diag.AudioOutputFlushes, diag.AudioSilenceInserts, diag.VideoWidth, diag.VideoHeight,
                    stats.DisplayedPictures, stats.LostPictures, stats.PlayedAudioBuffers, stats.LostAudioBuffers,
                    signalFrames = Interlocked.Read(ref signalFrames) });
            }
            if (playerLayout)
            {
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs >= 1800 && x.AudioTrack >= 0 && vm.IsPlaying, 16000);
                if (ContentFrame.Content is not PlayerPage surface) throw new InvalidOperationException("No player page");
                var renderFrame = Environment.GetEnvironmentVariable("TV_QA_PRESENTER_TIMING") != "1";
                void Mark(string step)
                {
                    using var media = player.MediaPlayer.Media!;
                    var stats = media.Statistics;
                    Write(new { step, elapsed = clock.ElapsedMilliseconds, stats.DisplayedPictures, stats.LostPictures,
                        stats.LostAudioBuffers, player.LastSnapshot.TimeMs });
                }
                async Task Check(string name, Microsoft.UI.Windowing.AppWindowPresenterKind target)
                {
                    Mark(name + "-requested");
                    await Task.Delay(540, token);
                    if (AppWindow.Presenter.Kind != target || _currentTag != "player") throw new InvalidOperationException("Presenter " + name);
                    await surface.VerifyWindowChromeAsync(_compact, Write, token);
                    Mark(name + "-ready");
                    if (renderFrame) await CaptureRootAsync(root, "player-" + name, 120, Write);
                    else await Task.Delay(520, token);
                    Sample(name);
                }
                var dpi = ShellRoot.XamlRoot.RasterizationScale;
                Mark("initial");
                await Controls.AppTypography.SaveAsync(ShellRoot, new TypePreferences { Scale = 125 });
                AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(970 * dpi), (int)Math.Round(680 * dpi)));
                await Check("window", Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
                vm.FullScreenCommand.Execute(null);
                await Check("full", Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
                vm.FullScreenCommand.Execute(null);
                await Task.Delay(450, token);
                Mark("left-full");
                vm.CompactOverlayCommand.Execute(null);
                await Check("compact", Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay);
                vm.TogglePauseCommand.Execute(null);
                await WaitFor(x => x.State == VLCState.Paused && !vm.IsPlaying, 4000);
                vm.CompactOverlayCommand.Execute(null);
                await Task.Delay(460, token);
                Mark("left-compact");
                if (_compact || _fullScreen || vm.IsPlaying) throw new InvalidOperationException("Unexpected resume during restore");
                vm.TogglePauseCommand.Execute(null);
                var position = player.LastSnapshot.TimeMs;
                await WaitFor(x => x.State == VLCState.Playing && vm.IsPlaying && x.TimeMs > position + 1000, 6000);
                Mark("resumed");
                await Controls.AppTypography.SaveAsync(ShellRoot, new TypePreferences { Scale = 100 });
                Mark("type-reset");
                AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(1280 * dpi), (int)Math.Round(768 * dpi)));
                await Check("restored", Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
                await Task.Delay(1400, token);
                Mark("settled");
                Write(new { completed = true, playerLayout, capture = renderFrame });
                return;
            }
            if (lineRecovery && origin != null)
            {
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs >= 43600 && x.AudioTrack >= 0 &&
                    vm.SelectedLine?.Name == "备用" && vm.SelectedEpisode?.Name == "第2集" && vm.IsPlaying, 24000);
                Sample("recovered");
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs >= 46000, 6000);
                Sample("continuing");
                Write(new { completed = true, lineRecovery, origin.GoneRequests, origin.WrongRequests,
                    line = vm.SelectedLine?.Name, episode = vm.SelectedEpisode?.Name });
                return;
            }
            if (outputLoss)
            {
                // This is a separate scenario. It must fail on a healthy endpoint and can
                // neither pass the normal audio gates nor change the system's audio state.
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs >= 1500, 15000);
                if (!player.LastSnapshot.AudioOutputUnavailable || !vm.AudioOutputUnavailable ||
                    ContentFrame.Content is not PlayerPage surface)
                    throw new InvalidOperationException("Audio output was not unavailable");
                Sample("silent-start");
                await surface.CheckHoverAsync(Write, token);
                Sample("silent-preview");
                vm.TogglePauseCommand.Execute(null);
                await WaitFor(x => x.State == VLCState.Paused && !vm.IsPlaying, 4000);
                var at = player.LastSnapshot.TimeMs;
                await Task.Delay(1000, token);
                if (Math.Abs(player.LastSnapshot.TimeMs - at) > 150) throw new InvalidOperationException("Pause drift");
                vm.TogglePauseCommand.Execute(null);
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs > at + 1600, 5000);
                Sample("silent-resume");
                Write(new { completed = true, outputLoss = true });
                return;
            }
            await WaitFor(x => x.State == VLCState.Playing && x.AudioTrack >= 0 && x.TimeMs > 1000 &&
                !x.PositionPending, 36000);
            Sample("opening");
            // Start the observer only after the real render endpoint has opened. Activating
            // process loopback and the render client together can stall a cold audio service.
            // No opening signal is inferred. The first required signal precedes hover/pause.
            capture?.Start();
            if (observe > 0)
            {
                // No XAML rendering or disk writes in the measurement loop. Record the UI
                // dispatcher, the decoder and GC independently for naturally occurring stalls.
                using var tracked = player.MediaPlayer.Media!;
                using var presentation = await player.RetainPresentationProbeAsync(token);
                var firstCount = presentation.LastPresentCount;
                var lastCount = firstCount;
                var previous = tracked.Statistics;
                var baseline = clock.ElapsedMilliseconds;
                var tick = baseline;
                var picture = tick;
                var gc = GC.GetTotalPauseDuration();
                var refresh = tick;
                long maxUiMs = 0, maxPictureGapMs = 0, maxStatsMs = 0, maxReadMs = 0;
                int checks = 0;
                var anomalies = new List<object>();
                while (player.LastSnapshot.TimeMs < observe * 1000 || !vm.CanSeekTimeline)
                {
                    await Task.Delay(75, token);
                    var now = clock.ElapsedMilliseconds;
                    var presented = presentation.LastPresentCount;
                    var stats = tracked.Statistics;
                    maxReadMs = Math.Max(maxReadMs, clock.ElapsedMilliseconds - now);
                    if (_closing || now - baseline > observe * 1000 + 10000)
                        throw new TimeoutException("Continuous playback did not settle");
                    ++checks;
                    var ui = now - tick;
                    var gap = now - picture;
                    maxUiMs = Math.Max(ui, maxUiMs);
                    maxPictureGapMs = Math.Max(gap, maxPictureGapMs);
                    maxStatsMs = Math.Max(now - refresh, maxStatsMs);
                    if (anomalies.Count < 60 && (ui > 180 || gap > 260 || stats.LostPictures != previous.LostPictures))
                        anomalies.Add(new
                        {
                            at = DateTimeOffset.UtcNow, now, ui, gap, presented, gcMs = (GC.GetTotalPauseDuration() - gc).TotalMilliseconds,
                            player.LastSnapshot.TimeMs, stats.DecodedVideo, stats.DisplayedPictures,
                            stats.LostPictures, stats.PlayedAudioBuffers, stats.LostAudioBuffers
                        });
                    // LibVLC refreshes cumulative statistics in batches. Use DXGI
                    // Present counts for timing and keep decoder counters for losses.
                    if (stats.DisplayedPictures != previous.DisplayedPictures) refresh = now;
                    if (presented != lastCount) picture = now;
                    lastCount = presented;
                    tick = now;
                    previous = stats;
                }
                Write(new { continuous = observe, checks, maxUiMs, maxPictureGapMs, maxReadMs, maxStatsMs,
                    presents = lastCount - firstCount,
                    pauseMs = (GC.GetTotalPauseDuration() - gc).TotalMilliseconds, anomalies });
            }
            else await WaitFor(x => x.TimeMs >= 10500 && !x.PositionPending && vm.CanSeekTimeline, 20000);
            Sample("steady");
            if (longPause)
            {
                Write(new { audioChunks, lastSignal, vm.Volume });
                await WaitFor(_ => clock.ElapsedMilliseconds - Volatile.Read(ref lastSignal) < 500, 15000);
                vm.TogglePauseCommand.Execute(null);
                await WaitFor(x => x.State == VLCState.Paused && !vm.IsPlaying, 5000);
                await Task.Delay(800, token);
                var held = player.LastSnapshot.TimeMs;
                var start = clock.ElapsedMilliseconds;
                for (var i = 0; i < 100; i++)
                {
                    await Task.Delay(200, token);
                    if (player.LastSnapshot.State != VLCState.Paused || Math.Abs(player.LastSnapshot.TimeMs - held) > 150 ||
                        Volatile.Read(ref lastSignal) > start) throw new InvalidOperationException("Pause drift or audio leakage");
                }
                Sample("paused");
                Volatile.Write(ref resume, clock.ElapsedMilliseconds);
                vm.TogglePauseCommand.Execute(null);
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs > held + 4000 && Volatile.Read(ref firstSignal) > 0, 15000);
                Sample("resumed");
                Write(new { completed = true, holdMs = resume - start, signalMs = firstSignal - resume });
                return;
            }
            if (hover && ContentFrame.Content is PlayerPage page)
            {
                if (cloud && clock.ElapsedMilliseconds - Volatile.Read(ref lastSignal) > 500)
                    throw new InvalidOperationException("Missing test tone before preview");
                if (!cloud) await WaitFor(_ => clock.ElapsedMilliseconds - Volatile.Read(ref lastSignal) < 500, 6000);
                var beforePreview = Volatile.Read(ref lastSignal);
                if (cloud) Volatile.Write(ref measuring, 1);
                await page.CheckHoverAsync(Write, token);
                if (cloud)
                {
                    await Task.Delay(600, token);
                    Volatile.Write(ref measuring, 0);
                    var quietMs = Volatile.Read(ref longestQuiet) / (double)samplesPerMs;
                    Write(new { audioChunks, signalAgeMs = clock.ElapsedMilliseconds - Volatile.Read(ref lastSignal), quietMs });
                    if (quietMs > 100 || clock.ElapsedMilliseconds - Volatile.Read(ref lastSignal) > 500)
                        throw new InvalidOperationException("Test tone stopped during preview");
                }
                else
                {
                    // Program audio can contain silence. Require a fresh signal
                    // after hovering without applying the continuous tone rule.
                    var ended = clock.ElapsedMilliseconds;
                    await WaitFor(_ => Volatile.Read(ref lastSignal) > ended, 6000);
                    Write(new { audioChunks, beforePreview, ended, afterPreview = Volatile.Read(ref lastSignal) });
                }
                Sample("hovered");
                if (cloud)
                {
                    var pauseStart = clock.ElapsedMilliseconds;
                    vm.TogglePauseCommand.Execute(null);
                    await WaitFor(x => x.State == VLCState.Paused && !vm.IsPlaying, 5000);
                    await Task.Delay((int)Math.Max(0, 984 - (clock.ElapsedMilliseconds - pauseStart)), token);
                    var position = player.LastSnapshot.TimeMs;
                    Volatile.Write(ref resume, clock.ElapsedMilliseconds);
                    vm.TogglePauseCommand.Execute(null);
                    await WaitFor(_ => Volatile.Read(ref firstSignal) > 0, 3000);
                    Volatile.Write(ref measuring, 1);
                    await WaitFor(x => x.State == VLCState.Playing && x.TimeMs > position + 4000, 10000);
                    Volatile.Write(ref measuring, 0);
                    var diag = player.CaptureDiagnosticsSnapshot();
                    using var media = player.MediaPlayer.Media!;
                    var stats = media.Statistics;
                    var gapMs = Volatile.Read(ref longestQuiet) / (double)samplesPerMs;
                    Write(new { pauseMs = resume - pauseStart, signalMs = firstSignal - resume, gapMs,
                        diag.AudioLateDrops, diag.AudioSilenceInserts, diag.AudioOutputFlushes, stats.LostAudioBuffers });
                    if (gapMs > 100 || firstSignal - resume > 500 || clock.ElapsedMilliseconds - Volatile.Read(ref lastSignal) > 500 ||
                        diag.AudioLateDrops > 0 || diag.AudioSilenceInserts > 0 || stats.LostAudioBuffers > 0)
                        throw new InvalidOperationException("Audio interrupted after short pause");
                }
                Write(new { completed = true });
                return;
            }
            foreach (var target in new[] { 0.55, 0.14 })
            {
                var prior = player.LastSnapshot.SeekGeneration;
                var duration = player.LastSnapshot.LengthMs;
                for (var i = 0; i < 8; i++)
                {
                    var next = duration * (i == 7 ? target : 0.18 + 0.08 * i);
                    vm.BeginSeek();
                    vm.PreviewSeek(next);
                    vm.EndSeek(next);
                    await Task.Delay(25, token);
                }
                var issued = clock.ElapsedMilliseconds;
                await WaitFor(x => !x.PositionPending && x.SeekGeneration == prior + 8 &&
                    x.State == VLCState.Playing && Math.Abs(x.TimeMs - duration * target) < 3500, 15000);
                var landed = player.LastSnapshot.TimeMs;
                Write(new { target, landed, settleMs = clock.ElapsedMilliseconds - issued });
                await WaitFor(x => x.AudioTrack >= 0 && x.TimeMs > landed + 2100, 9000);
                Sample(target > 0.5 ? "forward" : "backward");
            }
            vm.TogglePauseCommand.Execute(null);
            await WaitFor(x => x.State == VLCState.Paused && !vm.IsPlaying, 5000);
            var pausedTarget = player.LastSnapshot.LengthMs * 0.36;
            vm.BeginSeek();
            vm.PreviewSeek(pausedTarget);
            vm.EndSeek(pausedTarget);
            var deferred = PlayerService.DeferPausedSeek(player.CurrentRequest);
            await WaitFor(x => x.State == VLCState.Paused && (deferred
                ? x.PositionPending && x.SeekGeneration == 16 && Math.Abs(vm.PositionMs - pausedTarget) < 100
                : !x.PositionPending && x.SeekGeneration == 17 && Math.Abs(x.TimeMs - pausedTarget) < 2000), 15000);
            await Task.Delay(650, token);
            Sample("paused");
            if (vm.IsPlaying || player.LastSnapshot.State != VLCState.Paused) throw new InvalidOperationException();
            vm.TogglePauseCommand.Execute(null);
            await WaitFor(x => !x.PositionPending && x.SeekGeneration == 17 && x.State == VLCState.Playing &&
                x.TimeMs > pausedTarget + 2200 && x.TimeMs < pausedTarget + 6500 && x.AudioTrack >= 0, 16000);
            Sample("resumed");
            Write(new { completed = true });
        }
        catch (Exception ex)
        {
            Write(new { error = ex.GetType().Name, location = ex.StackTrace?.Split('\n')[0], elapsed = clock.ElapsedMilliseconds,
                state = services.Player.LastSnapshot.State.ToString(), services.Player.LastSnapshot.TimeMs });
        }
        finally
        {
            Interlocked.Exchange(ref WindowPlaybackAudio.Read, null);
            if (!_closing) await ShutdownAsync();
        }
    }
}
}

namespace TV.Views
{
    public sealed partial class PlayerPage
    {
        private Windows.Foundation.Point? _testHover;

        internal async Task VerifyWindowChromeAsync(bool compact, Action<object> write, CancellationToken token)
        {
            ShowControls();
            await Task.Delay(300, token);
            UpdateLayout();
            var play = compact ? CompactPlayPauseButton : PlayPauseButton;
            var xy = play.TransformToVisual(this).TransformPoint(default);
            write(new { compact, ActualWidth, ActualHeight, xy.X, xy.Y, button = play.ActualHeight,
                progress = ProgressRow.ActualWidth, chrome = ControlsLayer.IsHitTestVisible,
                title = PlayingTitle.FontSize, rate = RateButton.FontSize, time = ProgressRow.TestTimeSize });
            if (Math.Abs(PlayingTitle.FontSize - 17 * Controls.AppTypography.Scale) > .01 ||
                Math.Abs(RateButton.FontSize - 15 * Controls.AppTypography.Scale) > .01 ||
                Math.Abs(ProgressRow.TestTimeSize - 15 * Controls.AppTypography.Scale) > .01)
                throw new InvalidOperationException("Pinned dark controls did not follow text size");
            if (compact != _compactLayout || !_controlsVisible || play.ActualHeight < 28 || xy.X < -1 || xy.Y < -1 ||
                xy.X + play.ActualWidth > ActualWidth + 1 || xy.Y + play.ActualHeight > ActualHeight + 1 ||
                ControlsLayer.IsHitTestVisible == compact ||
                (CompactPlaybackControls.Visibility == Microsoft.UI.Xaml.Visibility.Visible) != compact ||
                !compact && ProgressRow.ActualWidth < 150)
                throw new InvalidOperationException("Playback buttons not reachable");
        }

        internal async Task CheckHoverAsync(Action<object> write, CancellationToken token)
        {
            ShowControls();
            await Task.Delay(250, token);
            try
            {
                var seed = int.TryParse(Environment.GetEnvironmentVariable("TV_QA_SEED"), out var fixedSeed)
                    ? fixedSeed : Random.Shared.Next();
                write(new { seed });
                var random = new Random(seed);
                var fractions = new[] { 0.0, 0.23, 0.79, 0.331, 0.999, 0.23,
                    0.05 + random.NextDouble() * 0.15, 0.4 + random.NextDouble() * 0.25, 0.82 + random.NextDouble() * 0.14 };
                if (Environment.GetEnvironmentVariable("TV_QA_SITE") == "CloudFixture" && ProgressRow.Duration > 7600000)
                {
                    fractions[6] = 5940000d / ProgressRow.Duration;
                    fractions[7] = 7593000d / ProgressRow.Duration;
                    fractions[8] = 3443000d / ProgressRow.Duration;
                }
                foreach (var fraction in fractions)
                {
                    if (fraction == 0.331)
                    {
                        foreach (var point in new[] { 0.1, 0.62, 0.37, 0.89, 0.54 })
                        {
                            _testHover = ProgressRow.TestPointer(point);
                            ProgressRow.SyncMousePreview(_testHover);
                            await Task.Delay(65, token);
                        }
                    }
                    _testHover = ProgressRow.TestPointer(fraction);
                    var started = Stopwatch.StartNew();
                    do
                    {
                        _hideTimer.Stop();
                        ProgressRow.SyncMousePreview(_testHover);
                        await Task.Delay(16, token);
                    } while (!ProgressRow.TestImageVisible && started.ElapsedMilliseconds < 7500);
                    write(await ProgressRow.TestSampleAsync(fraction, started, token));
                    if (fraction == 0.79) ProgressRow.HidePreview();
                }
            }
            finally { _testHover = null; ProgressRow.HidePreview(); }
        }
    }
}

namespace TV.Controls
{
    public sealed partial class PlayerSeekBar
    {
        private long _testFrameTime;
        internal double TestTimeSize => CurrentTime.FontSize;
        internal bool TestImageVisible => IsPreviewOpen && _hasPreviewImage && PreviewImage.Opacity == 1 &&
            PreviewImageHost.Visibility == Microsoft.UI.Xaml.Visibility.Visible && PreviewImage.Source is not null;

        internal Windows.Foundation.Point TestPointer(double fraction)
        {
            var x = SeekPreviewPlacement.PointerFromPosition(Duration * fraction, Track.ActualWidth, Duration);
            return Track.TransformToVisual(null).TransformPoint(new(x, Track.ActualHeight / 2));
        }

        internal async Task<object> TestSampleAsync(double fraction, Stopwatch started, CancellationToken token)
        {
            var readyMs = started.ElapsedMilliseconds;
            var at = PreviewShell.TransformToVisual(null).TransformPoint(default);
            var bar = Track.TransformToVisual(null).TransformPoint(default);
            var inspectBuffer = Environment.GetEnvironmentVariable("TV_QA_INSPECT_BUFFER") == "1";
            int pixelWidth = 0, pixelHeight = 0;
            string? fingerprint = null;
            // Compare with the actual bound pixels, without forcing a compositor
            // readback. This separate diagnostic never counts as a rendered sample.
            if (inspectBuffer && TestImageVisible && PreviewImage.Source is Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap bitmap)
            {
                pixelWidth = bitmap.PixelWidth;
                pixelHeight = bitmap.PixelHeight;
                using var reader = Windows.Storage.Streams.DataReader.FromBuffer(bitmap.PixelBuffer);
                var bytes = new byte[bitmap.PixelBuffer.Length];
                reader.ReadBytes(bytes);
                fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12];
            }
            while (!inspectBuffer && TestImageVisible && started.ElapsedMilliseconds < 7500)
            {
                var image = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await image.RenderAsync(PreviewImage);
                pixelWidth = image.PixelWidth;
                pixelHeight = image.PixelHeight;
                if (pixelWidth == 0 || pixelHeight == 0)
                {
                    await Task.Delay(16, token);
                    continue;
                }
                var pixels = await image.GetPixelsAsync();
                using var reader = Windows.Storage.Streams.DataReader.FromBuffer(pixels);
                var bytes = new byte[pixels.Length];
                reader.ReadBytes(bytes);
                if (bytes.Length > 0)
                    fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12];
                break;
            }
            return new { fraction, target = (long)(Duration * fraction), stamp = _testFrameTime,
                inspectBuffer, readyMs, elapsed = started.ElapsedMilliseconds, TestImageVisible,
                left = at.X, top = at.Y, bottom = at.Y + PreviewShell.ActualHeight, trackTop = bar.Y,
                PreviewTime.Text, PixelWidth = pixelWidth, PixelHeight = pixelHeight, fingerprint };
        }
    }
}
