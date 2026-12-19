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

public sealed partial class DanmakuOverlay : Canvas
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
        public DanmakuNode(SolidColorBrush shadowBrush)
        {
            Shadow = new TextBlock
            {
                IsHitTestVisible = false,
                Foreground = shadowBrush,
                RenderTransform = new TranslateTransform { X = 1.2, Y = 1.2 }
            };
            Rim = new TextBlock
            {
                IsHitTestVisible=false, Foreground=shadowBrush,
                RenderTransform=new TranslateTransform()
            };
            Label = new TextBlock { IsHitTestVisible = false };
            if (ThemeResources.TryGet<FontFamily>("DanmakuFontFamily") is { } font)
                Label.FontFamily = Rim.FontFamily = Shadow.FontFamily = font;
            Root = new Grid
            {
                IsHitTestVisible = false,
                Children = { Shadow, Rim, Label }
            };
        }

        public Grid Root { get; }
        public TextBlock Shadow { get; }
        public TextBlock Rim { get; }
        public TextBlock Label { get; }
        public Visual? Visual { get; set; }
        public Vector3KeyFrameAnimation? Animation { get; set; }
        public DanmakuMotion ScrollMotion;
        public bool ScrollRunning;
        public bool ScrollCompleted;
        public int MotionVersion;
        public CompositionScopedBatch? MotionBatch;
        public DanmakuEntry Entry = null!;
        public int Row;
        public double Started;
        public double Duration;
        public double Width;
        public double AppliedFontSize;
        public bool AppliedBold;
    }

    private struct Row
    {
        public DanmakuNode? Tail;
        public int Count;
    }

    private static readonly Size InfiniteSize = new(double.PositiveInfinity, double.PositiveInfinity);

    private readonly List<DanmakuNode> _active = new(180);
    private readonly Row[] _rows = new Row[MaxRows];
    private readonly Stack<DanmakuNode> _pool = new(180);
    private readonly Dictionary<string, Size> _textWidths = new(StringComparer.Ordinal);
    private readonly Queue<string> _textWidthOrder = new(768);
    private readonly Dictionary<uint, SolidColorBrush> _brushes = [];
    private readonly Queue<uint> _brushOrder = new(128);
    private readonly SolidColorBrush _shadowBrush = new(Color.FromArgb(173, 0, 0, 0));
    private readonly RectangleGeometry _clip = new();
    private readonly DanmakuClock _clock = new();
    private readonly DispatcherQueueTimer _scheduler;
    private LinearEasingFunction? _linearEasing;

    private DanmakuEntry[] _comments = [];
    private DanmakuPreferences _prefs = new();
    private byte _opacityAlpha = 217;
    private bool _castingSuspended;
    private int _next;
    private int _rowCount;
    private int _displayRows;
    private double _width;
    private double _rowStride;
    private double _rowTop;
    private bool _seeking;
    private bool _motionStalled;
    private readonly bool _traceTiming = Environment.GetEnvironmentVariable("TV_DANMAKU_DIAGNOSTICS") == "1";
    private long _lastScheduleStamp;
    private long _nextTimingReport;
    private double _maximumScheduleCost;

    private void TraceTiming(string reason, string details = "")
    {
        if (!_traceTiming) return;
        var message = $"Danmaku timing: {reason}, clock={_clock.Time:0.000}, active={_active.Count}, {details}";
        _ = Task.Run(() => TV.Services.Diagnostics.Log(message));
    }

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
        // Apply opacity directly to text/shadow brush alpha instead of Canvas.Opacity to avoid allocating a full-viewport 4K offscreen surface.
        var opacityChanged = Math.Abs(_prefs.Opacity - previous.Opacity) > 0.001;
        if (opacityChanged)
        {
            _opacityAlpha = (byte)Math.Clamp(Math.Round(_prefs.Opacity * 255), 1, 255);
            _shadowBrush.Color = Color.FromArgb((byte)Math.Clamp(Math.Round(_prefs.Opacity * 204), 1, 255), 0, 0, 0);
            foreach (var (rgb, brush) in _brushes)
                brush.Color = Color.FromArgb(_opacityAlpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
        var changedMetrics = _prefs.Size != previous.Size || _prefs.Bold != previous.Bold ||
            _prefs.Spacing != previous.Spacing;
        var changedEdge=_prefs.TextOutline!=previous.TextOutline || _prefs.Shadow!=previous.Shadow || _prefs.Stroke!=previous.Stroke;
        if (changedMetrics)
        {
            _textWidths.Clear();
            _textWidthOrder.Clear();
        }
        if (_prefs.Speed != previous.Speed) FreezeScrolling(Stopwatch.GetTimestamp());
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
                    if (_prefs.Color!=previous.Color || _prefs.CustomColor!=previous.CustomColor) ApplyColor(node);
                    if (changedEdge) ApplyEdge(node);
                    if (node.Entry.Mode==DanmakuMode.Special && _prefs.Speed!=previous.Speed) Place(node);
                    else if (_prefs.Speed!=previous.Speed)
                    {
                        var progress = (_clock.Time - node.Started) / node.Duration;
                        var ratio = IsHorizontalScroll(node.Entry.Mode) ? previous.Speed / _prefs.Speed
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
        var now = Stopwatch.GetTimestamp();
        _clock.Step(now);
        _clock.Hold();
        _motionStalled = false;
        FreezeScrolling(now);
        _scheduler.Stop();
    }

    public void NotifySeek()
    {
        _seeking = true;
        _motionStalled = false;
        _clock.Hold();
        ClearActive();
        _scheduler.Stop();
    }

    public void SetCastingSuspended(bool suspended)
    {
        if (_castingSuspended == suspended) return;
        _castingSuspended = suspended;
        if (suspended)
        {
            var now = Stopwatch.GetTimestamp();
            _clock.Step(now);
            _clock.Hold();
            FreezeScrolling(now);
            _scheduler.Stop();
        }
        else
        {
            UpdateRendering();
        }
    }

    internal void SyncPlayback(PlayerSnapshot snapshot, bool buffering, bool positionPending)
    {
        if (_castingSuspended) return;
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
        var wasRunning = _clock.Running;
        var wasInitialized = _clock.Initialized;
        var previousTime = _clock.Time;
        var previousRate = _clock.Rate;
        var previousMotion = _clock.Motion;
        var running = snapshot.IsPlaying && snapshot.State == LibVLCSharp.Shared.VLCState.Playing && !buffering;
        if (_clock.Sync(snapshot.TimeMs / 1000d, snapshot.CapturedAtTimestamp, snapshot.Rate, running, now))
        {
            if (wasInitialized) TraceTiming("rebase", $"before={previousTime:0.000}, native={snapshot.TimeMs}, state={snapshot.State}");
            _motionStalled = false;
            ClearActive();
            Reposition();
        }
        else if (wasRunning != _clock.Running)
        {
            TraceTiming(_clock.Running ? "resume" : "hold", $"native={snapshot.TimeMs}, state={snapshot.State}, buffering={buffering}");
            _motionStalled = false;
            if (_clock.Running)
            {
                foreach (var node in _active) Place(node);
            }
            else
            {
                FreezeScrolling(now);
            }
        }
        else if (Math.Abs(previousRate - _clock.Rate) > 0.001)
        {
            TraceTiming("rate", $"before={previousRate:0.000}, after={_clock.Rate:0.000}");
            _motionStalled = false;
            foreach (var node in _active) Place(node);
        }
        else if (_motionStalled && _clock.Running && _clock.Motion.Timestamp != previousMotion.Timestamp)
        {
            TraceTiming("resume-horizon");
            _motionStalled = false;
            foreach (var node in _active) Place(node);
        }

        UpdateRendering();
    }

    public void Clear()
    {
        _scheduler.Stop();
        ClearActive();
        _comments = [];
        _next = 0;
        _clock.Reset();
        _seeking = false;
        _motionStalled = false;
    }

    public void ReleasePool()
    {
        Clear();
        foreach (var node in _pool) node.Animation?.Dispose();
        _pool.Clear();
        Children.Clear();
        _textWidths.Clear();
        _textWidthOrder.Clear();
        _brushes.Clear();
        _brushOrder.Clear();
        _linearEasing?.Dispose();
        _linearEasing = null;
    }

    private void UpdateRendering()
    {
        var nearby = _next < _comments.Length && _comments[_next].Seconds <=
            _clock.Time + _prefs.TimeOffsetSeconds + 0.40 * _clock.Rate;
        var shouldRun = IsLoaded && !_castingSuspended && _prefs.Enabled && _clock.Running && !_motionStalled && _width > 0 && _rowCount > 0 &&
            (_active.Count > 0 || nearby && (_prefs.ShowScroll || _prefs.ShowTop || _prefs.ShowBottom || _prefs.ShowSpecial));
        if (shouldRun && !_scheduler.IsRunning) { _lastScheduleStamp = 0; _scheduler.Start(); }
        else if (!shouldRun && _scheduler.IsRunning) _scheduler.Stop();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        TraceTiming("resize", $"size={e.NewSize.Width:0.##}x{e.NewSize.Height:0.##}");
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
        var rowHeight = (_prefs.Size + 10) * _prefs.Spacing;
        _rowTop = Math.Min(TitleSafeArea, height * 0.14);
        var bottom = Math.Min(TransportSafeArea, height * 0.21);
        var usable = height - _rowTop - bottom;
        _rowCount = height > 0 ? Math.Clamp((int)(usable / rowHeight), 1, MaxRows) : 0;
        _rowStride = _rowCount > 1 ? (usable - rowHeight) / (_rowCount - 1) : rowHeight;
        _displayRows = Math.Min(_rowCount, Math.Max(1, (int)Math.Ceiling(_rowCount * _prefs.DisplayArea)));
    }

    private void OnSchedule(DispatcherQueueTimer sender, object args)
    {
        var now = Stopwatch.GetTimestamp();
        if (_traceTiming)
        {
            var gap = _lastScheduleStamp == 0 ? 0 : Stopwatch.GetElapsedTime(_lastScheduleStamp, now).TotalMilliseconds;
            if (gap > 100) TraceTiming("ui-gap", $"gap={gap:0.0}ms, gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
            _lastScheduleStamp = now;
        }
        _clock.Step(now);
        if (_clock.Motion.Elapsed(now) >= _clock.Motion.DurationSeconds)
        {
            TraceTiming("horizon", $"duration={_clock.Motion.DurationSeconds:0.000}, age={_clock.Motion.Elapsed(now):0.000}");
            _motionStalled = true;
            FreezeScrolling(now);
            _scheduler.Stop();
            return;
        }
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var node = _active[i];
            var completed = IsHorizontalScroll(node.Entry.Mode)
                ? node.ScrollCompleted
                : _clock.Time - node.Started >= node.Duration;
            if (completed) Recycle(i);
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
        if (_traceTiming)
        {
            _maximumScheduleCost = Math.Max(_maximumScheduleCost, Stopwatch.GetElapsedTime(now).TotalMilliseconds);
            var ms = Environment.TickCount64;
            if (ms >= _nextTimingReport)
            {
                TraceTiming("summary", $"maxTick={_maximumScheduleCost:0.0}ms, widths={_textWidths.Count}, pool={_pool.Count}, gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
                _nextTimingReport = ms + 10_000;
                _maximumScheduleCost = 0;
            }
        }
    }

    private static bool IsHorizontalScroll(DanmakuMode mode) => mode is DanmakuMode.Scroll or DanmakuMode.Reverse;

    private bool TrySpawn(DanmakuEntry entry)
    {
        if (entry.Mode==DanmakuMode.Special) return SpawnSpecial(entry);
        var scroll = entry.Mode == DanmakuMode.Scroll;
        var reverse = entry.Mode == DanmakuMode.Reverse;
        var bottom = entry.Mode == DanmakuMode.Bottom;
        var gap = 22 + (3 - _prefs.Density) * 16;
        // Bottom danmaku obeys DisplayArea: full-screen anchors to the bottom edge, while partial-area clamps inside _displayRows.
        var bottomAnchor = _prefs.DisplayArea < 0.99 ? _displayRows : _rowCount;
        DanmakuNode? node = null;
        for (var i = 0; i < _displayRows; i++)
        {
            var row = bottom ? Math.Max(0, bottomAnchor - i - 1) : i;
            ref var lane = ref _rows[row];
            if (lane.Count > 0)
            {
                if (scroll)
                {
                    if (lane.Tail is not { Entry.Mode: DanmakuMode.Scroll } tail ||
                        PositionX(tail) + tail.Width + gap > _width) continue;
                    node ??= PrepareNode(entry);
                    if (!DanmakuTimeline.CanEnterLane(_width, PositionX(tail) + tail.Width, TravelSpeed(tail), TravelSpeed(node), gap))
                        continue;
                }
                else if (reverse)
                {
                    if (lane.Tail is not { Entry.Mode: DanmakuMode.Reverse } tail ||
                        PositionX(tail) - gap < 0) continue;
                    node ??= PrepareNode(entry);
                    if (!DanmakuTimeline.CanEnterReverseLane(_width, PositionX(tail), TravelSpeed(tail), TravelSpeed(node), gap))
                        continue;
                }
                else
                {
                    continue;
                }
            }
            node ??= PrepareNode(entry);
            node.Row = row;
            lane.Tail = node;
            lane.Count++;
            _active.Add(node);
            // Keep pooled elements attached. Repeated Canvas add/remove dirties
            // layout for every live comment while their compositor animations run.
            if (node.Root.Parent is null) Children.Add(node.Root);
            node.Root.Opacity = 1;
            Place(node);
            return true;
        }
        if (node is not null) ReturnToPool(node);
        return false;
    }

    private DanmakuNode PrepareNode(DanmakuEntry entry)
    {
        var node = _pool.TryPop(out var pooled) ? pooled : new DanmakuNode(_shadowBrush);
        node.Entry = entry;
        node.ScrollRunning = false;
        node.ScrollCompleted = false;
        node.Label.Text = entry.Text;
        ApplyEdge(node);
        if (node.AppliedFontSize != _prefs.Size || node.AppliedBold != _prefs.Bold)
        {
            node.AppliedFontSize = _prefs.Size;
            node.AppliedBold = _prefs.Bold;
            node.Label.FontSize = node.Rim.FontSize = node.Shadow.FontSize = _prefs.Size;
            node.Label.FontWeight = node.Rim.FontWeight = node.Shadow.FontWeight = _prefs.Bold ? FontWeights.SemiBold : FontWeights.Normal;
        }
        ApplyColor(node);
        if (!_textWidths.TryGetValue(entry.Text, out var measured))
        {
            node.Label.Measure(InfiniteSize);
            measured = new Size(Math.Max(20, node.Label.DesiredSize.Width + 2), node.Label.DesiredSize.Height + 2);
            if (_textWidths.Count >= 768) EvictOldestHalf(_textWidths, _textWidthOrder);
            _textWidths[entry.Text] = measured;
            _textWidthOrder.Enqueue(entry.Text);
        }

        var width = measured.Width;
        node.Root.Width = measured.Width;
        node.Root.Height = measured.Height;

        node.Started = _clock.Time;
        node.Width = width;
        node.Duration = IsHorizontalScroll(entry.Mode)
            ? 8.2 * Math.Clamp(_width / 1280, 0.72, 1.35) /
                (_prefs.Speed * Math.Clamp(1 + width / (_width * 2.5), 1, 1.28))
            : PinnedDuration(_prefs.Speed);
        return node;
    }

    private static void EvictOldestHalf<TKey, TValue>(Dictionary<TKey, TValue> cache, Queue<TKey> order) where TKey : notnull
    {
        var targetRemove = Math.Max(1, cache.Count / 2);
        var removed = 0;
        while (removed < targetRemove && order.Count > 0)
        {
            var key = order.Dequeue();
            if (cache.Remove(key)) removed++;
        }
    }

    private static double PinnedDuration(double speed) => 4 / Math.Clamp(speed, 0.75, 1.5);

    private double TravelSpeed(DanmakuNode node) => (_width + node.Width + OffscreenPadding) / node.Duration;

    private double PositionX(DanmakuNode node)
    {
        if (!IsHorizontalScroll(node.Entry.Mode)) return Math.Max(8, (_width - node.Width) * 0.5);
        if (node.ScrollRunning) return node.ScrollMotion.At(Stopwatch.GetTimestamp());
        var traveled = (_clock.Time - node.Started) * TravelSpeed(node);
        return node.Entry.Mode == DanmakuMode.Reverse
            ? -node.Width + traveled
            : _width - traveled;
    }

    private void Place(DanmakuNode node)
    {
        if (node.Visual is null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(node.Root, true);
            node.Visual = ElementCompositionPreview.GetElementVisual(node.Root);
        }
        if (node.Entry.Mode==DanmakuMode.Special)
        {
            PositionSpecial(node,_clock.Running && !_motionStalled);
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var x = PositionX(node);
        var y = (float)(_rowTop + node.Row * _rowStride);
        if (!IsHorizontalScroll(node.Entry.Mode) || !_clock.Running || _motionStalled)
        {
            FreezeNode(node, x, y);
            return;
        }

        var isReverse = node.Entry.Mode == DanmakuMode.Reverse;
        var end = isReverse ? _width + OffscreenPadding : -node.Width - OffscreenPadding;
        var remaining = Math.Max(0, node.Duration - Math.Max(0, _clock.Time - node.Started)) / _clock.Rate;
        if (remaining < 0.003 || (isReverse ? x >= end : x <= end))
        {
            FreezeNode(node, end, y);
            return;
        }

        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _linearEasing ??= compositor.CreateLinearEasingFunction();
        node.Animation ??= compositor.CreateVector3KeyFrameAnimation();
        var animation = node.Animation;
        StopMotionBatch(node);
        node.Visual.StopAnimation("Translation");
        animation.Duration = TimeSpan.FromSeconds(remaining);
        animation.InsertKeyFrame(0, new((float)x, y, 0), _linearEasing);
        animation.InsertKeyFrame(1, new((float)end, y, 0), _linearEasing);
        node.ScrollMotion = new(now, x, end, remaining);
        node.ScrollRunning = true;
        node.ScrollCompleted = false;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        node.MotionBatch = batch;
        var version = node.MotionVersion;
        batch.Completed += (_, _) =>
        {
            if (node.MotionVersion != version) return;
            node.ScrollCompleted = true;
            node.MotionBatch = null;
            batch.Dispose();
        };
        node.Visual.StartAnimation("Translation", animation);
        batch.End();
    }

    private void FreezeScrolling(long now)
    {
        foreach (var node in _active)
        {
            if (node.Entry.Mode==DanmakuMode.Special)
            {
                PositionSpecial(node,false);
                continue;
            }
            if (!IsHorizontalScroll(node.Entry.Mode) || !node.ScrollRunning) continue;
            var x = node.ScrollMotion.At(now);
            var y = (float)(_rowTop + node.Row * _rowStride);
            FreezeNode(node, x, y);
            var traveled = node.Entry.Mode == DanmakuMode.Reverse ? x + node.Width : _width - x;
            node.Started = _clock.Time - traveled / TravelSpeed(node);
        }
    }

    private void FreezeNode(DanmakuNode node, double x, float y)
    {
        StopMotionBatch(node);
        node.ScrollRunning = false;
        node.ScrollCompleted = node.Entry.Mode switch
        {
            DanmakuMode.Scroll => x + node.Width + OffscreenPadding <= 0,
            DanmakuMode.Reverse => x >= _width + OffscreenPadding,
            _ => false
        };
        if (node.Visual is not { } visual) return;
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", new((float)x, y, 0));
    }

    private bool IsAllowed(DanmakuEntry entry) => (_prefs.ShowColor || entry.Rgb == 0xFFFFFF) && entry.Mode switch
    {
        DanmakuMode.Top => _prefs.ShowTop,
        DanmakuMode.Bottom => _prefs.ShowBottom,
        DanmakuMode.Reverse => _prefs.ShowScroll && _prefs.ShowReverse,
        DanmakuMode.Special => _prefs.ShowSpecial && entry.Position is { Valid:true },
        _ => _prefs.ShowScroll
    };

    private void ApplyColor(DanmakuNode node)
    {
        var rgb = _prefs.Color switch
        {
            1 => 0xFFFFFFu,
            2 => 0xFFD18Au,
            3 => 0xA7B8FFu,
            4 => (uint)_prefs.CustomColor,
            _ => node.Entry.Rgb
        };
        if (!_brushes.TryGetValue(rgb, out var brush))
        {
            if (_brushes.Count >= 128) EvictOldestHalf(_brushes, _brushOrder);
            brush = new SolidColorBrush(Color.FromArgb(_opacityAlpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            _brushes[rgb] = brush;
            _brushOrder.Enqueue(rgb);
        }
        node.Label.Foreground = brush;
    }

    private void Recycle(int index)
    {
        var node = _active[index];
        if (node.Row<0)
        {
            _specialCount--;
            _active.RemoveAt(index);
            StopNode(node);
            ReturnToPool(node);
            return;
        }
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
        ReturnToPool(node);
    }

    private void ClearActive()
    {
        foreach (var node in _active) StopNode(node);
        foreach (var node in _active) ReturnToPool(node);
        _active.Clear();
        _specialCount=0;
        Array.Clear(_rows);
    }

    private static void StopNode(DanmakuNode node)
    {
        StopMotionBatch(node);
        if (node.Entry.Mode==DanmakuMode.Special) ResetSpecial(node);
        if (!IsHorizontalScroll(node.Entry.Mode)) return;
        node.ScrollRunning = false;
        node.Visual?.StopAnimation("Translation");
    }

    private static void StopMotionBatch(DanmakuNode node)
    {
        node.MotionVersion++;
        node.MotionBatch?.Dispose();
        node.MotionBatch = null;
    }

    private void ReturnToPool(DanmakuNode node)
    {
        node.Entry = null!;
        node.ScrollRunning = false;
        // Opacity changes stay in composition; collapsing or clearing text would
        // trigger another layout pass for an element that will be reused shortly.
        node.Root.Opacity = 0;
        if (_pool.Count < 180) _pool.Push(node);
        else
        {
            node.Animation?.Dispose();
            node.Animation = null;
            Children.Remove(node.Root);
        }
    }

    private void Reposition() => _next = DanmakuTimeline.LowerBound(_comments, 0,
        _clock.Time + _prefs.TimeOffsetSeconds - CursorLead);
}
