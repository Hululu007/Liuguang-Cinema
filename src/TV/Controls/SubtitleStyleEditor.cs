using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TV.Services.Playback;
using Windows.UI;
using static TV.Controls.PlayerSettingsEditor;

namespace TV.Controls;

internal static class SubtitleStyleEditor
{
    internal static void Paint(SubtitleStyle style,Border box,TextBlock line,bool compact=false)
    {
        var rgb=style.Tone switch { 1=>0xffe685,2=>0xa5ebff,3=>0xb6f6bc,_=>0xffffff };
        line.FontSize=compact ? Math.Clamp(style.Size*.74,12,20) : style.Size;
        line.FontWeight=style.Bold ? FontWeights.Bold : FontWeights.Normal;
        line.Foreground=new SolidColorBrush(Color.FromArgb((byte)Math.Round(255*style.Alpha),(byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb));
        box.Background=new SolidColorBrush(Color.FromArgb((byte)Math.Round(255*style.Background),0,0,0));
    }

    internal static FrameworkElement Create(Func<SubtitleStyle> current,Action<SubtitleStyle> apply)
    {
        var sample=new TextBlock { Text="风吹过海面，灯塔亮了", TextTrimming=TextTrimming.CharacterEllipsis,
            HorizontalAlignment=HorizontalAlignment.Center };
        var box=new Border { Child=sample,Padding=new Thickness(8,3,8,3),CornerRadius=new CornerRadius(5),
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Bottom };
        var preview=new Border { Child=box,Height=88,CornerRadius=new CornerRadius(10),
            Background=new SolidColorBrush(Color.FromArgb(255,49,84,101)) };
        var root=new StackPanel { Spacing=6 };
        void Update(SubtitleStyle p)
        {
            Paint(p,box,sample);
            box.Margin=new Thickness(6,0,6,6+70*p.Bottom);
        }
        void Save(SubtitleStyle next)
        {
            if (current()==next) return;
            apply(next);
            Update(next);
        }
        void Build()
        {
            root.Children.Clear();
            var p=current();
            Update(p);
            root.Children.Add(preview);
            root.Children.Add(Check("自动加载随片字幕",p.Auto,v=>Save(current() with { Auto=v })));
            root.Children.Add(Range("字号",p.Size,14,30,.01,"0.##",v=>Save(current() with { Size=v })));
            var tone=new AnchoredChoice { Header="文字颜色",Options="白色|暖黄|浅蓝|浅绿",
                SelectedIndex=p.Tone,HorizontalAlignment=HorizontalAlignment.Stretch };
            tone.SelectionChanged+=(_,_)=>Save(current() with { Tone=Math.Clamp(tone.SelectedIndex,0,3) });
            root.Children.Add(tone);
            root.Children.Add(Check("加粗",p.Bold,v=>Save(current() with { Bold=v })));
            root.Children.Add(Range("文字不透明度",p.Alpha,.25,1,.001,"0.#%",v=>Save(current() with { Alpha=v })));
            root.Children.Add(Range("背景不透明度",p.Background,0,1,.001,"0.#%",v=>Save(current() with { Background=v })));
            root.Children.Add(Range("距画面底部",p.Bottom,0,.4,.001,"0.#%",v=>Save(current() with { Bottom=v })));
            root.Children.Add(Check("统一 ASS 和 SSA 外挂字幕样式",p.Plain,v=>Save(current() with { Plain=v })));
            root.Children.Add(new TextBlock { Text="重新加载时应用。内封和图片字幕由解码器绘制。",
                TextWrapping=TextWrapping.Wrap,Opacity=.78,FontSize=13 });
            var reset=new Button { Content="恢复字幕默认样式" };
            reset.Click+=(_,_)=>{ Save(new SubtitleStyle(Auto:current().Auto)); Build(); };
            root.Children.Add(reset);
        }
        Build();
        return root;
    }
}
