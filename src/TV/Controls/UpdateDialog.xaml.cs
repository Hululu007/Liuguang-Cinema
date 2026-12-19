using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Services.Updates;

namespace TV.Controls;

public sealed partial class UpdateDialog : ContentDialog, IDisposable
{
    private readonly AppUpdateRelease _release;
    private readonly AppUpdateService _updates;
    private CancellationTokenSource? _download;

    public UpdateDialog(AppUpdateRelease release, AppUpdateService updates)
    {
        _release = release;
        _updates = updates;
        InitializeComponent();
        VersionText.Text = $"{updates.CurrentVersion.ToString(3)} → {release.Version.ToString(3)}";
        ReleaseTitleText.Text = string.IsNullOrWhiteSpace(release.Title) ? "流光影院 " + release.Version.ToString(3) : release.Title;
        NotesText.Text = FormatNotes(release.Notes);
        try
        {
            var package = updates.SelectPackage(release);
            var label = string.IsNullOrWhiteSpace(package.SelectionReason)
                ? (package.Incremental ? "增量更新" : "完整安装")
                : $"{(package.Incremental ? "增量更新" : "完整安装")}（{package.SelectionReason}）";
            var size = package.Asset.Size > 0
                ? $" · {(package.Asset.SizeApproximate ? "约 " : "")}{FormatSize(package.Asset.Size)}"
                : "";
            PackageText.Text = $"{label}{size} · 下载后校验 SHA-256";
        }
        catch (Exception ex)
        {
            PackageText.Text = ex.Message;
        }
        Opened += (_, _) =>
        {
            ContentRoot.Width = DialogKit.ComputeResponsiveWidth(XamlRoot, preferred: 480, min: 300, max: 500);
            NotesScroller.MaxHeight = DialogKit.ComputeResponsiveHeight(XamlRoot?.Size.Height ?? 0, preferred: 260, min: 140, max: 280);
        };
        PrimaryButtonClick += OnPrimaryClick;
        SecondaryButtonClick += OnSecondaryClick;
        CloseButtonClick += (_, _) => CancelDownload();
        Closing += (_, _) => CancelDownload();
    }

    public void Dispose()
    {
        var pending = Interlocked.Exchange(ref _download, null);
        if (pending is null) return;
        try { pending.Cancel(); }
        catch (ObjectDisposedException) { }
        try { pending.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private async void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var cts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _download, cts, null) is not null)
        {
            cts.Dispose();
            return;
        }
        var token = cts.Token;
        IsPrimaryButtonEnabled = false;
        IsSecondaryButtonEnabled = false;
        PrimaryButtonText = "正在下载";
        CloseButtonText = "取消下载";
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgress.IsIndeterminate = true;
        StatusText.Text = "正在测速并优选最快下载线路，下载完成后会自动校验 SHA-256 并安装。";
        var progress = new Progress<UpdateDownloadProgress>(value =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref _download), cts)) return;
            if (value.Downloaded == 0 && !string.IsNullOrWhiteSpace(value.RouteLabel))
            {
                DownloadProgress.IsIndeterminate = true;
                ProgressText.Text = value.RouteLabel;
                return;
            }
            DownloadProgress.IsIndeterminate = value.Total <= 0;
            if (value.Total > 0) DownloadProgress.Value = Math.Clamp(value.Percent, 0, 100);
            var speedText = value.BytesPerSecond >= 1024 * 1024
                ? $" · {value.BytesPerSecond / 1024d / 1024:0.0} MB/s"
                : value.BytesPerSecond >= 1024
                    ? $" · {value.BytesPerSecond / 1024d:0} KB/s"
                    : string.Empty;
            var routeText = string.IsNullOrWhiteSpace(value.RouteLabel) ? string.Empty : $" · {value.RouteLabel}";
            ProgressText.Text = value.Total > 0
                ? $"{FormatSize(value.Downloaded)} / {FormatSize(value.Total)} · {value.Percent:0}%{speedText}{routeText}"
                : $"已下载 {FormatSize(value.Downloaded)}{speedText}{routeText}";
        });
        try
        {
            await Task.Run(AppUpdateService.CheckInstallerTempDirectory, token);
            token.ThrowIfCancellationRequested();
            var downloaded = await _updates.DownloadAsync(_release, progress, token);
            token.ThrowIfCancellationRequested();
            StatusText.Text = $"{(downloaded.Package.Incremental ? "增量补丁" : "完整安装包")}已校验，正在启动安装。";
            PrimaryButtonText = "正在安装";
            CloseButtonText = "请稍候";
            _updates.RecordInstallAttempt(downloaded.Package, _release.Version);
            App.Window.BeginUpdateInstallation(downloaded.Path);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消下载，可稍后继续；已下载的部分会保留用于断点续传。";
        }
        catch (Exception ex)
        {
            Services.Diagnostics.Log($"更新下载失败: {ex.GetType().Name} {ex.Message}");
            ProgressPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = "更新失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _download, null, cts), cts))
            {
                try { cts.Dispose(); }
                catch (ObjectDisposedException) { }
            }
            if (!App.Window.IsClosing)
            {
                IsPrimaryButtonEnabled = true;
                IsSecondaryButtonEnabled = true;
                PrimaryButtonText = "重试下载";
                CloseButtonText = "关闭";
            }
        }
    }

    private async void OnSecondaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var uri = new Uri("https://github.com/binchen6/Liuguang-Cinema/releases/tag/" + Uri.EscapeDataString(_release.Tag));
        await Windows.System.Launcher.LaunchUriAsync(uri);
    }

    private void CancelDownload()
    {
        var current = Volatile.Read(ref _download);
        if (current is null) return;
        try { current.Cancel(); }
        catch (ObjectDisposedException) { return; }
        StatusText.Text = "正在取消下载…";
    }

    internal static string FormatNotes(string notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return "此版本未提供详细更新说明。";
        var lines = notes.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var output = new StringBuilder();
        foreach (var raw in lines.Take(500))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (output.Length > 0 && output[^1] != '\n') output.AppendLine();
                continue;
            }
            if (line.StartsWith("<!--", StringComparison.Ordinal) && line.EndsWith("-->", StringComparison.Ordinal))
                continue;
            line = line.Replace("[FORCE-FULL-UPDATE]", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (line.Length == 0) continue;
            line = Regex.Replace(line, @"^#{1,6}\s*", string.Empty, RegexOptions.CultureInvariant);
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)) line = "• " + line[2..];
            line = line.Replace("**", string.Empty, StringComparison.Ordinal).Replace("`", string.Empty, StringComparison.Ordinal);
            if (output.Length > 0 && output[^1] != '\n') output.AppendLine();
            output.Append(line);
            if (output.Length > 40_000) break;
        }
        return output.ToString().Trim();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes / 1024d / 1024:0.##} MB"
    };
}
