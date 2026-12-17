using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using TV.Services;
using TV.Services.Http;
using TV.Services.Playback;
using TV.Services.Persistence;
using TV.Services.Vod.Native;
using Windows.Storage.Streams;
using Windows.System;

namespace TV.Controls;

/// <summary>
/// Visible in-app verification dialog allowing the user to complete a site's image CAPTCHA
/// or interactive browser security check and persisting the resulting same-origin session cookies.
/// </summary>
public sealed class SiteVerificationDialog
{
    private readonly AppServices _services;
    private readonly SiteVerificationRequiredException _challenge;
    private readonly XamlRoot _xamlRoot;

    private string _activeCookies = string.Empty;
    private WebView2? _webView;
    private ContentDialog? _dialog;
    private TextBlock? _statusText;
    private bool _completing;

    public SiteVerificationDialog(AppServices services, SiteVerificationRequiredException challenge, XamlRoot xamlRoot)
    {
        _services = services;
        _challenge = challenge;
        _xamlRoot = xamlRoot;
    }

    public bool Verified { get; private set; }

    internal static bool IsImageCaptchaResponse(string html) =>
        html.Contains("vdimgck", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("系统安全验证", StringComparison.Ordinal) ||
        html.Contains("验证码不正确", StringComparison.Ordinal) ||
        html.Contains("验证码错误", StringComparison.Ordinal);

    internal static Uri CookieCollectionUri(Uri target) => new(target.GetLeftPart(UriPartial.Authority) + "/");

    internal static string ParseUserAgentScriptResult(string? scriptResult, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(scriptResult))
        {
            try
            {
                var userAgent = JsonSerializer.Deserialize<string>(scriptResult)?.Trim();
                if (!string.IsNullOrWhiteSpace(userAgent)) return userAgent;
            }
            catch (JsonException) { }
        }
        return fallback?.Trim() ?? string.Empty;
    }

    private static async Task<string> ReadBrowserUserAgentAsync(CoreWebView2 core) =>
        ParseUserAgentScriptResult(await core.ExecuteScriptAsync("navigator.userAgent"), core.Settings.UserAgent);

    public async Task<bool> ShowAsync()
    {
        if (_challenge.Kind == SiteVerificationKind.ImageCaptcha && _challenge.ImageChallenge is { } imgChallenge)
            return await ShowImageCaptchaAsync(imgChallenge);
        return await ShowBrowserChallengeAsync();
    }

