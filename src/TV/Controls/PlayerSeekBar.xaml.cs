using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using TV.Services;
using TV.Services.Playback;

namespace TV.Controls;

public sealed partial class PlayerSeekBar : UserControl
{
    private bool _updating;
    private int _inputVersion;
    private int _thumbnailGeneration;
    private long _thumbnailBucketMs = -1;
    private CancellationTokenSource? _thumbnailRequest;
    private WriteableBitmap? _reusableBitmap;
    private bool _hasPreviewImage;
    private double _previewX;

    internal Func<long, long, CancellationToken, Task<SeekThumbnail?>>? ThumbnailProvider { get; set; }
    internal Func<long, long, SeekThumbnail?>? ThumbnailCachePeek { get; set; }

    public PlayerSeekBar()
    {
        InitializeComponent();
        Track.AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        Track.AddHandler(PointerEnteredEvent, new PointerEventHandler(OnPointerEntered), true);
        Track.AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        var released = new PointerEventHandler(OnPointerReleased);
        Track.AddHandler(PointerReleasedEvent, released, true);
        Track.AddHandler(PointerCanceledEvent, released, true);
        Track.AddHandler(PointerCaptureLostEvent, released, true);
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
        IsScrubbing = true;
        ScrubStarted?.Invoke(this, EventArgs.Empty);
        ShowPreview(point.Position.X, Track.Value);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!IsScrubbing) return;
        IsScrubbing = false;
        _inputVersion++;
        HidePreview();
        if (Track.IsEnabled) SeekRequested?.Invoke(this, Track.Value);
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

    private void OnPointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (IsScrubbing) return;
        HidePreview();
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
        if (!PreviewPopup.IsOpen) PreviewPopup.IsOpen = true;

        QueueThumbnail((long)Math.Max(0, rawMs));
    }

    private void ApplyPreviewLayout(double pointerX, double timeMs, string timeText)
    {
        var leftSlack = Math.Max(48.0, CurrentTime.ActualWidth + 8.0);
        var rightSlack = Math.Max(48.0, TotalTime.ActualWidth + 8.0);
        var layout = SeekPreviewPlacement.Compute(
            pointerX, Track.ActualWidth, Duration, _hasPreviewImage, timeText,
            leftSlack, rightSlack, explicitTimeMs: timeMs);

        if (Math.Abs(Preview.Width - layout.PreviewWidth) > 0.5) Preview.Width = layout.PreviewWidth;
        if (Math.Abs(Preview.Height - layout.PreviewHeight) > 0.5) Preview.Height = layout.PreviewHeight;
        PreviewPopup.HorizontalOffset = layout.HorizontalOffset;
        PreviewPopup.VerticalOffset = layout.VerticalOffset;
        PreviewCaret.Margin = new Thickness(layout.CaretOffsetX, 0, 0, 0);
    }

    private void QueueThumbnail(long milliseconds)
    {
        if (ThumbnailProvider is not { } provider || !Track.IsEnabled || Duration <= 0) return;
        var durationMs = (long)Math.Max(0, Duration);
        var bucketMs = SeekThumbnailService.QuantizeBucketMs(milliseconds, durationMs);
        if (bucketMs == _thumbnailBucketMs && (_thumbnailRequest is not null || _hasPreviewImage)) return;

        // Instant zero-latency fast path when target bucket is already warm in LRU cache!
        if (ThumbnailCachePeek?.Invoke(milliseconds, durationMs) is { } cached)
        {
            _thumbnailBucketMs = bucketMs;
            CancelPendingRequestOnly();
            DisplayThumbnail(cached);
            return;
        }

        _thumbnailBucketMs = bucketMs;
        CancelPendingRequestOnly();
        var request = new CancellationTokenSource();
        _thumbnailRequest = request;
        var generation = ++_thumbnailGeneration;
        // Keep the existing thumbnail image visible (with subtle progress filament) while next bucket loads -> ZERO flicker!
        if (_hasPreviewImage) PreviewLoadingBar.Visibility = Visibility.Visible;
        _ = LoadThumbnailAsync(provider, milliseconds, durationMs, generation, request);
    }

    private async Task LoadThumbnailAsync(
        Func<long, long, CancellationToken, Task<SeekThumbnail?>> provider,
        long milliseconds,
        long durationMs,
        int generation,
        CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(IsScrubbing ? 120 : 85, request.Token);
            var frame = await provider(milliseconds, durationMs, request.Token);
            if (generation != _thumbnailGeneration || request.IsCancellationRequested || !PreviewPopup.IsOpen) return;
            PreviewLoadingBar.Visibility = Visibility.Collapsed;
            if (frame is null) return;
            DisplayThumbnail(frame);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"进度缩略图显示失败: {ex.GetType().Name}"); }
        finally
        {
            if (ReferenceEquals(_thumbnailRequest, request))
            {
                _thumbnailRequest = null;
                PreviewLoadingBar.Visibility = Visibility.Collapsed;
            }
            request.Dispose();
        }
    }

    private void DisplayThumbnail(SeekThumbnail frame)
    {
        if (_reusableBitmap is null || _reusableBitmap.PixelWidth != frame.Width || _reusableBitmap.PixelHeight != frame.Height)
        {
            _reusableBitmap = new WriteableBitmap(frame.Width, frame.Height);
            PreviewImage.Source = _reusableBitmap;
        }
        using (var stream = _reusableBitmap.PixelBuffer.AsStream())
            stream.Write(frame.Bgra, 0, frame.Bgra.Length);
        _reusableBitmap.Invalidate();

        if (!_hasPreviewImage)
        {
            _hasPreviewImage = true;
            PreviewImageHost.Visibility = Visibility.Visible;
        }
        PreviewLoadingBar.Visibility = Visibility.Collapsed;
        var currentMs = SeekPreviewPlacement.PositionFromPointer(_previewX, Track.ActualWidth, Duration);
        ApplyPreviewLayout(_previewX, IsScrubbing ? Track.Value : currentMs, PreviewTime.Text);
    }

    private void CancelPendingRequestOnly()
    {
        _thumbnailRequest?.Cancel();
        _thumbnailRequest?.Dispose();
        _thumbnailRequest = null;
    }

    private void HidePreview()
    {
        PreviewPopup.IsOpen = false;
        CancelThumbnail(releaseBitmap: false);
    }

    private void CancelThumbnail(bool releaseBitmap)
    {
        _thumbnailGeneration++;
        _thumbnailBucketMs = -1;
        CancelPendingRequestOnly();
        PreviewLoadingBar.Visibility = Visibility.Collapsed;
        if (releaseBitmap)
        {
            _hasPreviewImage = false;
            PreviewImageHost.Visibility = Visibility.Collapsed;
            PreviewImage.Source = null;
            _reusableBitmap = null;
        }
    }

    /// <summary>Called on episode/media/quality change or page unload to drop stale thumbnails immediately.</summary>
    internal void ResetPreview()
    {
        PreviewPopup.IsOpen = false;
        CancelThumbnail(releaseBitmap: true);
    }

    internal void CancelScrub()
    {
        _inputVersion++;
        IsScrubbing = false;
        ResetPreview();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => CancelScrub();
}
