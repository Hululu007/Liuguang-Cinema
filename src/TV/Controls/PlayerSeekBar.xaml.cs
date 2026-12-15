using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Services;
using TV.Services.Playback;
using WinRT;

namespace TV.Controls;

[ComImport]
[Guid("905a0fef-bc53-11df-8c49-001e4fc686da")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IBufferByteAccess
{
    unsafe void Buffer(out byte* value);
}

public sealed partial class PlayerSeekBar : UserControl
{
    private bool _updating;
    private int _inputVersion;
    private readonly SeekThumbnailQueue _thumbnails;
    private uint _scrubPointerId;
    private WriteableBitmap? _reusableBitmap;
    private bool _hasPreviewImage;
    private double _previewX;
    private bool IsPreviewOpen => PreviewShell.Visibility == Visibility.Visible;

    // Keep the scrubber in the player's visual tree, above the clipped glass dock.
    // Opening a separate popup during playback may stall DXGI presentation.
    internal void AttachPreviewLayer(Canvas layer)
    {
        if (ReferenceEquals(PreviewShell.Parent, layer)) return;
        PreviewSlot.Children.Remove(PreviewShell);
        layer.Children.Add(PreviewShell);
        layer.SizeChanged += (_, _) => RefreshPreviewPosition();
        Track.SizeChanged += (_, _) => RefreshPreviewPosition();
    }

    private void RefreshPreviewPosition()
    {
        if (!IsLoaded || !IsPreviewOpen) return;
        if (!IsScrubbing) HidePreview();
        else ShowPreview(Math.Clamp(_previewX, 0, Track.ActualWidth), Track.Value);
    }

    internal Func<long, long, CancellationToken, Task<SeekThumbnail?>>? ThumbnailProvider { set => _thumbnails.Provider = value; }
    internal Func<long, long, SeekThumbnail?>? ThumbnailCachePeek { set => _thumbnails.CachePeek = value; }
    internal Func<bool>? ThumbnailDecodeDeferred { set => _thumbnails.IsDecodeDeferred = value; }
    internal Func<int>? ThumbnailDwellDelayMs { set => _thumbnails.DwellDelayMs = value; }
    internal Action? ThumbnailPrefetchCancel { set => _thumbnails.PrefetchCancel = value; }
    internal Func<bool>? ThumbnailShellEligible { get; set; }

    public PlayerSeekBar()
    {
        _thumbnails = new(DisplayThumbnail, ClearDisplayedThumbnail);
        InitializeComponent();
        PointerFeedback.OnLeave(Track, ReleasePreview);
        Track.AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Track.AddHandler(PointerEnteredEvent, new PointerEventHandler(OnPointerEntered), true);
        Track.AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        Track.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        Track.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), true);
        Track.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnPointerCaptureLost), true);
    }

    public static readonly DependencyProperty PositionProperty = DependencyProperty.Register(
        nameof(Position), typeof(double), typeof(PlayerSeekBar), new PropertyMetadata(0d, OnPlaybackChanged));
    public static readonly DependencyProperty DurationProperty = DependencyProperty.Register(
        nameof(Duration), typeof(double), typeof(PlayerSeekBar), new PropertyMetadata(0d, OnPlaybackChanged));
    public static readonly DependencyProperty CanSeekProperty = DependencyProperty.Register(
        nameof(CanSeek), typeof(bool), typeof(PlayerSeekBar), new PropertyMetadata(true, OnPlaybackChanged));

    public double Position { get => (double)GetValue(PositionProperty); set => SetValue(PositionProperty, value); }
    public double Duration { get => (double)GetValue(DurationProperty); set => SetValue(DurationProperty, value); }
    public bool CanSeek { get => (bool)GetValue(CanSeekProperty); set => SetValue(CanSeekProperty, value); }
    public bool IsScrubbing { get; private set; }

    public event EventHandler? ScrubStarted;
    public event EventHandler<double>? ScrubMoved;
    public event EventHandler? ScrubCanceled;
    public event EventHandler<double>? SeekRequested;

    internal static string FormatTime(TimeSpan time) => time.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}")
        : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

    private static void OnPlaybackChanged(DependencyObject control, DependencyPropertyChangedEventArgs args) =>
        ((PlayerSeekBar)control).UpdatePlayback();

    private void UpdatePlayback()
    {
        if (Track is null) return;
        _updating = true;
        try
        {
            Track.Maximum = Math.Max(1, Duration);
            Track.IsEnabled = CanSeek && Duration > 0;
            if (!Track.IsEnabled && IsScrubbing) CancelScrub();
            TotalTime.Text = Duration > 0 ? FormatTime(TimeSpan.FromMilliseconds(Duration)) : "—";
            if (IsScrubbing) return;
            Track.Value = Math.Clamp(Position, 0, Track.Maximum);
            CurrentTime.Text = FormatTime(TimeSpan.FromMilliseconds(Math.Max(0, Position)));
        }
        finally { _updating = false; }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(Track);
        if (!Track.IsEnabled || IsScrubbing || point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        _inputVersion++;
        _scrubPointerId = point.PointerId;
        IsScrubbing = true;
        ScrubStarted?.Invoke(this, EventArgs.Empty);
        ShowPreview(point.Position.X, Track.Value);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!IsScrubbing || args.Pointer.PointerId != _scrubPointerId) return;
        IsScrubbing = false;
        _inputVersion++;
        HidePreview();
        if (Track.IsEnabled) SeekRequested?.Invoke(this, Track.Value);
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        if (IsScrubbing && args.Pointer.PointerId == _scrubPointerId) CancelScrub();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (!IsScrubbing || args.Pointer.PointerId != _scrubPointerId) return;
        var version = _inputVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsScrubbing && version == _inputVersion) CancelScrub();
        });
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (!Track.IsEnabled || Track.ActualWidth < 1) return;
        var x = args.GetCurrentPoint(Track).Position.X;
        ShowPreview(x, explicitTimeMs: null);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!Track.IsEnabled || Track.ActualWidth < 1) return;
        var x = args.GetCurrentPoint(Track).Position.X;
        ShowPreview(x, explicitTimeMs: IsScrubbing ? Track.Value : null);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs args) => ReleasePreview();

    private void ReleasePreview()
    {
        if (!IsScrubbing && IsPreviewOpen) HidePreview();
    }

    internal void SyncMousePreview(Windows.Foundation.Point? clientDip)
    {
        if (IsScrubbing || Track is null) return;
        if (clientDip is { } pointer && Track.IsEnabled && Track.ActualWidth >= 1 && Track.ActualHeight >= 1)
        {
            var rect = Track.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, Track.ActualWidth, Track.ActualHeight));
            if (rect.Contains(pointer))
            {
                var x = pointer.X - rect.X;
                if (!IsPreviewOpen || Math.Abs(x - _previewX) >= 1) ShowPreview(x, explicitTimeMs: null);
                else _thumbnails.Request((long)SeekPreviewPlacement.PositionFromPointer(x, Track.ActualWidth, Duration), (long)Duration);
                return;
            }
        }
        if (IsPreviewOpen) HidePreview();
    }

    private void OnValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_updating || Track is null || !Track.IsEnabled) return;
        var target = args.NewValue;
        CurrentTime.Text = FormatTime(TimeSpan.FromMilliseconds(target));
        if (IsScrubbing)
        {
            ScrubMoved?.Invoke(this, target);
            var pointerX = SeekPreviewPlacement.PointerFromPosition(target, Track.ActualWidth, Duration);
            ShowPreview(pointerX, explicitTimeMs: target);
            return;
        }
        // 某些点击先产生 ValueChanged，再路由 PointerPressed。等待当前输入结束，避免提交两次。
        var version = ++_inputVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (version == _inputVersion && Track.IsEnabled) SeekRequested?.Invoke(this, target);
        });
    }

    private void ShowPreview(double x, double? explicitTimeMs)
    {
        if (XamlRoot is null || Track.ActualWidth < 1 || Duration <= 0) return;
        _previewX = x;
        var rawMs = explicitTimeMs ?? SeekPreviewPlacement.PositionFromPointer(x, Track.ActualWidth, Duration);
        var timeText = FormatTime(TimeSpan.FromMilliseconds(Math.Max(0, rawMs)));
        if (PreviewTime.Text != timeText) PreviewTime.Text = timeText;

        ApplyPreviewLayout(x, rawMs, timeText);
        if (!IsPreviewOpen) PreviewShell.Visibility = Visibility.Visible;

        _thumbnails.Request((long)Math.Max(0, rawMs), (long)Duration);
    }

    private void ApplyPreviewLayout(double pointerX, double timeMs, string timeText)
    {
        var showCard = _hasPreviewImage || ThumbnailShellEligible?.Invoke() == true;
        var desiredHostVis = showCard ? Visibility.Visible : Visibility.Collapsed;
        if (PreviewImageHost.Visibility != desiredHostVis) PreviewImageHost.Visibility = desiredHostVis;
        var leftSlack = Math.Max(48.0, CurrentTime.ActualWidth + 8.0);
        var rightSlack = Math.Max(48.0, TotalTime.ActualWidth + 8.0);
        var layout = SeekPreviewPlacement.Compute(
            pointerX, Track.ActualWidth, Duration, showCard, timeText,
            leftSlack, rightSlack, explicitTimeMs: timeMs);

        if (Math.Abs(Preview.Width - layout.PreviewWidth) > 0.5) Preview.Width = layout.PreviewWidth;
        if (Math.Abs(Preview.Height - layout.PreviewHeight) > 0.5) Preview.Height = layout.PreviewHeight;
        if (Track.IsLoaded && PreviewShell.Parent is Canvas { IsLoaded: true } layer &&
            ReferenceEquals(Track.XamlRoot, layer.XamlRoot))
        {
            var origin = Track.TransformToVisual(layer).TransformPoint(default);
            PreviewPosition.X = Math.Clamp(origin.X + layout.HorizontalOffset, 0, Math.Max(0, layer.ActualWidth - layout.PreviewWidth));
            PreviewPosition.Y = Math.Max(0, origin.Y + layout.VerticalOffset);
        }
        PreviewCaret.Margin = new Thickness(layout.CaretOffsetX, 0, 0, 0);
    }

    private void DisplayThumbnail(SeekThumbnail frame)
    {
#if WINUI_PLAYBACK_QA
        _testFrameTime = frame.TimestampMs;
#endif
        if (_reusableBitmap is null || _reusableBitmap.PixelWidth != frame.Width || _reusableBitmap.PixelHeight != frame.Height)
        {
            _reusableBitmap = new WriteableBitmap(frame.Width, frame.Height);
            PreviewImage.Source = _reusableBitmap;
        }
        CopyPixelsFast(_reusableBitmap, frame.Bgra);
        _reusableBitmap.Invalidate();

        _hasPreviewImage = true;
        PreviewImageHost.Visibility = Visibility.Visible;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        PreviewImage.Opacity = 1;
        var currentMs = SeekPreviewPlacement.PositionFromPointer(_previewX, Track.ActualWidth, Duration);
        ApplyPreviewLayout(_previewX, IsScrubbing ? Track.Value : currentMs, PreviewTime.Text);
    }

    private static unsafe void CopyPixelsFast(WriteableBitmap bitmap, byte[] source)
    {
        try
        {
            var access = bitmap.PixelBuffer.As<IBufferByteAccess>();
            access.Buffer(out var dest);
            var maxCopy = Math.Min((long)bitmap.PixelBuffer.Capacity, source.LongLength);
            if (dest != null && maxCopy > 0)
            {
                fixed (byte* src = source)
                    Buffer.MemoryCopy(src, dest, maxCopy, maxCopy);
                return;
            }
        }
        catch { }
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Write(source, 0, (int)Math.Min((long)bitmap.PixelBuffer.Capacity, source.LongLength));
    }

    private void ClearDisplayedThumbnail()
    {
        _hasPreviewImage = false;
        PreviewImage.Opacity = 0;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        var showCard = ThumbnailShellEligible?.Invoke() == true;
        PreviewImageHost.Visibility = showCard ? Visibility.Visible : Visibility.Collapsed;
        var timeMs = IsScrubbing ? Track.Value : SeekPreviewPlacement.PositionFromPointer(_previewX, Track.ActualWidth, Duration);
        ApplyPreviewLayout(_previewX, timeMs, PreviewTime.Text);
    }

    internal void HidePreview()
    {
        PreviewShell.Visibility = Visibility.Collapsed;
        CancelThumbnail(releaseBitmap: false, invalidateMedia: false);
    }

    internal void NotifyPlaybackPaused() => _thumbnails.ClearBackoff();

    private void CancelThumbnail(bool releaseBitmap, bool invalidateMedia)
    {
        if (invalidateMedia) _thumbnails.InvalidateMedia();
        else _thumbnails.Reset();
        ClearDisplayedThumbnail();
        if (releaseBitmap)
        {
            PreviewImage.Source = null;
            _reusableBitmap = null;
        }
    }

    /// <summary>Called on episode/media/quality change or page unload to drop stale thumbnails immediately.</summary>
    internal void ResetPreview()
    {
        PreviewShell.Visibility = Visibility.Collapsed;
        CancelThumbnail(releaseBitmap: true, invalidateMedia: true);
    }

    internal void CancelScrub()
    {
        _inputVersion++;
        var wasScrubbing = IsScrubbing;
        IsScrubbing = false;
        ResetPreview();
        if (wasScrubbing)
        {
            UpdatePlayback();
            ScrubCanceled?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => CancelScrub();
}
