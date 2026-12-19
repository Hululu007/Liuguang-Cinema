using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services;
using TV.Services.Playback;

namespace TV.Views;

public sealed partial class PlayerPage
{
    private SubtitleStyle _subtitleStyle = new();
    private SubtitleStyle _savedStyle = new();
    private readonly SemaphoreSlim _styleWrites = new(1,1);

    private void PaintCaption(SubtitleStyle current)
    {
        _subtitleStyle=current;
        SubtitleStyleEditor.Paint(current,CaptionBox,CaptionLine,_compactLayout);
        SubtitleStyleEditor.Paint(current,LiveSubtitleBox,LiveTranslatedLine,_compactLayout);
        LiveOriginalLine.FontSize=LiveTranslatedLine.FontSize;
        LiveOriginalLine.FontWeight=LiveTranslatedLine.FontWeight;
        LiveOriginalLine.Foreground=LiveTranslatedLine.Foreground;
        PositionCaption(_controlsVisible);
    }

    private void PositionCaption(bool controls)
    {
        if (CaptionBox==null || ActualHeight<=0) return;
        var side=Math.Clamp(ActualWidth*.04,6,48);
        var bottom=Math.Max(ActualHeight*_subtitleStyle.Bottom, controls ?
            Math.Min(ActualHeight*.35,_compactLayout ? 62 : Math.Max(105,BottomChromeBar.ActualHeight+22)) : 4);
        var margin=new Thickness(side,0,side,Math.Round(bottom));
        if (CaptionBox.Margin!=margin)
        {
            CaptionBox.Margin=margin;
            LiveSubtitleOverlay.Margin=margin;
        }
    }

    private void ShowCaptionAt(long ms)
    {
        var text = ViewModel.HasTextOverlay && !ViewModel.IsCasting && !ViewModel.IsMusicMode && !ViewModel.HasLiveCaption
            ? ViewModel.CaptionAt(ms) : "";
        if (CaptionLine.Text==text) return;
        CaptionLine.Text=text;
        CaptionBox.Visibility=text.Length>0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task SaveCaptionStyleAsync()
    {
        await _styleWrites.WaitAsync();
        try
        {
            var snapshot=_subtitleStyle;
            if (snapshot==_savedStyle) return;
            await snapshot.SaveAsync(App.Services.Database,_savedStyle);
            _savedStyle=snapshot;
        }
        catch (Exception error) { Diagnostics.Log("保存字幕样式失败 "+error.GetType().Name); }
        finally { _styleWrites.Release(); }
    }

    private async Task RefreshCaptionStyleAsync()
    {
        if (_subtitleStyle!=_savedStyle) await SaveCaptionStyleAsync();
        if (!_hostBound || _subtitleStyle!=_savedStyle) return;
        var updated=SubtitleStyle.Read(App.Services.Database);
        if (_subtitleStyle!=updated) PaintCaption(_savedStyle=updated);
    }

    private void BuildSidecars(IReadOnlyList<Uri> tracks)
    {
        if (tracks.Count==0) return;
        SubtitleTracks.Items.Add(new MenuFlyoutSeparator());
        for (var i=0;i<tracks.Count;i++)
        {
            var track=tracks[i];
            var label=track.IsFile ? Path.GetFileName(track.LocalPath) : $"随片字幕 {i+1}";
            var button=new ToggleMenuFlyoutItem { Text=label,IsChecked=ViewModel.SelectedSidecar==track };
            button.Click+=async (_,_) =>
            {
                if (!await ViewModel.AddSubtitleAsync(track) && IsLoaded) ShowOsd("无法读取这条字幕");
            };
            SubtitleTracks.Items.Add(button);
        }
    }
}
