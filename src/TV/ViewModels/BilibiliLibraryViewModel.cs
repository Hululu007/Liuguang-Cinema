using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Vod.Native;

namespace TV.ViewModels;

public sealed partial class BilibiliLibraryViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly BilibiliAccountService _account;
    private readonly Action<VodCardViewModel> _open;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private CancellationTokenSource? _load;
    private BilibiliIdentity? _identity;
    private bool _settingFolder;
    private bool _disposed;
    private int _section = -1;
    private int _page;
    private int _skipped;
    private string _submitted = "";
    private bool _active;
    private const string OrderKey = "ui.bilibili.favoriteOrder";
    private const string StatusKey = "ui.bilibili.followStatus";
    private Task? _loadOptions;
    private Task _saveOptions = Task.CompletedTask;
    private bool _optionsReady;
    private bool _refreshOnReturn;
    private bool _resumePaging;

    public ObservableCollection<BilibiliFolder> Folders { get; } = [];
    public ObservableCollection<VodCardViewModel> Videos { get; } = [];
    [ObservableProperty] private BilibiliFolder? _selectedFolder;
    [ObservableProperty] private string _accountLabel = "B 站账号";
    [ObservableProperty] private string _query = "";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _signedIn;
    [ObservableProperty] private bool _needsLogin;
    [ObservableProperty] private int _favoriteOrder;
    [ObservableProperty] private int _followStatus;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SearchLabel))] private bool _canContinueSearch;

    public string SearchLabel => CanContinueSearch ? "继续查找" : "搜索";

    internal int RequestedSection { get; set; }
    public bool IsFavorites => _section == 0;
    public string SectionName => _section switch { 0 => "B 站收藏", 1 => "我的追番", _ => "我的追剧" };
    public string Placeholder => IsFavorites ? "搜索当前收藏夹" : _section == 1 ? "搜索追番" : "搜索追剧";

    internal BilibiliLibraryViewModel(AppServices services, Action<VodCardViewModel> open)
    {
        _services = services;
        _open = open;
        _account = services.BilibiliAccount;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _account.SessionChanged += OnSessionChanged;
    }

    internal Task EnsureOptionsAsync() => _loadOptions ??= ReadOptionsAsync();

    private async Task ReadOptionsAsync()
    {
        try
        {
            var (order, status) = await _services.Database.GetSettingPairAsync(OrderKey, StatusKey, CancellationToken.None);
            if (_disposed) return;
            FavoriteOrder = int.TryParse(order, out var sort) && sort is >= 0 and <= 2 ? sort : 0;
            FollowStatus = int.TryParse(status, out var filter) && filter is >= 0 and <= 3 ? filter : 0;
        }
        catch (Exception ex) { Diagnostics.Log("B 站列表偏好读取失败 " + ex.GetType().Name); }
        finally { _optionsReady = true; }
    }

    partial void OnFavoriteOrderChanged(int value)
    {
        if (value is >= 0 and <= 2) OptionsChanged(IsFavorites);
    }

    partial void OnFollowStatusChanged(int value)
    {
        if (value is >= 0 and <= 3) OptionsChanged(!IsFavorites);
    }

    private void OptionsChanged(bool affectsSection)
    {
        if (_disposed || !_optionsReady) return;
        _saveOptions = SaveOptionsAsync(_saveOptions, FavoriteOrder, FollowStatus);
        if (!affectsSection || !SignedIn) return;
        if (_active) _ = LoadAsync();
        else _refreshOnReturn = true;
    }

    private async Task SaveOptionsAsync(Task previous, int order, int status)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _services.Database.SetSettingPairAsync(
                (OrderKey, order.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                (StatusKey, status.ToString(System.Globalization.CultureInfo.InvariantCulture)), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { Diagnostics.Log("B 站列表偏好保存失败 " + ex.GetType().Name); }
    }

    private void OnSessionChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed) return;
        ClearPersonal();
        _services.Vod.InvalidateSiteCache(_services.Config.FindSite(BilibiliVodProvider.LibraryKey));
        if (_active) _ = LoadAsync(refreshIdentity: true);
    });

    internal Task ActivateAsync(int section, bool force = false)
    {
        if (_disposed || section is < 0 or > 2) return Task.CompletedTask;
        RequestedSection = section;
        var changed = section != _section;
        _active = true;
        if (changed)
        {
            _section = section;
            Query = _submitted = "";
            OnPropertyChanged(nameof(IsFavorites));
            OnPropertyChanged(nameof(SectionName));
            OnPropertyChanged(nameof(Placeholder));
        }
        if (_identity?.Revision != _account.AccountRevision) ClearPersonal();
        if (!changed && !force && !_refreshOnReturn && (Busy || Videos.Count > 0))
        {
            if (!Busy && _resumePaging) HasMore = true;
            return Task.CompletedTask;
        }
        _refreshOnReturn = false;
        return LoadAsync(refreshIdentity: force || _identity is null);
    }

    internal void Suspend()
    {
        _active = false;
        Cancel();
    }

    private void Cancel()
    {
        var old = _load;
        _load = null;
        old?.Cancel();
        Busy = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _account.SessionChanged -= OnSessionChanged;
        Suspend();
        ClearPersonal();
    }

    private void SetFolders(IReadOnlyList<BilibiliFolder> folders, long? selected)
    {
        _settingFolder = true;
        try
        {
            PageWindow.Reconcile(Folders, folders);
            SelectedFolder = folders.FirstOrDefault(folder => folder.Id == selected) ?? (folders.Count > 0 ? folders[0] : null);
        }
        finally { _settingFolder = false; }
    }

    private void ClearPersonal()
    {
        Cancel();
        _identity = null;
        AccountLabel = "B 站账号";
        Videos.Clear();
        SetFolders([], null);
        _page = _skipped = 0;
        Query = _submitted = EmptyText = Notice = "";
        SignedIn = NeedsLogin = HasMore = CanContinueSearch = _resumePaging = false;
    }

    partial void OnSelectedFolderChanged(BilibiliFolder? value)
    {
        if (!_active || !IsFavorites || _settingFolder || value is null) return;
        Query = _submitted = "";
        _ = LoadAsync();
    }

    partial void OnQueryChanged(string value) => CanContinueSearch = false;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SearchAsync()
    {
        if (!_active || !SignedIn) return Task.CompletedTask;
        if (CanContinueSearch && Query.Trim() == _submitted) return LoadAsync(append: true);
        _submitted = Query.Trim();
        return LoadAsync();
    }

    [RelayCommand]
    private Task MoreAsync() => _active && HasMore && !Busy ? LoadAsync(append: true) : Task.CompletedTask;

    internal bool HasCurrentAccount => _identity?.Revision == _account.AccountRevision;

    internal void Open(VodCardViewModel card)
    {
        if (_active && _identity?.Revision == _account.AccountRevision && Videos.Contains(card))
            _open(new VodCardViewModel(card.Item.Copy(), _services) { Poster = card.Poster });
    }

    private async Task LoadAsync(bool append = false, bool refreshIdentity = false)
    {
        if (_disposed || !_active) return;
        Cancel();
        using var cts = new CancellationTokenSource();
        _load = cts;
        var token = cts.Token;
        var section = _section;
        var keyword = _submitted;
        Busy = true;
        _resumePaging = append;
        NeedsLogin = HasMore = CanContinueSearch = false;
        EmptyText = Notice = "";
        if (!append)
        {
            Videos.Clear();
            _page = _skipped = 0;
        }
        try
        {
            await EnsureOptionsAsync();
            token.ThrowIfCancellationRequested();
            if (refreshIdentity || _identity is null)
            {
                var current = await _account.IdentifyAsync(token);
                token.ThrowIfCancellationRequested();
                if (current is null)
                {
                    SignedIn = false;
                    _identity = null;
                    SetFolders([], null);
                    AccountLabel = "B 站账号";
                    NeedsLogin = true;
                    EmptyText = "登录哔哩哔哩";
                    return;
                }
                if (_identity?.Mid != current.Mid) SetFolders([], null);
                _identity = current;
                AccountLabel = current.Name;
                SignedIn = true;
            }
            var user = _identity;
            if (section == 0 && (refreshIdentity || Folders.Count == 0))
            {
                var folders = await _account.GetFoldersAsync(user, token);
                token.ThrowIfCancellationRequested();
                SetFolders(folders, SelectedFolder?.Id);
            }
            var folder = SelectedFolder?.Id ?? 0;
            if (section == 0 && folder == 0)
            {
                EmptyText = "暂无收藏夹";
                return;
            }

            // Follow lists have no server-side keyword search. Scan in order with a fixed budget
            // for an explicit search and stop as soon as the viewport has material to display.
            var limit = section != 0 && keyword.Length > 0 ? 16 : 4;
            var previous = Videos.Count;
            for (var i = 0; i < limit; i++)
            {
                var page = await _account.ReadLibraryAsync(user, section, folder, _page + 1, keyword, FavoriteOrder, FollowStatus, token);
                token.ThrowIfCancellationRequested();
                if (user.Revision != _account.AccountRevision) throw new BilibiliSessionExpiredException();
                _page++;
                _skipped += page.Unavailable;
                var newItems = PageWindow.NewRows(Videos, page.Items.Select(item => new VodCardViewModel(item, _services)), c => c.Item.Id);
                foreach (var card in newItems)
                {
                    if (section != 0 && keyword.Length > 0 && !card.Item.Name.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)) continue;
                    Videos.Add(card);
                }
                if (!page.HasMore || page.Items.Count > 0 && newItems.Count == 0) break;
                if (Videos.Count > previous) { HasMore = true; break; }
                if (i == limit - 1 && Query.Trim() == keyword)
                {
                    CanContinueSearch = true;
                    Notice = $"已查找前 {_page} 页";
                }
            }
            if (_skipped > 0 && Notice.Length == 0) Notice = $"已跳过 {_skipped} 项非视频或失效内容";
            if (Videos.Count == 0)
                EmptyText = CanContinueSearch ? "当前范围没有匹配的视频" : keyword.Length > 0 ? "未找到匹配的视频" :
                    section == 0 ? "这个收藏夹暂无可用视频" : section == 1 ? "暂无追番" : "暂无追剧";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (BilibiliSessionExpiredException ex)
        {
            if (token.IsCancellationRequested) return;
            ClearPersonal();
            EmptyText = ex.Message;
            NeedsLogin = true;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Diagnostics.Log("B 站个人列表读取失败 " + ex.GetType().Name);
            var message = ex is InvalidDataException or InvalidOperationException ? ex.Message : "B 站暂时无法连接，请刷新重试。";
            if (Videos.Count == 0) EmptyText = message;
            else Notice = message;
            CanContinueSearch = append && Query.Trim() == keyword;
        }
        finally
        {
            if (ReferenceEquals(_load, cts))
            {
                _load = null;
                _resumePaging = false;
                Busy = false;
            }
        }
    }
}
