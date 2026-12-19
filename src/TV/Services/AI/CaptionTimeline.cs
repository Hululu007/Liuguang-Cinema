namespace TV.Services.AI;

// Immutable for a selected subtitle file. The original timeline is retained so
// speed and delay previews never compound or create additional native tracks.
internal sealed class CaptionTimeline(IReadOnlyList<SubtitleCue> cues)
{
    internal IReadOnlyList<SubtitleCue> Cues { get; } = cues;
    private long _from = long.MinValue, _until = long.MinValue;
    private string _active = string.Empty;

    internal string At(long mediaMs,double speed,long delayMs)
    {
        if (mediaMs < 0 || !double.IsFinite(speed) || speed <= 0) return "";
        var stamp = (long)Math.Floor((mediaMs-(double)delayMs)*speed+.5);
        if (stamp >= _from && stamp < _until) return _active;
        var low=0;
        var high=Cues.Count;
        while (low<high)
        {
            var mid=low+(high-low)/2;
            if (Cues[mid].Start.TotalMilliseconds <= stamp) low=mid+1;
            else high=mid;
        }
        _from=stamp;
        _until=low<Cues.Count ? (long)Math.Ceiling(Cues[low].Start.TotalMilliseconds) : long.MaxValue;
        _active="";
        // Keep a long line visible after a shorter overlapping line disappears.
        // Bound work and layout size even on pathological files.
        for (int i=low-1,shown=0; i>=Math.Max(0,low-64) && shown<4; i--)
        {
            var cue=Cues[i];
            if (cue.End.TotalMilliseconds <= stamp || cue.Text.Length==0) continue;
            _until=Math.Min(_until,(long)Math.Ceiling(cue.End.TotalMilliseconds));
            var body=cue.Text.Length<=2048 ? cue.Text : cue.Text[..2048];
            if (body==_active) continue;
            _active=_active.Length==0 ? body : body+"\n"+_active;
            shown++;
        }
        return _active;
    }
}
