using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;
using TV.Services.Http;

namespace TV.Services.Playback;

/// <summary>WebView2 renders verification-dependent HTML. Playback media is parsed separately in C# without executing player scripts.
/// </summary>
public sealed partial class SniffService : IDisposable
{
    private readonly DispatcherQueue? _dispatcher;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;
    private Canvas? _host;
    private WebView2? _webView;
    private Task<bool>? _ready;
    internal string? RuntimeIssue { get; private set; }
    public SniffService(DispatcherQueue? dispatcher) => _dispatcher = dispatcher;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Detach();
    }

    public void Attach(Canvas host) => _host = host;

    public void Detach()
    {
        if (_dispatcher is { HasThreadAccess: false } dispatcher)
        {
            dispatcher.TryEnqueue(Detach);
            return;
        }
        var host = _host;
        _host = null;
        _ready = null;
        RuntimeIssue = null;
        if (_webView is not { } webView) return;
        _webView = null;
        webView.Close();
        host?.Children.Remove(webView);
    }

    private static WebView2 CreateView(Canvas host)
    {
        var view = new WebView2
        {
            Width = 640,
            Height = 360,
            Opacity = 0.01,
            IsHitTestVisible = false,
            DefaultBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0)
        };
        // WebView2 uses its own HWND, so a parent's opacity does not reliably hide it.
        Canvas.SetLeft(view, -1024);
        host.Children.Add(view);
        return view;
    }

    internal Task<string?> ReadPageHtmlAsync(Uri page, string readySelector, CancellationToken cancellationToken) =>
        ReadPageHtmlAsync(page, readySelector, TimeSpan.FromSeconds(12), cancellationToken);

    internal Task<string?> ReadPageHtmlAsync(Uri page, string readySelector, TimeSpan timeout,
        CancellationToken cancellationToken) => ReadPageHtmlAsync(page, readySelector, null, timeout, cancellationToken);

    internal async Task<string?> ReadPageHtmlAsync(Uri page, string readySelector, string? secondarySelector,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        if (!MediaRequestHeaders.IsHttpAddress(page)) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                if (!await EnsureReadyAsync().WaitAsync(deadline.Token).ConfigureAwait(false)) return null;
                return await RunOnUi(token => ReadRenderedHtmlAsync(page, readySelector, secondarySelector, token), deadline.Token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private async Task<string?> ReadRenderedHtmlAsync(Uri page, string selector, string? secondary, CancellationToken token)
    {
        if (_webView?.CoreWebView2 is not { } core) return null;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        void Starting(CoreWebView2 _, CoreWebView2NavigationStartingEventArgs args)
        {
            if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var destination) || !MediaRequestHeaders.SameOrigin(page, destination))
                args.Cancel = true;
            else
                navigationId = args.NavigationId;
        }
        void Loaded(CoreWebView2 _, CoreWebView2DOMContentLoadedEventArgs args)
        {
            if (navigationId == args.NavigationId) loaded.TrySetResult();
        }
        core.NavigationStarting += Starting;
        core.DOMContentLoaded += Loaded;
        try
        {
            token.ThrowIfCancellationRequested();
            core.Navigate(page.AbsoluteUri);
            await loaded.Task.WaitAsync(token);
            // Some feeds publish the weekly schedule after the main rail. Wait
            // briefly for it without turning an optional section into a timeout.
            if (secondary != null)
            {
                var ready = $$"""
                    (() => document.querySelector({{JsonSerializer.Serialize(secondary)}}) &&
                        document.querySelector({{JsonSerializer.Serialize(selector)}}) ? 2 :
                        document.querySelector({{JsonSerializer.Serialize(selector)}}) ? 1 : 0)()
                    """;
                long firstRail = 0;
                while (true)
                {
                    var state = await core.ExecuteScriptAsync(ready).AsTask().WaitAsync(token);
                    if (state == "2") break;
                    if (state == "1")
                    {
                        if (firstRail == 0) firstRail = Environment.TickCount64;
                        else if (Environment.TickCount64 - firstRail >= 1800) break;
                    }
                    await Task.Delay(180, token);
                }
            }
            var script = $$"""
                (() => {
                    if (!document.querySelector({{JsonSerializer.Serialize(selector)}})) return null;
                    const page = document.documentElement.cloneNode(true);
                    page.querySelectorAll('script,style,noscript').forEach(element => element.remove());
                    const html = page.outerHTML;
                    return html.length <= 2097152 ? html : null;
                })()
                """;
            while (true)
            {
                var result = await core.ExecuteScriptAsync(script).AsTask().WaitAsync(token);
                if (!string.IsNullOrEmpty(result) && result != "null" && result != "undefined")
                    return JsonSerializer.Deserialize<string>(result);
                await Task.Delay(180, token);
            }
        }
        finally
        {
            core.NavigationStarting -= Starting;
            core.DOMContentLoaded -= Loaded;
            try { core.Stop(); core.Navigate("about:blank"); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private Task<bool> EnsureReadyAsync()
    {
        if (_ready is { IsFaulted: true } or { IsCanceled: true } or { IsCompletedSuccessfully: true, Result: false }) _ready = null;
        return _ready ??= RunOnUi<bool>(async _ =>
        {
            if (_host is not { } host) return false;
            var webView = _webView ??= CreateView(host);
            try
            {
                var environment = await WebViewRuntime.CreateEnvironmentAsync();
                if (!ReferenceEquals(_webView, webView)) return false;
                await webView.EnsureCoreWebView2Async(environment);
                if (!ReferenceEquals(_webView, webView)) return false;
                var core = webView.CoreWebView2;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.IsMuted = true;
                core.NewWindowRequested += (_, args) => args.Handled = true;
                core.DownloadStarting += (_, args) => args.Cancel = true;
                core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
                core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                core.ProcessFailed += (_, _) => ResetAfterCrash(webView);
                RuntimeIssue = null;
                return true;
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_webView, webView))
                {
                    RuntimeIssue = ex is WebViewRuntimeUnavailableException ? ex.Message : null;
                    Diagnostics.Log($"Sniffer init failed: {ex.GetType().Name}");
                    _webView = null;
                    webView.Close();
                    host.Children.Remove(webView);
                }
                return false;
            }
        }, CancellationToken.None);
    }

    private void ResetAfterCrash(WebView2 crashed)
    {
        if (!ReferenceEquals(_webView, crashed)) return;
        Diagnostics.Log("WebView2 sniffer process failed; resetting instance.");
        _webView = null;
        _ready = null;
        try { crashed.Close(); } catch { }
        try { _host?.Children.Remove(crashed); } catch { }
    }

    private Task<T> RunOnUi<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_dispatcher is null || !_dispatcher.TryEnqueue(async () =>
        {
            try { completion.TrySetResult(await work(cancellationToken)); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
            completion.TrySetException(new InvalidOperationException("界面线程不可用。"));
        return completion.Task;
    }
}
