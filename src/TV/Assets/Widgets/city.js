var WidgetMetadata = {
  id: "liuguang.city", title: "银幕漫游", version: "1.0.0", author: "流光影院",
  description: "选一座城市，用不同年代和导演的视角走过同一片街区。",
  modules: [{
    id: "program", title: "银幕漫游", type: "media_list", functionName: "program",
    params: [{ name: "theme", label: "目的地", type: "enum", enumOptions: ["上海","香港","东京","巴黎"] }]
  }]
};

async function program({ theme }) {
  const sets = {
    "上海": [
      ["马路天使","弄堂里的歌","从阁楼窗口出发，沿着小巷听见整座城市。"],
      ["爱情神话","梧桐树下","走进街角小店，看看邻里关系怎样改变对白。"],
      ["繁花","黄河路的夜","留意玻璃与镜面如何把人物带进另一桌谈话。"]
    ],
    "香港": [
      ["甜蜜蜜","自行车后座","在异乡找到一条能一起回家的路。"],
      ["花样年华","窄巷与楼梯","反复经过同一个转弯，故事有了变化。"],
      ["岁月神偷","街坊邻居","从一家鞋店看风雨里的街区。"]
    ],
    "东京": [
      ["东京物语","家人之间的距离","顺着一次探亲走进几间不同的家。"],
      ["迷失东京","酒店窗外","从高处的玻璃看一座听不懂的城市。"],
      ["完美的日子","树影和清晨","反复走同一条路，每天的光都不相同。"]
    ],
    "巴黎": [
      ["四百击","街头与逃学","跟一个孩子找没有大人的角落。"],
      ["天使爱美丽","蒙马特的小店","看看几件小东西如何在住户间旅行。"],
      ["午夜巴黎","一条跨越时间的小路","在同一座城里，寻找不同时代的向往。"]
    ]
  };
  const selection = sets[theme] || sets["上海"];
  return selection.map(([title, subTitle, description]) => ({
    id: title, title, subTitle, description, mediaType: title === "繁花" ? "tv" : "movie"
  }));
}
