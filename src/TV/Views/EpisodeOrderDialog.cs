using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TV.Models;

namespace TV.Views;

internal sealed class EpisodePick(Episode episode,int original) : ObservableObject
{
    internal int Original { get; }=original;
    public string Name { get; }=episode.Name;
    private string _rank="";
    public string Rank { get=>_rank; set=>SetProperty(ref _rank,value); }
    public override string ToString()=>Name;
}

internal static class EpisodeOrderDialog
{
    internal static async Task<bool> ShowAsync(FrameworkElement owner, EpisodeOrderTarget target,Func<bool> current)
    {
        var source=target.Read(App.Services.Database);
        var natural=await Task.Run(()=>new EpisodeOrder(target.Line,""));
        if (!owner.IsLoaded || owner.XamlRoot is not { } root || !current()) return false;
        var picks=natural.Rows.Select((ep,i)=>new EpisodePick(ep,natural.Original(i))).ToArray();
        var byIndex=picks.ToDictionary(p=>p.Original);
        var byEpisode=natural.Rows.Select((ep,i)=>(ep,i)).GroupBy(pair=>pair.ep).ToDictionary(g=>g.Key,g=>picks[g.First().i]);
        var pins=source.Pinned.Select(i=>byIndex[i]).ToList();
        var title=new TextBlock { Text="按勾选顺序优先播放，其余按季、集排列。留空会自动排序。", TextWrapping=TextWrapping.Wrap };
        var summary=new TextBlock { VerticalAlignment=VerticalAlignment.Center, TextTrimming=TextTrimming.CharacterEllipsis };
        var empty=new Button { Content="清空勾选", HorizontalAlignment=HorizontalAlignment.Right };
        var header=new Grid { ColumnSpacing=8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
        header.Children.Add(summary);
        Grid.SetColumn(empty,1);
        header.Children.Add(empty);
        var filter=new TextBox { PlaceholderText="查找集数或文件名", MaxLength=96 };
        AutomationProperties.SetName(filter,"在全部分集中查找");
        var list=new ListView
        {
            SelectionMode=ListViewSelectionMode.Multiple, IsMultiSelectCheckBoxEnabled=true, IsItemClickEnabled=false,
            ItemTemplate=(DataTemplate)Application.Current.Resources["EpisodePickTemplate"],
            Height=Math.Clamp(root.Size.Height-425,105,382)
        };
        AutomationProperties.SetName(list,"勾选分集以指定顺序");
        var rebinding=false;
        void Update()
        {
            for (var i=0;i<pins.Count;i++) pins[i].Rank=(i+1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            empty.IsEnabled=pins.Count!=0;
            summary.Text=pins.Count==0 ? $"自动重排 · {picks.Length} 集" : $"优先播放 {pins.Count} 集";
            ToolTipService.SetToolTip(summary,string.Join("\n",pins.Take(15).Select(p=>$"{p.Rank}   {p.Name}")));
        }
        void Rebind()
        {
            rebinding=true;
            try
            {
                var matches=EpisodeCollection.Filter(natural.Rows,filter.Text,false);
                var visible=string.IsNullOrWhiteSpace(filter.Text) ? picks :
                    matches.Select(ep=>byEpisode[ep]).ToArray();
                list.ItemsSource=visible;
                var selected=pins.ToHashSet();
                foreach (var row in visible) if (selected.Contains(row)) list.SelectedItems.Add(row);
                Update();
            }
            finally { rebinding=false; }
        }
        list.SelectionChanged+=(_,e)=>
        {
            if (rebinding) return;
            foreach (EpisodePick row in e.RemovedItems) { row.Rank=""; pins.Remove(row); }
            foreach (EpisodePick row in e.AddedItems) if (!pins.Contains(row)) pins.Add(row);
            Update();
        };
        empty.Click+=(_,_)=>{ foreach (var row in pins) row.Rank=""; pins.Clear(); Rebind(); };
        filter.TextChanged+=(_,_)=>Rebind();
        Rebind();
        var dialog=TV.Controls.DialogKit.Configure(new ContentDialog
        {
            Title="重排分集", PrimaryButtonText="保存重排", SecondaryButtonText="恢复站点顺序", CloseButtonText="取消",
            DefaultButton=ContentDialogButton.None,
            Content=new StackPanel { Spacing=9,Children={title,filter,header,list} }
        },root,owner.ActualTheme,maxWidth:620);
        var answer=await TV.Controls.DialogKit.ShowAsync(dialog);
        if (answer==ContentDialogResult.None || !current()) return false;
        var code=answer==ContentDialogResult.Secondary ? null :
            await Task.Run(()=>natural.Encode(pins.Select(p=>p.Original)));
        if (!current()) return false;
        await App.Services.Database.SaveEpisodeOrderAsync(target,code);
        return true;
    }
}
