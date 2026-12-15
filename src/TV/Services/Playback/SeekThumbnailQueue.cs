namespace TV.Services.Playback;

// The UI owns the request loop. A superseded decode gets a brief grace period
// to finish and populate the cache, then yields the decoder to the latest target.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "LoadAsync owns and disposes its cancellation source after the provider returns.")]
internal sealed class SeekThumbnailQueue(Action<SeekThumbnail> display, Action? clearDisplay = null)
{
    internal Func<long, long, CancellationToken, Task<SeekThumbnail?>>? Provider { get; set; }
    internal Func<long, long, SeekThumbnail?>? CachePeek { get; set; }
    internal Func<bool>? IsDecodeDeferred { get; set; }
    internal Func<int>? DwellDelayMs { get; set; }
    internal Action? PrefetchCancel { get; set; }
    private long _target = -1;
    private long _lastChangeMs;
    private long _duration;
    private long _displayed = -1;
    private long _displayedDuration;
    private long _mediaGeneration;
    private long _displayedGeneration = -1;
    private bool _visualCleared;
    private long _retryAfterMs;
    private CancellationTokenSource? _active;
    private CancellationTokenSource? _attempt;
    private bool _retiring;

    internal void Request(long position, long duration)
    {
        if (Provider is null || duration <= 0) return;
        var bucket = SeekThumbnailService.QuantizeBucketMs(position, duration);
        var sameDisplayed = bucket == _displayed && duration == _displayedDuration && _displayedGeneration == _mediaGeneration;
        if (bucket == _target && duration == _duration &&
            (_active is not null || (sameDisplayed && !_visualCleared) || Environment.TickCount64 < _retryAfterMs)) return;
        if (_attempt is { } previous && !_retiring)
        {
            _retiring = true;
            previous.CancelAfter(120);
        }
        PrefetchCancel?.Invoke();
        _lastChangeMs = Environment.TickCount64;
        _target = bucket;
        _duration = duration;
        if (sameDisplayed && !_visualCleared) return;
        if (CachePeek?.Invoke(bucket, duration) is { } cached)
        {
            _visualCleared = false;
            _displayed = bucket;
            _displayedDuration = duration;
            _displayedGeneration = _mediaGeneration;
            display(cached);
            return;
        }
        // Never substitute a nearby scene for the requested timestamp: exact seeking depends on visual accuracy.
        if (clearDisplay is not null && !_visualCleared)
        {
            _visualCleared = true;
            clearDisplay();
        }
        if (_active is null)
        {
            _active = new CancellationTokenSource();
            _ = LoadAsync(_active, _mediaGeneration);
        }
    }

    private async Task LoadAsync(CancellationTokenSource request, long mediaGeneration)
    {
        using (request)
        {
            var lastSucceeded = false;
            try
            {
                var retriedBucket = -1L;
                var retries = 0;
                while (Provider is { } provider && mediaGeneration == _mediaGeneration &&
                    (_target != _displayed || _duration != _displayedDuration || _displayedGeneration != mediaGeneration || _visualCleared))
                {
                    lastSucceeded = false;
                    var bucket = _target;
                    var duration = _duration;
                    // Time already spent retiring a previous request counts toward
                    // the dwell. Recheck after movement, including A -> B -> A.
                    var remaining = (DwellDelayMs?.Invoke() ?? 0) - (Environment.TickCount64 - _lastChangeMs);
                    if (remaining > 0)
                    {
                        await Task.Delay((int)remaining, request.Token);
                        if (request.IsCancellationRequested) return;
                        continue;
                    }
                    if (IsDecodeDeferred?.Invoke() == true)
                    {
                        await Task.Delay(250, request.Token);
                        continue;
                    }
                    var attemptStarted = Environment.TickCount64;
                    SeekThumbnail? frame = null;
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    _attempt = attempt;
                    _retiring = false;
                    try { frame = await provider(bucket, duration, attempt.Token); }
                    catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
                    catch (Exception ex) when (!request.IsCancellationRequested)
                    {
                        Diagnostics.Log($"进度缩略图读取失败: {ex.GetType().Name}");
                    }
                    finally { if (ReferenceEquals(_attempt, attempt)) _attempt = null; }
                    if (request.IsCancellationRequested || mediaGeneration != _mediaGeneration) return;
                    if (attempt.IsCancellationRequested) continue;
                    if (_target != bucket || _duration != duration) continue;
                    if (frame is not null && (_displayed != bucket || _displayedDuration != duration || _displayedGeneration != mediaGeneration || _visualCleared))
                    {
                        _visualCleared = false;
                        _displayed = bucket;
                        _displayedDuration = duration;
                        _displayedGeneration = mediaGeneration;
                        lastSucceeded = true;
                        display(frame);
                    }
                    else if (frame is null && IsDecodeDeferred?.Invoke() == true)
                    {
                        await Task.Delay(250, request.Token);
                        continue;
                    }
                    else if (frame is null)
                    {
                        if (retriedBucket != bucket) { retriedBucket = bucket; retries = 0; }
                        if (++retries > 2) break;
                        if (retries > 1 || Environment.TickCount64 - attemptStarted > 350)
                            await Task.Delay(150 * retries, request.Token);
                        continue;
                    }
                    break;
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex) { Diagnostics.Log($"进度缩略图显示失败: {ex.GetType().Name}"); }
            finally
            {
                if (ReferenceEquals(_active, request))
                {
                    _active = null;
                    _retryAfterMs = lastSucceeded ? 0 : Environment.TickCount64 + 1500;
                }
            }
        }
    }

    internal void ClearBackoff() => _retryAfterMs = 0;

    internal void InvalidateMedia()
    {
        _mediaGeneration++;
        Reset();
    }

    internal void Reset()
    {
        PrefetchCancel?.Invoke();
        var previous = _active;
        _active = null;
        _attempt = null;
        _target = _displayed = -1;
        _duration = _displayedDuration = 0;
        _displayedGeneration = -1;
        _visualCleared = false;
        _retryAfterMs = 0;
        previous?.Cancel();
    }
}
