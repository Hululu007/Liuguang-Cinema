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

public sealed partial class MainWindow
{
    private async Task ExerciseWindowPlaybackAsync()
    {
        var root = Environment.GetEnvironmentVariable("TV_DATA_ROOT");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "winui-qa.fixture"))) return;
        var key = Environment.GetEnvironmentVariable("TV_QA_SITE");
        var id = key switch { "Qmdj" => "29027", "AiGua" => "2@185233", "Aiyf" => "33763_0,1,6,52", _ => null };
        if (id is null) return;
        var software = Environment.GetEnvironmentVariable("TV_QA_MODE") == "software";
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = limit.Token;
        var clock = Stopwatch.StartNew();
        var services = App.Services;
        try
        {
            Write(new { key, software, App.PlayerOnly, processors = Environment.ProcessorCount });
            await services.Database.InitializeAsync();
            await services.Database.SetSettingAsync("playback.hardware", software ? "false" : "true", token);
            await services.Database.SetSettingAsync("playback.volume", "0", token);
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
                    stats.DisplayedPictures, stats.LostPictures, stats.PlayedAudioBuffers, stats.LostAudioBuffers });
            }
            await WaitFor(x => x.State == VLCState.Playing && x.AudioTrack >= 0 && x.TimeMs > 1000, 36000);
            Sample("opening");
            await WaitFor(x => x.TimeMs >= 10500 && !x.PositionPending && vm.CanSeekTimeline, 20000);
            Sample("steady");
            if (Environment.GetEnvironmentVariable("TV_QA_HOVER") == "1" && ContentFrame.Content is PlayerPage page)
            {
                await page.CheckHoverAsync(Write, token);
                Sample("hovered");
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
            Write(new { error = ex.GetType().Name, elapsed = clock.ElapsedMilliseconds,
                state = services.Player.LastSnapshot.State.ToString(), services.Player.LastSnapshot.TimeMs });
        }
        finally { if (!_closing) await ShutdownAsync(); }
    }
}
}

namespace TV.Views
{
    public sealed partial class PlayerPage
    {
        private Windows.Foundation.Point? _testHover;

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
                foreach (var fraction in new[] { 0.0, 0.23, 0.79, 0.331, 0.999, 0.23,
                    0.05 + random.NextDouble() * 0.15, 0.4 + random.NextDouble() * 0.25, 0.82 + random.NextDouble() * 0.14 })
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
        internal bool TestImageVisible => PreviewPopup.IsOpen && _hasPreviewImage && PreviewImage.Opacity == 1 &&
            PreviewImageHost.Visibility == Microsoft.UI.Xaml.Visibility.Visible && PreviewImage.Source is not null;

        internal Windows.Foundation.Point TestPointer(double fraction)
        {
            var x = SeekPreviewPlacement.PointerFromPosition(Duration * fraction, Track.ActualWidth, Duration);
            return Track.TransformToVisual(null).TransformPoint(new(x, Track.ActualHeight / 2));
        }

        internal async Task<object> TestSampleAsync(double fraction, Stopwatch started, CancellationToken token)
        {
            int pixelWidth = 0, pixelHeight = 0;
            string? fingerprint = null;
            while (TestImageVisible && started.ElapsedMilliseconds < 7500)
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
                elapsed = started.ElapsedMilliseconds, TestImageVisible,
                PreviewTime.Text, PixelWidth = pixelWidth, PixelHeight = pixelHeight, fingerprint };
        }
    }
}
