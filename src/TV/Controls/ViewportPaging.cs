using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Models;
using TV.Services;

namespace TV.Controls;

public static class ViewportPaging
{
    public static readonly DependencyProperty CommandProperty = DependencyProperty.RegisterAttached(
        "Command", typeof(object), typeof(ViewportPaging), new PropertyMetadata(null, OnStateChanged));
    public static readonly DependencyProperty MoreProperty = DependencyProperty.RegisterAttached(
        "More", typeof(bool), typeof(ViewportPaging), new PropertyMetadata(false, OnStateChanged));
    public static readonly DependencyProperty BusyProperty = DependencyProperty.RegisterAttached(
        "Busy", typeof(bool), typeof(ViewportPaging), new PropertyMetadata(false, OnStateChanged));
    private static readonly DependencyProperty WatcherProperty = DependencyProperty.RegisterAttached(
        "Watcher", typeof(object), typeof(ViewportPaging), new PropertyMetadata(null));

    public static void SetCommand(DependencyObject obj, object value) => obj.SetValue(CommandProperty, value);
    public static object GetCommand(DependencyObject obj) => obj.GetValue(CommandProperty);
    public static void SetMore(DependencyObject obj, bool value) => obj.SetValue(MoreProperty, value);
    public static bool GetMore(DependencyObject obj) => (bool)obj.GetValue(MoreProperty);
    public static void SetBusy(DependencyObject obj, bool value) => obj.SetValue(BusyProperty, value);
    public static bool GetBusy(DependencyObject obj) => (bool)obj.GetValue(BusyProperty);

    private static void OnStateChanged(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not ListViewBase list) return;
        if (list.GetValue(WatcherProperty) is not Watcher watcher)
        {
            watcher = new Watcher(list);
            list.SetValue(WatcherProperty, watcher);
        }
        watcher.Request();
    }

    private sealed class Watcher
    {
        private readonly ListViewBase _list;
        private ScrollViewer? _scroll;
        private bool _queued;
        private bool _loading;
        private object? _first;
        private int _count = -1;
        private int _initialRequests;

        internal Watcher(ListViewBase list)
        {
            _list = list;
            list.Loaded += (_, _) => Request();
            list.SizeChanged += (_, _) => Request();
            list.Unloaded += (_, _) =>
            {
                if (_scroll is not null) _scroll.ViewChanged -= OnScroll;
                _scroll = null;
                _first = null;
                _count = -1;
            };
        }

        internal void Request()
        {
            if (!_list.IsLoaded || _loading || _queued) return;
            _queued = _list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Check);
        }

        private void OnScroll(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            if (_scroll is not { } scroll) return;
            if (!PageWindow.NeedsPage(scroll.ViewportHeight, scroll.ExtentHeight, scroll.VerticalOffset))
            {
                _count = -1;
                _initialRequests = 0;
                return;
            }
            Request();
        }

        private async void Check()
        {
            _queued = false;
            if (!_list.IsLoaded || _loading || !GetMore(_list) || GetBusy(_list) ||
                _list.Visibility != Visibility.Visible || _list.ActualHeight < 1 ||
                GetCommand(_list) is not IAsyncRelayCommand command || !command.CanExecute(null)) return;
            if (_scroll is null)
            {
                _scroll = VisualTreeHelpers.FindDescendant<ScrollViewer>(_list);
                if (_scroll is null) return;
                _scroll.ViewChanged += OnScroll;
            }
            if (!PageWindow.NeedsPage(_scroll.ViewportHeight, _scroll.ExtentHeight, _scroll.VerticalOffset)) return;
            var first = _list.Items.Count > 0 ? _list.Items[0] : null;
            if (!ReferenceEquals(first, _first)) { _first = first; _count = -1; _initialRequests = 0; }
            if (_count == _list.Items.Count || first is null) return;
            if (_scroll.VerticalOffset < 1)
            {
                if (_initialRequests >= 3 && _scroll.ScrollableHeight > 0 || _initialRequests >= 12) return;
                _initialRequests++;
            }
            _loading = true;
            _count = _list.Items.Count;
            try { await command.ExecuteAsync(null); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Diagnostics.Log($"列表分页失败 {ex.GetType().Name}"); }
            finally
            {
                _loading = false;
                // The command may have been superseded by a new account, category or folder.
                if (_list.IsLoaded && (_count != _list.Items.Count ||
                    _list.Items.Count > 0 && !ReferenceEquals(_first, _list.Items[0]))) Request();
            }
        }
    }
}
