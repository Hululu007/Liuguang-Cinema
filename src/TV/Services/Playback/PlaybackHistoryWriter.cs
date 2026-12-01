using TV.Models;
using TV.Services.Persistence;

namespace TV.Services.Playback;

internal sealed record PlaybackHistorySave(PlaybackRequest Request, long PositionMs, long DurationMs, long Generation);

internal sealed class PlaybackHistoryWriter
{
    private readonly Func<PlaybackHistorySave, CancellationToken, Task> _save;
    private readonly object _sync = new();
    private PlaybackHistorySave? _pending;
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
            _pending = new(request.Copy(), Math.Max(0, positionMs), Math.Max(0, durationMs), generation);
            if (_running) return;
            _running = true;
            _drain = DrainAsync();
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            PlaybackHistorySave? work;
            lock (_sync)
            {
                work = _pending;
                _pending = null;
            }
            if (work is not null)
            {
                try { await _save(work, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { Diagnostics.Log($"播放历史保存失败: {ex.GetType().Name}"); }
            }
            lock (_sync)
            {
                if (_pending is not null) continue;
                _running = false;
                return;
            }
        }
    }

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
}
