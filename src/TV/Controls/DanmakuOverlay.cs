using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using TV.Services.Playback;
using Windows.Foundation;
using Windows.UI;

namespace TV.Controls;

public sealed class DanmakuOverlay : Canvas
{
    private const int MaxRows = 24;
    private const int MaxSpawnsPerTick = 6;
    private const int MaxCandidatesPerTick = 24;
    private const double MaxLateness = 0.65;
    private const double CursorLead = 0.12;
    private const double OffscreenPadding = 12;
    private const double TitleSafeArea = 60;
    private const double TransportSafeArea = 106;

    private sealed class DanmakuNode
    {
        public DanmakuNode()
        {
            Shadow = new TextBlock
            {
                IsHitTestVisible = false,
                Foreground = ShadowBrush,
                RenderTransform = new TranslateTransform { X = 1.2, Y = 1.2 }
            };
            Label = new TextBlock { IsHitTestVisible = false };
            Root = new Grid
            {
                IsHitTestVisible = false,
                Children = { Shadow, Label }
            };
        }

        public Grid Root { get; }
        public TextBlock Shadow { get; }
        public TextBlock Label { get; }
        public Visual? Visual { get; set; }
        public DanmakuEntry Entry = null!;
        public int Row;
        public double Started;
        public double Duration;
        public double Width;
        public int AppliedFontSize;
        public bool AppliedBold;
    }

    private struct Row
    {
        public DanmakuNode? Tail;
        public int Count;
    }

    private static readonly SolidColorBrush ShadowBrush = new(Color.FromArgb(204, 0, 0, 0));
    private static readonly Size InfiniteSize = new(double.PositiveInfinity, double.PositiveInfinity);

    private readonly List<DanmakuNode> _active = new(180);
    private readonly Row[] _rows = new Row[MaxRows];
    private readonly Stack<DanmakuNode> _pool = new(180);
    private readonly Dictionary<string, double> _textWidths = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, SolidColorBrush> _brushes = [];
    private readonly RectangleGeometry _clip = new();
    private readonly DanmakuClock _clock = new();
    private readonly DispatcherQueueTimer _scheduler;
    private CompositionPropertySet? _positionClock;
    private ScalarKeyFrameAnimation? _positionAnimation;
    private ExpressionAnimation? _scrollAnimation;
    private LinearEasingFunction? _linearEasing;
    private DanmakuMotion _lastComposedMotion;
    private double _clockBase;
    private int _scrollingCount;

    private DanmakuEntry[] _comments = [];
    private DanmakuPreferences _prefs = new();
    private int _next;
    private int _rowCount;
    private int _displayRows;
    private double _width;
    private double _rowStride;
    private double _rowTop;
    private bool _seeking;

