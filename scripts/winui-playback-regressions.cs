// Compiled only for -p:WinUIPlaybackQA=true. Requires a disposable fixture profile.
using System.Diagnostics;
using System.Text.Json;
using D3D = SharpDX.Direct3D11;
using LibVLCSharp.Shared;
using TV.Models;
using TV.Services;
using TV.Services.Persistence;
using TV.Services.Link;
using TV.Services.Playback;
using TV.Views;

namespace TV
{

// Applies only to the marked, isolated QA build. The production window
// always opens the user's selected device through the normal player.
internal static class WindowPlaybackAudio
{
    internal static bool ToMemory { get; } = Environment.GetEnvironmentVariable("TV_QA_PCM") == "1" &&
        Environment.GetEnvironmentVariable("TV_QA_SITE") is ("CloudFixture" or "Qmdj" or "AiGua" or "Aiyf" or "DMmodu" or "giri" or "JPian" or "RepositorySync" or "CoverLoading" or "CoverReuse" or "SeedVerification" or "SportsSchedule" or "RenderedCatalog" or "DesktopLayout" or "DesktopRoundTrip") &&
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
    // VLC's Windows FFmpeg plug-in uses msvcrt. A redirected stderr can otherwise
    // arrive in one batch at process exit, obscuring which transition emitted it.
    [System.Runtime.InteropServices.LibraryImport("msvcrt.dll", EntryPoint = "fflush")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static partial int FlushNativeStreams(nint stream);

    private static System.Threading.Timer? TraceFlushTimer() =>
        WindowPlaybackAudio.ToMemory && Environment.GetEnvironmentVariable("TV_QA_NATIVE_LOG") == "1"
            ? new System.Threading.Timer(static _ =>
            {
                if (FlushNativeStreams(0) != 0) Diagnostics.Log("QA native flush failed");
            }, null, 250, 125)
            : null;

    // Win32 dwmapi.h uses one-byte packing for DWM_TIMING_INFO. Read a
    // few desktop-wide counters separately from the application's own clock.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Pack = 1, Size = 292)]
    private struct DesktopTime
    {
        [System.Runtime.InteropServices.FieldOffset(0)] internal uint Size;
        [System.Runtime.InteropServices.FieldOffset(12)] internal long Period;
        [System.Runtime.InteropServices.FieldOffset(28)] internal long VBlank;
        [System.Runtime.InteropServices.FieldOffset(36)] internal long Refresh;
        [System.Runtime.InteropServices.FieldOffset(48)] internal long Compose;
        [System.Runtime.InteropServices.FieldOffset(56)] internal long Frame;
        [System.Runtime.InteropServices.FieldOffset(112)] internal long Late;
        [System.Runtime.InteropServices.FieldOffset(124)] internal long Displayed;
    }

    [System.Runtime.InteropServices.LibraryImport("dwmapi.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static partial int DwmGetCompositionTimingInfo(nint window, ref DesktopTime info);

    private sealed class DesktopTimeProbe : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _watch;
        internal DesktopTimeProbe() => _watch = Task.WhenAll(Task.Run(ObserveAsync),
            Task.Factory.StartNew(GpuWorker, _stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));

        // A tiny independent GPU copy on a separate device. The rendering and
        // decoder contexts are never touched from this observer.
        private void GpuWorker()
        {
            try
            {
                using var device = new D3D.Device(SharpDX.Direct3D.DriverType.Hardware, D3D.DeviceCreationFlags.BgraSupport);
                using var context = device.ImmediateContext;
                var desc = new D3D.Texture2DDescription
                {
                    Width = 64, Height = 64, ArraySize = 1, MipLevels = 1, Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm,
                    SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                    Usage = D3D.ResourceUsage.Default, BindFlags = D3D.BindFlags.RenderTarget
                };
                using var source = new D3D.Texture2D(device, desc);
                using var target = new D3D.RenderTargetView(device, source);
                desc.BindFlags = D3D.BindFlags.None;
                desc.Usage = D3D.ResourceUsage.Staging;
                desc.CpuAccessFlags = D3D.CpuAccessFlags.Read;
                using var read = new D3D.Texture2D(device, desc);
                var before = Stopwatch.GetTimestamp();
                int total = 0;
                while (!_stop.Token.WaitHandle.WaitOne(47))
                {
                    var start = Stopwatch.GetTimestamp();
                    context.ClearRenderTargetView(target, new SharpDX.Mathematics.Interop.RawColor4(0, 0, total % 2, 1));
                    context.CopyResource(source, read);
                    var copied = Stopwatch.GetTimestamp();
                    _ = context.MapSubresource(read, 0, D3D.MapMode.Read, D3D.MapFlags.None);
                    context.UnmapSubresource(read, 0);
                    var after = Stopwatch.GetTimestamp();
                    var submit = Stopwatch.GetElapsedTime(start, copied).TotalMilliseconds;
                    var sync = Stopwatch.GetElapsedTime(copied, after).TotalMilliseconds;
                    var idle = Stopwatch.GetElapsedTime(before, start).TotalMilliseconds;
                    if (total++ == 0 || idle > 135 || sync + submit > 65)
                        Diagnostics.Log($"QA GPU copy={total} submit={submit:F1}ms sync={sync:F1}ms idle={idle:F1}ms");
                    before = after;
                }
            }
            catch (Exception error) { Diagnostics.Log($"QA GPU: {error.GetType().Name}"); }
        }

        private async Task ObserveAsync()
        {
            var before = Stopwatch.GetTimestamp();
            long changed = before, lastFrame = -1, lastRefresh = -1;
            bool first = true;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await Task.Delay(50, _stop.Token).ConfigureAwait(false);
                    var sample = new DesktopTime { Size = 292 };
                    var request = Stopwatch.GetTimestamp();
                    int result = DwmGetCompositionTimingInfo(0, ref sample);
                    var now = Stopwatch.GetTimestamp();
                    if (result != 0) { Diagnostics.Log($"QA DWM unavailable {result:X8}"); break; }
                    var call = Stopwatch.GetElapsedTime(request, now).TotalMilliseconds;
                    var gap = Stopwatch.GetElapsedTime(before, now).TotalMilliseconds;
                    var frozen = Stopwatch.GetElapsedTime(changed, now).TotalMilliseconds;
                    var refreshAge = Stopwatch.GetElapsedTime(sample.VBlank, now).TotalMilliseconds;
                    var compositionAge = Stopwatch.GetElapsedTime(sample.Compose, now).TotalMilliseconds;
                    if (first || gap > 160 || call > 65 || frozen > 185 || compositionAge > 100 || refreshAge > 100)
                    {
                        Diagnostics.Log($"QA DWM gap={gap:F1}ms request={call:F1}ms same={frozen:F1}ms " +
                            $"refresh={sample.Refresh-lastRefresh} frames={sample.Frame-lastFrame} vblank={refreshAge:F1}ms " +
                            $"composition={compositionAge:F1}ms late={sample.Late} displayed={sample.Displayed} period={sample.Period}");
                        changed = now;
                    }
                    if (sample.Frame != lastFrame) changed = now;
                    first = false;
                    lastFrame = sample.Frame;
                    lastRefresh = sample.Refresh;
                    before = now;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error) { Diagnostics.Log($"QA DWM observer: {error.GetType().Name}"); }
        }
        public void Dispose()
        {
            _stop.Cancel();
            _ = _watch.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        }
    }

    // A low-frequency independent thread distinguishes a delayed UI dispatch
    // from a stall affecting the entire process. No interaction with playback.
    private sealed class WindowTimerProbe : IDisposable
    {
        private readonly ManualResetEventSlim _stop = new();
        private readonly Thread _worker;
        private long _longest;
        internal long LongestMs => Interlocked.Read(ref _longest);

        internal WindowTimerProbe()
        {
            _worker = new Thread(Sample) { Name = "QA scheduling probe", IsBackground = true };
            _worker.Start();
        }

        private void Sample()
        {
            var clock = Stopwatch.StartNew();
            var before = clock.ElapsedMilliseconds;
            while (!_stop.Wait(40))
            {
                var now = clock.ElapsedMilliseconds;
                Interlocked.Exchange(ref _longest, Math.Max(LongestMs, now - before));
                before = now;
            }
        }

        public void Dispose()
        {
            _stop.Set();
            if (_worker.Join(1000)) _stop.Dispose();
        }
    }

    private async Task CheckRenderedCatalogAsync(string root)
    {
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        var current = "configuration";
        try
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException();
            await App.Services.Database.SetSettingAsync("source.autoRefresh", "false");
            await Task.Delay(1100);
            var config = await App.Services.Config.LoadAsync();
            var sites = config.Sites.Where(Services.Vod.Native.RenderedFeedProvider.Supports).ToArray();
            if (sites.Length != 2) throw new InvalidDataException();
            foreach (var site in sites)
            {
                current = site.Key;
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(24));
                var watch = Stopwatch.StartNew();
                var home = await App.Services.Vod.GetHomeAsync(site, budget.Token);
                if (!home.UsesFirstCategory || home.Categories.Count < 2 || home.List.Count < 2 ||
                    !home.Categories.Any(c => c.Id == "本周追剧") ||
                    App.Services.Vod.CanSearch(site)) throw new InvalidDataException();
                var counts = new List<int>();
                var covers = 0;
                foreach (var category in home.Categories)
                {
                    var list = await App.Services.Vod.GetCategoryAsync(site, category.Id, 1, budget.Token);
                    var selected = list.List.First();
                    var detail = await App.Services.Vod.GetDetailAsync(site, selected.Id, budget.Token);
                    var page = Services.Vod.Native.NativeVodProviderRouter.CatalogPage(site, detail);
                    if (page?.IdnHost != (site.Key == "kanju" ? "kanju30.com" : "dongpian13.com") ||
                        !page.AbsolutePath.StartsWith("/player/av_", StringComparison.Ordinal) ||
                        detail.Name != selected.Name || !string.IsNullOrEmpty(detail.PlayUrl)) throw new InvalidDataException();
                    counts.Add(list.List.Count);
                    covers += list.List.Count(item => !string.IsNullOrEmpty(item.Picture));
                }
                Write(new { site.Key, counts, covers, entries = home.List.Count, elapsed = watch.ElapsedMilliseconds });
            }
            Write(new { completed = true });
        }
        catch (Exception ex) { Write(new { current, error = ex.GetType().Name }); }
        finally { if (!_closing) await ShutdownAsync(); }
    }

