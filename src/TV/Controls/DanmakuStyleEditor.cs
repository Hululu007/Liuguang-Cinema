using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TV.Services.Playback;
using Windows.UI;

namespace TV.Controls;

internal static class PlayerSettingsEditor
{
    internal static FrameworkElement Range(string label,double value,double min,double max,double step,string format,
        Action<double> changed,double multiplier=1)
    {
        var caption=new TextBlock { Text=label,VerticalAlignment=VerticalAlignment.Center };
        var amount=new TextBlock { HorizontalAlignment=HorizontalAlignment.Right,FontWeight=FontWeights.SemiBold };
        var header=new Grid { Children={ caption,amount } };
        var slider=new Slider { Minimum=min,Maximum=max,StepFrequency=step,Value=value,
            HorizontalAlignment=HorizontalAlignment.Stretch,IsThumbToolTipEnabled=false };
        AutomationProperties.SetName(slider,label);
        void Show() => amount.Text=(slider.Value*multiplier).ToString(format,CultureInfo.CurrentCulture);
        Show();
        slider.ValueChanged+=(_,e)=>
        {
            Show();
            changed(Math.Round(e.NewValue,6,MidpointRounding.AwayFromZero));
        };
        return new StackPanel { Children={ header,slider } };
    }

    internal static CheckBox Check(string name,bool value,Action<bool> changed)
    {
        var field=new CheckBox { Content=name,IsChecked=value,MinWidth=0 };
        field.Click+=(_,_)=>changed(field.IsChecked==true);
        return field;
    }

