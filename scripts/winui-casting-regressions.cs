using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using TV.Models;
using TV.Services.Casting;
using TV.Services.Playback;
using TV.Views;
using VLCState = LibVLCSharp.Shared.VLCState;

namespace TV.Controls
{
    public sealed partial class CastPickerPanel
    {
        internal async Task<Uri> PairWithTestBrowserAsync(CancellationToken token, CastInterface? emulator = null)
        {
            ReadNetworks = () => [emulator ?? new CastInterface(IPAddress.Loopback, 0, 8, "Loopback")];
            MainWindow.InvokeCastAction(ScanButton);
            for (var i = 0; i < 140; i++)
            {
                await Task.Delay(50, token);
                if (_closed) break;
                if (_link != null && PairPanel.Visibility == Visibility.Visible && CodeImage.Source != null &&
                    CodeImage.ActualWidth >= 176 && CopyLinkButton.IsEnabled)
                {
                    var uri = new Uri(_link);
                    if ((emulator == null ? !uri.IsLoopback : uri.Host != emulator.Address.ToString()) || uri.Fragment.Length != 49) throw new InvalidOperationException("QR route");
                    return uri;
                }
            }
            throw new InvalidOperationException("QR unavailable");
        }
    }
}

namespace TV
{
    public sealed partial class MainWindow
    {
        internal static string MakeCastWave(string root)
        {
            var wave = Path.Combine(root, "paired-local.wav");
                using (var file = new BinaryWriter(File.Create(wave)))
                {
                    file.Write("RIFF"u8); file.Write(256036); file.Write("WAVEfmt "u8); file.Write(16);
                    file.Write((short)1); file.Write((short)1); file.Write(8000); file.Write(16000);
                    file.Write((short)2); file.Write((short)16); file.Write("data"u8); file.Write(256000);
                    file.Write(new byte[256000]);
                }
                return wave;
        }

        internal static void InvokeCastAction(Button button)
        {
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }

        // Only compiled by WinUIPlaybackQA. WebView hosts use loopback. The emulator
        // scenario admits the same host address only, with an ephemeral media grant.
        private async Task CheckPairedMediaAsync(PlayerPage surface, string root, Action<object> write, CancellationToken token)
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException("Memory audio required");
            var player = App.Services.Player;
            var vm = ViewModel.Player;


            async Task WaitForAsync(Func<bool> test, string name, int timeout = 8500)
            {
                var clock = Stopwatch.StartNew();
                while (!test())
                {
                    if (clock.ElapsedMilliseconds > timeout)
                    {
                        write(new { failed = name, vm.IsCasting, vm.IsPlaying, vm.PositionMs, vm.DurationMs });
                        throw new TimeoutException(name);
                    }
                    await Task.Delay(50, token);
                }
            }

            async Task<Controls.CastPickerPanel> OpenPanelAsync()
            {
                var button = LayoutElements(surface).OfType<Button>().Single(b => b.Name == "CastButton");
                if (button.ActualWidth <= 1) throw new InvalidOperationException("Missing cast button");
                InvokeCastAction(button);
                Controls.CastPickerPanel? found = null;
                await WaitForAsync(() =>
                {
                    found = VisualTreeHelper.GetOpenPopupsForXamlRoot(ShellRoot.XamlRoot)
                        .Where(p => p.IsOpen && p.Child != null).SelectMany(p => LayoutElements(p.Child).Prepend(p.Child))
                        .OfType<Controls.CastPickerPanel>().FirstOrDefault(p => p.IsLoaded && p.ActualWidth > 1);
                    return found != null;
                }, "open-panel");
                return found!;
            }

