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
            _loginFlyout?.Hide();
            if (_storageSegmentsWired && DataContext is SettingsViewModel vm)
            {
                vm.StorageSegments.CollectionChanged -= OnStorageSegmentsChanged;
                _storageSegmentsWired = false;
            }
        };
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var compact = width > 0 && width < 660;
        var veryNarrow = width > 0 && width < 520;
        SettingsRootGrid.Padding = veryNarrow
            ? new Thickness(16, 12, 16, 18)
            : compact
                ? new Thickness(22, 16, 20, 22)
                : (Thickness)Application.Current.Resources["PagePaddingWide"];
        SettingsBody.ColumnSpacing = compact ? 12 : 24;
        SettingsSubtitle.Visibility = veryNarrow ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroller.Padding = compact ? new Thickness(2, 0, 10, 20) : new Thickness(4, 0, 20, 24);
        if (_compactNav != compact)
        {
            _compactNav = compact;
            SettingsNavRail.Width = compact ? 60 : 188;
            SettingsNavRail.Padding = compact ? new Thickness(5, 8, 5, 8) : new Thickness(8, 10, 8, 10);
            var labelVis = compact ? Visibility.Collapsed : Visibility.Visible;
            foreach (var (_, _, label) in _sections) label.Visibility = labelVis;
            DispatcherQueue.TryEnqueue(() => _navRail.Sync(animate: false));
        }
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
        MotionService.StaggerEntrance(offsetY: 12, stepMs: 35, SettingsHeader, SettingsBody);
        try
        {
            var version = typeof(SettingsPage).Assembly.GetName().Version;
            var displayVersion = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(SettingsPage).Assembly)?.InformationalVersion?.Split('+')[0];
            AppVersionText.Text = !string.IsNullOrWhiteSpace(displayVersion) ? "版本 " + displayVersion : version is null ? "版本未知" : $"版本 {version.Major}.{version.Minor}.{version.Build}";
            SettingsSections.SelectedItem ??= SourceSection;
            if (!_storageSegmentsWired)
            {
                _storageSegmentsWired = true;
                ViewModel.StorageSegments.CollectionChanged += OnStorageSegmentsChanged;
            }
            await ViewModel.LoadAsync();
            RenderStorageDistributionBar();
        }
        catch (Exception ex) { ViewModel.StatusMessage = "设置读取失败：" + ex.Message; }
    }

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
        var direction = nextIndex >= _activeSectionIndex ? 1 : -1;
        _activeSectionIndex = nextIndex;
        SettingsScroller.ChangeView(null, 0, null, true);
        MotionService.EnterSection(activePane, offsetY: direction * 14);
    }

    private async void OnSelectImportedRepoClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Models.ImportedRepository repository }) return;
        await ViewModel.SelectImportedRepositoryCommand.ExecuteAsync(repository);
    }

    private async void OnBackupSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Models.ImportedRepository repository } || XamlRoot is null) return;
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
        if (sender is not Button { Tag: Models.ImportedRepository repository } || XamlRoot is null) return;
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

    private async void OnDownloadRepoPackClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RepoPackItemViewModel item }) return;
        await ViewModel.InstallRepoPackAsync(item);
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
                await ConfirmAsync("导入资源包", $"启用「{System.IO.Path.GetFileName(file.Path)}」中的规则。仅导入来源可信的文件。", "导入"))
                await ViewModel.ImportRepoPackAsync(file.Path);
        }
        catch (Exception ex) { ViewModel.RepoPackStatus = "无法选择资源包。 " + ex.Message; }
    }

    private async void OnRemoveRepoPackClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RepoPackItemViewModel item }) return;
        if (await ConfirmAsync("卸载资源包", $"将删除本地安装的「{item.Name}」，不会影响已导入的片源仓库。", "卸载"))
            await ViewModel.RemoveRepoPackAsync(item);
    }

    private async void OnRemoveSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Models.ImportedRepository repository }) return;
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
