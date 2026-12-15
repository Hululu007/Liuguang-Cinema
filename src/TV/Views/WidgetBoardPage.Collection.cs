using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Services.Widgets;
using Windows.Graphics.Imaging;

namespace TV.Views;

public sealed partial class WidgetBoardPage
{
    private static Task<WriteableBitmap[]>? _artwork;
    private static BitmapImage? _banner;

    // Decode the contact sheet just once, then release its full-size pixel buffer.
    private static async Task<WriteableBitmap[]> ReadCollectionAsync()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory,"Assets","Cinema","Collection.jpg"));
        using var stream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (decoder.PixelWidth != 1254 || decoder.PixelHeight != 1254) throw new InvalidDataException();
        var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var bytes = provider.DetachPixelData();
        const int edge = 418, inset = 4, size = edge - 2*inset;
        var tiles = new WriteableBitmap[9];
        for (int i = 0; i < tiles.Length; i++)
        {
            var tile = tiles[i] = new WriteableBitmap(size,size);
            using var output = tile.PixelBuffer.AsStream();
            int x = (i%3)*edge + inset, y = (i/3)*edge + inset;
            for (int row = 0; row < size; row++)
                output.Write(bytes, ((y+row)*1254 + x)*4, size*4);
            tile.Invalidate();
        }
        return tiles;
    }

    private static async void LoadArt(Image image)
    {
        if (image.DataContext is not Card card) return;
        int index = CinemaCollection.Illustration(card.Item);
        if (index < 0) { WidgetsPage.FetchPoster(image,card.Item); return; }
        WidgetsPage.ClearPoster(image);
        if (index == 0 && card.Layout == 5)
        {
            image.Source = _banner ??= new BitmapImage(new Uri("ms-appx:///Assets/Cinema/Spotlight.jpg"));
            return;
        }
        var task = _artwork ??= ReadCollectionAsync();
        try
        {
            var tiles = await task;
            if (ReferenceEquals(image.DataContext,card) && (image.IsLoaded || image.XamlRoot != null))
                image.Source = tiles[index];
        }
        catch (Exception ex)
        {
            if (_artwork == task) _artwork = null;
            Services.Diagnostics.Log($"Channel artwork {index} unavailable: {ex.GetType().Name}");
        }
    }

    private async void OnTemplate(object sender, RoutedEventArgs e)
    {
        var title = "流光放映室";
        for (int i = 2; _data.Pages.Any(p => p.Name == title); i++) title = "流光放映室 " + i;
        await SaveAsync(new([.. _data.Pages,CinemaCollection.Create(title)], _data.Pages.Length));
    }
}