            if (Environment.GetEnvironmentVariable("TV_QA_ANDROID_CAST") == "1")
            {
                var home = CastInterface.ReadAvailable().First() with { SameMachineOnly = true };
                vm.Volume = 0;
                var panel = await OpenPanelAsync();
                var uri = await panel.PairWithTestBrowserAsync(token,home);
                var grant = Path.Combine(root,"pair.cast");
                var staging = grant + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(staging,uri.AbsoluteUri,token);
                    File.Move(staging,grant);
                    await WaitForAsync(() => vm.IsCasting && !vm.IsCastPanelOpen && vm.IsPlaying,
                        "android-join",45000);
                }
                finally
                {
                    File.Delete(staging);
                    File.Delete(grant);
                }
                if (!vm.CastingDeviceName.Contains("Android", StringComparison.Ordinal)) throw new InvalidOperationException("Wrong receiver");
                write(new { androidCast = "joined", vm.PositionMs });
                vm.BeginSeek();
                vm.EndSeek(31000);
                await WaitForAsync(() => vm.IsCasting && !vm.IsPlaying && Math.Abs(vm.PositionMs-18000) < 600,
                    "android-pause-seek",18000);
                write(new { androidCast = "remote-seek", vm.PositionMs });
                vm.TogglePauseCommand.Execute(null);
                await WaitForAsync(() => vm.IsCasting && vm.IsPlaying && vm.PositionMs > 19800, "android-resume",10000);
                await vm.LoadAsync(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, SiteKey = "local", Title = "换片测试", StartPositionMs = 43000,
                    PreserveRequestedPosition = true, Url = new Uri(Environment.GetEnvironmentVariable("TV_QA_MEDIA")!).AbsoluteUri
                });
                await WaitForAsync(() => vm.IsCasting && !vm.IsPlaying && Math.Abs(vm.PositionMs-48000) < 600,
                    "android-change",18000);
                write(new { androidCast = "changed", vm.PositionMs });
                var takeback = await OpenPanelAsync();
                InvokeCastAction(LayoutElements(takeback).OfType<Button>().Single(b => b.Name == "EndButton"));
                await WaitForAsync(() => !vm.IsCasting && !vm.IsCastPanelOpen && player.LastSnapshot.State == VLCState.Paused &&
                    Math.Abs(player.LastSnapshot.TimeMs-48000) < 1500,"android-return",12500);
                write(new { androidCast = "returned", player.LastSnapshot.TimeMs });
                return;
            }
            var view = new WebView2 { Width = 390, Height = 810, IsHitTestVisible = false };
            Canvas.SetLeft(view, -4096);
            BackgroundBrowserHost.Children.Add(view);
            try
            {
                var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, Path.Combine(root, "cast-qa-browser"),
                    new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--mute-audio --disable-background-timer-throttling" });
                await view.EnsureCoreWebView2Async(environment);
                var browser = view.CoreWebView2;
                browser.IsMuted = true;
                if (!browser.IsMuted) throw new InvalidOperationException("Browser mute required");
                browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
                browser.Settings.AreDefaultScriptDialogsEnabled = false;
                browser.Settings.AreDevToolsEnabled = false;
                browser.NavigationStarting += (_, args) =>
                {
                    if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var dest) || !dest.IsLoopback || dest.Scheme != "http")
                        args.Cancel = true;
                };
                async Task<string> Js(string script)
                {
                    if (!browser.IsMuted) throw new InvalidOperationException("Unexpected browser audio output");
                    return await browser.ExecuteScriptAsync(script).AsTask(token);
                }
                async Task PollAsync(string expression, string phase, int timeout = 9300)
                {
                    var clock = Stopwatch.StartNew();
                    while (await Js("Boolean(" + expression + ")") != "true")
                    {
                        if (clock.ElapsedMilliseconds > timeout)
                        {
                            var info = await Js("[document.readyState,document.querySelector('video')?.readyState," +
                                "document.querySelector('video')?.error?.code,document.querySelector('video')?.paused," +
                                "document.querySelector('#state')?.innerText,document.querySelector('#status')?.innerText]");
                            write(new { failed = phase, info, vm.IsCasting, vm.IsPlaying, vm.PositionMs });
                            throw new TimeoutException(phase);
                        }
                        await Task.Delay(70, token);
                    }
                }
                async Task CaptureAsync(string label, int width, int height)
                {
                    view.Width = width;
                    view.Height = height;
                    await Task.Delay(300, token);
                    var size = await Js("[innerWidth,innerHeight,document.documentElement.scrollWidth,document.documentElement.scrollHeight]");
                    write(new { browserLayout = label, size });
                    if (await Js("document.documentElement.scrollWidth<=innerWidth+1") != "true")
                        throw new InvalidOperationException("Browser horizontal overflow");
                    await using var output = File.Create(Path.Combine(root, "paired-" + label + ".png"));
                    using var stream = output.AsRandomAccessStream();
                    await browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                }

                // Abandon the first QR and check that it can no longer serve the selected file.
                var first = await OpenPanelAsync();
                var obsolete = await first.PairWithTestBrowserAsync(token);
                InvokeCastAction(LayoutElements(first).OfType<Button>().Single(b => b.Name == "BackButton"));
                await WaitForAsync(() => LayoutElements(first).OfType<Button>().Any(b =>
                    b.Name == "ScanButton" && b.Visibility == Visibility.Visible), "return-to-devices");
                // A refused TCP connection can take several seconds on Windows.
                // Instead, prove the previous listener released its exact address
                // by exclusively rebinding the port without accepting any clients.
                using (var check = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp))
                {
                    check.ExclusiveAddressUse = true;
                    await WaitForAsync(() =>
                    {
                        try { check.Bind(new IPEndPoint(IPAddress.Loopback, obsolete.Port)); return true; }
                        catch (System.Net.Sockets.SocketException) { return false; }
                    }, "old-qr-listener");
                }
                var stamp = player.LastSnapshot.TimeMs;
                var address = await first.PairWithTestBrowserAsync(token);
                write(new { pairing = "renewed", stamp, vm.IsPlaying });
                if (!vm.IsPlaying || address.Fragment == obsolete.Fragment) throw new InvalidOperationException("Stale QR");
                browser.Navigate(address.AbsoluteUri);
                await PollAsync("document.getElementById('enter')?.hidden===false && document.querySelector('video')?.readyState>=1",
                    "paired-metadata");
                await CaptureAsync("receiver", 390, 810);
                await Task.Delay(1750, token);
                var localPosition = player.LastSnapshot.TimeMs;
                if (localPosition < stamp + 1350 || vm.IsCasting) throw new InvalidOperationException("Premature transfer");
                var gesture = Stopwatch.StartNew();
                await Js("document.querySelector('video').muted=true;document.getElementById('enter').click()");
                await PollAsync("document.querySelector('video').currentTime>0.3 && !document.querySelector('video').paused && document.querySelector('video').readyState>=2",
                    "paired-playing");
                await WaitForAsync(() => vm.IsCasting && !vm.IsCastPanelOpen && vm.IsPlaying, "handoff");
                // The UI clock observes the remote transport now. Read the local
                // decoder directly, as its previous clock sample is no longer updated.
                PlayerSnapshot local;
                do
                {
                    await Task.Delay(60, token);
                    local = await player.ReadSnapshotAsync(token);
                } while (local.State != VLCState.Paused && gesture.ElapsedMilliseconds < 3800);
                if (local.State != VLCState.Paused) throw new InvalidOperationException("Local transport still playing");
                var remotePosition = (long)(1000 * JsonSerializer.Deserialize<double>(await Js("document.querySelector('video').currentTime")));
                write(new { pairing = "started", localPosition, remotePosition, elapsed = gesture.ElapsedMilliseconds });
                if (remotePosition < localPosition - 750 || remotePosition > localPosition + gesture.ElapsedMilliseconds + 1500)
                    throw new InvalidOperationException("Stale media position");
                await CaptureAsync("landscape", 844, 390);
                if (await Js("location.hash.length") != "0") throw new InvalidOperationException("QR in history");

                vm.BeginSeek();
                vm.EndSeek(31000);
                await PollAsync("document.querySelector('video').currentTime>=30.8 && document.querySelector('video').currentTime<35", "desktop-seek");
                await Js("document.querySelector('video').pause();document.querySelector('video').currentTime=18");
                await WaitForAsync(() => vm.IsCasting && !vm.IsPlaying && Math.Abs(vm.PositionMs - 18000) <= 500, "browser-pause-seek");
                vm.TogglePauseCommand.Execute(null);
                await PollAsync("!document.querySelector('video').paused && document.querySelector('video').currentTime>18.2", "desktop-play");
                await Js("document.querySelector('video').pause()");
                await WaitForAsync(() => vm.IsCasting && !vm.IsPlaying, "browser-paused");

                // Interrupt only the local test socket. A new connection must
                // recover the same paused media without a new QR or a second PC play.
                await Js("window.qaPreviousSocket=ws;ws.close()");
                await PollAsync("ws!==window.qaPreviousSocket && ws.readyState===1 && initialized && !switching && " +
                    "document.querySelector('video').paused && document.querySelector('video').currentTime>=18",
                    "reconnected");
                write(new { reconnect = true, vm.IsPlaying, vm.PositionMs });
                var takeback = await OpenPanelAsync();
                InvokeCastAction(LayoutElements(takeback).OfType<Button>().Single(b => b.Name == "EndButton"));
                await WaitForAsync(() => !vm.IsCasting && !vm.IsCastPanelOpen && player.LastSnapshot.State == VLCState.Paused &&
                    player.LastSnapshot.TimeMs is >= 17400 and <= 22000, "paused-return");
                await Task.Delay(650, token);
                if (vm.IsPlaying || player.LastSnapshot.State != VLCState.Paused) throw new InvalidOperationException("Unwanted resume");
                await PollAsync("document.getElementById('title').textContent==='电脑已结束投屏'", "desktop-ended");
                write(new { pairing = "returned", player.LastSnapshot.TimeMs, vm.IsPlaying });

                // A second pairing while paused must never auto-start the receiver.
                // Receiving a different item must then close the outgoing session
                // before the new media reaches the playback transport.
                var pausedPanel = await OpenPanelAsync();
                var pausedLink = await pausedPanel.PairWithTestBrowserAsync(token);
                browser.Navigate(pausedLink.AbsoluteUri);
                await WaitForAsync(() => vm.IsCasting && !vm.IsCastPanelOpen && !vm.IsPlaying, "paired-paused");
                await PollAsync("document.querySelector('video')?.paused && document.querySelector('video').currentTime>=17 && " +
                    "document.getElementById('state').textContent==='已暂停'", "receiver-paused");
                var incomingFile = new Uri(Environment.GetEnvironmentVariable("TV_QA_MEDIA")!).AbsoluteUri;
                await vm.LoadAsync(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, Title = "接收端独立播放", SiteKey = "local", IsIncomingCast = true,
                    Url = incomingFile
                });
                await WaitForAsync(() => !vm.IsCasting && !vm.CanCastToDevice &&
                    player.LastSnapshot is { State: VLCState.Playing, TimeMs: > 650 }, "incoming-unshared");
                await PollAsync("document.getElementById('title').textContent==='电脑已结束投屏' && " +
                    "!document.querySelector('video').getAttribute('src')", "previous-receiver-closed");
                write(new { pairing = "incoming-unshared", vm.IsCasting, vm.CanCastToDevice, browser.IsMuted });
                await vm.PrepareLeaveAsync();

                // Send a silent 48 kHz stereo WAV from the browser. Exercise the
                // desktop acceptance boundary without a notification sound.
                await using var receiver = new CastNetwork(loopbackOnly: true);
                await receiver.StartAsync(token);
                var sender = receiver.SenderAddress(receiver.Discovery.Interfaces.Single());
                browser.Navigate(sender.AbsoluteUri);
                await PollAsync("document.getElementById('file') && document.getElementById('send')", "sender-open");
                await CaptureAsync("sender", 375, 812);
                await CaptureAsync("sender-wide", 1040, 708);
                await Js("""
                    (() => {
                      // Abort the second part once. Only that part should be retried.
                      const send=XMLHttpRequest.prototype.send;
                      window.parts=[];
                      XMLHttpRequest.prototype.send=function(body){
                        if(ArrayBuffer.isView(body)) {
                          window.parts.push(body.byteLength);
                          if(window.parts.length===2) {
                            this.addEventListener("loadstart",()=>this.abort(),{once:true});
                          }
                        }
                        return send.call(this,body);
                      };
                      const size=48000*28*4;
                      const bytes=new Uint8Array(44+size), data=new DataView(bytes.buffer);
                      const tag=(offset,name)=>bytes.set(new TextEncoder().encode(name),offset);
                      const i16=(o,v)=>data.setUint16(o,v,true), i32=(o,v)=>data.setUint32(o,v,true);
                      tag(0,'RIFF');i32(4,36+size);tag(8,'WAVEfmt ');i32(16,16);i16(20,1);i16(22,2);
                      i32(24,48000);i32(28,192000);i16(32,4);i16(34,16);tag(36,'data');i32(40,size);
                      // A same-size, repeated first slice would otherwise go unnoticed on silence.
                      bytes[4194304]=0x23;
                      bytes[bytes.length-2]=0x71;
                      const f=new File([bytes],"海边的风.wav",{type:"audio/wav"});
                      const dt=new DataTransfer();dt.items.add(f);
                      const input=document.getElementById('file');
                      input.files=dt.files;
                      input.dispatchEvent(new Event('change'));
                      document.getElementById('send').click();
                    })()
                    """);
                await PollAsync("document.getElementById('status').innerText.includes('确认接收')", "sender-pending");
                await PollAsync("window.parts.join(',')==='4194304,1181740,1181740'", "sender-resumed-part");
                var offer = receiver.Pending ?? throw new InvalidOperationException("No incoming media");
                if (!offer.IsMusic || !offer.FromBrowser || offer.LocalMedia == null ||
                    new FileInfo(offer.LocalMedia).Length != 5376044 || !offer.Title.Contains("海边的风", StringComparison.Ordinal))
                    throw new InvalidOperationException("Audio transfer");
                await using (var received = File.OpenRead(offer.LocalMedia))
                {
                    received.Position = 4194304;
                    if (received.ReadByte() != 0x23) throw new InvalidOperationException("Wrong second part");
                    received.Position = received.Length - 2;
                    if (received.ReadByte() != 0x71) throw new InvalidOperationException("Missing tail");
                }
                if (receiver.Accept(offer.Id) == null) throw new InvalidOperationException("Desktop acceptance");
                await vm.LoadAsync(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, Title = offer.Title, SiteKey = "local", IsMusic = true, IsIncomingCast = true,
                    Url = new Uri(offer.LocalMedia).AbsoluteUri
                });
                await WaitForAsync(() => player.LastSnapshot is { State: VLCState.Playing, AudioTrack: >= 0, TimeMs: > 600 } &&
                    vm.IsMusicMode && !vm.CanCastToDevice, "incoming-music");
                var music = player.LastSnapshot;
                receiver.Publish(offer.Id, new("PLAYING", TimeSpan.FromMilliseconds(music.TimeMs),
                    TimeSpan.FromMilliseconds(music.LengthMs), 35, false, music.CanSeek));
                var control = new TaskCompletionSource<CastControl>(TaskCreationOptions.RunContinuationsAsynchronously);
                receiver.Controlled += c => control.TrySetResult(c);
                await PollAsync("document.getElementById('toggle')?.innerText==='暂停' && !document.getElementById('timeline')?.hidden",
                    "sender-control");
                await CaptureAsync("controller", 390, 810);
                await Js("document.getElementById('toggle').click()");
                var pause = await control.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
                if (pause.Id != offer.Id || pause.Operation != CastOperation.Pause)
                    throw new InvalidOperationException("Music transport");
                vm.SetReceivedCastPause(true);
                await WaitForAsync(() => player.LastSnapshot.State == VLCState.Paused, "music-paused");
                var pausedAt = player.LastSnapshot.TimeMs;
                receiver.Publish(offer.Id, new("PAUSED_PLAYBACK", TimeSpan.FromMilliseconds(pausedAt),
                    TimeSpan.FromMilliseconds(music.LengthMs), 35, false, true));
                await PollAsync("document.getElementById('toggle').innerText==='播放'", "sender-paused");
                control = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Js("document.getElementById('time').dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowRight',cancelable:true}))");
                var seek = await control.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
                if (seek.Id != offer.Id || seek.Operation != CastOperation.Seek || seek.Sequence <= 0 ||
                    Math.Abs(seek.Value * 1000 - pausedAt - 5000) > 100)
                    throw new InvalidOperationException("Keyboard cast position");
                // A poll may still carry the paused position until the next video clock tick.
                await Task.Delay(440, token);
                await PollAsync("Number(document.getElementById('time').value)>=4900", "sender-cue-held");
                vm.EndSeek(seek.Value * 1000);
                await WaitForAsync(() => Math.Abs(vm.PositionMs - seek.Value * 1000) < 500, "music-cue");
                await vm.PrepareLeaveAsync();
                receiver.Release(offer);
                if (File.Exists(offer.LocalMedia)) throw new InvalidOperationException("Music file retained");
                await PollAsync("document.getElementById('remote').hidden", "sender-released");
                write(new { pairing = "incoming", resumedPart = true, music.LengthMs, music.AudioTrack, released = true, browser.IsMuted });

                // Video originally sent PC -> browser is now a separate incoming
                // upload. The desktop still decides whether any file may play.
                var fixture = new FileInfo(Environment.GetEnvironmentVariable("TV_QA_MEDIA")!);
                using (var upload = new HttpRequestMessage(HttpMethod.Post, new Uri(sender.AbsoluteUri.Replace("/sender/", "/file/", StringComparison.Ordinal))))
                using (var phone = new HttpClient(new SocketsHttpHandler { UseProxy = false }))
                {
                    upload.Headers.Add("X-Video-Name", "video.mp4");
                    upload.Content = new StreamContent(fixture.OpenRead());
                    using var response = await phone.SendAsync(upload, token);
                    if (response.StatusCode != HttpStatusCode.NoContent) throw new InvalidOperationException("Inbound video request");
                }
                var videoOffer = receiver.Pending ?? throw new InvalidOperationException("No video offer");
                if (videoOffer.IsMusic || !videoOffer.FromBrowser || videoOffer.LocalMedia == null ||
                    new FileInfo(videoOffer.LocalMedia).Length != fixture.Length || receiver.Accept(videoOffer.Id) == null)
                    throw new InvalidOperationException("Video acceptance");
                await vm.LoadAsync(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, Title = videoOffer.Title, SiteKey = "local", IsIncomingCast = true,
                    Url = new Uri(videoOffer.LocalMedia).AbsoluteUri
                });
                await WaitForAsync(() => player.LastSnapshot is { State: VLCState.Playing, TimeMs: > 1300, AudioTrack: >= 0 } &&
                    player.CurrentVideoWidth > 0 && !vm.IsMusicMode && !vm.CanCastToDevice, "incoming-video", 13000);
                write(new { receivedVideo = fixture.Length, player.CurrentVideoWidth, player.LastSnapshot.AudioTrack, player.LastSnapshot.TimeMs });
                await vm.PrepareLeaveAsync();
                receiver.Release(videoOffer);
                if (File.Exists(videoOffer.LocalMedia)) throw new InvalidOperationException("Video file retained");

                // Verify the audio layout and touch controls at a narrow mobile width.
                var wave = MakeCastWave(root);
            await using (var outgoing = new BrowserCast(item => PairedMedia.Create(item, static x => x, App.Services.Cloud)))
                {
                    var item = new PlaybackRequest { SiteKey = "local", Title = "海边的风", IsMusic = true, Url = new Uri(wave).AbsoluteUri };
                    var connect = outgoing.StartAsync(receiver.Discovery.Interfaces.Single(), item, 3100, 0, false,
                        address => { browser.Navigate(address.AbsoluteUri); return Task.CompletedTask; }, token);
                    await PollAsync("document.getElementById('player')?.classList.contains('music') && " +
                        "!document.getElementById('enter').hidden && document.querySelector('video')?.readyState>=1", "music-open");
                    await Js("document.getElementById('enter').click()");
                    await connect.WaitAsync(TimeSpan.FromSeconds(6), token);
                    await PollAsync("document.querySelector('video').currentTime>=3.3 && !document.querySelector('video').paused", "music-play");
                    await CaptureAsync("music", 390, 810);
                    await CaptureAsync("music-narrow", 320, 568);
                    if (await Js("""
                        (() => {
                            const node = id => document.getElementById(id);
                            const rect = id => node(id).getBoundingClientRect();
                            return !node('deck').hidden && !node('media').controls && !node('listen').hidden &&
                                !node('timeline').disabled && rect('timeline').width > 55 &&
                                rect('elapsed').right <= rect('timeline').left && rect('timeline').right <= rect('total').left &&
                                rect('quiet').right <= innerWidth && rect('listen').bottom < rect('deck').top;
                        })()
                        """) != "true") throw new InvalidOperationException("Music layout or seek");
                    await Js("document.getElementById('listen').click()");
                    await PollAsync("document.getElementById('media').paused && document.getElementById('listen').getAttribute('aria-label')==='播放'", "music-touch-pause");
                    await Js("""
                        (() => {
                            const bar=document.getElementById('timeline');
                            bar.value='8.4';
                            bar.dispatchEvent(new Event('input'));
                            bar.dispatchEvent(new Event('change'));
                        })()
                        """);
                    await PollAsync("Math.abs(document.getElementById('media').currentTime-8.4)<0.3", "music-touch-seek");
                    await Js("document.getElementById('listen').click()");
                    await PollAsync("document.getElementById('media').currentTime>8.6 && !document.getElementById('media').paused", "music-touch-resume");
                    await CaptureAsync("music-wide", 980, 710);
                    outgoing.SetPaused(true);
                    await PollAsync("document.querySelector('video').paused", "pause-music");
                    await WaitForAsync(() => outgoing.Snapshot().TimeMs > 3150 && !outgoing.Snapshot().IsPlaying, "remote-audio");
                    write(new { sentMusic = outgoing.Snapshot().LengthMs, outgoing.Snapshot().TimeMs, browser.IsMuted });
                }
                await PollAsync("document.getElementById('title').textContent==='电脑已结束投屏'", "music-ended");

            // The cast page can stay mounted between sessions. Verify that a stopped
            // custom surface cannot hide the new native one (or use its D3D device).
            foreach (var route in new[] { "native", "custom", "music", "custom", "native", "custom" })
            {
                bool custom = route == "custom", audioOnly = route == "music";
                await App.Services.Database.SetSettingAsync(PlaybackFeatures.ClarityEnhancementKey,
                    custom ? "true" : "false", token);
                var oldGeneration = player.LastSnapshot.MediaGeneration;
                await vm.LoadAsync(new PlaybackRequest
                {
                    Kind = PlaybackKind.Vod, Title = "切换 · " + route, SiteKey = "local", IsIncomingCast = true,
                    IsMusic = audioOnly, Url = audioOnly ? new Uri(wave).AbsoluteUri : incomingFile,
                    ForceSoftwareDecoding = route == "native"
                });
                await WaitForAsync(() => player.LastSnapshot is { State: VLCState.Playing, AudioTrack: >= 0, TimeMs: > 700 } next &&
                    next.MediaGeneration > oldGeneration && vm.IsMusicMode == audioOnly && !vm.CanCastToDevice &&
                    (audioOnly || player.CurrentVideoWidth > 0), "switch-" + route);
                var renderer = vm.ActiveVideoRenderer;
                var diag = player.CaptureDiagnosticsSnapshot();
                int frames = 0;
                if (!audioOnly)
                {
                    if (custom != (renderer != null) || custom != diag.CustomVideoCallbacks || custom == player.IsVideoOutputReady)
                        throw new InvalidOperationException("Wrong decoder surface: " + route);
                    using var chain = custom ? null : await player.RetainPresentationProbeAsync(token);
                    int Count() => renderer?.RenderedForProbe ?? chain!.LastPresentCount;
                    var before = Count();
                    await WaitForAsync(() => Count() - before >= 8, "present-" + route, 2600);
                    frames = Count() - before;
                }
                write(new { switchOutput = route, frames, player.LastSnapshot.MediaGeneration, diag.CustomVideoCallbacks });
            }
            await vm.PrepareLeaveAsync();
            }
            catch (Exception ex)
            {
                write(new { castFailure = ex.GetType().Name, where = ex.StackTrace?.Split('\n')
                    .FirstOrDefault(line => line.Contains("winui-casting-regressions.cs", StringComparison.Ordinal)) });
                throw;
            }
            finally
            {
                view.Close();
                BackgroundBrowserHost.Children.Remove(view);
            }
        }
    }
}

