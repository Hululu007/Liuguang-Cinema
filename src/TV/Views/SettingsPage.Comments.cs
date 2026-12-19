using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TV.Controls;
using TV.Services.Playback;

namespace TV.Views;

public sealed partial class SettingsPage
{
    private async void EditSubtitleStyle(object sender,RoutedEventArgs e)
    {
        if (XamlRoot is not { } root) return;
        try
        {
            var db=App.Services.Database;
            var before=SubtitleStyle.Read(db);
            var style=before;
            var editor=SubtitleStyleEditor.Create(()=>style,p=>style=p);
            editor.Margin=new Thickness(0,0,12,0);
            var dialog=DialogKit.Configure(new ContentDialog
            {
                Title="字幕样式与加载",PrimaryButtonText="保存",CloseButtonText="取消",
                Content=new ScrollViewer { Content=editor,MaxHeight=Math.Clamp(root.Size.Height-266,150,600) }
            },root,ActualTheme,maxWidth:510);
            if (await DialogKit.ShowAsync(dialog)!=ContentDialogResult.Primary) return;
            await style.SaveAsync(db,before);
            ViewModel.StatusMessage="已保存字幕设置。";
        }
        catch (Exception error) { ViewModel.StatusMessage="字幕设置保存失败。"+error.Message; }
    }

    private async void EditDanmakuStyle(object sender,RoutedEventArgs e)
    {
        if (XamlRoot is not { } root) return;
        try
        {
            var db=App.Services.Database;
            var before=DanmakuSettings.Read(db);
            var prefs=before;
            var enabled=new ToggleSwitch { Header="显示弹幕",IsOn=prefs.Enabled };
            var filter=new ToggleSwitch { Header="基础广告屏蔽",IsOn=prefs.BasicFilter };
            var style=PlayerSettingsEditor.Danmaku(()=>prefs,p=>prefs=p,true);
            string[] ids=["auto","bilibili","aggregate","dandanplay","origin"];
            var source=new AnchoredChoice { Header="首选来源",
                Options="智能匹配|哔哩哔哩|其他聚合|弹弹play|来源自带或本地文件",
                SelectedIndex=Math.Max(0,Array.IndexOf(ids,prefs.Source)), HorizontalAlignment=HorizontalAlignment.Stretch };
            var items=new StackPanel { Spacing=10,Padding=new Thickness(0,0,12,0),
                Children={ enabled,source,style,filter } };
            var dialog=DialogKit.Configure(new ContentDialog
            {
                Title="弹幕样式与缓存",PrimaryButtonText="保存",CloseButtonText="取消",
                Content=new ScrollViewer { Content=items,MaxHeight=Math.Clamp(root.Size.Height-266,150,600) }
            },root,ActualTheme,maxWidth:510);
            if (await DialogKit.ShowAsync(dialog)!=ContentDialogResult.Primary) return;
            await DanmakuSettings.SaveAsync(db,before,prefs with { Enabled=enabled.IsOn,BasicFilter=filter.IsOn,
                Source=ids[Math.Clamp(source.SelectedIndex,0,ids.Length-1)] });
            ViewModel.StatusMessage="已保存弹幕设置。";
        }
        catch (Exception error) { ViewModel.StatusMessage="弹幕设置保存失败。"+error.Message; }
    }

    private async void EditAggregatePriority(object sender,RoutedEventArgs e)
    {
        if (XamlRoot is not { } root) return;
        try
        {
            var sources=App.Services.AggregateDanmaku.GetHealthSnapshot().ToList();
            var panel=new StackPanel { Spacing=8 };
            string Order()=>string.Join(',',sources.Select(s=>s.SourceId));
            var original=Order();
            void Populate(int focus=-1)
            {
                panel.Children.Clear();
                for (var i=0; i<sources.Count; i++)
                {
                    var index=i;
                    var item=sources[i];
                    var up=new Button { Content="上移",IsEnabled=i>0 };
                    var down=new Button { Content="下移",IsEnabled=i+1<sources.Count };
                    AutomationProperties.SetName(up,"上移"+item.DisplayName);
                    AutomationProperties.SetName(down,"下移"+item.DisplayName);
                    void Move(int delta)
                    {
                        var other=index+delta;
                        (sources[index],sources[other])=(sources[other],sources[index]);
                        Populate(other);
                    }
                    up.Click+=(_,_)=>Move(-1);
                    down.Click+=(_,_)=>Move(1);
                    var name=new TextBlock { Text=$"{i+1}  {item.DisplayName}",VerticalAlignment=VerticalAlignment.Center };
                    var buttons=new StackPanel { Orientation=Orientation.Horizontal,Spacing=6,HorizontalAlignment=HorizontalAlignment.Right,
                        Children={ up,down } };
                    panel.Children.Add(new Grid { Children={ name,buttons } });
                    if (i==focus) (up.IsEnabled ? up : down).Focus(FocusState.Programmatic);
                }
            }
            Populate();
            var dialog=DialogKit.Configure(new ContentDialog
            {
                Title="聚合来源优先级",PrimaryButtonText="保存",CloseButtonText="取消",
                Content=new StackPanel { Spacing=16,Children={
                    new TextBlock { Text="优先采用靠前的有效结果。已关闭的来源会跳过，重新开启时保留顺序。",TextWrapping=TextWrapping.Wrap },panel } }
            },root,ActualTheme,maxWidth:480);
            if (await DialogKit.ShowAsync(dialog)!=ContentDialogResult.Primary || original==Order()) return;
            await App.Services.Database.SetSettingAsync(AggregateDanmakuService.OrderKey,Order());
            ViewModel.RefreshAggregateSummary();
            ViewModel.StatusMessage="已更新聚合来源优先级。";
        }
        catch (Exception error) { ViewModel.StatusMessage="来源优先级保存失败。"+error.Message; }
    }
}
