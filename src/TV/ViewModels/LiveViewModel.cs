using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Live;

namespace TV.ViewModels;

/// <summary>直播单条线路：同一频道的多个播放地址聚合后按线路展示，点击直接播放。</summary>
public sealed class LiveChannelLine
{
    public LiveChannelLine(LiveChannel channel, int index)
    {
        Channel = channel;
        Label = $"线路 {index + 1}";
        Quality = DetectQuality(channel);
        Detail = !string.IsNullOrWhiteSpace(channel.SourceName) ? channel.SourceName :
            Uri.TryCreate(channel.Url, UriKind.Absolute, out var uri) ? uri.Host : "";
    }

    public LiveChannel Channel { get; }
    public string Label { get; }
    public string Quality { get; }
    public string Detail { get; }
    public string Meta => Quality.Length == 0 ? Label : $"{Label} · {Quality}";

    /// <summary>从频道名/地址推断清晰度标签（数据模型没有独立清晰度字段）。</summary>
    private static string DetectQuality(LiveChannel channel)
    {
        var path = Uri.TryCreate(channel.Url, UriKind.Absolute, out var source) ? source.AbsolutePath : "";
        var text = $"{channel.Name} {path}".ToUpperInvariant();
        if (text.Contains("8K")) return "8K";
        if (text.Contains("4K") || text.Contains("UHD")) return "4K";
        if (text.Contains("蓝光")) return "蓝光";
        if (text.Contains("超清") || text.Contains("FHD") || text.Contains("1080")) return "超清";
        if (text.Contains("高清") || text.Contains("HD") || text.Contains("720")) return "高清";
        if (text.Contains("标清") || text.Contains("SD")) return "标清";
        return "";
    }
}

/// <summary>直播频道聚合项：同名频道的全部真实线路合并为一项，避免列表重复。</summary>
public sealed class LiveChannelItem
{
    public LiveChannelItem(int number, string name, string group, string logo, IReadOnlyList<LiveChannelLine> lines)
    {
        Number = number.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        Name = name;
        Group = group;
        Logo = logo;
        Lines = lines;
    }