    private async Task<bool> ShowImageCaptchaAsync(ImageCaptchaChallenge challenge)
    {
        _activeCookies = challenge.SeedCookies;

        var width = DialogKit.ComputeResponsiveWidth(_xamlRoot, preferred: 380, min: 280, max: 420);
        var hint = new TextBlock
        {
            Text = $"{_challenge.SiteName} 需要完成图形验证码后继续访问，验证通过后将自动记住本次会话。",
            Style = (Style)Application.Current.Resources["BodyText"],
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = width
        };
        var captchaImage = new Image
        {
            Height = 44,
            HorizontalAlignment = HorizontalAlignment.Left,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
        };
        var imageBorder = new Border
        {
            MinWidth = 128,
            Height = 52,
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(8),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            Child = captchaImage
        };
        var refreshBtn = new Button
        {
            Content = "换一张",
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center
        };
        var imageRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { imageBorder, refreshBtn }
        };
        var codeBox = new TextBox
        {
            Header = "验证码",
            PlaceholderText = "请输入图中字符",
            MaxLength = 16,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var status = new TextBlock
        {
            Text = "正在加载验证码图片…",
            Style = (Style)Application.Current.Resources["MetaText"],
            TextWrapping = TextWrapping.Wrap
        };
        _statusText = status;

        var panel = new StackPanel
        {
            Spacing = 12,
            Width = width,
            Children = { hint, imageRow, codeBox, status }
        };

        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader($"{_challenge.SiteName} · 安全验证", "SECURITY · 站点验证"),
            Content = panel,
            PrimaryButtonText = "提交验证",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        }, _xamlRoot, maxWidth: 460);
        _dialog = dialog;

        async Task LoadCaptchaImageAsync()
        {
            status.Text = "正在加载验证码图片…";
            refreshBtn.IsEnabled = false;
            try
            {
                var sep = challenge.CaptchaImageUri.Query.Length > 0 ? "&" : "?";
                var imgUrl = $"{challenge.CaptchaImageUri.AbsoluteUri}{sep}_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["User-Agent"] = challenge.UserAgent,
                    ["Referer"] = challenge.RefererUri.AbsoluteUri,
                    ["Accept"] = "image/avif,image/webp,image/apng,image/*,*/*;q=0.8"
                };
                if (!string.IsNullOrWhiteSpace(_activeCookies)) headers["Cookie"] = _activeCookies;
                var exchange = await _services.Http.GetExchangeAsync(imgUrl, headers, maxBytes: 1024 * 1024);
                if (exchange.SetCookies.Count > 0)
                    _activeCookies = SiteSessionStore.MergeCookies(_activeCookies, exchange.SetCookies);
                if (exchange.Payload.Content.Length < 16)
                {
                    status.Text = "验证码图片加载失败，请点击“换一张”重试。";
                    return;
                }
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(exchange.Payload.Content.AsBuffer());
                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                captchaImage.Source = bitmap;
                status.Text = "请输入图片中的验证码后点击“提交验证”。";
            }
            catch (Exception ex)
            {
                status.Text = "验证码图片加载失败：" + ex.Message;
            }
            finally
            {
                refreshBtn.IsEnabled = true;
            }
        }

        async Task<bool> TrySubmitAsync()
        {
            var code = codeBox.Text.Trim();
            if (code.Length == 0)
            {
                status.Text = "请先输入验证码。";
                return false;
            }
            status.Text = "正在验证…";
            try
            {
                var fields = new List<KeyValuePair<string, string>>(challenge.HiddenFields)
                {
                    new(challenge.CodeFieldName, code)
                };
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["User-Agent"] = challenge.UserAgent,
                    ["Referer"] = challenge.RefererUri.AbsoluteUri,
                    ["Origin"] = challenge.RefererUri.GetLeftPart(UriPartial.Authority),
                    ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8"
                };
                if (!string.IsNullOrWhiteSpace(_activeCookies)) headers["Cookie"] = _activeCookies;

                var exchange = await _services.Http.PostFormAsync(challenge.FormActionUri.AbsoluteUri, fields, headers, followRedirects: true);
                var merged = SiteSessionStore.MergeCookies(_activeCookies, exchange.SetCookies);
                if (!string.IsNullOrWhiteSpace(merged)) _activeCookies = merged;

                var html = SourceHttpClient.DecodeText(exchange.Payload.Content);
                if (IsImageCaptchaResponse(html) || NativeSiteToolkit.IsBrowserChallenge(exchange, html) || (int)exchange.StatusCode >= 400)
                {
                    status.Text = "验证码不正确或已过期，请重新输入。";
                    codeBox.Text = string.Empty;
                    await LoadCaptchaImageAsync();
                    return false;
                }

                if (string.IsNullOrWhiteSpace(_activeCookies))
                {
                    status.Text = "站点未返回会话凭据，请重试。";
                    return false;
                }

                // Many MacCMS/SeaCMS endpoints consume the CAPTCHA on POST and return the real page directly;
                // re-querying the search URL immediately can trigger server-side search cooldown or re-CAPTCHA.
                var postAlreadyVerified = (int)exchange.StatusCode is >= 200 and < 300 &&
                    NativeSiteToolkit.IsSameSiteOrUpgrade(_challenge.TargetUri, exchange.Payload.FinalUri) &&
                    html.Length >= 200;
                if (!postAlreadyVerified)
                {
                    var verifyHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["User-Agent"] = challenge.UserAgent,
                        ["Referer"] = challenge.RefererUri.AbsoluteUri,
                        ["Accept-Language"] = "zh-CN,zh;q=0.9,en;q=0.8",
                        ["Cookie"] = _activeCookies,
                        ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8"
                    };
                    var verifiedExchange = await _services.Http.GetExchangeAsync(_challenge.TargetUri.AbsoluteUri, verifyHeaders,
                        maxBytes: 3 * 1024 * 1024, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromSeconds(8));
                    var refreshedCookies = SiteSessionStore.MergeCookies(_activeCookies, verifiedExchange.SetCookies);
                    if (!string.IsNullOrWhiteSpace(refreshedCookies)) _activeCookies = refreshedCookies;
                    if (!NativeSiteToolkit.IsVerifiedResponse(_challenge.TargetUri, verifiedExchange) ||
                        IsImageCaptchaResponse(SourceHttpClient.DecodeText(verifiedExchange.Payload.Content)))
                    {
                        status.Text = "原请求仍未通过验证，请重新输入验证码。";
                        codeBox.Text = string.Empty;
                        await LoadCaptchaImageAsync();
                        return false;
                    }
                }

                await _services.SiteSessions.SaveAsync(_challenge.TargetUri, _activeCookies, challenge.UserAgent);
                if (!MediaRequestHeaders.SameOrigin(_challenge.TargetUri, exchange.Payload.FinalUri) &&
                    NativeSiteToolkit.IsSameSiteOrUpgrade(_challenge.TargetUri, exchange.Payload.FinalUri))
                    await _services.SiteSessions.SaveAsync(exchange.Payload.FinalUri, _activeCookies, challenge.UserAgent);
                Verified = true;
                return true;
            }
            catch (Exception ex)
            {
                status.Text = "验证提交失败：" + ex.Message;
                return false;
            }
        }

        refreshBtn.Click += async (_, _) => await LoadCaptchaImageAsync();
        codeBox.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                _ = SubmitAndCloseAsync();
            }
        };

        async Task SubmitAndCloseAsync()
        {
            if (_completing) return;
            _completing = true;
            try
            {
                if (await TrySubmitAsync()) dialog.Hide();
            }
            finally { _completing = false; }
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (!await TrySubmitAsync()) args.Cancel = true;
            }
            finally { deferral.Complete(); }
        };

        dialog.Opened += async (_, _) =>
        {
            codeBox.Focus(FocusState.Programmatic);
            await LoadCaptchaImageAsync();
        };

        await DialogKit.ShowAsync(dialog);
        return Verified;
    }

    internal static async Task<string[]> ReadSeedPathsAsync(CoreWebView2 core)
    {
        const string inspect = """
            (() => {
              if (document.readyState === 'loading' || document.querySelector(
                  '#challenge-form,#challenge-running,#cf-challenge-running,#challenge-stage,#cf-error-details')) return [];
              if (/Just a moment|Attention Required|请稍候|安全验证|正在验证/i.test(document.title)) return [];
              const links = new Set();
              for (const a of document.querySelectorAll("a[href*='/movies/']")) {
                if (a.origin === location.origin && /^\/movies\/[0-9]{1,16}\/?$/.test(a.pathname)) links.add(a.pathname);
                if (links.size >= 3) break;
              }
              return Array.from(links);
            })()
            """;
        var json = await core.ExecuteScriptAsync(inspect);
        if (string.IsNullOrEmpty(json) || json.Length > 512 || json[0] != '[') return [];
        return JsonSerializer.Deserialize<string[]>(json) ?? [];
    }

    private async Task<bool> ShowBrowserChallengeAsync()
    {
        bool seed = _challenge.Kind == SiteVerificationKind.SeedCatalog;
        using var closed = new CancellationTokenSource();
        var viewWidth = DialogKit.ComputeResponsiveWidth(_xamlRoot, preferred: 520, min: 300, max: 540);
        var viewHeight = DialogKit.ComputeResponsiveHeight(_xamlRoot?.Size.Height ?? 0, preferred: 400, min: 220, max: 440);
        var hint = new TextBlock
        {
            Text = seed ? "在原站完成验证，影片目录出现后自动返回。" : $"请在下方页面中完成 {_challenge.SiteName} 的安全验证，验证通过后将自动保存会话并恢复访问。",
            Style = (Style)Application.Current.Resources["BodyText"],
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = viewWidth
        };
        var status = new TextBlock
        {
            Text = "正在加载验证页面…",
            Style = (Style)Application.Current.Resources["MetaText"],
            TextWrapping = TextWrapping.Wrap
        };
        _statusText = status;

        var webView = new WebView2
        {
            Width = viewWidth,
            Height = viewHeight
        };
        _webView = webView;

        var panel = new StackPanel
        {
            Spacing = 10,
            Width = viewWidth,
            Children = { hint, webView, status }
        };

        var dialog = DialogKit.Configure(new ContentDialog
        {
            Title = DialogKit.BuildHeader($"{_challenge.SiteName} · 安全验证", "SECURITY · 浏览器验证"),
            Content = panel,
            PrimaryButtonText = "我已完成验证",
            CloseButtonText = "取消",
            DefaultButton = seed ? ContentDialogButton.None : ContentDialogButton.Primary
        }, _xamlRoot, maxWidth: 580);
        _dialog = dialog;

        async Task<string> CollectSameSiteCookieHeaderAsync(CoreWebView2 core, Uri displayed)
        {
            var uris = new List<string> { CookieCollectionUri(_challenge.TargetUri).AbsoluteUri, _challenge.TargetUri.AbsoluteUri };
            var displayedRoot = CookieCollectionUri(displayed).AbsoluteUri;
            if (!uris.Contains(displayedRoot, StringComparer.OrdinalIgnoreCase)) uris.Add(displayedRoot);
            if (!uris.Contains(displayed.AbsoluteUri, StringComparer.OrdinalIgnoreCase)) uris.Add(displayed.AbsoluteUri);
            if (_challenge.TargetUri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase) ||
                _challenge.TargetUri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var biliOrigin in new[] { "https://www.bilibili.com/", "https://api.bilibili.com/", "https://search.bilibili.com/" })
                    if (!uris.Contains(biliOrigin, StringComparer.OrdinalIgnoreCase)) uris.Add(biliOrigin);
            }
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var uri in uris)
            {
                var batch = await core.CookieManager.GetCookiesAsync(uri);
                foreach (var c in batch)
                {
                    if (!string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Value))
                        map[c.Name.Trim()] = c.Value.Trim();
                }
            }
            return string.Join("; ", map.Select(pair => $"{pair.Key}={pair.Value}"));
        }

        async Task<bool> CaptureCookiesAndSaveAsync()
        {
            if (_webView?.CoreWebView2 is not { } core) return false;
            if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var displayed) ||
                !NativeSiteToolkit.IsSameSiteOrUpgrade(_challenge.TargetUri, displayed))
            {
                status.Text = "请在原站完成验证。";
                return false;
            }
            if (seed)
            {
                // Read only same-origin film paths. A title change, cookies or
                // successful navigation alone do not prove the check passed.
                var links = await ReadSeedPathsAsync(core);
                if (closed.IsCancellationRequested || !ReferenceEquals(_webView?.CoreWebView2, core) ||
                    core.Source != displayed.AbsoluteUri) return false;
                if (_services.NativeVod.SeedCatalog?.ConfirmBrowserCatalog(_challenge.TargetUri, displayed, links) == true)
                    return Verified = true;
                status.Text = "等待原站显示影片目录…";
                return false;
            }
            var header = await CollectSameSiteCookieHeaderAsync(core, displayed);
            if (string.IsNullOrWhiteSpace(header))
            {
                status.Text = "尚未检测到验证通过的会话 Cookie，请等待页面加载完成或继续验证。";
                return false;
            }
            var ua = await ReadBrowserUserAgentAsync(core);
            if (string.IsNullOrWhiteSpace(ua))
            {
                status.Text = "无法读取浏览器标识，请重新打开验证窗口后重试。";
                return false;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = ua,
                ["Cookie"] = header,
                ["Referer"] = CookieCollectionUri(displayed).AbsoluteUri,
                ["Accept-Language"] = "zh-CN,zh;q=0.9,en;q=0.8",
                ["Accept"] = "text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8"
            };
            var exchange = await _services.Http.GetExchangeAsync(_challenge.TargetUri.AbsoluteUri, headers,
                maxBytes: 3 * 1024 * 1024, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromSeconds(8));
            if (!NativeSiteToolkit.IsVerifiedResponse(_challenge.TargetUri, exchange) &&
                !string.Equals(displayed.AbsoluteUri, _challenge.TargetUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            {
                exchange = await _services.Http.GetExchangeAsync(displayed.AbsoluteUri, headers,
                    maxBytes: 3 * 1024 * 1024, scopeRedirectHeaders: true, requestTimeout: TimeSpan.FromSeconds(8));
            }
            if (!NativeSiteToolkit.IsVerifiedResponse(_challenge.TargetUri, exchange))
            {
                status.Text = "原请求仍未通过验证，请完成原站页面提示后重试。";
                return false;
            }
            var finalCookies = SiteSessionStore.MergeCookies(header, exchange.SetCookies);
            if (string.IsNullOrWhiteSpace(finalCookies)) finalCookies = header;
            var isBiliChallenge = _challenge.TargetUri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase) ||
                _challenge.TargetUri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase);
            if (isBiliChallenge &&
                !finalCookies.Contains("buvid3=", StringComparison.OrdinalIgnoreCase) &&
                !finalCookies.Contains("bili_ticket=", StringComparison.OrdinalIgnoreCase) &&
                !finalCookies.Contains("SESSDATA=", StringComparison.OrdinalIgnoreCase))
            {
                status.Text = "尚未检测到 B 站验证会话，请在页面中完成验证后重试。";
                return false;
            }
            await _services.SiteSessions.SaveAsync(_challenge.TargetUri, finalCookies, ua);
            if (isBiliChallenge)
                await _services.SiteSessions.SaveAsync(new Uri("https://api.bilibili.com/"), finalCookies, ua);
            if (!MediaRequestHeaders.SameOrigin(_challenge.TargetUri, displayed))
                await _services.SiteSessions.SaveAsync(displayed, finalCookies, ua);
            if (!MediaRequestHeaders.SameOrigin(_challenge.TargetUri, exchange.Payload.FinalUri) &&
                !MediaRequestHeaders.SameOrigin(displayed, exchange.Payload.FinalUri))
                await _services.SiteSessions.SaveAsync(exchange.Payload.FinalUri, finalCookies, ua);
            Verified = true;
            return true;
        }

        async Task WatchSeedAsync(CancellationToken token)
        {
            // Some challenges replace the current document without raising a
            // second NavigationCompleted event. Never interact with the challenge.
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(650));
                while (await timer.WaitForNextTickAsync(token) && !Verified)
                {
                    if (_completing) continue;
                    _completing = true;
                    try
                    {
                        if (await CaptureCookiesAndSaveAsync() && !token.IsCancellationRequested)
                        {
                            dialog.Hide();
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                    {
                        if (token.IsCancellationRequested) break;
                    }
                    finally { _completing = false; }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Diagnostics.Log($"浏览器目录复查中断 {ex.GetType().Name}"); }
        }

        dialog.Opened += async (_, _) =>
        {
            try
            {
                var env = await WebViewRuntime.CreateEnvironmentAsync();
                if (_webView != webView) return;
                await webView.EnsureCoreWebView2Async(env);
                if (_webView != webView) return;
                var core = webView.CoreWebView2;
                core.IsMuted = true;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.NewWindowRequested += (_, args) => args.Handled = true;
                core.DownloadStarting += (_, args) => args.Cancel = true;
                core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                if (seed)
                {
                    core.NavigationStarting += (_, args) =>
                    {
                        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) ||
                            !SeedhubVodProvider.IsBrowserOrigin(next) ||
                            !NativeSiteToolkit.IsSameSiteOrUpgrade(_challenge.TargetUri, next)) args.Cancel = true;
                    };
                }
                core.Settings.AreDefaultScriptDialogsEnabled = true;
                core.Settings.IsStatusBarEnabled = false;
                core.NavigationCompleted += async (sender, args) =>
                {
                    try
                    {
                        if (seed || !args.IsSuccess || _completing || Verified || _webView != webView) return;
                        var title = sender.DocumentTitle ?? string.Empty;
                        status.Text = string.IsNullOrWhiteSpace(title) ? "页面已加载，请完成安全验证。" : $"当前页面：{title}";
                        var isChallengeTitle =
                            title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Attention Required", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("请稍候", StringComparison.Ordinal) ||
                            title.Contains("正在验证", StringComparison.Ordinal) ||
                            title.Contains("安全验证", StringComparison.Ordinal);
                        if (!isChallengeTitle && Uri.TryCreate(sender.Source, UriKind.Absolute, out var current) &&
                            NativeSiteToolkit.IsSameSiteOrUpgrade(_challenge.TargetUri, current))
                        {
                            var collected = await CollectSameSiteCookieHeaderAsync(sender, current);
                            if (!string.IsNullOrWhiteSpace(collected))
                            {
                                _completing = true;
                                try
                                {
                                    if (await CaptureCookiesAndSaveAsync())
                                    {
                                        status.Text = "验证已通过，正在返回…";
                                        dialog.Hide();
                                    }
                                }
                                finally { _completing = false; }
                            }
                        }
                    }
                    catch (Exception ex) { Diagnostics.Log($"WebView 验证检测异常: {ex.Message}"); }
                };
                core.Navigate(_challenge.TargetUri.AbsoluteUri);
                if (seed) await WatchSeedAsync(closed.Token);
            }
            catch (Exception ex)
            {
                status.Text = "无法打开内置验证视图：" + ex.Message;
            }
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (_completing) { args.Cancel = true; return; }
            var deferral = args.GetDeferral();
            try
            {
                _completing = true;
                if (!await CaptureCookiesAndSaveAsync()) args.Cancel = true;
            }
            catch (Exception ex)
            {
                status.Text = "读取验证会话失败：" + ex.Message;
                args.Cancel = true;
            }
            finally { _completing = false; deferral.Complete(); }
        };

        try
        {
            await DialogKit.ShowAsync(dialog);
        }
        finally
        {
            closed.Cancel();
            try { _webView?.Close(); } catch { }
            _webView = null;
        }
        return Verified;
    }

}