    public DanmakuOverlay()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Clip = _clip;
        SizeChanged += OnSizeChanged;
        _scheduler = DispatcherQueue.CreateTimer();
        _scheduler.Interval = TimeSpan.FromMilliseconds(16);
        _scheduler.Tick += OnSchedule;
        Loaded += (_, _) => UpdateRendering();
        Unloaded += (_, _) => ReleasePool();
    }

    public int LoadedCount => _comments.Length;
    public int ActiveCount => _active.Count;

    public void SetPreferences(DanmakuPreferences preferences)
    {
        var previous = _prefs;
        _prefs = preferences.Normalize();
        if (_prefs == previous) return;
        Opacity = _prefs.Opacity;
        var changedMetrics = _prefs.Size != previous.Size || _prefs.Bold != previous.Bold ||
            _prefs.TextOutline != previous.TextOutline;
        if (changedMetrics) _textWidths.Clear();
        if (changedMetrics || _prefs.DisplayArea != previous.DisplayArea) UpdateRows(ActualHeight);
        if (changedMetrics || _prefs.DisplayArea != previous.DisplayArea ||
            _prefs.TimeOffsetSeconds != previous.TimeOffsetSeconds || !_prefs.Enabled)
        {
            ClearActive();
            Reposition();
        }
        else
        {
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                var node = _active[i];
                if (!IsAllowed(node.Entry)) Recycle(i);
                else
                {
                    if (_prefs.Color != previous.Color) ApplyColor(node);
                    if (_prefs.Speed != previous.Speed)
                    {
                        var progress = (_clock.Time - node.Started) / node.Duration;
                        var ratio = node.Entry.Mode == DanmakuMode.Scroll ? previous.Speed / _prefs.Speed
                            : PinnedDuration(_prefs.Speed) / PinnedDuration(previous.Speed);
                        node.Duration *= ratio;
                        node.Started = _clock.Time - progress * node.Duration;
                        Place(node);
                    }
                }
            }
        }

        if (!previous.Enabled && _prefs.Enabled) Reposition();
        UpdateRendering();
    }

    public void SetComments(DanmakuEntry[] comments)
    {
        if (ReferenceEquals(_comments, comments)) return;
        ClearActive();
        _comments = comments;
        Reposition();
        UpdateRendering();
    }

    public void SetPlayingImmediate(bool isPlaying)
    {
        if (isPlaying) return; // Resume on the first confirmed native clock sample.
        _clock.Step(Stopwatch.GetTimestamp());
        _clock.Hold();
        SyncCompositionClock();
        _scheduler.Stop();
    }

    public void NotifySeek()
    {
        _seeking = true;
        _clock.Hold();
        ClearActive();
        _scheduler.Stop();
    }

    internal void SyncPlayback(PlayerSnapshot snapshot, bool buffering, bool positionPending)
    {
        if (positionPending)
        {
            if (!_seeking) NotifySeek();
            return;
        }
        if (_seeking)
        {
            _seeking = false;
            _clock.Reset();
        }

        var now = Stopwatch.GetTimestamp();
        var running = snapshot.IsPlaying && snapshot.State == LibVLCSharp.Shared.VLCState.Playing && !buffering;
        if (_clock.Sync(snapshot.TimeMs / 1000d, snapshot.CapturedAtTimestamp, snapshot.Rate, running, now))
        {
            ClearActive();
            _clockBase = _clock.Time;
            Reposition();
        }

        SyncCompositionClock();
        UpdateRendering();
    }

    public void Clear()
    {
        _scheduler.Stop();
        ClearActive();
        _comments = [];
        _next = 0;
        _clock.Reset();
        _clockBase = 0;
        _seeking = false;
    }

    public void ReleasePool()
    {
        Clear();
        _pool.Clear();
        _textWidths.Clear();
        _brushes.Clear();
        _scrollAnimation?.Dispose();
        _positionAnimation?.Dispose();
        _linearEasing?.Dispose();
        _positionClock?.Dispose();
        _scrollAnimation = null;
        _positionAnimation = null;
        _linearEasing = null;
        _positionClock = null;
    }

    private void UpdateRendering()
    {
        var nearby = _next < _comments.Length && _comments[_next].Seconds <=
            _clock.Time + _prefs.TimeOffsetSeconds + 0.40 * _clock.Rate;
        var shouldRun = IsLoaded && _prefs.Enabled && _clock.Running && _width > 0 && _rowCount > 0 &&
            (_active.Count > 0 || nearby && (_prefs.ShowScroll || _prefs.ShowTop || _prefs.ShowBottom));
        if (shouldRun && !_scheduler.IsRunning) _scheduler.Start();
        else if (!shouldRun && _scheduler.IsRunning) _scheduler.Stop();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        _width = width;
        _clip.Rect = new Rect(0, 0, width, e.NewSize.Height);
        var previousRows = _rowCount;
        UpdateRows(e.NewSize.Height);
        if (previousRows != _rowCount || width <= 0)
        {
            ClearActive();
            Reposition();
        }
        else
        {
            foreach (var node in _active) Place(node);
        }
        UpdateRendering();
    }

    private void UpdateRows(double height)
    {
        var rowHeight = _prefs.Size + 10;
        _rowTop = Math.Min(TitleSafeArea, height * 0.14);
        var bottom = Math.Min(TransportSafeArea, height * 0.21);
        var usable = height - _rowTop - bottom;
        _rowCount = height > 0 ? Math.Clamp((int)(usable / rowHeight), 1, MaxRows) : 0;
        _rowStride = _rowCount > 1 ? (usable - rowHeight) / (_rowCount - 1) : rowHeight;
        _displayRows = Math.Min(_rowCount, Math.Max(1, (int)Math.Ceiling(_rowCount * _prefs.DisplayArea)));
    }

    private void OnSchedule(DispatcherQueueTimer sender, object args)
    {
        _clock.Step(Stopwatch.GetTimestamp());
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var node = _active[i];
            if (_clock.Time - node.Started >= node.Duration) Recycle(i);
        }

        var due = _clock.Time + _prefs.TimeOffsetSeconds;
        if (_next < _comments.Length && _comments[_next].Seconds < due - MaxLateness)
            _next = DanmakuTimeline.LowerBound(_comments, _next, due - MaxLateness);

        var maxOnScreen = _prefs.Density switch { 0 => 25, 1 => 60, 2 => 110, _ => 180 };
        var spawned = 0;
        for (var tried = 0; tried < MaxCandidatesPerTick && spawned < MaxSpawnsPerTick && _active.Count < maxOnScreen &&
            _next < _comments.Length && _comments[_next].Seconds <= due; tried++)
        {
            var entry = _comments[_next++];
            if (IsAllowed(entry) && TrySpawn(entry)) spawned++;
        }

        UpdateRendering();
    }

    private bool TrySpawn(DanmakuEntry entry)
    {
        var scroll = entry.Mode == DanmakuMode.Scroll;
        var bottom = entry.Mode == DanmakuMode.Bottom;
        var gap = 22 + (3 - _prefs.Density) * 16;
        DanmakuNode? node = null;
        for (var i = 0; i < _displayRows; i++)
        {
            var row = bottom ? _rowCount - i - 1 : i;
            ref var lane = ref _rows[row];
            if (lane.Count > 0)
            {
                if (!scroll || lane.Tail is not { Entry.Mode: DanmakuMode.Scroll } tail ||
                    PositionX(tail) + tail.Width + gap > _width) continue;
                node ??= PrepareNode(entry);
                if (!DanmakuTimeline.CanEnterLane(_width, PositionX(tail) + tail.Width, TravelSpeed(tail), TravelSpeed(node), gap))
                    continue;
            }
            node ??= PrepareNode(entry);
            node.Row = row;
            lane.Tail = node;
            lane.Count++;
            _active.Add(node);
            Children.Add(node.Root);
            if (scroll && _scrollingCount++ == 0)
            {
                EnsureCompositionClock();
                SyncCompositionClock(force: true);
            }
            Place(node);
            return true;
        }
        if (node is not null) ReturnToPool(node);
        return false;
    }

    private DanmakuNode PrepareNode(DanmakuEntry entry)
    {
        var node = _pool.TryPop(out var pooled) ? pooled : new DanmakuNode();
        node.Entry = entry;
        node.Label.Text = entry.Text;
        node.Shadow.Text = _prefs.TextOutline ? entry.Text : "";
        node.Shadow.Visibility = _prefs.TextOutline ? Visibility.Visible : Visibility.Collapsed;
        if (node.AppliedFontSize != _prefs.Size || node.AppliedBold != _prefs.Bold)
        {
            node.AppliedFontSize = _prefs.Size;
            node.AppliedBold = _prefs.Bold;
            node.Label.FontSize = node.Shadow.FontSize = _prefs.Size;
            node.Label.FontWeight = node.Shadow.FontWeight = _prefs.Bold ? FontWeights.SemiBold : FontWeights.Normal;
        }
        ApplyColor(node);
        if (!_textWidths.TryGetValue(entry.Text, out var width))
        {
            node.Root.Measure(InfiniteSize);
            width = Math.Max(20, node.Root.DesiredSize.Width);
            if (_textWidths.Count == 768) _textWidths.Clear();
            _textWidths.Add(entry.Text, width);
        }

        node.Started = _clock.Time;
        node.Width = width;
        node.Duration = entry.Mode == DanmakuMode.Scroll
            ? 8.2 * Math.Clamp(_width / 1280, 0.72, 1.35) /
                (_prefs.Speed * Math.Clamp(1 + width / (_width * 2.5), 1, 1.28))
            : PinnedDuration(_prefs.Speed);
        return node;
    }

    private static double PinnedDuration(double speed) => 4 / Math.Clamp(speed, 0.75, 1.5);

    private double TravelSpeed(DanmakuNode node) => (_width + node.Width + OffscreenPadding) / node.Duration;

    private double PositionX(DanmakuNode node) => node.Entry.Mode == DanmakuMode.Scroll
        ? _width - (_clock.Time - node.Started) * TravelSpeed(node)
        : Math.Max(8, (_width - node.Width) * 0.5);

    private void EnsureCompositionClock()
    {
        if (_positionClock is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _positionClock = compositor.CreatePropertySet();
        _positionClock.InsertScalar("Position", (float)(_clock.Time - _clockBase));
        _positionAnimation = compositor.CreateScalarKeyFrameAnimation();
        _linearEasing = compositor.CreateLinearEasingFunction();
        _scrollAnimation = compositor.CreateExpressionAnimation(
            "Vector3(edge - (timeline.Position - begin) * velocity, row, 0.0)");
        _scrollAnimation.SetReferenceParameter("timeline", _positionClock);
    }

    private void SyncCompositionClock(bool force = false)
    {
        var motion = _clock.Motion;
        if (_scrollingCount == 0 || _positionClock is null || !force && motion == _lastComposedMotion) return;
        _lastComposedMotion = motion;
        var now = Stopwatch.GetTimestamp();
        var current = (float)(motion.At(now) - _clockBase);
        var remaining = motion.DurationSeconds - motion.Elapsed(now);
        _positionClock.StopAnimation("Position");
        _positionClock.InsertScalar("Position", current);
        if (!_clock.Running || remaining < 0.003 || _positionAnimation is not { } animation) return;
        animation.Duration = TimeSpan.FromSeconds(remaining);
        animation.InsertKeyFrame(0, current, _linearEasing);
        animation.InsertKeyFrame(1, (float)(motion.To - _clockBase), _linearEasing);
        _positionClock.StartAnimation("Position", animation);
    }

    private void Place(DanmakuNode node)
    {
        if (node.Visual is null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(node.Root, true);
            node.Visual = ElementCompositionPreview.GetElementVisual(node.Root);
        }
        var y = (float)(_rowTop + node.Row * _rowStride);
        if (node.Entry.Mode != DanmakuMode.Scroll || _scrollAnimation is not { } animation)
        {
            node.Visual.Properties.InsertVector3("Translation", new((float)PositionX(node), y, 0));
            return;
        }

        animation.SetScalarParameter("edge", (float)_width);
        animation.SetScalarParameter("begin", (float)(node.Started - _clockBase));
        animation.SetScalarParameter("velocity", (float)TravelSpeed(node));
        animation.SetScalarParameter("row", y);
        node.Visual.StartAnimation("Translation", animation);
    }

    private bool IsAllowed(DanmakuEntry entry) => (_prefs.ShowColor || entry.Rgb == 0xFFFFFF) && entry.Mode switch
    {
        DanmakuMode.Top => _prefs.ShowTop,
        DanmakuMode.Bottom => _prefs.ShowBottom,
        _ => _prefs.ShowScroll
    };

    private void ApplyColor(DanmakuNode node)
    {
        var rgb = _prefs.Color switch
        {
            1 => 0xFFFFFFu,
            2 => 0xFFD18Au,
            3 => 0xA7B8FFu,
            _ => node.Entry.Rgb
        };
        if (!_brushes.TryGetValue(rgb, out var brush))
        {
            if (_brushes.Count == 128) _brushes.Clear();
            brush = new SolidColorBrush(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            _brushes.Add(rgb, brush);
        }
        node.Label.Foreground = brush;
    }

    private void Recycle(int index)
    {
        var node = _active[index];
        ref var row = ref _rows[node.Row];
        row.Count--;
        if (ReferenceEquals(row.Tail, node))
        {
            row.Tail = null;
            // A style/type filter can remove the newest item while an older one remains visible.
            for (var i = index - 1; i >= 0 && row.Count > 0; i--)
            {
                if (_active[i].Row != node.Row) continue;
                row.Tail = _active[i];
                break;
            }
        }
        _active.RemoveAt(index);
        StopNode(node);
        Children.Remove(node.Root);
        ReturnToPool(node);
    }

    private void ClearActive()
    {
        foreach (var node in _active) StopNode(node);
        Children.Clear();
        foreach (var node in _active) ReturnToPool(node);
        _active.Clear();
        Array.Clear(_rows);
    }

    private void StopNode(DanmakuNode node)
    {
        if (node.Entry.Mode != DanmakuMode.Scroll) return;
        node.Visual?.StopAnimation("Translation");
        if (--_scrollingCount == 0) _positionClock?.StopAnimation("Position");
    }

    private void ReturnToPool(DanmakuNode node)
    {
        node.Entry = null!;
        node.Label.Text = "";
        node.Shadow.Text = "";
        if (_pool.Count < 180) _pool.Push(node);
    }

    private void Reposition() => _next = DanmakuTimeline.LowerBound(_comments, 0,
        _clock.Time + _prefs.TimeOffsetSeconds - CursorLead);
}
