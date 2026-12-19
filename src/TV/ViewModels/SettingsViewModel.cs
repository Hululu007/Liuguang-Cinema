using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TV.Models;
using TV.Services;
using TV.Services.AI;
using TV.Services.Cloud;
using TV.Services.Http;
using TV.Services.Packs;
using TV.Services.Persistence;
using TV.Services.Maintenance;
using TV.Services.Playback;
using TV.Services.Spider;
using TV.Services.Updates;
using TV.Services.Vod.Native;
using TV.Views;

namespace TV.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private bool _loaded;
    private bool _hasLoaded;
    private bool _syncingRepository;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _saveTimer;
    private readonly Dictionary<string, string> _pendingWrites = [];
    private readonly SemaphoreSlim _settingsWriteGate = new(1, 1);
    private const long StorageUsageCacheTtlMs = 10_000;
    private StorageUsageSnapshot? _storageUsageCache;
    private long _storageUsageCacheAtMs;

    public SettingsViewModel(AppServices services)
    {
        _services = services;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _saveTimer = _dispatcher.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(250);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += async (_, _) => await FlushPendingWritesAsync();
        _services.Config.Changed += OnSourceConfigChanged;
        _services.Cloud.AccountChanged += OnCloudAccountChanged;
    }

    public void Dispose()
    {
        _services.Config.Changed -= OnSourceConfigChanged;
        _services.Cloud.AccountChanged -= OnCloudAccountChanged;
        try { _saveTimer.Stop(); } catch { }
        _settingsWriteGate.Dispose();
    }

    private void OnCloudAccountChanged(object? sender, CloudProviderKind provider)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            if (!_hasLoaded) return;
            try { await RefreshCloudAccountsAsync(); }
            catch (Exception ex) { Diagnostics.Log($"刷新网盘账号状态失败: {ex.GetType().Name}"); }
        });
    }

    private void OnSourceConfigChanged(object? sender, EventArgs e)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (!_hasLoaded) return;
                await LoadImportsAsync();
                ActiveSource = _services.Config.ActiveUrl;
                SyncSourceNotice();
                await UpdateSourceSummaryAsync();
            }
            catch (Exception ex)
            {
                Diagnostics.Log($"刷新源配置失败: {ex.GetType().Name} {ex.Message}");
            }
        });
    }

    private void SyncSourceNotice() => SourceNotice = _services.Config.LastRefreshNotice ?? string.Empty;

    [ObservableProperty] private string _activeSource = "尚未加载";
    [ObservableProperty] private string _newSourceUrl = string.Empty;
    [ObservableProperty] private string _newSourceName = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _doubanEnabled = true;
    [ObservableProperty] private int _recommendationSourceIndex;
    [ObservableProperty] private bool _isBusy;
    public ObservableCollection<SourceRepository> Repositories { get; } = [];
    public ObservableCollection<ImportedRepository> ImportedRepositories { get; } = [];
    public sealed record RepositoryRow(ImportedRepository Source, bool Current)
    {
        public bool CanSwitch => !Current;
    }
    public ObservableCollection<RepositoryRow> VisibleImportedRepositories { get; } = [];
    public ObservableCollection<RepoPackItemViewModel> RepoPacks { get; } = [];
    public ObservableCollection<RepoPackItemViewModel> VisibleRepoPacks { get; } = [];
    private const int CollapsedListCount = 3;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SourcesToggleLabel))]
    private bool _showAllSources;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RepoPacksToggleLabel))]
    private bool _showAllRepoPacks;
    [ObservableProperty] private bool _hasRepoPackUpdates;
    [ObservableProperty] private string _updateAllRepoPacksLabel = "更新全部";
    public bool HasMoreSources => ImportedRepositories.Count > CollapsedListCount;
    public bool HasMoreRepoPacks => MatchingRepoPacks().Count() > CollapsedListCount;
    public string SourcesToggleLabel => ShowAllSources ? "收起" : $"查看更多（{ImportedRepositories.Count - CollapsedListCount}）";
    public string RepoPacksToggleLabel => ShowAllRepoPacks ? "收起" : $"查看更多（{Math.Max(0, MatchingRepoPacks().Count() - CollapsedListCount)}）";

    [RelayCommand]
    private void ToggleSourcesExpanded()
    {
        ShowAllSources = !ShowAllSources;
        ApplySourcePaging();
    }

    [RelayCommand]
    private void ToggleRepoPacksExpanded()
    {
        ShowAllRepoPacks = !ShowAllRepoPacks;
        ApplyRepoPackPaging();
    }

    private void ApplySourcePaging()
    {
        VisibleImportedRepositories.Clear();
        foreach (var repository in ShowAllSources ? ImportedRepositories : ImportedRepositories.Take(CollapsedListCount))
            VisibleImportedRepositories.Add(new(repository, IsCurrentImport(repository)));
        OnPropertyChanged(nameof(HasMoreSources));
        OnPropertyChanged(nameof(SourcesToggleLabel));
    }

    private void ApplyRepoPackPaging()
    {
        VisibleRepoPacks.Clear();
        foreach (var item in MatchingRepoPacks().Take(ShowAllRepoPacks || RepoPackSearch.Trim().Length > 0 ? 60 : CollapsedListCount))
            VisibleRepoPacks.Add(item);
        OnPropertyChanged(nameof(HasMoreRepoPacks));
        OnPropertyChanged(nameof(RepoPacksToggleLabel));
    }
    private IEnumerable<RepoPackItemViewModel> MatchingRepoPacks()
    {
        var query = RepoPackSearch.Trim();
        return query.Length > 0 ? RepoPacks.Where(item => (item.Id + " " + item.Name + " " + item.Description).Contains(query, StringComparison.OrdinalIgnoreCase))
            : RepoPacks.Where(item => item.IsInstalled || item.Entry?.AutoInstall != false);
    }
    [ObservableProperty] private string _repoPackSearch = string.Empty;
    partial void OnRepoPackSearchChanged(string value) => ApplyRepoPackPaging();
    [ObservableProperty] private string _repoPackStatus = "导入仓库时自动匹配适配包";
    [ObservableProperty] private bool _isLoadingRepoPacks;
    [ObservableProperty] private bool _isDownloadingRepoPack;
    [ObservableProperty] private double _repoPackDownloadProgress;
    [ObservableProperty] private SourceRepository? _selectedRepository;
    public ObservableCollection<CloudAccountInfo> CloudAccounts { get; } = [];
    public ObservableCollection<CleanupCategory> CleanupCategories { get; } = [];
    public ObservableCollection<StorageBarSegment> StorageSegments { get; } = [];
    [ObservableProperty] private bool _hasStorageSegments;
    [ObservableProperty] private bool _hasCleanupResults;
    [ObservableProperty] private bool _isCleaning;
    [ObservableProperty] private string _cleanupSummary = string.Empty;
    [ObservableProperty] private bool _hardwareDecoding = true;
    [ObservableProperty] private int _audioOutputIndex;
    [ObservableProperty] private bool _preventSleep = true;
    [ObservableProperty] private bool _autoNext = true;
    [ObservableProperty] private bool _resumePlayback = true;
    [ObservableProperty] private bool _animationsEnabled = true;
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private int _closeBehaviorIndex;
    private bool _settingCloseBehavior;
    [ObservableProperty] private bool _autoRefreshSources = true;
    [ObservableProperty] private bool _allowExternalExecutables;
    [ObservableProperty] private int _danmakuOrderIndex;
    private bool _settingDanmakuOrder;
    [ObservableProperty] private bool _danmakuSourceTencent = true;
    [ObservableProperty] private bool _danmakuSourceIqiyi = true;
    [ObservableProperty] private bool _danmakuSourceAiyifan = true;
    [ObservableProperty] private bool _danmakuSourceRenren = true;
    [ObservableProperty] private string _danmakuAggregateSummary = string.Empty;
    private bool _settingAggregateSources;
    internal string? SelectedDanmakuOrder => _hasLoaded && DanmakuOrderIndex >= 0 && DanmakuOrderIndex < DanmakuSourceOrder.Presets.Length
        ? DanmakuSourceOrder.Presets[DanmakuOrderIndex].Order : null;
    [ObservableProperty] private string _sourceSummary = string.Empty;
    [ObservableProperty] private string _sourceNotice = string.Empty;
    [ObservableProperty] private string _lastSourceRefresh = string.Empty;
    [ObservableProperty] private string _storageSummary = string.Empty;
    [ObservableProperty] private string _storageDetailBreakdown = string.Empty;
    [ObservableProperty] private string _videoCacheBadge = "0 B";
    [ObservableProperty] private string _imageCacheBadge = "0 MB";
    [ObservableProperty] private string _metadataCacheBadge = "0 项";
    [ObservableProperty] private string _logsAndUpdatesBadge = "0 MB";
    [ObservableProperty] private string _historyCountBadge = "0 项";
    [ObservableProperty] private string _favoritesCountBadge = "0 项";
    [ObservableProperty] private string _searchHistoryBadge = "0 条";
    [ObservableProperty] private string _skipTimingsBadge = "0 项";
    [ObservableProperty] private string _localIndexBadge = "0 项";
    [ObservableProperty] private string _mediaServersBadge = "0 个";
    [ObservableProperty] private string _downloadsCountBadge = "0 项";
    [ObservableProperty] private string _downloadFolder = string.Empty;
    [ObservableProperty] private int _networkCache = PlayerService.DefaultNetworkCachingMs;
    [ObservableProperty] private int _liveCache = 1500;
    [ObservableProperty] private bool _adaptiveQuality = true;
    [ObservableProperty] private bool _nativeAdvancedColor = true;
    [ObservableProperty] private bool _colorRestoration = true;
    [ObservableProperty] private bool _clarityEnhancement;
    [ObservableProperty] private bool _smartPrefetch = true;
    [ObservableProperty] private bool _cleanHls = true;
    [ObservableProperty] private int _defaultVolume = 85;
    [ObservableProperty] private int _defaultQualityIndex;
    [ObservableProperty] private bool _autoSwitchLine = true;
    [ObservableProperty] private int _searchConcurrency = Services.Vod.SourceRecoveryService.DefaultSearchConcurrency;
    [ObservableProperty] private bool _cloudAcceleration = true;
    [ObservableProperty] private int _cloudThreads = 3;
    [ObservableProperty] private int _cloudChunkMb = 2;
    [ObservableProperty] private int _themeIndex;
    [ObservableProperty] private int _systemLightIndex;
    [ObservableProperty] private int _systemDarkIndex;
    [ObservableProperty] private int _transcriptionLanguageIndex;
    [ObservableProperty] private bool _separatePlayback;
    public bool FollowsSystemTheme => ThemeIndex==2;
    internal bool? WantsSeparatePlayback => _hasLoaded ? SeparatePlayback : null;
    private static readonly string[] TranscriptionCodes=["auto","zh","en","ja","ko"];
    [ObservableProperty] private int _dnsIndex;
    [ObservableProperty] private string _panSooKey = string.Empty;
    [ObservableProperty] private bool _panSooConfigured;
    [ObservableProperty] private string _aliToken = string.Empty;
    [ObservableProperty] private string _quarkCookie = string.Empty;
    [ObservableProperty] private string _ucCookie = string.Empty;
    [ObservableProperty] private string _baiduCookie = string.Empty;
    public CloudLoginCoordinator CloudLogin => _services.CloudLogin;

    // --- 阿里云百炼 AI 字幕与翻译 ---
    [ObservableProperty] private string _bailianApiKeyInput = string.Empty;
    [ObservableProperty] private string _bailianKeyStatus = "尚未配置 API Key";
    [ObservableProperty] private int _bailianRegionIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AsrModelHint))] private int _asrModelIndex = 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MtModelHint))] private int _mtModelIndex;
    [ObservableProperty] private int _mtTargetLanguageIndex;
    [ObservableProperty] private bool _aiBilingualSubtitles = true;
    [ObservableProperty] private bool _aiRealtimeTranslate;
    [ObservableProperty] private bool _isTestingAi;
    public string AsrModelHint => AiSubtitleModels.AsrModels[Math.Clamp(AsrModelIndex, 0, AiSubtitleModels.AsrModels.Count - 1)].Description;
    public string MtModelHint => AiSubtitleModels.MtModels[Math.Clamp(MtModelIndex, 0, AiSubtitleModels.MtModels.Count - 1)].Description;

    // --- 弹弹play 开放弹幕库 ---
    [ObservableProperty] private string _danDanPlayStatus = "正在检测…";
    [ObservableProperty] private string _danDanPlayRelayUrlInput = string.Empty;
    [ObservableProperty] private string _danDanPlayAppIdInput = string.Empty;
    [ObservableProperty] private string _danDanPlayAppSecretInput = string.Empty;
    [ObservableProperty] private bool _isTestingDanDanPlay;

    [ObservableProperty] private bool _autoCheckUpdates = true;
    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private string _updateStatus = "尚未检查更新";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAvailableUpdate))] private AppUpdateRelease? _availableUpdate;
    public bool HasAvailableUpdate => AvailableUpdate is not null;

    internal async Task CheckUpdatesOnStartupAsync()
    {
        try
        {
            AutoCheckUpdates = await Bool("updates.autoCheck", true);
            if (!AutoCheckUpdates || !await _services.Updates.ShouldCheckAutomaticallyAsync()) return;
            await CheckForUpdatesAsync(userInitiated: false);
        }
        catch (Exception ex) { Diagnostics.Log($"自动更新检查初始化失败: {ex.GetType().Name}"); }
    }

    [RelayCommand]
    private async Task CheckUpdateAsync() => await CheckForUpdatesAsync(userInitiated: true);

    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (IsCheckingUpdates) return;
        IsCheckingUpdates = true;
        UpdateStatus = userInitiated ? "正在检查 GitHub Releases…" : "正在后台检查更新…";
        try
        {
            AvailableUpdate = await _services.Updates.CheckAsync();
            UpdateStatus = AvailableUpdate is null
                ? $"当前已是最新版本（{_services.Updates.CurrentDisplayVersion}）"
                : $"发现新版本 {AvailableUpdate.Version.ToString(3)}，可下载安装";
            if (AvailableUpdate is not null) await App.Window.ShowUpdateAsync(AvailableUpdate);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"检查更新失败: {ex.GetType().Name} {ex.Message}");
            UpdateStatus = userInitiated ? "检查更新失败：" + ex.Message : "自动检查暂不可用，将在下次启动时重试";
        }
        finally { IsCheckingUpdates = false; }
    }

    [RelayCommand]
    private async Task ShowUpdateAsync()
    {
        if (AvailableUpdate is not null) await App.Window.ShowUpdateAsync(AvailableUpdate);
    }

    internal void ApplyLinkedPreferences()
    {
        if (!_loaded) return;
        _loaded=false;
        try { ReadSharedChoices(); }
        finally { _loaded=true; }
    }

    private void ReadSharedChoices()
    {
        string? Read(string name) => _pendingWrites.GetValueOrDefault(name) ?? _services.Database.TryGetCachedSetting(name);
        bool Bool(string name,bool fallback) => Read(name) is { } value ? value!="false" : fallback;
        int Int(string name,int fallback) => int.TryParse(Read(name),System.Globalization.CultureInfo.InvariantCulture,out var n) ? n : fallback;
        _settingAggregateSources=_settingDanmakuOrder=true;
        try
        {
            DoubanEnabled = Bool("douban.enabled", true);
            RecommendationSourceIndex = Int("vod.recommendations", 0) == 1 ? 1 : 0;
            HardwareDecoding = Bool("playback.hardware", true);
            AudioOutputIndex = Math.Clamp(Int("playback.audioOutput", 0), 0, 1);
            PreventSleep = Bool(PlaybackKeepAwakeService.SettingKey, true);
            _services.KeepAwake.Enabled = PreventSleep;
            AutoNext = Bool("playback.autoNext", true);
            ResumePlayback = Bool("playback.resume", true);
            AnimationsEnabled = Bool("ui.animations", true);
            MinimizeToTray = Bool("ui.minimizeToTray", true);
            var behavior = Int("ui.closeBehavior", 0);
            CloseBehaviorIndex = Enum.IsDefined((WindowCloseBehavior)behavior) ? behavior : 0;
            var order = Read(DanmakuSourceOrder.SettingKey);
            DanmakuOrderIndex = DanmakuSourceOrder.IndexOfPreset(order) is var presetIndex && presetIndex >= 0 ? presetIndex : 0;
            NetworkCache = Int("playback.networkCache", PlayerService.DefaultNetworkCachingMs);
            LiveCache = Int("playback.liveCache", 1500);
            AdaptiveQuality = Bool(PlaybackFeatures.AdaptiveQualityKey, true);
            NativeAdvancedColor = Bool(PlaybackFeatures.NativeAdvancedColorKey, PlaybackFeatures.DefaultValue(PlaybackFeatures.NativeAdvancedColorKey));
            ColorRestoration = Bool(PlaybackFeatures.ColorRestorationKey, PlaybackFeatures.DefaultValue(PlaybackFeatures.ColorRestorationKey));
            ClarityEnhancement = Bool(PlaybackFeatures.ClarityEnhancementKey, PlaybackFeatures.DefaultValue(PlaybackFeatures.ClarityEnhancementKey));
            SmartPrefetch = Bool(PlaybackFeatures.SmartPrefetchKey, PlaybackFeatures.DefaultValue(PlaybackFeatures.SmartPrefetchKey));
            CleanHls = Bool(HlsPlaylistCleaner.SettingKey, true);
            DefaultVolume = Int("playback.volume", 85);
            DefaultQualityIndex = Math.Clamp(Int("playback.defaultQuality", 0), 0, 4);
            AutoSwitchLine = Bool("playback.autoSwitchLine", true);
            SearchConcurrency = Int("search.concurrency", Services.Vod.SourceRecoveryService.DefaultSearchConcurrency);
            CloudAcceleration = Bool("playback.cloudAcceleration", true);
            CloudThreads = Int("playback.cloudThreads", 3);
            CloudChunkMb = Int("playback.cloudChunkMb", 2);
            ThemeIndex = Math.Clamp(Int("ui.theme", 4), 0, 4);
            AutoCheckUpdates = Bool("updates.autoCheck", true);
            SeparatePlayback=Bool("playback.separatePage",false);
            SystemLightIndex=Read("theme.light")=="summerLight" ? 1 : 0;
            SystemDarkIndex=Read("theme.dark")=="summerNight" ? 1 : 0;
            AsrModelIndex=AiSubtitleModels.FindAsrIndex(Read(AiSubtitleModels.SettingAsrModel) ?? AiSubtitleModels.Qwen3AsrFlashFiletrans);
            MtModelIndex=AiSubtitleModels.FindMtIndex(Read(AiSubtitleModels.SettingMtModel) ?? AiSubtitleModels.QwenMtFlash);
            MtTargetLanguageIndex=AiSubtitleModels.FindTargetLanguageIndex(Read(AiSubtitleModels.SettingTargetLanguage) ?? "Chinese");
            TranscriptionLanguageIndex=Math.Max(0,Array.IndexOf(TranscriptionCodes,Read(AiSubtitleModels.SettingSourceLanguage)));
            AiBilingualSubtitles=Bool(AiSubtitleModels.SettingBilingual,true);
            DanmakuSourceTencent=Bool("dm.provider.tencent",true);
            DanmakuSourceIqiyi=Bool("dm.provider.iqiyi",true);
            DanmakuSourceAiyifan=Bool("dm.provider.aiyifan",true);
            DanmakuSourceRenren=Bool("dm.provider.renren",true);
            UpdateAggregateSourceSummary();
        }
        finally { _settingAggregateSources=_settingDanmakuOrder=false; }
    }

    public async Task LoadAsync()
    {
        if (_hasLoaded)
        {
            ActiveSource = _services.Config.ActiveUrl;
            SyncSourceNotice();
            // Independent panels: load them together and reuse the recent storage
            // measurement on quick page re-entry (the explicit command still rescans).
            await Task.WhenAll(RefreshCloudAccountsAsync(), UpdateSourceSummaryAsync(),
                RefreshStorageCoreAsync(forceRefresh: false));
            return;
        }
        _loaded = false;
        ActiveSource = _services.Config.ActiveUrl;
        await LoadImportsAsync();
        await Task.WhenAll(RefreshCloudAccountsAsync(), UpdateSourceSummaryAsync(),
            RefreshStorageCoreAsync(forceRefresh: false));
        await LoadPreferencesAsync();
        PanSooKey = string.Empty;
        AliToken = string.Empty;
        QuarkCookie = string.Empty;
        UcCookie = string.Empty;
        BaiduCookie = string.Empty;
        _ = RefreshRepoPacksSafeAsync(forceRefresh: false);
        SyncSourceNotice();
        _loaded = true;
        _hasLoaded = true;
    }

    private async Task LoadPreferencesAsync()
    {
        _loaded = false;
        try
        {
            await _services.Database.InitializeAsync();
            ReadSharedChoices();
            AutoRefreshSources = await Bool("source.autoRefresh", true);
            AllowExternalExecutables = await Bool(ExternalSpiderPolicy.SettingKey, false);
            DnsIndex = await Int("network.dns", 0);
            DownloadFolder = await _services.Database.GetSettingAsync("downloads.defaultFolder") ?? AppPaths.DefaultDownloads;
            await LoadAiAndDanmakuSettingsAsync();
        }
        finally
        {
            _settingDanmakuOrder = false;
            _loaded = true;
        }
    }

    private async Task LoadAiAndDanmakuSettingsAsync()
    {
        var aiConfig = await _services.BailianSubtitle.GetConfigAsync();
        BailianApiKeyInput = string.Empty;
        BailianKeyStatus = aiConfig.HasApiKey
            ? $"已加密保存（尾号 {(aiConfig.ApiKey.Length >= 4 ? aiConfig.ApiKey[^4..] : "****")}）"
            : "尚未配置，点击右侧按钮前往阿里云百炼免费生成密钥";
        BailianRegionIndex = string.Equals(aiConfig.Region, "intl", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        AiRealtimeTranslate = aiConfig.RealtimeTranslate;

        DanDanPlayRelayUrlInput = await _services.DanDanPlay.GetCustomRelayUrlAsync();
        DanDanPlayAppIdInput = await _services.Database.GetSettingAsync(DanDanPlayService.SettingAppId) ?? string.Empty;
        DanDanPlayAppSecretInput = string.Empty;
        await RefreshDanDanPlayStatusAsync();

    }

    internal void RefreshAggregateSummary() => UpdateAggregateSourceSummary();

    private void UpdateAggregateSourceSummary()
    {
        var enabled=_services.AggregateDanmaku.OrderedSources().Where(item=>item.Id switch
        {
            "tencent"=>DanmakuSourceTencent, "iqiyi"=>DanmakuSourceIqiyi,
            "aiyifan"=>DanmakuSourceAiyifan, "renren"=>DanmakuSourceRenren, _=>false
        }).Select(item=>item.DisplayName).ToList();
        DanmakuAggregateSummary = enabled.Count > 0
            ? $"已启用 {enabled.Count}/4 个聚合弹幕源（{string.Join(" · ", enabled)}），自动并发匹配并在连续异常时隔离故障源。"
            : "当前未启用任何聚合弹幕源，智能匹配将跳过「其他聚合」。";
    }

    private async Task RefreshDanDanPlayStatusAsync()
    {
        if (await _services.DanDanPlay.HasCustomCredentialsAsync())
            DanDanPlayStatus = "已启用自定义弹弹play 开放平台凭证（DPAPI 加密保存）";
        else if (await _services.DanDanPlay.HasCustomRelayAsync())
            DanDanPlayStatus = "已启用自定义弹幕签名中继（支持国内直连、多节点自动故障转移与国内 CDN 直连弹幕）";
        else if (_services.DanDanPlay.HasDefaultService)
            DanDanPlayStatus = _services.DanDanPlay.DefaultRelayCount > 1
                ? $"已启用默认弹幕服务（{_services.DanDanPlay.DefaultRelayCount} 个签名中继自动故障转移 + 国内 CDN 直连弹幕）。"
                : "已启用默认弹幕服务（签名中继 + 国内 CDN 直连弹幕）。可配置国内中继或自定义凭据。";
        else
            DanDanPlayStatus = "尚未配置凭证或中继；请在下方填入国内中继地址或自定义 AppId / AppSecret";
    }

    [RelayCommand]
    private async Task OpenBailianConsoleAsync()
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(AiSubtitleModels.BailianApiKeyConsoleUrl));
            StatusMessage = "已在浏览器打开阿里云百炼 API Key 管理页，生成密钥后粘贴到下方保存即可使用。";
        }
        catch (Exception ex) { StatusMessage = "无法打开浏览器：" + ex.Message; }
    }

    [RelayCommand]
    private async Task SaveBailianKeyAsync()
    {
        var key = BailianApiKeyInput.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            StatusMessage = "请先粘贴阿里云百炼 API Key（通常以 sk- 开头）。";
            return;
        }
        try
        {
            await _services.BailianSubtitle.SaveApiKeyAsync(key);
            BailianApiKeyInput = string.Empty;
            BailianKeyStatus = $"已加密保存（尾号 {(key.Length >= 4 ? key[^4..] : "****")}）";
            StatusMessage = "阿里云百炼 API Key 已使用当前用户 DPAPI 加密保存，输入框已清空。";
        }
        catch (Exception ex) { StatusMessage = "保存百炼 API Key 失败：" + ex.Message; }
    }

    [RelayCommand]
    private async Task VerifyBailianKeyAsync()
    {
        if (IsTestingAi) return;
        IsTestingAi = true;
        StatusMessage = "正在验证阿里云百炼 API Key 连通性…";
        try
        {
            var region = BailianRegionIndex == 1 ? "intl" : "cn";
            var (ok, message) = await _services.BailianSubtitle.VerifyApiKeyAsync(
                string.IsNullOrWhiteSpace(BailianApiKeyInput) ? null : BailianApiKeyInput, region);
            StatusMessage = message;
            if (ok && !string.IsNullOrWhiteSpace(BailianApiKeyInput))
                await SaveBailianKeyAsync();
        }
        finally { IsTestingAi = false; }
    }

    [RelayCommand]
    private async Task ClearBailianKeyAsync()
    {
        await _services.BailianSubtitle.ClearApiKeyAsync();
        BailianApiKeyInput = string.Empty;
        BailianKeyStatus = "尚未配置，点击右侧按钮前往阿里云百炼免费生成密钥";
        StatusMessage = "已清除本机保存的阿里云百炼 API Key。";
    }

    [RelayCommand]
    private async Task OpenDanDanPlayDocsAsync()
    {
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri(DanDanPlayService.OpenPlatformUrl)); }
        catch (Exception ex) { StatusMessage = "无法打开浏览器：" + ex.Message; }
    }

    [RelayCommand]
    private async Task SaveDanDanPlayRelayAsync()
    {
        try
        {
            await _services.DanDanPlay.SaveCustomRelayUrlAsync(DanDanPlayRelayUrlInput);
            DanDanPlayRelayUrlInput = await _services.DanDanPlay.GetCustomRelayUrlAsync();
            await RefreshDanDanPlayStatusAsync();
            StatusMessage = string.IsNullOrWhiteSpace(DanDanPlayRelayUrlInput)
                ? "已清除自定义弹幕中继地址，将使用默认中继服务。"
                : "自定义弹幕签名中继地址已保存（支持国内免费边缘节点与自动故障转移）。";
        }
        catch (Exception ex) { StatusMessage = "保存中继地址失败：" + ex.Message; }
    }

    [RelayCommand]
    private async Task SaveDanDanPlayAsync()
    {
        var appId = DanDanPlayAppIdInput.Trim();
        var appSecret = DanDanPlayAppSecretInput.Trim();
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appSecret))
        {
            StatusMessage = "请同时填写弹弹play 的 AppId 与 AppSecret。";
            return;
        }
        try
        {
            await _services.DanDanPlay.SaveCustomCredentialsAsync(appId, appSecret);
            DanDanPlayAppSecretInput = string.Empty;
            await RefreshDanDanPlayStatusAsync();
            StatusMessage = "自定义弹弹play 凭证已加密保存。";
        }
        catch (Exception ex) { StatusMessage = "保存弹弹play 凭证失败：" + ex.Message; }
    }

    [RelayCommand]
    private async Task VerifyDanDanPlayAsync()
    {
        if (IsTestingDanDanPlay) return;
        IsTestingDanDanPlay = true;
        StatusMessage = "正在验证弹弹play 开放弹幕库连接…";
        try
        {
            var id = string.IsNullOrWhiteSpace(DanDanPlayAppIdInput) ? null : DanDanPlayAppIdInput.Trim();
            var secret = string.IsNullOrWhiteSpace(DanDanPlayAppSecretInput) ? null : DanDanPlayAppSecretInput.Trim();
            var (ok, msg) = await _services.DanDanPlay.VerifyCredentialsAsync(id, secret);
            StatusMessage = ok ? msg : "弹弹play 验证失败：" + msg;
        }
        finally { IsTestingDanDanPlay = false; }
    }

    [RelayCommand]
    private async Task ClearDanDanPlayAsync()
    {
        if (IsTestingDanDanPlay) return;
        IsTestingDanDanPlay = true;
        try
        {
            await _services.DanDanPlay.RestoreDefaultServiceAsync();
            DanDanPlayRelayUrlInput = string.Empty;
            DanDanPlayAppIdInput = string.Empty;
            DanDanPlayAppSecretInput = string.Empty;
            await RefreshDanDanPlayStatusAsync();
            if (!_services.DanDanPlay.HasDefaultService)
            {
                StatusMessage = "已清除自定义配置。当前版本未配置默认弹幕服务。";
                return;
            }
            StatusMessage = "已恢复默认配置，正在验证服务连接…";
            var (ok, message) = await _services.DanDanPlay.VerifyCredentialsAsync();
            StatusMessage = ok ? "已恢复默认配置，弹弹play 连接正常。" : "已恢复默认配置，默认服务当前不可用。" + message;
        }
        catch (Exception ex) { StatusMessage = "恢复默认配置失败。" + ex.Message; }
        finally { IsTestingDanDanPlay = false; }
    }

    partial void OnBailianRegionIndexChanged(int value) =>
        Save(AiSubtitleModels.SettingRegion, value == 1 ? "intl" : "cn");

    partial void OnAsrModelIndexChanged(int value)
    {
        var model = AiSubtitleModels.AsrModels[Math.Clamp(value, 0, AiSubtitleModels.AsrModels.Count - 1)];
        Save(AiSubtitleModels.SettingAsrModel, model.Id);
    }

    partial void OnMtModelIndexChanged(int value)
    {
        var model = AiSubtitleModels.MtModels[Math.Clamp(value, 0, AiSubtitleModels.MtModels.Count - 1)];
        Save(AiSubtitleModels.SettingMtModel, model.Id);
    }

    partial void OnMtTargetLanguageIndexChanged(int value)
    {
        var lang = AiSubtitleModels.TargetLanguages[Math.Clamp(value, 0, AiSubtitleModels.TargetLanguages.Count - 1)];
        Save(AiSubtitleModels.SettingTargetLanguage, lang.ApiName);
    }

    partial void OnAiBilingualSubtitlesChanged(bool value) =>
        Save(AiSubtitleModels.SettingBilingual, value);

    partial void OnAiRealtimeTranslateChanged(bool value) =>
        Save(AiSubtitleModels.SettingRealtimeTranslate, value);

    [RelayCommand]
    private async Task ReloadAsync()
    {
        IsBusy = true;
        StatusMessage = "正在更新…";
        try
        {
            await _services.Config.LoadAsync(false);
            if (_services.Config.ActiveRepository is null)
            {
                StatusMessage = "请先导入仓库。";
                return;
            }
            await _services.Config.LoadAsync(true);
            ActiveSource = _services.Config.ActiveUrl;
            SyncSourceNotice();
            await UpdateSourceSummaryAsync();
            StatusMessage = _services.Config.LastRefreshNotice ?? "已更新";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
        finally { IsBusy = false; }
    }

    partial void OnSelectedRepositoryChanged(SourceRepository? value)
    {
        if (_syncingRepository || !_loaded || value is null) return;
        if (string.Equals(value.Id, _services.Config.ActiveRepositoryId, StringComparison.OrdinalIgnoreCase)) return;
        _ = SwitchRepositoryCoreAsync(value.Id, value.Name);
    }

    [RelayCommand]
    private async Task SelectImportedRepositoryAsync(ImportedRepository? repository)
    {
        if (repository is null || IsCurrentImport(repository)) return;
        var repoId = Services.Configuration.SourceConfigService.ComputeRepositoryId(repository.Url);
        await SwitchRepositoryCoreAsync(repoId, repository.Name);
    }

    private async Task SwitchRepositoryCoreAsync(string repositoryId, string displayName)
    {
        try
        {
            await _services.Config.SelectRepositoryAsync(repositoryId);
            SyncRepositories();
            ActiveSource = _services.Config.ActiveUrl;
            await UpdateSourceSummaryAsync();
            StatusMessage = $"已切换到「{displayName}」";
        }
        catch (Exception ex) { StatusMessage = "切换仓库失败：" + ex.Message; }
    }

    private bool IsCurrentImport(ImportedRepository repository) => string.Equals(
        Services.Configuration.SourceConfigService.ComputeRepositoryId(repository.Url),
        _services.Config.ActiveRepositoryId, StringComparison.OrdinalIgnoreCase);

    private void SyncRepositories()
    {
        _syncingRepository = true;
        try
        {
            for (int i = 0; i < VisibleImportedRepositories.Count; i++)
            {
                var row = VisibleImportedRepositories[i];
                var current = IsCurrentImport(row.Source);
                if (row.Current != current) VisibleImportedRepositories[i] = row with { Current = current };
            }
            Repositories.Clear();
            foreach (var repo in _services.Config.Repositories) Repositories.Add(repo);
            SelectedRepository = Repositories.FirstOrDefault(r => string.Equals(r.Id, _services.Config.ActiveRepositoryId, StringComparison.OrdinalIgnoreCase))
                ?? Repositories.FirstOrDefault();
        }
        finally { _syncingRepository = false; }
    }

    [RelayCommand]
    private async Task AddSourceAsync()
    {
        var rawUrl = NewSourceUrl.Trim();
        var customName = NewSourceName.Trim();
        try
        {
            StatusMessage = "正在导入片源仓库…";
            await _services.Config.ImportAsync(rawUrl, string.IsNullOrWhiteSpace(customName) ? null : customName);
            NewSourceUrl = string.Empty;
            NewSourceName = string.Empty;
            await LoadImportsAsync();
            SyncRepositories();
            ActiveSource = _services.Config.ActiveUrl;
            await UpdateSourceSummaryAsync();
            var repoName = _services.Config.ActiveRepository?.Name ?? "新仓库";
            StatusMessage = $"已导入并切换到「{repoName}」，正在检查匹配资源包…";

            var progress = new Progress<GitHubDownloadProgress>(p =>
            {
                _dispatcher.TryEnqueue(() =>
                {
                    IsDownloadingRepoPack = p.Percent < 100;
                    RepoPackDownloadProgress = p.Percent;
                    var route = string.IsNullOrWhiteSpace(p.RouteLabel) ? "国内加速" : p.RouteLabel;
                    RepoPackStatus = $"正在下载仓库适配包（{route} · {p.Percent:0}%）…";
                });
            });
            var auto = await _services.RepoPacks.AutoInstallForRepositoryAsync(rawUrl, _services.Config.Current, progress);
            IsDownloadingRepoPack = false;
            if (auto.Matched)
            {
                RepoPackStatus = auto.Message;
                StatusMessage = $"已导入「{repoName}」· {auto.Message}";
                await RefreshRepoPacksSafeAsync(forceRefresh: false);
            }
            else
            {
                StatusMessage = $"已导入并切换到「{repoName}」";
            }
        }
        catch (Exception ex)
        {
            IsDownloadingRepoPack = false;
            StatusMessage = ex.Message;
        }
    }

    public async Task ImportLocalRepositoryAsync(string path)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            StatusMessage = "正在导入本地仓库…";
            await _services.Config.ImportLocalAsync(path, string.IsNullOrWhiteSpace(NewSourceName) ? null : NewSourceName.Trim());
            await LoadImportsAsync();
            SyncRepositories();
            ActiveSource = _services.Config.ActiveUrl;
            await UpdateSourceSummaryAsync();
            StatusMessage = $"已导入并切换到「{_services.Config.ActiveRepository?.Name}」";
            var auto = await _services.RepoPacks.AutoInstallForRepositoryAsync(ActiveSource, _services.Config.Current);
            if (auto.Matched) { RepoPackStatus = auto.Message; await RefreshRepoPacksSafeAsync(false); }
        }
        catch (Exception ex) { StatusMessage = "本地仓库导入失败：" + ex.Message; }
        finally { IsBusy = false; }
    }

    public async Task RenameSourceAsync(ImportedRepository repository, string newName)
    {
        if (repository is null) return;
        try
        {
            await _services.Config.RenameImportAsync(repository.Url, newName);
            await LoadImportsAsync();
            SyncRepositories();
            await UpdateSourceSummaryAsync();
            StatusMessage = $"仓库已重命名为「{newName.Trim()}」";
        }
        catch (Exception ex) { StatusMessage = "重命名失败：" + ex.Message; }
    }

    /// <summary>设置或清除仓库备用地址；主地址失效时刷新流程会自动回退到备用地址。</summary>
    public async Task SetBackupUrlAsync(ImportedRepository repository, string? backupUrl)
    {
        if (repository is null) return;
        try
        {
            await _services.Config.SetBackupUrlAsync(repository.Url, backupUrl);
            await LoadImportsAsync();
            SyncRepositories();
            await UpdateSourceSummaryAsync();
            StatusMessage = string.IsNullOrWhiteSpace(backupUrl)
                ? $"已清除「{repository.Name}」的备用地址"
                : $"已保存「{repository.Name}」的备用地址，主地址失效时将自动切换";
        }
        catch (Exception ex) { StatusMessage = "备用地址保存失败：" + ex.Message; }
    }

    [RelayCommand]
    private Task RefreshRepoPacksAsync() => RefreshRepoPacksSafeAsync(forceRefresh: true);

    [RelayCommand]
    private async Task UpdateAllRepoPacksAsync()
    {
        if (IsDownloadingRepoPack || IsLoadingRepoPacks) return;
        IsDownloadingRepoPack = true;
        RepoPackDownloadProgress = 0;
        RepoPackStatus = "正在检查并更新全部已安装适配包…";
        try
        {
            var progress = new Progress<(int Current, int Total, string PackName, GitHubDownloadProgress? Download)>(p =>
            {
                _dispatcher.TryEnqueue(() =>
                {
                    if (p.Download is { } dl)
                    {
                        var overall = ((p.Current - 1) + Math.Clamp(dl.Percent / 100.0, 0, 1)) * 100.0 / Math.Max(1, p.Total);
                        RepoPackDownloadProgress = overall;
                        RepoPackStatus = $"正在更新 ({p.Current}/{p.Total})「{p.PackName}」（{dl.RouteLabel ?? "国内加速"} · {dl.Percent:0}%）";
                    }
                    else
                    {
                        RepoPackDownloadProgress = (p.Current - 1) * 100.0 / Math.Max(1, p.Total);
                        RepoPackStatus = $"正在更新 ({p.Current}/{p.Total})「{p.PackName}」…";
                    }
                });
            });
            var summary = await _services.RepoPacks.UpgradeInstalledPacksAsync(forceRefresh: true, includeBundledNewer: true, progress: progress);
            RepoPackDownloadProgress = 100;
            if (summary.CheckedCount == 0)
                RepoPackStatus = summary.VerifiedOnline ? "未发现可用更新。" : "当前清单没有可用更新，联网确认失败。";
            else if (summary.FailedCount == 0)
                RepoPackStatus = $"已自动更新 {summary.UpgradedCount} 个适配包：{string.Join("、", summary.UpgradedNames)}";
            else
                RepoPackStatus = $"已更新 {summary.UpgradedCount} 个适配包，{summary.FailedCount} 个失败（{string.Join("、", summary.FailedNames)}）";
            StatusMessage = RepoPackStatus;
            await RefreshRepoPacksSafeAsync(forceRefresh: false);
        }
        catch (Exception ex)
        {
            RepoPackStatus = "批量更新适配包失败：" + ex.Message;
            StatusMessage = RepoPackStatus;
        }
        finally { IsDownloadingRepoPack = false; }
    }

    public Task CheckRepoPackAsync(RepoPackItemViewModel item) =>
        item.CanCheckUpdate && !IsDownloadingRepoPack
            ? RefreshRepoPacksSafeAsync(true, item) : Task.CompletedTask;

    private async Task RefreshRepoPacksSafeAsync(bool forceRefresh, RepoPackItemViewModel? selected = null)
    {
        if (IsLoadingRepoPacks || forceRefresh && IsDownloadingRepoPack) return;
        IsLoadingRepoPacks = true;
        RepoPackStatus = selected is null ? "正在检查仓库适配包更新…" : $"正在检查「{selected.Name}」…";
        try
        {
            if (await _services.RepoPacks.GetLocalCatalogAsync() is { } local)
                SyncRepoPacksCollection(_services.RepoPacks.MergeWithBundledNewer(local.Manifest));
            else SyncInstalledPacksOnly();

            var catalog = await _services.RepoPacks.GetCatalogForUpdatesAsync(forceRefresh, includeBundledNewer: true);
            SyncRepoPacksCollection(catalog.Manifest);
            var installedCount = _services.RepoPacks.InstalledPacks.Count;
            var sourceText = catalog.Source switch
            {
                RepoPackCatalogSource.Cached => "使用上次成功获取的清单",
                RepoPackCatalogSource.Bundled => "使用随客户端提供的清单",
                _ => "在线清单已更新"
            };
            var available = _services.RepoPacks.GetAvailableOnlineUpdates(catalog.Manifest);
            var updates = available.Count;
            HasRepoPackUpdates = updates > 0;
            UpdateAllRepoPacksLabel = updates > 0 ? $"更新全部 ({updates})" : "更新全部";
            RepoPackStatus = $"{sourceText} · {catalog.Manifest.Packs.Count} 个可用适配包 · 本机已安装 {installedCount} 个" +
                (updates > 0 ? $" · {updates} 个在线包可更新" : string.Empty);
            if (selected is not null)
            {
                var row = RepoPacks.FirstOrDefault(p => p.Id.Equals(selected.Id, StringComparison.OrdinalIgnoreCase));
                RepoPackStatus = row?.Entry is not { } entry || !row.CanCheckUpdate
                    ? $"「{selected.Name}」已卸载、来自本地或不在清单中。"
                    : available.Contains(entry) ? $"「{row.Name}」可更新到 v{entry.Version}，点击“更新”安装。"
                    : catalog.Source == RepoPackCatalogSource.Online ? $"「{row.Name}」没有可用更新。"
                    : $"「{row.Name}」暂时无法联网确认，{sourceText}。";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
            Diagnostics.Log($"[RepoPack] Catalog refresh: {ex.GetType().Name}");
            RepoPackStatus = "暂时无法更新在线清单。可以稍后刷新或导入本地 ZIP。";
        }
        finally { IsLoadingRepoPacks = false; }
    }

    private string ReportMissingRepository(string name, bool installed)
    {
        var state = installed ? $"已安装「{name}」，尚未导入对应仓库。" : $"请先导入「{name}」对应的仓库。";
        RepoPackStatus = state + "适配包只提供站点兼容规则，不含视频资源。请使用自己的仓库链接或本地文件。";
        StatusMessage = RepoPackStatus;
        return RepoPackStatus;
    }

    public async Task<string?> InstallRepoPackAsync(RepoPackItemViewModel? item)
    {
        if (item?.Entry is null || !item.CanDownload || IsDownloadingRepoPack) return null;
        IsDownloadingRepoPack = true;
        RepoPackDownloadProgress = 0;
        try
        {
            if (!item.IsInstalled && !RepoPackService.HasCorrespondingRepository(item.Entry, await _services.Config.GetImportsAsync()))
                return ReportMissingRepository(item.Name, installed: false);

            RepoPackStatus = $"正在下载「{item.Name}」…";
            var progress = new Progress<GitHubDownloadProgress>(p => _dispatcher.TryEnqueue(() =>
            {
                if (!IsDownloadingRepoPack || RepoPackDownloadProgress >= 100) return;
                RepoPackDownloadProgress = p.Percent;
                var speedText = p.BytesPerSecond > 1024 ? $" · {p.BytesPerSecond / 1024:0} KB/s" : string.Empty;
                RepoPackStatus = $"正在下载「{item.Name}」（{p.RouteLabel ?? "国内加速"} · {p.Percent:0}%{speedText}）";
            }));
            var route = await _services.RepoPacks.InstallPackAsync(item.Entry, progress);
            RepoPackDownloadProgress = 100;
            await RefreshRepoPacksSafeAsync(forceRefresh: false);
            if (!RepoPackService.HasCorrespondingRepository(item.Entry, await _services.Config.GetImportsAsync()))
                return ReportMissingRepository(item.Name, installed: true);
            RepoPackStatus = $"已安装并启用「{item.Name}」v{item.Entry.Version}（经 {route}，SHA-256 校验通过）";
            StatusMessage = RepoPackStatus;
        }
        catch (Exception ex)
        {
            RepoPackStatus = $"下载「{item.Name}」失败：{ex.Message}";
            StatusMessage = RepoPackStatus;
        }
        finally { IsDownloadingRepoPack = false; }
        return null;
    }

    public async Task<string?> ImportRepoPackAsync(string path)
    {
        if (IsDownloadingRepoPack) return null;
        IsDownloadingRepoPack = true;
        RepoPackDownloadProgress = 0;
        try
        {
            var pack = await _services.RepoPacks.ImportPackAsync(path);
            // A local import and its reminder must not wait for a catalog request.
            if (await _services.RepoPacks.GetLocalCatalogAsync() is { } local)
                SyncRepoPacksCollection(_services.RepoPacks.MergeWithBundledNewer(local.Manifest));
            else SyncInstalledPacksOnly();
            var entry = new RepoPackManifestEntry
            {
                Id = pack.Id, Name = pack.Name, MatchHosts = pack.MatchHosts, MatchRepositoryUrls = pack.MatchRepositoryUrls,
                RepositoryFingerprints = pack.RepositoryFingerprints, RepositorySignature = pack.RepositorySignature,
                MatchSiteApis = pack.MatchSiteApis
            };
            if (!RepoPackService.HasCorrespondingRepository(entry, await _services.Config.GetImportsAsync()))
                return ReportMissingRepository(pack.Name, installed: true);
            RepoPackStatus = $"已从本地导入并启用「{pack.Name}」v{pack.Version}";
            StatusMessage = RepoPackStatus;
        }
        catch (Exception ex) { RepoPackStatus = "导入适配包失败。 " + ex.Message; }
        finally { IsDownloadingRepoPack = false; }
        return null;
    }

    public async Task RemoveRepoPackAsync(RepoPackItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Id)) return;
        try
        {
            await _services.RepoPacks.RemovePackAsync(item.Id);
            RepoPackStatus = $"已卸载适配包「{item.Name}」";
            StatusMessage = RepoPackStatus;
            await RefreshRepoPacksSafeAsync(forceRefresh: false);
        }
        catch (Exception ex) { RepoPackStatus = "卸载资源包失败：" + ex.Message; }
    }

    private void SyncRepoPacksCollection(RepoPackManifest manifest)
    {
        RepoPacks.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Packs)
        {
            seen.Add(entry.Id);
            var installed = _services.RepoPacks.FindInstalledForCatalog(entry, manifest);
            foreach (var alias in manifest.Aliases.Where(alias => alias.Value.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)))
            {
                seen.Add(alias.Key);
            }
            RepoPacks.Add(RepoPackItemViewModel.FromManifest(entry, installed) with { Name = entry.Name });
        }
        foreach (var local in _services.RepoPacks.InstalledPacks)
        {
            if (seen.Add(local.Definition.Id))
                RepoPacks.Add(RepoPackItemViewModel.FromInstalledOnly(local));
        }
        ApplyRepoPackPaging();
    }

    private void SyncInstalledPacksOnly()
    {
        RepoPacks.Clear();
        foreach (var local in _services.RepoPacks.InstalledPacks)
            RepoPacks.Add(RepoPackItemViewModel.FromInstalledOnly(local));
        ApplyRepoPackPaging();
    }

    [RelayCommand]
    private async Task RemoveSourceAsync(ImportedRepository? repository)
    {
        if (repository is null) return;
        try
        {
            await _services.Config.RemoveImportAsync(repository.Url);
            await LoadImportsAsync();
            SyncRepositories();
            ActiveSource = _services.Config.ActiveUrl;
            await UpdateSourceSummaryAsync();
            StatusMessage = "已删除";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    private int _importRevision;

    private async Task LoadImportsAsync()
    {
        await _services.Config.LoadAsync(false);
        var revision = ++_importRevision;
        var repositories = await _services.Config.GetImportsAsync();
        if (revision != _importRevision) return;
        ImportedRepositories.Clear();
        foreach (var repository in repositories) ImportedRepositories.Add(repository);
        ApplySourcePaging();
        SyncRepositories();
    }

    private async Task UpdateSourceSummaryAsync()
    {
        var config = _services.Config.Current;
        SourceSummary = config is null || _services.Config.ActiveRepository is null ? "未导入仓库"
            : $"{Repositories.Count} 个仓库";
        if (DateTimeOffset.TryParse(await _services.Database.GetSettingAsync(Services.Configuration.SourceConfigService.RefreshSetting(_services.Config.ActiveRepositoryId)), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var refreshed))
            LastSourceRefresh = "最近刷新 " + refreshed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        else LastSourceRefresh = "尚未记录刷新时间";
    }

    [RelayCommand]
    private async Task RefreshCloudAccountsAsync()
    {
        // Task.WhenAll preserves provider order in the result array; each account is
        // an independent persisted read, so there is no reason to serialize them.
        var accounts = await Task.WhenAll(Enum.GetValues<CloudProviderKind>()
            .Select(provider => _services.Cloud.GetAccountAsync(provider)));
        PanSooConfigured = !string.IsNullOrEmpty(_services.Database.TryGetCachedSetting(PanSooVodProvider.Setting));
        CloudAccounts.Clear();
        foreach (var account in accounts) CloudAccounts.Add(account);
    }

    [RelayCommand]
    private async Task VerifyCloudAsync(CloudProviderKind provider)
    {
        var index = CloudAccounts.ToList().FindIndex(account => account.Provider == provider);
        if (index >= 0) CloudAccounts[index] = CloudAccounts[index] with { State = CloudAccountState.Checking, Status = "正在验证…" };
        try
        {
            var account = await _services.Cloud.VerifyAccountAsync(provider);
            if (index >= 0 && index < CloudAccounts.Count && CloudAccounts[index].Provider == provider) CloudAccounts[index] = account;
            StatusMessage = $"{account.Name}：{account.Status}";
        }
        catch (Exception ex)
        {
            if (index >= 0 && index < CloudAccounts.Count) CloudAccounts[index] = CloudAccounts[index] with
            { State = CloudAccountState.Error, Status = "验证失败，请稍后重试" };
            StatusMessage = "网盘账号验证失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private static void OpenCloudDrive()
    {
        App.Window.ViewModel.CloudDrive.SelectDrive();
        App.Window.Navigate("cloud");
    }

    [RelayCommand]
    private void ResetCloudAcceleration()
    {
        CloudAcceleration = true;
        CloudThreads = 3;
        CloudChunkMb = 2;
        StatusMessage = "已恢复安全加速默认值";
    }

    public sealed record StorageBarSegment(string Label, string SizeText, double Bytes, double Percent, Brush Fill)
    {
        public string LegendText => $"{Label} {SizeText} ({Percent:0.#}%)";
    }

    [RelayCommand]
    private Task RefreshStorageAsync() => RefreshStorageCoreAsync(forceRefresh: true);

    private async Task RefreshStorageCoreAsync(bool forceRefresh)
    {
        try
        {
            var usage = await ReadStorageUsageAsync(forceRefresh);
            var history = await _services.Database.CountRowsAsync("history");
            var favorites = await _services.Database.CountRowsAsync("favorites");
            var downloads = await _services.Database.CountRowsAsync("downloads");
            var metadata = await _services.Database.CountRowsAsync("metadata");
            var localFiles = await _services.Database.CountRowsAsync("local_files");
            var skipTimings = await _services.Database.CountSettingsByPrefixAsync("playback.timing.") +
                await _services.Database.CountSettingsByPrefixAsync("timing.show.");
            var cloudSaved = await _services.Database.CountSettingsByPrefixAsync("cloud.saved.");
            var servers = (await _services.MediaServers.GetServersAsync()).Count;
            var searchCount = 0;
            if (await _services.Database.GetSettingAsync("search.history") is { Length: > 2 } searchJson)
            {
                try { searchCount = System.Text.Json.JsonSerializer.Deserialize<string[]>(searchJson)?.Length ?? 0; }
                catch (System.Text.Json.JsonException) { }
            }

            VideoCacheBadge = usage.VideoCacheMemoryBytes > 0
                ? $"{FormatSize(usage.VideoCacheBytes)}（磁盘 {FormatSize(usage.VideoCacheDiskBytes)} · 内存 {FormatSize(usage.VideoCacheMemoryBytes)}）"
                : FormatSize(usage.VideoCacheDiskBytes);
            ImageCacheBadge = FormatSize(usage.ImageCacheBytes);
            MetadataCacheBadge = $"{metadata + cloudSaved} 项";
            LogsAndUpdatesBadge = FormatSize(usage.UpdateCacheBytes + usage.LogsBytes + usage.OtherCacheBytes);
            HistoryCountBadge = $"{history} 项";
            FavoritesCountBadge = $"{favorites} 项";
            SearchHistoryBadge = $"{searchCount} 条";
            SkipTimingsBadge = $"{skipTimings} 项";
            LocalIndexBadge = $"{localFiles} 项";
            MediaServersBadge = $"{servers} 个";
            DownloadsCountBadge = $"{downloads} 项";

            var subtitleAndDanmaku = usage.DanmakuCacheBytes + usage.SubtitleCacheBytes;
            StorageSummary = $"数据目录总占用 {FormatSize(usage.TotalRootBytes)}（视频缓存 {FormatSize(usage.VideoCacheBytes)} · 数据库 {FormatSize(usage.DatabaseBytes)} · 图片 {FormatSize(usage.ImageCacheBytes)} · 浏览器缓存 {FormatSize(usage.WebView2CacheBytes)}）";
            StorageDetailBreakdown = $"弹幕与字幕 {FormatSize(subtitleAndDanmaku)} · 更新与日志 {FormatSize(usage.UpdateCacheBytes + usage.LogsBytes)} · 扩展引擎 {FormatSize(usage.SpiderCacheBytes)} · 播放记录 {history} 项 · 收藏 {favorites} 项 · 本地索引 {localFiles} 项 · 自建影视库 {servers} 个";

            UpdateStorageSegments(usage, subtitleAndDanmaku);
        }
        catch (Exception ex) { StorageSummary = "存储统计暂不可用：" + ex.Message; }
    }

    private async Task<StorageUsageSnapshot> ReadStorageUsageAsync(bool forceRefresh)
    {
        var now = Environment.TickCount64;
        if (!forceRefresh && _storageUsageCache is { } cached && now - _storageUsageCacheAtMs < StorageUsageCacheTtlMs)
            return cached;
        var usage = await _services.Cleanup.MeasureStorageSnapshotAsync(CancellationToken.None);
        _storageUsageCache = usage;
        _storageUsageCacheAtMs = Environment.TickCount64;
        return usage;
    }

    private void UpdateStorageSegments(StorageUsageSnapshot usage, long subtitleAndDanmaku)
    {
        var items = new (string Label, long Bytes, Windows.UI.Color Color)[]
        {
            ("视频缓存", usage.VideoCacheBytes, Windows.UI.Color.FromArgb(255, 224, 90, 71)),
            ("图片缓存", usage.ImageCacheBytes, Windows.UI.Color.FromArgb(255, 76, 154, 255)),
            ("浏览器缓存", usage.WebView2CacheBytes, Windows.UI.Color.FromArgb(255, 130, 118, 244)),
            ("弹幕与字幕", subtitleAndDanmaku, Windows.UI.Color.FromArgb(255, 52, 199, 148)),
            ("更新与日志", usage.UpdateCacheBytes + usage.LogsBytes + usage.OtherCacheBytes, Windows.UI.Color.FromArgb(255, 245, 166, 35)),
            ("扩展引擎", usage.SpiderCacheBytes, Windows.UI.Color.FromArgb(255, 208, 112, 194)),
            ("数据库", usage.DatabaseBytes, Windows.UI.Color.FromArgb(255, 132, 144, 162))
        };
        var total = Math.Max(1L, items.Sum(i => Math.Max(0, i.Bytes)));
        StorageSegments.Clear();
        foreach (var (label, bytes, color) in items)
        {
            if (bytes <= 0) continue;
            var pct = bytes * 100.0 / total;
            StorageSegments.Add(new StorageBarSegment(label, FormatSize(bytes), bytes, pct, new SolidColorBrush(color)));
        }
        HasStorageSegments = StorageSegments.Count > 0;
    }

    internal Task<(string Title, string Summary, IReadOnlyList<CleanupDetailItem> Items)> InspectStorageDetailsAsync(string key) =>
        _services.Cleanup.InspectDetailsAsync(key, CancellationToken.None);

    [RelayCommand]
    private async Task SelectDownloadFolderAsync()
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Window.AppWindow.Id);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) DownloadFolder = folder.Path;
        }
        catch (Exception ex) { StatusMessage = "选择下载目录失败：" + ex.Message; }
    }

    [RelayCommand]
    private static async Task OpenDataFolderAsync()
    {
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(AppPaths.Root);
        await Windows.System.Launcher.LaunchFolderAsync(folder);
    }

    [RelayCommand]
    private async Task OpenDiagnosticsAsync()
    {
        var path = Path.Combine(AppPaths.Root, "diagnostic.log");
        if (!File.Exists(path)) { StatusMessage = "诊断日志尚未生成"; return; }
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        await Windows.System.Launcher.LaunchFileAsync(file);
    }

    private static string FormatSize(long bytes) => CleanupCategory.FormatSize(bytes);

    [RelayCommand]
    private async Task RemovePanSooKeyAsync()
    {
        try
        {
            await _services.Database.SetSettingAsync(PanSooVodProvider.Setting, string.Empty);
            PanSooKey = string.Empty;
            PanSooConfigured = false;
            StatusMessage = "已移除九七盘搜密钥";
        }
        catch (Exception) { StatusMessage = "九七盘搜密钥移除失败"; }
    }

    [RelayCommand]
    private async Task SaveCloudAsync()
    {
        try
        {
            var searchKey = PanSooKey.Trim();
            if (searchKey.Length != 0)
            {
                if (!PanSooVodProvider.ValidKey(searchKey)) { StatusMessage = "请检查九七盘搜密钥格式"; return; }
                await _services.Database.SetSettingAsync(PanSooVodProvider.Setting, SecretStore.Protect(searchKey));
                PanSooKey = string.Empty;
                PanSooConfigured = true;
            }
            if (!string.IsNullOrWhiteSpace(AliToken)) await _services.Cloud.SaveCredentialAsync(CloudProviderKind.Ali, AliToken);
            if (!string.IsNullOrWhiteSpace(QuarkCookie)) await _services.Cloud.SaveCredentialAsync(CloudProviderKind.Quark, QuarkCookie);
            if (!string.IsNullOrWhiteSpace(UcCookie)) await _services.Cloud.SaveCredentialAsync(CloudProviderKind.UC, UcCookie);
            if (!string.IsNullOrWhiteSpace(BaiduCookie)) await _services.Cloud.SaveCredentialAsync(CloudProviderKind.Baidu, BaiduCookie);
            _services.Cloud.ClearShareCache();
            AliToken = QuarkCookie = UcCookie = BaiduCookie = string.Empty;
            await RefreshCloudAccountsAsync();
            StatusMessage = "网盘凭据已加密保存，输入框已清空";
        }
        catch (Exception ex) { StatusMessage = "网盘凭据保存失败：" + ex.Message; }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartCloudLoginAsync(string? provider)
    {
        var kind = CloudDriveService.ParseProvider(provider ?? string.Empty);
        await CloudLogin.StartAsync(kind);
    }

    [RelayCommand]
    private void CancelCloudLogin() => CloudLogin.Close();

    [RelayCommand]
    private async Task LogoutCloudAsync(CloudProviderKind kind)
    {
        await _services.Cloud.SaveCredentialAsync(kind, string.Empty);
        if (kind == CloudProviderKind.Ali) AliToken = string.Empty;
        else if (kind == CloudProviderKind.Quark) QuarkCookie = string.Empty;
        else if (kind == CloudProviderKind.UC) UcCookie = string.Empty;
        else BaiduCookie = string.Empty;
        _services.Cloud.ClearShareCache();
        await RefreshCloudAccountsAsync();
        StatusMessage = $"{kind} 已退出";
    }

    [RelayCommand]
    private async Task ResetCustomSettingsAsync()
    {
        if (IsCleaning) return;
        IsCleaning = true;
        _saveTimer.Stop();
        try
        {
            await FlushPendingWritesAsync();
            await _settingsWriteGate.WaitAsync();
            try
            {
                _pendingWrites.Clear();
                _loaded = false;
                await _services.Database.ResetCustomSettingsAsync();
            }
            finally { _settingsWriteGate.Release(); }
            await LoadPreferencesAsync();
            MotionService.Enabled = AnimationsEnabled;
            _services.KeepAwake.Enabled = PreventSleep;
            App.Window.SetTheme(ThemeIndex);
            if (App.Window.Content is FrameworkElement root) await TV.Controls.AppTypography.RestoreAsync(root);
            App.Window.SetMinimizeToTray(MinimizeToTray);
            App.Window.SetCloseBehavior((WindowCloseBehavior)CloseBehaviorIndex);
            App.Window.ViewModel.Vod.UseRecommendationSource(RecommendationSourceIndex == 1);
            await RefreshStorageAsync();
            StatusMessage = "播放、画质、界面、网络偏好与分集跳过时间已恢复默认；片源、自建影视库、历史、收藏、下载与登录凭据均已保留";
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"重置自定义设置失败: {ex.GetType().Name}");
            StatusMessage = "恢复默认设置失败：" + ex.Message;
            try { await LoadPreferencesAsync(); }
            catch (Exception reload) { Diagnostics.Log($"重新读取设置失败: {reload.GetType().Name}"); }
        }
        finally { IsCleaning = false; }
    }

    [RelayCommand]
    private async Task ScanCleanupAsync()
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            var categories = await _services.Cleanup.ScanAsync(CancellationToken.None);
            CleanupCategories.Clear();
            foreach (var category in categories) CleanupCategories.Add(category);
            HasCleanupResults = CleanupCategories.Count > 0;
            var totalBytes = CleanupCategories.Sum(category => category.Bytes);
            var safeBytes = CleanupCategories.Where(category => category.IsSafe).Sum(category => category.Bytes);
            CleanupSummary = $"共扫描到 {FormatSize(totalBytes)}（其中安全可清理项 {FormatSize(safeBytes)}）；高风险项目默认不勾选。";
        }
        catch (Exception ex) { CleanupSummary = "扫描失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    [RelayCommand]
    private void SelectSafeCleanupCategories()
    {
        foreach (var category in CleanupCategories) category.Selected = category.IsSafe;
    }

    [RelayCommand]
    private void ClearCleanupSelection()
    {
        foreach (var category in CleanupCategories) category.Selected = false;
    }

    [RelayCommand]
    private async Task CleanSelectedAsync()
    {
        if (IsCleaning) return;
        var selected = CleanupCategories.Where(category => category.Selected).Select(category => category.Id).ToArray();
        if (selected.Length == 0) { StatusMessage = "请先勾选要清理的项目"; return; }
        IsCleaning = true;
        try
        {
            if (selected.Contains(CleanupService.Images)) _services.Images.ClearMemory();
            if (selected.Contains(CleanupService.Metadata)) _services.Cloud.ClearShareCache();
            var result = await _services.Cleanup.CleanAsync(selected, new Progress<string>(value => StatusMessage = value), CancellationToken.None);
            StatusMessage = result.Summary;
            IsCleaning = false;
            await ScanCleanupAsync();
            await RefreshStorageAsync();
        }
        catch (Exception ex) { StatusMessage = "清理失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    [RelayCommand]
    private async Task QuickCleanSafeCachesAsync()
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            _services.Images.ClearMemory();
            _services.Cloud.ClearShareCache();
            var result = await _services.Cleanup.CleanSafeCachesAsync(new Progress<string>(value => StatusMessage = value), CancellationToken.None);
            StatusMessage = "安全清理完成：" + result.Summary;
            await RefreshStorageAsync();
            if (HasCleanupResults)
            {
                IsCleaning = false;
                await ScanCleanupAsync();
            }
        }
        catch (Exception ex) { StatusMessage = "一键安全清理失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    private async Task RunCleanupOperationAsync(string failurePrefix, Func<Task<string>> action)
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            StatusMessage = await action();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"{failurePrefix}: {ex.GetType().Name} {ex.Message}");
            StatusMessage = $"{failurePrefix}：{ex.Message}";
        }
        finally
        {
            IsCleaning = false;
        }
    }

    [RelayCommand]
    private Task ClearCachesAsync() => RunCleanupOperationAsync("清理缓存失败", async () =>
    {
        _services.Images.ClearMemory();
        await _services.Database.ClearTableAsync("metadata");
        await _services.Database.DeleteSettingsByPrefixAsync("cloud.saved.");
        _services.Cloud.ClearShareCache();
        await _services.Cleanup.CleanAsync([CleanupService.Images, CleanupService.VideoCache, CleanupService.Danmaku, CleanupService.Subtitles, CleanupService.AppTemporary], null, CancellationToken.None);
        await _services.Database.CompactDatabaseAsync();
        await RefreshStorageAsync();
        return "视频缓存、图片、元数据、弹幕、字幕与临时缓存已全部清理";
    });

    [RelayCommand]
    private Task ClearVideoCacheAsync() => RunCleanupOperationAsync("清理视频缓存失败", async () =>
    {
        var result = await _services.Cleanup.CleanAsync([CleanupService.VideoCache], null, CancellationToken.None);
        await RefreshStorageAsync();
        return "视频缓存已清除：" + result.Summary;
    });

    [RelayCommand]
    private Task ClearImagesAsync() => RunCleanupOperationAsync("清理图片缓存失败", async () =>
    {
        await _services.Images.ClearAsync();
        await RefreshStorageAsync();
        return "图片缓存已清除";
    });

    [RelayCommand]
    private Task ClearMetadataAsync() => RunCleanupOperationAsync("清理元数据缓存失败", async () =>
    {
        await _services.Database.ClearTableAsync("metadata");
        await _services.Database.DeleteSettingsByPrefixAsync("cloud.saved.");
        _services.Cloud.ClearShareCache();
        await _services.Database.CompactDatabaseAsync();
        await RefreshStorageAsync();
        return "元数据与网盘转存索引缓存已清除";
    });

    [RelayCommand]
    private Task ClearLogsAndUpdatesAsync() => RunCleanupOperationAsync("清理日志与更新包失败", async () =>
    {
        var result = await _services.Cleanup.CleanAsync([CleanupService.Updates, CleanupService.Logs, CleanupService.AppTemporary], null, CancellationToken.None);
        await RefreshStorageAsync();
        return "日志与更新包缓存清理完成：" + result.Summary;
    });

    [RelayCommand]
    private Task ClearHistoryAsync() => RunCleanupOperationAsync("清除播放记录失败", async () =>
    {
        await _services.Database.ClearTableAsync("history");
        await _services.Database.CompactDatabaseAsync();
        await RefreshStorageAsync();
        return "播放记录已清除";
    });

    [RelayCommand]
    private Task ClearFavoritesAsync() => RunCleanupOperationAsync("清除收藏失败", async () =>
    {
        await _services.Database.ClearTableAsync("favorites");
        await _services.Database.CompactDatabaseAsync();
        await RefreshStorageAsync();
        return "收藏已清除";
    });

    [RelayCommand]
    private Task ClearSearchHistoryAsync() => RunCleanupOperationAsync("清除搜索历史失败", async () =>
    {
        await _services.Database.DeleteSettingAsync("search.history");
        App.Window.ViewModel.Search.RecentSearches.Clear();
        App.Window.ViewModel.Search.HasHistory = false;
        await RefreshStorageAsync();
        return "搜索历史已清除";
    });

    [RelayCommand]
    private Task ClearSkipTimingsAsync() => RunCleanupOperationAsync("清除分集跳过记录失败", async () =>
    {
        var count = await _services.Database.DeleteSettingsByPrefixAsync("playback.timing.") +
            await _services.Database.DeleteSettingsByPrefixAsync("timing.show.");
        await RefreshStorageAsync();
        return count > 0 ? $"已清除 {count} 条分集片头片尾跳过记录" : "当前没有分集跳过记录";
    });

    [RelayCommand]
    private Task ClearLocalLibraryIndexAsync() => RunCleanupOperationAsync("清除本地媒体库索引失败", async () =>
    {
        await _services.LocalMedia.ClearIndexAsync();
        await _services.Database.CompactDatabaseAsync();
        await RefreshStorageAsync();
        return "本地媒体库索引与监视列表已清除（磁盘上的原始视频文件未受影响）";
    });

    [RelayCommand]
    private Task ClearMediaServersAsync() => RunCleanupOperationAsync("清除自建影视库失败", async () =>
    {
        await _services.MediaServers.ClearAllAsync();
        await RefreshStorageAsync();
        return "自建影视库配置与对应加密凭据已清除";
    });

    [RelayCommand]
    private Task ClearDownloadRecordsAsync() => RunCleanupOperationAsync("清空下载记录失败", async () =>
    {
        await _services.Database.ClearTableAsync("downloads");
        await RefreshStorageAsync();
        return "下载记录列表已清空（磁盘上已下载的视频文件已保留）";
    });

    [RelayCommand]
    private async Task CompactDatabaseAsync()
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            var (before, after) = await _services.Database.CompactDatabaseAsync();
            await RefreshStorageAsync();
            var saved = Math.Max(0, before - after);
            StatusMessage = saved > 0
                ? $"数据库压缩优化完成：{FormatSize(before)} → {FormatSize(after)}（释放 {FormatSize(saved)}）"
                : $"数据库已处于紧凑状态（当前 {FormatSize(after)}）";
        }
        catch (Exception ex) { StatusMessage = "数据库压缩失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    public async Task ExportDiagnosticBundleAsync(string destinationPath)
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            await FlushAsync();
            var result = await DiagnosticBundleService.ExportAsync(_services, destinationPath);
            StatusMessage = $"已导出诊断包：{Path.GetFileName(result.OutputPath)}（{result.FileCount} 个文件 · {FormatSize(result.TotalBytes)} · 已自动脱敏全部凭据与 Cookie）";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{result.OutputPath}\"")
                {
                    UseShellExecute = true
                });
            }
            catch { }
        }
        catch (Exception ex) { StatusMessage = "导出诊断包失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    public async Task ExportUserDataBackupAsync(string destinationPath)
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            await FlushAsync();
            var summary = await _services.Database.ExportUserDataBackupAsync(destinationPath);
            StatusMessage = $"已导出备份（{summary.SettingsCount} 项配置 · {summary.HistoryCount} 条历史 · {summary.FavoritesCount} 条收藏；所有敏感凭据已自动排除）";
        }
        catch (Exception ex) { StatusMessage = "导出备份失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    public async Task ImportUserDataBackupAsync(string sourcePath)
    {
        if (IsCleaning) return;
        IsCleaning = true;
        try
        {
            await FlushAsync();
            var summary = await _services.Database.ImportUserDataBackupAsync(sourcePath);
            await _services.Config.InvalidateImportsCacheAsync();
            await LoadImportsAsync();
            await LoadPreferencesAsync();
            MotionService.Enabled = AnimationsEnabled;
            _services.KeepAwake.Enabled = PreventSleep;
            App.Window.SetTheme(ThemeIndex);
            if (App.Window.Content is FrameworkElement root) await TV.Controls.AppTypography.RestoreAsync(root);
            App.Window.SetMinimizeToTray(MinimizeToTray);
            App.Window.SetCloseBehavior((WindowCloseBehavior)CloseBehaviorIndex);
            App.Window.ViewModel.Vod.UseRecommendationSource(RecommendationSourceIndex == 1);
            await RefreshStorageAsync();
            StatusMessage = $"已恢复备份（{summary.SettingsCount} 项配置 · {summary.HistoryCount} 条历史 · {summary.FavoritesCount} 条收藏）";
        }
        catch (Exception ex) { StatusMessage = "导入备份失败：" + ex.Message; }
        finally { IsCleaning = false; }
    }

    partial void OnDoubanEnabledChanged(bool value) => Save("douban.enabled", value);
    partial void OnRecommendationSourceIndexChanged(int value)
    {
        if (!_loaded || value is not (0 or 1)) return;
        App.Window.ViewModel.Vod.UseRecommendationSource(value == 1);
        _ = SaveRecommendationSourceAsync(value);
    }

    private async Task SaveRecommendationSourceAsync(int value)
    {
        try
        {
            await _services.Database.SetSettingAsync("vod.recommendations", value == 1 ? "1" : "0");
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"推荐来源保存失败: {ex.Message}");
            StatusMessage = "推荐来源保存失败";
        }
    }
    partial void OnHardwareDecodingChanged(bool value) => Save("playback.hardware", value);
    partial void OnAudioOutputIndexChanged(int value)
    {
        var normalized = Math.Clamp(value, 0, 1);
        Save("playback.audioOutput", normalized);
        if (_services.HasPlayer) _services.Player.AudioOutputMode = normalized;
    }
    partial void OnPreventSleepChanged(bool value)
    {
        Save(PlaybackKeepAwakeService.SettingKey, value);
        _services.KeepAwake.Enabled = value;
    }
    partial void OnAutoNextChanged(bool value) => Save("playback.autoNext", value);
    partial void OnResumePlaybackChanged(bool value) => Save("playback.resume", value);
    partial void OnAutoRefreshSourcesChanged(bool value) => Save("source.autoRefresh", value);

    partial void OnDanmakuOrderIndexChanged(int value)
    {
        if (_settingDanmakuOrder) return;
        if (value >= 0 && value < DanmakuSourceOrder.Presets.Length)
            Save(DanmakuSourceOrder.SettingKey, DanmakuSourceOrder.Presets[value].Order);
    }

    partial void OnDanmakuSourceTencentChanged(bool value) => PersistAggregateSource("tencent", value);
    partial void OnDanmakuSourceIqiyiChanged(bool value) => PersistAggregateSource("iqiyi", value);
    partial void OnDanmakuSourceAiyifanChanged(bool value) => PersistAggregateSource("aiyifan", value);
    partial void OnDanmakuSourceRenrenChanged(bool value) => PersistAggregateSource("renren", value);

    private void PersistAggregateSource(string sourceId, bool enabled)
    {
        if (_settingAggregateSources || !_loaded) return;
        UpdateAggregateSourceSummary();
        Save("dm.provider."+sourceId,enabled);
    }
    partial void OnAllowExternalExecutablesChanged(bool value) => Save(ExternalSpiderPolicy.SettingKey, value);
    partial void OnAutoCheckUpdatesChanged(bool value) => Save("updates.autoCheck", value);
    partial void OnNetworkCacheChanged(int value) => Save("playback.networkCache", Math.Clamp(value, 800, 12000));
    partial void OnLiveCacheChanged(int value) => Save("playback.liveCache", Math.Clamp(value, 500, 8000));
    partial void OnAdaptiveQualityChanged(bool value) => Save(PlaybackFeatures.AdaptiveQualityKey, value);
    partial void OnNativeAdvancedColorChanged(bool value) => Save(PlaybackFeatures.NativeAdvancedColorKey, value);
    partial void OnColorRestorationChanged(bool value) => Save(PlaybackFeatures.ColorRestorationKey, value);
    partial void OnClarityEnhancementChanged(bool value) => Save(PlaybackFeatures.ClarityEnhancementKey, value);
    partial void OnSmartPrefetchChanged(bool value) => Save(PlaybackFeatures.SmartPrefetchKey, value);
    partial void OnCleanHlsChanged(bool value) => Save(HlsPlaylistCleaner.SettingKey, value);
    partial void OnDefaultVolumeChanged(int value) => Save("playback.volume", Math.Clamp(value, 0, 100));
    partial void OnDefaultQualityIndexChanged(int value) => Save("playback.defaultQuality", Math.Clamp(value, 0, 4));
    partial void OnAutoSwitchLineChanged(bool value) => Save("playback.autoSwitchLine", value);
    partial void OnSearchConcurrencyChanged(int value) => Save("search.concurrency", Math.Clamp(value, 1, 36));
    partial void OnCloudAccelerationChanged(bool value) => Save("playback.cloudAcceleration", value);
    partial void OnCloudThreadsChanged(int value) => Save("playback.cloudThreads", Math.Clamp(value, 1, 6));
    partial void OnCloudChunkMbChanged(int value) => Save("playback.cloudChunkMb", Math.Clamp(value, 1, 8));

    partial void OnAnimationsEnabledChanged(bool value)
    {
        Save("ui.animations", value);
        MotionService.Enabled = value;
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        if (!_loaded) return;
        App.Window.SetMinimizeToTray(value);
        Save("ui.minimizeToTray", value);
    }

    partial void OnCloseBehaviorIndexChanged(int value)
    {
        if (_loaded && !_settingCloseBehavior && Enum.IsDefined((WindowCloseBehavior)value))
            _ = SaveCloseBehaviorAsync((WindowCloseBehavior)value);
    }

    internal async Task SaveCloseBehaviorAsync(WindowCloseBehavior behavior)
    {
        try
        {
            await _services.Database.SetSettingAsync("ui.closeBehavior", ((int)behavior).ToString(System.Globalization.CultureInfo.InvariantCulture));
            App.Window.SetCloseBehavior(behavior);
            _settingCloseBehavior = true;
            CloseBehaviorIndex = (int)behavior;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"关闭偏好保存失败: {ex.Message}");
            StatusMessage = "关闭偏好保存失败";
        }
        finally { _settingCloseBehavior = false; }
    }

    partial void OnDnsIndexChanged(int value) => Save("network.dns", Math.Clamp(value, 0, 5));
    partial void OnDownloadFolderChanged(string value) => Save("downloads.defaultFolder", value.Trim());

    partial void OnThemeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(FollowsSystemTheme));
        Save("ui.theme",value);
        if (_loaded) ApplyPalette();
    }

    internal void ApplyPalette() => App.Window.SetTheme(ThemeIndex,SystemLightIndex==1,SystemDarkIndex==1);
    partial void OnSystemLightIndexChanged(int value)
    {
        Save("theme.light",value==1 ? "summerLight" : "classicLight");
        if (_loaded && FollowsSystemTheme) ApplyPalette();
    }
    partial void OnSystemDarkIndexChanged(int value)
    {
        Save("theme.dark",value==1 ? "summerNight" : "classicDark");
        if (_loaded && FollowsSystemTheme) ApplyPalette();
    }
    partial void OnTranscriptionLanguageIndexChanged(int value) =>
        Save(AiSubtitleModels.SettingSourceLanguage,TranscriptionCodes[Math.Clamp(value,0,TranscriptionCodes.Length-1)]);
    partial void OnSeparatePlaybackChanged(bool value) => Save("playback.separatePage",value);

    private async Task<bool> Bool(string key, bool fallback) => await _services.Database.GetSettingAsync(key) is not { } value ? fallback : value != "false";
    private async Task<int> Int(string key, int fallback) => int.TryParse(await _services.Database.GetSettingAsync(key),
        System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
    private void Save(string key, object value)
    {
        if (!_loaded) return;
        _pendingWrites[key] = value is bool flag ? (flag ? "true" : "false") : value is IFormattable formattable
            ? formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : value.ToString()!;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    internal Task FlushAsync()
    {
        _saveTimer.Stop();
        return FlushPendingWritesAsync();
    }

    private async Task FlushPendingWritesAsync()
    {
        await _settingsWriteGate.WaitAsync();
        try
        {
            while (_pendingWrites.Count > 0)
            {
                var writes=_pendingWrites.Select(pair=>(pair.Key,pair.Value)).ToArray();
                try { await _services.Database.SetSettingsAsync(writes,CancellationToken.None); }
                catch (Exception ex)
                {
                    Diagnostics.Log($"设置保存失败: {ex.GetType().Name}");
                    StatusMessage=$"设置保存失败：{ex.Message}";
                    return;
                }
                // Keep values visible while a write is in flight. A new edit
                // to the same control owns the next transaction.
                foreach (var (key,value) in writes)
                    if (_pendingWrites.GetValueOrDefault(key)==value) _pendingWrites.Remove(key);
            }
        }
        catch (Exception ex) { Diagnostics.Log($"设置写入队列失败: {ex.GetType().Name}"); }
        finally { _settingsWriteGate.Release(); }
    }
}
