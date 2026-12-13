using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Models;
using TV.Services.Library;

namespace TV.Controls;

public sealed partial class MediaServerDialog : ContentDialog
{
    private readonly MediaServerService _service;
    private readonly MediaServerConfig? _editing;
    private MediaServerTestResult? _lastPassedTest;
    // Each handler owns its token source. Edits and close only signal cancellation.
    private Action? _cancelOperation;

    public MediaServerConfig? SavedServer { get; private set; }

    public MediaServerDialog(MediaServerService service, MediaServerConfig? editing = null)
    {
        _service = service;
        _editing = editing?.Copy();
        InitializeComponent();

        if (_editing is not null)
        {
            DialogTitleText.Text = $"编辑 {_editing.KindLabel} 影视库";
            PrimaryButtonText = "保存更改";
            KindBox.SelectedIndex = (int)_editing.Kind;
            KindBox.IsEnabled = false;
            NameBox.Text = _editing.Name;
            AddressBox.Text = _editing.Address;
            RootPathBox.Text = _editing.RootPath;
            UsernameBox.Text = _editing.Username;
            UseApiKeySwitch.IsOn = _editing.UseApiKey;
            if (!string.IsNullOrEmpty(_editing.ProtectedSecret))
                SecretBox.PlaceholderText = "已加密保存，留空保持不变";
        }
        UpdateFieldsForKind();
        AddressBox.TextChanged += (_, _) => InvalidateTest();
        RootPathBox.TextChanged += (_, _) => InvalidateTest();
        UsernameBox.TextChanged += (_, _) => InvalidateTest();
        SecretBox.PasswordChanged += (_, _) => InvalidateTest();
        Closed += (_, _) => InvalidateTest();
    }

    private void InvalidateTest()
    {
        _lastPassedTest = null;
        _cancelOperation?.Invoke();
    }

    private MediaServerKind SelectedKind => (MediaServerKind)Math.Clamp(KindBox.SelectedIndex, 0, 3);

