using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TV.Controls;
using TV.Services.Widgets;
using Windows.Foundation;

namespace TV.Views;

public sealed partial class WidgetBoardPage
{
    private static readonly int[] SnapPoints = [250,333,420,500,580,667,750,1000];
    private WidgetBoard? _draft;
    private readonly Dictionary<FrameworkElement, WidgetShelf> _slots = [];
    private double Available => Math.Max(240, ActualWidth - (DesktopSpacing.Edge(ActualWidth)*2) - 3);

    private void UpdateEditor()
    {
        var edit = _draft != null;
        Toolbar.Visibility = Visibility.Visible;
        foreach (var item in Toolbar.Children) item.Visibility = edit ? Visibility.Collapsed : Visibility.Visible;
        Apply.Visibility = Cancel.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        Heading.Text = edit ? "编辑布局" : "我的频道";
    }

    private void OnArrange(object sender, RoutedEventArgs e) => BeginEdit();

    private void BeginEdit()
    {
        if (_draft != null || Current is not { } page || _writing) return;
        _draft = page;
        Render(_data);
    }

    private async void OnApply(object sender, RoutedEventArgs args)
    {
        if (_draft == null || _writing) return;
        var next = _draft;
        _draft = null;
        await ReplaceAsync(next);
    }

    private void OnCancelEdit(object sender, RoutedEventArgs args)
    {
        if (_writing) return;
        _draft = null;
        Render(_data);
    }

    private static int DefaultSpan(int size) => size switch { 0 => 333, 1 => 500, _ => 1000 };

    private static double SlotWidth(double available, int span)
    {
        var target = (available + 4) * Math.Clamp(span, 200, 1000) / 1000 - 4;
        return Math.Floor(Math.Clamp(target, Math.Min(available, 324), available));
    }

