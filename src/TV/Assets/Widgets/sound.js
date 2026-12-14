var WidgetMetadata = {
  id: "liuguang.sound", title: "声音放映室", version: "1.0.0", author: "流光影院",
  description: "从环境声、节拍、配乐三个角度选片，沿着声音看电影。",
  modules: [{
    id: "program", title: "声音放映室", type: "media_list", functionName: "program",
    params: [{ name: "theme", label: "听觉线索", type: "enum", enumOptions: ["声音藏着空间","动作落在拍点","旋律带人回来"] }]
  }]
};

async function program({ theme }) {
  const sets = {
    "声音藏着空间": [
      ["窃听风暴","耳机里的房间","只听门与脚步，想象隔壁房间的布局。"],
      ["寂静之地","屏住呼吸","每件日用品都可能打破安静。"],
      ["千与千寻","列车与海面","听车厢的轻响怎样放慢整个故事。"]
    ],
    "动作落在拍点": [
      ["爆裂鼓手","练习室","同一节拍反复出现，压力在哪里变了？"],
      ["极盗车神","车轮和鼓点","开场留心换挡和刹车的节拍。"],
      ["雨中曲","脚步和雨声","一个雨夜怎样变成一间练舞室。"]
    ],
    "旋律带人回来": [
      ["海上钢琴师","一架滑动的钢琴","听海浪怎样参与了一场即兴演奏。"],
      ["天堂电影院","旧银幕","留意同一条旋律里小镇与童年的距离。"],
      ["寻梦环游记","同一首歌","比较舞台上与家人身边的两次演唱。"]
    ]
  };
  const selection = sets[theme] || sets["声音藏着空间"];
  return selection.map(([title, subTitle, description]) => ({
    id: title, title, subTitle, description, mediaType: "movie"
  }));
}