    internal static FrameworkElement Section(string name,UIElement panel,bool expanded=false)
    {
        var label=new TextBlock { Text=name,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis };
        var icon=new FontIcon { FontSize=12,HorizontalAlignment=HorizontalAlignment.Right };
        var content=new Grid { ColumnSpacing=12 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
        Grid.SetColumn(icon,1);
        content.Children.Add(label);
        content.Children.Add(icon);
        var title=new Button { Content=content,HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch,MinHeight=40 };
        var region=new StackPanel { Padding=new Thickness(10,4,10,6),Children={ panel } };
        void Update()
        {
            AutomationProperties.SetName(title,name+(expanded ? "，收起" : "，展开"));
            icon.Glyph=expanded ? "\uE70E" : "\uE70D";
            region.Visibility=expanded ? Visibility.Visible : Visibility.Collapsed;
        }
        Update();
        title.Click+=(_,_)=>
        {
            expanded=!expanded;
            Update();
            if (expanded) TV.Views.MotionService.RevealPlaceholder(region);
        };
        return new StackPanel { Spacing=6,Children={ title,region } };
    }

    internal static FrameworkElement Danmaku(Func<DanmakuPreferences> current, Action<DanmakuPreferences> apply,bool preview)
    {
        var root=new StackPanel { Spacing=8 };
        var sample=new TextBlock { Text="流光影院  ·  弹幕预览",HorizontalAlignment=HorizontalAlignment.Center,
            VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis };
        void Update(DanmakuPreferences prefs)
        {
            if (!preview) return;
            var rgb=prefs.Color switch { 2=>0xffd18a,3=>0xa7b8ff,4=>prefs.CustomColor,_=>0xffffff };
            sample.FontSize=prefs.Size;
            sample.FontWeight=prefs.Bold ? FontWeights.SemiBold : FontWeights.Normal;
            sample.Foreground=new SolidColorBrush(Color.FromArgb((byte)Math.Round(255*prefs.Opacity),(byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb));
        }
        void Save(DanmakuPreferences next)
        {
            var prefs=next.Normalize();
            if (prefs==current()) return;
            apply(prefs);
            Update(prefs);
        }
        var previewCard=new Border { Child=sample,Background=new SolidColorBrush(Color.FromArgb(255,21,26,39)),
            CornerRadius=new CornerRadius(12),Height=72,Padding=new Thickness(8) };
        void Fill()
        {
            root.Children.Clear();
            var p=current();
            Update(p);
            if (preview) root.Children.Add(previewCard);
            root.Children.Add(Range("不透明度",p.Opacity,.15,1,.001,"0.#%",v=>Save(current() with { Opacity=v })));
            root.Children.Add(Range("字号",p.Size,14,36,.01,"0.##",v=>Save(current() with { Size=v })));
            root.Children.Add(Range("滚动速度",p.Speed,.5,2,.001,"0.##×",v=>Save(current() with { Speed=v })));
            root.Children.Add(Range("显示区域",p.DisplayArea,.1,1,.001,"0.#%",v=>Save(current() with { DisplayArea=v })));
            var density=new AnchoredChoice { Header="同屏密度", Options="稀疏|标准|密集|超密",
                SelectedIndex=p.Density, HorizontalAlignment=HorizontalAlignment.Stretch };
            density.SelectionChanged+=(_,_)=>Save(current() with { Density=density.SelectedIndex });
            root.Children.Add(density);
            var color=new AnchoredChoice { Header="颜色", Options="跟随来源|白色|暖金色|冰蓝色|自选",
                SelectedIndex=p.Color, HorizontalAlignment=HorizontalAlignment.Stretch };
            var tint=new TextBox { Header="自选颜色 · 十六进制 RGB",MaxLength=7,IsSpellCheckEnabled=false,
                Text=$"#{p.CustomColor:X6}",Visibility=p.Color==4 ? Visibility.Visible : Visibility.Collapsed };
            tint.TextChanged+=(_,_)=>
            {
                var hex=tint.Text.Trim().TrimStart('#');
                if (hex.Length==6 && int.TryParse(hex,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var rgb))
                    Save(current() with { CustomColor=rgb });
            };
            color.SelectionChanged+=(_,_)=>
            {
                tint.Visibility=color.SelectedIndex==4 ? Visibility.Visible : Visibility.Collapsed;
                Save(current() with { Color=color.SelectedIndex });
            };
            static StackPanel Pair(CheckBox first,CheckBox second)
            {
                first.Width=110;
                return new StackPanel { Orientation=Orientation.Horizontal,Spacing=6,Children={ first,second } };
            }
            var appearance=new StackPanel { Spacing=6,Children=
            {
                color,tint,
                Pair(Check("粗体",p.Bold,v=>Save(current() with { Bold=v })),Check("阴影",p.Shadow,v=>Save(current() with { Shadow=v }))),
                Check("文字描边",p.TextOutline,v=>Save(current() with { TextOutline=v })),
                Range("描边粗细",p.Stroke,.35,2.5,.001,"0.##×",v=>Save(current() with { Stroke=v })),
                Range("行间距",p.Spacing,.9,1.8,.001,"0.##×",v=>Save(current() with { Spacing=v }))
            }};
            var modes=new StackPanel { Spacing=4,Children=
            {
                Pair(Check("滚动",p.ShowScroll,v=>Save(current() with { ShowScroll=v })),
                    Check("反向滚动",p.ShowReverse,v=>Save(current() with { ShowReverse=v }))),
                Pair(Check("顶部",p.ShowTop,v=>Save(current() with { ShowTop=v })),
                    Check("底部",p.ShowBottom,v=>Save(current() with { ShowBottom=v }))),
                Pair(Check("彩色",p.ShowColor,v=>Save(current() with { ShowColor=v })),
                    Check("高级弹幕",p.ShowSpecial,v=>Save(current() with { ShowSpecial=v }))),
                Range("时间偏移",p.TimeOffsetSeconds,-15,15,.001,"+0.### 秒;-0.### 秒;同步",v=>Save(current() with { TimeOffsetSeconds=v })),
                new TextBlock { Text="正值让弹幕提前，负值让弹幕延后。",Opacity=.75,TextWrapping=TextWrapping.Wrap }
            }};
            root.Children.Add(Section("颜色、字形与间距",appearance));
            root.Children.Add(Section("弹幕类型与时间偏移",modes));
            root.Children.Add(Check("缓存已匹配的弹幕",p.Cache,v=>Save(current() with { Cache=v })));
            var reset=new Button { Content="恢复默认样式", HorizontalAlignment=HorizontalAlignment.Stretch };
            reset.Click+=(_,_)=>
            {
                var old=current();
                Save(new DanmakuPreferences(Enabled:old.Enabled,Source:old.Source,BasicFilter:old.BasicFilter,Cache:old.Cache,
                    BlockedWords:old.BlockedWords,BlockedPatterns:old.BlockedPatterns));
                Fill();
            };
            root.Children.Add(reset);
        }
        Fill();
        return root;
    }
}
