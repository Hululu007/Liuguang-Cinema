using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TV.Models;
using TV.Services;
using TV.Services.Cloud;

namespace TV.ViewModels;

public sealed partial class CloudDestination(string title, string icon, CloudProviderKind? provider = null, int section = -1) : ObservableObject
{
    public string Title { get; } = title;
    public string Icon { get; } = Microsoft.UI.Xaml.Application.Current.Resources[icon] as string ?? "";
    public CloudProviderKind? Provider { get; } = provider;
    public int Section { get; } = section;
    [ObservableProperty] private string _state = "";
}

public sealed partial class CloudDriveViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Action<PlaybackRequest> _play;
    private readonly List<CloudDriveFolder> _folders = [];
    private CancellationTokenSource _load = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private int _folderRevision;
    private int _page;
    private bool _suppressAccount;
    private bool _disposed;
    private int _accountsGeneration;
    private bool _searchResults;
    private string _loadedQuery = string.Empty;

    public CloudDriveViewModel(AppServices services, Action<PlaybackRequest> play, Action<VodCardViewModel> open)
    {
        _services = services;
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _services.Cloud.AccountChanged += OnAccountChanged;
        _play = play;
        Bilibili = new BilibiliLibraryViewModel(services, open);
        Destinations =
        [
            .. Enum.GetValues<CloudProviderKind>().Select(provider =>
                new CloudDestination(CloudAccountInfo.DisplayName(provider), "IconCloud", provider)),
            new("B 站收藏", "IconStar", section: 0),
            new("B 站追番", "IconBili", section: 1),
            new("B 站追剧", "IconFilm", section: 2)
        ];
    }

    public IReadOnlyList<CloudDestination> Destinations { get; }
    public BilibiliLibraryViewModel Bilibili { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InBilibili))]
    private CloudDestination? _destination;
    public bool InBilibili => Destination is { Section: >= 0 };
    private bool _active;

    internal void SelectBilibili(int section = 0) =>
        Destination = Destinations.First(item => item.Section == section);

    internal void SelectDrive() => Destination = Destinations.FirstOrDefault(item =>
        item.Provider is not null && item.Provider == SelectedAccount?.Provider) ?? Destinations[0];

    private void UpdateAccountLabels()
    {
        foreach (var item in Destinations.Where(item => item.Provider is not null))
            item.State = Accounts.FirstOrDefault(account => account.Provider == item.Provider)?.Status ?? "";
    }

    partial void OnDestinationChanged(CloudDestination? value)
    {
        if (_disposed || _suppressAccount || !_active || value is null) return;
        if (value.Section >= 0)
        {
            BeginLoad();
            IsLoading = false;
            _ = Bilibili.ActivateAsync(value.Section);
            return;
        }
        Bilibili.Suspend();
        var account = Accounts.FirstOrDefault(candidate => candidate.Provider == value.Provider);
        if (account is null) return;
        if (account != SelectedAccount) SelectedAccount = account;
        else if (_folders.Count == 0 || !IsCurrentAccount(account.Provider)) _ = LoadFolderAsync();
        else if (Entries.Count == 0 && EmptyText.Length == 0) _ = RefreshCurrentAsync();
        else if (_load.IsCancellationRequested) BeginLoad();
    }

    private bool IsCurrentAccount(CloudProviderKind provider) =>
        SelectedAccount?.Provider == provider && _folderRevision == _services.Cloud.CredentialRevision(provider);

    private void OnAccountChanged(object? sender, CloudProviderKind provider) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed || SelectedAccount?.Provider != provider || IsCurrentAccount(provider)) return;
        // A new login can have exactly the same "saved" status and provider as the old one.
        // Invalidate the old listing even while this cached page is offscreen.
        ClearFolder();
    });

    internal void Suspend()
    {
        _active = false;
        _accountsGeneration++;
        _load.Cancel();
        IsLoading = false;
        Bilibili.Suspend();
    }

    internal Task RefreshCurrentAsync()
    {
        if (_disposed || !_active) return Task.CompletedTask;
        if (InBilibili) return Bilibili.ActivateAsync(Destination!.Section, force: true);
        if (SelectedAccount is { } selected && !IsCurrentAccount(selected.Provider)) return LoadFolderAsync();
        if (_searchResults && Query.Trim().Length > 0) return SearchAsync();
        if (_searchResults) ExitSearch();
        return SelectedAccount is { } account && _folders.Count > 0
            ? ReadFolderAsync(account.Provider, 1, false, BeginLoad()) : LoadFolderAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.Cloud.AccountChanged -= OnAccountChanged;
        Bilibili.Dispose();
        _accountsGeneration++;
        try { _load.Cancel(); } catch (ObjectDisposedException) { }
        try { _load.Dispose(); } catch (ObjectDisposedException) { }
    }

    public ObservableCollection<CloudAccountInfo> Accounts { get; } = [];
    public ObservableCollection<CloudDriveItem> Entries { get; } = [];
    public ObservableCollection<CloudDriveFolder> Breadcrumbs { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentAccountName))] private CloudAccountInfo? _selectedAccount;
    [ObservableProperty] private string _query = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowFooter))] private string _statusMessage = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowFooter))] private string _emptyText = "选择网盘后浏览文件";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRequiredLogin))] private CloudProviderKind? _requiredLoginProvider;
    [ObservableProperty] private bool _canGoUp;
    public string CurrentAccountName => SelectedAccount?.Name ?? "我的云盘";
    public bool ShowFooter => string.IsNullOrWhiteSpace(EmptyText) && !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasRequiredLogin => RequiredLoginProvider.HasValue;

    public async Task InitializeAsync()
    {
        if (_disposed) return;
        _active = true;
        var generation = ++_accountsGeneration;
        var accounts = await ReadAccountsAsync();
        if (generation != _accountsGeneration || !_active || _disposed) return;
        var old = SelectedAccount;
        _suppressAccount = true;
        try
        {
            PageWindow.Reconcile(Accounts, accounts);
            UpdateAccountLabels();
            SelectedAccount = accounts.FirstOrDefault(a => a.Provider == (Destination?.Provider ?? old?.Provider)) ??
                accounts.FirstOrDefault(a => a.State != CloudAccountState.NotLoggedIn) ?? accounts.FirstOrDefault();
            if (Destination is null) SelectDrive();
        }
        finally { _suppressAccount = false; }
        if (old != SelectedAccount || SelectedAccount is { } current && !IsCurrentAccount(current.Provider)) ClearFolder();
        if (InBilibili) await Bilibili.ActivateAsync(Destination!.Section);
        else if (SelectedAccount is not null && _folders.Count == 0) await LoadFolderAsync();
        else if (SelectedAccount is not null && Entries.Count == 0 && EmptyText.Length == 0) await RefreshCurrentAsync();
        else if (_load.IsCancellationRequested) BeginLoad();
    }

    private async Task<CloudAccountInfo[]> ReadAccountsAsync()
    {
        var result = new List<CloudAccountInfo>();
        foreach (var provider in Enum.GetValues<CloudProviderKind>()) result.Add(await _services.Cloud.GetAccountAsync(provider));
        return result.ToArray();
    }

    public async Task RefreshAccountsAsync()
    {
        if (_disposed) return;
        var generation = ++_accountsGeneration;
        var accounts = await ReadAccountsAsync();
        if (generation != _accountsGeneration) return;
        var selected = SelectedAccount?.Provider;
        _suppressAccount = true;
        try
        {
            PageWindow.Reconcile(Accounts, accounts);
            UpdateAccountLabels();
            SelectedAccount = Accounts.FirstOrDefault(account => account.Provider == selected) ?? Accounts.FirstOrDefault();
        }
        finally { _suppressAccount = false; }
        if (SelectedAccount is null || !IsCurrentAccount(SelectedAccount.Provider)) ClearFolder();
        if (_active && !InBilibili && SelectedAccount is not null && _folders.Count == 0) await LoadFolderAsync();
    }

    partial void OnSelectedAccountChanged(CloudAccountInfo? value)
    {
        if (_disposed || _suppressAccount) return;
        Query = string.Empty;
        if (value is null) ClearFolder();
        else _ = LoadFolderAsync();
    }

    private void ClearFolder()
    {
        _load.Cancel();
        _folders.Clear();
        Entries.Clear();
        StatusMessage = EmptyText = string.Empty;
        ExitSearch();
        IsLoading = HasMore = false;
        RequiredLoginProvider = null;
    }

    private void ExitSearch()
    {
        Query = _loadedQuery = string.Empty;
        _searchResults = false;
        UpdateBreadcrumbs();
    }

    private CancellationToken BeginLoad()
    {
        _load.Cancel();
        _load.Dispose();
        _load = new CancellationTokenSource();
        return _load.Token;
    }

    [RelayCommand]
    private async Task LoadFolderAsync()
    {
        if (_disposed || InBilibili || !_active || SelectedAccount is not { } account) return;
        var token = BeginLoad();
        _folderRevision = _services.Cloud.CredentialRevision(account.Provider);
        _searchResults = false;
        Query = _loadedQuery = string.Empty;
        _page = 1;
        ResetFolders(account.Provider);
        await ReadFolderAsync(account.Provider, 1, false, token);
    }

    private async Task ReadFolderAsync(CloudProviderKind provider, int page, bool append, CancellationToken token)
    {
        if (_disposed || token.IsCancellationRequested || _folders.Count == 0 || !IsCurrentAccount(provider)) return;
        IsLoading = true;
        if (!append) { Entries.Clear(); HasMore = false; }
        EmptyText = string.Empty;
        StatusMessage = string.Empty;
        RequiredLoginProvider = null;
        try
        {
            var folder = _folders[^1];
            var listing = await _services.Cloud.ListFolderAsync(provider, folder.Id, folder.Path, page, token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentAccount(provider)) return;
            var added = MergeEntries(listing.Items);
            _page = page;
            HasMore = added > 0 && listing.HasMore;
            EmptyText = Entries.Count == 0 ? "这个文件夹是空的" : string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (CloudAuthenticationException ex) when (!token.IsCancellationRequested)
        {
            RequiredLoginProvider = ex.Provider;
            Entries.Clear();
            EmptyText = $"登录{CloudAccountInfo.DisplayName(ex.Provider)}";
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                StatusMessage = ex.Message;
                EmptyText = Entries.Count == 0 ? "目录读取失败，请重试" : string.Empty;
            }
        }
        finally { if (!token.IsCancellationRequested) IsLoading = false; }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchAsync()
    {
        if (_disposed || !_active || InBilibili || SelectedAccount is not { } account || !IsCurrentAccount(account.Provider)) return;
        var query = Query.Trim();
        if (query.Length == 0)
        {
            if (_searchResults) await GoUpAsync();
            return;
        }
        _searchResults = true;
        _loadedQuery = query;
        CanGoUp = true;
        var token = BeginLoad();
        IsLoading = true;
        Entries.Clear();
        StatusMessage = string.Empty;
        EmptyText = string.Empty;
        RequiredLoginProvider = null;
        HasMore = false;
        try
        {
            var listing = await _services.Cloud.SearchFolderAsync(account.Provider, query, 1, token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentAccount(account.Provider)) return;
            MergeEntries(listing.Items);
            _page = 1;
            HasMore = listing.HasMore && Entries.Count > 0;
            CanGoUp = true;
            StatusMessage = $"找到 {Entries.Count} 项";
            EmptyText = Entries.Count == 0 ? "没有匹配的文件" : string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (CloudAuthenticationException ex) when (!token.IsCancellationRequested)
        {
            RequiredLoginProvider = ex.Provider;
            EmptyText = $"登录{CloudAccountInfo.DisplayName(ex.Provider)}";
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                StatusMessage = ex.Message;
                EmptyText = Entries.Count == 0 ? "搜索失败，请重试" : string.Empty;
            }
        }
        finally { if (!token.IsCancellationRequested) IsLoading = false; }
    }

    private int MergeEntries(IEnumerable<CloudDriveItem> items)
    {
        var added = PageWindow.NewRows(Entries, items, item =>
            (item.Provider, string.IsNullOrEmpty(item.Id) ? item.Path : item.Id, item.Name));
        foreach (var entry in added) Entries.Add(entry);
        return added.Count;
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (_disposed || InBilibili || !_active || IsLoading || !HasMore || SelectedAccount is not { } account || !IsCurrentAccount(account.Provider)) return;
        var token = _load.IsCancellationRequested ? BeginLoad() : _load.Token;
        if (_searchResults)
        {
            IsLoading = true;
            try
            {
                var listing = await _services.Cloud.SearchFolderAsync(account.Provider, _loadedQuery, _page + 1, token);
                token.ThrowIfCancellationRequested();
                if (!IsCurrentAccount(account.Provider)) return;
                var added = MergeEntries(listing.Items);
                _page++;
                HasMore = listing.HasMore && added > 0;
                StatusMessage = $"找到 {Entries.Count} 项";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) StatusMessage = ex.Message; }
            finally { if (!token.IsCancellationRequested) IsLoading = false; }
        }
        else await ReadFolderAsync(account.Provider, _page + 1, true, token);
    }

    [RelayCommand]
    private async Task OpenEntryAsync(CloudDriveItem? entry)
    {
        if (_disposed || !_active || InBilibili || entry is null || !IsCurrentAccount(entry.Provider) || !Entries.Contains(entry)) return;
        if (entry.IsFolder)
        {
            if (_searchResults)
            {
                ExitSearch();
                _folders.Clear();
                _folders.Add(new CloudDriveFolder(entry.Provider == CloudProviderKind.Ali ? "root" : "0", "/", "全部文件"));
            }
            _folders.Add(new CloudDriveFolder(entry.Id, entry.Path, entry.Name));
            UpdateBreadcrumbs();
            await ReadFolderAsync(entry.Provider, 1, false, BeginLoad());
            return;
        }
        if (!IsMedia(entry.Name))
        {
            StatusMessage = "暂不支持在应用内预览该文件。";
            return;
        }
        var file = new CloudFile(entry.Provider, "drive", entry.Id, entry.Token, entry.Name, entry.Size,
            ParentDirectoryId: entry.ParentId, DrivePath: entry.Path);
        var url = CloudDriveService.GetPlaybackId(file);
        var line = new PlaybackLine
        {
            Name = SelectedAccount?.Name ?? "我的云盘",
            Episodes = [new Episode { Name = entry.Name, Url = url }]
        };
        var item = new VodItem
        {
            Id = url, SiteKey = "MDrive", SiteName = "我的云盘", Name = entry.Name,
            TypeName = "个人云盘", PlayFrom = line.Name, PlayUrl = CloudDriveService.SafeEpisodeName(entry.Name) + "$" + url
        };
        _play(new PlaybackRequest
        {
            Kind = PlaybackKind.Vod, Title = entry.Name, Subtitle = line.Name + " · 个人文件",
            Url = url, SiteKey = "MDrive", VodId = url, Item = item, Lines = [line]
        });
    }

    [RelayCommand]
    private async Task GoUpAsync()
    {
        if (_disposed || SelectedAccount is not { } account || _folders.Count == 0) return;
        if (_searchResults)
        {
            ExitSearch();
            await ReadFolderAsync(account.Provider, 1, false, BeginLoad());
            return;
        }
        if (_folders.Count > 1)
        {
            _folders.RemoveAt(_folders.Count - 1);
            UpdateBreadcrumbs();
            await ReadFolderAsync(account.Provider, 1, false, BeginLoad());
        }
    }

    [RelayCommand]
    private async Task OpenBreadcrumbAsync(CloudDriveFolder? folder)
    {
        if (_disposed || folder is null || SelectedAccount is not { } account) return;
        var index = _folders.IndexOf(folder);
        if (index < 0) return;
        _folders.RemoveRange(index + 1, _folders.Count - index - 1);
        ExitSearch();
        await ReadFolderAsync(account.Provider, 1, false, BeginLoad());
    }

    private void ResetFolders(CloudProviderKind provider)
    {
        _folders.Clear();
        _folders.Add(new CloudDriveFolder(provider == CloudProviderKind.Ali ? "root" : "0", "/", "全部文件"));
        UpdateBreadcrumbs();
    }

    private void UpdateBreadcrumbs()
    {
        Breadcrumbs.Clear();
        foreach (var folder in _folders) Breadcrumbs.Add(folder);
        CanGoUp = _folders.Count > 1 || _searchResults;
    }

    private static bool IsMedia(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".mp4" or ".m4v" or ".mkv" or ".avi" or ".mov" or ".webm" or ".flv" or ".ts" or ".m2ts" or ".iso" or
        ".rmvb" or ".wmv" or ".mpg" or ".mpeg" or ".3gp" or ".mp3" or ".m4a" or ".aac" or ".flac" or ".wav";
}
