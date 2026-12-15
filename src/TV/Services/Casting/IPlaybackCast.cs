using TV.Models;
using TV.Services.Playback;

namespace TV.Services.Casting;

internal interface IPlaybackCast : IAsyncDisposable
{
    bool Connected { get; }
    string DeviceName { get; }
    event Action? Disconnected;
    Task FollowAsync(PlaybackRequest media, long position, int volume, IProgress<double> progress, CancellationToken token);
    PlayerSnapshot Snapshot();
    long Seek(long milliseconds);
    void SetPaused(bool paused);
    void SetVolume(int volume);
}
