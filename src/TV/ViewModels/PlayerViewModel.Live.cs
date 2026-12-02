using TV.Models;
using TV.Services.Http;
using TV.Services.Live;
using TV.Services.Playback;

namespace TV.ViewModels;

public sealed partial class PlayerViewModel
{
    private DateTimeOffset? _liveWindowStart;
    private bool _usingArchiveClock;

    public bool IsLivePlayback => _isLive;
    public bool CanReturnToLive => _isLive && (_request?.LiveReplayFrom is not null || DurationMs - PositionMs > 3500);
    internal LiveChannel? CurrentLiveChannel => _isLive ? _request?.Channel : null;
    internal IReadOnlyList<LiveChannel> LiveLines => _request?.LiveLines is { Count: > 0 } lines ? lines
        : CurrentLiveChannel is { } channel ? [channel] : [];

    internal Task SelectLiveLineAsync(LiveChannel line)
    {
        if (_request is not { } current || !_isLive || ReferenceEquals(line, current.Channel)) return Task.CompletedTask;
        var request = BuildLiveRequest(current, line, new Uri(line.Url), replayFrom: null);
        return LoadAsync(request);
    }

    internal bool CanPlayProgram(EpgProgram program)
    {
        if (CurrentLiveChannel is not { } channel) return false;
        var now = DateTimeOffset.UtcNow;
        return program.Start <= now && (channel.Archive?.Resolve(channel, program.Start, program.End, now) is not null ||
            _liveWindowStart is { } start && program.Start >= start && program.Start < start.AddMilliseconds(DurationMs));
    }

    internal Task PlayProgramAsync(EpgProgram program)
    {
        if (CurrentLiveChannel is not { } channel || _request is not { } current) return Task.CompletedTask;
        if (channel.Archive?.Resolve(channel, program.Start, program.End, DateTimeOffset.UtcNow) is { } address)
            return LoadAsync(BuildLiveRequest(current, channel, address, program.Start));
        if (CanPlayProgram(program) && _liveWindowStart is { } start)
            EndSeek((program.Start - start).TotalMilliseconds);
        return Task.CompletedTask;
    }

    internal Task ReturnToLiveAsync()
    {
        if (_request is not { } current || CurrentLiveChannel is not { } channel) return Task.CompletedTask;
        if (current.LiveReplayFrom is not null)
            return LoadAsync(BuildLiveRequest(current, channel, new Uri(channel.Url), replayFrom: null));
        if (!_usingArchiveClock && DurationMs > 0) EndSeek(Math.Max(0, DurationMs - 500));
        return Task.CompletedTask;
    }

    private Task SeekArchiveAsync(double positionMs)
    {
        if (_request is not { } current || CurrentLiveChannel is not { Archive: { } archive } channel ||
            _liveWindowStart is not { } start) return Task.CompletedTask;
        var now = DateTimeOffset.UtcNow;
        if (DurationMs - positionMs <= 3500) return ReturnToLiveAsync();
        var target = start.AddMilliseconds(Math.Clamp(positionMs, 0, DurationMs));
        // 节目单选择以节目结束为界，拖动时播放所选时刻到当前直播。
        return archive.Resolve(channel, target, now, now) is { } address
            ? LoadAsync(BuildLiveRequest(current, channel, address, target))
            : Task.CompletedTask;
    }

    private static PlaybackRequest BuildLiveRequest(PlaybackRequest current, LiveChannel channel, Uri address, DateTimeOffset? replayFrom)
    {
        var next = current.Copy();
        next.Channel = channel;
        next.Url = address.AbsoluteUri;
        next.StartPositionMs = 0;
        next.LiveReplayFrom = replayFrom;
        next.Subtitle = replayFrom is { } start ? $"回看 · {start.ToLocalTime():MM-dd HH:mm}" : $"{channel.Group} · 直播";
        next.Headers = new(MediaRequestHeaders.ForTarget(channel.Headers, new Uri(channel.Url), address), StringComparer.OrdinalIgnoreCase);
        return next;
    }

    private void UpdateLiveClock(PlayerSnapshot snapshot, PlaybackSeekCoordinator.TickDecision decision)
    {
        var now = DateTimeOffset.UtcNow;
        _usingArchiveClock = !snapshot.CanSeek && CurrentLiveChannel?.Archive is not null;
        CanSeekTimeline = _usingArchiveClock || snapshot.CanSeek && snapshot.LengthMs is > 0 and < 1_209_600_000;
        if (snapshot.CanSeek && snapshot.LengthMs is > 0 and < 1_209_600_000)
        {
            _liveWindowStart = _request?.LiveReplayFrom ?? now.AddMilliseconds(-snapshot.LengthMs);
            DurationMs = snapshot.LengthMs;
            if (decision.ShouldUpdatePosition) PositionMs = decision.DisplayPositionMs;
        }
        else if (_usingArchiveClock)
        {
            var window = TimeSpan.FromHours(3);
            _liveWindowStart = now - window;
            DurationMs = window.TotalMilliseconds;
            if (!_seek.IsDragging)
                PositionMs = _request?.LiveReplayFrom is { } from
                    ? Math.Clamp((from - _liveWindowStart.Value).TotalMilliseconds + snapshot.TimeMs, 0, DurationMs)
                    : DurationMs;
        }
        else
        {
            _liveWindowStart = null;
            DurationMs = 0;
            PositionMs = 0;
        }
        DurationText = DurationMs > 0 ? Format((long)DurationMs) : "";
        PositionText = DurationMs > 0 ? Format((long)PositionMs) : "直播";
        OnPropertyChanged(nameof(CanReturnToLive));
    }
}
