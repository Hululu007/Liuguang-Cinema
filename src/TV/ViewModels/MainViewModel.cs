using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using TV.Models;
using TV.Services;

namespace TV.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Lazy<VodViewModel>? _vod;
    private readonly Lazy<SearchViewModel>? _search;
    private readonly Lazy<LiveViewModel>? _live;
    private readonly Lazy<LibraryViewModel>? _library;
    private readonly Lazy<CloudDriveViewModel>? _cloudDrive;
    private readonly Lazy<BilibiliLibraryViewModel>? _bilibili;
    private readonly Lazy<SettingsViewModel>? _settings;

    public MainViewModel(AppServices services, DispatcherQueue dispatcher)
    {
        Services = services;
        Player = new PlayerViewModel(services, dispatcher);
        if (services.PlayerOnly) return;

        _vod = new Lazy<VodViewModel>(() =>
        {
            var vm = new VodViewModel(services, Play);
            vm.DetailRequested += (_, _) => Navigate("detail");
            return vm;
        });
        _live = new Lazy<LiveViewModel>(() => new LiveViewModel(services, Play));
        _library = new Lazy<LibraryViewModel>(() => new LibraryViewModel(services, Play, item => Vod.OpenFavorite(item)));
        _search = new Lazy<SearchViewModel>(() => new SearchViewModel(services, card => Vod.SelectedCard = card)
        {
            SuggestionCatalog = CollectSuggestionCatalog
        });
        _cloudDrive = new Lazy<CloudDriveViewModel>(() => new CloudDriveViewModel(services, Play));
        _bilibili = new Lazy<BilibiliLibraryViewModel>(() => new BilibiliLibraryViewModel(services, card => Vod.SelectedCard = card));
        _settings = new Lazy<SettingsViewModel>(() => new SettingsViewModel(services));
    }

    private IEnumerable<string> CollectSuggestionCatalog()
    {
        if (_vod is { IsValueCreated: true })
        {
            foreach (var card in _vod.Value.Items)
                if (!string.IsNullOrWhiteSpace(card.Item.Name)) yield return card.Item.Name;
        }
        if (_library is { IsValueCreated: true })
        {
            foreach (var item in _library.Value.History)
                if (!string.IsNullOrWhiteSpace(item.Title)) yield return item.Title;
            foreach (var item in _library.Value.Favorites)
                if (!string.IsNullOrWhiteSpace(item.Title)) yield return item.Title;
            foreach (var item in _library.Value.LocalFiles)
                if (!string.IsNullOrWhiteSpace(item.Title)) yield return item.Title;
        }
    }

    public AppServices Services { get; }
    public VodViewModel Vod => _vod!.Value;
    public SearchViewModel Search => _search!.Value;
    public LiveViewModel Live => _live!.Value;
    public PlayerViewModel Player { get; }
    public LibraryViewModel Library => _library!.Value;
    internal LibraryViewModel? LoadedLibrary => _library?.IsValueCreated == true ? _library.Value : null;
    public CloudDriveViewModel CloudDrive => _cloudDrive!.Value;
    public BilibiliLibraryViewModel Bilibili => _bilibili!.Value;
    public SettingsViewModel Settings => _settings!.Value;
    public SettingsViewModel? TryGetSettings() => _settings?.IsValueCreated == true ? _settings.Value : null;

    internal bool HasVod => _vod is { IsValueCreated: true };
    internal BilibiliLibraryViewModel? LoadedBilibili => _bilibili is { IsValueCreated: true } ? _bilibili.Value : null;
    internal bool HasSearch => _search is { IsValueCreated: true };
    internal bool HasSettings => _settings is { IsValueCreated: true };

    [ObservableProperty] private string _pageTitle = "点播";
    public event EventHandler<string>? NavigationRequested;

    [RelayCommand]
    private void Navigate(string? tag)
    {
        tag ??= "vod";
        PageTitle = tag switch { "live" => "直播", "cast" => "投屏", "widgets" => "组件", "library" => "我的媒体库", "cloud" => "我的云盘", "settings" => "设置", "player" => "正在播放", _ => "点播" };
        NavigationRequested?.Invoke(this, tag);
    }

    internal Func<PlaybackRequest,Task>? PresentPlayback { get; set; }

    internal void Play(PlaybackRequest request)
    {
        Diagnostics.Log($"Play requested: {request.Kind}; site={request.SiteKey}");
        if (PresentPlayback is { } present) { _=present(request); return; }
        Navigate("player");
        _ = Player.LoadAsync(request);
    }

    public void Dispose()
    {
        (Player as IDisposable)?.Dispose();
        if (_vod is { IsValueCreated: true }) (_vod.Value as IDisposable)?.Dispose();
        if (_search is { IsValueCreated: true }) (_search.Value as IDisposable)?.Dispose();
        if (_live is { IsValueCreated: true }) (_live.Value as IDisposable)?.Dispose();
        if (_library is { IsValueCreated: true }) (_library.Value as IDisposable)?.Dispose();
        if (_bilibili is { IsValueCreated: true }) _bilibili.Value.Dispose();
        if (_cloudDrive is { IsValueCreated: true }) (_cloudDrive.Value as IDisposable)?.Dispose();
        if (_settings is { IsValueCreated: true }) (_settings.Value as IDisposable)?.Dispose();
    }
}
