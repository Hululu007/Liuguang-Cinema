using LibVLCSharp.Shared;
using TV.Models;

namespace TV.Services.Playback;

public sealed partial class PlayerService
{
    // libvlc 3's shared audio client can hold two seconds. Filling that
    // queue with a single split-audio burst may block its writer for a
    // full second, even on a fast link. Leave 650 ms for the demux burst.
    // The independent bounded byte cache retains the longer network budget
    // (12–36 seconds in SmartPlaybackOrchestrator, including manual mode).
    internal const int SplitPacketWindowMs = 1350;
    internal static int NetworkCacheFor(PlaybackRequest media, bool loopback, int configured, bool repairing)
    {
        if (media.Kind != PlaybackKind.Vod || !loopback) return configured;
        if (PreferSplitClock(media)) return SplitPacketWindowMs;
        var separate = media.AudioTracks.Count > 0;
        var expensive = media.MainVideoHeight >= 1440 || media.CurrentStreamBandwidthBps >= 12_000_000 ||
            media.ResolvedQuality?.FrameRate is >= 50;
        var floor = separate ? (expensive ? 4800 : 3600) : expensive ? 3200 : 0;
        // On a same-session split reopen, both streams are already in the local
        // range cache. Rebuilding a six-second decoder queue can run past
        // that reserve and block recovery on a fresh network request.
        if (repairing && IsSplitProxyResume(media)) return Math.Max(configured, 3000);
        if (repairing) floor = Math.Max(floor, 6000);
        return Math.Max(configured, floor);
    }

    internal static bool EligibleForAudioRepair(PlayerSnapshot snapshot) =>
        snapshot is { State: VLCState.Playing, IsPlaying: true, CanSeek: true, AudioOnly: false,
            AudioOutputUnavailable: false, AudioTrack: >= 0, Rate: 1, BufferingPercent: >= 99.5f,
            PositionPending: false, TimeMs: >= 3000 } && snapshot.TimeMs < snapshot.LengthMs - 5000;

    internal void InvalidateAudioRepair()
    {
        lock (_controlSync) _controlRevision++;
    }

    internal static bool EligibleForAudioRepair(PlaybackRequest? media) =>
        media is { Kind: PlaybackKind.Vod, IsMusic: false, IsDiscImage: false, IsIncomingCast: false,
            Magnet: null, HlsVodTimelineProvider: null, UsesNativeAdaptiveBitrate: false } &&
        Uri.TryCreate(media.Url, UriKind.Absolute, out var source) &&
        (source.IsFile || source.Scheme is "http" or "https") &&
        Path.GetExtension(source.AbsolutePath).ToLowerInvariant() is not (".m3u8" or ".mpd" or ".m3u");

    private bool CanRepairCore(PlayerSnapshot expected, PlaybackRequest media)
    {
        if (IsStopping || _disposed || _desiredPaused || _audioDisabledByUser || _audioOutputUnavailable ||
            _currentInput is not null || !_positionApplied || _pendingTracks is not null || _pendingSeek.HasValue ||
            _pausedHlsSeek.HasValue || BufferingPercent < 99.5f || !ReferenceEquals(_snapshot, expected) ||
            !ReferenceEquals(CurrentRequest, media) || _playbackGeneration != expected.MediaGeneration ||
            _mediaPlayer is not { State: VLCState.Playing, Rate: 1, IsSeekable: true } player ||
            player.AudioTrack != expected.AudioTrack || player.Spu != expected.SubtitleTrack ||
            player.Time < 3000 || player.Time >= player.Length - 5000)
            return false;
        var errorAt = Interlocked.Read(ref _lastAudioDeviceErrorTickMs);
        if (errorAt > 0 && Environment.TickCount64 - errorAt < 15_000) return false;
        lock (_controlSync)
            return _controlRevision == expected.AudioClock.Controls && !_desiredPaused &&
                _pendingPauseState < 0 && _pendingRate < 0 && _pendingImmediateSeek is null &&
                _pendingAudioDelayMs == long.MinValue;
    }

    // Use the same player queue and resolved media as playback. No source search, output switch
    // or deselect/reselect race. A new pause or seek invalidates a request even during preparation.
    internal async Task<PlaybackRequest?> TryRepairAudioAsync(PlayerSnapshot expected, PlaybackRequest media,
        AudioRepair repair, CancellationToken token)
    {
        if (repair is not (AudioRepair.Realign or AudioRepair.Reopen) || !EligibleForAudioRepair(expected) ||
            !EligibleForAudioRepair(media)) return null;
        var retry = repair == AudioRepair.Reopen ? media.Copy() : null;
        using var prepared = retry is null ? null : await PlaybackInputPreparation.PrepareAsync(retry, token).ConfigureAwait(false);
        return await RunNativeCoreAsync<PlaybackRequest?>(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!CanRepairCore(expected, media)) return null;
            var position = _mediaPlayer!.Time;
            if (retry is null)
                return TryApplySeekCore(new(position, 0)) ? media : null;

            var tracks = CaptureTrackSelectionCore();
            if (tracks.Paused || !CanRepairCore(expected, media)) return null;
            return ReopenCurrentCore(retry, tracks, prepared!, position, expected.LengthMs, repairing: true, token);
        }, token).ConfigureAwait(false);
    }
}
