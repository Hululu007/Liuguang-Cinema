namespace TV.Services.Widgets;

// An offline first visit must never install scripts or contact a third party.
internal static class CinemaCollection
{
    private static readonly WidgetMedia[] Films =
    [
        new("大鱼", "", "2003   ·   奇幻    剧情", "蒂姆·伯顿"),
        new("步履不停", "", "2008   ·   家庭", "是枝裕和"),
        new("爱在黎明破晓前", "", "1995   ·   爱情", "理查德·林克莱特"),
        new("爱情神话", "", "上海", "邵艺辉"),
        new("重庆森林", "", "香港", "王家卫"),
        new("迷失东京", "", "东京", "索菲亚·科波拉"),
        new("午夜巴黎", "", "巴黎", "伍迪·艾伦"),
        new("星际穿越", "", "2014   ·   科幻    冒险", "克里斯托弗·诺兰"),
        new("楚门的世界", "", "1998   ·   剧情    喜剧", "彼得·威尔")
    ];

    internal static WidgetBoard Create(string title = "流光放映室") => new(title,
    [
        new("", "spotlight", "", "今日放映", Layout: 5, Size: 2, Span: 580),
        new("", "pair", "", "双片联映", Layout: 7, Size: 1, Span: 420),
        new("", "cities", "", "银幕漫游", Layout: 0, Size: 1)
    ]);

    internal static WidgetMedia[]? List(string module) => module switch
    {
        "spotlight" => [Films[0], Films[7], Films[8]],
        "pair" => [Films[1], Films[2]],
        "cities" => [Films[3], Films[4], Films[5], Films[6]],
        _ => null
    };

    internal static int Illustration(WidgetMedia media)
    {
        if (media.Poster.Length == 0)
            for (int i = 0; i < Films.Length; i++)
                if (Films[i].Title == media.Title) return i;
        return -1;
    }
}
