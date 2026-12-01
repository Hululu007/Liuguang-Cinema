using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using TV.Services;
using TV.Services.Playback;

namespace TV.Controls;

public sealed partial class PlayerSeekBar : UserControl
{
    private bool _updating;
    private int _inputVersion;
    private int _thumbnailGeneration;
    private long _thumbnailBucket = -1;
    private CancellationTokenSource? _thumbnailRequest;
    private double _previewX;

    internal Func<long, CancellationToken, Task<SeekThumbnail?>>? ThumbnailProvider { get; set; }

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
        PreviewPopup.IsOpen = false;
        CancelThumbnail();
        if (Track.IsEnabled) SeekRequested?.Invoke(this, Track.Value);
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (!Track.IsEnabled || Track.ActualWidth < 1) return;
        var x = args.GetCurrentPoint(Track).Position.X;
        ShowPreview(x, Math.Clamp(x / Track.ActualWidth, 0, 1) * Duration);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!Track.IsEnabled || Track.ActualWidth < 1) return;
        var x = args.GetCurrentPoint(Track).Position.X;
        ShowPreview(x, IsScrubbing ? Track.Value : Math.Clamp(x / Track.ActualWidth, 0, 1) * Duration);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (IsScrubbing) return;
        PreviewPopup.IsOpen = false;
        CancelThumbnail();
    }

    private void OnValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_updating || Track is null || !Track.IsEnabled) return;
        var target = args.NewValue;
        CurrentTime.Text = FormatTime(TimeSpan.FromMilliseconds(target));
        if (IsScrubbing)
        {
            ScrubMoved?.Invoke(this, target);
            ShowPreview(target / Track.Maximum * Track.ActualWidth, target);
            return;
        }
        // 某些点击先产生 ValueChanged，再路由 PointerPressed。等待当前输入结束，避免提交两次。
        var version = ++_inputVersion;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (version == _inputVersion && Track.IsEnabled) SeekRequested?.Invoke(this, target);
        });
    }

    private void ShowPreview(double x, double milliseconds)
    {
        if (XamlRoot is null) return;
        var time = FormatTime(TimeSpan.FromMilliseconds(milliseconds));
        var width = time.Length > 5 ? 72 : 52;
        if (PreviewTime.Text != time) PreviewTime.Text = time;
        if (Preview.Width != width) Preview.Width = width;
        _previewX = x;
        PreviewPopup.HorizontalOffset = Math.Clamp(x - width / 2d, 0, Math.Max(0, Track.ActualWidth - width));
        PreviewPopup.IsOpen = true;
        QueueThumbnail((long)Math.Max(0, milliseconds));
    }

    private void QueueThumbnail(long milliseconds)
    {
        if (ThumbnailProvider is not { } provider || !Track.IsEnabled) return;
        var bucket = milliseconds / 1000;
        if (bucket == _thumbnailBucket && (_thumbnailRequest is not null || PreviewImage.Source is not null)) return;
        _thumbnailBucket = bucket;
        _thumbnailRequest?.Cancel();
        _thumbnailRequest?.Dispose();
        var request = new CancellationTokenSource();
        _thumbnailRequest = request;
        var generation = ++_thumbnailGeneration;
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        Preview.Height = 24;
        PreviewPopup.VerticalOffset = -30;
        _ = LoadThumbnailAsync(provider, milliseconds, generation, request);
    }

    private async Task LoadThumbnailAsync(Func<long, CancellationToken, Task<SeekThumbnail?>> provider, long milliseconds,
        int generation, CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(180, request.Token);
            var frame = await provider(milliseconds, request.Token);
            if (frame is null || generation != _thumbnailGeneration || request.IsCancellationRequested) return;
            var bitmap = new WriteableBitmap(frame.Width, frame.Height);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(frame.Bgra, 0, frame.Bgra.Length);
            bitmap.Invalidate();
            PreviewImage.Source = bitmap;
            PreviewImage.Visibility = Visibility.Visible;
            Preview.Width = 192;
            Preview.Height = 132;
            PreviewPopup.HorizontalOffset = Math.Clamp(_previewX - 96, 0, Math.Max(0, Track.ActualWidth - 192));
            PreviewPopup.VerticalOffset = -140;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Diagnostics.Log($"进度缩略图显示失败: {ex.GetType().Name}"); }
        finally
        {
            if (ReferenceEquals(_thumbnailRequest, request)) _thumbnailRequest = null;
            request.Dispose();
        }
    }

    private void CancelThumbnail()
    {
        _thumbnailGeneration++;
        _thumbnailBucket = -1;
        _thumbnailRequest?.Cancel();
        _thumbnailRequest?.Dispose();
        _thumbnailRequest = null;
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
    }

    internal void CancelScrub()
    {
        _inputVersion++;
        IsScrubbing = false;
        PreviewPopup.IsOpen = false;
        CancelThumbnail();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => CancelScrub();
}
