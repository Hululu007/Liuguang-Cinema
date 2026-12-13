using LibVLCSharp.Shared;
using TV.Models;

namespace TV.Services.Playback;

/// <summary>Owns inputs until a current play request transfers them to the serialized native player.</summary>
internal sealed class PlaybackInputPreparation : IDisposable
{
    private MediaInput? _input;
    internal bool OpenedIsoDirect { get; private set; }
    internal bool NeedsAvformat { get; private set; }

    internal MediaInput? TakeInput()
    {
        var input = _input;
        _input = null;
        return input;
    }

    internal static Task<PlaybackInputPreparation> PrepareAsync(PlaybackRequest request, CancellationToken token) => Task.Run(async () =>
    {
        var result = new PlaybackInputPreparation();
        try
        {
            token.ThrowIfCancellationRequested();
            result._input = request.Magnet?.CreateInput();
            var address = Uri.TryCreate(request.Url, UriKind.Absolute, out var parsed) ? parsed : null;
            var isIso = request.IsDiscImage || IsoMediaReader.IsIsoPath(request.Url);
            if (result._input is null && isIso && address is { IsFile: true })
            {
                if (IsoMediaReader.InspectFile(address.LocalPath) is { } entry)
                {
                    result._input = new IsoExtentMediaInput(address.LocalPath, entry);
                    result.OpenedIsoDirect = true;
                }
            }
            else if (result._input is null && isIso && address is { Scheme: "http" or "https" })
            {
                var stream = await HttpRangeIsoStream.TryOpenAsync(address, request.Headers, token).ConfigureAwait(false);
                if (stream is not null)
                {
                    var transferred = false;
                    try
                    {
                        using var cancellation = token.Register(stream.CancelPending);
                        if (IsoMediaReader.InspectStream(stream) is { } entry)
                        {
                            result._input = new IsoExtentMediaInput(stream, entry, ownsStream: true);
                            result.OpenedIsoDirect = transferred = true;
                        }
                    }
                    finally { if (!transferred) await stream.DisposeAsync().ConfigureAwait(false); }
                }
            }
            token.ThrowIfCancellationRequested();
            if (!request.UseAvformatDemuxer && PlayerService.ShouldProbeTracklessVideo(request, address is { IsLoopback: true }))
            {
                // This core is owned solely by the probe. Stop/seek/UI work never waits
                // for network Parse under the playback gate, and cannot dispose its media.
                PlayerService.EnsureVlcRuntimeInitialized();
                using var vlc = new LibVLC(PlayerService.PlaybackClockOption, "--no-audio", "--no-video", "--no-osd", "--no-stats", "--no-lua", "--no-metadata-network-access");
                using var media = new Media(vlc, request.Url, FromType.FromLocation);
                foreach (var (key, value) in request.Headers)
                {
                    if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) media.AddOption($":http-user-agent={value}");
                    else if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                        media.AddOption($":http-referrer={value}");
                }
                try
                {
                    result.NeedsAvformat = await media.Parse(MediaParseOptions.ParseNetwork, 500, token).ConfigureAwait(false) == MediaParsedStatus.Done &&
                        media.Tracks.Any(track => track.TrackType == TrackType.Video) && media.Tracks.All(track => track.TrackType != TrackType.Audio);
                }
                catch (VLCException ex) { Diagnostics.Log($"媒体轨道预读失败，继续原生播放: {ex.GetType().Name}"); }
            }
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }
    }, token);

    public void Dispose()
    {
        _input?.Dispose();
        _input = null;
    }
}