    public string Number { get; }
    public bool HasLogo => Logo.Length > 0;
    public string Name { get; }
    public string Group { get; }
    public string Logo { get; }
    public IReadOnlyList<LiveChannelLine> Lines { get; }
    public LiveChannelLine Primary => Lines[0];
    public int LineCount => Lines.Count;
    public string CountText => LineCount > 1 ? $"{LineCount} 条线路" : "";
    public string MetaText => string.Join(" · ", new[] { Group, CountText,
        Lines.Select(line => line.Quality).FirstOrDefault(q => q.Length > 0) }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public sealed partial class LiveViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Action<PlaybackRequest> _play;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private bool _active;
    private bool _applyingGroups;
    private string _loadedSource = "";
    private int _favoriteVersion;
    private DateTimeOffset _guideFetched;
    private EpgProgram[] _schedule = [];
    private List<LiveChannelItem> _allGrouped = [];
    private Dictionary<string, List<LiveChannelItem>> _groupedByCategory = new(StringComparer.Ordinal);
    private int _epgVersion;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _epgLoad;
    private bool _changingSources;
    private bool _disposed;

    public LiveViewModel(AppServices services, Action<PlaybackRequest> play)
    {
        _services = services;
        _play = play;
        _services.Config.Changed += OnConfigChanged;
        _services.RepoPacks.Changed += OnConfigChanged;
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed && _active) _ = ReloadAsync();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _epgVersion++;
        _services.Config.Changed -= OnConfigChanged;
        _services.RepoPacks.Changed -= OnConfigChanged;
        var pending = Interlocked.Exchange(ref _load, null);
        if (pending is not null)
        {
            try { pending.Cancel(); pending.Dispose(); } catch (ObjectDisposedException) { }
        }
        var epgPending = Interlocked.Exchange(ref _epgLoad, null);
        if (epgPending is not null)
        {
            try { epgPending.Cancel(); epgPending.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    public IReadOnlyList<string> Groups { get; private set; } = [];

    /// <summary>已按同名频道聚合的频道集合（每项包含多条可点播线路）。</summary>
    [ObservableProperty] private IReadOnlyList<LiveChannelItem> _channels = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsSources), nameof(HasSources))]
    private IReadOnlyList<LiveSource> _availableSources = [];
    [ObservableProperty] private LiveSource? _selectedRepository;
    [ObservableProperty] private string? _selectedGroup;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelectedChannel))] private LiveChannel? _selectedChannel;
    public bool HasSelectedChannel => SelectedChannel is not null;
    [ObservableProperty] private LiveChannelItem? _selectedItem;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(HasQuery))] private string _searchText = string.Empty;
    public bool HasQuery => !string.IsNullOrWhiteSpace(SearchText);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty), nameof(NeedsSources))]
    private bool _isLoading;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(EmptyHint))] private string _statusMessage = "直播源将在打开页面时加载";
    [ObservableProperty] private string _programInfo = "";
    [ObservableProperty] private string _programTime = "";
    [ObservableProperty] private string _nextProgram = "";
    [ObservableProperty] private double _programProgress;
    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private string _favoriteNotice = "";
    [ObservableProperty] private string _directError = "";
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private string _directUrl = string.Empty;
    partial void OnDirectUrlChanged(string value) => DirectError = "";

    /// <summary>当前筛选结果是否含可播放频道（决定频道区显示列表还是空状态）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _hasChannels;

    /// <summary>最近一次加载是否失败（决定空状态文案与重试引导）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyHint), nameof(NeedsSources))]
    private bool _hasError;

    [ObservableProperty] private string _channelsSummary = string.Empty;

    public bool HasSources => AvailableSources.Count > 0;
    public bool NeedsSources => !IsLoading && !HasSources && !HasError;
    public bool IsEmpty => !IsLoading && !HasChannels;
    public string EmptyTitle => HasError ? "直播源加载失败" : HasQuery ? "没有匹配的频道" : "暂无频道";
    public string EmptyHint => HasError ? StatusMessage : "";

    internal Task ActivateAsync()
    {
        _active = true;
        return ReloadAsync();
    }

    internal void Suspend()
    {
        _active = false;
        _load?.Cancel();
        _epgLoad?.Cancel();
        IsLoading = false;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ReloadAsync()
    {
        if (_disposed) return;
        _load?.Cancel();
        _load?.Dispose();
        _load = new CancellationTokenSource();
        var token = _load.Token;
        IsLoading = true;
        FavoriteNotice = "";
        HasError = false;
        StatusMessage = "正在加载直播频道…";
        try
        {
            var config = await _services.Config.LoadAsync(cancellationToken: token);
            token.ThrowIfCancellationRequested();
            var selectedSource = SelectedRepository;
            var mergedSources = new List<LiveSource>(config.Lives.Count);
            var seenLiveUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var live in config.Lives.Concat(_services.RepoPacks.GetSupplementalLives()))
            {
                var key = string.IsNullOrWhiteSpace(live.Url)
                    ? $"{live.Name}|{(live.Channels.ValueKind == System.Text.Json.JsonValueKind.Array ? live.Channels.GetArrayLength() : 0)}"
                    : live.Url.Trim();
                if (seenLiveUrls.Add(key)) mergedSources.Add(live);
            }
            var fresh = mergedSources.ToArray();
            if (!AvailableSources.SequenceEqual(fresh))
            {
                _changingSources = true;
                try
                {
                    AvailableSources = fresh;
                    SelectedRepository = fresh.FirstOrDefault(source => source.Url == selectedSource?.Url && source.Name == selectedSource?.Name)
                        ?? fresh.FirstOrDefault(source => !string.IsNullOrWhiteSpace(source.Url) && source.Url == selectedSource?.Url)
                        ?? fresh.FirstOrDefault();
                    OnPropertyChanged(nameof(EmptyHint));
                }
                finally { _changingSources = false; }
            }
            var sources = SelectedRepository is { } selected ? new[] { selected } : fresh;
            List<LiveChannel> channels = sources.Length > 0 ? await _services.Live.LoadAsync(sources, token) : [];
            token.ThrowIfCancellationRequested();
            var sourceId = sources.Length == 0 ? "" : sources[0].Url + "\n" + sources[0].Name;
            var sameSource = string.Equals(sourceId, _loadedSource, StringComparison.Ordinal);
            var group = sameSource ? SelectedGroup : null;
            var name = sameSource ? SelectedItem?.Name : null;
            BuildGroupedCache(channels);
            _loadedSource = sourceId;
            _applyingGroups = true;
            try
            {
                Groups = ["全部频道", .. _groupedByCategory.Keys.Where(g => g.Length > 0 && g != "全部频道")];
                OnPropertyChanged(nameof(Groups));
                SelectedGroup = group is not null && Groups.Contains(group) ? group : Groups[0];
            }
            finally { _applyingGroups = false; }
            ApplyFilter(name, retainSelection: false);
            if (_epgLoad is { IsCancellationRequested: true } && SelectedChannel is { } restored) OnSelectedChannelChanged(restored);
            StatusMessage = sources.Length == 0 ? "尚未添加直播源" : $"已加载 {_allGrouped.Count} 个频道";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                HasError = true;
                _allGrouped.Clear();
                _groupedByCategory.Clear();
                Groups = [];
                OnPropertyChanged(nameof(Groups));
                SelectedChannel = null;
                Diagnostics.Log("加载直播源失败 " + ex.GetType().Name);
                StatusMessage = ex is OperationCanceledException ? "读取超时" : "请更换直播源或重新加载";
                Channels = [];
                SelectedItem = null;
                HasChannels = false;
                ChannelsSummary = "没有匹配的频道";
            }
        }
        finally { if (!token.IsCancellationRequested) IsLoading = false; }
    }

    partial void OnSelectedRepositoryChanged(LiveSource? value)
    {
        if (_active && !_changingSources && value is not null) _ = ReloadAsync();
    }

    private void BuildGroupedCache(IReadOnlyList<LiveChannel> channels)
    {
        static List<LiveChannelItem> GroupItems(IEnumerable<LiveChannel> source)
        {
            var result = new List<LiveChannelItem>();
            foreach (var grouped in source.GroupBy(ChannelName, StringComparer.CurrentCultureIgnoreCase))
            {
                var lines = grouped
                    .GroupBy(channel => channel.Url, StringComparer.Ordinal)
                    .Select(line => line.First())
                    .Select((channel, index) => new LiveChannelLine(channel, index))
                    .ToList();
                if (lines.Count == 0) continue;
                var first = grouped.First();
                result.Add(new LiveChannelItem(result.Count + 1, grouped.Key, first.Group, first.Logo, lines));
            }
            return result;
        }

        _allGrouped = GroupItems(channels);
        _groupedByCategory = new Dictionary<string, List<LiveChannelItem>>(StringComparer.Ordinal);
        foreach (var cat in channels.GroupBy(c => c.Group, StringComparer.Ordinal))
            _groupedByCategory[cat.Key] = GroupItems(cat);
    }

    private void ApplyFilter(string? name = null, bool retainSelection = true)
    {
        if (_applyingGroups || _disposed) return;
        var selectedName = retainSelection ? SelectedItem?.Name : name;
        var keyword = SearchText.Trim();
        IReadOnlyList<LiveChannelItem> pool = SelectedGroup is null or "全部频道"
            ? _allGrouped
            : (_groupedByCategory.TryGetValue(SelectedGroup, out var catList) ? catList : []);
        // Replace the filtered projection once. Thousands of Add notifications can block IME input.
        var results = keyword.Length == 0 ? pool : pool.Where(item =>
            item.Name.Contains(keyword, StringComparison.CurrentCultureIgnoreCase) ||
            item.Group.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Channels = results;
        SelectedItem = results.FirstOrDefault(item => item.Name.Equals(selectedName, StringComparison.OrdinalIgnoreCase))
            ?? (results.Count == 0 ? null : results[0]);
        HasChannels = results.Count > 0;
        ChannelsSummary = $"{results.Count} 个频道";
    }
    private static string ChannelName(LiveChannel channel) =>
        string.IsNullOrWhiteSpace(channel.Name) ? "未命名频道" : channel.Name.Trim();

    partial void OnSelectedItemChanged(LiveChannelItem? value) => SelectedChannel = value?.Primary.Channel;

    partial void OnSelectedGroupChanged(string? value) => ApplyFilter();
    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSelectedChannelChanged(LiveChannel? value)
    {
        if (_disposed) return;
        _favoriteVersion++;
        FavoriteNotice = "";
        IsFavorite = false;
        _schedule = [];
        ProgramInfo = ProgramTime = NextProgram = "";
        ShowProgress = false;
        var version = ++_epgVersion;
        var prevEpg = Interlocked.Exchange(ref _epgLoad, null);
        if (prevEpg is not null)
        {
            try { prevEpg.Cancel(); prevEpg.Dispose(); } catch (ObjectDisposedException) { }
        }
        if (_active && value is not null)
        {
            var epgCts = new CancellationTokenSource();
            _epgLoad = epgCts;
            _ = UpdateFavoriteAsync(value, _favoriteVersion);
            _ = LoadEpgAsync(value, version, epgCts.Token);
        }
    }

    internal void TickSchedule()
    {
        if (!_active || _disposed || SelectedChannel is not { } channel || string.IsNullOrWhiteSpace(channel.EpgUrl)) return;
        var now = DateTimeOffset.UtcNow;
        if (now - _guideFetched >= TimeSpan.FromMinutes(10) && _epgLoad is { IsCancellationRequested: false } source)
            _ = LoadEpgAsync(channel, _epgVersion, source.Token);
        else if (_schedule.Length > 0) PresentSchedule(now);
    }

    private void PresentSchedule(DateTimeOffset now)
    {
        var current = _schedule.FirstOrDefault(p => p.Start <= now && p.End > now);
        var next = _schedule.FirstOrDefault(p => p.Start > now && p.End > p.Start);
        ProgramInfo = current?.Title ?? (next is null ? "暂无节目单" : "稍后播出");
        ProgramTime = current is null ? "" : $"{current.Start.LocalDateTime:HH:mm} – {current.End.LocalDateTime:HH:mm}";
        ShowProgress = current is not null;
        ProgramProgress = current is null ? 0 : Math.Clamp((now - current.Start) / (current.End - current.Start) * 100, 0, 100);
        NextProgram = next is null ? "" : $"{(next.Start.LocalDateTime.Date != now.LocalDateTime.Date ? "明天 " : "")}{next.Start.LocalDateTime:HH:mm}   {next.Title}";
    }

    private async Task LoadEpgAsync(LiveChannel channel, int version, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(channel.EpgUrl)) return;
        _guideFetched = DateTimeOffset.UtcNow;
        if (_schedule.Length == 0) ProgramInfo = "读取节目单…";
        try
        {
            // Arrow keys can move through many rows before the user settles on a channel.
            await Task.Delay(130, cancellationToken);
            var schedule = await _services.Epg.GetScheduleAsync(channel, cancellationToken);
            if (version != _epgVersion || cancellationToken.IsCancellationRequested) return;
            _schedule = schedule;
            PresentSchedule(DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (version != _epgVersion || cancellationToken.IsCancellationRequested) return;
            Diagnostics.Log("直播节目单暂不可用 " + ex.GetType().Name);
            if (_schedule.Length == 0) ProgramInfo = "节目单暂不可用";
            else PresentSchedule(DateTimeOffset.UtcNow);
        }
    }

    [RelayCommand]
    private void PlayChannel(LiveChannel? channel)
    {
        if (IsLoading) return;
        channel ??= SelectedChannel;
        if (channel is null) return;
        var channelName = ChannelName(channel);
        var alternatives = _allGrouped.FirstOrDefault(item => item.Name.Equals(channelName, StringComparison.OrdinalIgnoreCase))?.Lines;
        _play(new PlaybackRequest
        {
            Kind = PlaybackKind.Live, Title = channel.Name, Subtitle = $"{channel.Group} · 直播",
            Url = channel.Url, Picture = channel.Logo, Channel = channel, Headers = channel.Headers,
            LiveLines = alternatives?.Select(line => line.Channel).ToArray() ?? [channel]
        });
    }

    [RelayCommand]
    private void PlayDirect()
    {
        if (!Uri.TryCreate(DirectUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "rtmp" or "rtsp"))
        {
            DirectError = "请输入 HTTP、HTTPS、RTMP 或 RTSP 地址";
            return;
        }
        DirectError = "";
        var channel = new LiveChannel { Name = "网络串流", Group = uri.Host, Url = uri.ToString() };
        _play(new PlaybackRequest { Kind = PlaybackKind.Live, Title = channel.Name, Subtitle = channel.Group, Url = channel.Url, Channel = channel });
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (SelectedChannel is not { } channel) return;
        var version = ++_favoriteVersion;
        FavoriteNotice = "";
        var desired = !IsFavorite;
        IsFavorite = desired;
        try
        {
            await _services.Database.SetFavoriteAsync(TV.Services.Persistence.DatabaseService.GetLiveId(channel.Url), channel.Name,
                channel.Logo, "Live", channel.Group, System.Text.Json.JsonSerializer.Serialize(channel, JsonUtil.Options), desired);
        }
        catch (Exception ex)
        {
            if (version != _favoriteVersion || !ReferenceEquals(SelectedChannel, channel)) return;
            IsFavorite = !desired;
            FavoriteNotice = "收藏保存失败，请重试";
            Diagnostics.Log("直播收藏保存失败 " + ex.GetType().Name);
        }
    }

    private async Task UpdateFavoriteAsync(LiveChannel channel, int version)
    {
        try
        {
            var favorite = await _services.Database.IsFavoriteAsync(TV.Services.Persistence.DatabaseService.GetLiveId(channel.Url));
            if (version == _favoriteVersion && ReferenceEquals(SelectedChannel, channel)) IsFavorite = favorite;
        }
        catch (Exception ex) { Diagnostics.Log($"直播收藏读取失败: {ex.GetType().Name}"); }
    }
}
