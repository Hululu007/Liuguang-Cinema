using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;

namespace TV.Controls;

// The mouse and track are one passive affordance. They take no keyboard focus.
public sealed class ShelfIndicator : StackPanel
{
    private readonly Border _thumb;
    private readonly TranslateTransform _offset = new();
    private ScrollViewer? _scroll;
    private FrameworkElement? _host;
    private bool _overflow;
    private const double TrackWidth = 76;

    public ShelfIndicator()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        Spacing = 9;
        Opacity = .74;
        Visibility = Visibility.Collapsed;
        var ink = new SolidColorBrush();
        var outline = new Border { Width = 15, Height = 22, CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1.55), BorderBrush = ink,
            Child = new Border { Width = 2.5, Height = 6, CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0,3,0,0), Background = ink } };
        Children.Add(outline);
        var track = new Grid { Width = TrackWidth, Height = 4, VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(new Border { Background = ink, Opacity = .19, CornerRadius = new CornerRadius(2) });
        _thumb = new Border { HorizontalAlignment = HorizontalAlignment.Left, Background = ink,
            RenderTransform = _offset, CornerRadius = new CornerRadius(2) };
        track.Children.Add(_thumb);
        Children.Add(track);
        ToolTipService.SetToolTip(this,"在卡片上滚动滚轮即可横向浏览");
        void Tint() => ink.Color = ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.MidnightBlue;
        ActualThemeChanged += (_,_) => Tint();
        Tint();
    }

    internal void Bind(ListView host)
    {
        if (ReferenceEquals(_host,host)) return;
        if (_host != null)
        {
            _host.Loaded -= Attach;
            _host.Unloaded -= Detach;
            _host.SizeChanged -= Size;
            Disconnect();
        }
        _host = host;
        AutomationProperties.SetHelpText(host,"滚轮横滑，方向键选片");
        ScrollWheelBehavior.SetHorizontalWheelMode(host,HorizontalWheelMode.Direct);
        host.Loaded += Attach;
        host.Unloaded += Detach;
        host.SizeChanged += Size;
        if (host.IsLoaded) Connect();
    }

    private void Attach(object sender,RoutedEventArgs e) => Connect();
    private void Detach(object sender,RoutedEventArgs e) => Disconnect();
    private void Size(object sender,SizeChangedEventArgs e) => Connect();
    private void Connect()
    {
        if (_host == null || !_host.IsLoaded) return;
        var scroll = VisualTreeHelpers.FindDescendant<ScrollViewer>(_host);
        if (_scroll != scroll)
        {
            Disconnect();
            _scroll = scroll;
            if (scroll != null)
            {
                scroll.ViewChanged += OnMove;
                scroll.SizeChanged += Size;
            }
        }
        Update();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,Update);
    }
    internal void Refresh(bool overflow)
    {
        _overflow = overflow;
        if (_host != null) ScrollWheelBehavior.SetHorizontalWheelMode(_host,overflow ? HorizontalWheelMode.Direct : HorizontalWheelMode.None);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,Connect);
    }
    private void Disconnect()
    {
        if (_scroll != null)
        {
            _scroll.ViewChanged -= OnMove;
            _scroll.SizeChanged -= Size;
            _scroll = null;
        }
        Visibility = Visibility.Collapsed;
    }
    private void OnMove(object? sender,ScrollViewerViewChangedEventArgs e) => Update();
    private void Update()
    {
        if (_scroll == null) return;
        var span = _scroll.ScrollableWidth;
        var show = _overflow && span > 1 && _scroll.ViewportWidth > 0;
        var state = show ? Visibility.Visible : Visibility.Collapsed;
        if (Visibility != state) Visibility = state;
        if (!show) return;
        var width = Math.Clamp(TrackWidth * _scroll.ViewportWidth / _scroll.ExtentWidth, 12, TrackWidth-5);
        if (_thumb.Width != width) _thumb.Width = width;
        var x = (TrackWidth-width) * Math.Clamp(_scroll.HorizontalOffset / span,0,1);
        if (Math.Abs(x-_offset.X) > .05) _offset.X = x;
    }
}