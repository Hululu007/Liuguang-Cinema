// WinUI QA only. Offline browser fixture, with no private sessions or live challenge interactions.
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using TV.Controls;
using TV.Services.Vod.Native;

namespace TV;

public sealed partial class MainWindow
{
    private async Task CheckSeedVerificationAsync(string root)
    {
        void Write(object value) => File.AppendAllText(Path.Combine(root, "window.jsonl"),
            JsonSerializer.Serialize(value) + Environment.NewLine);
        var view = new WebView2 { Width = 520, Height = 400, IsHitTestVisible = false };
        Canvas.SetLeft(view, -4096);
        BackgroundBrowserHost.Children.Add(view);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var act = "init";
        try
        {
            if (!WindowPlaybackAudio.ToMemory) throw new InvalidOperationException();
            var token = lifetime.Token;
            var folder = Path.Combine(root, "seed-test");
            Directory.CreateDirectory(folder);
            const string links = """<a href="/movies/9/">9</a><a href="/movies/7/">7</a>""";
            await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), "<!doctype html><meta charset=utf-8>" +
                """<title>SeedHub</title><body><div id="challenge-form">Challenge</div>""" + links + "</body>", token);
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, Path.Combine(root, "seed-browser"),
                new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--mute-audio" });
            await view.EnsureCoreWebView2Async(environment);
            var browser = view.CoreWebView2;
            browser.IsMuted = true;
            browser.SetVirtualHostNameToFolderMapping("catalog.example", folder, CoreWebView2HostResourceAccessKind.DenyCors);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.NavigationCompleted += (_, args) => { if (args.IsSuccess) loaded.TrySetResult(); };
            browser.Navigate("https://catalog.example/index.html");
            await loaded.Task.WaitAsync(token);
            act = "challenge";
            if ((await SiteVerificationDialog.ReadSeedPathsAsync(browser)).Length != 0) throw new InvalidDataException();
            act = "unrelated";
            await browser.ExecuteScriptAsync("""document.body.innerHTML = '<a href="/movies/9/">9</a><a href="https://elsewhere.example/movies/7/">7</a><a href="/movies/9/">9</a><a href="/categories/1/movies/">1</a>';""");
            var partial = await SiteVerificationDialog.ReadSeedPathsAsync(browser);
            if (partial.Length != 1 || partial[0] != "/movies/9/") throw new InvalidDataException();
            act = "dynamic";
            await browser.ExecuteScriptAsync("""document.body.insertAdjacentHTML("beforeend",'<a href="/movies/7/">7</a>');""");
            var complete = await SiteVerificationDialog.ReadSeedPathsAsync(browser);
            if (complete.Length != 2) throw new InvalidDataException();
            var provider = App.Services.NativeVod.SeedCatalog!;
            var official = new Uri("https://www.seedhub.cc/");
            if (provider.ConfirmBrowserCatalog(official, official, partial) ||
                provider.ConfirmBrowserCatalog(official, new Uri("https://seeduck.cc/"), complete) ||
                !provider.ConfirmBrowserCatalog(official, official, complete)) throw new InvalidDataException();
            Write(new { completed = true, blocked = true, distinct = complete.Length, crossOriginRejected = true });
        }
        catch (Exception ex) { Write(new { act, error = ex.GetType().Name, ex.HResult }); }
        finally
        {
            try { view.Close(); } finally { BackgroundBrowserHost.Children.Remove(view); }
            if (!_closing) await ShutdownAsync();
        }
    }
}
