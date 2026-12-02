using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Playback;

internal sealed record PlaybackHistorySave(PlaybackRequest Request, long PositionMs, long DurationMs, long Generation);

internal sealed class PlaybackHistoryWriter
{
    private readonly Func<PlaybackHistorySave, CancellationToken, Task> _save;
    private readonly object _sync = new();
    private readonly LinkedList<PlaybackHistorySave> _pending = [];
    private readonly Dictionary<(string SeriesId, string? EpisodeKey), LinkedListNode<PlaybackHistorySave>> _pendingById = [];
    private Task _drain = Task.CompletedTask;
    private long _latestGeneration = -1;
    private bool _running;

    internal PlaybackHistoryWriter(DatabaseService database) : this((save, token) =>
        database.SaveHistoryAsync(save.Request, save.PositionMs, save.DurationMs, token)) { }

    internal PlaybackHistoryWriter(Func<PlaybackHistorySave, CancellationToken, Task> save) => _save = save;

    internal void Queue(PlaybackRequest request, long positionMs, long durationMs, long generation)
    {
        lock (_sync)
        {
            if (generation < _latestGeneration) return;
            _latestGeneration = Math.Max(_latestGeneration, generation);
            var id = WriteKey(request);
            if (_pendingById.Remove(id, out var existing)) _pending.Remove(existing);
            _pendingById[id] = _pending.AddLast(new PlaybackHistorySave(request.Copy(),
                Math.Max(0, positionMs), Math.Max(0, durationMs), generation));
            if (_running) return;
            _running = true;
            _drain = Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            PlaybackHistorySave work;
            lock (_sync)
            {
                if (_pending.First is not { } node)
                {
                    _running = false;
                    return;
                }
                work = node.Value;
                _pending.RemoveFirst();
                _pendingById.Remove(WriteKey(work.Request));
            }
            try { await _save(work, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { Diagnostics.Log($"播放历史保存失败: {ex.GetType().Name}"); }
        }
    }

    private static (string, string?) WriteKey(PlaybackRequest request) =>
        (DatabaseService.GetRequestId(request), WatchedEpisode.GetKey(request));

    internal async Task FlushAsync(CancellationToken token)
    {
        while (true)
        {
            Task drain;
            lock (_sync)
            {
                if (!_running) return;
                drain = _drain;
            }
            await drain.WaitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Bounded synchronous flush used during abnormal process exit / unhandled exception / OS session end
    /// so the latest playback position is committed to SQLite before termination.
    /// </summary>
    internal bool FlushSynchronously(TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            FlushAsync(cts.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