    private void OnKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddressLabel is null) return;
        InvalidateTest();
        UpdateFieldsForKind();
    }

    private void OnAuthModeToggled(object sender, RoutedEventArgs e)
    {
        if (SecretLabel is null) return;
        InvalidateTest();
        UpdateFieldsForKind();
    }

    private void UpdateFieldsForKind()
    {
        var kind = SelectedKind;
        var isEmbyFamily = kind is MediaServerKind.Emby or MediaServerKind.Jellyfin;
        UseApiKeySwitch.Visibility = isEmbyFamily ? Visibility.Visible : Visibility.Collapsed;
        RootPathPanel.Visibility = isEmbyFamily ? Visibility.Collapsed : Visibility.Visible;
        PickNasFolderButton.Visibility = kind == MediaServerKind.Nas ? Visibility.Visible : Visibility.Collapsed;

        switch (kind)
        {
            case MediaServerKind.Emby:
                AddressLabel.Text = "Emby 服务器地址";
                AddressBox.PlaceholderText = "http://192.168.1.10:8096";
                break;
            case MediaServerKind.Jellyfin:
                AddressLabel.Text = "Jellyfin 服务器地址";
                AddressBox.PlaceholderText = "http://192.168.1.10:8096";
                break;
            case MediaServerKind.WebDav:
                AddressLabel.Text = "WebDAV 服务地址";
                AddressBox.PlaceholderText = "https://nas.local:5006/dav";
                RootPathLabel.Text = "起始目录（选填）";
                RootPathBox.PlaceholderText = "例如 /Movies（留空从根目录浏览）";
                break;
            case MediaServerKind.Nas:
                AddressLabel.Text = "NAS 共享路径（UNC / 映射盘）";
                AddressBox.PlaceholderText = @"\\192.168.1.10\Movies 或 Z:\Movies";
                RootPathLabel.Text = "默认子目录（选填）";
                RootPathBox.PlaceholderText = "例如 4K电影（留空从共享根目录浏览）";
                break;
        }

        if (isEmbyFamily && UseApiKeySwitch.IsOn)
        {
            UsernameLabel.Text = "匹配用户名（选填）";
            UsernameBox.PlaceholderText = "留空自动选用首个可用用户";
            SecretLabel.Text = "API Key";
            SecretBox.PlaceholderText = _editing is not null && !string.IsNullOrEmpty(_editing.ProtectedSecret)
                ? "已加密保存，留空保持不变" : "请输入 Emby / Jellyfin API Key";
        }
        else if (isEmbyFamily)
        {
            UsernameLabel.Text = "用户名";
            UsernameBox.PlaceholderText = "请输入 Emby / Jellyfin 用户名";
            SecretLabel.Text = "密码";
            SecretBox.PlaceholderText = _editing is not null && !string.IsNullOrEmpty(_editing.ProtectedSecret)
                ? "已加密保存，留空保持不变" : "请输入密码（可为空）";
        }
        else
        {
            UsernameLabel.Text = kind == MediaServerKind.Nas ? "NAS 用户名（免密可留空）" : "WebDAV 用户名（匿名可留空）";
            UsernameBox.PlaceholderText = "选填";
            SecretLabel.Text = "密码（免密可留空）";
            SecretBox.PlaceholderText = _editing is not null && !string.IsNullOrEmpty(_editing.ProtectedSecret)
                ? "已加密保存，留空保持不变" : "本机 DPAPI 加密存储";
        }
    }

    private MediaServerConfig BuildDraft(out string? plainSecret)
    {
        var draft = _editing?.Copy() ?? new MediaServerConfig();
        draft.Kind = SelectedKind;
        draft.Name = NameBox.Text.Trim();
        draft.Address = AddressBox.Text.Trim();
        draft.RootPath = RootPathBox.Text.Trim();
        draft.Username = UsernameBox.Text.Trim();
        draft.UseApiKey = draft.Kind is MediaServerKind.Emby or MediaServerKind.Jellyfin && UseApiKeySwitch.IsOn;

        // When editing an existing config and PasswordBox is left empty, keep existing protected secret (pass null).
        plainSecret = _editing is not null && string.IsNullOrEmpty(SecretBox.Password) && !string.IsNullOrEmpty(_editing.ProtectedSecret)
            ? null
            : SecretBox.Password;
        return draft;
    }

    private async void OnPickNasFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Window.AppWindow.Id);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null && !string.IsNullOrWhiteSpace(folder.Path))
                AddressBox.Text = folder.Path;
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Warning, "选择目录失败：" + ex.Message);
        }
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_cancelOperation is not null) return;
        using var operation = new CancellationTokenSource();
        _cancelOperation = operation.Cancel;
        SetBusy(true);
        try
        {
            var draft = BuildDraft(out var plainSecret);
            var res = await _service.TestConnectionAsync(draft, plainSecret, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            _lastPassedTest = res.Ok ? res : null;
            TestLatencyText.Text = res.LatencyMs > 0 ? string.Create(CultureInfo.InvariantCulture, $"{res.LatencyMs} ms") : string.Empty;
            ShowStatus(res.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.Message);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _lastPassedTest = null;
            if (!operation.IsCancellationRequested) ShowStatus(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            _cancelOperation = null;
            SetBusy(false);
        }
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_cancelOperation is not null) { args.Cancel = true; return; }
        using var operation = new CancellationTokenSource();
        _cancelOperation = operation.Cancel;
        var deferral = args.GetDeferral();
        SetBusy(true);
        try
        {
            var draft = BuildDraft(out var plainSecret);
            var test = _lastPassedTest;
            if (test is null)
            {
                test = await _service.TestConnectionAsync(draft, plainSecret, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                TestLatencyText.Text = test.LatencyMs > 0 ? string.Create(CultureInfo.InvariantCulture, $"{test.LatencyMs} ms") : string.Empty;
            }
            if (!test.Ok)
            {
                args.Cancel = true;
                ShowStatus(InfoBarSeverity.Error, test.Message);
                return;
            }

            if (!string.IsNullOrWhiteSpace(test.ServerName)) draft.ServerName = test.ServerName;
            if (!string.IsNullOrWhiteSpace(test.ServerVersion)) draft.ServerVersion = test.ServerVersion;
            if (!string.IsNullOrWhiteSpace(test.UserId)) draft.UserId = test.UserId;
            SavedServer = await _service.SaveServerAsync(draft, plainSecret, test.AccessToken, operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            args.Cancel = true;
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            if (!operation.IsCancellationRequested) ShowStatus(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            _cancelOperation = null;
            SetBusy(false);
            deferral.Complete();
        }
    }

    private void SetBusy(bool busy)
    {
        TestButton.IsEnabled = !busy;
        IsPrimaryButtonEnabled = !busy;
        TestProgress.IsActive = busy;
        TestProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowStatus(InfoBarSeverity severity, string message)
    {
        StatusBanner.Severity = severity;
        StatusBanner.Message = message;
        StatusBanner.IsOpen = true;
        StatusBanner.Visibility = Visibility.Visible;
    }
}
