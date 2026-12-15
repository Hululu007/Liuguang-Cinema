using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services.Widgets;

namespace TV.Views;

public sealed partial class WidgetBoardPage
{
#if WINUI_PLAYBACK_QA
    internal void CheckDraft()
    {
        var saved = Current ?? throw new InvalidOperationException("missing board");
        BeginEdit();
        ResizeSlot((StackPanel)Rows.Children[0],0,667,199);
        Reorder(0,1);
        if (Current!.Sections[1] is not { Span: 667, ArtHeight: 199 } || Current.Sections[1].Title != saved.Sections[0].Title)
            throw new InvalidOperationException("layout draft lost");
        OnCancelEdit(this,null!);
        if (Current != saved || Current.Sections[0].Span != 500)
            throw new InvalidOperationException("layout discard");
    }

    internal async Task CheckVariantsAsync(WidgetBoard page,Func<string,int,Task> capture)
    {
        var categories = _loaded.Values.FirstOrDefault(rows => rows.Length == 8 && rows[0].Category != null);
        if (categories == null) throw new InvalidOperationException("missing category sample");
        foreach (var entry in page.Sections) _sessionRows[entry] = categories;
        Render(new([page],0));
        await Task.Delay(410);
        for (int i = 0; i < 8; i++)
        {
            var slot = (StackPanel)Rows.Children[i];
            var view = VisualTreeHelpers.FindDescendant<ListView>(slot);
            if (view?.Items.Count != 8 || view.Items[0] is not Card card || card.Layout != i ||
                view.ActualWidth < 180 || view.ActualHeight < 70)
                throw new InvalidOperationException("channel style " + i);
            if (i % 2 == 0)
            {
                var y = slot.TransformToVisual(Rows).TransformPoint(default).Y;
                Scroll.ChangeView(null,y,null,true);
                await capture($"styles-{page.Sections[0].Size}-{i}",320);
            }
        }
    }
#endif
    private static readonly string[] StyleNames =
        ["横向剧照","竖版海报","图文并排","方形画廊","紧凑榜单","轮播 · 全景","轮播 · 杂志","轮播 · 海报墙"];
    private static readonly string[] Sizes = ["小","中","大"];
    private static ComboBox SizeChoice(int index) => new() { Header = "尺寸", ItemsSource = Sizes,
        HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = index };

    internal readonly record struct Metrics(int Group, double Stride, double ImageWidth, double ImageHeight, double TileHeight);
    internal static Metrics MeasureCards(WidgetShelf s, double width, int total, double scale, double available = 0)
    {
        var layout = s.Layout;
        var size = s.Size;
        scale = Math.Max(1,scale);
        var factor = .78+.22*size;
        var basis = layout switch { 1=>174, 2=>438, 3=>206, 4=>310, 7=>231, _=>270 };
        var count = layout is 5 or 6 ? 1 : Math.Clamp((int)Math.Round(width/(basis*factor*scale)),1,total);
        if (layout == 7 && width >= 290 && total == 2) count = 2;
        var peek = total > count && layout < 5 ? Math.Clamp(width*.065,36,82) : 0;
        var stride = (width-peek)/count;
        var w = layout switch
        {
            2 => Math.Min(Math.Floor(stride*.37),142*factor),
            4 => 78*factor,
            6 => Math.Min(Math.Floor(stride*.50),486*factor),
            _ => stride-12
        };
        var h = layout switch
        {
            0 => Math.Min(252*factor, w*.5625),
            1 => Math.Min(322*factor, w*1.5),
            2 => w*1.44,
            3 => Math.Min(w,240*factor),
            4 => Math.Max(82*factor,76*scale),
            5 => 300*factor,
            6 => 246*factor,
            _ => Math.Min(w*1.55,326*factor)
        };
        // Align adjacent carousel images to one baseline even after rebinding either source.
        if (available > 0 && s.Span < 1000 && layout is 5 or 7)
            h = Math.Clamp(available*.25,214,428) * (1 + .16 * (size - (layout == 5 ? 2 : 1)));
        h = s.ArtHeight > 0 ? s.ArtHeight : Math.Max(82,Math.Round(h));
        var tile = h + (layout is 0 or 1 or 3 ? (s.Caption ? 70 : 44)*scale : 0);
        return new(count,stride,w,h,tile);
    }

    private static Card MakeCard(WidgetMedia item, int n, WidgetShelf section, Metrics m) =>
        new(item, m.ImageWidth, m.ImageHeight,section.Layout,section.Caption,section.Numbered || section.Layout == 4 ? $"{n+1:00}" : "");

    private Viewbox Preview(ComboBox choice, ComboBox size, CheckBox number, CheckBox caption, WidgetShelf section, WidgetMedia[] samples)
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        var viewer = new Viewbox {
            MaxHeight = 180, HorizontalAlignment = HorizontalAlignment.Left, Child = strip };
        void Update()
        {
            if (choice.SelectedIndex < 0 || size.SelectedIndex < 0) return;
            var s = section with { Layout = choice.SelectedIndex, Size = size.SelectedIndex, Numbered = number.IsChecked == true,
                Caption = caption.IsChecked == true, ArtHeight = 0 };
            var m = MeasureCards(s,610,samples.Length,1);
            strip.Children.Clear();
            foreach (var (item,n) in samples.Take(m.Group).Select((item,n) => (item,n)))
                strip.Children.Add(new ContentControl { Width = m.Stride, Height = m.TileHeight, Content = MakeCard(item,n,s,m),
                    ContentTemplate = (DataTemplate)Resources["ShelfCard"], HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        choice.SelectionChanged += (_,_) => Update();
        size.SelectionChanged += (_,_) => Update();
        number.Click += (_,_) => Update();
        caption.Click += (_,_) => Update();
        Update();
        return viewer;
    }
}