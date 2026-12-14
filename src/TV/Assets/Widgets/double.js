const doubleThemes = {
  "梦与现实": "两座迷宫", "亲情": "父辈的背影", "时空": "时间的两端", "爱情": "城市偶遇",
  "音乐": "即兴时刻", "悬疑": "各执一词", "动画": "回家之路", "喜剧": "小人物登台"
};

var WidgetMetadata = {
  id: "liuguang.double", title: "双片联映", version: "1.0.0", author: "流光影院",
  description: "找两部能彼此呼应的电影。由一个共同的镜头、人物或问题串起两段故事。",
  modules: [{
    id: "program", title: "双片联映", type: "media_list", functionName: "program",
    params: [{ name: "theme", label: "联映主题", type: "enum", enumOptions: Object.values(doubleThemes) }]
  }, {
    id: "moods", title: "从类型挑选", type: "category", functionName: "moods"
  }]
};

function moods() {
  return Object.entries(doubleThemes).map(([name, theme]) => ({id:name, name, params:{theme}}));
}

async function program({ theme }) {
  const sets = {
    "两座迷宫": [
      ["楚门的世界","被设计的人生","看一座城怎样默契地阻止一个人去旅行。"],
      ["黑客帝国","熟悉世界里的异常","换个角度，再看一次主人公如何决定要不要醒来。"]
    ],
    "父辈的背影": [
      ["大鱼","父亲口中的传奇","先听一遍父亲为自己写的神话。"],
      ["步履不停","父亲没说出口的话","回到饭桌，看看沉默的家人如何记住同一个人。"]
    ],
    "时间的两端": [
      ["降临","语言与预知","一门语言会怎样改变一段亲密关系？"],
      ["星际穿越","引力与重逢","从一只手表出发，观察等待在两个地方的分量。"]
    ],
    "城市偶遇": [
      ["爱在黎明破晓前","一整夜的散步","留意两个人从什么时候开始不看路了。"],
      ["重庆森林","日复一日的擦肩","城市足够拥挤，偶遇就会长成习惯。"]
    ],
    "即兴时刻": [
      ["曾经","两个人的和声","从都柏林的琴行开始，听两条旋律找到彼此。"],
      ["再次出发之纽约遇见你","街头录音","带上耳机，听城市的杂音如何变成伴奏。"]
    ],
    "各执一词": [
      ["罗生门","林中证词","每次回到林间，看看谁站在镜头的正中。"],
      ["十二怒汉","房间里的推理","从一副眼镜开始，重新衡量一个人的证词。"]
    ],
    "回家之路": [
      ["千与千寻","穿过隧道","数一数千寻离开前记住了多少人的名字。"],
      ["寻梦环游记","渡过花桥","从照片里缺席的人，怎样回到家人的歌声里？"]
    ],
    "小人物登台": [
      ["摩登时代","餐厅里的歌","跟着流浪汉的手势听懂一首临时编出的歌。"],
      ["喜剧之王","片场边缘","观察一位临时演员如何认真地演好几秒钟。"]
    ]
  };
  const selection = sets[theme] || sets["两座迷宫"];
  return selection.map(([title, subTitle, description]) => ({
    id: title, title, subTitle, description, mediaType: "movie"
  }));
}