    private async Task CheckSportsScheduleAsync(string root)
    {
        var output = Path.Combine(root, "window.jsonl");
        try
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException();
            await Task.Delay(1100);
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(28));
            var config = await App.Services.Config.LoadAsync();
            var site = config.Sites.Single(Services.Vod.Native.GuaziScheduleProvider.Supports);
            var home = await App.Services.Vod.GetHomeAsync(site, budget.Token);
            var selected = home.List.First();
            var detail = await App.Services.Vod.GetDetailAsync(site, selected.Id, budget.Token);
            var page = Services.Vod.Native.NativeVodProviderRouter.CatalogPage(site, detail);
            if (page?.AbsoluteUri != "https://gz360.tv/sport" || detail.Name != selected.Name ||
                !home.UsesFirstCategory || !string.IsNullOrEmpty(detail.PlayUrl)) throw new InvalidDataException();
            File.AppendAllText(output, JsonSerializer.Serialize(new
            {
                site.Key, entries = home.List.Count, categories = home.Categories.Count, selected.Name, selected.Remarks, completed = true
            }) + Environment.NewLine);
        }
        catch (Exception ex) { File.AppendAllText(output, JsonSerializer.Serialize(new { error = ex.GetType().Name }) + Environment.NewLine); }
        finally { if (!_closing) await ShutdownAsync(); }
    }

    private async Task CheckRepositorySyncAsync(string root)
    {
        var output = Path.Combine(root, "window.jsonl");
        var stage = "prepare";
        try
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException();
            await App.Services.Database.SetSettingAsync("source.autoRefresh", "false");
            await App.Services.Database.SetSettingAsync("vod.recommendations", "0");
            await Task.Delay(900);
            var config = App.Services.Config;
            var archive = Path.Combine(root, "sync.zip");
            static string Catalog(string key, string title, int revision) => JsonSerializer.Serialize(new
            {
                sites = new[] { new { key, name = title, type = 3, api = "csp_HBcms10CAT", searchable = revision == 2 ? 0 : 1, ext = $"./r{revision}.json" } }
            });
            using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
            {
                void Add(string name, string content)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(content);
                }
                Add("config.json", Catalog("sync", "初版", 1));
                for (int i = 1; i <= 3; i++) Add($"r{i}.json", JsonSerializer.Serialize(new { list = new[] { new { vod_id = 7, vod_name = $"节目{i}" } } }));
            }
            await config.ImportLocalAsync(archive);
            var file = new Uri(config.ActiveUrl);
            if (!Services.Configuration.LocalRepositoryStorage.IsManagedFile(file) ||
                !Path.GetFullPath(file.LocalPath).StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException();
            await NavigateAsync("vod", false);
            await ViewModel.Settings.LoadAsync();
            await ViewModel.Search.PrepareAsync();
            var vod = ViewModel.Vod;
            async Task Check(string key, string title, int revision)
            {
                stage = title;
                for (var i = 0; i < 160; i++)
                {
                    if (vod.SelectedSite?.Key == key && vod.SelectedSite.Name == title && ReferenceEquals(vod.SelectedSite, config.FindSite(key)) &&
                        !vod.IsLoading && vod.Sites.Count == 1 && vod.Items.Count == 1 && vod.Items[0].Item.Name == $"节目{revision}" &&
                        ViewModel.Settings.VisibleImportedRepositories.Any(row => row.Current &&
                            ReferenceEquals(row.Source.Document, config.Current) && row.Source.Document.Sites.Single().Name == title) &&
                        ViewModel.Search.Scopes.Any(x => x.Site?.Key == key) == (revision != 2) &&
                        (revision != 3 || ViewModel.Search.Scopes.All(x => x.Site?.Key != "sync"))) return;
                    await Task.Delay(50);
                }
                throw new TimeoutException();
            }
            await Check("sync", "初版", 1);
            await File.WriteAllTextAsync(file.LocalPath, Catalog("sync", "改名", 2));
            await config.LoadAsync(true);
            await Check("sync", "改名", 2);
            await File.WriteAllTextAsync(file.LocalPath, Catalog("added", "替换", 3));
            await config.LoadAsync(true);
            await Check("added", "替换", 3);
            stage = "unavailable";
            var disabled = new
            {
                sites = new object[]
                {
                    new { key = "added", name = "保留", type = 3, api = "csp_HBcms10CAT", ext = "./r3.json" },
                    new { key = "pending", name = "等待协议", type = 3, api = "csp_TstyAmns", searchable = 1 },
                    new { key = "invalid", name = "地址错误", type = 1, api = "invalid-cms", searchable = 1 },
                    new { key = "unknown", name = "等待映射", type = 3, api = "csp_NoMappingFixture", searchable = 1 }
                }
            };
            await File.WriteAllTextAsync(file.LocalPath, JsonSerializer.Serialize(disabled));
            await config.LoadAsync(true);
            for (int i = 0; i < 120 && (vod.Sites.Count != 4 || vod.IsLoading || !vod.Items.Any()); i++)
                await Task.Delay(50);
            await ViewModel.Search.PrepareAsync();
            if (vod.Sites.Count != 4 || !ViewModel.Search.Scopes.Where(x => x.Site != null)
                .Select(x => x.Site!.Key).SequenceEqual(["added"])) throw new InvalidDataException("Search scope");
            foreach (var site in vod.Sites.Where(x => x.Key != "added").ToArray())
            {
                stage = site.Key;
                vod.SelectedSite = site;
                for (int i = 0; i < 40 && !vod.ShowSiteUnavailablePage; i++) await Task.Delay(50);
                await Task.Delay(120);
                if (site.PickerAvailable || !vod.ShowSiteUnavailablePage || vod.Items.Count != 0 || vod.HasMore ||
                    string.IsNullOrWhiteSpace(vod.SiteUnavailableCause) || string.IsNullOrWhiteSpace(vod.SiteUnavailableMessage) ||
                    ContentFrame.Content is not VodPage page || page.FindName("SiteUnavailableHost") is not
                        Microsoft.UI.Xaml.FrameworkElement { Visibility: Microsoft.UI.Xaml.Visibility.Visible, ActualHeight: > 0 })
                    throw new InvalidDataException("No visible reason");
            }
            stage = "restored";
            await File.WriteAllTextAsync(file.LocalPath, Catalog("unknown", "恢复", 1));
            await config.LoadAsync(true);
            await Check("unknown", "恢复", 1);
            if (vod.ShowSiteUnavailablePage) throw new InvalidDataException("Obsolete reason");
            stage = "matched-sources";
            await CheckMatchedSourcesAsync(root, output);
            File.AppendAllText(output, JsonSerializer.Serialize(new { completed = true, revised = true, removed = true,
                excluded = 3, visibleNotices = 3, restored = true }) + Environment.NewLine);
        }
        catch (Exception ex)
        {
            File.AppendAllText(output, JsonSerializer.Serialize(new { error = ex.GetType().Name, stage, ViewModel.Vod.Items.Count,
                selected = ViewModel.Vod.SelectedSite?.Key, scopes = ViewModel.Search.Scopes.Count }) + Environment.NewLine);
        }
        finally { if (!_closing) await ShutdownAsync(); }
    }

    private async Task CheckSeparatePlaybackAsync(PlaybackRequest request,Func<string> resolve,string root,Func<long> pcm,Action<object> write,CancellationToken token)
    {
        var database=App.Services.Database;
        var output=App.Services.Player;
        await database.SetSettingAsync("playback.separatePage","true",token);
        await database.SetSettingAsync("dm.source","origin",token);
        await database.SetSettingAsync("danmaku","true",token);
        await database.SetSettingAsync("playback.resume","false",token);
        async Task Decoded(string stage,long from=0)
        {
            var started=Stopwatch.StartNew();
            var first=pcm();
            while (started.ElapsedMilliseconds<16000)
            {
                var snap=output.LastSnapshot;
                if (snap.State==VLCState.Playing && snap.TimeMs>=from+1000 && pcm()>first && ViewModel.Player.IsPlaying)
                {
                    using var media=output.MediaPlayer.Media!;
                    var stats=media.Statistics;
                    if (stats.DisplayedPictures>0)
                    {
                        write(new { playbackVisit=stage,stats.DisplayedPictures,stats.LostPictures,snap.TimeMs,pcm=pcm()-first });
                        return;
                    }
                }
                await Task.Delay(80,token);
            }
            throw new TimeoutException(stage);
        }
        var shell=_currentTag;
        await PresentPlaybackAsync(request.Copy());
        await Decoded("open");
        if (_currentTag!=shell || _playbackWindow is not { } host || host.ContentFrame.Content is not PlayerPage surface ||
            surface.PlaybackHost!=host || ContentFrame.XamlRoot==surface.XamlRoot) throw new InvalidOperationException("Incorrect root");
        var at=output.LastSnapshot.TimeMs;
        await NavigateAsync("library",false);
        if (_currentTag!="library") throw new InvalidOperationException("Library navigation");
        await Decoded("navigate",at);
        var shared = await surface.CheckPreferenceRefreshAsync(token);
        write(new { changedWhilePlaying=shared });
        await surface.CheckCommentStylesAsync(panel=>host.CaptureRootAsync(root,"separate-style",300,write,panel),token);
        await surface.CheckCaptionOverlayAsync(root,(name,panel)=>host.CaptureRootAsync(root,name,230,write,panel),token);
        foreach (var compact in new[]{ false,true })
        {
            if (compact) ViewModel.Player.CompactOverlayCommand.Execute(null);
            else ViewModel.Player.FullScreenCommand.Execute(null);
            await Task.Delay(620,token);
            if (_fullScreen || _compact || (compact ? !host._compact : !host._fullScreen)) throw new InvalidOperationException("Wrong presenter");
            host.GoBack();
            await Task.Delay(530,token);
            if (host._compact || host._fullScreen || _playbackWindow!=host) throw new InvalidOperationException("Presenter return");
        }
        host.GoBack();
        if (!await ReleasePlaybackWindowAsync() || _playbackWindow!=null || _currentTag!="library" || output.HasActiveInput)
            throw new InvalidOperationException("Closing host affected owner");
        request.Url=resolve();
        await PresentPlaybackAsync(request.Copy());
        await Decoded("reopen");
        if (_playbackWindow?.ContentFrame.Content is not PlayerPage newSurface) throw new InvalidOperationException("Reopen surface");
        await newSurface.VerifyReloadedPreferencesAsync(token);
        if (_playbackWindow==null || _playbackWindow==host) throw new InvalidOperationException("Reopen");
        await database.SetSettingAsync("playback.separatePage","false",token);
        request.Url=resolve();
        await PresentPlaybackAsync(request.Copy());
        if (_playbackWindow!=null || ContentFrame.Content is not PlayerPage) throw new InvalidOperationException("Embedded fallback");
        await Decoded("embedded");
        await NavigateAsync("vod",false);
    }

    private async Task CheckDesktopLifecycleAsync(string root)
    {
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        try
        {
            await Task.Delay(1200);
            foreach (var tag in new[] { "live", "boards", "library", "cloud", "cast", "widgets", "search", "settings",
                                       "vod", "library", "cloud", "widgets", "boards", "vod" })
            {
                if (_closing) throw new OperationCanceledException();
                var watch = Stopwatch.StartNew();
                await NavigateAsync(tag, false);
                await Task.Delay(340);
                if (_currentTag != tag || ContentFrame.Content is not Microsoft.UI.Xaml.FrameworkElement { IsLoaded: true } view ||
                    view.ActualWidth < 300 || view.ActualHeight < 150)
                    throw new InvalidOperationException(tag);
                if (PrimaryTags.Contains(tag) && !Equals((NavList.SelectedItem as Microsoft.UI.Xaml.Controls.ListViewItem)?.Tag,tag))
                    throw new InvalidOperationException("Wrong active primary tab " + tag);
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
        if (key == "SeedVerification")
        {
            await CheckSeedVerificationAsync(root);
            return;
        }
        if (key is "CoverLoading" or "CoverReuse")
        {
            await CheckCoversAsync(root, key == "CoverReuse");
            return;
        }
        if (key == "RenderedCatalog")
        {
            await CheckRenderedCatalogAsync(root);
            return;
        }
        if (key == "SportsSchedule")
        {
            await CheckSportsScheduleAsync(root);
            return;
        }
        if (key == "RepositorySync")
        {
            await CheckRepositorySyncAsync(root);
            return;
        }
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
        var pairedCast = Environment.GetEnvironmentVariable("TV_QA_PAIRED_CAST") == "1" && key == "CloudFixture" && WindowPlaybackAudio.ToMemory;
        var playerLayout = Environment.GetEnvironmentVariable("TV_QA_PLAYER_LAYOUT") == "1" && key == "CloudFixture" && WindowPlaybackAudio.ToMemory;
        var lineRecovery = Environment.GetEnvironmentVariable("TV_QA_LINE_RECOVERY") == "1" && key == "CloudFixture" && WindowPlaybackAudio.ToMemory;
        var genre = Environment.GetEnvironmentVariable("TV_QA_GENRE");
        var longForm = !string.IsNullOrEmpty(genre);
        using var flushTimer = TraceFlushTimer();
        var id = key switch { "JPian" when longForm => "", "giri" => "27194", "DMmodu" => "86423", "Qmdj" => "29027", "AiGua" => "2@185233", "Aiyf" => "33763_0,1,6,52", "CloudFixture" => "qa-range", _ => null };
        if (id is null) return;
        var software = Environment.GetEnvironmentVariable("TV_QA_MODE") == "software";
        var longPause = Environment.GetEnvironmentVariable("TV_QA_LONG_PAUSE") == "1";
        var hover = Environment.GetEnvironmentVariable("TV_QA_HOVER") == "1";
        var output = Path.Combine(root, "window.jsonl");
        void Write(object row) => File.AppendAllText(output, JsonSerializer.Serialize(row) + Environment.NewLine);
        var observe = (key == "CloudFixture" || WindowPlaybackAudio.ToMemory) && int.TryParse(Environment.GetEnvironmentVariable("TV_QA_STEADY"),
            out var seconds) && seconds >= 12 && seconds <= (longForm ? 1800 : 120) ? seconds : 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100 + observe));
        var token = limit.Token;
        var clock = Stopwatch.StartNew();
        var services = App.Services;
        try
        {
            var memory = WindowPlaybackAudio.ToMemory;
            if (!memory && Environment.GetEnvironmentVariable("TV_QA_PCM") == "1")
                throw new InvalidOperationException("PCM output required");
            Write(new { key, software, App.PlayerOnly, processors = Environment.ProcessorCount, memory });
            await services.Database.InitializeAsync();
            await services.Database.SetSettingAsync("updates.autoCheck", "false", token);
            await services.Database.SetSettingAsync("playback.hardware", software ? "false" : "true", token);
            var cloud = key == "CloudFixture";
            if (memory && cloud && Environment.GetEnvironmentVariable("TV_QA_NO_LOOKAHEAD") == "1")
            {
                await services.Database.SetSettingAsync(PlaybackFeatures.SmartPrefetchKey, "false", token);
                if (PlaybackFeatures.IsEnabled(services.Database, PlaybackFeatures.SmartPrefetchKey))
                    throw new InvalidOperationException("Smart prefetch still active");
                Write(new { lookahead = false });
            }
            var systemClock = cloud && !memory && !hover && !outputLoss && !pairedCast &&
                Environment.GetEnvironmentVariable("TV_QA_SYSTEM_AUDIO") == "1" && observe is >= 40 and <= 90;
            var measureAudio = !systemClock && !outputLoss && (memory || cloud || longPause || hover);
            await services.Database.SetSettingAsync("playback.volume", measureAudio ? "35" : "0", token);
            if (systemClock)
                await services.Database.SetSettingAsync("playback.audioOutput",
                    Environment.GetEnvironmentVariable("TV_QA_DIRECTSOUND") == "1" ? "1" : "0", token);
            using var origin = cloud ? new PlaybackStabilityRegressions.PacedMediaOrigin(
                Environment.GetEnvironmentVariable("TV_QA_MEDIA") ?? throw new InvalidOperationException()) : null;
            long lastSignal = 0, resume = 0, firstSignal = 0;
            int audioChunks = 0;
            int measuring = 0, quietSamples = 0, longestQuiet = 0;
            var samplesPerMs = memory ? 96 : 16;
            long signalFrames = 0, pcmFrames = 0, lastPcmAt = 0, firstSignalFrame = 0;
            void ReadAudio(ReadOnlySpan<short> samples)
            {
                Interlocked.Increment(ref audioChunks);
                if (memory)
                {
                    Interlocked.Add(ref pcmFrames, samples.Length / 2);
                    Interlocked.Exchange(ref lastPcmAt, clock.ElapsedMilliseconds);
                }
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
                    if (memory) Interlocked.CompareExchange(ref firstSignalFrame,
                        Interlocked.Read(ref pcmFrames) - (samples.Length - i) / 2 + 1, 0);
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
            if (memory && cloud && Environment.GetEnvironmentVariable("TV_QA_RECEPTION") == "1")
            {
                await NavigateAsync("cast", false);
                if (ContentFrame.Content is not CastPage receivePage) throw new InvalidOperationException("No receiver page");
                var clean = await receivePage.CheckReceptionAsync(root, () => Volatile.Read(ref audioChunks), Write, token);
                await NavigateAsync("vod", false);
                Write(new { completed = true, reception = true, clean });
                return;
            }
            if (origin is not null)
            {
                var url = pairedCast
                    ? new Uri(Environment.GetEnvironmentVariable("TV_QA_MEDIA")!).AbsoluteUri
                    : origin.SlowHls ? services.Cloud.ProxyMedia(new CloudPlayResult(origin.Url, new Dictionary<string, string>(), "application/vnd.apple.mpegurl"))
                    : services.Cloud.ProxyMedia(new CloudPlayResult(origin.Url, new Dictionary<string, string>(), "video/mp4")
                    { UseBoundedRanges = true });
                var request = new PlaybackRequest { Kind = PlaybackKind.Vod, Title = "QA Range", Url = url,
                    SiteKey = pairedCast ? "local" : "CloudFixture", VodId = id };
                if ((memory && hover || systemClock) && !pairedCast && !playerLayout && !lineRecovery &&
                    Environment.GetEnvironmentVariable("TV_QA_SPLIT_CLOCK") is { } network &&
                    network is "steady" or "short" or "long" or "early" or "audio" or "jitter" or "outage")
                {
                    var runId = Guid.NewGuid().ToString("N")[..12];
                    var fixture = $"http://127.0.0.1:41793/{network}-{runId}/";
                    string Route(string path) => services.Cloud.ProxyMedia(new CloudPlayResult(
                        fixture + path, new Dictionary<string, string>(),path == "video.mp4" ? "video/mp4" : "audio/mp4",
                        Path.GetExtension(path)) { UseBoundedRanges = true });
                    request.Url = Route("video.mp4");
                    request.MainVideoHeight = 1440;
                    request.CurrentStreamBandwidthBps = 26_000_000;
                    request.SeekOnAudioTrackChange = true;
                    request.AudioTracks = [new Uri(Route("a192.m4a")),new Uri(Route("a128.m4a")),new Uri(Route("a64.m4a"))];
                    var variants = Environment.GetEnvironmentVariable("TV_QA_AUDIO_VARIANTS") == "1";
                    if (variants) request.BiliAudioChoices = ["192", "128", "64"];
                    Write(new { splitClock = network, runId, audioTracks = request.AudioTracks.Count, variants });
                }
                if (playerLayout)
                {
                    request.Title = "沿着海岸向北 · 极光与星空的漫长冬夜（第 42 集）";
                    PlaybackLine SampleLine(string label) => new() { Name = label, Episodes = Enumerable.Range(1,122)
                        .Select(i => new Episode { Name = $"第{i:D3}集 · 跨越海岸的极光列车与漫长冬夜 4K.mp4", Url = url }).ToList() };
                    request.Lines = [SampleLine("原画 · 4K 超高清 · 高码率线路含多语言字幕与备选音轨"), SampleLine("高清")];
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
                if (memory && Environment.GetEnvironmentVariable("TV_QA_SEPARATE")=="1")
                {
                    await CheckSeparatePlaybackAsync(request,()=>services.Cloud.ProxyMedia(new CloudPlayResult(
                        origin.Url,new Dictionary<string,string>(),"video/mp4") { UseBoundedRanges=true }),root,
                        ()=>Interlocked.Read(ref signalFrames),Write,token);
                    Write(new { completed=true,separatePlayback=true });
                    return;
                }
                ViewModel.Play(request);
            }
            else
            {
                var config = await services.Config.LoadAsync();
                var site = config.Sites.Single(x => x.Key == key);
                await services.Vod.GetHomeAsync(site, token);
                Random? sampler = null;
                if (longForm)
                {
                    if (!memory) throw new InvalidOperationException("Long-form sampling must use PCM memory");
                    var pageNumber = int.Parse(Environment.GetEnvironmentVariable("TV_QA_SAMPLE_PAGE")!, System.Globalization.CultureInfo.InvariantCulture);
                    var seed = int.Parse(Environment.GetEnvironmentVariable("TV_QA_SAMPLE_SEED")!, System.Globalization.CultureInfo.InvariantCulture);
                    var rank = int.Parse(Environment.GetEnvironmentVariable("TV_QA_SAMPLE_RANK")!, System.Globalization.CultureInfo.InvariantCulture);
                    var candidates = (key, genre) switch
                    {
                        ("JPian", "drama" or "movie") => await services.Vod.GetCategoryAsync(site, genre == "drama" ? "2" : "1", pageNumber, token),
                        ("DMmodu", "animation") => await services.Vod.GetCategoryAsync(site, "5", pageNumber, token),
                        ("giri", "animation") => await services.Vod.SearchAsync(site, "劇場版", pageNumber, token),
                        _ => throw new InvalidOperationException("Unsupported long-form sample")
                    };
                    var pool = candidates.List.ToArray();
                    sampler = new Random(seed);
                    sampler.Shuffle(pool);
                    var chosen = pool.Where(x => !System.Text.RegularExpressions.Regex.IsMatch(x.Name,
                        "(?:AI|ＡＩ|短剧|微剧|竖屏|动态漫|解说|先导|预告)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        .ElementAtOrDefault(rank) ?? throw new InvalidOperationException("No matching sample");
                    id = chosen.Id;
                    var shortId = id.Split("$$$", 2)[0];
                    if (shortId.Length is 0 or > 15 || !shortId.All(char.IsAsciiDigit) ||
                        Environment.GetEnvironmentVariable("TV_QA_SAMPLE_ID") is { Length: > 0 } expected && expected != shortId)
                        throw new InvalidOperationException("Sample identity changed");
                    Write(new { genre, pageNumber, seed, rank, shortId, title = chosen.Name, population = pool.Length });
                }
                var item = await services.Vod.GetDetailAsync(site, id, token);
                var lines = PlaybackParsing.ParseLines(item).ToList();
                var line = longForm ? lines[int.Parse(Environment.GetEnvironmentVariable("TV_QA_SAMPLE_LINE")!, System.Globalization.CultureInfo.InvariantCulture)]
                    : lines.First(x => x.Episodes.Count > 0);
                var episode = sampler?.Next(line.Episodes.Count) ?? 0;
                if (longForm) Write(new { episode = episode + 1, episodes = line.Episodes.Count, line = lines.IndexOf(line) });
                ViewModel.Play(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, Title = item.Name, Url = line.Episodes[episode].Url, SiteKey = site.Key,
                    VodId = id, Item = item, Lines = lines, LineIndex = lines.IndexOf(line), EpisodeIndex = episode,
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
                    cleanup = player.CurrentRequest is { } active && services.HasCloud ? services.Cloud.GetHlsCleanupReport(active.Url) : null,
                    vm.CanSkipRepeat,
                    diag.HardwareDecoding, diag.HardwareDecoderUnavailable, diag.AudioLateDrops,
                    diag.AudioOutputFlushes, diag.AudioSilenceInserts, diag.VideoWidth, diag.VideoHeight,
                    stats.DisplayedPictures, stats.LostPictures, stats.PlayedAudioBuffers, stats.LostAudioBuffers,
                    pcmFrames = Interlocked.Read(ref pcmFrames), firstSignalFrame = Interlocked.Read(ref firstSignalFrame),
                    signalFrames = Interlocked.Read(ref signalFrames) });
            }
            if (systemClock)
            {
                var audible = Environment.GetEnvironmentVariable("TV_QA_AUDIBLE_PROBE") == "1";
                // Device queues make the volume command asynchronous. Measure onset
                // and the following full, uninterrupted window independently.
                var packets = 0;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool armed = false;
                long onsetMs = 0;
                int frames = 0, cycles = 0, peak = 0, quiet = 0, longest = 0;
                bool positive = false, metering = false;
                object sync = new();
                using var probe = new Services.AI.ProcessAudioLoopbackCapture(bytes =>
                {
                    Interlocked.Increment(ref packets);
                    lock (sync)
                    {
                        if (!metering)
                        {
                            if (armed && bytes.AsSpan().Length > 0)
                            {
                                foreach (var sample in System.Runtime.InteropServices.MemoryMarshal.Cast<byte,short>(bytes))
                                {
                                    if (Math.Abs((int)sample) <= 1) continue;
                                    signal.TrySetResult();
                                    break;
                                }
                            }
                            return;
                        }
                        foreach (var value in System.Runtime.InteropServices.MemoryMarshal.Cast<byte,short>(bytes))
                        {
                            var amplitude = Math.Abs((int)value);
                            peak = Math.Max(peak, amplitude);
                            quiet = amplitude <= 1 ? quiet + 1 : 0;
                            longest = Math.Max(longest,quiet);
                            if (value < -1) positive = false;
                            if (value > 1 && !positive) { ++cycles; positive = true; }
                            ++frames;
                        }
                    }
                }, processOnly: true);
                if (Environment.GetEnvironmentVariable("TV_QA_LATE_ENDPOINT") == "1")
                {
                    await WaitFor(x => x.AudioOutputUnavailable && x.State == VLCState.Playing &&
                        x.TimeMs > 0 && x.AudioTrack < 0, 20_000);
                    var muted = player.LastSnapshot;
                    await WaitFor(x => !x.AudioOutputUnavailable && x.AudioTrack >= 0 &&
                        x.State == VLCState.Playing && x.MediaGeneration == muted.MediaGeneration + 1 &&
                        x.TimeMs >= muted.TimeMs && !x.PositionPending, 28_000);
                    Write(new { recoveredEndpoint = true, mutedAt = muted.TimeMs, resumedAt = player.LastSnapshot.TimeMs });
                }
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs > 1200 && x.AudioTrack >= 0 && vm.IsPlaying, 28000);
                // Normal silent QA must not activate process audio capture. In
                // the explicit tone run, keep capture out of device startup.
                if (audible) probe.Start();
                if (vm.Volume != 0 || player.CurrentRequest?.AudioTracks.Count != 3 || ContentFrame.Content is not PlayerPage)
                    throw new InvalidOperationException("A muted split input in the real player page is required.");
                Sample("native-playing");
                var primary = player.LastSnapshot;
                using var nativeChain = await player.RetainPresentationProbeAsync(token);
                var interval = Stopwatch.StartNew();
                var chart = Environment.GetEnvironmentVariable("TV_QA_CLOCK_CHART") == "1";
                long resumeChartAt = -1;
                int shots = 0;
                async Task ProbeChart()
                {
                    var n = shots++;
                    var at = interval.ElapsedMilliseconds;
                    var time = player.LastSnapshot.TimeMs;
                    var ok = await player.TakeSnapshotAsync(Path.Combine(root,$"clock-{n}.png"),token);
                    Write(new { chartIndex=n,at,time,ok,done=interval.ElapsedMilliseconds });
                }
                var pausedOnce = false;
                int previousLoss = -1, previousAudioLoss = -1;
                long nextNetwork = 0;
                // A swap chain can present the same image repeatedly during a media
                // stall. Sample the media clock, decoder and audio buffers separately.
                long videoAt = 0, audioAt = 0, positionAt = 0, presentAt = 0;
                long maxPresentQuietMs = 0, maxSampleGapMs = 0, lastSample = 0;
                long maxAudioUncoveredMs = 0, maxAudioSnapshotGapMs = 0;
                long maxAudioNextReportMs = 0;
                var gaps = new List<(long Tick, int Played, long Missing, long First, bool Next)>();
                var previousPresent = nativeChain.LastPresentCount;
                long maxVideoQuietMs = 0, maxAudioQuietMs = 0, maxClockQuietMs = 0;
                long previousPosition = -1;
                int previousPresented = -1, previousPlayed = -1;
                var previousGeneration = primary.MediaGeneration;
                var exerciseRecovery = Environment.GetEnvironmentVariable("TV_QA_RECOVER_SPLIT") == "1";
                long recoveryAt = 0, recoveryPosition = 0, recoveredMs = 0;
                var batches = new Queue<(long Tick, int Played)>();
                var reopens = 0;
                var tail = new Queue<(long Tick, PlayerSnapshot Snap, int Played, int Lost, int Display, int VideoLost)>();
                long next = 0;
                while (interval.Elapsed.TotalSeconds < observe)
                {
                    var stamp = interval.ElapsedMilliseconds;
                    var current = player.LastSnapshot;
                    if (_closing || current.State is VLCState.Ended or VLCState.Error || vm.Volume != 0)
                        throw new InvalidOperationException("Playback interrupted or mute changed.");
                    if (chart && (shots == 0 && stamp > 4800 || shots == 1 && stamp > 5480 ||
                        pausedOnce && shots is >= 2 and < 7 && stamp >= resumeChartAt + (shots - 2) * 330 + 180))
                        await ProbeChart();
                    if (!pausedOnce && stamp > 5600 && current.IsPlaying && current.BufferingPercent >= 99.5f)
                    {
                        Sample("native-before-pause");
                        vm.TogglePauseCommand.Execute(null);
                        var sent = clock.ElapsedMilliseconds;
                        // During the 12.4s outage the native input may not be able to
                        // service its queue yet. The visible control must hold throughout.
                        await WaitFor(x =>
                        {
                            if (vm.IsPlaying)
                                throw new InvalidOperationException("The pause control reverted before acknowledgement.");
                            return x.State == VLCState.Paused;
                        }, Environment.GetEnvironmentVariable("TV_QA_SPLIT_CLOCK") == "outage" ? 16_000 : 8_000);
                        var pauseAckMs = clock.ElapsedMilliseconds - sent;
                        var parked = player.LastSnapshot.TimeMs;
                        await Task.Delay(975,token);
                        if (vm.IsPlaying || Math.Abs(player.LastSnapshot.TimeMs-parked)>200)
                            throw new InvalidOperationException("A recovery moved the paused playhead.");
                        vm.TogglePauseCommand.Execute(null);
                        pausedOnce = true;
                        resumeChartAt = interval.ElapsedMilliseconds;
                        videoAt = audioAt = positionAt = presentAt = lastSample = interval.ElapsedMilliseconds;
                        batches.Clear(); // the paused batch can straddle the entire pause
                        gaps.Clear();
                        Write(new { pauseAt = parked, pauseAckMs, pauseSentAt = stamp, resumeAt = resumeChartAt });
                        continue;
                    }
                    if (stamp >= next)
                    {
                        Sample("native-monitor");
                        next += 5000;
                    }
                    if (exerciseRecovery && recoveryAt == 0 && stamp > 14_000 && PlayerService.EligibleForAudioRepair(current))
                    {
                        await vm.ExerciseSplitRecoveryAsync(current, token);
                        if (player.LastSnapshot.MediaGeneration != current.MediaGeneration)
                        {
                            recoveryAt = stamp;
                            recoveryPosition = current.TimeMs;
                            Write(new { recoveryAt, recoveryPosition, current.AudioTrack, current.MediaGeneration });
                        }
                        continue;
                    }
                    if (recoveryAt != 0 && recoveredMs == 0 && current.State == VLCState.Playing &&
                        current.AudioTrack >= 0 && !current.PositionPending && current.TimeMs > recoveryPosition + 150)
                    {
                        recoveredMs = stamp - recoveryAt;
                        Write(new { recoveredMs, current.TimeMs, current.AudioTrack });
                    }
                    // libvlc_media_get_stats advances in demux batches. Time
                    // unchanged samples separately from DXGI presentation gaps.
                    var presented = nativeChain.LastPresentCount;
                    maxSampleGapMs = Math.Max(maxSampleGapMs, stamp - lastSample);
                    lastSample = stamp;
                    if (presented != previousPresent) presentAt = stamp;
                    maxPresentQuietMs = Math.Max(maxPresentQuietMs, stamp - presentAt);
                    previousPresent = presented;
                    using var activeMedia = player.MediaPlayer.Media;
                    if (activeMedia != null)
                    {
                        var stats = activeMedia.Statistics;
                        if (current.MediaGeneration != previousGeneration)
                        {
                            reopens++;
                            Write(new { reopenAt = stamp, current.TimeMs, previousGeneration, current.MediaGeneration });
                            previousGeneration = current.MediaGeneration;
                            batches.Clear();
                            gaps.Clear();
                        }
                        if (stats.DisplayedPictures != previousPresented) videoAt = stamp;
                        if (stats.PlayedAudioBuffers != previousPlayed)
                        {
                            // Compare complete intervals between reported batches.
                            // After a pause the first update includes pre-pause PCM.
                            // Keep the raw quiet time as an independent stall check.
                            if (stats.PlayedAudioBuffers < previousPlayed) { batches.Clear(); gaps.Clear(); }
                            Write(new { audioAt = stamp, stats.PlayedAudioBuffers, stats.DisplayedPictures,
                                presents = presented, current.TimeMs, current.BufferingPercent, current.MediaGeneration });
                            if (batches.Count == 3)
                            {
                                var start = batches.Dequeue();
                                var coveredMs = (stats.PlayedAudioBuffers - start.Played) * 1024L * 1000 / 48000;
                                var missing = stamp - start.Tick - coveredMs;
                                if (missing > maxAudioSnapshotGapMs && missing > 250)
                                    Write(new { gapAt = stamp, start.Tick, start.Played, stats.PlayedAudioBuffers, coveredMs, missing });
                                // LibVLC can publish a partial AAC batch, then its remainder
                                // before the next one-second statistics interval. Record both
                                // peaks. Validate each origin over one full interval, never
                                // restart the clock at the partial publication.
                                maxAudioSnapshotGapMs = Math.Max(maxAudioSnapshotGapMs, missing);
                                for (var i = gaps.Count - 1; i >= 0; i--)
                                {
                                    var prior = gaps[i];
                                    var delivered = (stats.PlayedAudioBuffers - prior.Played) * 1024L * 1000 / 48000;
                                    var residual = Math.Min(prior.Missing, stamp - prior.Tick - delivered);
                                    if (prior.Next) maxAudioNextReportMs = Math.Max(maxAudioNextReportMs, residual);
                                    if (stamp - prior.First < 1000 && residual > 0)
                                    {
                                        gaps[i] = (prior.Tick, prior.Played, residual, prior.First, false);
                                        continue;
                                    }
                                    maxAudioUncoveredMs = Math.Max(maxAudioUncoveredMs, residual);
                                    gaps.RemoveAt(i);
                                }
                                if (missing > 0) gaps.Add((start.Tick, start.Played, missing, stamp, true));
                            }
                            batches.Enqueue((stamp, stats.PlayedAudioBuffers));
                            audioAt = stamp;
                        }
                        if (current.TimeMs != previousPosition) positionAt = stamp;
                        maxVideoQuietMs = Math.Max(maxVideoQuietMs,stamp-videoAt);
                        maxAudioQuietMs = Math.Max(maxAudioQuietMs,stamp-audioAt);
                        maxClockQuietMs = Math.Max(maxClockQuietMs,stamp-positionAt);
                        previousPresented = stats.DisplayedPictures;
                        previousPlayed = stats.PlayedAudioBuffers;
                        previousPosition = current.TimeMs;
                        while (tail.Count > 0 && stamp - tail.Peek().Tick > 20_000) tail.Dequeue();
                        if (stamp >= nextNetwork)
                        {
                            Write(new { networkAt = stamp, current.TimeMs, current.BufferingPercent,
                                presents = presented, stats.DisplayedPictures, stats.PlayedAudioBuffers, vm.AdaptiveTelemetrySummary });
                            nextNetwork = stamp + (stamp < 25000 ? 750 : 2500);
                        }
                        if (stats.LostPictures != previousLoss || stats.LostAudioBuffers != previousAudioLoss)
                        {
                            previousLoss = stats.LostPictures;
                            previousAudioLoss = stats.LostAudioBuffers;
                            Write(new { changeAt = stamp, pausedOnce, current.TimeMs, current.MediaGeneration,
                                current.BufferingPercent, stats.LostPictures, stats.DisplayedPictures,
                                stats.PlayedAudioBuffers, stats.LostAudioBuffers, current.AudioClock });
                        }
                        tail.Enqueue((stamp,current,stats.PlayedAudioBuffers,stats.LostAudioBuffers,stats.DisplayedPictures,stats.LostPictures));
                    }
                    await Task.Delay(85,token);
                }
                if (exerciseRecovery && (recoveredMs == 0 || player.LastSnapshot.MediaGeneration != primary.MediaGeneration + 1 ||
                    player.LastSnapshot.AudioTrack != primary.AudioTrack))
                    throw new InvalidOperationException("Expected recovery at the original playhead with the same soundtrack.");
                var a = tail.Peek();
                var b = tail.Last();
                if (!pausedOnce || !b.Snap.IsPlaying || a.Snap.MediaGeneration != b.Snap.MediaGeneration ||
                    b.Tick - a.Tick < 19_000 || b.Snap.AudioTrack < 0 ||
                    player.CurrentRequest?.AudioTracks.Count != 3 || ContentFrame.Content is not PlayerPage)
                    throw new InvalidOperationException("Native playback did not settle on the selected split track.");
                if (audible)
                {
                    // Do not sound the test cue unless the process-only meter is already running.
                    var recent = Volatile.Read(ref packets);
                    await Task.Delay(500,token);
                    if (recent < 20 || probe.Completion.IsCompleted || Volatile.Read(ref packets) - recent < 2)
                        throw new InvalidOperationException("Process audio meter inactive, staying muted.");
                    try
                    {
                        var change = clock.ElapsedMilliseconds;
                        lock (sync) armed = true;
                        vm.Volume = 8;
                        await signal.Task.WaitAsync(TimeSpan.FromMilliseconds(1200),token);
                        onsetMs = clock.ElapsedMilliseconds - change;
                        lock (sync) metering = true;
                        await Task.Delay(2800,token);
                    }
                    finally
                    {
                        vm.Volume = 0;
                        lock (sync) { metering = false; armed = false; }
                    }
                    Write(new { processTone = true, volume = 8, onsetMs, frames, peak, cycles,
                        hz = (int)Math.Round(cycles * 16000d / Math.Max(frames,1)), longestQuietMs = longest / 16d });
                }
                Write(new { completed = true, systemOutput = true, volume = vm.Volume, generation = b.Snap.MediaGeneration,
                    backend = player.AudioBackendLabel, late = b.Snap.AudioClock.Late, flush = b.Snap.AudioClock.Flush,
                    reopens, recoveredMs, maxClockQuietMs, maxVideoQuietMs, maxAudioQuietMs, maxAudioSnapshotGapMs, maxAudioNextReportMs, maxAudioUncoveredMs, maxPresentQuietMs, maxSampleGapMs,
                    advanceMs = b.Snap.TimeMs-primary.TimeMs, tailMs = b.Snap.TimeMs-a.Snap.TimeMs,
                    silence = b.Snap.AudioClock.Silence, drift = b.Snap.AudioClock.Drift, lostPictures = b.VideoLost,
                    lostAudio = b.Lost, tailPicturesLost = b.VideoLost-a.VideoLost,
                    tailLate = b.Snap.AudioClock.Late-a.Snap.AudioClock.Late,
                    tailFlush = b.Snap.AudioClock.Flush-a.Snap.AudioClock.Flush,
                    tailSilence = b.Snap.AudioClock.Silence-a.Snap.AudioClock.Silence,
                    tailPlayed = b.Played-a.Played, tailLost = b.Lost-a.Lost, tailDisplay = b.Display-a.Display });
                return;
            }
            if (pairedCast)
            {
                await WaitFor(x => x.State == VLCState.Playing && x.TimeMs >= 1200 && x.AudioTrack >= 0 && vm.IsPlaying, 16000);
                if (ContentFrame.Content is not PlayerPage castPage) throw new InvalidOperationException("No player page");
                await CheckPairedMediaAsync(castPage, root, Write, token);
                Write(new { completed = true, pairedCast });
                return;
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
                    if (renderFrame)
                    {
                        if (!_compact && memory) {
                            await surface.VerifyPlaylistLayoutAsync(Write, target => RenderTestPanelAsync(root, "episodes-XAML-" + name, target, Write), token);
                            await surface.VerifyPointerAndLevelAsync(Write, token);
                        }
                        await CaptureRootAsync(root, "player-" + name, 120, Write);
                    }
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
                if (renderFrame && memory)
                {
                    vm.Rate = 1.5;
                    await WaitFor(x => x.State == VLCState.Playing && Math.Abs(x.Rate - 1.5) < 0.01, 5000);
                    vm.TogglePauseCommand.Execute(null);
                    await WaitFor(x => x.State == VLCState.Paused && !vm.IsPlaying, 5000);
                    await Task.Delay(280, token);
                    var paused = player.LastSnapshot;
                    var original = player.CurrentRequest?.Url;
                    Write(new { decoderCheck = "before", paused.MediaGeneration, paused.TimeMs, paused.Rate, paused.AudioTrack, paused.SubtitleTrack });
                    await surface.ClickDecoderPreferenceAsync(Write, token);
                    await WaitFor(x => x.MediaGeneration > paused.MediaGeneration &&
                        x.State == VLCState.Paused && !x.PositionPending, 12000);
                    await Task.Delay(500, token);
                    var switched = player.LastSnapshot;
                    Write(new { decoderCheck = "paused", switched.MediaGeneration, switched.TimeMs, switched.Rate,
                        switched.AudioTrack, switched.SubtitleTrack, player.HardwareDecoding, vm.IsPlaying });
                    if (player.HardwareDecoding != software || vm.IsPlaying || switched.State != VLCState.Paused ||
                        original != player.CurrentRequest?.Url || Math.Abs(switched.TimeMs - paused.TimeMs) > 1300)
                        throw new InvalidOperationException("Decoder switch changed position, playback state or source.");
                    vm.TogglePauseCommand.Execute(null);
                    await WaitFor(x => x.State == VLCState.Playing && vm.IsPlaying && x.AudioTrack == paused.AudioTrack &&
                        x.SubtitleTrack == paused.SubtitleTrack && x.TimeMs > paused.TimeMs + 1000 && Math.Abs(x.Rate - 1.5) < .01, 11000);
                    var first = player.LastSnapshot;
                    await surface.ClickDecoderPreferenceAsync(Write, token);
                    await WaitFor(x => x.State == VLCState.Playing && vm.IsPlaying && x.MediaGeneration > first.MediaGeneration &&
                        !x.PositionPending && x.TimeMs > first.TimeMs + 1000 && Math.Abs(x.Rate - 1.5) < .01 &&
                        x.AudioTrack == paused.AudioTrack && x.SubtitleTrack == paused.SubtitleTrack, 13000);
                    var again = player.LastSnapshot;
                    if (player.HardwareDecoding == software || original != player.CurrentRequest?.Url ||
                        PlaybackFeatures.IsEnabled(services.Database,PlaybackFeatures.HardwareKey) == software)
                        throw new InvalidOperationException("Original decoder preference was not applied and stored.");
                    Write(new { decoderCheck = "playing", again.MediaGeneration, again.TimeMs, again.Rate,
                        again.AudioTrack, again.SubtitleTrack, player.HardwareDecoding, vm.IsPlaying });
                }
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
            using var desktopTiming = memory && Environment.GetEnvironmentVariable("TV_QA_NATIVE_LOG") == "1"
                ? new DesktopTimeProbe() : null;
            if (longForm && player.LastSnapshot.LengthMs <= 1_800_000)
                throw new InvalidOperationException("Sample must exceed 30 minutes in the player");
            // Start the observer only after the real render endpoint has opened. Activating
            // process loopback and the render client together can stall a cold audio service.
            // No opening signal is inferred. The first required signal precedes hover/pause.
            capture?.Start();
            if (observe > 0)
            {
                // Only one heartbeat per minute, no UI captures. Record the UI
                // dispatcher, the decoder and GC independently for naturally occurring stalls.
                using var probe = new WindowTimerProbe();
                long maxPresentReadMs = 0, maxNativeStatsMs = 0;
                using var tracked = player.MediaPlayer.Media!;
                var enhanced = vm.ActiveVideoRenderer;
                // The two render paths own distinct swap chains. Count only completed
                // Present calls for the surface actually attached to the player.
                var renderProbe = enhanced is null ? "DXGI" : "frame queue";
                using var presentation = enhanced != null ? null : await player.RetainPresentationProbeAsync(token);
                int ReadRendered() => enhanced?.RenderedForProbe ?? presentation!.LastPresentCount;
                var firstCount = ReadRendered();
                var lastCount = firstCount;
                var previous = tracked.Statistics;
                var startPosition = player.LastSnapshot.TimeMs;
                var previousTime = startPosition;
                var maxClockJumpMs = 0L;
                var startFrames = Interlocked.Read(ref pcmFrames);
                var baseline = clock.ElapsedMilliseconds;
                var tick = baseline;
                var checkpoint = baseline;
                var initialGeneration = player.LastSnapshot.MediaGeneration;
                var maxPcmAgeMs = 0L;
                var picture = tick;
                var gc = GC.GetTotalPauseDuration();
                var refresh = tick;
                long maxUiMs = 0, maxPictureGapMs = 0, maxStatsMs = 0, maxReadMs = 0;
                int checks = 0;
                var anomalies = new List<object>();
                while (player.LastSnapshot.TimeMs < observe * 1000 + (longForm ? startPosition : 0) ||
                       longForm && clock.ElapsedMilliseconds - baseline < observe * 1000 || !vm.CanSeekTimeline)
                {
                    await Task.Delay(75, token);
                    var now = clock.ElapsedMilliseconds;
                    var presented = ReadRendered();
                    var afterPresent = clock.ElapsedMilliseconds;
                    var stats = tracked.Statistics;
                    var afterStats = clock.ElapsedMilliseconds;
                    maxPresentReadMs = Math.Max(maxPresentReadMs, afterPresent - now);
                    maxNativeStatsMs = Math.Max(maxNativeStatsMs, afterStats - afterPresent);
                    var currentTime = player.LastSnapshot.TimeMs;
                    maxClockJumpMs = Math.Max(maxClockJumpMs, Math.Abs((currentTime - previousTime) - (now - tick)));
                    previousTime = currentTime;
                    if (longForm && player.LastSnapshot.MediaGeneration != initialGeneration)
                    {
                        Write(new { interrupted = now - baseline, initialGeneration, player.LastSnapshot.MediaGeneration,
                            lastMediaMs = currentTime, maxUiMs, maxPictureGapMs, maxPresentReadMs, maxNativeStatsMs, probe.LongestMs });
                        throw new InvalidOperationException("Continuous playback changed the media session");
                    }
                    if (memory) maxPcmAgeMs = Math.Max(maxPcmAgeMs, now - Interlocked.Read(ref lastPcmAt));
                    if (longForm && now - checkpoint >= 60_000)
                    {
                        checkpoint = now;
                        Write(new { heartbeat = now - baseline, player.LastSnapshot.TimeMs, stats.DisplayedPictures, stats.LostPictures,
                            stats.PlayedAudioBuffers, stats.LostAudioBuffers, maxUiMs, maxPictureGapMs,
                            maxPresentReadMs, maxNativeStatsMs, probe.LongestMs, maxReadMs, maxClockJumpMs,
                            pcmMs = (Interlocked.Read(ref pcmFrames) - startFrames) / 48.0,
                            mediaMs = currentTime - startPosition, maxPcmAgeMs, signalFrames = Interlocked.Read(ref signalFrames) });
                    }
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
                    {
                        var anomaly = new
                        {
                            at = DateTimeOffset.UtcNow, now, ui, gap, presented,
                            presentMs = afterPresent - now, nativeMs = afterStats - afterPresent,
                            maxPresentReadMs, maxNativeStatsMs, probe.LongestMs,
                            gcMs = (GC.GetTotalPauseDuration() - gc).TotalMilliseconds,
                            player.LastSnapshot.TimeMs, stats.DecodedVideo, stats.DisplayedPictures,
                            stats.LostPictures, stats.PlayedAudioBuffers, stats.LostAudioBuffers
                        };
                        anomalies.Add(anomaly);
                        Write(new { anomaly });
                    }
                    // LibVLC refreshes cumulative statistics in batches. Use DXGI
                    // Present counts for timing and keep decoder counters for losses.
                    if (stats.DisplayedPictures != previous.DisplayedPictures) refresh = now;
                    if (presented != lastCount) picture = now;
                    lastCount = presented;
                    tick = now;
                    previous = stats;
                }
                if (vm.ActiveVideoRenderer != enhanced) throw new InvalidOperationException("Video renderer changed");
                    Write(new { continuous = observe, renderProbe, enhanced?.DroppedFrames, checks, maxPresentReadMs, maxNativeStatsMs, probe.LongestMs, maxUiMs, maxPictureGapMs, maxReadMs, maxStatsMs, maxPcmAgeMs,
                    wallMs = clock.ElapsedMilliseconds - baseline, maxClockJumpMs,
                    presents = lastCount - firstCount, mediaMs = player.LastSnapshot.TimeMs - startPosition,
                    decodedPcmMs = memory ? (Interlocked.Read(ref pcmFrames) - startFrames) / 48.0 : (double?)null,
                    pauseMs = (GC.GetTotalPauseDuration() - gc).TotalMilliseconds, anomalies });
            if (enhanced?.DroppedFrames > 0)
                throw new InvalidOperationException($"Enhanced renderer lost {enhanced.DroppedFrames} frames");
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
            if (origin?.SlowHls == true)
            {
                await WaitFor(x => origin.StallInProgress && x.TimeMs > 17300, 4300);
                Write(new { stalledSegment = 5, player.LastSnapshot.TimeMs });
                if (Environment.GetEnvironmentVariable("TV_QA_STOP_STALLED") == "1")
                {
                    var stopStart = clock.ElapsedMilliseconds;
                    await player.StopAsync();
                    var stopMs = clock.ElapsedMilliseconds - stopStart;
                    if (player.CurrentRequest != null || player.LastSnapshot.State != VLCState.Stopped || stopMs > 2500)
                        throw new InvalidOperationException("Stop waited for obsolete HLS data");
                    Write(new { completed = true, stopMs });
                    return;
                }
            }
            // A demux position acknowledgement can precede a new frame. Count
            // completed presents on the actual surface until each transition settles.
            var transitionRenderer = vm.ActiveVideoRenderer;
            using var transitionChain = transitionRenderer != null ? null : await player.RetainPresentationProbeAsync(token);
            int Presented() => transitionRenderer?.RenderedForProbe ?? transitionChain!.LastPresentCount;
            async Task CheckTransitionAsync(string transition, long issued, Func<PlayerSnapshot, bool> settled, int limitMs)
            {
                var first = Presented();
                var last = first;
                long frameAt = 0, firstMs = -1, maxGap = 0;
                await WaitFor(x =>
                {
                    var count = Presented();
                    var now = clock.ElapsedMilliseconds;
                    if (frameAt > 0) maxGap = Math.Max(maxGap, now - frameAt);
                    if (count != last && x.State == VLCState.Playing && !x.PositionPending)
                    {
                        if (frameAt == 0) firstMs = now - issued;
                        frameAt = now;
                    }
                    last = count;
                    return frameAt > 0 && settled(x) && count - first >= 2;
                }, limitMs);
                if (vm.ActiveVideoRenderer != transitionRenderer)
                    throw new InvalidOperationException("Transition output changed");
                Write(new { transition, firstMs, maxGap, presents = last - first, drops = transitionRenderer?.DroppedFrames });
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
                // Position, actual frame presentation and PCM are independent.
                var phase = target > 0.5 ? "forward" : "backward";
                using var current = player.MediaPlayer.Media!;
                var pictures = current.Statistics.DisplayedPictures;
                var frames = Interlocked.Read(ref pcmFrames);
                bool advancing = !memory;
                await CheckTransitionAsync(phase, issued, x =>
                {
                    if (!advancing && x.State == VLCState.Playing && x.TimeMs > landed + 150 &&
                        current.Statistics.DisplayedPictures > pictures && Interlocked.Read(ref pcmFrames) > frames)
                    {
                        advancing = true;
                        Write(new { target, progressMs = clock.ElapsedMilliseconds - issued });
                        if (origin?.SlowHls == true && target > 0.5)
                        {
                            Write(new { origin.TargetArrivedDuringStall });
                            if (!origin.TargetArrivedDuringStall || clock.ElapsedMilliseconds - issued > 3500)
                                throw new InvalidOperationException("New seek waited behind obsolete HLS data");
                        }
                    }
                    return advancing && x.AudioTrack >= 0 && x.TimeMs > landed + 2100;
                }, 9000);
                Sample(phase);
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
            var resumeAt = clock.ElapsedMilliseconds;
            vm.TogglePauseCommand.Execute(null);
            await CheckTransitionAsync("resumed", resumeAt, x => !x.PositionPending && x.SeekGeneration == 17 && x.State == VLCState.Playing &&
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
        internal async Task CheckCaptionOverlayAsync(string root,
            Func<string,Microsoft.UI.Xaml.FrameworkElement,Task> capture,CancellationToken token)
        {
            var source=Path.Combine(root,"caption.vtt");
            var export=Path.Combine(root,"export.srt");
            await File.WriteAllTextAsync(source,"WEBVTT\n\n00:00:01.000 --> 00:01:10.000\n早晨的风吹过山谷\n",token);
            if (!await ViewModel.AddSubtitleAsync(new Uri(source))) throw new InvalidOperationException("VTT not loaded");
            ViewModel.SetSubtitleDelay(-250);
            ViewModel.SetSubtitleSpeedLive(1.25);
            await App.Services.Database.SetSettingsAsync([("subTone","1"),("subBold","true"),("subSize","21.75")],token);
            await Task.Delay(550,token);
            if (CaptionBox.Visibility!=Microsoft.UI.Xaml.Visibility.Visible || CaptionLine.Text!="早晨的风吹过山谷" ||
                CaptionLine.FontSize!=21.75 || ViewModel.Service.LastSnapshot.SubtitleTrack>=0)
                throw new InvalidOperationException("Unified subtitle overlay");
            await capture("separate-caption",RootGrid);
            if (!await ViewModel.ExportSubtitleToAsync(export) ||
                !File.ReadAllText(export).Contains("00:00:00,550 --> 00:00:55,750",StringComparison.Ordinal))
                throw new InvalidOperationException("Wrong export timing");
            await OpenSubtitleSettingsAsync(SubtitleSettingsButton);
            await Task.Delay(360,token);
            if (_subtitleFlyout?.Content is not Microsoft.UI.Xaml.FrameworkElement panel || !panel.IsLoaded)
                throw new InvalidOperationException("Cannot open subtitle settings");
            await capture("separate-subtitles",panel);
            _subtitleFlyout.Hide();
            await ViewModel.SelectTrackAsync(true,-1);
            if (ViewModel.HasTextOverlay || CaptionBox.Visibility==Microsoft.UI.Xaml.Visibility.Visible)
                throw new InvalidOperationException("Stale captions");
        }

        internal async Task<int> CheckPreferenceRefreshAsync(CancellationToken token)
        {
            await ReadDanmakuPreferencesAsync();
            _danmaku = _danmaku with { Size = 21.875 };
            QueueSaveDanmakuPreferences();
            var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SyncItem Choice(string id,string value) => new((int)LinkScope.Preferences,id,at,Value:value);
            var merged = await App.Services.Database.ApplyLinkedAsync(
                [Choice("dm.opacity","0.7234"),Choice("speed","1.25"),Choice("seek","10"),
                 Choice("dm.advanceMs","-563"),Choice("playback.skipEnabled","false")],
                new Dictionary<string,SourceSite>(),token);
            if (merged.Count!=5) throw new InvalidOperationException("Incoming preferences");
            await VerifyReloadedPreferencesAsync(token);
            if (App.Services.Database.TryGetCachedSetting("dm.size")!="21.875") throw new InvalidOperationException("Local edit lost");
            return merged.Count;
        }

        internal async Task VerifyReloadedPreferencesAsync(CancellationToken token)
        {
            for (var i=0;i<60;i++)
            {
                if (_danmakuPrefsLoaded && _danmaku.Size == 21.875 && _danmaku.Opacity == .7234 &&
                    Math.Abs(_danmaku.TimeOffsetSeconds + .563) < .0001 && ViewModel.Rate == 1.25 &&
                    ViewModel.SeekStepSeconds == 10 && !ViewModel.SkipEnabled) return;
                await Task.Delay(50,token);
            }
            throw new InvalidOperationException("Incomplete preference refresh");
        }

        internal async Task CheckCommentStylesAsync(Func<Microsoft.UI.Xaml.FrameworkElement,Task> capture,CancellationToken token)
        {
            await OpenDanmakuSettingsAsync(DanmakuToggleButton);
            await Task.Delay(440,token);
            try
            {
                if (_danmakuFlyout?.Content is not Microsoft.UI.Xaml.FrameworkElement panel || !panel.IsLoaded || panel.ActualWidth<200)
                    throw new InvalidOperationException("Missing style controls");
                await capture(panel);
            }
            finally { _danmakuFlyout?.Hide(); }
        }
    }

    public sealed partial class SearchPage
    {
        internal void VerifySuggestionExit()
        {
            var feedback = App.Window.PointerFeedback;
            _pointerOverSuggestions = true;
            feedback.Observe(SuggestionsOverlay);
            feedback.Observe(QueryBox);
            if (_pointerOverSuggestions) throw new InvalidOperationException("search retained a lost pointer");
            feedback.Clear();
        }
    }

    public sealed partial class CastPage
    {
        internal async Task VerifyDockExitAsync(Action<object> write)
        {
            var feedback = App.Window.PointerFeedback;
            _overDock = true;
            feedback.Observe(PreviewDock);
            feedback.Observe(PreviewFrame);
            if (_overDock) throw new InvalidOperationException("cast retained a lost pointer");
            feedback.Clear();
            if (_playing != null) throw new InvalidOperationException("cast fixture is not idle");
            var original = VolumeSlider.Value;
            try
            {
                VolumeFlyout.ShowAt(this);
                await Task.Delay(300);
                foreach (var level in new[] { 0, 7, 68, 100 })
                {
                    VolumeSlider.Value = level;
                    await Task.Delay(40);
                    var text = MainWindow.LayoutElements(ReceiverVolumeLevel).OfType<Microsoft.UI.Xaml.Controls.TextBlock>()
                        .Single(t => t.Name == "VolumeFigureText");
                    if (text.Text != $"{level}%" || text.ActualWidth <= 0 || text.IsTextTrimmed || VolumeSlider.IsThumbToolTipEnabled)
                        throw new InvalidOperationException("cast volume level mismatch");
                    write(new { castLevel = level, text.Text, text.ActualWidth });
                }
            }
            finally
            {
                VolumeSlider.Value = original;
                VolumeFlyout.Hide();
            }
        }
    }

    public sealed partial class PlayerPage
    {
        private Windows.Foundation.Point? _testHover;

        internal async Task ClickDecoderPreferenceAsync(Action<object> write, CancellationToken token)
        {
            ShowControls();
            try
            {
                PlaybackOptionsFlyout.ShowAt(PlaybackOptionsButton);
                for (int tick = 0; tick < 50 && !(PlaybackOptionsFlyout.IsOpen && ColorEnhancementMenu.ActualWidth > 0); tick++)
                    await Task.Delay(50, token);
                if (!PlaybackOptionsFlyout.IsOpen || ColorEnhancementMenu.ActualWidth <= 0)
                    throw new InvalidOperationException("No playback options");
                var parent = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(ColorEnhancementMenu);
                var expand = (Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider)parent.GetPattern(
                    Microsoft.UI.Xaml.Automation.Peers.PatternInterface.ExpandCollapse);
                expand.Expand();
                var item = (Microsoft.UI.Xaml.Controls.ToggleMenuFlyoutItem)ColorEnhancementMenu.Items[0];
                for (int tick = 0; tick < 50 && item.ActualWidth <= 0; tick++) await Task.Delay(50, token);
                await Task.Delay(260, token);
                if (!item.IsEnabled || item.ActualWidth <= 0 || item.IsChecked != ViewModel.Service.HardwareDecoding ||
                    !ColorEnhancementMenu.Items.OfType<Microsoft.UI.Xaml.Controls.MenuFlyoutItem>()
                        .Any(row => row.Text.Contains(ViewModel.RendererName, StringComparison.Ordinal)))
                    throw new InvalidOperationException("Decoder and renderer are not available in the open menu.");
                write(new { menu = ColorEnhancementMenu.Text, item.Text, item.IsChecked, item.ActualWidth, ViewModel.RendererName });
                // The popup owns this presenter. Check its live item bounds without moving it
                // into another XAML parent (RenderTargetBitmap cannot render an open popup).
                Microsoft.UI.Xaml.DependencyObject? p = item;
                while (p is not null && p is not Microsoft.UI.Xaml.Controls.MenuFlyoutPresenter)
                    p = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(p);
                if (p is not Microsoft.UI.Xaml.FrameworkElement block) throw new InvalidOperationException("No decoder presenter");
                foreach (var element in ColorEnhancementMenu.Items.Where(x => x is not Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator))
                {
                    var origin = element.TransformToVisual(block).TransformPoint(default);
                    if (element.ActualWidth < 40 || origin.X < -1 || origin.X + element.ActualWidth > block.ActualWidth + 1)
                        throw new InvalidOperationException("Decoder row clipped");
                }
                var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(item);
                var toggle = (Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer.GetPattern(
                    Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle);
                toggle.Toggle();
                await Task.Delay(100, token);
            }
            finally { PlaybackOptionsFlyout.Hide(); }
        }

        internal async Task VerifyPlaylistLayoutAsync(Action<object> write, Func<Microsoft.UI.Xaml.FrameworkElement, Task> capture, CancellationToken token)
        {
            ShowControls();
            try
            {
                PlaylistFlyout.ShowAt(PlaylistButton);
                for (int tick = 0; tick < 50 && !(PlaylistFlyout.IsOpen && PlaylistSort.ActualWidth > 0); tick++)
                    await Task.Delay(25, token);
                Microsoft.UI.Xaml.DependencyObject? parent = PlaylistSort;
                while (parent != null && parent is not Microsoft.UI.Xaml.Controls.FlyoutPresenter)
                    parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent);
                if (parent is not Microsoft.UI.Xaml.Controls.FlyoutPresenter host)
                    throw new InvalidOperationException("No visible playlist flyout presenter");
                foreach (var viewport in new[] { ActualWidth, 3840d })
                {
                    SizePlaylist(viewport);
                    await Task.Delay(280, token);
                    host.UpdateLayout();
                    var right = host.ActualWidth - host.Padding.Right - host.BorderThickness.Right;
                    var bottom = host.ActualHeight - host.Padding.Bottom - host.BorderThickness.Bottom;
                    foreach (var child in new Microsoft.UI.Xaml.FrameworkElement[]
                             { PlaylistLineChoice, PlaylistQuery, PlaylistSort, PlaylistRange, PlaylistEpisodes })
                    {
                        var p = child.TransformToVisual(host).TransformPoint(new Windows.Foundation.Point());
                        var dx = p.X + child.ActualWidth - right;
                        var dy = p.Y + child.ActualHeight - bottom;
                        write(new { playlist = child.Name, viewport, host = host.ActualWidth, right, p.X, p.Y,
                            child.ActualWidth, child.ActualHeight, dx, dy });
                        if (!child.IsLoaded || child.ActualWidth < 1 || child.ActualHeight < 1 ||
                            p.X < host.Padding.Left - 1 || p.Y < host.Padding.Top - 1 || dx > 1 || dy > 1)
                            throw new InvalidOperationException("Playlist clips " + child.Name);
                    }
                }

                var wasReversed = _playlistReversed;
                var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(PlaylistSort);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                    Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                await Task.Delay(180, token);
                if (_playlistReversed == wasReversed || PlaylistSort.Content as string != (_playlistReversed ? "正序" : "倒序") ||
                    PlaylistEpisodes.Items.Count != 50) throw new InvalidOperationException("Playlist sorting lost its page");
                PlaylistQuery.Text = "042";
                await Task.Delay(140, token);
                if (PlaylistEpisodes.Items.Count != 1 || PlaylistEpisodes.Items[0] is not Episode e || !e.Name.Contains("042"))
                    throw new InvalidOperationException("Playlist did not filter the current line");
                PlaylistQuery.Text = "";
                if (_playlistReversed != wasReversed) OnPlaylistSort(PlaylistSort,new Microsoft.UI.Xaml.RoutedEventArgs());
                var desired = Math.Min(host.ActualWidth, ActualWidth < 1100 ? 350 : 490);
                PlaylistFlyout.Hide();
                await Task.Delay(300,token);
                if (PlaylistFlyout.IsOpen) throw new InvalidOperationException("Playlist did not close");
                var parentData = PlayerPlaylistPanel.DataContext;
                PlaylistFlyout.Content = null;
                if (ReferenceEquals(host.Content,PlayerPlaylistPanel)) host.Content = null;
                var inline = new Microsoft.UI.Xaml.Controls.FlyoutPresenter
                {
                    Style = PlaylistFlyout.FlyoutPresenterStyle,
                    RequestedTheme = Microsoft.UI.Xaml.ElementTheme.Dark,
                    DataContext = parentData ?? ViewModel,
                    Width = desired
                };
                try
                {
                    inline.Content = PlayerPlaylistPanel;
                    UpdatePlaylist(false);
                    // Render also in the previously measured small viewport. A fixed-width
                    // child used to clip the sort button even inside the same presenter style.
                    await capture(inline);
                }
                finally
                {
                    inline.Content = null;
                    PlaylistFlyout.Content = PlayerPlaylistPanel;
                    PlaylistEpisodes.ItemsSource = null;
                    _playlistRows = [];
                }
            }
            finally
            {
                PlaylistFlyout.Hide();
                await Task.Delay(200, token);
            }
        }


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

        internal async Task VerifyPointerAndLevelAsync(Action<object> write, CancellationToken token)
        {
            var buttons = new Microsoft.UI.Xaml.Controls.Control[] { SkipButton, PlaylistButton, SubtitleSettingsButton,
                DanmakuToggleButton, FullScreenButton, RateButton, QualityButton, PlayerBackButton, PlaybackOptionsButton,
                InlineMute, VolumeButton, CastButton, PiPButton };
            int count = 0;
            foreach (var button in buttons)
            {
                if (!button.IsEnabled || !button.IsLoaded || button.ActualWidth < 1 ||
                    button.Visibility != Microsoft.UI.Xaml.Visibility.Visible) continue;
                Controls.GlassOpticsEngine.CheckPointerExit(button, ProgressRow);
                count++;
            }
            if (count < 7) throw new InvalidOperationException("too few active hover probes");
            var inline = InlineSound.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
            var original = ViewModel.Volume;
            if (CastButton.IsLoaded && CastButton.ActualWidth > 1 && CastButton.IsEnabled)
            {
                for (var cycle = 0; cycle < 2; cycle++)
                {
                    var openedAt = Stopwatch.StartNew();
                    var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(CastButton);
                    ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                        Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                    Controls.CastPickerPanel? castPanel = null;
                    for (var tick = 0; tick < 50 && castPanel == null; tick++)
                    {
                        await Task.Delay(25, token);
                        castPanel = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
                            .Where(p => p.IsOpen && p.Child != null).SelectMany(p => MainWindow.LayoutElements(p.Child).Prepend(p.Child))
                            .OfType<Controls.CastPickerPanel>().FirstOrDefault(p => p.IsLoaded && p.ActualWidth > 1);
                    }
                    if (castPanel == null || !AnyFlyoutOpen()) throw new InvalidOperationException("cast did not open");
                    var openingMs = openedAt.ElapsedMilliseconds;
                    await Task.Delay(220, token);
                    var scan = MainWindow.LayoutElements(castPanel).OfType<Microsoft.UI.Xaml.Controls.Button>()
                        .Single(b => b.Name == "ScanButton");
                    var state = MainWindow.LayoutElements(castPanel).OfType<Microsoft.UI.Xaml.Controls.TextBlock>()
                        .Single(b => b.Name == "DiscoveryStatus");
                    if (!scan.IsEnabled || scan.ActualWidth < 170 || scan.ActualHeight < 44 || state.IsTextTrimmed)
                        throw new InvalidOperationException("cast picker unreachable");
                    write(new { castPicker = cycle, openingMs, state.Text, scan.ActualWidth, scan.ActualHeight });
                    castPanel.Hide();
                    await Task.Delay(200, token);
                    if (ViewModel.IsCastPanelOpen || ViewModel.IsCasting || castPanel.IsShowing)
                        throw new InvalidOperationException("cast picker remained open");
                }
            }
            try
            {
                if (!inline)
                {
                    VolumeFlyout.ShowAt(VolumeButton);
                    await Task.Delay(300, token);
                }
                var slider = inline ? InlineVolume : PopupVolume;
                var presenter = inline ? InlineVolumeLevel : PopupVolumeLevel;
                var levels = new[] { 0, 9, 10, 35, 99, 100 };
                double first = 0;
                foreach (var level in levels)
                {
                    ViewModel.Volume = level;
                    await Task.Delay(48, token);
                    presenter.UpdateLayout();
                    var figure = MainWindow.LayoutElements(presenter).OfType<Microsoft.UI.Xaml.Controls.TextBlock>()
                        .Single(t => t.Name == "VolumeFigureText");
                    var track = slider.TransformToVisual(null).TransformPoint(default);
                    var label = figure.TransformToVisual(null).TransformPoint(default);
                    if (level == 0) first = track.X;
                    write(new { volumeLevel = level, inline, count, figure.Text, figure.ActualWidth,
                        trackX = track.X, width = slider.ActualWidth, labelX = label.X, shift = track.X - first });
                    if (figure.Text != $"{level}%" || slider.Value != level || slider.IsThumbToolTipEnabled ||
                        figure.ActualWidth <= 0 || figure.IsTextTrimmed || slider.ActualWidth < 74 ||
                        Math.Abs(track.X - first) > 1 || track.X + slider.ActualWidth > label.X + 1 ||
                        Math.Abs(track.Y + slider.ActualHeight / 2 - label.Y - figure.ActualHeight / 2) > 2)
                        throw new InvalidOperationException("volume text, spacing or position");
                }
                Controls.GlassOpticsEngine.CheckPointerExit(slider, ProgressRow);
                var mute = inline ? InlineMute : PopupMute;
                ViewModel.Volume = 37;
                ViewModel.Volume = 0;
                await Task.Delay(40, token);
                string ActionLabel() => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(mute);
                if (ActionLabel() != "恢复音量" || !ViewModel.IsMuted || slider.Value != 0)
                    throw new InvalidOperationException("mute action did not follow zero volume");
                ViewModel.SetMuted(true);
                ViewModel.SetMuted(false);
                ViewModel.SetMuted(false);
                await Task.Delay(40, token);
                if (ViewModel.Volume != 37 || slider.Value != 37 || ActionLabel() != "静音")
                    throw new InvalidOperationException("unmute did not restore previous level");
                write(new { restoredVolume = slider.Value, label = ActionLabel(), inline });
                if (inline)
                {
                    var left = SoundControls.TransformToVisual(this).TransformPoint(default).X + SoundControls.ActualWidth;
                    var center = TransportControls.TransformToVisual(this).TransformPoint(default).X;
                    var right = MediaControls.TransformToVisual(this).TransformPoint(default).X;
                    if (left + 4 > center || center + TransportControls.ActualWidth + 4 > right)
                        throw new InvalidOperationException("player control groups overlap");
                    // Focus can arrive between the idle timer and composition's
                    // hide completion. Exercise that overlap deterministically.
                    if (!_controlsVisible) ShowControls();
                    if (MotionService.CanAnimate)
                    {
                        HideControlsNow();
                        if (!mute.Focus(Microsoft.UI.Xaml.FocusState.Keyboard))
                            throw new InvalidOperationException("keyboard focus unavailable during hide");
                        await Task.Delay(230, token);
                        write(new { focusDuringHide = mute.FocusState.ToString(), visible = _controlsVisible,
                            hitTesting = ControlsLayer.IsHitTestVisible });
                        if (!_controlsVisible || !ControlsLayer.IsHitTestVisible ||
                            ControlsLayer.Visibility != Microsoft.UI.Xaml.Visibility.Visible ||
                            mute.FocusState != Microsoft.UI.Xaml.FocusState.Keyboard)
                            throw new InvalidOperationException("player hid the keyboard-focused control");
                    }
                    if (!mute.Focus(Microsoft.UI.Xaml.FocusState.Keyboard))
                        throw new InvalidOperationException("keyboard focus unavailable");
                    _lastPointerActivityTick = Environment.TickCount64 - HideIdleMs - 1;
                    OnHideTimer(_hideTimer, this);
                    if (!_controlsVisible || mute.FocusState != Microsoft.UI.Xaml.FocusState.Keyboard)
                        throw new InvalidOperationException("auto-hide stole keyboard focus");
                    Controls.GlassOpticsEngine.CheckPointerExit(mute, ProgressRow);
                    Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
                    ProgressRow.VerifyPreviewExit(mute);
                    write(new { keyboardFocus = true, previewExit = true });
                }
            }
            finally
            {
                ViewModel.Volume = original;
                if (!inline) VolumeFlyout.Hide();
                ShowControls();
            }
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
                if (Environment.GetEnvironmentVariable("TV_QA_SITE") is ("CloudFixture" or "Qmdj" or "AiGua" or "Aiyf" or "DMmodu" or "giri" or "JPian") && ProgressRow.Duration > 7600000)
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

        internal void VerifyPreviewExit(Microsoft.UI.Xaml.FrameworkElement next)
        {
            var feedback = App.Window.PointerFeedback;
            feedback.Observe(Track);
            SyncMousePreview(TestPointer(.38));
            if (!IsPreviewOpen) throw new InvalidOperationException("preview did not open");
            feedback.Observe(next);
            if (IsPreviewOpen || IsScrubbing) throw new InvalidOperationException("preview remained visible after leaving");
        }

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