namespace TV.Views
{
    public sealed partial class CastPage
    {
        internal async Task<bool> CheckReceptionAsync(string root, Func<int> audioChunks, Action<object> write, CancellationToken token)
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException("Memory audio required");
            async Task UntilAsync(Func<bool> test, string phase, int timeout = 7500)
            {
                var clock = Stopwatch.StartNew();
                var trace = 1500L;
                while (!test())
                {
                    if (clock.ElapsedMilliseconds > trace)
                    {
                        write(new { stage = phase, clock.ElapsedMilliseconds, _snapshot?.MediaGeneration, audio = audioChunks(),
                            _snapshot?.AudioTrack, Player.IsMusicMode, Player.CanCastToDevice, PreviewPosition.CanSeek,
                            seekReported = _snapshot?.CanSeek, Player.PositionMs, launching = _launch != null });
                        trace += 3500;
                    }
                    if (clock.ElapsedMilliseconds >= timeout)
                    {
                        write(new { failed = phase, state = _snapshot?.State.ToString(), status = StatusText.Text,
                            Player.PositionMs, Player.DurationMs, pending = _incoming != null, playing = _playing != null });
                        throw new TimeoutException(phase);
                    }
                    await Task.Delay(45, token);
                }
            }

            await UntilAsync(() => IsLoaded && StartButton.ActualWidth > 0, "mounted");
            MainWindow.InvokeCastAction(StartButton);
            try
            {
                await UntilAsync(() => _receiver != null && SenderButton.IsEnabled && SenderButton.ActualWidth > 0, "listening");
                var receiver = _receiver!;
                var address = receiver.SenderAddress(receiver.Discovery.Interfaces.Single());
                if (!address.IsLoopback) throw new InvalidOperationException("Non-loopback receiver");
                MainWindow.InvokeCastAction(SenderButton);
                await UntilAsync(() => _dialog?.Content is StackPanel content &&
                    MainWindow.LayoutElements(content).OfType<Image>().Any(i => i.Source != null && i.ActualWidth >= 144) &&
                    MainWindow.LayoutElements(content).OfType<TextBox>().Any(t => t.Text == address.AbsoluteUri),
                    "qr-ready");
                var wave = MainWindow.MakeCastWave(root);
                var movie = Environment.GetEnvironmentVariable("TV_QA_MEDIA")!;
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
                Uri Route(string path) => new(address.AbsoluteUri.Replace("/sender/", "/" + path + "/", StringComparison.Ordinal));

                async Task<CastOffer> SendAsync(bool music)
                {
                    using var upload = new HttpRequestMessage(HttpMethod.Post, Route("file"));
                    upload.Headers.Add("X-Video-Name", Uri.EscapeDataString(music ? "木吉他.wav" : "风景.mp4"));
                    upload.Content = new StreamContent(File.OpenRead(music ? wave : movie));
                    using var response = await client.SendAsync(upload, token);
                    if (response.StatusCode != HttpStatusCode.NoContent ||
                        !Guid.TryParseExact(response.Headers.GetValues("X-Cast-Offer").Single(), "N", out var id))
                        throw new InvalidOperationException("Upload failed");
                    await UntilAsync(() => _dialog == null && _incoming?.Id == id &&
                        Incoming.Visibility == Visibility.Visible && AcceptButton.ActualWidth > 0, "confirm");
                    var offer = _incoming!;
                    if (offer.IsMusic != music || !offer.FromBrowser || !File.Exists(offer.LocalMedia) ||
                        _playing?.Id == id || _launch?.Offer.Id == id)
                        throw new InvalidOperationException("Offer bypassed confirmation");
                    return offer;
                }

                async Task CommandAsync(CastOffer item, string action, HttpStatusCode expected = HttpStatusCode.OK,
                    long cue = 5000, long order = 10)
                {
                    using var cmd = new HttpRequestMessage(HttpMethod.Post, Route("control"));
                    cmd.Headers.Add("X-Cast-Offer", item.Id.ToString("N"));
                    cmd.Headers.Add("X-Cast-Control", action);
                    if (action == "seek")
                    {
                        cmd.Headers.Add("X-Cast-Position", cue.ToString(CultureInfo.InvariantCulture));
                        cmd.Headers.Add("X-Cast-Sequence", order.ToString(CultureInfo.InvariantCulture));
                    }
                    using var response = await client.SendAsync(cmd, token);
                    if (response.StatusCode != expected)
                        throw new InvalidOperationException($"Cast {action} returned {response.StatusCode}");
                    if (action == "status")
                    {
                        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                        if (!data.RootElement.GetProperty("seekable").GetBoolean() ||
                            data.RootElement.GetProperty("duration").GetInt64() < 10000)
                            throw new InvalidOperationException("Expected seekable browser session");
                    }
                }

                var rejected = await SendAsync(true);
                var folder = Path.GetDirectoryName(rejected.LocalMedia!);
                MainWindow.InvokeCastAction(MainWindow.LayoutElements(Incoming).OfType<Button>().Single(b => Equals(b.Content, "拒绝")));
                await UntilAsync(() => _incoming == null && !File.Exists(rejected.LocalMedia), "rejected");
                await CommandAsync(rejected, "play", HttpStatusCode.Gone);
                var player = Player.Service;
                CastOffer? previous = null;
                foreach (var music in new[] { true, false, true, false })
                {
                    var item = await SendAsync(music);
                    var generation = player.LastSnapshot.MediaGeneration;
                    var before = audioChunks();
                    var clock = Stopwatch.StartNew();
                    write(new { opened = music, generation, before });
                    MainWindow.InvokeCastAction(AcceptButton);
                    await UntilAsync(() => _playing?.Id == item.Id && _launch == null && _incoming == null &&
                        _snapshot is { State: VLCState.Playing, TimeMs: >= 750, AudioTrack: >= 0 } current &&
                        current.MediaGeneration > generation && audioChunks() > before && Player.IsMusicMode == music &&
                        !Player.CanCastToDevice && PreviewPosition.CanSeek, "accepted", 16500);
                    var acceptedMs = clock.ElapsedMilliseconds;
                    // DLNA must not see or control a browser-owned session.
                    if (receiver.ReadStatus(IPAddress.Loopback).Media != null ||
                        receiver.Control(IPAddress.Loopback, CastOperation.Pause))
                        throw new InvalidOperationException("Cross-protocol control");
                    await CommandAsync(item, "status");
                    if (previous != null)
                    {
                        await CommandAsync(previous, "pause", HttpStatusCode.Gone);
                        await UntilAsync(() => !File.Exists(previous.LocalMedia), "previous-item-released");
                    }
                    var presents = 0;
                    if (music)
                    {
                        if (MusicStage.Visibility != Visibility.Visible || PreviewDock.Visibility == Visibility.Visible)
                            throw new InvalidOperationException("Wrong music surface");
                    }
                    else
                    {
                        if (!player.IsCurrentVideoOutput(_video?.MediaPlayer) ||
                            MusicStage.Visibility == Visibility.Visible || PreviewDock.Visibility != Visibility.Visible)
                            throw new InvalidOperationException("Wrong video surface");
                        using var probe = await player.RetainPresentationProbeAsync(token);
                        var first = probe.LastPresentCount;
                        await UntilAsync(() => probe.LastPresentCount - first >= 8, "presented");
                        presents = probe.LastPresentCount - first;
                    }
                    await CommandAsync(item, "pause");
                    await UntilAsync(() => _snapshot?.State == VLCState.Paused, "remote-pause");
                    await CommandAsync(item, "seek");
                    await CommandAsync(item, "seek", cue: 11000, order: 9);
                    await CommandAsync(item, "seek", HttpStatusCode.BadRequest, 8000, 0);
                    await UntilAsync(() => Math.Abs(Player.PositionMs - 5000) <= 500 && _snapshot?.State == VLCState.Paused, "remote-seek");
                    await Task.Delay(250, token);
                    if (Math.Abs(Player.PositionMs - 5000) > 500 || _browserSeekSequence != 10)
                        throw new InvalidOperationException("Stale seek replaced the last position");
                    await CommandAsync(item, "play");
                    await UntilAsync(() => _snapshot is { State: VLCState.Playing, TimeMs: > 5450 }, "remote-resume");
                    // Replace music in-place. Stop video independently and keep the receiver running.
                    if (!music)
                    {
                        // Replay the same approved item with transport settings already pending.
                        var prior = player.LastSnapshot.MediaGeneration;
                        await PlayOfferAsync(receiver, new CastLaunch(item, true, TimeSpan.FromSeconds(3), 24, true));
                        await UntilAsync(() => _snapshot is { State: VLCState.Paused } snap &&
                            snap.MediaGeneration > prior && Player.IsMuted, "start-paused-muted");
                        SetMute(false);
                        if (Player.Volume != 24) throw new InvalidOperationException("Muted volume lost");
                        await CommandAsync(item, "play");
                        await UntilAsync(() => _snapshot is { State: VLCState.Playing, TimeMs: > 3175 and < 4800 },
                            "cue-resumed");
                        write(new { startPaused = true, muted = true, resumedAt = _snapshot?.TimeMs });
                        await CommandAsync(item, "stop");
                        await UntilAsync(() => _playing == null && _endTask?.IsCompleted == true &&
                            !File.Exists(item.LocalMedia) && StageIdle.Visibility == Visibility.Visible, "remote-stop");
                        await CommandAsync(item, "play", HttpStatusCode.Gone);
                    }
                    write(new { receiver = music ? "music" : "video", chunks = audioChunks() - before, presents,
                        acceptedMs, previousReleased = previous == null || !File.Exists(previous.LocalMedia),
                        retired = !music && !File.Exists(item.LocalMedia) });
                    previous = item;
                }
                MainWindow.InvokeCastAction(StopReceiverButton);
                await UntilAsync(() => _receiver == null && _stopTask?.IsCompleted == true &&
                    StartButton.Visibility == Visibility.Visible, "stop-receiver");
                return folder != null && !Directory.Exists(folder) && previous != null &&
                    !File.Exists(previous.LocalMedia) && Player.ResolvedMedia == null;
            }
            finally { await StopAsync(); }
        }
    }
}
