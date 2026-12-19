using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using TV.ViewModels;
using TV.Controls;
using TV.Services.Maintenance;
using TV.Services.Playback;

namespace TV.Views;

public sealed partial class SettingsPage : Page
{
    private readonly (ListViewItem Section, FrameworkElement Pane, TextBlock Label)[] _sections;
    private readonly NavigationRailController _navRail;
    private Flyout? _loginFlyout;
    private int _activeSectionIndex;
    private bool _compactNav;
    private bool _storageSegmentsWired;

    public SettingsPage()
    {
        InitializeComponent();
        DanmakuOrderCombo.ItemsSource = DanmakuSourceOrder.Presets.Select(preset => preset.Label).ToArray();
        _sections =
        [
            (SourceSection, SourcePane, SourceSectionLabel),
            (PlaybackSection, PlaybackPane, PlaybackSectionLabel),
            (AiSection, AiPane, AiSectionLabel),
            (CloudSection, CloudPane, CloudSectionLabel),
            (NetworkSection, NetworkPane, NetworkSectionLabel),
            (AppearanceSection, AppearancePane, AppearanceSectionLabel),
            (StorageSection, StoragePane, StorageSectionLabel),
            (AboutSection, AboutPane, AboutSectionLabel)
        ];
        _navRail = NavigationMotion.AttachVerticalList(SettingsSections, SettingsNavHost, SettingsNavIndicator);
        SettingsSections.SelectionChanged += OnSectionSelectionChanged;
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnSettingsPointerPressed), true);
        Unloaded += (_, _) =>
        {
            FlushTypeScale();
            App.Services.SiteLink.Changed -= RefreshSiteLink;
            StopBiliWatch();
            _loginFlyout?.Hide();
            if (_storageSegmentsWired && DataContext is SettingsViewModel vm)
            {
                vm.PropertyChanged -= OnAppearanceChanged;
                vm.StorageSegments.CollectionChanged -= OnStorageSegmentsChanged;
                _storageSegmentsWired = false;
            }
        };
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ArrangeSettings(e.NewSize.Width, e.NewSize.Height);
    }

    private void ArrangeSettings(double width, double height)
    {
        if (width <= 0 || height <= 0 || _sections is null) return;
        // Keep the title, search box and first row on shared guides. Distribute spare height
        // across the rail instead of leaving a large blank block underneath the last section.
        var scale = Math.Max(1, AppTypography.Scale);
        var compact = width < 720 * scale;
        var edge = DesktopSpacing.Edge(width);
        var top = Math.Round(Math.Clamp((height - 475) * .14, 8, 46));
        var gap = height < 525 ? 12 : 22;
        var header = Math.Max(44, Math.Ceiling(40 * scale));
        var end = compact ? 10 : 16;
        SettingsRootGrid.Padding = new Thickness(edge, top, edge, 12);
        SettingsRootGrid.RowSpacing = gap;
        SettingsHeader.MinHeight = header;
        SettingFinder.Width = Math.Clamp(width * .29, 150, 392);
        SettingsBody.ColumnSpacing = compact ? 12 : 24;
        SettingFinder.Margin = new Thickness(0, 0, end, 0);
        SettingsScroller.Padding = new Thickness(0, 0, end, 0);
        SettingsNavRail.Width = compact ? 64 : Math.Round(188 + 108 * (scale - 1));
        var itemHeight = Math.Floor(Math.Clamp((height - top - gap - header - 46) / _sections.Length - 4, 42, 58));
        if (_compactNav != compact)
        {
            _compactNav = compact;
            SettingsNavRail.Padding = compact ? new Thickness(5, 8, 5, 8) : new Thickness(8, 10, 8, 10);
        }
        foreach (var (section, _, label) in _sections)
        {
            section.MinHeight = itemHeight;
            section.Padding = new Thickness(compact ? 0 : 14, 0, compact ? 0 : 14, 0);
            section.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        }
        DispatcherQueue.TryEnqueue(() => _navRail.Sync(animate: false));
    }

    private SettingsViewModel ViewModel => (SettingsViewModel)DataContext;

    private void OnSettingsPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (XamlRoot is not { } root || e.OriginalSource is not DependencyObject source ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            FocusManager.GetFocusedElement(root) is not (TextBox or PasswordBox or NumberBox)) return;

        // 保留编辑、下拉、滚动条和按钮自己的指针行为。卡片背景也应提交编辑并释放焦点。
        var control = VisualTreeHelpers.FindAncestor<Control>(source);
        if ((control is null or Page || ReferenceEquals(control, SettingsScroller)) &&
            SettingsSections.SelectedItem is ListViewItem section)
            section.Focus(FocusState.Pointer);
    }

    private async void OnLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            ArrangeSettings(ActualWidth, ActualHeight);
            App.Services.SiteLink.Changed -= RefreshSiteLink;
            App.Services.SiteLink.Changed += RefreshSiteLink;
            SyncSiteLink();
            var version = typeof(SettingsPage).Assembly.GetName().Version;
            var displayVersion = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(SettingsPage).Assembly)?.InformationalVersion?.Split('+')[0];
            AppVersionText.Text = !string.IsNullOrWhiteSpace(displayVersion) ? "版本 " + displayVersion : version is null ? "版本未知" : $"版本 {version.Major}.{version.Minor}.{version.Build}";
            SettingsSections.SelectedItem ??= SourceSection;
            if (ReferenceEquals(SettingsSections.SelectedItem, CloudSection)) StartBiliWatch();
            if (!_storageSegmentsWired)
            {
                _storageSegmentsWired = true;
                ViewModel.PropertyChanged += OnAppearanceChanged;
                ViewModel.StorageSegments.CollectionChanged += OnStorageSegmentsChanged;
            }
            await ViewModel.LoadAsync();
            if (!IsLoaded) return;
            PrepareAppearance();
            RenderStorageDistributionBar();
        }
        catch (Exception ex) { ViewModel.StatusMessage = "设置读取失败：" + ex.Message; }
    }

    private (int Index, TextBlock Label, string Terms)[]? _settingIndex;
    private int _seekRevision;

    private (int Index, TextBlock Label, string Terms)[] Matches(string query)
    {
        _settingIndex ??=
        [
            (0, FindSources, "仓库 站点 导入"),
            (0, FindPacks, "七仓 适配 资源包 下载"),
            (0, FindReload, "订阅 刷新"),
            (0, FindRuntime, "脚本"),
            (0, FindSiteLink, "Android 安卓 手机 站点解析 深度联动 扫码 绑定 局域网 USB 数据线"),
            (1, FindDecode, "硬解 软解 GPU"),
            (1, FindAudio, "声音 耳机"),
            (1, FindSleep, "电源 防休眠"),
            (1, FindAdaptive, "清晰度 码率"),
            (1, FindClean, "HLS 过滤"),
            (1, FindSeparatePlayback, "单独播放页 小窗 独立窗口"),
            (1, FindAutoPlay, "下一集"),
            (1, FindResume, "记录 进度"),
            (1, FindLine, "换源 线路"),
            (1, FindColour, "杜比 HDR"),
            (1, FindSharp, "画质 细节"),
            (1, FindCache, "预加载 加速"),
            (1, FindVodCache, "播放"),
            (1, FindLiveCache, "直播"),
            (1, FindVolume, "音频"),
            (1, FindQuality, "分辨率"),
            (2, FindBailian, "阿里"),
            (2, FindSubtitle, "模型"),
            (2, FindLanguage, "双语"),
            (2, FindTranslation, "自动"),
            (2, FindDanmaku, "弹幕"),
            (2, FindAggregate, "来源"),
            (2, FindDandan, "弹幕"),
            (3, FindAccount, "云盘 网盘 登录"),
            (3, FindBilibili, "B站 B 站 bilibili 哔哩哔哩 登录 收藏 排序 追番 追剧 想看 在看 看过"),
            (3, FindDrive, "网盘 预读"),
            (4, FindDns, "网络"),
            (4, FindConcurrent, "并发"),
            (5, FindTheme, "深色 浅色 跟随系统 晴夏 夏夜"),
            (5, FindFonts, "字体 字号 字体大小 比例 缩放 弹幕 标题 封面 正文 播放器 实时字幕 MiSans 系统默认"),
            (5, FindMotion, "动画 动效"),
            (5, FindTray, "托盘"),
            (5, FindExit, "退出"),
            (5, FindDouban, "评分"),
            (5, FindRecommend, "推荐"),
            (6, FindSpace, "磁盘 占用"),
            (6, FindDownload, "文件夹"),
            (6, FindErase, "清理"),
            (6, FindHistory, "历史"),
            (6, FindFavorites, "收藏夹"),
            (6, FindSearch, "搜索"),
            (6, FindSkip, "片头 片尾"),
            (6, FindServers, "Emby Jellyfin NAS"),
            (6, FindBackups, "备份 恢复 导出 导入"),
            (7, FindVersion, "版本号"),
            (7, FindLegal, "用户协议 免责声明 许可 开源 字体授权 MiSans 隐私 数据"),
            (7, FindUpdate, "在线 升级"),
            (7, FindDiagnostic, "日志"),
        ];
        var key = query.Trim();
        if (key.Length == 0) return [];
        return _settingIndex.Where(x => string.Concat(x.Label.Text, " ", x.Terms, " ", _sections[x.Index].Label.Text)
            .Contains(key, StringComparison.OrdinalIgnoreCase)).Take(12).ToArray();
    }

    private string SuggestionName(int index, TextBlock label) => _sections[index].Label.Text + "  ·  " + label.Text;

    private void OnFindSetting(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        SettingsSubtitle.Visibility = Visibility.Collapsed;
        sender.ItemsSource = Matches(sender.Text).Select(x => SuggestionName(x.Index, x.Label)).ToArray();
    }

    private void OnGoSetting(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var match = args.ChosenSuggestion is string picked && _settingIndex != null
            ? _settingIndex.FirstOrDefault(x => SuggestionName(x.Index, x.Label) == picked)
            : Matches(args.QueryText).FirstOrDefault();
        if (match.Label == null)
        {
            SettingsSubtitle.Text = "未找到设置";
            SettingsSubtitle.Visibility = Visibility.Visible;
            return;
        }
        SettingsSections.SelectedItem = _sections[match.Index].Section;
        var revision = ++_seekRevision;
        SettingsSubtitle.Visibility = Visibility.Collapsed;
        sender.Text = "";
        sender.ItemsSource = null;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsLoaded || revision != _seekRevision || match.Index != _activeSectionIndex) return;
            SettingsScroller.UpdateLayout();
            var offset = match.Label.TransformToVisual((UIElement)SettingsScroller.Content).TransformPoint(default).Y;
            SettingsScroller.ChangeView(null, Math.Max(0, offset - 34), null, true);
            MotionService.PulseElement(match.Label, 0.97f);
        });
    }

    public void SelectSourceSection() => SettingsSections.SelectedItem = SourceSection;
    public void SelectAiSection() => SettingsSections.SelectedItem = AiSection;

    private void OnSectionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsSections.SelectedItem is not ListViewItem selected) return;
        FrameworkElement? activePane = null;
        var nextIndex = _activeSectionIndex;
        for (var i = 0; i < _sections.Length; i++)
        {
            var (section, pane, _) = _sections[i];
            var active = ReferenceEquals(section, selected);
            pane.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (active)
            {
                activePane = pane;
                nextIndex = i;
            }
        }
        if (activePane is null) return;
        if (ReferenceEquals(activePane, AppearancePane)) PrepareAppearance();
        else FlushTypeScale();
        StopBiliWatch();
        if (IsLoaded && ReferenceEquals(activePane, CloudPane)) StartBiliWatch();
        _seekRevision++;
        SettingsSubtitle.Visibility = Visibility.Collapsed;
        _activeSectionIndex = nextIndex;
        SettingsScroller.ChangeView(null, 0, null, true);
    }

    private CancellationTokenSource? _biliState;
    private Services.Vod.Native.BilibiliAccountService? _watchedAccount;

    private void StartBiliWatch()
    {
        if (_watchedAccount is not null) return;
        _watchedAccount = App.Services.BilibiliAccount;
        _watchedAccount.SessionChanged += OnBiliSessionChanged;
        _ = UpdateBiliStateAsync();
    }

    private void StopBiliWatch()
    {
        if (_watchedAccount is null) return;
        _watchedAccount.SessionChanged -= OnBiliSessionChanged;
        _watchedAccount = null;
        var pending = _biliState;
        _biliState = null;
        pending?.Cancel();
        BiliStatus.Text = "";
        BiliAccountButton.Content = "管理账号";
    }

    private void OnBiliSessionChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded || !ReferenceEquals(sender, _watchedAccount)) return;
        BiliStatus.Text = "";
        _ = UpdateBiliStateAsync();
    });

    private async Task UpdateBiliStateAsync()
    {
        if (_watchedAccount is not { } account || !IsLoaded) return;
        var revision = account.AccountRevision;
        _biliState?.Cancel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _biliState = cts;
        try
        {
            var library = App.Window.ViewModel.Bilibili;
            await library.EnsureOptionsAsync();
            if (cts.IsCancellationRequested || !IsLoaded) return;
            BiliPreferences.DataContext = library;
            var name = await account.GetAccountNameAsync(cts.Token);
            var expired = name == null && await account.HasStoredSessionAsync(cts.Token);
            if (cts.IsCancellationRequested || !IsLoaded || !ReferenceEquals(_biliState, cts) ||
                revision != account.AccountRevision) return;
            BiliStatus.Text = name ?? (expired ? "登录已过期" : "未登录");
            BiliAccountButton.Content = name is null && !expired ? "扫码登录" : "管理账号";
        }
        catch (Exception)
        {
            if (!IsLoaded || !ReferenceEquals(cts, _biliState)) return;
            BiliStatus.Text = "状态待确认";
            BiliAccountButton.Content = "管理账号";
        }
        finally { if (ReferenceEquals(cts, _biliState)) _biliState = null; }
    }

    private async void OnBiliAccountClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || !IsLoaded) return;
        BiliAccountButton.IsEnabled = false;
        try
        {
            var account = App.Services.BilibiliAccount;
            var revision = account.AccountRevision;
            using var dialog = new BilibiliLoginDialog(account, XamlRoot);
            await DialogKit.ShowAsync(dialog);
            if (revision == account.AccountRevision && IsLoaded && CloudPane.Visibility == Visibility.Visible)
                await UpdateBiliStateAsync();
        }
        catch (Exception) { BiliStatus.Text = "暂时无法打开 B 站登录"; }
        finally { BiliAccountButton.IsEnabled = true; }
    }

    private void OnBiliLibraryClick(object sender, RoutedEventArgs e) => App.Window.OpenBilibiliLibrary();
    private void OnManageSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Models.ImportedRepository repository } anchor) return;
        var menu = new MenuFlyout();
        void Add(string label, RoutedEventHandler handler)
        {
            var item = new MenuFlyoutItem { Text = label, Tag = repository };
            item.Click += handler;
            menu.Items.Add(item);
        }
        Add("重命名", OnRenameSourceClick);
        Add("备用地址", OnBackupSourceClick);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("删除仓库", OnRemoveSourceClick);
        menu.ShowAt(anchor);
    }

    private void OnActionRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid row || row.Children.Count != 2) return;
        var stacked = e.NewSize.Width < 614 * AppTypography.Scale;
        if (row.RowDefinitions.Count == 0)
        {
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        row.RowSpacing = stacked ? 12 : 0;
        Grid.SetColumnSpan((FrameworkElement)row.Children[0], stacked ? 2 : 1);
        var actions = (FrameworkElement)row.Children[1];
        Grid.SetRow(actions, stacked ? 1 : 0);
        Grid.SetColumn(actions, stacked ? 0 : 1);
        Grid.SetColumnSpan(actions, stacked ? 2 : 1);
    }

    private async void OnSelectImportedRepoClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Models.ImportedRepository repository }) return;
        await ViewModel.SelectImportedRepositoryCommand.ExecuteAsync(repository);
    }

    private async void OnBackupSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Models.ImportedRepository repository } || XamlRoot is null) return;
        var input = new TextBox
        {
            Header = "备用地址",
            Text = repository.BackupUrl ?? string.Empty,
            PlaceholderText = "https://（留空清除备用地址）",
            InputScope = new Microsoft.UI.Xaml.Input.InputScope
            {
                Names = { new Microsoft.UI.Xaml.Input.InputScopeName { NameValue = Microsoft.UI.Xaml.Input.InputScopeNameValue.Url } }
            }
        };
        input.SelectAll();
        var dialog = DialogKit.CreatePrompt(
            XamlRoot,
            $"设置「{repository.Name}」备用地址",
            input,
            "同一仓库的镜像或加速地址。主地址刷新失败时自动改用备用地址拉取并提示。",
            "保存",
            eyebrow: "SOURCE · 备用线路",
            theme: ActualTheme);
        if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary)
            await ViewModel.SetBackupUrlAsync(repository, string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim());
    }

    private async void OnRenameSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Models.ImportedRepository repository } || XamlRoot is null) return;
        var input = new TextBox
        {
            Header = "仓库名称",
            Text = repository.Name,
            PlaceholderText = "输入自定义仓库名称",
            MaxLength = 60
        };
        input.SelectAll();
        var dialog = DialogKit.CreatePrompt(
            XamlRoot,
            "重命名仓库",
            input,
            null,
            "保存",
            eyebrow: "SOURCE · 仓库名称",
            theme: ActualTheme);
        if (await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
            await ViewModel.RenameSourceAsync(repository, input.Text);
    }

    private async void OnCheckRepoPackClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RepoPackItemViewModel item })
            await ViewModel.CheckRepoPackAsync(item);
    }

    private async void OnDownloadRepoPackClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RepoPackItemViewModel item }) return;
        await ShowRepositoryReminderAsync(await ViewModel.InstallRepoPackAsync(item));
    }

    private async Task ShowRepositoryReminderAsync(string? message)
    {
        if (message is null || !IsLoaded || XamlRoot is null || !ReferenceEquals(SettingsSections.SelectedItem, SourceSection)) return;
        var dialog = DialogKit.CreateConfirm(XamlRoot, "尚未导入对应仓库", message, "去导入仓库", "稍后",
            eyebrow: "SOURCE · 仓库适配包", theme: ActualTheme, defaultPrimary: true);
        if (await DialogKit.ShowAsync(dialog) != ContentDialogResult.Primary || !IsLoaded ||
            !ReferenceEquals(SettingsSections.SelectedItem, SourceSection)) return;
        // Keep both the link and local file options visible. Do not populate a
        // repository URL from an untrusted archive or replace a pending user edit.
        SettingsScroller.UpdateLayout();
        var offset = FindSources.TransformToVisual((UIElement)SettingsScroller.Content).TransformPoint(default).Y;
        SettingsScroller.ChangeView(null, Math.Max(0, offset - 34), null, true);
        ImportRepositoryLink.Focus(FocusState.Keyboard);
        MotionService.PulseElement(FindSources, 0.97f);
    }

    private async void OnImportLocalRepositoryClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
        foreach (var extension in new[] { ".zip", ".json", ".txt", ".conf" }) picker.FileTypeFilter.Add(extension);
        try
        {
            if (await picker.PickSingleFileAsync() is { } file) await ViewModel.ImportLocalRepositoryAsync(file.Path);
        }
        catch (Exception ex) { ViewModel.StatusMessage = "无法导入本地仓库。 " + ex.Message; }
    }

    private async void OnImportRepoPackClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
        picker.FileTypeFilter.Add(".zip");
        try
        {
            if (await picker.PickSingleFileAsync() is { } file &&
                await ConfirmAsync("导入适配包", $"使用「{System.IO.Path.GetFileName(file.Path)}」中的规则。适配包不含视频资源，请只导入可信文件。", "导入"))
                await ShowRepositoryReminderAsync(await ViewModel.ImportRepoPackAsync(file.Path));
        }
        catch (Exception ex) { ViewModel.RepoPackStatus = "无法选择适配包。 " + ex.Message; }
    }

    private async void OnRemoveRepoPackClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RepoPackItemViewModel item }) return;
        if (await ConfirmAsync("卸载适配包", $"将删除本地安装的「{item.Name}」，不会影响已导入的片源仓库。", "卸载"))
            await ViewModel.RemoveRepoPackAsync(item);
    }

    private async void OnRemoveSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Models.ImportedRepository repository }) return;
        if (await ConfirmAsync("删除仓库", "只会删除这个导入入口，不影响内置站点和播放记录。", "删除"))
            await ViewModel.RemoveSourceCommand.ExecuteAsync(repository);
    }

    private async void OnLogoutCloudClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Models.CloudProviderKind provider }) return;
        if (await ConfirmAsync("退出网盘", "将删除本机保存的登录凭据，不会删除网盘文件。", "退出登录"))
            await ViewModel.LogoutCloudCommand.ExecuteAsync(provider);
    }

    private void OnCloudQrClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Models.CloudProviderKind provider } anchor || _loginFlyout is not null) return;
        var model = ViewModel;
        var presenter = new CloudLoginPanel { DataContext = model.CloudLogin };
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight, Content = presenter };
        presenter.CloseRequested += (_, _) => flyout.Hide();
        _loginFlyout = flyout;
        model.CloudLogin.Succeeded += OnCloudLoginSucceeded;
        flyout.Closed += (_, _) =>
        {
            model.CloudLogin.Succeeded -= OnCloudLoginSucceeded;
            _loginFlyout = null;
            model.CancelCloudLoginCommand.Execute(null);
        };
        model.StartCloudLoginCommand.Execute(provider.ToString());
        flyout.ShowAt(anchor);
    }

    private async void OnCloudLoginSucceeded(object? sender, Models.CloudProviderKind provider)
    {
        await ViewModel.RefreshCloudAccountsCommand.ExecuteAsync(null);
        _loginFlyout?.Hide();
    }

    private async Task<bool> ConfirmAsync(string title, string message, string action)
    {
        if (XamlRoot is null) return false;
        var dialog = DialogKit.CreateConfirm(XamlRoot, title, message, action, eyebrow: "CONFIRM · 确认操作", theme: ActualTheme);
        return await DialogKit.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async void OnCleanSelectedClick(object sender, RoutedEventArgs e)
    {
        var risky = ViewModel.CleanupCategories.Where(category => category.Selected &&
            category.Id is "downloads" or "user-temp" or "recycle").Select(category => category.Name).ToArray();
        if (risky.Length > 0 && !await ConfirmAsync("确认高风险清理",
            $"以下项目会删除实际内容，且可能无法恢复：\n{string.Join("、", risky)}\n\n请确认已备份需要的文件。", "确认清理")) return;
        await ViewModel.CleanSelectedCommand.ExecuteAsync(null);
    }

    private async void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空播放记录", "此操作会删除继续观看进度与已看集数，且无法撤销。", "清空"))
            await ViewModel.ClearHistoryCommand.ExecuteAsync(null);
    }

    private async void OnClearFavoritesClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空收藏", "此操作会删除所有跨站点收藏，且无法撤销。", "清空"))
            await ViewModel.ClearFavoritesCommand.ExecuteAsync(null);
    }

    private async void OnClearSearchHistoryClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空搜索历史", "此操作会删除全部最近搜索词记录，且无法撤销。", "清空"))
            await ViewModel.ClearSearchHistoryCommand.ExecuteAsync(null);
    }

    private async void OnClearSkipTimingsClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空分集跳过记录", "此操作会移除全部已记录的片头/片尾跳过时间点。", "清空"))
            await ViewModel.ClearSkipTimingsCommand.ExecuteAsync(null);
    }

    private async void OnClearLocalIndexClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空本地媒体库索引", "仅移除已添加的监视文件夹与扫描索引，不会删除磁盘上的任何视频文件。", "清空索引"))
            await ViewModel.ClearLocalLibraryIndexCommand.ExecuteAsync(null);
    }

    private async void OnClearMediaServersClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空自建影视库配置", "将删除所有已添加的 Emby、Jellyfin、WebDAV 与 NAS 连接配置及对应加密凭据，且无法撤销。", "清空配置"))
            await ViewModel.ClearMediaServersCommand.ExecuteAsync(null);
    }

    private async void OnClearDownloadRecordsClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("清空下载记录", "仅移除媒体库中的下载记录条目，磁盘上已下载的视频文件会完整保留。", "清空记录"))
            await ViewModel.ClearDownloadRecordsCommand.ExecuteAsync(null);
    }

    private async void OnExportDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(App.Window.AppWindow.Id)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(DiagnosticBundleService.SuggestedFileName())
            };
            picker.FileTypeChoices.Add("流光影院诊断包", [".zip"]);
            if (await picker.PickSaveFileAsync() is { } file)
                await ViewModel.ExportDiagnosticBundleAsync(file.Path);
        }
        catch (Exception ex) { ViewModel.StatusMessage = "选择诊断包导出路径失败：" + ex.Message; }
    }

    private async void OnExportBackupClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(App.Window.AppWindow.Id)
            {
                SuggestedFileName = $"liuguang-backup-{DateTime.Now:yyyyMMdd}"
            };
            picker.FileTypeChoices.Add("流光影院数据备份", [".json"]);
            if (await picker.PickSaveFileAsync() is { } file)
                await ViewModel.ExportUserDataBackupAsync(file.Path);
        }
        catch (Exception ex) { ViewModel.StatusMessage = "选择导出路径失败：" + ex.Message; }
    }

    private async void OnImportBackupClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id);
            picker.FileTypeFilter.Add(".json");
            if (await picker.PickSingleFileAsync() is { } file &&
                await ConfirmAsync("从备份恢复数据", $"将从「{System.IO.Path.GetFileName(file.Path)}」合并恢复偏好设置、片源、观看历史与收藏。\n\n本机已保存的网盘、AI 与自建影视库凭据不会被覆盖。", "开始恢复"))
            {
                await ViewModel.ImportUserDataBackupAsync(file.Path);
            }
        }
        catch (Exception ex) { ViewModel.StatusMessage = "选择备份文件失败：" + ex.Message; }
    }

    private async void OnResetCustomSettingsClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("恢复默认设置", "将重置播放、画质、界面、网络等自定义偏好与分集跳过时间。\n\n片源仓库、自建影视库、观看历史、收藏、下载记录、本地目录、搜索历史与登录凭据都会保留。此操作无法撤销。", "恢复默认"))
            await ViewModel.ResetCustomSettingsCommand.ExecuteAsync(null);
    }

    private void OnStorageSegmentsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        RenderStorageDistributionBar();

    private void RenderStorageDistributionBar()
    {
        if (StorageDistributionBar is null || DataContext is not SettingsViewModel) return;
        StorageDistributionBar.Children.Clear();
        StorageDistributionBar.ColumnDefinitions.Clear();
        var segments = ViewModel.StorageSegments;
        if (segments.Count == 0) return;

        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            StorageDistributionBar.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(Math.Max(seg.Percent, 2.0), GridUnitType.Star)
            });
            var bar = new Border
            {
                Background = seg.Fill,
                CornerRadius = i == 0 && segments.Count == 1 ? new CornerRadius(4)
                    : i == 0 ? new CornerRadius(4, 0, 0, 4)
                    : i == segments.Count - 1 ? new CornerRadius(0, 4, 4, 0)
                    : new CornerRadius(0),
                Margin = i < segments.Count - 1 ? new Thickness(0, 0, 1.5, 0) : new Thickness(0)
            };
            ToolTipService.SetToolTip(bar, seg.LegendText);
            Grid.SetColumn(bar, i);
            StorageDistributionBar.Children.Add(bar);
        }
    }

    private void OnToggleCategoryDetailsClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CleanupCategory category })
            category.IsExpanded = !category.IsExpanded;
    }

    private async void OnInspectStorageDetailClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key } || XamlRoot is not { } root) return;
        try
        {
            var (title, summary, items) = await ViewModel.InspectStorageDetailsAsync(key);
            if (!IsLoaded) return;

            var dialogWidth = DialogKit.ComputeResponsiveWidth(root, preferred: 600, min: 340, max: 640);
            var listHeight = DialogKit.ComputeResponsiveHeight(root.Size.Height, preferred: 360, min: 180, max: 420);

            var contentGrid = new Grid
            {
                MinWidth = Math.Min(320, dialogWidth - 48),
                MaxWidth = dialogWidth - 40,
                RowSpacing = 10
            };
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var headerStack = new StackPanel { Spacing = 8 };
            headerStack.Children.Add(new TextBlock
            {
                Text = summary,
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["MetaText"]
            });

            var filterBox = new TextBox
            {
                PlaceholderText = "按名称、路径或类型筛选明细…"
            };
            if (items.Count > 4) headerStack.Children.Add(filterBox);
            Grid.SetRow(headerStack, 0);
            contentGrid.Children.Add(headerStack);

            if (items.Count == 0)
            {
                var emptyText = new TextBlock
                {
                    Text = "当前类别暂无任何项目或缓存占用。",
                    Style = (Style)Application.Current.Resources["SecondaryText"],
                    Margin = new Thickness(0, 12, 0, 12)
                };
                Grid.SetRow(emptyText, 1);
                contentGrid.Children.Add(emptyText);
            }
            else
            {
                var listView = new ListView
                {
                    MaxHeight = listHeight,
                    SelectionMode = ListViewSelectionMode.None,
                    ItemsSource = items,
                    ItemTemplate = BuildDetailItemTemplate()
                };
                ScrollViewer.SetVerticalScrollBarVisibility(listView, ScrollBarVisibility.Auto);
                filterBox.TextChanged += (_, _) =>
                {
                    var q = filterBox.Text.Trim();
                    listView.ItemsSource = string.IsNullOrEmpty(q)
                        ? items
                        : items.Where(i =>
                            i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            i.Detail.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            i.KindLabel.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
                };
                Grid.SetRow(listView, 1);
                contentGrid.Children.Add(listView);
            }

            var dialog = new ContentDialog
            {
                Title = DialogKit.BuildHeader(title, "STORAGE · 存储明细"),
                Content = contentGrid,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close
            };
            DialogKit.Configure(dialog, root, ActualTheme, maxWidth: 660);
            await DialogKit.ShowAsync(dialog);
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = "读取明细失败：" + ex.Message;
        }
    }

    private static DataTemplate BuildDetailItemTemplate()
    {
        const string xaml = """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <Border Padding="0,8" BorderBrush="{ThemeResource DividerBrush}" BorderThickness="0,0,0,1">
                    <Grid ColumnSpacing="12">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="*" />
                            <ColumnDefinition Width="Auto" />
                        </Grid.ColumnDefinitions>
                        <StackPanel Spacing="2" VerticalAlignment="Center">
                            <TextBlock Text="{Binding Name}" Style="{StaticResource BodyText}" TextTrimming="CharacterEllipsis" ToolTipService.ToolTip="{Binding Name}" />
                            <TextBlock Text="{Binding Detail}" Style="{StaticResource MetaText}" TextTrimming="CharacterEllipsis" ToolTipService.ToolTip="{Binding Detail}" />
                        </StackPanel>
                        <TextBlock Grid.Column="1" Text="{Binding MetaLine}" Style="{StaticResource MonoMetaText}" VerticalAlignment="Center" />
                    </Grid>
                </Border>
            </DataTemplate>
            """;
        return (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(xaml);
    }
}
