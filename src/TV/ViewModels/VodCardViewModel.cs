using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Models;
using TV.Services;
using TV.Services.Vod.Native;

namespace TV.ViewModels;

public sealed partial class VodCardViewModel : ObservableObject
{
    private readonly AppServices _services;
    private Task? _visualLoad;
    private Task? _featureLoad;
    private BitmapImage? _widePoster;
    private bool _compactFeature;
    private int _searchSourceCount = 1;

    public VodCardViewModel(VodItem item, AppServices services)
    {
        Item = item;
        _services = services;
        SourceSite = services.Config.FindSite(item.SiteKey);
    }

    public VodItem Item { get; private set; }
    internal SourceSite? SourceSite { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FeatureArt))]
    private BitmapImage? _poster;
    public BitmapImage? FeatureArt => _widePoster ?? Poster;
    [ObservableProperty] private string _rating = string.Empty;
    [ObservableProperty] private bool _isMetadataLoading;
    internal double SearchScore { get; init; }
    internal bool HasPreloadedDetail { get; set; }
    internal IReadOnlyList<VodCardViewModel> MatchedSources { get; set; } = [];
    public string SourceName => Item.SiteName;
    public string SearchSourceLabel => SearchSourceCount > 1 ? $"{SearchSourceCount} 个片源" : SourceName;
    public int SearchSourceCount
    {
        get => _searchSourceCount;
        internal set
        {
            if (SetProperty(ref _searchSourceCount, value)) OnPropertyChanged(nameof(SearchSourceLabel));
        }
    }
    public string Badge => Item.Remarks?.Trim() is { Length: > 0 } remark && remark is not ("0" or "-" or "暂无") ? remark : "";
    public string SpotlightMetadata => MetadataLine(Item, _compactFeature);
    internal void SetCompactFeature(bool compact)
    {
        if (_compactFeature == compact) return;
        _compactFeature = compact;
        OnPropertyChanged(nameof(SpotlightMetadata));
    }
    public string FeatureCast => string.Join("   ", (Item.Actor ?? "").Split(
        ['/', '、', ',', '，', '|', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(value => value is not ("未知" or "暂无")).Take(3));
    public string FeatureLine => !string.IsNullOrEmpty(Rating) && Rating.All(ch => char.IsDigit(ch) || ch == '.')
        ? Rating + " 分" : Badge.Length == 0 ? SpotlightMetadata : Badge;
    internal static string MetadataLine(VodItem item, bool compact = false)
    {
        var remark = item.Remarks?.Trim() ?? "";
        var year = item.Year?.Trim() ?? "";
        if (remark is "0" or "-" or "暂无") remark = "";
        if (item.TypeName == "音乐" && remark == "仅目录" && !string.IsNullOrWhiteSpace(item.Director))
            return string.Join("  ·  ", new[] { item.Director, year, remark }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (year.Length == 4 && remark.StartsWith(year + "-", StringComparison.Ordinal))
        {
            if (compact) remark = "";
            else year = "";
        }
        if (!string.IsNullOrWhiteSpace(item.Rating) && remark.Contains(item.Rating, StringComparison.Ordinal)) remark = "";
        if (compact)
        {
            var type = (item.TypeName ?? "").Split(['/', '、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            var region = (item.Area ?? "").Split(['/', '、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return string.Join("  ·  ", new[] { year, type, region, remark }
                .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(3));
        }
        return string.Join("  ·  ", new[] { year, item.TypeName, item.Area, remark }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().Take(4));
    }
    public string SearchMetadata => string.Join(" · ", new[] { Item.Year, Item.TypeName, Item.Remarks }.Where(value => !string.IsNullOrWhiteSpace(value)));

    partial void OnRatingChanged(string value)
    {
        OnPropertyChanged(nameof(SpotlightMetadata));
        OnPropertyChanged(nameof(FeatureLine));
    }

    private bool _priorityLoaded;

    private bool _largeArtwork;
    private int _visualRevision;

    public Task LoadVisualAsync(bool priority = false, bool largeArtwork = false)
    {
        if (_visualLoad is not null && (Poster is not null || !_visualLoad.IsCompleted) &&
            (!priority || _priorityLoaded) && (!largeArtwork || _largeArtwork)) return _visualLoad;
        _priorityLoaded |= priority;
        _largeArtwork |= priority || largeArtwork;
        _visualLoad = LoadCoreAsync(priority, _largeArtwork, ++_visualRevision);
        return _visualLoad;
    }

    // Only the wide lead tile requests a second image. A failed or portrait
    // "slide" must never replace the normal cover used by the grid or detail.
    internal Task LoadFeatureAsync() => _featureLoad ??= LoadFeatureCoreAsync(Item);

    private async Task LoadFeatureCoreAsync(VodItem item)
    {
        var address = item.WidePicture?.Trim() ?? "";
        if (address.StartsWith("//", StringComparison.Ordinal)) address = "https:" + address;
        if (address == item.BestPicture || !Uri.TryCreate(address, UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0) return;
        var image = await _services.Images.GetImageAsync(address, highRes: true);
        if (!ReferenceEquals(Item, item) || image is not { PixelHeight: > 0, PixelWidth: > 0 } ||
            image.PixelWidth < image.PixelHeight * 1.12) return;
        _widePoster = image;
        OnPropertyChanged(nameof(FeatureArt));
    }

    public void ReplaceItem(VodItem item)
    {
        var featured = _featureLoad is not null;
        _featureLoad = null;
        if (Item.WidePicture != item.WidePicture) _widePoster = null;
        var changed = !string.Equals(Item.BestPicture, item.BestPicture, StringComparison.Ordinal);
        var reload = _visualLoad is { IsCompleted: false } || changed && _visualLoad is not null;
        var large = _largeArtwork;
        var priority = _priorityLoaded;
        _visualRevision++;
        _visualLoad = null;
        _priorityLoaded = false;
        _largeArtwork = false;
        IsMetadataLoading = false;
        if (changed) Poster = null;
        Item = item;
        OnPropertyChanged(nameof(FeatureArt));
        if (featured) _ = LoadFeatureAsync();
        Rating = item.Rating ?? string.Empty;
        OnPropertyChanged(nameof(Item));
        if (reload) _ = LoadVisualAsync(priority, large);
        OnPropertyChanged(nameof(SearchMetadata));
        OnPropertyChanged(nameof(FeatureCast));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(FeatureLine));
        OnPropertyChanged(nameof(SpotlightMetadata));
    }

    private async Task LoadCoreAsync(bool priority, bool large, int revision)
    {
        var item = Item;
        IsMetadataLoading = false;
        var primaryUrl = item.BestPicture;
        if (Poster is null || large)
        {
            var fetched = await _services.Images.GetImageAsync(primaryUrl, highRes: large);
            if (revision != _visualRevision) return;
            if (fetched is not null) Poster = fetched;
        }
        Rating = item.Rating ?? string.Empty;
        if (!NativeVodProviderRouter.AllowsAutomaticTitleSearch(item.SiteKey, SourceSite)) return;
        if (!priority && Poster is not null && !string.IsNullOrWhiteSpace(Rating)) return;
        IsMetadataLoading = true;
        try
        {
            var metadata = priority ? await _services.Douban.GetMetadataAsync(item) : await _services.Douban.GetCachedMetadataAsync(item);
            if (revision != _visualRevision) return;
            if (metadata is null) return;
            item.DoubanId = metadata.SubjectId;
            if (Poster is null && !string.IsNullOrWhiteSpace(metadata.Picture))
            {
                item.DoubanPicture = metadata.Picture;
                var fetched = await _services.Images.GetImageAsync(metadata.Picture, highRes: large);
                if (revision != _visualRevision) return;
                if (fetched is not null) Poster = fetched;
            }
            if (revision != _visualRevision) return;
            if (!string.IsNullOrWhiteSpace(metadata.Rating))
            {
                item.Rating = metadata.Rating;
                Rating = item.Rating;
            }
            if (string.IsNullOrWhiteSpace(item.Description) && !string.IsNullOrWhiteSpace(metadata.Summary)) item.Content = metadata.Summary;
        }
        catch (Exception ex) { Diagnostics.Log($"海报元数据加载失败: {ex.GetType().Name}"); }
        finally
        {
            if (revision == _visualRevision) IsMetadataLoading = false;
        }
    }
}