    private void ArrangeSlot(StackPanel host, WidgetShelf shelf, int index)
    {
        _slots[host] = shelf;
        void Sizing() => host.Width = SlotWidth(Available, _slots[host].Span);
        Sizing();
        _resize.Add(Sizing);
        var menu = new MenuFlyout();
        void Entry(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_,_) => action();
            menu.Items.Add(item);
        }
        if (_draft == null)
        {
            Entry("进入编辑模式", BeginEdit);
            Entry("编辑小部件", () => Configure(index));
        }
        else
        {
            Entry("恢复默认尺寸", () => { ResizeSlot(host,index,DefaultSpan(_draft!.Sections[index].Size),0); Render(_data); });
            if (index > 0) Entry("上移", () => Reorder(index,index-1));
            if (index < _draft.Sections.Length-1) Entry("下移", () => Reorder(index,index+1));
            Entry("完成编辑", () => OnApply(this,null!));
        }
        host.ContextFlyout = menu;
    }

    private void ResizeSlot(StackPanel host, int index, int span, int height)
    {
        if (_draft == null) return;
        var sections = _draft.Sections.ToArray();
        var shelf = sections[index] with { Span = span, ArtHeight = height };
        sections[index] = shelf;
        _draft = _draft with { Sections = sections };
        _slots[host] = shelf;
        host.Width = SlotWidth(Available,span);
    }

    private void Reorder(int index, int target)
    {
        if (_draft == null || index == target) return;
        var items = _draft.Sections.ToList();
        var moved = items[index];
        items.RemoveAt(index);
        items.Insert(target,moved);
        _draft = _draft with { Sections = items.ToArray() };
        Render(_data);
    }

    private void AddHandles(StackPanel host, Grid bar, Grid area, int index)
    {
        if (_draft == null) return;
        host.BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(190,82,135,247));
        host.BorderThickness = new Thickness(1);
        host.CornerRadius = new CornerRadius(14);
        host.Padding = new Thickness(9);
        bar.Children.Clear();
        var grip = ActionButton("拖动位置", () => { });
        grip.HorizontalAlignment = HorizontalAlignment.Stretch;
        grip.Content = "⠿   " + _draft.Sections[index].Title;
        ToolTipService.SetToolTip(grip, "拖动调整位置");
        var corner = new Border { Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(36,99,138,200)),
            Padding = new Thickness(16,10,16,10), CornerRadius = new CornerRadius(10),
            Child = new TextBlock { Text = "↘  调整尺寸", Style = StyleFor("SecondaryText"), IsHitTestVisible = false } };
        ToolTipService.SetToolTip(corner, "左右调整宽度，上下调整高度");
        Grid.SetColumn(corner,1);
        bar.Children.Add(grip);
        bar.Children.Add(corner);
        area.IsHitTestVisible = false;
        area.IsTabStop = false;
        void Attach(FrameworkElement handle, bool resize)
        {
            var translation = new TranslateTransform();
            Point start = default;
            uint? pointer = null;
            double width = 0, art = 0;
            handle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_,e) =>
            {
                if (pointer != null || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
                if (!handle.CapturePointer(e.Pointer) && !handle.PointerCaptures.Any(p => p.PointerId == e.Pointer.PointerId)) return;
#if WINUI_PLAYBACK_QA
                Services.Diagnostics.Log($"Board drag started resize={resize}, index={index}");
#endif
                pointer = e.Pointer.PointerId;
                start = e.GetCurrentPoint(Rows).Position;
                width = host.Width;
                art = _slots[host].ArtHeight > 0 ? _slots[host].ArtHeight : Math.Max(96,area.ActualHeight-54);
                host.RenderTransform = translation;
                host.Opacity = .76;
                Canvas.SetZIndex(host,3);
                e.Handled = true;
            }),true);
            handle.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_,e) =>
            {
                if (pointer != e.Pointer.PointerId || _draft == null) return;
                var p = e.GetCurrentPoint(Rows).Position;
                if (resize)
                {
                    ResizeAt(p);
                }
                else { translation.X = p.X-start.X; translation.Y = p.Y-start.Y; }
                e.Handled = true;
            }),true);
            void ResizeAt(Point p)
            {
                if (Math.Abs(p.X-start.X) + Math.Abs(p.Y-start.Y) < 3) return;
                var span = Math.Clamp((int)Math.Round((width+p.X-start.X+4)/(Available+4)*1000),200,1000);
                foreach (var snap in SnapPoints) if (Math.Abs(span-snap)<14) span = snap;
                ResizeSlot(host,index,span,Math.Clamp((int)(art+p.Y-start.Y),88,560));
                area.Height = _slots[host].ArtHeight + 54;
            }
            void Finish(object sender, PointerRoutedEventArgs e)
            {
                if (pointer != e.Pointer.PointerId || _draft == null || !_slots.ContainsKey(host)) return;
                pointer = null;
                var point = e.GetCurrentPoint(Rows).Position;
                if (resize) ResizeAt(point);
#if WINUI_PLAYBACK_QA
                Services.Diagnostics.Log($"Board drag finished resize={resize}, span={_slots[host].Span}, height={_slots[host].ArtHeight}");
#endif
                host.Opacity = 1;
                translation.X = translation.Y = 0;
                Canvas.SetZIndex(host,0);
                handle.ReleasePointerCapture(e.Pointer);
                if (resize) DispatcherQueue.TryEnqueue(() => { if (IsLoaded && _draft != null) Render(_data); });
                else
                {
                    var closest = Rows.Children.OfType<StackPanel>().Select((item,at) =>
                    {
                        var rect = item.TransformToVisual(Rows).TransformBounds(new Rect(0,0,item.ActualWidth,item.ActualHeight));
                        var dx = point.X-Math.Clamp(point.X,rect.Left,rect.Right);
                        var dy = point.Y-Math.Clamp(point.Y,rect.Top,rect.Bottom);
                        return (at, distance: dx*dx+dy*dy);
                    }).MinBy(t => t.distance);
                    DispatcherQueue.TryEnqueue(() => { if (IsLoaded && _draft != null) Reorder(index,closest.at); });
                }
            }
            handle.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler(Finish),true);
            handle.PointerCaptureLost += Finish;
            handle.PointerCanceled += Finish;
        }
        Attach(grip,false);
        Attach(corner,true);
    }
}