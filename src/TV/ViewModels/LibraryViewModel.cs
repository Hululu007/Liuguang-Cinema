using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Library;

namespace TV.ViewModels;

public sealed partial class LibraryViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Action<PlaybackRequest> _play;
    private readonly Action<VodItem> _openDetail;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private int _disposed;
    private int _mediaServerOffset;
    private CancellationTokenSource? _mediaServerCts;
    private CancellationTokenSource? _mediaServerSearchDebounce;
    private bool _suppressMediaServerSelection;
    private string? _mediaServerParentPath;
    private List<HistoryEntry> _history = [];
    private List<FavoriteEntry> _favorites = [];
    private List<DownloadEntry> _downloads = [];
    private List<LocalMediaEntry> _localFiles = [];

    public LibraryViewModel(AppServices services, Action<PlaybackRequest> play, Action<VodItem> openDetail)
    {
        _services = services;
        _play = play;
        _openDetail = openDetail;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _services.LocalMedia.Changed += OnLocalMediaChanged;
        _services.MediaServers.ServersChanged += OnMediaServersChanged;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _services.LocalMedia.Changed -= OnLocalMediaChanged;
        _services.MediaServers.ServersChanged -= OnMediaServersChanged;
        try { _mediaServerCts?.Cancel(); _mediaServerCts?.Dispose(); } catch (ObjectDisposedException) { }
        try { _mediaServerSearchDebounce?.Cancel(); _mediaServerSearchDebounce?.Dispose(); } catch (ObjectDisposedException) { }
        // Keep _loadGate alive so in-flight RefreshLocalFilesAsync unwinds without ObjectDisposedException.
    }

    private void OnMediaServersChanged(object? sender, EventArgs e) =>
        _dispatcher.TryEnqueue(() => { if (Volatile.Read(ref _disposed) == 0) _ = ReloadMediaServersAsync(); });

    private void OnLocalMediaChanged(object? sender, EventArgs e) =>
        _dispatcher.TryEnqueue(() => { if (Volatile.Read(ref _disposed) == 0) _ = RefreshLocalFilesAsync(); });

    private async Task RefreshLocalFilesAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _loadGate.WaitAsync();
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _localFiles = await _services.LocalMedia.GetFilesAsync();
            ApplySearch();
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = "本地媒体自动更新失败：" + ex.Message; }
        finally { _loadGate.Release(); }
    }

    public ObservableCollection<HistoryEntry> History { get; } = [];
    public bool HasHistory => History.Count > 0;
    public ObservableCollection<FavoriteEntry> Favorites { get; } = [];
    public ObservableCollection<DownloadEntry> Downloads { get; } = [];
    public ObservableCollection<LocalMediaEntry> LocalFiles { get; } = [];
    public ObservableCollection<string> LocalFolders { get; } = [];
    public ObservableCollection<MediaServerConfig> MediaServers { get; } = [];
    public ObservableCollection<MediaServerView> MediaServerViews { get; } = [];
    public ObservableCollection<MediaServerItem> MediaServerItems { get; } = [];
    [ObservableProperty] private MediaServerConfig? _selectedMediaServer;
    [ObservableProperty] private MediaServerView? _selectedMediaServerView;
    [ObservableProperty] private string _mediaServerCurrentPath = string.Empty;
    [ObservableProperty] private string _mediaServerSummary = string.Empty;
    [ObservableProperty] private string _emptyMediaServer = string.Empty;
    [ObservableProperty] private bool _isMediaServerLoading;
    [ObservableProperty] private bool _hasMoreMediaServerItems;
    [ObservableProperty] private bool _canGoUpMediaServer;
    [ObservableProperty] private bool _mediaServerNeedsReauth;
    public bool HasMediaServers => MediaServers.Count > 0;
    public bool HasSelectedMediaServer => SelectedMediaServer is not null;
    public bool IsSelectedServerEmbyFamily => SelectedMediaServer?.Kind is MediaServerKind.Emby or MediaServerKind.Jellyfin;
    public bool IsSelectedServerFolderBased => SelectedMediaServer?.Kind is MediaServerKind.WebDav or MediaServerKind.Nas;
    public bool IsSelectedServerNas => SelectedMediaServer?.Kind == MediaServerKind.Nas;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _emptyHistory = string.Empty;
    [ObservableProperty] private string _emptyLocal = string.Empty;
    [ObservableProperty] private bool _isLocalBusy;
    /// <summary>分段控件可见性：继续观看 / 收藏 / 下载 / 本地媒体 / 自建影视库。</summary>
    private string? _serverQuery;
    public string VisibleCount
    {
        get
        {
            var count = SelectedTab switch
            {
                0 => History.Count, 1 => Favorites.Count, 2 => Downloads.Count, 3 => LocalFiles.Count, _ => 0
            };
            return count > 0 ? $"{count} 项" : "";
        }
    }

    public bool IsHistoryTab => SelectedTab == 0;
    public bool IsFavoritesTab => SelectedTab == 1;
    public bool IsDownloadsTab => SelectedTab == 2;
    public bool IsLocalTab => SelectedTab == 3;
    public bool IsMediaServerTab => SelectedTab == 4;
    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsHistoryTab));
        OnPropertyChanged(nameof(IsFavoritesTab));
        OnPropertyChanged(nameof(IsDownloadsTab));
        OnPropertyChanged(nameof(IsLocalTab));
        OnPropertyChanged(nameof(IsMediaServerTab));
        OnPropertyChanged(nameof(VisibleCount));
        if (value != 4)
        {
            _mediaServerSearchDebounce?.Cancel();
            return;
        }
        if (SelectedMediaServer is not { } server || IsMediaServerLoading) return;
        if (MediaServerItems.Count == 0) _ = OpenServerAsync(server);
        else if (_serverQuery != SearchQuery) _ = RefreshMediaServerAsync();
    }

    partial void OnSelectedMediaServerChanged(MediaServerConfig? value)
    {
        OnPropertyChanged(nameof(HasSelectedMediaServer));
        OnPropertyChanged(nameof(IsSelectedServerEmbyFamily));
        OnPropertyChanged(nameof(IsSelectedServerFolderBased));
        OnPropertyChanged(nameof(IsSelectedServerNas));
        if (_suppressMediaServerSelection) return;
        if (value is not null) _ = OpenServerAsync(value);
        else ClearMediaServerBrowseState();
    }

    partial void OnSelectedMediaServerViewChanged(MediaServerView? value)
    {
        if (_suppressMediaServerSelection || SelectedMediaServer is null || !IsSelectedServerEmbyFamily) return;
        _ = BrowseMediaServerAsync(SelectedMediaServer, value?.Id ?? string.Empty, reset: true);
    }

    [ObservableProperty] private string _emptyFavorites = string.Empty;
    [ObservableProperty] private string _emptyDownloads = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError)), NotifyPropertyChangedFor(nameof(HasSuccess))] private string _statusMessage = string.Empty;
    private bool _statusIsError;
    public bool HasError => _statusIsError && !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasSuccess => !_statusIsError && !string.IsNullOrWhiteSpace(StatusMessage);

    internal void ReportError(string message)
    {
        _statusIsError = true;
        StatusMessage = message;
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        await _loadGate.WaitAsync();
        try
        {
            var database = _services.Database;
            var historyTask = database.GetHistoryAsync();
            var favoritesTask = database.GetFavoritesAsync();
            var downloadsTask = database.GetDownloadsAsync();
            var localInitTask = _services.LocalMedia.InitializeAsync();
            await Task.WhenAll(historyTask, favoritesTask, downloadsTask, localInitTask);
            var history = await historyTask;
            var favorites = await favoritesTask;
            var downloads = await downloadsTask;
            var localFilesTask = _services.LocalMedia.GetFilesAsync();
            var foldersTask = _services.LocalMedia.GetFoldersAsync();
            await Task.WhenAll(localFilesTask, foldersTask);
            _localFiles = await localFilesTask;
            var folders = await foldersTask;
            var servers = await _services.MediaServers.GetServersAsync();
            LocalFolders.Clear();
            foreach (var folder in folders) LocalFolders.Add(folder);
            if (Volatile.Read(ref _disposed) != 0) return;
            SyncMediaServersList(servers);
            if (IsMediaServerTab && SelectedMediaServer is { } server && !IsMediaServerLoading && _serverQuery is null)
                _ = OpenServerAsync(server);
            _history = history;
            _favorites = favorites;
            _downloads = downloads;
            ApplySearch();
            _statusIsError = false;
            StatusMessage = string.Empty;
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
        finally { _loadGate.Release(); }
    }

    partial void OnSearchQueryChanged(string value)
    {
        ApplySearch();
        if (IsMediaServerTab && SelectedMediaServer is { } server)
        {
            // A pending page from the old query cannot append during the debounce interval.
            HasMoreMediaServerItems = false;
            _mediaServerCts?.Cancel();
            _mediaServerSearchDebounce?.Cancel();
            _mediaServerSearchDebounce?.Dispose();
            var cts = new CancellationTokenSource();
            _mediaServerSearchDebounce = cts;
            _ = DebounceMediaServerSearchAsync(server, cts.Token);
        }
    }

    [ObservableProperty] private int _localMediaFilter;
    partial void OnLocalMediaFilterChanged(int value) => ApplySearch();

    private void ApplySearch()
    {
        var terms = SearchQuery.Split((char[]?)null, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        ReplaceItems(History, _history.Where(item => Matches(item.Title, item.Subtitle, terms)));
        OnPropertyChanged(nameof(HasHistory));
        ReplaceItems(Favorites, _favorites.Where(item => Matches(item.Title, item.Subtitle, terms)));
        ReplaceItems(Downloads, _downloads.Where(item => Matches(item.Title, item.Episode, terms)));
        ReplaceItems(LocalFiles, _localFiles.Where(item =>
            (LocalMediaFilter is not (1 or 2) || item.IsMusic == (LocalMediaFilter == 2)) && Matches(item.Title, item.Path, terms)));
        EmptyLocal = EmptyLabel(LocalFiles.Count, terms.Length, LocalMediaFilter switch
        {
            1 => "暂无本地视频", 2 => "暂无本地音乐", _ => "尚未导入本地媒体"
        });
        EmptyHistory = EmptyLabel(History.Count, terms.Length, "暂无播放记录");
        EmptyFavorites = EmptyLabel(Favorites.Count, terms.Length, "暂无收藏");
        EmptyDownloads = EmptyLabel(Downloads.Count, terms.Length, "暂无下载");
        OnPropertyChanged(nameof(VisibleCount));
    }

    private static bool Matches(string title, string subtitle, string[] terms) =>
        terms.All(term => title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
                          subtitle.Contains(term, StringComparison.CurrentCultureIgnoreCase));

    private static string EmptyLabel(int count, int terms, string empty) =>
        count > 0 ? string.Empty : terms == 0 ? empty : "没有匹配项";

    private static void ReplaceItems<T>(ObservableCollection<T> target, IEnumerable<T> items) where T : class =>
        PageWindow.Reconcile(target, items.ToArray());

    [RelayCommand]
    private void OpenHistory(HistoryEntry? entry)
    {
        if (entry is null) return;
        try
        {
            if (entry.CreateResumeRequest() is { } request) _play(request);
            else ReportError("播放记录不完整，请从片源重新打开。");
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = "无法恢复播放记录：" + ex.Message; }
    }

    internal async Task<IReadOnlyList<WatchedEpisode>> GetWatchedEpisodesAsync(HistoryEntry entry)
    {
        try { return await _services.Database.GetWatchedEpisodesAsync(entry); }
        catch (Exception ex) { ReportError(ex.Message); return []; }
    }

    internal void OpenWatchedEpisode(HistoryEntry series, WatchedEpisode episode)
    {
        try
        {
            if (series.ReadRequest() is { } request && episode.CreateResumeRequest(request) is { } saved)
                _play(saved);
            else
                ReportError("当前来源列表中找不到这一集。可重新打开节目详情查看可用剧集。");
        }
        catch (Exception ex) { ReportError("无法恢复该集的播放记录：" + ex.Message); }
    }

    [RelayCommand]
    private async Task DeleteHistoryAsync(HistoryEntry? entry)
    {
        if (entry is not null) await DeleteHistoryEntriesAsync([entry]);
    }

    internal async Task<bool> DeleteHistoryEntriesAsync(IEnumerable<HistoryEntry> entries)
    {
        var ids = entries.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return false;
        await _loadGate.WaitAsync();
        try
        {
            await _services.Database.DeleteHistoryAsync(ids);
            _history.RemoveAll(item => ids.Contains(item.Id));
            ApplySearch();
            _statusIsError = false;
            StatusMessage = $"已删除 {ids.Count} 条观看记录。";
            return true;
        }
        catch (Exception ex) { ReportError(ex.Message); return false; }
        finally { _loadGate.Release(); }
    }

    internal void OpenHistoryDetail(HistoryEntry entry)
    {
        try
        {
            if (entry.ReadRequest() is not { Kind: PlaybackKind.Vod } request) return;
            if (request.SiteKey == "local" && entry.LocalMediaPath is { } path)
            {
                OpenLocalDetail(path, entry.Title, entry.Picture);
                return;
            }
            var item = request.Item?.Copy() ?? new VodItem
            {
                Id = request.VodId, SiteKey = request.SiteKey, Name = entry.Title, Picture = entry.Picture,
                PlayFrom = string.Join("$$$", request.Lines.Select(line => line.Name)),
                PlayUrl = string.Join("$$$", request.Lines.Select(line => string.Join('#', line.Episodes.Select(episode => $"{episode.Name}${episode.Url}"))))
            };
            if (!string.IsNullOrWhiteSpace(item.Id)) _openDetail(item);
        }
        catch (Exception ex) { ReportError("无法打开观看记录详情。" + ex.Message); }
    }

    internal void OpenLocalDetail(string path, string title, string? picture = null)
    {
        if (!File.Exists(path) || !LocalMediaService.IsSupportedMedia(path))
        {
            ReportError("本地文件已移动、删除或格式不受支持。");
            return;
        }
        _openDetail(new VodItem { Id = path, SiteKey = "local", SiteName = "本地媒体", Name = title, Picture = picture ?? "" });
    }

    [RelayCommand]
    private void OpenFavorite(FavoriteEntry? entry)
    {
        if (entry is null) return;
        try
        {
            if (entry.Kind == "Live")
            {
                var channel = System.Text.Json.JsonSerializer.Deserialize<LiveChannel>(entry.DataJson, JsonUtil.Options);
                if (channel is not null) _play(new PlaybackRequest { Kind = PlaybackKind.Live, Title = channel.Name, Subtitle = channel.Group, Url = channel.Url, Picture = channel.Logo, Channel = channel, Headers = channel.Headers });
            }
            else
            {
                var item = System.Text.Json.JsonSerializer.Deserialize<VodItem>(entry.DataJson, JsonUtil.Options);
                if (item is not null) _openDetail(item);
            }
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = "无法打开收藏：" + ex.Message; }
    }

    [RelayCommand]
    private void OpenDownload(DownloadEntry? entry)
    {
        if (entry is not null) OpenLocal(entry.FilePath, entry.Title, entry.Episode);
    }

    [RelayCommand]
    private async Task RemoveDownloadAsync(DownloadEntry? entry)
    {
        if (entry is null) return;
        try
        {
            await _services.Database.RemoveDownloadAsync(entry);
            _downloads.RemoveAll(item => string.Equals(item.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase));
            ApplySearch();
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private async Task ImportFilesAsync()
    {
        if (IsLocalBusy) return;
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id)
        {
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.VideosLibrary
        };
        foreach (var extension in LocalMediaService.Extensions) picker.FileTypeFilter.Add(extension);
        IsLocalBusy = true;
        try
        {
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;
            var count = await _services.LocalMedia.ImportFilesAsync(files.Select(file => file.Path));
            _localFiles = await _services.LocalMedia.GetFilesAsync();
            SelectedTab = 3;
            ApplySearch();
            _statusIsError = false; StatusMessage = $"已导入 {count} 个本地媒体文件";
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = "导入本地媒体失败：" + ex.Message; }
        finally { IsLocalBusy = false; }
    }

    [RelayCommand]
    private async Task ImportFolderAsync()
    {
        if (IsLocalBusy) return;
        IsLocalBusy = true;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Window.AppWindow.Id);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            StatusMessage = "正在读取本地文件夹…";
            var count = await _services.LocalMedia.AddFolderAsync(folder.Path);
            await LoadAsync();
            SelectedTab = 3;
            _statusIsError = false; StatusMessage = $"已导入文件夹，共 {count} 个视频；新增、删除和修改会自动更新。";
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = "导入文件夹失败：" + ex.Message; }
        finally { IsLocalBusy = false; }
    }

    [RelayCommand]
    private async Task RefreshLocalAsync()
    {
        if (IsLocalBusy) return;
        IsLocalBusy = true;
        try { _statusIsError = false; await _services.LocalMedia.RefreshAsync(); await LoadAsync(); _statusIsError = false; StatusMessage = "本地媒体索引已更新"; }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
        finally { IsLocalBusy = false; }
    }

    [RelayCommand]
    private async Task RemoveLocalFolderAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { await _services.LocalMedia.RemoveFolderAsync(path); await LoadAsync(); StatusMessage = "已停止监视并移除该文件夹的索引，原文件未删除。"; }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private void OpenLocalMedia(LocalMediaEntry? entry)
    {
        if (entry is null) return;
        try { _play(LocalMediaService.CreateRequest(entry.Path)); }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private async Task RemoveLocalMediaAsync(LocalMediaEntry? entry)
    {
        if (entry is null) return;
        try { await _services.LocalMedia.RemoveFileAsync(entry.Path); _localFiles.Remove(entry); ApplySearch(); }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Window.AppWindow.Id)
        {
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.VideosLibrary
        };
        foreach (var extension in LocalMediaService.Extensions.Concat([".m3u8", ".mp3", ".m4a", ".media"]))
            picker.FileTypeFilter.Add(extension);
        try
        {
            var file = await picker.PickSingleFileAsync();
            if (file is not null) OpenLocal(file.Path, Path.GetFileNameWithoutExtension(file.Path), string.Empty);
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
    }

    private void OpenLocal(string path, string title, string subtitle)
    {
        if (!File.Exists(path))
        {
            _statusIsError = true;
            StatusMessage = "本地文件已移动或删除。";
            return;
        }
        if (LocalMediaService.IsSupportedMedia(path))
        {
            _play(LocalMediaService.CreateRequest(path));
            return;
        }
        _play(new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Url = new Uri(path).AbsoluteUri, Title = title,
            SiteKey = "local", VodId = path, Subtitle = subtitle
        });
    }

    [RelayCommand]
    private async Task RemoveFavoriteAsync(FavoriteEntry? entry)
    {
        if (entry is null) return;
        try
        {
            await _services.Database.SetFavoriteAsync(entry.Id, entry.Title, entry.Picture, entry.Kind, entry.Subtitle, entry.DataJson, false);
            _favorites.RemoveAll(item => item.Id == entry.Id);
            ApplySearch();
        }
        catch (Exception ex) { _statusIsError = true; StatusMessage = ex.Message; }
    }

    // -------------------------------------------------------------------------
    // Self-Hosted Media Servers (Emby / Jellyfin / WebDAV / NAS)
    // -------------------------------------------------------------------------

    internal MediaServerService MediaServerService => _services.MediaServers;

    internal async Task ReloadMediaServersAsync(string? selectServerId = null)
    {
        try
        {
            var servers = await _services.MediaServers.GetServersAsync();
            SyncMediaServersList(servers, selectServerId);
            if (SelectedMediaServer is { } active && (selectServerId is not null || IsMediaServerTab))
                await OpenServerAsync(active);
        }
        catch (Exception ex) { ReportError("加载自建影视库配置失败：" + ex.Message); }
    }

    private void SyncMediaServersList(IReadOnlyList<MediaServerConfig> servers, string? preferredId = null)
    {
        var original = SelectedMediaServer;
        var currentId = preferredId ?? original?.Id;
        _suppressMediaServerSelection = true;
        try
        {
            MediaServers.Clear();
            foreach (var s in servers) MediaServers.Add(s);
            OnPropertyChanged(nameof(HasMediaServers));
            SelectedMediaServer = MediaServers.FirstOrDefault(s => string.Equals(s.Id, currentId, StringComparison.OrdinalIgnoreCase))
                ?? MediaServers.FirstOrDefault();
            if (SelectedMediaServer is null || original is null || !original.SameConnection(SelectedMediaServer))
                ClearMediaServerBrowseState();
        }
        finally { _suppressMediaServerSelection = false; }
    }

    private void ClearMediaServerBrowseState()
    {
        _mediaServerCts?.Cancel();
        _mediaServerSearchDebounce?.Cancel();
        _mediaServerOffset = 0;
        _serverQuery = null;
        IsMediaServerLoading = false;
        MediaServerViews.Clear();
        SelectedMediaServerView = null;
        MediaServerItems.Clear();
        MediaServerCurrentPath = string.Empty;
        MediaServerSummary = string.Empty;
        HasMoreMediaServerItems = false;
        CanGoUpMediaServer = false;
        MediaServerNeedsReauth = false;
        _mediaServerParentPath = null;
        EmptyMediaServer = MediaServers.Count == 0
            ? "尚未添加自建影视库"
            : "请选择上方影视库开始浏览";
    }

    private async Task DebounceMediaServerSearchAsync(MediaServerConfig server, CancellationToken token)
    {
        try
        {
            await Task.Delay(320, token);
            if (token.IsCancellationRequested || !IsMediaServerTab || SelectedMediaServer is not { } current ||
                !current.SameConnection(server)) return;
            var path = IsSelectedServerEmbyFamily ? (SelectedMediaServerView?.Id ?? string.Empty) : MediaServerCurrentPath;
            await BrowseMediaServerAsync(server, path, reset: true);
        }
        catch (OperationCanceledException) { }
    }

    internal async Task OpenServerAsync(MediaServerConfig server)
    {
        _mediaServerCts?.Cancel();
        _mediaServerCts?.Dispose();
        var cts = new CancellationTokenSource();
        _mediaServerCts = cts;
        var token = cts.Token;

        IsMediaServerLoading = true;
        MediaServerNeedsReauth = false;
        EmptyMediaServer = string.Empty;
        MediaServerItems.Clear();
        MediaServerViews.Clear();
        MediaServerCurrentPath = string.Empty;
        MediaServerSummary = string.Empty;
        _mediaServerParentPath = null;
        CanGoUpMediaServer = false;
        HasMoreMediaServerItems = false;

        try
        {
            if (server.Kind is MediaServerKind.Emby or MediaServerKind.Jellyfin)
            {
                var views = await _services.MediaServers.GetViewsAsync(server, token);
                token.ThrowIfCancellationRequested();
                _suppressMediaServerSelection = true;
                try
                {
                    MediaServerViews.Clear();
                    MediaServerViews.Add(new MediaServerView(string.Empty, "全部媒体库", string.Empty));
                    foreach (var v in views) MediaServerViews.Add(v);
                    SelectedMediaServerView = MediaServerViews[0];
                }
                finally { _suppressMediaServerSelection = false; }
            }
            await BrowseMediaServerCoreAsync(server, string.Empty, reset: true, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaServerAuthException ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(cts, _mediaServerCts)) return;
            MediaServerNeedsReauth = true;
            EmptyMediaServer = "认证已过期";
            ReportError(ex.Message);
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(cts, _mediaServerCts)) return;
            EmptyMediaServer = "连接失败";
            ReportError($"无法读取 {server.DisplayName}：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_mediaServerCts, cts)) IsMediaServerLoading = false;
        }
    }

    internal async Task BrowseMediaServerAsync(MediaServerConfig server, string pathOrParentId, bool reset)
    {
        _mediaServerCts?.Cancel();
        _mediaServerCts?.Dispose();
        var cts = new CancellationTokenSource();
        _mediaServerCts = cts;
        IsMediaServerLoading = true;
        MediaServerNeedsReauth = false;
        try
        {
            await BrowseMediaServerCoreAsync(server, pathOrParentId, reset, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (MediaServerAuthException ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(cts, _mediaServerCts)) return;
            MediaServerNeedsReauth = true;
            EmptyMediaServer = "认证已过期";
            ReportError(ex.Message);
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(cts, _mediaServerCts)) return;
            if (reset) EmptyMediaServer = "读取失败";
            ReportError($"读取 {server.DisplayName} 失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_mediaServerCts, cts)) IsMediaServerLoading = false;
        }
    }

    private async Task BrowseMediaServerCoreAsync(MediaServerConfig server, string pathOrParentId, bool reset, CancellationToken token)
    {
        var startIndex = reset ? 0 : _mediaServerOffset;
        if (reset) HasMoreMediaServerItems = false;
        var query = SearchQuery;
        if (!reset && _serverQuery != query) return;
        var page = await _services.MediaServers.BrowseAsync(server, pathOrParentId, query, startIndex, 60, token);
        token.ThrowIfCancellationRequested();
        if (SelectedMediaServer is null || !server.SameConnection(SelectedMediaServer)) return;
        _serverQuery = query;
        if (reset) MediaServerItems.Clear();
        var added = PageWindow.NewRows(MediaServerItems, page.Items, item =>
            (item.ServerId, string.IsNullOrEmpty(item.Id) ? item.PathOrUrl : item.Id, item.Title));
        _mediaServerOffset = startIndex + page.Items.Count;
        foreach (var item in added) MediaServerItems.Add(item);
        MediaServerCurrentPath = page.CurrentPath;
        _mediaServerParentPath = page.ParentPath;
        CanGoUpMediaServer = page.ParentPath is not null;
        HasMoreMediaServerItems = page.HasMore && added.Count > 0;
        MediaServerSummary = page.TotalCount > 0
            ? $"共 {page.TotalCount} 项 · 已加载 {MediaServerItems.Count}"
            : string.Empty;
        EmptyMediaServer = MediaServerItems.Count == 0
            ? (string.IsNullOrWhiteSpace(SearchQuery) ? "当前目录暂无可播放媒体" : "没有匹配的媒体项")
            : string.Empty;
        _statusIsError = false;
        if (!string.IsNullOrWhiteSpace(page.Notice)) StatusMessage = page.Notice;
        else if (StatusMessage.StartsWith("无法读取", StringComparison.Ordinal) || StatusMessage.StartsWith("读取 ", StringComparison.Ordinal))
            StatusMessage = string.Empty;
    }

    [RelayCommand]
    private async Task LoadMoreMediaServerItemsAsync()
    {
        if (!IsMediaServerTab || SelectedMediaServer is not { } server || IsMediaServerLoading || !HasMoreMediaServerItems) return;
        var path = IsSelectedServerEmbyFamily ? (SelectedMediaServerView?.Id ?? string.Empty) : MediaServerCurrentPath;
        await BrowseMediaServerAsync(server, path, reset: false);
    }

    [RelayCommand]
    private async Task GoUpMediaServerAsync()
    {
        if (SelectedMediaServer is not { } server || _mediaServerParentPath is null) return;
        await BrowseMediaServerAsync(server, _mediaServerParentPath, reset: true);
    }

    internal async Task RefreshMediaServerAsync()
    {
        if (SelectedMediaServer is not { } server)
        {
            await ReloadMediaServersAsync();
            return;
        }
        var path = IsSelectedServerEmbyFamily ? (SelectedMediaServerView?.Id ?? string.Empty) : MediaServerCurrentPath;
        await BrowseMediaServerAsync(server, path, reset: true);
    }

    internal async Task OpenMediaServerItemAsync(MediaServerItem? item)
    {
        if (item is null || SelectedMediaServer is not { } server || item.ServerId != server.Id) return;
        if (item.IsFolder)
        {
            await BrowseMediaServerAsync(server, item.PathOrUrl, reset: true);
            return;
        }
        _mediaServerSearchDebounce?.Cancel();
        _mediaServerCts?.Cancel();
        _mediaServerCts?.Dispose();
        var cts = _mediaServerCts = new CancellationTokenSource();
        var token = cts.Token;
        try
        {
            IsMediaServerLoading = true;
            if (item.IsSeries && server.Kind is MediaServerKind.Emby or MediaServerKind.Jellyfin)
            {
                var vod = await _services.MediaServers.BuildSeriesVodItemAsync(server, item, token);
                token.ThrowIfCancellationRequested();
                _openDetail(vod);
                return;
            }
            var request = await _services.MediaServers.CreatePlaybackRequestAsync(server, item, token);
            token.ThrowIfCancellationRequested();
            _play(request);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaServerAuthException ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(cts, _mediaServerCts)) return;
            MediaServerNeedsReauth = true;
            ReportError(ex.Message);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ReportError($"无法打开「{item.Title}」：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(cts, _mediaServerCts)) IsMediaServerLoading = false;
        }
    }

    internal async Task ImportCurrentNasFolderToLocalAsync()
    {
        if (SelectedMediaServer is not { Kind: MediaServerKind.Nas } server) return;
        var path = string.IsNullOrWhiteSpace(MediaServerCurrentPath) ? server.Address : MediaServerCurrentPath;
        IsLocalBusy = true;
        try
        {
            _statusIsError = false;
            StatusMessage = $"正在导入 NAS 目录到本机媒体库：{path}…";
            var count = await _services.LocalMedia.AddFolderAsync(path);
            await LoadAsync();
            _statusIsError = false;
            StatusMessage = $"已将 NAS 目录导入本地媒体库（共 {count} 个媒体文件），后续变更将自动同步。";
        }
        catch (Exception ex) { ReportError("导入 NAS 目录失败：" + ex.Message); }
        finally { IsLocalBusy = false; }
    }

    internal async Task RemoveMediaServerAsync(MediaServerConfig? server)
    {
        if (server is null) return;
        try
        {
            await _services.MediaServers.RemoveServerAsync(server.Id);
            await ReloadMediaServersAsync();
            _statusIsError = false;
            StatusMessage = $"已移除自建影视库「{server.DisplayName}」。";
        }
        catch (Exception ex) { ReportError("移除失败：" + ex.Message); }
    }
}
