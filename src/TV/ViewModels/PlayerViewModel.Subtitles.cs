using System.Text;
using TV.Models;
using TV.Services;
using TV.Services.AI;
using TV.Services.Playback;

namespace TV.ViewModels;

public sealed partial class PlayerViewModel
{
    private long _captionSelection;
    private CaptionTimeline? _captions;
    private Uri? _selectedSidecar;
    internal bool HasTextOverlay => _captions != null;
    internal Uri? SelectedSidecar => _selectedSidecar;
    internal IReadOnlyList<Uri> Sidecars => _resolvedMedia?.Subtitles
        .Where(u => u != _selectedCloudSubtitleAddress && (u.IsFile || _resolvedMedia.ManualSidecars))
        .Distinct().Take(24).ToList() ?? [];

    internal string CaptionAt(long ms) =>
        _captions?.At(ms,SubtitleSpeed,SubtitleDelayMs) ?? "";

    private void ClearCaption()
    {
        _captionSelection++;
        _captions=null;
        _selectedSidecar=null;
        _activeExternalSubtitlePath=null;
        _lastAppliedDynamicSpuDelay=long.MinValue;
        OnPropertyChanged(nameof(HasTextOverlay));
    }

    private bool CanUseOverlay(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".vtt" or ".srt" or ".lrc" or ".json" or ".bcc" => true,
        ".ass" or ".ssa" => _services.Database.TryGetCachedSetting("subtitlePlain")=="true",
        _ => false
    };

    private void ShowCaption(Uri? address, CaptionTimeline? captions)
    {
        _captions=captions;
        _selectedSidecar=address;
        _activeExternalSubtitlePath=address is { IsFile:true } ? address.LocalPath : null;
        _lastAppliedDynamicSpuDelay=long.MinValue;
        SubtitleSpeed=1;
        ApplyEffectiveSubtitleDelay(_services.Player.LastSnapshot.TimeMs);
        OnPropertyChanged(nameof(HasTextOverlay));
    }

    internal async Task<bool> AddSubtitleAsync(Uri file)
    {
        var generation=_loadGeneration;
        var token=_loadCts.Token;
        if (_request is not { } request || _resolvedMedia is not { } media || IsCasting) return false;
        CancelCloudSubtitleLoad();
        var revision=++_captionSelection;
        bool Current() => !_disposed && IsCurrentLoad(generation,token) && _captionSelection==revision &&
            ReferenceEquals(_resolvedMedia,media);
        try
        {
            var path=file.IsFile ? file.LocalPath : null;
            CaptionTimeline? overlay=null;
            if (path!=null && CanUseOverlay(path))
            {
                var cues=await Task.Run(()=>SubtitleFileCodec.ParseFile(path),token);
                if (!Current()) return false;
                if (cues.Count>0) overlay=new CaptionTimeline(cues);
                else if (Path.GetExtension(path).ToLowerInvariant() is ".json" or ".lrc" or ".bcc") return false;
            }
            var loaded=overlay!=null ? await _services.Player.UseCaptionOverlayAsync() :
                await _services.Player.AddSubtitleAsync(file);
            if (!loaded || !Current()) return false;
            if (!media.Subtitles.Contains(file)) media.Subtitles.Add(file);
            if (file.IsFile && !request.Subtitles.Contains(file)) request.Subtitles.Add(file);
            ShowCaption(file,overlay);
            ClearCloudSubtitleSelection();
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or FormatException or
            ArgumentException or System.Text.Json.JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            if (Current()) Diagnostics.Log("读取外部字幕失败 " + ex.GetType().Name);
            return false;
        }
    }

    private async Task AutoLoadCaptionAsync(Uri sidecar,PlaybackRequest media,long generation,CancellationToken token)
    {
        if (!IsCurrentLoad(generation,token) || !ReferenceEquals(_resolvedMedia,media)) return;
        try
        {
            if (CanUseOverlay(sidecar.LocalPath)) await AddSubtitleAsync(sidecar);
            else _activeExternalSubtitlePath=sidecar.LocalPath;
        }
        catch (Exception ex)
        {
            if (IsCurrentLoad(generation,token)) Diagnostics.Log("随片字幕加载失败 " + ex.GetType().Name);
        }
    }

    // Read only a proxy URL issued for this very cloud selection. No cookies,
    // redirects or external files, and no permanent copies of private captions.
    private static readonly Lazy<HttpClient> CaptionClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect=false,UseCookies=false,UseProxy=false,PooledConnectionLifetime=TimeSpan.FromMinutes(2)
    }) { Timeout=Timeout.InfiniteTimeSpan });

    private async Task<CaptionTimeline?> TryCloudCaptionsAsync(Uri address,string name,CancellationToken token)
    {
        if (!address.IsLoopback || address.Scheme!=Uri.UriSchemeHttp || !_services.Cloud.OwnsMediaAddress(address) ||
            !CanUseOverlay(name)) return null;
        const int limit=4*1024*1024;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response=await CaptionClient.Value.GetAsync(address,HttpCompletionOption.ResponseHeadersRead,timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > limit) return null;
            await response.Content.LoadIntoBufferAsync(limit,timeout.Token).ConfigureAwait(false);
            var bytes=await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var extension=Path.GetExtension(name);
            var cues=await Task.Run(()=>SubtitleFileCodec.ParseText(SubtitleFileCodec.Decode(bytes),extension),
                timeout.Token).ConfigureAwait(false);
            return cues.Count>0 ? new CaptionTimeline(cues) : null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            Diagnostics.Log("网盘字幕改用原生轨道 " + ex.GetType().Name);
            return null;
        }
    }

    public async Task<bool> ExportSubtitleToAsync(string destinationPath)
    {
        var path=_activeExternalSubtitlePath;
        var captions=_captions?.Cues;
        var speed=SubtitleSpeed;
        var delay=SubtitleDelayMs;
        var bilingual=false;
        if (captions==null && string.IsNullOrWhiteSpace(path))
        {
            var recorded=_services.RealtimeSubtitle.GetRecordedCues();
            if (recorded.Count>0)
            {
                captions=recorded.ToArray();
                bilingual=(await _services.BailianSubtitle.GetConfigAsync()).Bilingual;
            }
            else if (!string.IsNullOrWhiteSpace(_lastGeneratedAiSubtitlePath)) path=_lastGeneratedAiSubtitlePath;
            else return false;
        }
        if (path!=null && Path.GetFullPath(path).Equals(Path.GetFullPath(destinationPath),StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择新文件，以保留原字幕。");
        var text=await Task.Run(() =>
        {
            var cues=captions ?? SubtitleFileCodec.ParseFile(path!);
            var timed=SubtitleFileCodec.RetimeCues(cues,speed,delay);
            return SubtitleFileCodec.WriteSrt(timed,bilingual);
        });
        if (text.Length==0) return false;
        await File.WriteAllTextAsync(destinationPath,text,new UTF8Encoding(false));
        return true;
    }
}
